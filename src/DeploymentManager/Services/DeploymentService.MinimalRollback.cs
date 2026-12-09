using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private FileStream? _undoStream;
    private ZipArchive? _undoArchive;
    private string? _undoFolder;
    private PostSuccessArtifactCleanup.Entry? _undoFile;
    private string? _previousPayload;
    public string? RetainedPreviousDeployment => KeepPreviousDeploymentEnabled ? _previousPayload : null;
    private readonly Dictionary<string, string> _originalFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _installedFiles = new(StringComparer.OrdinalIgnoreCase);
    private bool _canUndoMinimal;

    private sealed class DeploymentAttemptLease(DeploymentService service, IisDeploymentAttempt attempt) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                if (ReferenceEquals(service._iisAttempt, attempt))
                {
                    try { service.ReleaseMinimalStagingSnapshot(); }
                    finally { service.CloseMinimalUndo(); }
                }
            }
            finally { attempt.Dispose(); }
        }
    }

    private void CloseMinimalUndo()
    {
        try { _undoArchive?.Dispose(); }
        finally
        {
            _undoStream?.Dispose();
            _undoArchive = null;
            _undoStream = null;
            _undoFolder = null;
            _undoFile = null;
            _previousPayload = null;
            _canUndoMinimal = false;
            _originalFiles.Clear();
            _installedFiles.Clear();
        }
    }

    private async Task<string> PrivatePreviousRootAsync(DeploymentProfile profile, CancellationToken ct)
    {
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(profile.DeploymentRoot, "PreviousDeployments"));
        RecoveryPointContract.RequireSeparateFromProject(profile, root);
        foreach (var other in ProjectStorage.BackupLocations(profile)) DeploymentPathSafety.RequireSeparate(root, other);
        await RequireRecoveryRootOutsideIisAsync(root, ct);
        if (!Directory.Exists(root))
        {
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            foreach (var type in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(type, null), FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(root).Create(acl);
        }
        RequirePrivateRecoveryDirectory(root, await ResolvePoolSidAsync(profile, ct));
        return root;
    }

    private async Task PrepareMinimalUndoAsync(DeploymentProfile profile, MinimalTransfer plan, CancellationToken ct)
    {
        if ((!KeepPreviousDeploymentEnabled && !AutomaticRollbackEnabled) || _initialProvisionPending is not null ||
            _iisAttempt!.RequiresFullRedeploy || !Directory.EnumerateFileSystemEntries(plan.Target).Any()) return;

        if (_activeRollbackFolder is null && _currentRecoveryPoint is { } point && _currentRecoveryPointManifestSha is { } digest)
            _previousPayload = ReadRecoveryApplication(profile, point, digest, plan.AttemptId, plan.Target, ct).Folder;

        if (KeepPreviousDeploymentEnabled)
        {
            var root = await PrivatePreviousRootAsync(profile, ct);
            var prior = DeploymentPathSafety.RelativeFile(root, plan.AttemptId);
            if (_activeRollbackFolder is { } backup)
            {
                _ = RequireCompleteRollback(profile, backup, plan.Target, out var backupPayload);
                RecoveryPointContract.WriteComplete(prior + ".previous.json", new { plan.AttemptId, plan.Project, plan.Site,
                    plan.Pool, plan.Target, Folder = backup, ManifestSha256 = _activeRollbackManifestSha });
                _previousPayload = backupPayload;
            }
            else if (_previousPayload is not null)
            {
                RecoveryPointContract.WriteComplete(prior + ".previous.json", new { plan.AttemptId, plan.Project, plan.Site,
                    plan.Pool, plan.Target, Folder = _currentRecoveryPoint, ManifestSha256 = _currentRecoveryPointManifestSha });
            }
            else
            {
                DeploymentCapacityGuard.Check(prior, DeploymentCapacityGuard.EstimateCopyBytes(plan.Target, ct), null, 0);
                var inventory = CaptureRecoveryInventory(plan.Target, ct);
                BackupIntegrity.CopyNewTree(plan.Target, prior, ct);
                VerifyRecoveryInventory(prior, inventory, ct);
                VerifyRecoveryInventory(plan.Target, inventory, ct);
                RecoveryPointContract.WriteComplete(prior + ".complete.json", new RecoveryBackup(plan.AttemptId, plan.Target,
                    inventory, Guid.NewGuid().ToString("N"), plan.Project, DateTime.UtcNow));
                _previousPayload = prior;
            }
            ReportIis("[DEPLOY] Previous deployment retained: " + _previousPayload);
        }
        if (!AutomaticRollbackEnabled) return;
        if (_previousPayload is null && _activeRollbackFolder is { } catalog)
        {
            _ = RequireCompleteRollback(profile, catalog, plan.Target, out var payload);
            _previousPayload = payload;
        }
        var candidates = new HashSet<string>(plan.Retired.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan.Existing)
            if (item.Value != plan.Incoming[item.Key] && !MinimalMutableConfiguration(profile, item.Key))
                candidates.Add(item.Key);
        // Configuration writers and commit markers can change after file activation.
        candidates.UnionWith(["appsettings.json", "appsettings.Production.json", ".deployment-success"]);
        if (_previousPayload is null)
        {
            var root = await PrivatePreviousRootAsync(profile, ct);
            var folder = DeploymentPathSafety.RelativeFile(root, Path.Combine("Staging", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss",
                System.Globalization.CultureInfo.InvariantCulture) + "-" + plan.AttemptId));
            if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException("Rollback work folder already exists.");
            Directory.CreateDirectory(folder);
            RequirePrivateRecoveryDirectory(folder, await ResolvePoolSidAsync(profile, ct));
            _undoFolder = folder;
            var path = DeploymentPathSafety.RelativeFile(folder, "previous-files.zip");
            var bytes = candidates.Select(name => DeploymentPathSafety.RelativeFile(plan.Target, name))
                .Where(ExistsRegularFile).Sum(DeploymentCapacityGuard.EstimateFileCopyBytes);
            DeploymentCapacityGuard.Check(root, bytes, null, 0);
            _undoStream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }
        using (var writer = _undoStream is null ? null : new ZipArchive(_undoStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var file = DeploymentPathSafety.RelativeFile(plan.Target, name);
                if (!ExistsRegularFile(file)) continue;
                var hash = WorkspaceSynchronizer.Hash(file);
                if ((plan.Existing.TryGetValue(name, out var existing) && existing != hash) ||
                    (plan.Retired.TryGetValue(name, out var retired) && retired != hash))
                    throw new IOException("Hosted file changed before rollback preparation: " + name);
                if (writer is not null)
                {
                    using var input = File.OpenRead(file);
                    using var output = writer.CreateEntry(name.Replace(Path.DirectorySeparatorChar, '/'), CompressionLevel.NoCompression).Open();
                    await input.CopyToAsync(output, ct);
                }
                else if (WorkspaceSynchronizer.Hash(DeploymentPathSafety.RelativeFile(_previousPayload!, name)) != hash)
                    throw new IOException("Previous payload differs from the stopped application: " + name);
                _originalFiles.Add(name, hash);
            }
        }
        if (_undoStream is not null)
        {
            _undoStream.Flush(true);
            var path = _undoStream.Name;
            _undoStream.Dispose();
            _undoStream = File.OpenRead(DeploymentPathSafety.Normalize(path));
            _undoFile = PostSuccessArtifactCleanup.Describe(_undoFolder!, path, false);
            _undoArchive = new ZipArchive(_undoStream, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var item in _originalFiles)
            {
                using var input = OpenPreviousFile(item.Key);
                if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input)) != item.Value)
                    throw new IOException("Rollback material verification failed: " + item.Key);
            }
        }
        if (_undoFolder is not null) _iisAttempt.Observe("MINIMAL_ROLLBACK_MATERIAL path=" + _undoFolder);
        _canUndoMinimal = true;
    }

    private void RegisterMinimalUndoCleanup(DeploymentProfile profile, string active)
    {
        if (_undoFolder is null || _undoFile is null || _iisAttempt is not { IsDisposed: false, Resolved: true } ||
            !_iisAttempt.RecoveryMarkersClearedForCleanup()) return;
        PostSuccessArtifactCleanup.Enqueue(_appData.Root, Path.GetDirectoryName(_undoFolder)!, _undoFolder,
            "ConsumedStaging", [_undoFile], CleanupProtectedPaths(profile).Append(active).ToArray(), active, 0,
            _iisAttempt.ClearedRecoveryMarkerPathsForCleanup());
    }

    private Stream OpenPreviousFile(string name) => _previousPayload is not null
        ? File.OpenRead(DeploymentPathSafety.RelativeFile(_previousPayload, name))
        : _undoArchive?.GetEntry(name.Replace(Path.DirectorySeparatorChar, '/'))?.Open() ?? throw new IOException("Missing rollback material: " + name);

    private void RecordMinimalWrite(string path, string? contentHash)
    {
        if (_canUndoMinimal && _minimalTransfer is { } plan && DeploymentPathSafety.Contains(plan.Target, path))
            _installedFiles[Path.GetRelativePath(plan.Target, path)] = contentHash;
    }

    private async Task UndoMinimalTransferAsync(DeploymentProfile profile, MinimalTransfer plan)
    {
        RequireMinimalIdentity(profile, plan);
        if (_iisAttempt is not { IsDisposed: false, Resolved: false } || _iisAttempt.Id != plan.AttemptId)
            throw new IOException("Rollback material does not belong to the current deployment.");
        RequireOwnedIisTarget(profile, requireMutation: true);
        await RequireExclusivePhysicalTargetAsync(profile, CancellationToken.None);
        foreach (var pair in _installedFiles.Reverse())
        {
            var path = DeploymentPathSafety.RelativeFile(plan.Target, pair.Key);
            var actual = ExistsRegularFile(path) ? WorkspaceSynchronizer.Hash(path) : null;
            _originalFiles.TryGetValue(pair.Key, out var original);
            if (actual == original) continue;
            if (actual != pair.Value || Directory.Exists(path) || MinimalProtected(profile, pair.Key))
                throw new IOException("Rollback retained externally changed or protected content: " + pair.Key);
            RequireOwnedIisTarget(profile, requireMutation: true);
            if (original is null) File.Delete(path);
            else
            {
                using var input = OpenPreviousFile(pair.Key);
                await ReplaceMinimalFileAsync(profile, input, path, original, actual, CancellationToken.None);
            }
        }
        var expected = new Dictionary<string, string>(plan.Existing, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in plan.Retired) expected[pair.Key] = pair.Value;
        foreach (var pair in _originalFiles) expected[pair.Key] = pair.Value;
        foreach (var name in expected.Keys.Union(plan.Incoming.Keys, StringComparer.OrdinalIgnoreCase)
            .Union(_installedFiles.Keys, StringComparer.OrdinalIgnoreCase))
        {
            var path = DeploymentPathSafety.RelativeFile(plan.Target, name);
            var observed = ExistsRegularFile(path) ? WorkspaceSynchronizer.Hash(path) : null;
            expected.TryGetValue(name, out var before);
            if (observed != before)
                throw new IOException("Previous file state could not be verified; recovery remains open: " + name);
        }
        if (HasIncompletePayload(plan.Target))
            throw new IOException("Incomplete marker remains after file rollback; recovery ownership retained.");
        await RestoreOriginalIisStatesAsync(profile);
        if (_advancedHealthCheckForAttempt && _initialIisStates is { Site: "Started", Pool: "Started" })
        {
            var health = await HealthCheckAsync(profile, CancellationToken.None);
            if (!health.Ok) throw new IOException("Previous files restored; previous runtime verification failed: " + health.Detail);
        }
        IisStage("COMMIT", "ROLLED_BACK");
        _iisAttempt!.RecordRecovery("OWNED_APPLICATION_FILES_RESTORED / ORIGINAL_IIS_STATES_VERIFIED / DATABASE_DATA_RETAINED");
        ResolveIisAttempt();
        if (_iisAttempt.RecoveryMarkersClearedForCleanup())
        {
            File.Delete(MinimalTransferPath(profile, "pending.json"));
            File.Delete(MinimalTransferPath(profile, "cursor.json"));
        }
    }
}
