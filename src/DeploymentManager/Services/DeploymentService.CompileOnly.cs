using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed class CompileRecoveryRequiredException(string message, Exception? inner = null) : IOException(message, inner);

public sealed partial class DeploymentService
{
    // One source operation for both GUI and CLI. Never prepare a deployment package.
    public async Task<StandardDotNetResult> CompileOnlyAsync(DeploymentProfile selected,
        StandardDotNetOptions? options = null, CancellationToken ct = default)
    {
        WindowsOperationPrivilege.RequireStandardBuildToken();
        if (!_appData.GetSettings().IsReadableForOperations)
            throw new IOException("Software settings are unreadable; operation was not started.");
        if (_iisAttempt is { IsDisposed: false })
            throw new IOException("Compile Only cannot run inside a deployment attempt.");
        options ??= new();
        var timeoutMinutes = options.TimeoutMinutes ?? 30;
        if (timeoutMinutes is < 1 or > 180) throw new IOException("Timeout must be between 1 and 180 minutes.");
        var profile = selected.SnapshotForHealth();
        var configuration = options.Configuration ?? "Release";
        if (configuration is not ("Debug" or "Release"))
            throw new IOException("Choose Debug or Release.");
        var mode = StandardDependencyMode(options.DependencyMode);
        var root = DeploymentPathSafety.Normalize(profile.SourceFolder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Selected source folder does not exist.");
        profile.SourceFolder = root;
        profile.LocalBuildConfiguration = configuration;
        profile.DependencyResolutionMode = mode;
        profile.OfflineBuild = IsOfflineOnly(profile);
        options = options with { Configuration = configuration, DependencyMode = mode };
        _sourceInventoryPrefetch.Cancel();
        using var lease = AcquireDirectCheckoutLease(profile);
        var marker = DeploymentPathSafety.Normalize(lease.Name + ".compile-recovery");
        ct.ThrowIfCancellationRequested();

        var explicitInput = !string.IsNullOrWhiteSpace(profile.ApiProjectPath)
            ? RequireCompileInput(root, profile.ApiProjectPath) : null;
        if (explicitInput is not null && !File.Exists(explicitInput))
            throw new FileNotFoundException("Selected build entry does not exist.", explicitInput);
        CompileProjectKind? explicitKind = explicitInput is not null &&
            (IsCompileProject(explicitInput) || IsCompileSolution(explicitInput))
            ? SelectCompileTool(root, explicitInput, ct) : null;
        if (explicitKind == CompileProjectKind.Sdk)
            return await RunStandardDotNetAsync(profile, output: null, options, ct, checkoutLeaseHeld: true,
                compileInputVerified: true, compileOnly: true, compileRecoveryMarker: marker);

        var autoDetect = explicitInput is null;
        var discovery = autoDetect ? GenericSourceDiscovery.Inspect(root, null, ct) : null;
        if (discovery is { Ready: true, StartupProject: { } sdkProject })
        {
            profile.ApiProjectPath = RequireCompileInput(root, sdkProject);
            return await RunStandardDotNetAsync(profile, output: null, options, ct, checkoutLeaseHeld: true, compileOnly: true, compileRecoveryMarker: marker);
        }
        var technology = discovery?.Technology;
        var kind = explicitKind == CompileProjectKind.Classic ? WebTechnologyKind.AspNetFramework :
            explicitInput is not null && Path.GetFileName(explicitInput).Equals("package.json", StringComparison.OrdinalIgnoreCase)
                ? WebTechnologyKind.JavaScriptFrontend :
            explicitInput is not null && Path.GetFileName(explicitInput).Equals("index.html", StringComparison.OrdinalIgnoreCase)
                ? WebTechnologyKind.StaticWeb :
            technology?.Kind ?? WebTechnologyKind.Unknown;
        if (autoDetect && (technology?.EntryRoot is null || technology.Projects.Any(project => project.RequiredReferenceProblems > 0)))
            throw new IOException("No safe native compile entry was established. " + discovery?.Detail);
        if (options.TargetFramework is not null || options.RuntimeIdentifier is not null || options.SelfContained.HasValue)
            throw new IOException("Framework, runtime and self-contained overrides are only supported by the SDK project build.");

        if (options.Platform is not null && kind != WebTechnologyKind.AspNetFramework)
            throw new IOException("Platform override requires an MSBuild project or solution.");

        var trace = new BuildPerformanceTrace("Compile Only", mode);
        LastPerformanceSnapshot = trace;
        using var commandTrace = _runner.BeginPerformanceTrace(trace);
        using var offlineNpm = profile.OfflineBuild
            ? _runner.BeginOfflineNpmEnvironment(GetOfflinePaths(profile).NpmCache) : null;
        try
        {
            var entry = RequireCompileInput(root, explicitInput is null ? technology!.EntryRoot! : Path.GetDirectoryName(explicitInput)!);
            var selectedInput = entry;
            var work = root;
            string tool, arguments, operation;
            switch (kind)
            {
                case WebTechnologyKind.AspNetFramework:
                    selectedInput = RequireCompileInput(root, explicitInput ?? discovery?.StartupProject ?? throw new IOException("Choose a classic project."));
                    if (!File.Exists(selectedInput)) throw new FileNotFoundException("Classic project not found.", selectedInput);
                    tool = await FindClassicMsBuildAsync(root, root, ct, requireWebTargets: autoDetect);
                    operation = "MSBuild Build";
                    work = RequireCompileInput(root, Path.GetDirectoryName(selectedInput)!);
                    var solutionRoot = work;
                    while (!PathsEqual(solutionRoot, root) && !Directory.EnumerateFiles(solutionRoot, "*.sln", SearchOption.TopDirectoryOnly).Any())
                        solutionRoot = Path.GetDirectoryName(solutionRoot)!;
                    arguments = $"\"{selectedInput}\" /restore /t:Build /p:RestorePackagesConfig=true /p:Configuration={configuration} /p:DeployOnBuild=false /nodeReuse:false /nologo /verbosity:minimal -clp:PerformanceSummary;DisableConsoleColor" +
                        (IsCompileSolution(selectedInput) ? "" :
                            $" \"-p:RestoreSolutionDirectory={solutionRoot}\" \"-p:SolutionDir={solutionRoot}/\"") +
                        CompilePlatformProperty(options.Platform) + CompileRestoreProperties(profile);
                    break;
                case WebTechnologyKind.AspNetWebsite:
                    tool = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                        "Microsoft.NET", "Framework64", "v4.0.30319", "aspnet_compiler.exe");
                    if (!File.Exists(tool)) throw new FileNotFoundException("ASP.NET Framework website compiler is not installed.", tool);
                    operation = "ASP.NET website compile";
                    // No destination: validate using native in-place precompilation, not package output.
                    arguments = $"-v / -p \"{entry}\"";
                    break;
                case WebTechnologyKind.JavaScriptFrontend:
                case WebTechnologyKind.JavaScriptServer:
                    work = RequireCompileInput(root, discovery?.FrontendRoot ?? entry);
                    selectedInput = RequireCompileInput(root, Path.Combine(work, "package.json"));
                    if (technology?.PackageManagers.Any(manager => manager != "npm") == true)
                        throw new IOException("Build with the package manager declared by this project; GWD Compile Only currently supports npm.");
                    using (var json = JsonDocument.Parse(SourceMetadata.ReadText(selectedInput, 1024 * 1024)))
                        if (json.RootElement.ValueKind != JsonValueKind.Object ||
                            (json.RootElement.TryGetProperty("packageManager", out var manager) && manager.ValueKind == JsonValueKind.String &&
                                manager.GetString() is { } packageManager && !packageManager.StartsWith("npm@", StringComparison.OrdinalIgnoreCase)) ||
                            !json.RootElement.TryGetProperty("scripts", out var scripts) ||
                            scripts.ValueKind != JsonValueKind.Object || !scripts.TryGetProperty("build", out var build) ||
                            build.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(build.GetString()))
                            throw new IOException("This Node project does not define scripts.build.");
                    tool = FindPackageTool("npm.cmd", root, root,
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "npm.cmd"));
                    await trace.MeasureAsync("Toolchain preflight", () => CheckNodeToolchainAsync(selectedInput, ct, tool));
                    operation = "npm run build";
                    arguments = "run build";
                    break;
                case WebTechnologyKind.StaticWeb:
                    var index = RequireCompileInput(root, Path.Combine(entry, "index.html"));
                    if (!File.Exists(index) || new FileInfo(index).Length == 0)
                        throw new IOException("Static validation requires a nonempty index.html.");
                    _runner.Report("[VALIDATION] Static entry exists; no compiler, packaging or publish operation ran.");
                    return new(configuration, mode, root, index, null, 0, null, null, null, ValidationOnly: true);
                default:
                    throw new IOException("The detected source does not have a supported independent native compiler.");
            }

            ct.ThrowIfCancellationRequested();
            _runner.Report("[COMPILE] " + operation + "; no package or deployment preparation.");
            var result = await trace.MeasureAsync(operation, () => RunOwnedCompileCommandAsync(marker, tool, arguments,
                work, ct, TimeSpan.FromMinutes(timeoutMinutes)));
            ct.ThrowIfCancellationRequested();
            if (result.ExitCode != 0) throw new StandardDotNetCommandException(operation, result.ExitCode);
            return new(configuration, mode, root, selectedInput, null, result.ExitCode, null, null, null);
        }
        finally { trace.Complete(); }
    }

    private async Task<CommandResult> RunOwnedCompileCommandAsync(string marker, string tool, string arguments,
        string work, CancellationToken ct, TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment = null)
    {
        ct.ThrowIfCancellationRequested();
        using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new { ownerPid = Environment.ProcessId, startedUtc = DateTimeOffset.UtcNow, tool = Path.GetFileName(tool) });
            stream.Flush(flushToDisk: true);
        }
        try
        {
            // A normal returned result establishes root exit (including nonzero).
            // On interrupted waits CommandRunner only attempts to kill the tree;
            // it cannot prove that detached children no longer own build outputs.
            var result = await _runner.RunAsync(tool, arguments, work, ct, timeout, environment);
            File.Delete(marker);
            return result;
        }
        catch (Exception ex)
        {
            throw new CompileRecoveryRequiredException(
                "Build completion could not be established. Check the process tree and outputs before clearing " + marker, ex);
        }
    }

    private static string CompilePlatformProperty(string? platform)
    {
        if (platform is null) return "";
        if (platform.Equals("Any CPU", StringComparison.OrdinalIgnoreCase)) return " \"-p:Platform=Any CPU\"";
        return $" -p:Platform={StandardSdkIdentifier(platform, "platform")}";
    }

    private static string CompileRestoreProperties(DeploymentProfile profile)
    {
        var mode = StandardDependencyMode(profile.DependencyResolutionMode);
        if (mode is "Neutral" or "Online") return "";
        var cache = GetOfflinePaths(profile);
        var packages = CompileLiteralPath(cache.NugetPackages);
        if (mode == "Hybrid")
        {
            // Prefer a local package cache without overriding native project feeds,
            // source mapping, credentials or hierarchical NuGet.Config selection.
            return $" \"-p:RestorePackagesPath={packages}\"";
        }
        var feed = CompileLiteralPath(cache.NugetFeed);
        if (!Directory.Exists(feed))
            throw new IOException("Offline Only requires a prepared local NuGet feed. It will not use online sources.");
        return $" \"-p:RestorePackagesPath={packages}\" \"-p:RestoreSources={feed}\"" +
            " -p:RestoreAdditionalProjectSources= -p:RestoreNoHttpCache=true -p:NuGetAudit=false";
    }

    private static string CompileLiteralPath(string path)
    {
        var normalized = DeploymentPathSafety.Normalize(path);
        if (normalized.IndexOfAny([';', '"', '\r', '\n']) >= 0)
            throw new IOException("Build paths must not contain command or MSBuild property delimiters.");
        return normalized;
    }

    private static string RequireCompileInput(string root, string input)
    {
        var path = CompileLiteralPath(input);
        if (!DeploymentPathSafety.Contains(root, path) ||
            WorkspaceSynchronizer.IsExcluded(Path.GetRelativePath(root, path)))
            throw new IOException("The selected compile entry must remain inside the original source folder.");
        return path;
    }
}
