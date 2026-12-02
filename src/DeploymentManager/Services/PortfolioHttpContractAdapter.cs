using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// The fixed names below describe the adapter's executable/package ABI, NOT
// the directory name or the editable application/profile identity.
internal sealed partial class PortfolioHttpContractAdapter : IProjectDeploymentAdapter
{
    internal const string ContractId = "portfolio-http-schema3";
    internal const string ReleaseManifest = "nsp-portfolio-release.json";
    internal const string AssemblyName = "NSP.Portfolio.Server";
    internal static readonly string[] EditorInputs = ["index.html", "Portfolio Instruction/feature.js", "Portfolio Instruction/feature.json", "Portfolio Instruction/SECTIONS_STRUCTURE.json"];
    internal static readonly string[] Migrations = ["001_baseline.sql", "002_workspace_receipts.sql", "003_page_assets.sql"];
    private static readonly string[] EmbeddedEditor = ["Editor/workspace-client.js", "Editor/sha256-http.js", "Editor/storage-bridge.js", "Editor/repository-bridge.js"];
    internal static readonly string[] PublishInputs = [AssemblyName + ".dll", AssemblyName + ".deps.json", AssemblyName + ".runtimeconfig.json", "web.config", .. EditorInputs.Select(p => "EditorSource/" + p)];
    public string Id => ContractId;
    private const string ServerEditorInput = "Editor/portfolio-editor.html.in";
    private const string SqliteSchemaInput = "Sqlite/schema3.sql";
    // Repository paths and publish paths are distinct. A server-only source has
    // no root HTML entry point; its internal editor is published under EditorSource.
    internal static IEnumerable<string> RequiredSourceInputs(bool sqlite) =>
        EditorInputs.Where(p=>!sqlite || p!="index.html")
        .Concat(sqlite ? new[]{"server/"+ServerEditorInput,"server/"+SqliteSchemaInput,"server/PortfolioDatabase.cs"} : Array.Empty<string>());
    private static bool SourceSupportsSQLite(string projectFile) => Xml(projectFile).Root!
        .Elements("ItemGroup").Elements("PackageReference").Any(e => (string?)e.Attribute("Include") == "Microsoft.Data.Sqlite");
    internal static bool PackageSupportsSQLite(string root)
    {
        if (!File.Exists(Path.Combine(root,"Microsoft.Data.Sqlite.dll"))) return false;
        using var deps = JsonDocument.Parse(Text(Path.Combine(root, AssemblyName+".deps.json"), 8*1024*1024));
        if (!deps.RootElement.GetProperty("libraries").EnumerateObject().Any(x => x.Name.StartsWith("Microsoft.Data.Sqlite/",StringComparison.Ordinal))) return false;
        var editor = Text(Path.Combine(root,"EditorSource","index.html"), 4*1024*1024);
        return !Regex.IsMatch(editor,@"indexedDB\s*\.\s*open\s*\(|showDirectoryPicker\s*\(|showSaveFilePicker\s*\(",RegexOptions.IgnoreCase)
            && editor.Contains("SERVER_TRANSPORT_REQUIRED",StringComparison.Ordinal);
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    private static string Text(string file, int maximum = 1024 * 1024)
    {
        DeploymentPathSafety.Normalize(file);
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > maximum) throw new IOException("Required contract input missing or oversized: " + file);
        return File.ReadAllText(file);
    }
    private static XDocument Xml(string file)
    {
        using var input = new StringReader(Text(file));
        using var reader = XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }
    private static void Need(bool condition, string detail) { if (!condition) throw new InvalidDataException(detail); }
    private static string SingleProperty(XElement project, string property) => project.Elements("PropertyGroup").SelectMany(g => g.Elements(property)).Single().Value.Trim();
    private static bool VersionOk(string? version) => version is not null && Regex.IsMatch(version, @"\A0\.4\.[0-9]+\z") && Version.TryParse(version, out var v) && v >= new Version(0, 4, 3);

