using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private void VerifyPublishPayload(string folder, string source, string project, StandardDotNetOptions options,
        CancellationToken ct)
    {
        DeploymentPathSafety.RequirePlainTree(folder);
        var projectXml = XDocument.Load(project);
        var properties = projectXml.Root?.Elements()
            .Where(x => x.Name.LocalName == "PropertyGroup").SelectMany(x => x.Elements()).ToArray() ?? [];
        var skipWebConfig = properties.Any(x =>
            x.Name.LocalName == "IsTransformWebConfigDisabled" &&
            x.Value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) &&
            x.Attribute("Condition") is null && x.Parent?.Attribute("Condition") is null);
        string identity;
        if (File.Exists(Path.Combine(folder, "web.config")))
            identity = Path.GetFileNameWithoutExtension(PublishedWebApplication.Inspect(folder, inspectTree: false).ApplicationBinary);
        else if (skipWebConfig)
        {
            var candidates = Directory.GetFiles(folder, "*.runtimeconfig.json");
            if (candidates.Length != 1) throw new IOException("Cannot identify one startup application without web.config.");
            identity = Path.GetFileName(candidates[0])[..^".runtimeconfig.json".Length];
        }
        else throw new IOException("Web SDK publish produced no web.config and declares no exemption.");

        var managed = DeploymentPathSafety.RelativeFile(folder, identity + ".dll");
        if (!File.Exists(managed) || !string.Equals(AssemblyName.GetAssemblyName(managed).Name, identity,
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("Published startup assembly is missing or does not match its hosting identity.");
        using var runtime = OpenPublishJson(folder, identity + ".runtimeconfig.json");
        var tfm = runtime.RootElement.GetProperty("runtimeOptions").GetProperty("tfm").GetString();
        if (string.IsNullOrWhiteSpace(tfm) ||
            (options.TargetFramework is { } requested && !requested.Equals(tfm, StringComparison.OrdinalIgnoreCase) &&
             !requested.StartsWith(tfm + "-", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Published runtime framework does not match the selected framework.");
        using var deps = OpenPublishJson(folder, identity + ".deps.json");
        var target = deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString();
        if (string.IsNullOrWhiteSpace(target) || !deps.RootElement.GetProperty("targets").TryGetProperty(target, out _) ||
            (options.RuntimeIdentifier is { } rid && !target.EndsWith("/" + rid, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Dependency manifest has an invalid or unexpected runtime target.");
        if (options.SelfContained == true && !File.Exists(Path.Combine(folder, "coreclr.dll")) &&
            !File.Exists(Path.Combine(folder, "libcoreclr.so")) && !File.Exists(Path.Combine(folder, "libcoreclr.dylib")))
            throw new IOException("Self-contained publish did not produce the runtime files required by this validation profile.");

        var projectDir = Path.GetDirectoryName(project)!;
        var spa = properties.Any(x => x.Name.LocalName == "SpaRoot" &&
            !Path.IsPathRooted(x.Value.Trim()) && !x.Value.Contains('$') &&
            File.Exists(Path.Combine(projectDir, x.Value.Trim(), "package.json")));
        var web = Path.Combine(folder, "wwwroot");
        var index = Path.Combine(web, "index.html");
        if (spa && !File.Exists(index)) throw new IOException("The declared SPA has no published wwwroot/index.html.");
        if (File.Exists(index))
        {
            if (new FileInfo(index).Length is <= 0 or > 4 * 1024 * 1024)
                throw new IOException("Published index.html is empty or outside the validation size limit.");
            var html = File.ReadAllText(index);
            foreach (Match match in Regex.Matches(html, @"\b(?:src|href)\s*=\s*[""'](?<asset>(?:\./|/)?assets/[^""']+)[""']",
                         RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2)))
            {
                ct.ThrowIfCancellationRequested();
                var asset = match.Groups["asset"].Value.Split('?', '#')[0];
                if (asset.StartsWith("./", StringComparison.Ordinal)) asset = asset[2..];
                var file = DeploymentPathSafety.RelativeFile(web, Uri.UnescapeDataString(asset.TrimStart('/')));
                if (!File.Exists(file) || new FileInfo(file).Length == 0)
                    throw new IOException("Published HTML references a missing or empty local asset.");
            }
        }
        foreach (var manifest in Directory.GetFiles(folder, "*.staticwebassets*.json"))
        {
            ct.ThrowIfCancellationRequested();
            using var metadata = OpenPublishJson(folder, Path.GetFileName(manifest));
            if (metadata.RootElement.ValueKind != JsonValueKind.Object)
                throw new IOException("Static web asset manifest does not contain an object.");
        }
        foreach (var declaration in projectXml.Descendants().Where(x => x.Name.LocalName == "Content"))
        {
            ct.ThrowIfCancellationRequested();
            const string releaseMetadata = "deployment.manifest.json";
            var destination = (string?)declaration.Attribute("TargetPath") ?? (string?)declaration.Attribute("Link");
            if (!string.Equals(destination, releaseMetadata, StringComparison.OrdinalIgnoreCase) ||
                (string?)declaration.Attribute("CopyToPublishDirectory") is not ("Always" or "PreserveNewest" or "IfDifferent"))
                continue;
            var include = (string?)declaration.Attribute("Include");
            if (string.IsNullOrWhiteSpace(include) || include.Contains('$') || include.Contains('*')) continue;
            var original = DeploymentPathSafety.Normalize(Path.Combine(projectDir, include));
            if (!DeploymentPathSafety.Contains(source, original) || !File.Exists(original))
                throw new IOException("Declared release metadata is not a readable source file.");
            var observed = SourceMetadata.ReadJsonWithSha256(
                DeploymentPathSafety.RelativeFile(folder, releaseMetadata), 64 * 1024 * 1024);
            using var published = observed.Document;
            using var expected = File.OpenRead(original);
            if (!string.Equals(observed.Sha256, Convert.ToHexString(SHA256.HashData(expected)), StringComparison.Ordinal))
                throw new IOException("Published release metadata does not match its current project source.");
        }
        ReportPublishProgressBestEffort("[PUBLISH] Output verification passed for startup, runtime/dependencies and declared web/release files. Runtime NOT_VERIFIED.");
    }

    private void ReportPublishProgressBestEffort(string message)
    {
        try { _runner.Report(message); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            try { InternalDiagnostics.Record(ex, "Report Publish Only progress"); } catch { }
        }
    }

    private static JsonDocument OpenPublishJson(string directory, string relative)
    {
        var path = DeploymentPathSafety.RelativeFile(directory, relative);
        if (!File.Exists(path) || new FileInfo(path).Length is <= 0 or > 64 * 1024 * 1024)
            throw new IOException("Missing, empty or oversized publish metadata: " + relative);
        using var file = File.OpenRead(path);
        return JsonDocument.Parse(file);
    }
}
