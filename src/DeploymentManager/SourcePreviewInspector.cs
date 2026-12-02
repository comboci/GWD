using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private sealed record SourcePreview(bool Ready, string Detail, string[] Lines, int Failures, string? ProjectFile = null,
        string? SourceRoot = null, string? SuggestedIdentity = null, int FrameworkMajor = 0, bool RequiresNode = false, bool CanWatch = false, ProjectDeploymentRoute? Contract = null, DatabaseContract.Detection? Database = null);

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

    private static SourcePreview InspectSourcePreview(EnvironmentService environment, bool prepared, string folder, CancellationToken ct)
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
                SuggestedIdentity: app, CanWatch: Directory.Exists(folder), Database: DatabaseContract.Detect(folder,null));
        }

        if (!Directory.Exists(folder)) return new(false, "Select an existing source folder first.", ["FAIL — Source folder is unavailable."], 1);
        string? api = null;
        var packageCount = 0;
        string? frontendRoot = null;
        var pending = new Queue<string>();
        pending.Enqueue(folder);
        while (pending.TryDequeue(out var current))
        {
            ct.ThrowIfCancellationRequested();
            // Only inspect project and package manifests. Do not enumerate every
            // source/asset file or require ten packages before accepting a complete preview.
            if (api is null)
                foreach (var file in Directory.EnumerateFiles(current, "*.csproj", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    if (File.ReadAllText(file).Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase))
                    { api = file; break; }
                }
            if (File.Exists(Path.Combine(current, "package.json")))
            {
                packageCount++;
                if (frontendRoot is null && File.Exists(Path.Combine(current, "index.html")) &&
                    Directory.EnumerateFiles(current, "vite.config.*", SearchOption.TopDirectoryOnly).Any())
                    frontendRoot = current;
            }
            if (api is not null && frontendRoot is not null) break;
            foreach (var directory in Directory.EnumerateDirectories(current))
            {
                ct.ThrowIfCancellationRequested();
                if (!PreviewIgnoredDirectories.Contains(Path.GetFileName(directory)) &&
                    !WorkspaceSynchronizer.IsExcludedDirectoryName(Path.GetFileName(directory)) &&
                    (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                    pending.Enqueue(directory);
            }
        }

        if (api is null)
        {
            ct.ThrowIfCancellationRequested();
            api = environment.DetectApiProject(folder);
            ct.ThrowIfCancellationRequested();
            if (api is null)
                return new(false, "No ASP.NET Core Web project detected in the source preview.",
                    ["FAIL — ASP.NET Core Web .csproj not found."], 1, CanWatch: true);
        }
        ct.ThrowIfCancellationRequested();
        var content = File.ReadAllText(api);
        var major = environment.DetectTargetFrameworkMajor(api);
        var requiresNode = packageCount > 0 || content.Contains("npm ", StringComparison.OrdinalIgnoreCase) ||
            content.Contains("ClientApp", StringComparison.OrdinalIgnoreCase) || content.Contains("package.json", StringComparison.OrdinalIgnoreCase);
        var sourceRoot = DeploymentService.ResolveCanonicalSourceRoot(folder, api);
        var name = InferApplicationName(folder, api);
        ct.ThrowIfCancellationRequested();
        var lines = new List<string> { "PASS — Web project structure: " + api, $"PASS — Target framework: .NET {major}",
            $"PASS — Frontend / Node assets: {(requiresNode ? "detected" : "not required")} ({packageCount} source package.json candidate(s) inspected)",
            "PASS — Source access/readability" };
        if (requiresNode) lines.Add(frontendRoot is null ? "FAIL — Frontend detected but no complete source frontend root was found in the preview." : "PASS — Frontend root: " + frontendRoot);
        return new(true, "Source preview ready.", lines.ToArray(), requiresNode && frontendRoot is null ? 1 : 0,
            api, sourceRoot, name, major, requiresNode, CanWatch: true, Database: DatabaseContract.Detect(sourceRoot,api));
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

    private async Task<SourcePreview> InspectSourcePreviewAsync(bool prepared, string folder, CancellationToken token)
    {
        await _sourcePreviewSlots.WaitAsync(token);
        try { return await Task.Run(() => InspectSourcePreview(_environment, prepared, folder, token), token); }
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
