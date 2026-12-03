using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // GUI Compile Only for a selected modern .NET project. No deployment
    // profile, staging, backup, database, IIS, Git or source-copy pipeline.
    internal async Task CompileSelectedDotNetOnlyAsync(DeploymentProfile selected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (selected.BuildMode != "Fast Local Test")
            throw new InvalidOperationException("Compile Only mode is required.");
        var profile = selected.SnapshotForHealth();
        var settings = _appData.GetSettings();
        if (settings.IsReadOnlyFallback)
            throw new IOException("Software Settings are unreadable.");
        profile.LocalBuildConfiguration = settings.BuildCleanup.LocalBuildConfiguration;
        if (profile.LocalBuildConfiguration is not ("Debug" or "Release"))
            throw new IOException("Choose Debug or Release in Software Settings.");
        var root = DeploymentPathSafety.Normalize(profile.SourceFolder);
        var project = DeploymentPathSafety.Normalize(profile.ApiProjectPath);
        if (!Directory.Exists(root) || !File.Exists(project) ||
            !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
            !DeploymentPathSafety.Contains(root, project))
            throw new IOException("Choose an existing .NET project inside the selected source folder.");

        // The small checkout lock prevents two GWD builds writing the same
        // generated files concurrently; it does not scan or copy the checkout.
        profile.SourceFolder = root;
        profile.ApiProjectPath = project;
        profile.DependencyResolutionMode = NormalizeDependencyMode(profile.DependencyResolutionMode);
        profile.OfflineBuild = IsOfflineOnly(profile);
        _sourceInventoryPrefetch.Cancel();
        using var lease = AcquireDirectCheckoutLease(profile);
        using var offlineNpm = profile.OfflineBuild
            ? _runner.BeginOfflineNpmEnvironment(GetOfflinePaths(profile).NpmCache) : null;
        var trace = new BuildPerformanceTrace("Fast Local Test", profile.DependencyResolutionMode);
        LastPerformanceSnapshot = trace;
        using var commandTrace = _runner.BeginPerformanceTrace(trace);
        try
        {
            var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
            var arguments = $"build \"{project}\" -c {profile.LocalBuildConfiguration}" +
                BuildRestoreProperties(profile) + " --verbosity minimal";
            _runner.Report("[COMPILE] Direct .NET build; MSBuild owns project targets. No separate GWD npm build, IIS, SQL, Git, publish or deployment.");
            var result = await trace.MeasureAsync("dotnet build",
                () => _runner.RunAsync(dotnet, arguments, root, ct));
            ct.ThrowIfCancellationRequested();
            if (result.ExitCode != 0)
                throw new IOException($"dotnet build exited with code {result.ExitCode}. See the build log.");
            _runner.Report("[COMPILE] PASS — dotnet returned exit code 0.");
        }
        finally
        {
            trace.Complete();
            _runner.Report($"[PERF] Compile pipeline total: {trace.TotalElapsed:hh\\:mm\\:ss\\.fff}.");
        }
    }
}
