using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private async Task CaptureApplicationBackupAsync(DeploymentProfile profile, string source, string folder, CancellationToken ct)
    {
        if (_activeRollbackFolder is not null) throw new IOException("This attempt already completed its application backup.");
        await PrepareLegacyFileBackupRootAsync(profile, GetApplicationBackupRoot(profile), ct);
        var sid = await ResolvePoolSidAsync(profile, ct);
        var attempt = _iisAttempt!.Id;
        string? pointId = null;
        Dictionary<string, string> inventory;
        if (_currentRecoveryPoint is { } point)
        {
            using var receipt = OpenRecoveryPoint(profile, point, _currentRecoveryPointManifestSha);
            if (receipt.Value.Attempt != attempt || !PathsEqual(receipt.Value.PreviousPhysicalPath, source))
                throw new IOException("Recovery point does not contain this stopped application.");
            pointId = receipt.Value.Id;
            if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException("Application backup destination already exists.");
            Directory.CreateDirectory(folder);
            RequirePrivateRecoveryDirectory(folder, sid);
            inventory = new(StringComparer.OrdinalIgnoreCase) { ["D:."] = "" };
        }
        else
        {
            inventory = CaptureRecoveryInventory(source, ct);
            DeploymentCapacityGuard.Check(folder, DeploymentCapacityGuard.EstimateCopyBytes(source, ct), null, 0);
            BackupIntegrity.CopyNewTree(source, folder, ct, dir => RequirePrivateRecoveryDirectory(dir, sid));
            VerifyRecoveryInventory(source, inventory, ct);
        }
        VerifyRecoveryInventory(folder, inventory, ct);
        var manifest = new RecoveryBackup(attempt, source, inventory, Guid.NewGuid().ToString("N"),
            profile.ApplicationName, DateTime.UtcNow, pointId, _currentRecoveryPointManifestSha);
        _activeRollbackManifestSha = RecoveryPointContract.WriteComplete(folder + ".complete.json", manifest);
        _activeRollbackFolder = folder;
        _iisAttempt.Observe("BACKUP_COMPLETE " + _activeRollbackManifestSha + " " + folder);
        _runner.Report("[BACKUP] Application backup ready: " + folder);
    }

    private static (string Folder, Dictionary<string, string> Inventory) ResolveApplicationPayload(
        DeploymentProfile profile, string backup, RecoveryBackup manifest, CancellationToken ct)
    {
        VerifyRecoveryInventory(backup, manifest.Inventory, ct);
        if (manifest.RecoveryPointId is null && manifest.RecoveryManifestSha is null) return (backup, manifest.Inventory);
        if (!Guid.TryParseExact(manifest.RecoveryPointId, "N", out _) || manifest.RecoveryManifestSha is not { Length: 64 } ||
            manifest.Inventory.Count != 1 || manifest.Inventory.GetValueOrDefault("D:.") != "" ||
            !PathsEqual(Path.GetDirectoryName(backup)!, GetApplicationBackupRoot(profile)))
            throw new IOException("Invalid application backup reference.");
        var point = DeploymentPathSafety.RelativeFile(RecoveryPointContract.Root(profile), manifest.RecoveryPointId);
        return ReadRecoveryApplication(profile, point, manifest.RecoveryManifestSha, manifest.AttemptId, manifest.Target, ct);
    }

    private static (string Folder, Dictionary<string, string> Inventory) ReadRecoveryApplication(
        DeploymentProfile profile, string point, string digest, string attemptId, string target, CancellationToken ct)
    {
        using var evidence = OpenRecoveryPoint(profile, point, digest);
        var record = evidence.Value;
        if (record.Id != Path.GetFileName(point) || record.Attempt != attemptId ||
            record.Project != profile.ApplicationName || record.Site != profile.SiteName || record.Pool != profile.AppPoolName ||
            !PathsEqual(record.HostingRoot, profile.HostingRoot) || !PathsEqual(record.PreviousPhysicalPath, target))
            throw new IOException("Recovery point identity does not match the application backup.");
        var folder = DeploymentPathSafety.RelativeFile(point, Path.Combine(RecoveryPointContract.PayloadName, "application"));
        var inventory = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var prefix = "application" + Path.DirectorySeparatorChar;
        foreach (var (key, hash) in record.Inventory)
        {
            if (key == "D:application") inventory.Add("D:.", hash);
            else if (key.Length > 2 && key[2..].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                inventory.Add(key[..2] + key[(2 + prefix.Length)..], hash);
        }
        VerifyRecoveryInventory(folder, inventory, ct);
        return (folder, inventory);
    }

    public async Task<string> CreateApplicationBackupNowAsync(DeploymentProfile selection, CancellationToken ct = default)
    {
        var profile = selection.SnapshotForHealth();
        profile.BuildMode = "Full IIS Deploy";
        profile.IisSiteSelection = "Existing";
        if (profile.UseDefaultIisWebsite) throw new IOException("Select a dedicated local IIS application.");
        using var attempt = BeginIisAttempt(profile);
        _automaticRecoveryBackupForAttempt = false; // This explicit file operation does not capture databases.
        await ValidateIisPreflightAsync(profile, ct);
        if (await GetSitePhysicalPathAsync(profile, ct) is null) throw new IOException("No existing IIS application to back up.");
        // Explicit manual backup still requires a valid destination before stopping IIS.
        var backup = CreateUniqueRollbackFolder(profile);
        RecoveryPointContract.RequireSeparateFromProject(profile, backup);
        await RequireRecoveryRootOutsideIisAsync(backup, ct);
        try
        {
            await StopSiteForDeploymentAsync(profile, ct);
            var source = await RequireRecoveryPhysicalSourceAsync(profile, ct);
            if (!Directory.EnumerateFileSystemEntries(source).Any()) throw new IOException("The application directory is empty.");
            await CaptureApplicationBackupAsync(profile, source, backup, ct);
        }
        finally
        {
            if (_initialIisStates is not null)
            {
                await RestoreOriginalIisStatesAsync(profile);
                _iisAttempt!.RecordRecovery((_activeRollbackFolder is null ? "BACKUP_INCOMPLETE" : "APPLICATION_BACKUP_COMPLETE") +
                    " / FILES_UNCHANGED / ORIGINAL_IIS_STATES_VERIFIED");
                ResolveIisAttempt();
            }
        }
        if (profile.BackgroundCleanupAfterSuccess && profile.AutomaticallyCleanExpiredApplicationBackups &&
            _iisAttempt!.RecoveryMarkersClearedForCleanup())
        {
            try
            {
                var proofPath = ApplicationPublishProofPath(profile);
                using var proof = File.Exists(proofPath) ? RecoveryReceiptLease<ApplicationPayloadProof>.Open(proofPath) : null;
                ApplicationBackupRetention.Enqueue(_appData.Root, profile, _activeRollbackFolder!, _activeRollbackManifestSha!,
                    _iisAttempt.Id, _iisAttempt.ClearedRecoveryMarkerPathsForCleanup(), proof?.Value);
            }
            catch (Exception ex) { _runner.Report("[CLEANUP] Manual backup retained: " + SecretRedactor.Redact(ex.Message)); }
        }
        return _activeRollbackFolder!;
    }

    public sealed record ApplicationRestoreResult(string Target, string PreviousFolder, string Runtime);

    public async Task<ApplicationRestoreResult> RestoreApplicationBackupAsync(DeploymentProfile selection, string backup,
        CancellationToken ct = default)
    {
        var profile = selection.SnapshotForHealth();
        profile.BuildMode = "Full IIS Deploy";
        profile.IisSiteSelection = "Existing";
        if (profile.UseDefaultIisWebsite) throw new IOException("Select a dedicated local IIS application.");
        var catalogProfile = profile.SnapshotForHealth();
        var versioned = catalogProfile.DeploymentLayout == "Versioned Folders";
        var hosting = DeploymentPathSafety.RequireExclusiveLocalTarget(catalogProfile.HostingRoot);
        if (versioned)
        {
            var physical = await GetSitePhysicalPathAsync(profile, ct) ?? throw new IOException("The selected site has no active release.");
            var active = DeploymentPathSafety.RequireExclusiveLocalTarget(physical);
            if (!DeploymentPathSafety.Contains(hosting, active)) throw new IOException("The active release is outside the configured hosting root.");
            // The folder swap leaves the site's physical-path setting in place.
            profile.HostingRoot = active;
            profile.DeploymentLayout = "Single Folder";
        }
        else if (profile.DeploymentLayout != "Single Folder") throw new IOException("Unknown application deployment layout.");
        backup = DeploymentPathSafety.RequireExclusiveLocalTarget(backup);
        var target = DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        using var attempt = BeginIisAttempt(profile);
        _automaticRecoveryBackupForAttempt = false; // This explicit file operation does not capture databases.
        await ValidateIisPreflightAsync(profile, ct);
        var prepared = target + ".gwd-restore-" + _iisAttempt!.Id;
        var displaced = target + ".gwd-displaced-" + _iisAttempt.Id;
        await ValidateManualRollbackLocationAsync(profile, backup, prepared, ct);
        await RequireRecoveryRootOutsideIisAsync(displaced, ct);
        if (BackupIntegrity.IsRetiring(backup)) throw new IOException("The selected backup is being retired.");
        using var receipt = RecoveryReceiptLease<RecoveryBackup>.Open(backup + ".complete.json");
        var manifest = receipt.Value;
        var capturedTarget = DeploymentPathSafety.RequireExclusiveLocalTarget(manifest.Target);
        if (versioned ? !DeploymentPathSafety.Contains(hosting, capturedTarget) : !PathsEqual(capturedTarget, target))
            throw new IOException("The selected backup was captured outside this application's hosting location.");
        if (manifest.RecoveryPointId is null && manifest.RecoveryManifestSha is null)
        {
            // The common reader also validates historical file-backup identities.
            DeploymentCapacityGuard.Check(prepared, DeploymentCapacityGuard.EstimateCopyBytes(backup, ct), null, 0);
            BackupIntegrity.PrepareVerifiedCopy(backup, prepared, profile.ApplicationName, capturedTarget, ct);
        }
        else
        {
            if (manifest.Project != catalogProfile.ApplicationName)
                throw new IOException("Application backup belongs to another project or target.");
            var payload = ResolveApplicationPayload(catalogProfile, backup, manifest, ct);
            DeploymentCapacityGuard.Check(prepared, DeploymentCapacityGuard.EstimateCopyBytes(payload.Folder, ct), null, 0);
            BackupIntegrity.CopyNewTree(payload.Folder, prepared, ct);
            VerifyRecoveryInventory(prepared, payload.Inventory, ct);
        }
        if (BackupIntegrity.IsRetiring(backup)) throw new IOException("Application backup retirement started during preparation.");
        var moved = false;
        try
        {
            await StopSiteForDeploymentAsync(profile, ct);
            await PrepareManualRollbackDataAsync(profile, prepared, ct);
            var expected = CaptureRecoveryInventory(prepared, ct);
            RecordExternallyManagedFileMutation();
            _iisAttempt.Observe($"APPLICATION_RESTORE backup={backup}; previous={displaced}; prepared={prepared}");
            Directory.Move(target, displaced);
            moved = true;
            Directory.Move(prepared, target);
            VerifyRecoveryInventory(target, expected, CancellationToken.None);
            await RestoreOriginalIisStatesAsync(profile);
            var runtime = "NOT_VERIFIED";
            if (_advancedHealthCheckForAttempt && _initialIisStates is { Site: "Started", Pool: "Started" })
            {
                var health = ExistsRegularFile(Path.Combine(target, BrowserReleaseManifest))
                    ? await VerifyBrowserHttpAsync(profile, target, ReadBrowserRelease(target, ct), ct)
                    : ExistsRegularFile(Path.Combine(target, ClassicReleaseManifest))
                        ? await VerifyClassicHttpAsync(profile, target, ReadClassicRelease(target, ct), ct)
                        : await HealthCheckAsync(profile, ct);
                if (!health.Ok) throw new IOException(health.Detail);
                await VerifyDatabaseAfterStartupAsync(profile, ct);
                if (ExistsRegularFile(Path.Combine(target, "gwd-release-integrity.json")) &&
                    !ExistsRegularFile(Path.Combine(target, BrowserReleaseManifest)) && !ExistsRegularFile(Path.Combine(target, ClassicReleaseManifest)))
                {
                    var api = await VerifyRunningApiReleaseAsync(profile, target, ct);
                    var frontend = await VerifyRunningFrontendReleaseAsync(profile, target, ct);
                    if (!api.Ok || !frontend.Ok) throw new IOException(api.Detail + " " + frontend.Detail);
                }
                runtime = "VERIFIED";
            }
            _iisAttempt.RecordRecovery("APPLICATION_RESTORED / ORIGINAL_IIS_STATES_VERIFIED / RUNTIME_" + runtime);
            ResolveIisAttempt();
            return new(target, displaced, runtime);
        }
        catch (Exception failure)
        {
            try
            {
                if (moved)
                {
                    await StopSiteForDeploymentAsync(profile, CancellationToken.None);
                    if (!Directory.Exists(displaced)) throw new IOException("Displaced original is missing.");
                    if (Directory.Exists(target)) Directory.Move(target, prepared);
                    Directory.Move(displaced, target);
                }
                if (_initialIisStates is not null)
                {
                    await RestoreOriginalIisStatesAsync(profile);
                    _iisAttempt.RecordRecovery("RESTORE_FAILED / ORIGINAL_FILES_AND_IIS_STATES_RESTORED");
                    ResolveIisAttempt();
                }
            }
            catch (Exception recovery) { throw new AggregateException("Manual restore compensation failed; recovery evidence retained.", failure, recovery); }
            throw;
        }
    }
}
