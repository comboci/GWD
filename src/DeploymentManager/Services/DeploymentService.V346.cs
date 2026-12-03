using GenericWeb.DeploymentManager.Models;
using System.Text.Json;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private static bool HasProjectOwnedLocalFrontend(DeploymentProfile profile)
    {
        if (!profile.RequiresNode || !File.Exists(profile.ApiProjectPath)) return false;
        var project = DeploymentPathSafety.Normalize(profile.ApiProjectPath);
        var root = DeploymentPathSafety.Normalize(profile.SourceFolder);
        var files = new Queue<string>();
        files.Enqueue(project);
        var directory = Path.GetDirectoryName(project)!;
        foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
        {
            for (var dir = directory; dir is not null && DeploymentPathSafety.Contains(root, dir); dir = Path.GetDirectoryName(dir))
            {
                var buildFile = Path.Combine(dir, name);
                if (SourceMetadata.OptionalFile(buildFile)) { files.Enqueue(buildFile); break; }
            }
        }

        // Follow literal local imports and the build/publish hooks that can call a frontend target.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Build", "BeforeBuild", "AfterBuild", "PrepareForBuild", "CoreBuild", "Compile", "CoreCompile", "GetCopyToOutputDirectoryItems" };
        if (profile.BuildMode != "Fast Local Test")
            active.UnionWith(new[] { "Publish", "BeforePublish", "AfterPublish", "PrepareForPublish", "ComputeFilesToPublish",
                "GetCopyToPublishDirectoryItems", "CopyFilesToPublishDirectory", "PipelinePreDeployCopyAllFilesToOneFolder" });
        var targets = new List<XElement>();
        var dependencies = new List<XElement>();
        while (files.TryDequeue(out var path))
        {
            if (!seen.Add(path)) continue;
            var xml = XDocument.Parse(SourceMetadata.ReadText(path, 2 * 1024 * 1024));
            targets.AddRange(xml.Descendants().Where(x => x.Name.LocalName == "Target"));
            dependencies.AddRange(xml.Descendants().Where(x => x.Parent?.Name.LocalName == "PropertyGroup" &&
                x.Name.LocalName.EndsWith("DependsOn", StringComparison.OrdinalIgnoreCase)));
            foreach (var import in xml.Descendants().Where(x => x.Name.LocalName == "Import"))
            {
                var value = ((string?)import.Attribute("Project") ?? "")
                    .Replace("$(MSBuildThisFileDirectory)", Path.GetDirectoryName(path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    .Replace("$(MSBuildProjectDirectory)", directory, StringComparison.OrdinalIgnoreCase);
                if (value.Length == 0 || value.IndexOfAny(new[] { '$', '@', '%', '*', '?' }) >= 0) continue;
                var imported = Path.GetFullPath(value, Path.GetDirectoryName(path)!);
                if (DeploymentPathSafety.Contains(root, imported) && SourceMetadata.OptionalFile(imported)) files.Enqueue(imported);
            }
        }

        static string[] Names(string? value) => (value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int previous;
        do
        {
            previous = active.Count;
            foreach (var property in dependencies)
                if (active.Contains(property.Name.LocalName[..^9])) active.UnionWith(Names(property.Value));
            foreach (var target in targets)
            {
                var name = (string?)target.Attribute("Name") ?? "";
                if (Names((string?)target.Attribute("BeforeTargets")).Any(active.Contains) ||
                    Names((string?)target.Attribute("AfterTargets")).Any(active.Contains)) active.Add(name);
                if (!active.Contains(name)) continue;
                active.UnionWith(Names((string?)target.Attribute("DependsOnTargets")));
                foreach (var call in target.Elements().Where(x => x.Name.LocalName == "CallTarget"))
                    active.UnionWith(Names((string?)call.Attribute("Targets")));
                if (target.Descendants().Where(x => x.Name.LocalName == "Exec").Any(exec =>
                    System.Text.RegularExpressions.Regex.IsMatch((string?)exec.Attribute("Command") ?? "",
                        @"(?:^|&&|\|\||[\r\n])\s*(?:call\s+)?npm(?:\.cmd)?\s+(?:--prefix\s+(?:""[^""]+""|\S+)\s+)?run(?:-script)?\s+build(?:[:\w.-]+)?(?:\s|$)",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase))) return true;
            }
        } while (active.Count != previous);
        return false;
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
        // Dependency policy must not change who owns the frontend build.
        // Commands inside the project target remain project-owned commands.
        var projectOwnsFrontend = client is not null && HasProjectOwnedLocalFrontend(profile);
        var gwdOwnsFrontend = client is not null && !projectOwnsFrontend;
        if (gwdOwnsFrontend)
        {
            var npm = EnvironmentService.ResolveExecutable("npm.cmd", @"C:\Program Files\nodejs\npm.cmd");
            var toolchain = await trace.MeasureAsync("Frontend toolchain",
                () => FrontendToolchainKeyAsync(client!, npm, ct), "Explicit GWD frontend owner; locked dependency receipt.");
            var installed = await EnsureLockedFrontendDependenciesAsync(profile, client!, npm, toolchain,
                trace, ct);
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

        var arguments = $"build \"{profile.ApiProjectPath}\" -c {profile.LocalBuildConfiguration}" +
            BuildRestoreProperties(profile) + (gwdOwnsFrontend ? " -p:SkipClientBuild=true" : "") + " --verbosity minimal";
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
