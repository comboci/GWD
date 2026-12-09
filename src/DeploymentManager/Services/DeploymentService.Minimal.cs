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
        Dictionary<string, string> Existing, Dictionary<string, string> Retired, string? Writing = null, string[]? Unowned = null,
        string[]? ApprovedOverlay = null);
    private MinimalTransfer? _minimalTransfer;
    private string? _minimalStaging;
    private MinimalStagingSnapshot? _minimalStagingSnapshot;

    private void ReleaseMinimalStagingSnapshot()
    {
        var snapshot = _minimalStagingSnapshot;
        _minimalStagingSnapshot = null;
        snapshot?.Dispose();
    }
    private sealed record MinimalTransferCursor(string AttemptId, string? Writing);

    private bool UsesMinimalTransfer(DeploymentProfile profile) =>
        profile.TargetMode == "Local Server" && profile.DeploymentLayout == "Single Folder";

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
        if (plan.Unowned is not null && plan.Unowned.Any(name => !plan.Incoming.ContainsKey(name)))
            throw new IOException("Unowned file is outside the transfer inventory.");
        if (plan.ApprovedOverlay is not null && plan.ApprovedOverlay.Any(name =>
            !plan.Incoming.ContainsKey(name) || !plan.Existing.ContainsKey(name) ||
            plan.Incoming[name] == plan.Existing[name] ||
            (plan.Unowned ?? []).Contains(name, StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Approved overlay is outside the recorded changed application files.");
        if (plan.Writing is not null && !plan.Incoming.ContainsKey(plan.Writing))
            throw new IOException("Interrupted transfer does not identify a planned application file.");
    }

    private MinimalTransfer? ReadMinimalTransfer(DeploymentProfile profile, string file)
    {
        var path = MinimalTransferPath(profile, file);
        if (!SourceMetadata.OptionalFile(path)) return null;
        using var receipt = RecoveryReceiptLease<MinimalTransfer>.Open(path);
        var plan = receipt.Value;
        if (plan.Incoming is null || plan.Existing is null || plan.Retired is null)
            throw new IOException("Incomplete minimal transfer inventory.");
        plan = plan with
        {
            Incoming = new(plan.Incoming, StringComparer.OrdinalIgnoreCase),
            Existing = new(plan.Existing, StringComparer.OrdinalIgnoreCase),
            Retired = new(plan.Retired, StringComparer.OrdinalIgnoreCase)
        };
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
        var marker = ReadIncompletePayloadMarker(profile.HostingRoot);
        if (marker is not null && Guid.TryParseExact(marker, "N", out _) &&
            !string.Equals(marker, pending.AttemptId, StringComparison.Ordinal) &&
            !_iisAttempt.InheritsRecoveryOwner(marker)) return false;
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
        public string[]? Observations { get; set; }
    }

    // Only the already verified prior pending transfer and original initial
    // owner can carry forward the observed site ID. Never infer it from the
    // current live name alone.
    private long RequireResumedInitialSiteId(DeploymentProfile profile)
    {
        if (!CanResumeMinimalTransfer(profile) || !_iisAttempt!.HasOwnedPreTransferInitialRecovery(InitialRecoveryIntent(profile)))
            throw new IOException("Initial transfer retry has no matching original owner.");
        var pending = ReadMinimalTransfer(profile, "pending.json")
            ?? throw new IOException("Initial transfer retry receipt is missing.");
        var journal = DeploymentPathSafety.RelativeFile(Path.Combine(_appData.Root, "IisAttempts"), pending.AttemptId + ".json");
        using var receipt = RecoveryReceiptLease<MinimalAttemptJournal>.Open(journal);
        var previous = receipt.Value;
        if (previous.AttemptId != pending.AttemptId || previous.Resolved || !previous.FilesChanged ||
            previous.InheritedMarkers?.Values.Contains(pending.RecoveryOwner) != true)
            throw new IOException("Initial transfer retry journal changed.");
        return ReadInitialRetrySiteId(previous.Observations);
    }

    internal static long ReadInitialRetrySiteId(string[]? observations)
    {
        var ids = new HashSet<long>();
        foreach (var value in observations ?? [])
        {
            const string empty = "INITIAL_EMPTY_RECOVERY_VERIFIED siteId=";
            const string retry = "FAILED_INITIAL_STARTUP_RETRY_VERIFIED siteId=";
            const string suffix = "; backup policy unchanged";
            string? number = value.StartsWith(empty, StringComparison.Ordinal) && value.EndsWith(suffix, StringComparison.Ordinal)
                ? value[empty.Length..^suffix.Length]
                : value.StartsWith(retry, StringComparison.Ordinal) ? value[retry.Length..] : null;
            if (number is null) continue;
            if (!long.TryParse(number, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0)
                throw new IOException("Initial transfer retry has an invalid recorded site identity.");
            ids.Add(id);
        }
        if (ids.Count != 1) throw new IOException("Initial transfer retry has no unique recorded site ID.");
        return ids.Single();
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
            var unowned = new HashSet<string>(owned.Unowned ?? [], StringComparer.OrdinalIgnoreCase);
            return owned.Incoming.Where(x => !unowned.Contains(x.Key))
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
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

    // Ordinary Core publish always produces a fresh operation receipt. Detect
    // this specific historical collision before npm/MSBuild, without granting
    // permission to replace any existing file or inferring startup identity.
    private void CheckExistingReleaseReceiptBeforePublish(DeploymentProfile profile, CancellationToken ct)
    {
        if (!PreserveExistingIisConfiguration(profile) ||
            _iisAttempt is not { IsDisposed: false, Resolved: false, MutationStarted: false, RequiresFullRedeploy: false })
            return;
        ct.ThrowIfCancellationRequested();
        const string relative = "gwd-release-integrity.json";
        var file = DeploymentPathSafety.RelativeFile(profile.HostingRoot, relative);
        if ((profile.PreserveProductionFiles ?? []).Contains(relative, StringComparer.OrdinalIgnoreCase) ||
            MinimalProtected(profile, relative))
            throw new IOException("The GWD operation receipt must not be configured as a preserved production file. Review the project before publishing.");
        if (!ExistsRegularFile(file)) return;
        var known = ReadMinimalPublishedFiles(profile);
        if (known.TryGetValue(relative, out var previousHash) &&
            string.Equals(WorkspaceSynchronizer.Hash(file), previousHash, StringComparison.Ordinal))
            return;
        if (Protection.ExtendedSourceVerification || FullSha256Enabled || ExtendedReleaseEnabled)
            throw new IOException("The existing gwd-release-integrity.json has no matching ownership evidence under the selected verification policy. Resolve the ownership conflict before publishing; hosted files were not changed.");
        _runner.Report("[PREFLIGHT] Existing release receipt lacks matching ownership evidence. A matching application and explicit approval of the actual collision scope are required at activation; no overwrite was authorized.");
    }

    private static bool MinimalMetadata(string relative) =>
        new[] { ".deployment-incomplete", ".deployment-success", ".gwd-v345-cleanup-owner" }
            .Contains(relative, StringComparer.OrdinalIgnoreCase);

    private static bool MinimalMutableConfiguration(DeploymentProfile profile, string relative) =>
        new[] { "appsettings.json", "appsettings.Production.json" }.Contains(relative, StringComparer.OrdinalIgnoreCase) ||
        (profile.PreserveProductionFiles ?? []).Contains(relative, StringComparer.OrdinalIgnoreCase);

    private static bool MinimalPersistentFile(string relative) =>
        new[] { ".db", ".sqlite", ".sqlite3", ".mdf", ".ndf", ".ldf", ".mdb", ".accdb", ".ldb", ".laccdb", ".bak", ".pfx", ".p12", ".key" }
            .Contains(Path.GetExtension(relative), StringComparer.OrdinalIgnoreCase) ||
        relative.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || relative.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
        relative.EndsWith("-journal", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> MinimalProtectedDirectoryNames(DeploymentProfile profile) =>
        (profile.PreserveProductionDirectories ?? []).Concat(ConventionalPersistentDirectories)
            .Concat(ConventionalPersistentDirectories.Select(x => Path.Combine("wwwroot", x)));

    private static bool MinimalProtectedFile(DeploymentProfile profile, string relative, string path) =>
        MinimalPersistentFile(relative) ||
        (profile.DatabaseMode == DatabaseContract.Local && !string.IsNullOrWhiteSpace(profile.DatabaseFilePath) &&
            PathsEqual(path, profile.DatabaseFilePath));

    private static bool MinimalProtected(DeploymentProfile profile, string relative)
    {
        var path = DeploymentPathSafety.RelativeFile(profile.HostingRoot, relative);
        if (MinimalProtectedDirectoryNames(profile).Where(x => !string.IsNullOrWhiteSpace(x)).Any(x =>
            DeploymentPathSafety.Contains(DeploymentPathSafety.RelativeFile(profile.HostingRoot, x), path))) return true;
        return MinimalProtectedFile(profile, relative, path);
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

    private async Task<MinimalTransfer> PlanMinimalTransfer(DeploymentProfile profile, string staging, CancellationToken ct,
        Func<IReadOnlyList<string>, bool>? approveExistingOverlay)
    {
        using var timing = new ActivationPreparationTrace(_runner.Report, "TRANSFER_PLAN", "OWNERSHIP_CATALOG");
        using var hashes = new WorkspaceSynchronizer.SequentialHashReader();
        // The failed first install has no successful ownership catalog. Never
        // infer retirement rights for its destination-only files.
        var known = _failedInitialStartupRecovery is not null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) : ReadMinimalPublishedFiles(profile);
        var retry = _iisAttempt is { RequiresFullRedeploy: true } && CanResumeMinimalTransfer(profile)
            ? ReadMinimalTransfer(profile, "pending.json") : null;
        var incoming = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unowned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retryUnowned = new HashSet<string>(retry?.Unowned ?? [], StringComparer.OrdinalIgnoreCase);
        var approvedOverlay = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collisions = new List<string>();
        var sealedPlan = InitialStagingEvidenceForPlan(profile, staging);
        var sealedHashesReused = 0;
        MinimalStagingSnapshot? stagingSnapshot = null;
        try
        {
        timing.Next("PROTECTED_PATH_POLICY");
        var protectedPaths = new MinimalPlanningPaths(profile.HostingRoot, MinimalProtectedDirectoryNames(profile));
        var protectedPathChecks = 0;
        timing.Next("SOURCE_SNAPSHOT_CAPTURE");
        // Existing-target source hashes are held for this exact attempt. Initial
        // installs retain their independent sealed-staging verification path.
        if (sealedPlan is null)
            stagingSnapshot = MinimalStagingSnapshot.TryCapture(staging, MinimalMetadata,
                stream => hashes.Read(stream, ct), ct);
        timing.Next("INCOMING_AND_HOSTED_HASH_SCAN");
        var stagedFiles = stagingSnapshot?.Files ??
            Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                .Select(file => new MinimalStagingSnapshot.FileEntry(file, Path.GetRelativePath(staging, file))).ToArray();
        foreach (var stagedFile in stagedFiles)
        {
            ct.ThrowIfCancellationRequested();
            var file = stagedFile.Path;
            var relative = stagedFile.RelativePath;
            if (MinimalMetadata(relative)) continue;
            var (destination, protectedDirectory) = protectedPaths.Resolve(relative);
            protectedPathChecks++;
            if (protectedDirectory || MinimalProtectedFile(profile, relative, destination))
                throw new IOException("Publish output overlaps protected data: " + relative + ". Existing data was not modified.");
            RequireMinimalParents(profile, destination);
            if (Directory.Exists(destination)) throw new IOException("Application file conflicts with an existing directory: " + relative);
            // A sealed expected digest is not a current-byte observation.
            // Every file remains subject to path/ownership validation, and
            // this first-install route rehashes the complete sealed staging
            // tree before creating the transfer journal or writing live files.
            string producedHash;
            if (sealedPlan is not null)
            {
                _ = DeploymentPathSafety.RelativeFile(staging, relative);
                producedHash = sealedPlan.TakeHash(relative);
                sealedHashesReused++;
            }
            else if (stagingSnapshot is not null)
                producedHash = stagingSnapshot.Hash(relative);
            else producedHash = hashes.Read(file, ct);
            incoming.Add(relative, producedHash);
            if (!ExistsRegularFile(destination)) continue;
            var actual = hashes.Read(destination, ct);
            var preserved = (profile.PreserveProductionFiles ?? []).Contains(relative, StringComparer.OrdinalIgnoreCase);
            // An inherited explicit approval may complete only the same old-to-new
            // byte transition. It never grants permission to replace unrelated bytes.
            var inheritedApproval = !preserved && retry is not null &&
                (retry.ApprovedOverlay ?? []).Contains(relative, StringComparer.OrdinalIgnoreCase) &&
                retry.Existing.TryGetValue(relative, out var approvedBefore) && actual == approvedBefore &&
                retry.Incoming.TryGetValue(relative, out var approvedAfter) && producedHash == approvedAfter;
            if (inheritedApproval) approvedOverlay.Add(relative);
            var verifiedOwner = known.TryGetValue(relative, out var previousHash) && actual == previousHash ||
                retry is not null && !retryUnowned.Contains(relative) &&
                retry.Incoming.TryGetValue(relative, out var retryHash) && actual == retryHash ||
                inheritedApproval;
            if (!verifiedOwner)
            {
                if (!preserved && actual != producedHash) collisions.Add(relative);
                else unowned.Add(relative);
            }
            existing.Add(relative, actual);
        }
        sealedPlan?.RequireComplete();
        _runner.Report($"[PERF][TRANSFER_PLAN] incoming_files={incoming.Count}; hosted_files_hashed={existing.Count}; collisions={collisions.Count}; sealed_expected_hashes_reused={sealedHashesReused}");
        timing.Next("OVERLAY_REVIEW");
        // A saved dedicated IIS application can be updated without an old GWD
        // ownership catalog. Only a genuine, explicitly approved overlap may be
        // replaced. No unmatched file is adopted or authorized for retirement.
        if (collisions.Count > 0)
        {
            if (approveExistingOverlay is null || !PreserveExistingIisConfiguration(profile) ||
                _browserActivation is not null || _classicActivation is not null ||
                _iisAttempt is not { IsDisposed: false, Resolved: false, MutationStarted: false } ||
                (_iisAttempt.RequiresFullRedeploy && _failedInitialStartupRecovery is null) ||
                Protection.ExtendedSourceVerification || FullSha256Enabled || ExtendedReleaseEnabled ||
                _v345CreatedStage is null || !PathsEqual(_v345CreatedStage, staging) || !HasIncompletePayload(staging))
                throw new IOException("Application file ownership is not proven; existing file retained: " + collisions[0]);
            await RequireExclusivePhysicalTargetAsync(profile, ct);
            var previousApplication = PublishedWebApplication.Inspect(profile.HostingRoot);
            var nextApplication = PublishedWebApplication.Inspect(staging);
            if (!string.Equals(previousApplication.ApplicationBinary, nextApplication.ApplicationBinary, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Existing IIS application startup entry differs from the current publish; no overlapping files were replaced.");
            collisions.Sort(StringComparer.OrdinalIgnoreCase);
            ct.ThrowIfCancellationRequested();
            if (!approveExistingOverlay(collisions.AsReadOnly()))
                throw new IOException("Application overlay not approved; existing hosted files were not changed.");
            ct.ThrowIfCancellationRequested();
            await RequireExclusivePhysicalTargetAsync(profile, ct);
            _iisAttempt.Observe("EXPLICIT_EXISTING_APPLICATION_OVERLAY_APPROVED count=" + collisions.Count);
            approvedOverlay.UnionWith(collisions);
        }
        timing.Next("RETIREMENT_HASH_SCAN");
        var retired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // A legacy cursor identifies an interrupted write, not the contents of
        // the destination. Never adopt arbitrary bytes or retire a file merely
        // because its name appears in that cursor or the previous overlay plan.
        var candidates = known.AsEnumerable();
        if (retry is not null) candidates = candidates.Concat(retry.Incoming.Where(x => !retryUnowned.Contains(x.Key))).Concat(retry.Retired);
        foreach (var candidate in candidates.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var relative = candidate.Key;
            if (incoming.ContainsKey(relative) || MinimalMetadata(relative)) continue;
            var (file, protectedDirectory) = protectedPaths.Resolve(relative);
            protectedPathChecks++;
            if (protectedDirectory || MinimalProtectedFile(profile, relative, file) ||
                MinimalMutableConfiguration(profile, relative)) continue;
            if (!ExistsRegularFile(file)) continue;
            var actual = hashes.Read(file, ct);
            if (candidate.Any(x => x.Value == actual)) retired.Add(relative, actual);
        }
        var result = new MinimalTransfer(_iisAttempt!.Id, retry?.RecoveryOwner ?? _failedInitialStartupRecovery?.Owner ?? _iisAttempt.Id, profile.ApplicationName,
            profile.SiteName, profile.AppPoolName, DeploymentPathSafety.Normalize(profile.HostingRoot), incoming, existing, retired,
            Unowned: unowned.ToArray(), ApprovedOverlay: approvedOverlay.ToArray());
        _runner.Report($"[PERF][TRANSFER_PLAN] retirement_candidates={retired.Count}; protected_unowned={unowned.Count}; full_hash_reads={hashes.FilesRead}; logical_hash_bytes={hashes.BytesRead}");
        _runner.Report($"[PERF][TRANSFER_PLAN] protected_directory_resolutions={protectedPaths.DirectoryCount}; fresh_destination_path_checks={protectedPathChecks}; policy_scope=planning_only");
        var snapshotMode = sealedPlan is not null ? "sealed_initial_install_not_required" :
            stagingSnapshot is null ? "unavailable_full_rehash_fallback" : "locked_current_attempt";
        _runner.Report($"[PERF][TRANSFER_PLAN] source_snapshot={snapshotMode}; source_snapshot_files={stagingSnapshot?.LockedFileCount ?? 0}; source_snapshot_directories={stagingSnapshot?.DirectoryCount ?? 0}; source_snapshot_hash_files={stagingSnapshot?.HashedFileCount ?? 0}; source_snapshot_hash_bytes={stagingSnapshot?.HashedBytes ?? 0}");
        ReleaseMinimalStagingSnapshot();
        _minimalStagingSnapshot = stagingSnapshot;
        stagingSnapshot = null;
        timing.Complete();
        return result;
        }
        finally { stagingSnapshot?.Dispose(); }
    }

    private static long EstimateMinimalTransferBytes(DeploymentProfile profile, string staging, MinimalTransfer plan, CancellationToken ct)
    {
        long growth = 0, largestOld = 0;
        var preserved = new HashSet<string>(profile.PreserveProductionFiles ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan.Incoming)
        {
            ct.ThrowIfCancellationRequested();
            long old = 0;
            if (plan.Existing.TryGetValue(item.Key, out var previous))
            {
                if (previous == item.Value || preserved.Contains(item.Key)) continue;
                old = new FileInfo(DeploymentPathSafety.RelativeFile(plan.Target, item.Key)).Length;
            }
            var next = DeploymentCapacityGuard.EstimateFileCopyBytes(DeploymentPathSafety.RelativeFile(staging, item.Key));
            growth = checked(growth + Math.Max(0, next - old));
            largestOld = Math.Max(largestOld, Math.Min(old, next));
        }
        return checked(growth + largestOld);
    }

    private static bool MinimalTransferIsReadOnly(bool hasExisting, string? before, string expected, bool preserved) =>
        hasExisting && (preserved || string.Equals(before, expected, StringComparison.Ordinal));

    private void RequireMinimalStagingInventory(string staging, MinimalTransfer plan, CancellationToken ct)
    {
        // Snapshot and fallback share the same exact planned file set. The
        // snapshot additionally knows every original directory. This is a
        // namespace check, not a substitute for the mandatory byte proofs.
        if (_minimalStagingSnapshot is { } snapshot)
            snapshot.RequireCurrentInventory(staging, plan.Incoming.Keys, MinimalMetadata, ct);
        else
            MinimalStagingSnapshot.RequireInventory(staging, plan.Incoming.Keys, null, MinimalMetadata, ct);
    }

    private async Task TransferMinimalAsync(DeploymentProfile profile, string staging, MinimalTransfer plan, CancellationToken ct)
    {
        using var timing = new ActivationPreparationTrace(_runner.Report, "FILE_TRANSFER", "PRE_TRANSFER_SAFETY");
        using var hashes = new WorkspaceSynchronizer.SequentialHashReader();
        RequireOwnedIisTarget(profile, requireMutation: true);
        await RequireExclusivePhysicalTargetAsync(profile, ct);
        await WaitForAppPoolStoppedAsync(profile, ct);
        if (_initialProvisionPending is { } initial)
        {
            RequireInitialStaging(staging, ct, "PRE_TRANSFER");
            if (!_initialProvisionVerified || _initialProvisionSiteId is not long siteId)
                throw new IOException("Initial direct transfer requires the verified newly created target.");
            await VerifyOwnedInitialTargetAsync(profile, initial, siteId, autostart: false, requireStopped: true, ct);
            RequireEmptyInitialFolder(profile.HostingRoot);
        }
        // STOP is a distinct mutation boundary. Re-resolve the current
        // protection roots; do not carry the planning snapshot across it.
        // Incoming destinations below still receive fresh path/byte checks.
        var transferProtection = new MinimalPlanningPaths(profile.HostingRoot, MinimalProtectedDirectoryNames(profile));
        timing.Next("CURRENT_STAGING_INVENTORY");
        RequireMinimalStagingInventory(staging, plan, ct);
        timing.Next("DURABLE_TRANSFER_JOURNAL");
        var journal = MinimalTransferPath(profile, "pending.json");
        SaveMinimalTransfer(journal, plan); // durable ownership before any hosted write
        _minimalTransfer = plan;
        _minimalStaging = DeploymentPathSafety.Normalize(staging);
        IisStage("FILE_DEPLOY", "RUNNING");
        _filesChanged = true;
        _iisAttempt!.FilesChanged = true;
        var incomplete = DeploymentPathSafety.RelativeFile(profile.HostingRoot, ".deployment-incomplete");
        var markerBytes = Encoding.UTF8.GetBytes(plan.AttemptId);
        using (var marker = new FileStream(incomplete, _iisAttempt.RequiresFullRedeploy ? FileMode.Create : FileMode.CreateNew,
            FileAccess.Write, FileShare.None))
        {
            marker.Write(markerBytes);
            marker.Flush(true);
        }
        RecordMinimalWrite(incomplete, Convert.ToHexString(SHA256.HashData(markerBytes)));
        var entries = _v345CreatedStage is not null && PathsEqual(_v345CreatedStage, staging) && !ShouldRetainFastArtifact(staging)
            ? new List<PostSuccessArtifactCleanup.Entry>() : null;
        timing.Next("RETIREMENT");
        var retiredCount = 0;
        foreach (var pair in plan.Retired)
        {
            ct.ThrowIfCancellationRequested();
            RequireOwnedIisTarget(profile, requireMutation: true);
            if ((retiredCount++ & 63) == 0) await WaitForAppPoolStoppedAsync(profile, ct);
            var file = DeploymentPathSafety.RelativeFile(profile.HostingRoot, pair.Key);
            if (MinimalMetadata(pair.Key) || MinimalProtected(profile, pair.Key) || MinimalMutableConfiguration(profile, pair.Key))
                throw new IOException("Retirement plan contains a protected file: " + pair.Key);
            if (!ExistsRegularFile(file)) continue;
            if (hashes.Read(file, ct) != pair.Value)
                throw new IOException("Retired application file changed after approval; file retained: " + pair.Key);
            File.Delete(file);
            RecordMinimalWrite(file, null);
        }
        timing.Next("INCOMING_FILES");
        var copied = 0;
        var written = 0;
        var unchanged = 0;
        var preservedCount = 0;
        var batchChecks = 0;
        var writeChecks = 0;
        var sourceSnapshotReuses = 0;
        var sourceRehashes = 0;
        var preservedFiles = new HashSet<string>(profile.PreserveProductionFiles ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var pair in plan.Incoming)
        {
            ct.ThrowIfCancellationRequested();
            var hasExisting = plan.Existing.TryGetValue(pair.Key, out var before);
            var preserve = preservedFiles.Contains(pair.Key);
            var readOnly = MinimalTransferIsReadOnly(hasExisting, before, pair.Value, preserve);
            // Keep the existing fresh STOP boundary every 64 incoming entries.
            // Read-only entries need no repeated write authorization between
            // boundaries, but both source and hosted bytes are still read.
            if ((copied++ & 63) == 0)
            {
                RequireOwnedIisTarget(profile, requireMutation: true);
                await WaitForAppPoolStoppedAsync(profile, ct);
                batchChecks++;
            }
            // Every changed/new entry still obtains a fresh owned marker proof
            // before any filesystem mutation, including a temporary file.
            if (!readOnly)
            {
                RequireOwnedIisTarget(profile, requireMutation: true);
                writeChecks++;
            }
            var source = DeploymentPathSafety.RelativeFile(staging, pair.Key);
            var (destination, protectedDirectory) = transferProtection.Resolve(pair.Key);
            if (protectedDirectory || MinimalProtectedFile(profile, pair.Key, destination))
                throw new IOException("Incoming file overlaps protected data during transfer: " + pair.Key);
            if (entries is not null) entries.Add(PostSuccessArtifactCleanup.Describe(staging, source, false));
            if (hasExisting)
            {
                if (!ExistsRegularFile(destination))
                    throw new IOException("Hosted file disappeared after transfer approval: " + pair.Key);
                if (readOnly)
                {
                    // There is no replacement boundary for unchanged or
                    // preserved files; their fresh hosted proof stays here.
                    if (hashes.Read(destination, ct) != before)
                        throw new IOException("Hosted file changed after transfer approval: " + pair.Key);
                    if (_minimalStagingSnapshot is { } snapshot)
                    {
                        if (!string.Equals(snapshot.Hash(pair.Key), pair.Value, StringComparison.Ordinal))
                            throw new IOException("Locked publish snapshot differs from the approved transfer plan: " + pair.Key);
                        sourceSnapshotReuses++;
                    }
                    else
                    {
                        if (hashes.Read(source, ct) != pair.Value)
                            throw new IOException("Publish output changed during transfer: " + pair.Key);
                        sourceRehashes++;
                    }
                    if (preserve) preservedCount++; else unchanged++;
                    continue;
                }
            }
            else if (ExistsRegularFile(destination)) throw new IOException("Unapproved file appeared in hosting: " + pair.Key);
            // Changed files: verify the temporary copy against the plan, then
            // read the old hosted bytes immediately before live replacement.
            // Do not read those same old bytes a second time before preparing
            // the private temporary file. No live overwrite occurs on drift.
            if (_minimalStagingSnapshot is { } sourceSnapshot)
            {
                var input = sourceSnapshot.OpenReadForCopy(pair.Key);
                await ReplaceMinimalFileAsync(profile, input, destination, pair.Value,
                    plan.Existing.TryGetValue(pair.Key, out var previous) ? previous : null, ct, recordWrite: true, hashReader: hashes);
                sourceSnapshotReuses++;
            }
            else
            {
                using var input = File.OpenRead(source);
                await ReplaceMinimalFileAsync(profile, input, destination, pair.Value,
                    plan.Existing.TryGetValue(pair.Key, out var previous) ? previous : null, ct, recordWrite: true, hashReader: hashes);
            }
            written++;
        }
        _runner.Report($"[PERF][FILE_TRANSFER] incoming_batch_checks={batchChecks}; incoming_write_checks={writeChecks}; read_only_entries={unchanged + preservedCount}; source_snapshot_reused={sourceSnapshotReuses}; source_rehashes={sourceRehashes}; full_hash_reads={hashes.FilesRead}; logical_hash_bytes={hashes.BytesRead}");
        timing.Next("FINAL_STOP_AND_KEYRING");
        // Each live file is either its approved old version or the complete
        // new version. The durable pending plan suffices for retry; no
        // per-file cursor can grant permission to overwrite unknown bytes.
        RequireOwnedIisTarget(profile, requireMutation: true);
        await WaitForAppPoolStoppedAsync(profile, ct);
        if (_browserActivation is null && _classicActivation is null)
            PreparePersistentKeyringConfiguration(profile, profile.HostingRoot);
        _minimalTransfer = plan;
        timing.Next("FINAL_STAGING_INVENTORY");
        RequireMinimalStagingInventory(staging, plan, ct);
        timing.Next("FINAL_BYTE_VERIFICATION");
        VerifyMinimalTransfer(profile);
        timing.Next("CLEANUP_INVENTORY");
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
        timing.Complete();
        _runner.Report("[DEPLOY] Direct transfer completed; no intermediate release copy or displaced previous folder was created. Unknown and persistent files were retained.");
        _runner.Report($"[DEPLOY] Transferred={written}; unchanged={unchanged}; explicitly preserved={preservedCount}; retired candidates={plan.Retired.Count}.");
    }

    private async Task ReplaceMinimalFileAsync(DeploymentProfile profile, Stream input, string destination,
        string expected, string? previous, CancellationToken ct, bool recordWrite = false,
        WorkspaceSynchronizer.SequentialHashReader? hashReader = null)
    {
        // Reuse scratch resources and include these mandatory reads in the
        // incoming transfer counters. Rollback callers still get an independent
        // reader, with the same byte checks and no digest cache.
        using var ownedHashes = hashReader is null ? new WorkspaceSynchronizer.SequentialHashReader() : null;
        var hashes = hashReader ?? ownedHashes!;
        RequireMinimalParents(profile, destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        // Same-directory temporary file; never truncate the live file in place.
        // An interrupted process can leave an unknown temp file, which is not
        // authorized for automatic deletion by a future deployment.
        var temporary = DeploymentPathSafety.Normalize(Path.Combine(Path.GetDirectoryName(destination)!,
            ".gwd-transfer-" + Guid.NewGuid().ToString("N") + ".tmp"));
        var created = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                await input.CopyToAsync(output, ct);
                output.Flush(flushToDisk: true);
            }
            if (hashes.Read(temporary, ct) != expected)
                throw new IOException("Temporary file differs from approved publish bytes: " + destination);
            for (var retry = 0; ; retry++)
            {
                ct.ThrowIfCancellationRequested();
                RequireOwnedIisTarget(profile, requireMutation: true);
                DeploymentPathSafety.Normalize(destination);
                try
                {
                    if (previous is null)
                    {
                        // Non-overwriting rename rejects a concurrently appearing file.
                        File.Move(temporary, destination, overwrite: false);
                    }
                    else
                    {
                        if (!ExistsRegularFile(destination) || hashes.ReadForReplacement(destination, ct) != previous)
                            throw new IOException("Hosted file changed before replacement: " + destination);
                        // Preserve the original security metadata, without a second backup.
                        File.Replace(temporary, destination, null, ignoreMetadataErrors: false);
                    }
                    break;
                }
                catch (IOException ex) when (retry < 4 && ((ex.HResult & 0xFFFF) is 32 or 33) && File.Exists(temporary))
                {
                    // A stopped IIS worker or scanner may briefly retain a file handle.
                    // Retry only sharing/lock violations, rechecking ownership and old bytes.
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * (retry + 1)), ct);
                }
            }
            created = false;
            if (recordWrite) RecordMinimalWrite(destination, expected);
            // After a live rename, finish its readback even if cancellation
            // arrived meanwhile, as in the original replacement contract.
            if (hashes.Read(destination, CancellationToken.None) != expected)
                throw new IOException("Activated application file differs from publish: " + destination);
        }
        finally
        {
            if (created)
            {
                try { File.Delete(DeploymentPathSafety.Normalize(temporary)); }
                catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Retain unfinished minimal transfer temporary file"); } catch { } }
            }
        }
    }

    private void VerifyMinimalTransfer(DeploymentProfile profile)
    {
        if (_minimalTransfer is not { } plan || _iisAttempt is not { IsDisposed: false, Resolved: false } || plan.AttemptId != _iisAttempt.Id)
            throw new IOException("Minimal transfer is not owned by the active attempt.");
        RequireMinimalIdentity(profile, plan);
        _iisAttempt.AssertTarget(profile.SiteName, profile.AppPoolName, profile.HostingRoot);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var hashes = new WorkspaceSynchronizer.SequentialHashReader();
        foreach (var pair in plan.Incoming)
        {
            var file = DeploymentPathSafety.RelativeFile(profile.HostingRoot, pair.Key);
            if (MinimalMutableConfiguration(profile, pair.Key))
            {
                if (!ExistsRegularFile(file)) throw new IOException("Application configuration disappeared during deployment: " + pair.Key);
                continue;
            }
            if (!ExistsRegularFile(file) || hashes.Read(file, CancellationToken.None) != pair.Value)
                throw new IOException("Activated application file differs from current publish: " + pair.Key);
        }
        foreach (var relative in plan.Retired.Keys)
            if (ExistsRegularFile(DeploymentPathSafety.RelativeFile(profile.HostingRoot, relative)))
                throw new IOException("Retired application file is still present: " + relative);
        if (_browserActivation is not null)
            RequireCurrentBrowserRelease(profile, profile.HostingRoot, staging: false, CancellationToken.None);
        if (_classicActivation is not null)
            RequireCurrentClassicRelease(profile, profile.HostingRoot, staging: false, CancellationToken.None);
        _runner.Report($"[PERF][TRANSFER_VERIFY] mandatory_ownership=true; full_hash_reads={hashes.FilesRead}; logical_hash_bytes={hashes.BytesRead}; elapsed_ms={watch.ElapsedMilliseconds}");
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
        // Approval is only pending-attempt authority, not a future ownership exemption.
        plan = plan with { Incoming = files, ApprovedOverlay = null };
        SaveMinimalTransfer(MinimalTransferPath(profile, "current.json"), plan);
        File.Delete(MinimalTransferPath(profile, "pending.json"));
        File.Delete(MinimalTransferPath(profile, "cursor.json"));
    }
}
