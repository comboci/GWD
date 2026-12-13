using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private sealed record BuildArtifact(string Folder, string Kind, string Id, List<PostSuccessArtifactCleanup.Entry> Entries);
    private readonly AsyncLocal<List<BuildArtifact>?> _buildingArtifacts = new();
    private (string Attempt, List<BuildArtifact> Items)? _deploymentArtifacts;

    private async Task<string> WithBuildArtifactsAsync(DeploymentProfile selection, Func<Task<string>> build)
    {
        if (_buildingArtifacts.Value is not null) return await build();
        var artifacts = new List<BuildArtifact>();
        _buildingArtifacts.Value = artifacts;
        try
        {
            var output = await build();
            if (_iisAttempt is { IsDisposed: false, Resolved: false } attempt)
            {
                if (_deploymentArtifacts is { } pending && pending.Attempt == attempt.Id) pending.Items.AddRange(artifacts);
                else _deploymentArtifacts = (attempt.Id, artifacts);
            }
            else RegisterBuildArtifacts(selection, artifacts, "", []);
            return output;
        }
        finally { _buildingArtifacts.Value = null; }
    }

    private BuildArtifact? OwnBuildArtifact(DeploymentProfile profile, string folder, string kind)
    {
        if (_temporaryPublishFolders is not null || !profile.BackgroundCleanupAfterSuccess || _buildingArtifacts.Value is not { } items) return null;
        var artifact = new BuildArtifact(folder, kind, Guid.NewGuid().ToString("N"), []);
        PostSuccessArtifactCleanup.MarkOwned(folder, artifact.Id);
        items.Add(artifact);
        return artifact;
    }

    private static void RecordArtifactPath(BuildArtifact? artifact, string path, bool directory)
    {
        if (artifact is not null) artifact.Entries.Add(PostSuccessArtifactCleanup.Describe(artifact.Folder, path, directory));
    }

    private void RegisterBuildArtifacts(DeploymentProfile profile, List<BuildArtifact> artifacts, string active, string[] markers)
    {
        foreach (var item in artifacts)
        {
            try
            {
                PostSuccessArtifactCleanup.Enqueue(_appData.Root, Path.GetDirectoryName(item.Folder)!, item.Folder,
                    item.Kind, item.Entries, CleanupProtectedPaths(profile), active, 0, markers, item.Id);
            }
            catch (Exception ex)
            {
                try { _runner.Report("[CLEANUP] Temporary files retained: " + SecretRedactor.Redact(ex.Message)); }
                catch (Exception logEx) when (logEx is IOException or ObjectDisposedException or UnauthorizedAccessException)
                {
                    try { InternalDiagnostics.Record(logEx, "Report retained build artifacts"); } catch { }
                }
            }
        }
    }

    private void RegisterDeploymentBuildArtifacts(DeploymentProfile profile, string active)
    {
        if (_deploymentArtifacts is { } pending && _iisAttempt is { Resolved: true, IsDisposed: false } attempt &&
            pending.Attempt == attempt.Id && attempt.RecoveryMarkersClearedForCleanup())
            RegisterBuildArtifacts(profile, pending.Items, active, attempt.ClearedRecoveryMarkerPathsForCleanup());
        _deploymentArtifacts = null;
    }
}
