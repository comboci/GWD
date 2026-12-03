using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private static string[] CleanupProtectedPaths(DeploymentProfile profile) =>
        new[] { profile.SourceFolder, profile.ApiProjectPath, profile.WorkspaceRoot, profile.DeploymentRepositoryFolder,
            profile.InstallerCacheFolder, profile.HostingRoot, profile.BackupRoot, profile.DatabaseFilePath,
            profile.DatabaseCreationDirectory, profile.DataProtectionKeyRingPath, profile.ReadyPublishFolder }
        .Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();

    private void RegisterLocalTestCleanup(DeploymentProfile profile, string output)
    {
        if (!profile.BackgroundCleanupAfterSuccess || !profile.AutomaticallyCleanOldTestArtifacts) return;
        try
        {
            var state = Path.Combine(output, ".smart-deploy-state.json");
            var entries = new[] { PostSuccessArtifactCleanup.Describe(output, state, false) };
            PostSuccessArtifactCleanup.Enqueue(_appData.Root, Path.Combine(_appData.Root, "LocalTestResults"), output,
                "LocalTest", entries, CleanupProtectedPaths(profile), "", profile.TestArtifactRetentionDays);
            _runner.Report("[CLEANUP] Pending: local test report expires after " + profile.TestArtifactRetentionDays + " days.");
        }
        catch (Exception ex) { _runner.Report("[CLEANUP] Local test report retained: " + SecretRedactor.Redact(ex.Message)); }
    }

    private void RegisterSuccessfulStagingCleanup(DeploymentProfile profile, string active)
    {
        if (!profile.BackgroundCleanupAfterSuccess || _v345DisposableStage is null || _v345StageEntries is null) return;
        if (_iisAttempt is not { IsDisposed: false, Resolved: true } || !_iisAttempt.RecoveryMarkersClearedForCleanup())
        {
            _runner.Report("[CLEANUP] Skipped: unresolved recovery markers; staging retained.");
            return;
        }
        try
        {
            PostSuccessArtifactCleanup.Enqueue(_appData.Root, Path.Combine(profile.DeploymentRoot, "Staging"),
                _v345DisposableStage, "ConsumedStaging", _v345StageEntries,
                CleanupProtectedPaths(profile).Append(active).ToArray(), active, 0);
            _runner.Report("[CLEANUP] Pending: consumed staging. Backup and retained artifacts are excluded.");
        }
        catch (Exception ex) { _runner.Report("[CLEANUP] Staging retained: " + SecretRedactor.Redact(ex.Message)); }
        finally { _v345DisposableStage = null; _v345StageEntries = null; }
    }
}
