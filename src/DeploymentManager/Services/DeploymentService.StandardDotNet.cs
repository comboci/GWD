using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Requested SDK parameters only; MSBuild's evaluated properties can differ.
// Native/Neutral leaves NuGet and frontend target ownership with the project.
public sealed record StandardDotNetOptions(string DependencyMode = "Neutral", string? Configuration = null,
    string? TargetFramework = null, string? RuntimeIdentifier = null, bool? SelfContained = null);

public sealed record StandardDotNetResult(string Configuration, string DependencyMode, string SourceRoot,
    string ProjectPath, string? PublishPath, int ExitCode, string? RequestedFramework,
    string? RequestedRuntime, bool? RequestedSelfContained);

public sealed class StandardDotNetCommandException(string operation, int exitCode)
    : IOException($"{operation} exited with code {exitCode}. See the build log.")
{
    public int ExitCode { get; } = exitCode;
}

public sealed partial class DeploymentService
{
    public Task<StandardDotNetResult> CompileStandardDotNetAsync(DeploymentProfile selected,
        StandardDotNetOptions? options = null, CancellationToken ct = default)
        => RunStandardDotNetAsync(selected, publish: false, options ?? new(), ct);

    public Task<StandardDotNetResult> PublishStandardDotNetAsync(DeploymentProfile selected,
        StandardDotNetOptions? options = null, CancellationToken ct = default)
        => RunStandardDotNetAsync(selected, publish: true, options ?? new(), ct);

    private static string StandardDependencyMode(string mode)
    {
        if (string.Equals(mode, "Native", StringComparison.OrdinalIgnoreCase)) return "Neutral";
        return BuildDependencyModes.Choices.FirstOrDefault(x => string.Equals(x, mode, StringComparison.OrdinalIgnoreCase))
            ?? throw new IOException("Choose Neutral (Native), Hybrid, Online or Offline Only.");
    }

    private static string StandardSdkIdentifier(string value, string name)
    {
        // Typed arguments only, never arbitrary MSBuild properties or a web
        // deployment profile. The SDK validates the actual framework/RID.
        if (!Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9.-]{0,79}\z", RegexOptions.CultureInvariant))
            throw new IOException("Invalid requested " + name + ".");
        return value;
    }

    private async Task<StandardDotNetResult> RunStandardDotNetAsync(DeploymentProfile selected, bool publish,
        StandardDotNetOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_iisAttempt is { IsDisposed: false })
            throw new IOException("Standard artifact production cannot run inside a deployment attempt.");
        var profile = selected.SnapshotForHealth();
        var mode = StandardDependencyMode(options.DependencyMode);
        var operation = publish ? "dotnet publish" : "dotnet build";
        var trace = new BuildPerformanceTrace(publish ? "Publish Folder" : "Fast Local Test", mode);
        LastPerformanceSnapshot = trace;
        using var commandTrace = _runner.BeginPerformanceTrace(trace);
        string? attemptRoot = null;
        try
        {
            var settings = _appData.GetSettings();
            if (settings.IsReadOnlyFallback) throw new IOException("Software Settings are unreadable.");
            var configuration = options.Configuration ?? (publish ? "Release" : settings.BuildCleanup.LocalBuildConfiguration);
            if (configuration is not ("Debug" or "Release"))
                throw new IOException("Choose Debug or Release.");
            var root = DeploymentPathSafety.Normalize(profile.SourceFolder);
            var project = DeploymentPathSafety.Normalize(profile.ApiProjectPath);
            if (!Directory.Exists(root) || !File.Exists(project) ||
                !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
                !DeploymentPathSafety.Contains(root, project) ||
                WorkspaceSynchronizer.IsExcluded(Path.GetRelativePath(root, project)))
                throw new IOException("Choose an existing .NET project inside the selected source folder.");
            var framework = options.TargetFramework is { } tfm ? StandardSdkIdentifier(tfm, "target framework") : null;
            var runtime = options.RuntimeIdentifier is { } rid ? StandardSdkIdentifier(rid, "runtime identifier") : null;

            profile.SourceFolder = root;
            profile.ApiProjectPath = project;
            profile.LocalBuildConfiguration = configuration;
            profile.DependencyResolutionMode = mode;
            profile.OfflineBuild = IsOfflineOnly(profile);
            _sourceInventoryPrefetch.Cancel();
            // The same checkout lease as the existing GUI build; no source
            // mirror, complete source fingerprint or environment/installer scan.
            using var lease = AcquireDirectCheckoutLease(profile);
            if (!GenericSourceDiscovery.IsExplicitAspNetCoreProject(project))
                throw new IOException("Standard artifact production currently supports literal Microsoft.NET.Sdk.Web C# projects. Use the existing technology-specific workflow for other projects.");
            using var offlineNpm = profile.OfflineBuild
                ? _runner.BeginOfflineNpmEnvironment(GetOfflinePaths(profile).NpmCache) : null;
            var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");

            string? output = null;
            string? incomplete = null;
            if (publish)
            {
                // Initial contract: fresh private output per invocation, never
                // the source or a caller-provided hosting destination. AUD-30
                // introduces proven incremental output ownership/reuse.
                var container = DeploymentPathSafety.RequireApplicationDirectory(Path.Combine(_appData.Root, "StandardPublishOutputs"));
                DeploymentPathSafety.RequireSeparate(root, container);
                // No IIS query, target existence check or hosting configuration
                // is required. Reject an explicitly configured overlapping path
                // lexically; an unset/invalid non-target does not gate publishing.
                if (Path.IsPathFullyQualified(profile.HostingRoot ?? ""))
                {
                    var host = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.HostingRoot));
                    if (DeploymentPathSafety.Contains(host, container) || DeploymentPathSafety.Contains(container, host))
                        throw new IOException("Standard publish output overlaps the configured hosting folder. Choose separate GWD application storage.");
                }
                Directory.CreateDirectory(container);
                attemptRoot = DeploymentPathSafety.RelativeFile(container, Guid.NewGuid().ToString("N"));
                if (Directory.Exists(attemptRoot) || File.Exists(attemptRoot))
                    throw new IOException("Unique publish attempt already exists.");
                Directory.CreateDirectory(attemptRoot);
                incomplete = DeploymentPathSafety.RelativeFile(attemptRoot, ".gwd-standard-publish-incomplete");
                using (var marker = new FileStream(incomplete, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    marker.Write(System.Text.Encoding.UTF8.GetBytes(DateTimeOffset.UtcNow.ToString("O")));
                    marker.Flush(flushToDisk: true);
                }
                output = DeploymentPathSafety.RelativeFile(attemptRoot, "payload");
                Directory.CreateDirectory(output);
            }

