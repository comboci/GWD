using System.Security.Cryptography;
using System.Text;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private ApplicationPayloadProof? _applicationPublishProof;
    private ApplicationPayloadProof? _previousApplicationPublishProof;
    private string? _applicationPublishStage;

    private void ReportBackupRetentionWarning(string message, Exception primaryError)
    {
        try { _runner.Report("[BACKUP RETENTION] " + message + SecretRedactor.Redact(primaryError.Message)); }
        catch (Exception logError) when (logError is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            try { InternalDiagnostics.Record(primaryError, "Backup retention"); } catch { }
            try { InternalDiagnostics.Record(logError, "Report backup retention warning"); } catch { }
        }
    }

    private string ApplicationPublishProofPath(DeploymentProfile profile)
    {
        var identity = System.Text.Json.JsonSerializer.Serialize(new[] {
            profile.ApplicationName, profile.SiteName, profile.AppPoolName,
            DeploymentPathSafety.Normalize(profile.HostingRoot) }.Select(x => x.ToUpperInvariant()));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        return DeploymentPathSafety.Normalize(Path.Combine(_appData.Root, "ApplicationPayloadProofs", key + ".json"));
    }

    private void CaptureApplicationPublishProof(DeploymentProfile profile, string staging, CancellationToken ct)
    {
        _applicationPublishProof = null;
        _previousApplicationPublishProof = null;
        _applicationPublishStage = null;
        // Publish ownership evidence must not depend on the optional backup.
        // It can authorize future retirement only after the existing worker
        // verifies the successful attempt and the actual staged payload.
        if (!profile.BackgroundCleanupAfterSuccess || profile.DeploymentLayout != "Single Folder" || _iisAttempt is null) return;
        try
        {
            var path = ApplicationPublishProofPath(profile);
            if (File.Exists(path))
            {
                using var receipt = RecoveryReceiptLease<ApplicationPayloadProof>.Open(path);
                var previous = receipt.Value;
                if (previous.Project == profile.ApplicationName && previous.Site == profile.SiteName &&
                    previous.Pool == profile.AppPoolName && PathsEqual(previous.Target, profile.HostingRoot))
                    _previousApplicationPublishProof = previous;
            }
            // Capture identities only. Inventory hashing and cleanup eligibility
            // are evaluated by the worker after SUCCESS, never during deployment.
            ct.ThrowIfCancellationRequested();
            _applicationPublishStage = staging;
            _applicationPublishProof = new(profile.ApplicationName, profile.SiteName, profile.AppPoolName,
                DeploymentPathSafety.Normalize(profile.HostingRoot), _iisAttempt.Id, new(StringComparer.OrdinalIgnoreCase));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            ReportBackupRetentionWarning("Publish ownership evidence unavailable; backup will be retained: ", ex);
        }
    }

    private void RegisterSuccessfulApplicationBackupRetention(DeploymentProfile profile, string active)
    {
        if (_iisAttempt is not { IsDisposed: false, Resolved: true } ||
            !_iisAttempt.RecoveryMarkersClearedForCleanup() || !PathsEqual(active, profile.HostingRoot)) return;
        try
        {
            // Register only this attempt's backup. No age-based discovery of old,
            // incomplete, recovery or database backup folders is permitted.
            if (profile.BackgroundCleanupAfterSuccess && profile.AutomaticallyCleanExpiredApplicationBackups && !KeepPreviousDeploymentEnabled &&
                _activeRollbackFolder is not null && _activeRollbackManifestSha is not null)
                ApplicationBackupRetention.Enqueue(_appData.Root, profile, _activeRollbackFolder,
                    _activeRollbackManifestSha, _iisAttempt.Id, _iisAttempt.ClearedRecoveryMarkerPathsForCleanup(),
                    _currentRecoveryPoint is null ? _previousApplicationPublishProof : _applicationPublishProof);
        }
        catch (Exception ex)
        {
            ReportBackupRetentionWarning("Registration skipped; backup retained: ", ex);
        }
        try
        {
            if (_applicationPublishProof is not { } proof || proof.AttemptId != _iisAttempt.Id) return;
            if (!profile.BackgroundCleanupAfterSuccess || _applicationPublishStage is null ||
                _v345StageEntries is null || _v345StageEntries.Count == 0) return;
            ApplicationPayloadProofStore.Enqueue(_appData.Root, ApplicationPublishProofPath(profile), proof,
                _applicationPublishStage, Path.Combine(profile.DeploymentRoot, "Staging"),
                _v345StageEntries.ToArray(), _iisAttempt.ClearedRecoveryMarkerPathsForCleanup());
        }
        catch (Exception ex)
        {
            ReportBackupRetentionWarning("Publish proof not saved; future backups remain protected: ", ex);
        }
    }
}
