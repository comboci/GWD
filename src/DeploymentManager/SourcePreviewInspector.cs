using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private sealed record SourcePreview(bool Ready, string Detail, string[] Lines, int Failures, string? ProjectFile = null,
        string? SourceRoot = null, string? SuggestedIdentity = null, int FrameworkMajor = 0, bool RequiresNode = false, bool CanWatch = false, ProjectDeploymentRoute? Contract = null, DatabaseContract.Detection? Database = null, SourceDiscoveryResult? Discovery = null);

    // Preview never substitutes for the deployment engine's full validation.
    private static readonly HashSet<string> PreviewIgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    { ".git", ".vs", "node_modules", "bin", "obj", "dist", "build", "out", ".vite", "iis-publish", "publish" };

    private static bool ShouldIgnorePreviewChange(string root, string path)
    {
        // The path supplied by the watcher is fully qualified.
        var relative = Path.GetRelativePath(root, path);
        var segments = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        return WorkspaceSynchronizer.IsExcluded(relative) ||
            segments.Take(Math.Max(0, segments.Length - 1)).Any(PreviewIgnoredDirectories.Contains);
    }

    private static SourcePreview InspectSourcePreview(EnvironmentService environment, bool prepared, string folder, CancellationToken ct, string? preferredProject = null)
    {
        ct.ThrowIfCancellationRequested();
        if (ProjectDeploymentRouter.Detect(folder, ct) is { } contract)
        {
            // Specialized readiness is NOT generic wizard readiness.
            return new(false, contract.Detail, [contract.Blocked ? "BLOCKED — " + contract.Detail : "PASS — " + contract.Detail + "; open the detected deployment workflow."],
                contract.Blocked ? 1 : 0, SourceRoot: contract.Root, CanWatch: Directory.Exists(folder), Contract: contract);
        }
        if (prepared)
        {
            var validation = DeploymentService.ValidatePreparedPublish(folder);
            ct.ThrowIfCancellationRequested();
            var app = string.IsNullOrWhiteSpace(validation.ApplicationBinary) ? null : Path.GetFileNameWithoutExtension(validation.ApplicationBinary);
            if (app is not null && app.EndsWith(".Api", StringComparison.OrdinalIgnoreCase)) app = app[..^4];
            return new(validation.Ok, validation.Detail,
                [validation.Ok ? "PASS — " + validation.Detail : "FAIL — " + validation.Detail], validation.Ok ? 0 : 1,
                SuggestedIdentity: app, FrameworkMajor:validation.FrameworkMajor, CanWatch: Directory.Exists(folder), Database: DatabaseContract.Detect(folder,null));
        }

        var discovery=GenericSourceDiscovery.Inspect(folder,preferredProject,ct);
        var summary=discovery.Evidence.Select(x=>x.Key+": "+x.Value.Length).ToArray();
        var lines=new List<string>{"Inventory — "+string.Join("; ",summary)};
        if(discovery.StartupProject is not { } api)
        {
            lines.Add("BLOCKED — "+discovery.Detail);
            return new(false,discovery.Detail,lines.ToArray(),1,CanWatch:Directory.Exists(folder),Discovery:discovery);
        }
        var sourceRoot=DeploymentService.ResolveCanonicalSourceRoot(folder,api);
        var name=InferApplicationName(folder,api);
        lines.Add("PASS — Web project structure: "+api);
        lines.Add(discovery.FrameworkMajor>0?$"PASS — Target framework: .NET {discovery.FrameworkMajor}":"BLOCKED — Target framework is not established.");
        lines.Add(discovery.Ready?"PASS — "+discovery.Detail:"BLOCKED — "+discovery.Detail);
        if(discovery.FrontendRoot is not null)lines.Add("Frontend root: "+discovery.FrontendRoot);
        lines.Add("PASS — Source access/readability (metadata inventory; deployment validation is separate).");
        return new(discovery.Ready,discovery.Detail,lines.ToArray(),discovery.Ready?0:1,api,sourceRoot,name,
            discovery.FrameworkMajor,discovery.RequiresNode,CanWatch:true,Database:DatabaseContract.Detect(sourceRoot,api),Discovery:discovery);
    }


    private static bool IsDegradedPreviewPath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            var root = Path.GetPathRoot(full);
            return string.IsNullOrWhiteSpace(root) || new DriveInfo(root).DriveType is DriveType.Network or DriveType.NoRootDirectory or DriveType.Unknown;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException or NotSupportedException)
        { return true; }
    }

    private readonly SemaphoreSlim _sourcePreviewSlots = new(1, 1);
    private readonly SemaphoreSlim _browseFolderLookupSlot = new(1, 1);

    private async Task<SourcePreview> InspectSourcePreviewAsync(bool prepared, string folder, CancellationToken token, string? preferredProject = null)
    {
        await _sourcePreviewSlots.WaitAsync(token);
        try { return await Task.Run(() => InspectSourcePreview(_environment, prepared, folder, token, preferredProject), token); }
        finally { _sourcePreviewSlots.Release(); }
    }

    private async Task<string> ResolveBrowseStartAsync(string preferred, BrowseContext context)
    {
        // A disconnected network share must not hold up the UI before the
        // Windows folder picker opens. Late advisory results have no effect.
        if (!_browseFolderLookupSlot.Wait(0)) return string.Empty;
        var lookup = Task.Run(() =>
        {
            try { return BrowseStartFolder(preferred, context); }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Folder picker starting location"); return string.Empty; }
            finally { _browseFolderLookupSlot.Release(); }
        });
        return await Task.WhenAny(lookup, Task.Delay(350)) == lookup ? await lookup : string.Empty;
    }
}