            var arguments = $"{(publish ? "publish" : "build")} \"{project}\" -c {configuration}" +
                (framework is null ? "" : $" --framework {framework}") +
                (runtime is null ? "" : $" --runtime {runtime}") +
                (options.SelfContained.HasValue ? $" --self-contained {options.SelfContained.Value.ToString().ToLowerInvariant()}" : "") +
                (output is null ? "" : $" -o \"{output}\"") +
                BuildRestoreProperties(profile) + " --verbosity minimal";

            _runner.Report($"[STANDARD] {operation}; dependency policy={mode}. SDK/MSBuild owns required targets, restore and frontend.");
            _runner.Report("[STANDARD] No GWD deployment, IIS/SQL, separate npm build, cache cleaning or automatic retry.");
            ct.ThrowIfCancellationRequested();
            OperationPerformanceBaseline.Current?.MarkPhase(publish ? "Standard dotnet publish" : "Standard dotnet build");
            var result = await trace.MeasureAsync(operation, () => _runner.RunAsync(dotnet, arguments, root, ct));
            ct.ThrowIfCancellationRequested();
            if (result.ExitCode != 0) throw new StandardDotNetCommandException(operation, result.ExitCode);

            if (output is not null)
            {
                // An exit code is not an output inventory. Only this fresh
                // non-empty output is returned; no claim of runtime acceptance.
                OperationPerformanceBaseline.Current?.MarkPhase("Publish output qualification");
                DeploymentPathSafety.Normalize(output);
                if (!Directory.EnumerateFiles(output, "*", SearchOption.TopDirectoryOnly).Any())
                    throw new IOException("Publish returned success but produced no root files.");
                ct.ThrowIfCancellationRequested();
                File.Move(incomplete!, DeploymentPathSafety.RelativeFile(attemptRoot!, ".gwd-standard-publish-completed"), overwrite: false);
                _runner.Report("[PUBLISH] Standard folder output completed: " + output);
            }
            else _runner.Report("[COMPILE] PASS — dotnet returned exit code 0.");

            return new(configuration, mode, root, project, output, result.ExitCode, framework, runtime, options.SelfContained);
        }
        catch
        {
            if (attemptRoot is not null)
                _runner.Report("[PUBLISH] Failed or incomplete attempt retained for diagnosis: " + attemptRoot);
            throw;
        }
        finally
        {
            trace.Complete();
            _runner.Report($"[PERF] Standard artifact pipeline total: {trace.TotalElapsed:hh\\:mm\\:ss\\.fff}.");
        }
    }
}
