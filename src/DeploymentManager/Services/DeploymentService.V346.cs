using GenericWeb.DeploymentManager.Models;
using System.Text.Json;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Recognize an explicit project-owned frontend build target. Other
    // target graphs retain the existing GWD frontend-owner path.
    private static bool HasProjectOwnedLocalFrontend(DeploymentProfile profile)
    {
        if (!profile.RequiresNode) return false;
        var project = XDocument.Parse(SourceMetadata.ReadText(profile.ApiProjectPath, 1024 * 1024));
        return project.Descendants().Where(x => x.Name.LocalName == "Target")
            .Any(target => ((string?)target.Attribute("BeforeTargets") ?? "")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(x => x is "PrepareForBuild" or "BeforeBuild") &&
                target.Elements().Where(x => x.Name.LocalName == "Exec")
                .Any(exec => System.Text.RegularExpressions.Regex.IsMatch(
                    ((string?)exec.Attribute("Command") ?? "").Trim(),
                    @"\Anpm(?:\.cmd)?\s+run\s+build(?:[:\w.-]+)?(?:\s|\z)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)));
    }

    private async Task BuildMinimalLocalTestAsync(DeploymentProfile profile, string output,
        BuildPerformanceTrace trace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        trace.AddSkipped("Extended source verification", "OFF: no source SHA256 inventory, input receipt or GWD source fingerprint.");
        trace.AddSkipped("Fast fingerprint scan", "MSBuild owns incremental compilation.");
        var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
        var client = profile.RequiresNode ? FindClientFolder(profile)
            ?? throw new IOException("Node.js is required but no associated frontend was found.") : null;
        // Offline Only keeps the explicit local-only dependency owner instead
        // of invoking a project npm target that might download packages.
        var projectOwnsFrontend = client is not null && !profile.OfflineBuild && HasProjectOwnedLocalFrontend(profile);
        var gwdOwnsFrontend = client is not null && !projectOwnsFrontend;
        if (gwdOwnsFrontend)
        {
            var npm = EnvironmentService.ResolveExecutable("npm.cmd", @"C:\Program Files\nodejs\npm.cmd");
            var toolchain = await trace.MeasureAsync("Frontend toolchain",
                () => FastToolchainHashAsync(profile, client!, ct), "Explicit GWD frontend owner; locked dependency receipt.");
            var installed = await EnsureLockedFrontendDependenciesAsync(profile, client!, npm, toolchain,
                false, trace, ct);
            var build = await trace.MeasureAsync("Frontend build",
                () => _runner.RunAsync(npm, "run build --loglevel=error", client, ct));
            if (build.ExitCode != 0 && !installed && LooksLikeMissingBuildTool(build))
            {
                await RepairFrontendDependenciesAsync(npm, client!, profile, ct);
                WriteNpmDependencyReceipt(profile, client!, toolchain);
                build = await trace.MeasureAsync("Frontend build retry",
                    () => _runner.RunAsync(npm, "run build --loglevel=error", client, ct));
            }
            if (build.ExitCode != 0) ThrowBuildFailure(npm, build);
        }
        else
            trace.AddSkipped("GWD frontend build", projectOwnsFrontend
                ? "The selected project explicitly owns its frontend target."
                : "No Node frontend declared.");

        // Neutral uses implicit restore. Explicit policies retain the selected
        // local feed/cache settings and prevent a duplicate implicit restore.
        var restoreArgument = "";
        if (profile.DependencyResolutionMode != "Neutral")
        {
            var paths = GetOfflinePaths(profile);
            Directory.CreateDirectory(paths.NugetPackages);
            var config = profile.OfflineBuild ? WriteNugetConfig(profile, offlineOnly: true)
                : profile.DependencyResolutionMode == "Hybrid" ? WriteNugetConfig(profile, offlineOnly: false) : null;
            var restore = BuildSourceRestoreArguments(profile, paths.NugetPackages, config, profile.OfflineBuild);
            if (projectOwnsFrontend)
                restore = restore.Replace(" -p:SkipClientBuild=true", "", StringComparison.Ordinal);
            await trace.MeasureAsync("dotnet local restore",
                () => _runner.RunCheckedAsync(dotnet, restore, profile.SourceFolder, ct),
                "Explicit dependency policy; standard NuGet incremental restore.");
            restoreArgument = " --no-restore";
        }
        else trace.AddSkipped("Separate dotnet restore", "Neutral: implicit restore belongs to dotnet build.");

        var arguments = $"build \"{profile.ApiProjectPath}\" -c {profile.LocalBuildConfiguration}{restoreArgument}" +
            (gwdOwnsFrontend ? " -p:SkipClientBuild=true" : "") + " --verbosity minimal";
        await trace.MeasureAsync("dotnet incremental build", async () =>
        {
            var result = await _runner.RunAsync(dotnet, arguments, profile.SourceFolder, ct);
            if (result.ExitCode != 0) ThrowBuildFailure(dotnet, result);
        }, "Standard MSBuild incremental build; no forced clean or fingerprint-based rebuild.");

        // Local operation receipt only, not a release provenance statement.
        File.WriteAllText(Path.Combine(output, ".gwd-local-build.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, status = "BUILD_SUCCEEDED",
            configuration = profile.LocalBuildConfiguration, finishedUtc = DateTime.UtcNow,
            sourceVerification = "EXTENDED_NOT_PERFORMED",
            frontendOwner = projectOwnsFrontend ? "MSBuild" : gwdOwnsFrontend ? "GWD" : "None"
        }));
        trace.AddSkipped("dotnet publish", "Fast Local Test does not publish.");
        trace.AddSkipped("IIS activation", "Fast Local Test does not modify IIS.");
        _runner.Report("[LOCAL] Standard incremental build succeeded; no deployment or runtime verification was performed.");
    }
}
