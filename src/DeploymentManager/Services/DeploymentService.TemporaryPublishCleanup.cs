using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Only directories allocated by this live operation are eligible. No
    // history scan, saved inventory, background retention queue or blind purge.
    private List<string>? _temporaryPublishFolders;

    public IDisposable BeginTemporaryPublishCleanup(DeploymentProfile profile)
    {
        if (_temporaryPublishFolders is not null)
            throw new InvalidOperationException("A temporary Publish operation is already active.");
        var folders = new List<string>();
        _temporaryPublishFolders = folders;
        return new TemporaryPublishCleanup(this, profile.SnapshotForHealth(), folders, _iisAttempt);
    }

    private void TrackTemporaryPublishFolder(string folder)
    {
        if (_temporaryPublishFolders is { } folders)
            folders.Add(DeploymentPathSafety.Normalize(folder));
    }

    private sealed class TemporaryPublishCleanup(DeploymentService owner, DeploymentProfile profile, List<string> folders,
        IisDeploymentAttempt? attempt) : IDisposable
    {
        public void Dispose()
        {
            if (!ReferenceEquals(owner._temporaryPublishFolders, folders)) return;
            try
            {
                // Both callers dispose temporary work before the attempt
                // lease. Release only this operation's source handles first.
                // Recovery journal and undo material are not touched here.
                if (attempt is not null && ReferenceEquals(owner._iisAttempt, attempt))
                    owner.ReleaseMinimalStagingSnapshot();
                foreach (var folder in folders.AsEnumerable().Reverse().Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    try
                    {
                        var safe = DeploymentPathSafety.RequireExclusiveLocalTarget(folder);
                        // Generated package/staging/snapshot directories only.
                        // Never delete source, actual hosting, persistent data,
                        // configured backup roots, external prepared input or caches.
                        foreach (var path in CleanupProtectedPaths(profile).Where(Path.IsPathFullyQualified))
                        {
                            DeploymentPathSafety.RequireSeparate(safe, path);
                            if (Path.GetPathRoot(path) is { Length: 3 } drive && drive[1] == ':')
                                DeploymentPathSafety.RequireSeparateLocalVolumePaths(safe, path);
                        }
                        if (!string.IsNullOrWhiteSpace(owner._configuredPublishFolder))
                            DeploymentPathSafety.RequireSeparate(safe, owner._configuredPublishFolder);
                        DeleteStandardPublishDirectory(safe);
                        owner._runner.Report("[CLEANUP] Temporary Publish work removed: " + safe);
                    }
                    catch (Exception ex)
                    {
                        // Do not turn a successfully activated Full deployment
                        // into a rollback or hide the original compiler error.
                        try { owner._runner.Report("[CLEANUP] OUTPUT_CLEANUP_BLOCKED: " + SecretRedactor.Redact(ex.Message)); }
                        catch (Exception logError) { try { InternalDiagnostics.Record(logError, "Report blocked Publish cleanup"); } catch { } }
                    }
                }
            }
            finally { owner._temporaryPublishFolders = null; }
        }
    }
}