    public ProjectDeploymentRoute? Probe(string root, bool explicitlyClaimed, CancellationToken ct)
    {
        var server = Path.Combine(root, "server");
        var projectCandidates = Directory.Exists(server) ? Directory.GetFiles(server, "*.csproj", SearchOption.TopDirectoryOnly) : Array.Empty<string>();
        var releaseSource = Path.Combine(server, "PortfolioRelease.cs");
        // Signature from the real source layout and XML manifest. Even a damaged
        // signature-bearing project must not fall through into generic SQL/IIS.
        var sourceClaim = Exists(releaseSource) || projectCandidates.Any(p =>
        {
            try { return Xml(p).Root?.Elements("PropertyGroup").Elements("AssemblyName").Any(e => e.Value.Trim() == AssemblyName) == true; }
            catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException) { return Path.GetFileNameWithoutExtension(p) == AssemblyName; }
        });
        var directPackage = Exists(Path.Combine(root, ReleaseManifest)) || Exists(Path.Combine(root, AssemblyName + ".dll"));
        var nestedPackage = Exists(Path.Combine(root, "publish", ReleaseManifest)) || Exists(Path.Combine(root, "publish", AssemblyName + ".dll"));
        if (!sourceClaim && (Exists(Path.Combine(root, "PortfolioRelease.cs")) || Directory.GetFiles(root, "*.csproj", SearchOption.TopDirectoryOnly).Any(p => Path.GetFileNameWithoutExtension(p) == AssemblyName)))
            return new(Id, root, null, null, null, "Select the repository root, not its server subfolder.", true);
        if (!explicitlyClaimed && !sourceClaim && !directPackage && !nestedPackage) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            DeploymentPathSafety.Normalize(root);
            if (sourceClaim)
            {
                Need(!directPackage, "Source and publish contracts are mixed in the same root.");
                Need(projectCandidates.Length == 1, "Expected one server MSBuild project manifest.");
                var project = projectCandidates[0];
                var version = ValidateSource(root, project, ct);
                var sqlite = SourceSupportsSQLite(project);
                return new(Id, root, project, null, version, $"HTTP contract 2 / {(sqlite ? "SQLite or SQL Server" : "SQL Server")} Schema 3 / port 5088; source {version}", SupportsSQLite:sqlite);
            }
            Need(directPackage != nestedPackage, "Select exactly one complete prepared HTTP package.");
            var package = directPackage ? root : Path.Combine(root, "publish");
            var identity = ValidatePackage(package, ct);
            return new(Id, root, null, package, identity.Version, "Verified HTTP package " + identity.ReleaseId + (identity.SupportsSQLite ? " / SQLite or SQL Server" : " / SQL Server"), SupportsSQLite:identity.SupportsSQLite);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or JsonException or InvalidOperationException or ArgumentException or UnauthorizedAccessException or FormatException or KeyNotFoundException or OverflowException)
        { return new(Id, root, null, null, null, "HTTP Schema 3 contract rejected: " + SecretRedactor.Redact(ex.Message), true); }
    }

    internal static string ValidateSource(string root, string projectFile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var server = Path.Combine(root, "server");
        var doc = Xml(projectFile);
        var project = doc.Root ?? throw new InvalidDataException("Empty MSBuild project manifest.");
        Need(project.Name == "Project" && (string?)project.Attribute("Sdk") == "Microsoft.NET.Sdk.Web" && project.Attributes().Count() == 1, "Unsupported server SDK contract.");
        Need(project.Elements().All(e => e.Name == "PropertyGroup" || e.Name == "ItemGroup") && project.Elements().All(e => !e.HasAttributes), "Unsupported build imports or conditional groups.");
        var properties = new HashSet<string>(["TargetFramework", "Nullable", "ImplicitUsings", "AspNetCoreHostingModel", "AssemblyName", "Version"], StringComparer.Ordinal);
        Need(project.Elements("PropertyGroup").SelectMany(e => e.Elements()).All(e => properties.Contains(e.Name.LocalName) && !e.HasAttributes && !e.HasElements && !e.Value.Contains("$(")), "Unsupported dynamic MSBuild property.");
        Need(SingleProperty(project, "AssemblyName") == AssemblyName && SingleProperty(project, "TargetFramework") == "net10.0" && SingleProperty(project, "AspNetCoreHostingModel") == "InProcess", "Executable or hosting ABI mismatch.");
        var version = SingleProperty(project, "Version");
        Need(VersionOk(version), "Unsupported HTTP release version.");
        var items = project.Elements("ItemGroup").SelectMany(e => e.Elements()).ToArray();
        Need(items.All(e => !e.HasElements && (e.Name == "PackageReference" || e.Name == "EmbeddedResource" || e.Name == "Content")), "Unsupported project references, external build targets or dynamic inputs.");
        var packages = items.Where(e => e.Name == "PackageReference").ToArray();
        var names = packages.Select(e => (string?)e.Attribute("Include") ?? "").OrderBy(x=>x,StringComparer.Ordinal).ToArray();
        var sqlite = names.SequenceEqual(new[]{"Microsoft.Data.SqlClient","Microsoft.Data.Sqlite"},StringComparer.Ordinal);
        Need((sqlite || names.SequenceEqual(new[]{"Microsoft.Data.SqlClient"},StringComparer.Ordinal)) &&
            packages.All(e=>e.Attributes().Count()==2 && Regex.IsMatch((string?)e.Attribute("Version")??"",@"\A[0-9]+\.[0-9]+\.[0-9]+\z")), "Unexpected dependency graph; this adapter recipe needs review.");
        var content = items.Where(e => e.Name == "Content").ToArray();
        Need(content.Length == EditorInputs.Length && EditorInputs.All(p => content.Count(e =>
            (string?)e.Attribute("Include") == (sqlite && p=="index.html" ? ServerEditorInput : "../"+p) &&
            (string?)e.Attribute("Link") == "EditorSource/" + p &&
            (string?)e.Attribute("TargetPath") == "EditorSource/" + p && (string?)e.Attribute("CopyToOutputDirectory") == "PreserveNewest" &&
            (string?)e.Attribute("CopyToPublishDirectory") == "PreserveNewest" && e.Attributes().Count() == 5) == 1), "Editor publish layout mismatch.");
        var resources = items.Where(e => e.Name == "EmbeddedResource").ToArray();
        Need(resources.Length == EmbeddedEditor.Length + (sqlite ? 1 : 0) && EmbeddedEditor.All(p => resources.Count(e =>
            (string?)e.Attribute("Include") == p && (string?)e.Attribute("LogicalName") == AssemblyName + "." + Path.GetFileName(p) && e.Attributes().Count() == 2) == 1), "Embedded editor ABI mismatch.");
        if(sqlite)
        {
            Need(resources.Count(e=>(string?)e.Attribute("Include")==SqliteSchemaInput &&
                (string?)e.Attribute("LogicalName")==AssemblyName+".sqlite-schema3.sql" && e.Attributes().Count()==2)==1, "SQLite Schema 3 resource mismatch.");
            var editor=Text(Path.Combine(server,ServerEditorInput),4*1024*1024);
            // Older migration checkpoints had an inert root notice. Accept that
            // checkpoint for compatibility but never require or publish its notice.
            var launcherPath=Path.Combine(root,"index.html");
            if(Exists(launcherPath))
                Need(!Regex.IsMatch(Text(launcherPath),@"<script\b|\bon[a-z]+\s*=|<iframe\b|<object\b|<embed\b",RegexOptions.IgnoreCase), "Executable standalone root is not supported.");
            Need(!Regex.IsMatch(editor,@"indexedDB\s*\.\s*open\s*\(|showDirectoryPicker\s*\(|showSaveFilePicker\s*\(",RegexOptions.IgnoreCase) &&
                editor.Contains("SERVER_TRANSPORT_REQUIRED",StringComparison.Ordinal), "Server-only editor contract mismatch.");
            Need(Text(Path.Combine(server,SqliteSchemaInput)).Contains("PRAGMA user_version=3;",StringComparison.Ordinal), "SQLite schema version mismatch.");
            Need(Text(Path.Combine(server,"PortfolioDatabase.cs")).Contains("InitializeSqliteAsync",StringComparison.Ordinal) &&
                Text(Path.Combine(server,"Program.cs")).Contains("--initialize-sqlite",StringComparison.Ordinal), "Explicit SQLite initialization contract missing.");
        }
        // V1 deliberately rejects unreviewed root/server build customizations.
        foreach (var dir in new[] { root, server })
            foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "NuGet.Config", "nuget.config", "global.json", "Directory.Build.rsp", "MSBuild.rsp" })
                Need(!Exists(Path.Combine(dir, name)), "Additional build configuration requires a reviewed adapter revision: " + name);
        foreach (var file in RequiredSourceInputs(sqlite).Select(p => Path.Combine(root, p)).Concat(EmbeddedEditor.Select(p => Path.Combine(server, p))))
        {
            ct.ThrowIfCancellationRequested();
            DeploymentPathSafety.Normalize(file);
            Need(File.Exists(file), "Required editor input missing: " + file);
        }
        var release = Text(Path.Combine(server, "PortfolioRelease.cs"));
        Need(release.Contains(ReleaseManifest, StringComparison.Ordinal) && release.Contains("GetProperty(\"contract\").GetInt32()!=2", StringComparison.Ordinal) &&
            release.Contains("GetProperty(\"sqlSchema\").GetInt32()!=3", StringComparison.Ordinal) && release.Contains("GetProperty(\"browserVersion\").GetInt32()!=348", StringComparison.Ordinal) &&
            release.Contains("ReadString(\"protocol\")!=\"http\"", StringComparison.Ordinal), "Source lacks the compatible HTTP release identity contract.");
        Need(File.Exists(Path.Combine(server, "Program.cs")), "Missing server entry point.");
        foreach (var name in Migrations)
        {
            ct.ThrowIfCancellationRequested();
            using var embedded = typeof(PortfolioDeployment).Assembly.GetManifestResourceStream(PortfolioDeployment.ResourcePrefix + "Sql/" + name)
                ?? throw new IOException("Missing trusted embedded migration: " + name);
            using var reader = new StreamReader(embedded);
            Need(Text(Path.Combine(server, "Sql", name)).Replace("\r\n", "\n") == reader.ReadToEnd().Replace("\r\n", "\n"), "SQL migration differs from installed Schema 3 adapter: " + name);
        }
        return version;
    }

    internal sealed record PackageIdentity(string Version, string Commit, string ReleaseId, bool SupportsSQLite);
    internal sealed record ManifestFile(string path, long bytes, string sha256);
    internal static ManifestFile[] Inventory(string root, CancellationToken ct)
    {
        DeploymentPathSafety.RequirePlainTree(root);
        var files = new List<ManifestFile>();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (relative == ReleaseManifest) continue;
            var length = new FileInfo(path).Length;
            files.Add(new(relative, length, WorkspaceSynchronizer.Hash(path).ToLowerInvariant()));
        }
        return files.OrderBy(f => f.path, StringComparer.Ordinal).ToArray();
    }
    internal static PackageIdentity ValidatePackage(string root, CancellationToken ct)
    {
        DeploymentPathSafety.RequirePlainTree(root);
        foreach (var name in PublishInputs) Need(File.Exists(Path.Combine(root, name)), "Missing publish input: " + name);
        var web = Xml(Path.Combine(root, "web.config"));
        Need(string.Equals((string?)web.Descendants("aspNetCore").Single().Attribute("hostingModel"), "inprocess", StringComparison.OrdinalIgnoreCase), "Expected in-process HTTP server configuration.");
        using var doc = JsonDocument.Parse(Text(Path.Combine(root, ReleaseManifest), 16 * 1024 * 1024), new JsonDocumentOptions { MaxDepth = 16 });
        var m = doc.RootElement;
        Need(m.ValueKind == JsonValueKind.Object && !m.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1), "Invalid or duplicate release fields.");
        Need(m.GetProperty("contract").GetInt32() == 2 && m.GetProperty("protocol").GetString() == "http" && m.GetProperty("sqlSchema").GetInt32() == 3 && m.GetProperty("browserVersion").GetInt32() == 348, "Unsupported release manifest protocol/schema.");
        var version = m.GetProperty("serverVersion").GetString(); var commit = m.GetProperty("commit").GetString(); var id = m.GetProperty("releaseId").GetString();
        Need(VersionOk(version) && commit is not null && Regex.IsMatch(commit, @"\A[a-f0-9]{40}\z") && id == version + "-" + commit[..12], "Release identity mismatch.");
        Need(Version.TryParse(FileVersionInfo.GetVersionInfo(Path.Combine(root, AssemblyName + ".dll")).FileVersion, out var actual) && actual == Version.Parse(version + ".0"), "Published binary version differs.");
        var wanted = new Dictionary<string, ManifestFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in m.GetProperty("files").EnumerateArray())
        {
            var name = f.GetProperty("path").GetString() ?? ""; var bytes = f.GetProperty("bytes").GetInt64(); var sha = f.GetProperty("sha256").GetString() ?? "";
            Need(name.Length > 0 && !name.Contains('\\') && !name.Contains(':') && name.Split('/').All(p => p is not ("" or "." or "..")) && bytes >= 0 && Regex.IsMatch(sha, @"\A[a-f0-9]{64}\z") && wanted.TryAdd(name, new(name, bytes, sha)), "Unsafe or duplicate manifest inventory.");
        }
        var inventory = Inventory(root, ct);
        Need(wanted.Count > 0 && inventory.Length == wanted.Count && inventory.All(f => wanted.TryGetValue(f.path, out var row) && row == f), "Release SHA256 inventory mismatch.");
        return new(version!, commit!, id!, PackageSupportsSQLite(root));
    }
    // Legacy ABI defaults belong to the validated source adapter, not to the standard UI.
    public string ApplySourceDefaults(ProjectDeploymentRoute route, DeploymentProfile profile, string selection)
    {
        var keepSql = profile.DatabaseSelectionSource == selection && profile.DatabaseProvider == "SqlServer";
        var sqlite = route.SupportsSQLite && !keepSql;
        profile.DatabaseMode = sqlite ? DatabaseContract.Local : DatabaseContract.SqlServer;
        profile.DatabaseProvider = sqlite ? "SQLite" : "SqlServer";
        profile.ConnectionStringName = "Portfolio";
        profile.DatabaseSelectionSource = selection;
        profile.DatabaseName = sqlite ? "" : PortfolioDeployment.Site;
        // The adapter uses Windows principals and its own TLS/SQL contract.
        profile.UseWindowsAuthentication=true;
        profile.SqlPassword="";profile.SqlCredentialConfigured=false;
        profile.SqlUserName="";
        if (sqlite)
        {
            profile.SqlInstance = "";
            profile.DatabaseCreationDirectory = "";
            profile.DatabaseCreationInstance = profile.DatabaseCreationName = "";
            profile.DatabaseCreationPolicy = "Application initializes";
        }
        else
        {
            profile.DatabaseFilePath = "";
            if (string.IsNullOrWhiteSpace(profile.SqlInstance)) profile.SqlInstance = "localhost";
            if(profile.DatabaseCreationPolicy is not ("SQL Server default" or "Custom directory"))
                profile.DatabaseCreationPolicy="SQL Server default";
        }
        profile.HttpPort = PortfolioDeployment.Port;
        profile.HostHeader = "";
        profile.HealthPath = "/api/health";
        profile.UseDefaultIisWebsite = false;
        profile.TargetMode = "Local Server";
        profile.TargetHost = Environment.MachineName;
        profile.ApiProjectPath = route.ProjectFile ?? "";
        profile.RequiresNode = false;
        profile.TargetFrameworkMajor = 10;
        if (!string.Equals(profile.ApplicationName, AssemblyName, StringComparison.Ordinal))
        {
            profile.HostingRoot = @"D:\NSPPortfolio";
            profile.BackupRoot = @"D:\NSPPortfolioBackups";
            profile.PortfolioAssetRoot = @"D:\NSPPortfolioData";
        }
        profile.ApplicationName = AssemblyName;
        profile.SiteName = PortfolioDeployment.Site;
        profile.AppPoolName = PortfolioDeployment.Pool;
        if (sqlite) profile.DatabaseFilePath = Path.Combine(profile.PortfolioAssetRoot, "database", "Portfolio.db");
        return sqlite ? "SQLite / Schema 3 / HTTP 5088 — database creation requires explicit Install consent" : "SQL Schema 3 / HTTP 5088";
    }

    public ProjectPackagePreparation CapturePackagePreparation(DeploymentProfile profile) =>
        new(profile.WorkspaceRoot, profile.DeploymentRepositoryFolder, profile.DependencyResolutionMode,
            profile.HostingRoot, profile.PortfolioAssetRoot, profile.BackupRoot, profile.DatabaseProvider);

    public Task<string> PreparePackageAsync(ProjectDeploymentRoute route, ProjectPackagePreparation request,
        IProgress<string> progress, CancellationToken ct)
    {
        if (request.DatabaseProvider is not ("SQLite" or "SqlServer") ||
            (request.DatabaseProvider == "SQLite" && !route.SupportsSQLite))
            throw new InvalidOperationException("Selected database provider is not supported by the validated source.");
        return PortfolioSourceBuilder.PrepareAsync(route, request.WorkspaceRoot, request.RepositoryRoot,
            request.DependencyMode, new PortfolioDeploymentRequest
            {
                Operation = "Validate", Apply = false, HostingRoot = request.HostingRoot,
                DataRoot = request.PersistentDataRoot, BackupRoot = request.BackupRoot,
                DatabaseProvider = request.DatabaseProvider
            }, progress, ct);
    }

}
