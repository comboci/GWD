using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private async Task CheckPublishToolchainAsync(string dotnet, string root, string project, string sdkWorkingDirectory, CancellationToken ct,
        bool compileOnly = false)
    {
        for (var dir = new DirectoryInfo(sdkWorkingDirectory); dir is not null; dir = dir.Parent)
        {
            var global = Path.Combine(dir.FullName, "global.json");
            if (!File.Exists(global)) continue;
            using var config = ReadToolchainJson(global);
            var sdk = Property(config.RootElement, "sdk");
            var requested = Value(sdk, "version");
            var rollForward = Value(sdk, "rollForward");
            _runner.Report("[PREFLIGHT] global.json SDK=" + (requested ?? "resolver default") +
                "; rollForward=" + (rollForward ?? "resolver default") + ".");
            break;
        }
        await VerifyVersionAsync(dotnet, sdkWorkingDirectory, "SDK", null, ct);
        if (compileOnly)
        {
            var projectConfig = Path.Combine(Path.GetDirectoryName(project)!, "NuGet.Config");
            var rootConfig = Path.Combine(root, "NuGet.Config");
            _runner.Report("[PREFLIGHT] NuGet.Config in selected root/project: " +
                (File.Exists(projectConfig) || File.Exists(rootConfig) ? "present" : "not found at those levels") +
                "; Native NuGet evaluates the complete configuration hierarchy.");
        }
        if (compileOnly && IsCompileSolution(project))
        {
            _runner.Report("[PREFLIGHT] Solution frameworks and per-project toolchain contracts are evaluated by MSBuild.");
            return;
        }
        var xml = compileOnly ? ReadCompileXml(project) : XDocument.Load(project).Root;
        var declarations = xml?.Elements().Where(e => e.Name.LocalName == "PropertyGroup")
            .SelectMany(e => e.Elements()).ToArray() ?? [];
        var frameworks = declarations.Where(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks")
            .Select(e => e.Value.Trim()).Distinct().ToArray();
        _runner.Report("[PREFLIGHT] Literal framework declarations: " +
            (frameworks.Length == 0 ? "none in startup project; resolved by MSBuild." : string.Join(", ", frameworks)));
        if (compileOnly)
        {
            var literal = declarations.Where(e => e.Name.LocalName is "RuntimeIdentifier" or "RuntimeIdentifiers" or "Platform" or "Platforms" or "PlatformTarget")
                .Select(e => e.Name.LocalName + "=" + e.Value.Trim()).Distinct().ToArray();
            if (literal.Length > 0) _runner.Report("[PREFLIGHT] Literal runtime/platform declarations (not evaluated): " + string.Join(", ", literal));
        }
        var projectDir = Path.GetDirectoryName(project)!;
        var packages = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(projectDir, "package.json") };
        // For compile, do not treat an unrelated repository-root package.json
        // as a requirement for a nested SDK library.
        if (!compileOnly) packages.Add(Path.Combine(root, "package.json"));
        foreach (var item in declarations.Where(e => e.Name.LocalName == "SpaRoot"))
        {
            var relative = item.Value.Trim();
            if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Contains('$') || relative.Contains('%')) continue;
            var folder = DeploymentPathSafety.Normalize(Path.Combine(projectDir, relative));
            if (DeploymentPathSafety.Contains(root, folder)) packages.Add(Path.Combine(folder, "package.json"));
        }
        foreach (var path in packages.Where(File.Exists))
            await CheckNodeToolchainAsync(path, ct);
    }

    private static JsonDocument ReadToolchainJson(string file)
    {
        using var stream = File.OpenRead(DeploymentPathSafety.Normalize(file));
        return JsonDocument.Parse(stream, new JsonDocumentOptions
        {
            AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
        });
    }
    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;
    private static string? Value(JsonElement value, string name)
    {
        var item = Property(value, name);
        return item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    }
    private static bool Exact(string? version) => version is not null &&
        Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+\z", RegexOptions.CultureInvariant);

    private async Task CheckNodeToolchainAsync(string path, CancellationToken ct, string? npmExecutable = null)
    {
        ct.ThrowIfCancellationRequested();
        using var manifest = ReadToolchainJson(path);
        var json = manifest.RootElement;
        var dev = Property(json, "devEngines");
        var engines = Property(json, "engines");
        var runtime = Property(dev, "runtime");
        var manager = Property(dev, "packageManager");
        var lockPath = Path.Combine(Path.GetDirectoryName(path)!, "package-lock.json");
        string? node = Exact(Value(engines, "node")) ? Value(engines, "node") : null;
        string? npm = Exact(Value(engines, "npm")) ? Value(engines, "npm") : null;
        if (Value(runtime, "name") == "node" && Value(runtime, "onFail") is not ("warn" or "ignore") &&
            Exact(Value(runtime, "version"))) node = Value(runtime, "version");
        if (Value(manager, "name") == "npm" && Value(manager, "onFail") is not ("warn" or "ignore") &&
            Exact(Value(manager, "version"))) npm = Value(manager, "version");
        if (Value(json, "packageManager") is { } packageManager && packageManager.StartsWith("npm@", StringComparison.Ordinal))
        {
            var declared = packageManager[4..].Split('+')[0];
            if (Exact(declared))
            {
                if (npm is not null && npm != declared) throw new IOException("Conflicting npm toolchain declarations.");
                npm = declared;
            }
        }
        if (File.Exists(lockPath))
        {
            using var packageLock = ReadToolchainJson(lockPath);
            var lockVersion = Property(packageLock.RootElement, "lockfileVersion");
            _runner.Report("[PREFLIGHT] package-lock format: " + lockVersion + " (not an npm version pin).");
        }
        // Ranges, arrays and dynamically evaluated project rules belong to npm/MSBuild.
        // Verify exact local pins, never install or select a generic MSI here.
        var installedNode = npmExecutable is null ? "node.exe" :
            OperatingSystem.IsWindows() ? CommandRunner.ResolveNpmNodeExecutable(Path.GetDirectoryName(npmExecutable)!) :
            EnvironmentService.ResolveExecutable("node.exe", Path.Combine(Path.GetDirectoryName(npmExecutable)!, "node.exe"));
        if (node is not null || npm is not null)
            await VerifyVersionAsync(installedNode,
                Path.GetDirectoryName(path)!, "Node", node, ct);
        if (npm is not null)
            await VerifyVersionAsync(npmExecutable ?? "npm.cmd", Path.GetDirectoryName(path)!, "npm", npm, ct);
    }

    private async Task VerifyVersionAsync(string executable, string directory, string label,
        string? expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await _runner.RunAsync(executable, "--version", directory, ct, TimeSpan.FromSeconds(30));
        var lines = result.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (result.ExitCode != 0 || !lines.Any(line => Regex.IsMatch(line, @"\Av?[0-9]+\.[0-9]+\.[0-9]+(?:[-+][A-Za-z0-9.+-]+)?\z")))
            throw new IOException("Could not verify local " + label + ". Use the project toolchain; no installer was run.");
        if (expected is not null && !lines.Any(line => line.TrimStart('v') == expected))
            throw new IOException($"Project requires {label} {expected}. Install or select that version outside this operation.");
    }
}
