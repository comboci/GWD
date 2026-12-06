using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // One source operation for both GUI and CLI. Never prepare a deployment package.
    public async Task<StandardDotNetResult> CompileOnlyAsync(DeploymentProfile selected,
        StandardDotNetOptions? options = null, CancellationToken ct = default)
    {
        if (_iisAttempt is { IsDisposed: false })
            throw new IOException("Compile Only cannot run inside a deployment attempt.");
        options ??= new();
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
        ct.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(profile.ApiProjectPath))
        {
            var project = RequireCompileInput(root, profile.ApiProjectPath);
            if (File.Exists(project) && project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                GenericSourceDiscovery.IsExplicitAspNetCoreProject(project))
                return await RunStandardDotNetAsync(profile, output: null, options, ct, checkoutLeaseHeld: true);
        }

        var discovery = GenericSourceDiscovery.Inspect(root, profile.ApiProjectPath, ct);
        if (discovery.Ready && discovery.StartupProject is { } sdkProject)
        {
            profile.ApiProjectPath = RequireCompileInput(root, sdkProject);
            return await RunStandardDotNetAsync(profile, output: null, options, ct, checkoutLeaseHeld: true);
        }
        var technology = discovery.Technology;
        if (technology.EntryRoot is null || technology.Projects.Any(project => project.RequiredReferenceProblems > 0))
            throw new IOException("No safe native compile entry was established. " + discovery.Detail);
        if (options.TargetFramework is not null || options.RuntimeIdentifier is not null || options.SelfContained.HasValue)
            throw new IOException("Framework, runtime and self-contained overrides are only supported by the SDK project build.");

        var trace = new BuildPerformanceTrace("Compile Only", mode);
        LastPerformanceSnapshot = trace;
        using var commandTrace = _runner.BeginPerformanceTrace(trace);
        using var offlineNpm = profile.OfflineBuild
            ? _runner.BeginOfflineNpmEnvironment(GetOfflinePaths(profile).NpmCache) : null;
        try
        {
            var entry = RequireCompileInput(root, technology.EntryRoot);
            var selectedInput = entry;
            var work = root;
            string tool, arguments, operation;
            switch (technology.Kind)
            {
                case WebTechnologyKind.AspNetFramework:
                    selectedInput = RequireCompileInput(root, discovery.StartupProject ?? throw new IOException("Choose a classic project."));
                    if (!File.Exists(selectedInput)) throw new FileNotFoundException("Classic project not found.", selectedInput);
                    tool = await FindClassicMsBuildAsync(root, root, ct);
                    operation = "MSBuild Build";
                    var solutionRoot = Path.GetDirectoryName(selectedInput)!;
                    while (!PathsEqual(solutionRoot, root) && !Directory.EnumerateFiles(solutionRoot, "*.sln", SearchOption.TopDirectoryOnly).Any())
                        solutionRoot = Path.GetDirectoryName(solutionRoot)!;
                    arguments = $"\"{selectedInput}\" /restore /t:Build /p:RestorePackagesConfig=true /p:Configuration={configuration} /p:DeployOnBuild=false /nologo /verbosity:minimal" +
                        $" \"-p:RestoreSolutionDirectory={solutionRoot}\" \"-p:SolutionDir={solutionRoot}/\"" +
                        BuildRestoreProperties(profile);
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
                    work = RequireCompileInput(root, discovery.FrontendRoot ?? entry);
                    selectedInput = RequireCompileInput(root, Path.Combine(work, "package.json"));
                    if (technology.PackageManagers.Any(manager => manager != "npm"))
                        throw new IOException("Build with the package manager declared by this project; GWD Compile Only currently supports npm.");
                    using (var json = JsonDocument.Parse(SourceMetadata.ReadText(selectedInput, 1024 * 1024)))
                        if (!json.RootElement.TryGetProperty("scripts", out var scripts) ||
                            scripts.ValueKind != JsonValueKind.Object || !scripts.TryGetProperty("build", out var build) ||
                            build.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(build.GetString()))
                            throw new IOException("This Node project does not define scripts.build.");
                    tool = FindPackageTool("npm.cmd", root, root,
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "npm.cmd"));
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
            var result = await trace.MeasureAsync(operation, () => _runner.RunAsync(tool, arguments, work, ct,
                TimeSpan.FromMinutes(30)));
            ct.ThrowIfCancellationRequested();
            if (result.ExitCode != 0) throw new StandardDotNetCommandException(operation, result.ExitCode);
            return new(configuration, mode, root, selectedInput, null, result.ExitCode, null, null, null);
        }
        finally { trace.Complete(); }
    }

    private static string RequireCompileInput(string root, string input)
    {
        var path = DeploymentPathSafety.Normalize(input);
        if (!DeploymentPathSafety.Contains(root, path) ||
            WorkspaceSynchronizer.IsExcluded(Path.GetRelativePath(root, path)))
            throw new IOException("The selected compile entry must remain inside the original source folder.");
        return path;
    }
}
