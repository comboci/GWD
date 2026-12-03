using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // A transfer journal is operation evidence, never a product release identity.
    // It lives independently of optional application/recovery backup storage.
    private sealed record MinimalTransfer(string AttemptId, string RecoveryOwner, string Project,
        string Site, string Pool, string Target, Dictionary<string, string> Incoming,
        Dictionary<string, string> Existing, Dictionary<string, string> Retired, string? Writing = null);
    private MinimalTransfer? _minimalTransfer;
    private string? _minimalStaging;
    private sealed record MinimalTransferCursor(string AttemptId, string? Writing);

    private static bool UsesMinimalTransfer(DeploymentProfile profile) =>
        profile.TargetMode == "Local Server" && profile.DeploymentLayout == "Single Folder" &&
        !profile.UseDefaultIisWebsite && !profile.KeepPreviousDeploymentForRollback;

    private string MinimalTransferPath(DeploymentProfile profile, string file)
    {
        var identity = JsonSerializer.Serialize(new[] { profile.ApplicationName, profile.SiteName,
            profile.AppPoolName, DeploymentPathSafety.Normalize(profile.HostingRoot) }.Select(x => x.ToUpperInvariant()));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return DeploymentPathSafety.Normalize(Path.Combine(_appData.Root, "MinimalDeploymentOwnership", key, file));
    }

    private static void SaveMinimalTransfer<T>(string path, T plan)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            RecoveryPointContract.WriteComplete(temporary, plan);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static void RequireMinimalIdentity(DeploymentProfile profile, MinimalTransfer plan)
    {
        if (plan.Project != profile.ApplicationName || plan.Site != profile.SiteName || plan.Pool != profile.AppPoolName ||
            !PathsEqual(plan.Target, profile.HostingRoot) || plan.Incoming is null || plan.Existing is null || plan.Retired is null ||
            string.IsNullOrWhiteSpace(plan.AttemptId) || string.IsNullOrWhiteSpace(plan.RecoveryOwner))
            throw new IOException("Minimal transfer ownership differs from the selected project.");
        foreach (var pair in plan.Incoming.Concat(plan.Existing).Concat(plan.Retired))
        {
            DeploymentPathSafety.RelativeFile(profile.HostingRoot, pair.Key);
            if (pair.Value.Length != 64 || !pair.Value.All(Uri.IsHexDigit)) throw new IOException("Invalid minimal file ownership hash.");
        }
        if (plan.Writing is not null && !plan.Incoming.ContainsKey(plan.Writing))
            throw new IOException("Interrupted transfer does not identify a planned application file.");
    }

    private MinimalTransfer? ReadMinimalTransfer(DeploymentProfile profile, string file)
    {
        var path = MinimalTransferPath(profile, file);
        if (!SourceMetadata.OptionalFile(path)) return null;
        using var receipt = RecoveryReceiptLease<MinimalTransfer>.Open(path);
        var plan = receipt.Value;
        if (file == "pending.json")
        {
            var cursorPath = MinimalTransferPath(profile, "cursor.json");
            if (SourceMetadata.OptionalFile(cursorPath))
            {
                using var cursor = RecoveryReceiptLease<MinimalTransferCursor>.Open(cursorPath);
                if (cursor.Value.AttemptId == plan.AttemptId) plan = plan with { Writing = cursor.Value.Writing };
            }
        }
        RequireMinimalIdentity(profile, plan);
        return plan;
    }

    private bool CanResumeMinimalTransfer(DeploymentProfile profile)
    {
        if (!UsesMinimalTransfer(profile) || _iisAttempt is not { IsDisposed: false, Resolved: false }) return false;
        var pending = ReadMinimalTransfer(profile, "pending.json");
        if (pending is null || !_iisAttempt.InheritsRecoveryOwner(pending.RecoveryOwner)) return false;
        var journal = DeploymentPathSafety.RelativeFile(Path.Combine(_appData.Root, "IisAttempts"), pending.AttemptId + ".json");
        using var receipt = RecoveryReceiptLease<MinimalAttemptJournal>.Open(journal);
        var previous = receipt.Value;
        var keys = new[] { "site:" + profile.SiteName, "pool:" + profile.AppPoolName,
            "path:" + DeploymentPathSafety.Normalize(profile.HostingRoot) }
            .Select(x => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(x.ToUpperInvariant())))).Order(StringComparer.Ordinal);
        return previous.AttemptId == pending.AttemptId && !previous.Resolved && previous.FilesChanged &&
            previous.ContentRoot is not null && PathsEqual(previous.ContentRoot, profile.HostingRoot) &&
            previous.TargetKeys is not null && previous.TargetKeys.Order(StringComparer.Ordinal).SequenceEqual(keys, StringComparer.Ordinal) &&
            (pending.AttemptId == pending.RecoveryOwner || previous.InheritedMarkers?.Values.Contains(pending.RecoveryOwner) == true);
    }

    private sealed class MinimalAttemptJournal
    {
        public string AttemptId { get; set; } = "";
        public string? ContentRoot { get; set; }
        public bool Resolved { get; set; }
        public bool FilesChanged { get; set; }
        public Dictionary<string, string>? InheritedMarkers { get; set; }
        public string[]? TargetKeys { get; set; }
    }

    private Dictionary<string, string> ReadMinimalPublishedFiles(DeploymentProfile profile)
    {
        var owned = ReadMinimalTransfer(profile, "current.json");
        // A crash after durable resolution but before final bookkeeping must not
        // require an application backup or lose the completed file ownership.
        var pending = ReadMinimalTransfer(profile, "pending.json");
        if (pending is not null)
        {
            try
            {
                ApplicationBackupRetention.ValidateSuccessfulAttempt(_appData.Root,
                    new(pending.Project, pending.Site, pending.Pool, pending.Target, pending.AttemptId, new()));
                owned = pending;
            }
            catch (IOException) { }
        }
        if (owned is not null)
        {
            ApplicationBackupRetention.ValidateSuccessfulAttempt(_appData.Root,
                new(owned.Project, owned.Site, owned.Pool, owned.Target, owned.AttemptId, new()));
            return new(owned.Incoming, StringComparer.OrdinalIgnoreCase);
        }
        var proofPath = ApplicationPublishProofPath(profile);
        if (!SourceMetadata.OptionalFile(proofPath)) return new(StringComparer.OrdinalIgnoreCase);
        using var proofReceipt = RecoveryReceiptLease<ApplicationPayloadProof>.Open(proofPath);
        var proof = proofReceipt.Value;
        if (proof.Project != profile.ApplicationName || proof.Site != profile.SiteName || proof.Pool != profile.AppPoolName ||
            !PathsEqual(proof.Target, profile.HostingRoot)) throw new IOException("Published payload ownership differs from the selected target.");
        ApplicationBackupRetention.ValidateSuccessfulAttempt(_appData.Root, proof);
        return proof.Inventory.Where(x => x.Key.StartsWith("F:", StringComparison.Ordinal))
            .ToDictionary(x => x.Key[2..], x => x.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static bool MinimalMetadata(string relative) => relative is
        ".deployment-incomplete" or ".deployment-success" or ".gwd-v345-cleanup-owner";

    private static bool MinimalMutableConfiguration(DeploymentProfile profile, string relative) =>
        relative is "appsettings.json" or "appsettings.Production.json" ||
        (profile.PreserveProductionFiles ?? []).Contains(relative, StringComparer.OrdinalIgnoreCase);

    private static bool MinimalPersistentFile(string relative) =>
        new[] { ".db", ".sqlite", ".sqlite3", ".mdf", ".ldf", ".bak", ".pfx", ".p12", ".key" }
            .Contains(Path.GetExtension(relative), StringComparer.OrdinalIgnoreCase) ||
        relative.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || relative.EndsWith("-shm", StringComparison.OrdinalIgnoreCase);

    private static bool MinimalProtected(DeploymentProfile profile, string relative)
    {
        var path = DeploymentPathSafety.RelativeFile(profile.HostingRoot, relative);
        var directories = (profile.PreserveProductionDirectories ?? []).Concat(ConventionalPersistentDirectories)
            .Concat(ConventionalPersistentDirectories.Select(x => Path.Combine("wwwroot", x)));
        if (directories.Where(x => !string.IsNullOrWhiteSpace(x)).Any(x =>
            DeploymentPathSafety.Contains(DeploymentPathSafety.RelativeFile(profile.HostingRoot, x), path))) return true;
        return MinimalPersistentFile(relative) ||
            (profile.DatabaseMode == DatabaseContract.Local && !string.IsNullOrWhiteSpace(profile.DatabaseFilePath) &&
                PathsEqual(path, profile.DatabaseFilePath));
    }

    private static void RequireMinimalParents(DeploymentProfile profile, string destination)
    {
        for (var parent = Path.GetDirectoryName(destination); parent is not null && !PathsEqual(parent, profile.HostingRoot);
            parent = Path.GetDirectoryName(parent))
        {
            DeploymentPathSafety.Normalize(parent);
            try
            {
                if ((File.GetAttributes(parent) & FileAttributes.Directory) == 0)
                    throw new IOException("Publish directory conflicts with an existing file: " + parent);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private MinimalTransfer PlanMinimalTransfer(DeploymentProfile profile, string staging, CancellationToken ct)
    {
        var known = ReadMinimalPublishedFiles(profile);
        var retry = _iisAttempt is { RequiresFullRedeploy: true } && CanResumeMinimalTransfer(profile)
            ? ReadMinimalTransfer(profile, "pending.json") : null;
        var incoming = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(staging, file);
            if (MinimalMetadata(relative)) continue;
            if (MinimalProtected(profile, relative))
                throw new IOException("Publish output overlaps protected data: " + relative + ". Existing data was not modified.");
            var destination = DeploymentPathSafety.RelativeFile(profile.HostingRoot, relative);
            RequireMinimalParents(profile, destination);
            if (Directory.Exists(destination)) throw new IOException("Application file conflicts with an existing directory: " + relative);
            var producedHash = WorkspaceSynchronizer.Hash(file);
            incoming.Add(relative, producedHash);
            if (!ExistsRegularFile(destination)) continue;
            var actual = WorkspaceSynchronizer.Hash(destination);
            var preserved = (profile.PreserveProductionFiles ?? []).Contains(relative, StringComparer.OrdinalIgnoreCase);
            if (!preserved && actual != producedHash &&
                !(known.TryGetValue(relative, out var previousHash) && actual == previousHash) &&
                !(retry is not null && (string.Equals(retry.Writing, relative, StringComparison.OrdinalIgnoreCase) ||
                    retry.Incoming.TryGetValue(relative, out var retryHash) && actual == retryHash ||
                    retry.Existing.TryGetValue(relative, out var oldHash) && actual == oldHash)))
                throw new IOException("Application file ownership is not proven; file retained: " + relative +
                    ". Select explicit previous-deployment protection to adopt an older deployment safely.");
            existing.Add(relative, actual);
        }
        var retired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (retry is not null)
            foreach (var pair in retry.Incoming.Concat(retry.Retired)) known.TryAdd(pair.Key, pair.Value);
        foreach (var pair in known)
        {
            ct.ThrowIfCancellationRequested();
            if (incoming.ContainsKey(pair.Key) || MinimalMetadata(pair.Key) || MinimalProtected(profile, pair.Key) ||
                (profile.PreserveProductionFiles ?? []).Contains(pair.Key, StringComparer.OrdinalIgnoreCase)) continue;
            var file = DeploymentPathSafety.RelativeFile(profile.HostingRoot, pair.Key);
            if (ExistsRegularFile(file) && WorkspaceSynchronizer.Hash(file) == pair.Value) retired.Add(pair.Key, pair.Value);
        }
        if (retry?.Writing is { } interrupted && !incoming.ContainsKey(interrupted) &&
            !MinimalProtected(profile, interrupted) &&
            !(profile.PreserveProductionFiles ?? []).Contains(interrupted, StringComparer.OrdinalIgnoreCase))
        {
            var file = DeploymentPathSafety.RelativeFile(profile.HostingRoot, interrupted);
            if (ExistsRegularFile(file)) retired[interrupted] = WorkspaceSynchronizer.Hash(file);
        }
        return new(_iisAttempt!.Id, retry?.RecoveryOwner ?? _iisAttempt.Id, profile.ApplicationName,
            profile.SiteName, profile.AppPoolName, DeploymentPathSafety.Normalize(profile.HostingRoot), incoming, existing, retired);
    }

    private async Task TransferMinimalAsync(DeploymentProfile profile, string staging, MinimalTransfer plan, CancellationToken ct)
    {
        RequireOwnedIisTarget(profile, requireMutation: true);
        await RequireExclusivePhysicalTargetAsync(profile, ct);
        await WaitForAppPoolStoppedAsync(profile, ct);
        if (_initialProvisionPending is { } initial)
        {
            RequireInitialStaging(staging, ct);
            if (!_initialProvisionVerified || _initialProvisionSiteId is not long siteId)
                throw new IOException("Initial direct transfer requires the verified newly created target.");
            await VerifyOwnedInitialTargetAsync(profile, initial, siteId, autostart: false, requireStopped: true, ct);
            RequireEmptyInitialFolder(profile.HostingRoot);
        }
        var journal = MinimalTransferPath(profile, "pending.json");
        SaveMinimalTransfer(journal, plan); // durable ownership before any hosted write
        _minimalTransfer = plan;
        _minimalStaging = DeploymentPathSafety.Normalize(staging);
        IisStage("FILE_DEPLOY", "RUNNING");
        _filesChanged = true;
        _iisAttempt!.FilesChanged = true;
        File.WriteAllText(DeploymentPathSafety.RelativeFile(profile.HostingRoot, ".deployment-incomplete"), DateTime.UtcNow.ToString("O"));
        var entries = _v345CreatedStage is not null && PathsEqual(_v345CreatedStage, staging) && !ShouldRetainFastArtifact(staging)
            ? new List<PostSuccessArtifactCleanup.Entry>() : null;
        foreach (var pair in plan.Retired)
        {
            ct.ThrowIfCancellationRequested();
            var file = DeploymentPathSafety.RelativeFile(profile.HostingRoot, pair.Key);
            if (ExistsRegularFile(file) && WorkspaceSynchronizer.Hash(file) == pair.Value) File.Delete(file);
        }
        var copied = 0;
        foreach (var pair in plan.Incoming)
        {
            ct.ThrowIfCancellationRequested();
            RequireOwnedIisTarget(profile, requireMutation: true);
            if ((copied++ & 63) == 0) await WaitForAppPoolStoppedAsync(profile, ct);
            var source = DeploymentPathSafety.RelativeFile(staging, pair.Key);
            var destination = DeploymentPathSafety.RelativeFile(profile.HostingRoot, pair.Key);
            if (WorkspaceSynchronizer.Hash(source) != pair.Value) throw new IOException("Publish output changed during transfer: " + pair.Key);
            if (entries is not null) entries.Add(PostSuccessArtifactCleanup.Describe(staging, source, false));
            if (plan.Existing.TryGetValue(pair.Key, out var before))
            {
                if (!ExistsRegularFile(destination) || WorkspaceSynchronizer.Hash(destination) != before)
                    throw new IOException("Hosted file changed after transfer approval: " + pair.Key);
                if ((profile.PreserveProductionFiles ?? []).Contains(pair.Key, StringComparer.OrdinalIgnoreCase)) continue;
                if (before == pair.Value) continue;
            }
            else if (ExistsRegularFile(destination)) throw new IOException("Unapproved file appeared in hosting: " + pair.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            SaveMinimalTransfer(MinimalTransferPath(profile, "cursor.json"), new MinimalTransferCursor(plan.AttemptId, pair.Key));
            File.Copy(source, destination, overwrite: true);
            if (WorkspaceSynchronizer.Hash(destination) != pair.Value) throw new IOException("Application file transfer failed verification: " + pair.Key);
        }
        SaveMinimalTransfer(MinimalTransferPath(profile, "cursor.json"), new MinimalTransferCursor(plan.AttemptId, null));
        await WaitForAppPoolStoppedAsync(profile, ct);
        if (_browserActivation is null && _classicActivation is null)
            PreparePersistentKeyringConfiguration(profile, profile.HostingRoot);
        _minimalTransfer = plan;
        VerifyMinimalTransfer(profile);
        if (entries is not null)
        {
            // Directory metadata already belongs to the source copy operation;
            // heavy cleanup/hash work is still deferred until after SUCCESS.
            foreach (var directory in Directory.EnumerateDirectories(staging, "*", SearchOption.AllDirectories))
                entries.Add(PostSuccessArtifactCleanup.Describe(staging, directory, true));
            var marker = Path.Combine(staging, ".deployment-incomplete");
            if (ExistsRegularFile(marker)) entries.Add(PostSuccessArtifactCleanup.Describe(staging, marker, false));
            _v345StageEntries = entries;
            _v345DisposableStage = staging;
        }
        IisStage("FILE_DEPLOY", "PASS");
        _runner.Report("[DEPLOY] Direct transfer completed; no intermediate release copy or displaced previous folder was created. Unknown and persistent files were retained.");
    }

    private void VerifyMinimalTransfer(DeploymentProfile profile)
    {
        if (_minimalTransfer is not { } plan || _iisAttempt is not { IsDisposed: false, Resolved: false } || plan.AttemptId != _iisAttempt.Id)
            throw new IOException("Minimal transfer is not owned by the active attempt.");
        RequireMinimalIdentity(profile, plan);
        _iisAttempt.AssertTarget(profile.SiteName, profile.AppPoolName, profile.HostingRoot);
        foreach (var pair in plan.Incoming)
        {
            var file = DeploymentPathSafety.RelativeFile(profile.HostingRoot, pair.Key);
            if (MinimalMutableConfiguration(profile, pair.Key))
            {
                if (!ExistsRegularFile(file)) throw new IOException("Application configuration disappeared during deployment: " + pair.Key);
                continue;
            }
            if (!ExistsRegularFile(file) || WorkspaceSynchronizer.Hash(file) != pair.Value)
                throw new IOException("Activated application file differs from current publish: " + pair.Key);
        }
        if (_browserActivation is not null)
            RequireCurrentBrowserRelease(profile, profile.HostingRoot, staging: false, CancellationToken.None);
        if (_classicActivation is not null)
            RequireCurrentClassicRelease(profile, profile.HostingRoot, staging: false, CancellationToken.None);
    }

    private string MinimalFrontendHash(DeploymentProfile profile)
    {
        VerifyMinimalTransfer(profile);
        if (_minimalStaging is null) throw new IOException("Current publish source is unavailable.");
        return HashDirectory(Path.Combine(_minimalStaging, "wwwroot"));
    }

    private void CommitMinimalTransfer(DeploymentProfile profile)
    {
        if (_minimalTransfer is not { } plan || _iisAttempt is not { Resolved: true } || plan.AttemptId != _iisAttempt.Id) return;
        var files = new Dictionary<string, string>(plan.Incoming, StringComparer.OrdinalIgnoreCase);
        foreach (var relative in files.Keys.Where(x => MinimalMutableConfiguration(profile, x)).ToArray())
        {
            var file = DeploymentPathSafety.RelativeFile(profile.HostingRoot, relative);
            if (ExistsRegularFile(file)) files[relative] = WorkspaceSynchronizer.Hash(file);
        }
        plan = plan with { Incoming = files };
        SaveMinimalTransfer(MinimalTransferPath(profile, "current.json"), plan);
        File.Delete(MinimalTransferPath(profile, "pending.json"));
        File.Delete(MinimalTransferPath(profile, "cursor.json"));
    }
}
