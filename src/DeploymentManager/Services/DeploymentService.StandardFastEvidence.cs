using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Stage 2 deliberately admits only a closed, literal SDK project graph.
    // Unknown imports, packages, custom targets, SDK resolvers and frontend
    // ownership are not silently assumed to be independent. No Git/SDK/npm
    // process is needed to evaluate this restricted proof.
    private sealed record StandardFastReceipt(int Schema, string InputsHash, string CacheHash, string HostedHash,
        string? StaticScopeHash = null, StandardFastStaticFile[]? StaticFiles = null,
        StandardFastBackendEvidence? Backend = null, string? BackendDigest = null,
        StandardFastFrontendState? Frontend = null, string? FrontendDigest = null,
        bool FrontendOnlyReceipt = false, string? IsolatedHostDigest = null, int AuditGeneration = 0);
    private sealed record StandardFastInputs(string InputsHash, string CacheHash, bool NativeEmpty, bool NativeValid,
        string? StaticScopeHash = null, StandardFastStaticFile[]? StaticFiles = null,
        StandardFastBackendEvidence? Backend = null, StandardFastFrontendState? Frontend = null,
        bool EffectiveConfigValid = true);
    private sealed record StandardFastPayload(string Hash, int Count);
    private sealed record StandardFastHosted(string Hash, int Count, StandardFastPayload Payload,
        string? StaticInvariantHash = null, string? StaticHash = null,
        string? FrontendInvariantHash = null, string? FrontendHash = null, int FrontendCount = 0);
    private sealed record StandardFastEntry(string Path, string Hash);
    // Older receipts can have been produced by the pre-audit planner
    // without transitive compiler invalidation. Do not silently bless
    // their outputs. The next verified publication establishes generation 1.
    private const int StandardFastAuditGeneration = 1;
    private const int StandardFastReceiptMaxBytes = 128 * 1024;
    private const int StandardFastMaxFiles = 100_000;
    private const long StandardFastMaxBytes = 8L * 1024 * 1024 * 1024;
    private static readonly HashSet<string> StandardFastLiteralProperties = new(StringComparer.Ordinal)
    {
        "TargetFramework", "Nullable", "ImplicitUsings", "AssemblyName", "RootNamespace",
        "Version", "VersionPrefix", "VersionSuffix", "AssemblyVersion", "FileVersion",
        "InformationalVersion", "Company", "Product", "Description", "Authors",
        "TreatWarningsAsErrors", "WarningsAsErrors", "NoWarn", "LangVersion",
        "GenerateDocumentationFile", "Deterministic", "Optimize", "DebugType",
        "DebugSymbols", "AllowUnsafeBlocks", "CheckForOverflowUnderflow"
    };
    private static readonly HashSet<string> StandardFastExternalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp",
        "Directory.Packages.props", "MSBuild.rsp", "global.json", "NuGet.Config", ".editorconfig",
        ".globalconfig"
    };

    private string StandardFastReceiptPath => DeploymentPathSafety.Normalize(Path.Combine(_appData.Root, "StandardFastEvidence.v1.json"));
    private static string StandardFastDigest<T>(T value) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));

    private StandardFastReceipt? ReadStandardFastReceipt()
    {
        try
        {
            var path = StandardFastReceiptPath;
            if (!SourceMetadata.OptionalFile(path)) return null;
            var receipt = JsonSerializer.Deserialize<StandardFastReceipt>(SourceMetadata.ReadText(path, StandardFastReceiptMaxBytes));
            return IsValidStandardFastReceipt(receipt) ? receipt : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { _runner.Report("[FAST][EVIDENCE] Unreadable/invalid prior metadata; no reuse."); return null; }
    }

    private void InvalidateStandardFastReceipt()
    {
        var path = StandardFastReceiptPath;
        // A failed invalidation is a hard safety error, not permission to
        // change destination files while an old success receipt remains.
        if (SourceMetadata.OptionalFile(path)) File.Delete(path);
    }

    private void TryWriteStandardFastReceipt(StandardFastReceipt receipt)
    {
        string? temp = null;
        bool owned = false;
        try
        {
            var path = StandardFastReceiptPath;
            temp = DeploymentPathSafety.Normalize(path + "." + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                JsonSerializer.Serialize(stream, receipt);
                if (stream.Length > StandardFastReceiptMaxBytes) throw new IOException("Fast evidence exceeds the receipt budget.");
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: false);
            owned = false;
            _runner.Report("[FAST][EVIDENCE] Success metadata committed; no publish payload retained.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { _runner.Report("[FAST][EVIDENCE] Receipt not committed: " + SecretRedactor.Redact(ex.Message)); }
        finally
        {
            if (owned && temp is not null)
                try { File.Delete(temp); }
                catch (Exception ex) { _runner.Report("[FAST][EVIDENCE] Temporary metadata cleanup blocked: " + SecretRedactor.Redact(ex.Message)); }
        }
    }

    private static bool StandardFastExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    // Reject links rather than following them, and prune only positively
    // identified native project cache directories or protected target data.
    private static IEnumerable<string> StandardFastFiles(string root, Func<string, bool>? exclude, CancellationToken ct)
    {
        root = DeploymentPathSafety.Normalize(root);
        if (!StandardFastExists(root)) yield break;
        if (!Directory.Exists(root)) throw new IOException("A covered Fast evidence root is not a directory.");
        var pending = new Stack<string>();
        var visited = 0;
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var item in Directory.EnumerateFileSystemEntries(dir))
            {
                ct.ThrowIfCancellationRequested();
                if (++visited > StandardFastMaxFiles * 2)
                    throw new IOException("Fast tree exceeds its bounded enumeration budget.");
                if (exclude?.Invoke(item) == true) continue;
                var attributes = File.GetAttributes(item);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked or aliased input prevents Fast proof.");
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(item);
                else yield return item;
            }
        }
    }

    private static StandardFastPayload StandardFastHashFiles(string root, IEnumerable<string> paths, CancellationToken ct)
        => StandardFastHashFiles(root, paths, ct, out _);

    private static StandardFastPayload StandardFastPayloadDigest(IEnumerable<StandardFastEntry> entries)
    {
        var ordered = entries.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
        return new(StandardFastDigest(ordered), ordered.Length);
    }

    private static StandardFastPayload StandardFastHashFiles(string root, IEnumerable<string> paths, CancellationToken ct,
        out StandardFastEntry[] inventory)
    {
        var entries = new List<StandardFastEntry>();
        long total = 0;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(DeploymentPathSafety.Normalize(path));
            var length = file.Length;
            var ticks = file.LastWriteTimeUtc.Ticks;
            if (entries.Count >= StandardFastMaxFiles || length > StandardFastMaxBytes - total)
                throw new IOException("Fast evidence exceeds the bounded scan budget.");
            total += length;
            var digest = WorkspaceSynchronizer.Hash(file.FullName, ct);
            file.Refresh();
            if (!file.Exists || file.Length != length || file.LastWriteTimeUtc.Ticks != ticks)
                throw new IOException("Input changed during Fast evidence capture.");
            entries.Add(new(Path.GetRelativePath(root, path).Replace('\\', '/'), digest));
        }
        // Names and bytes, not timestamps: same-size, same-time ZIP edits
        // and removed/renamed files cannot compare equal.
        inventory = entries.ToArray();
        return StandardFastPayloadDigest(inventory);
    }

    private static void StandardFastRequireLiteral(string value)
    {
        if (value.IndexOfAny(new[] { '$', '@', '%', '*', '?' }) >= 0)
            throw new IOException("Nonliteral MSBuild expression prevents Fast proof.");
    }

    private static string[] StandardFastProjects(string root, string startup, CancellationToken ct,
        out StandardFastStaticMapping[] independentStatic, StandardFastFrontendContract? frontend = null)
    {
        var staticMappings = new List<StandardFastStaticMapping>();
        var pending = new Queue<string>();
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Enqueue(startup);
        while (pending.TryDequeue(out var project))
        {
            ct.ThrowIfCancellationRequested();
            project = DeploymentPathSafety.Normalize(project);
            if (!DeploymentPathSafety.Contains(root, project) ||
                !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || !SourceMetadata.OptionalFile(project))
                throw new IOException("External or unsupported ProjectReference prevents Fast proof.");
            if (!projects.Add(project)) continue;
            if (projects.Count > 64) throw new IOException("Fast project graph exceeds its bounded scope.");
            var xml = XDocument.Parse(SourceMetadata.ReadText(project, 1024 * 1024));
            var element = xml.Root ?? throw new IOException("Project XML is missing its root.");
            var sdk = (string?)element.Attribute("Sdk");
            if (element.Name != "Project" || element.Attributes().Count() != 1 ||
                (project == startup ? sdk != "Microsoft.NET.Sdk.Web" : sdk != "Microsoft.NET.Sdk"))
                throw new IOException("Only literal SDK Web/Library projects qualify for Fast no-op.");
            var frameworks = 0;
            var frontendProject = frontend is not null && string.Equals(project, startup, StringComparison.OrdinalIgnoreCase);
            var frontendExclude = 0;
            var frontendBuild = 0;
            var frontendPublish = 0;
            foreach (var group in element.Elements())
            {
                if (frontendProject && group.Name == "Target")
                {
                    var kind = StandardFastFrontendTargetKind(group);
                    if (kind == 1) frontendBuild++;
                    else if (kind == 2) frontendPublish++;
                    else throw new IOException("Unqualified frontend Target prevents Fast proof.");
                    continue;
                }
                if (group.HasAttributes) throw new IOException("Conditional/custom MSBuild group prevents Fast proof.");
                if (group.Name == "PropertyGroup")
                {
                    foreach (var property in group.Elements())
                    {
                        if (frontendProject && property.Name == "DefaultItemExcludes" &&
                            !property.HasAttributes && !property.HasElements &&
                            property.Value.Trim() == "$(DefaultItemExcludes);ClientApp/**")
                        {
                            frontendExclude++;
                            continue;
                        }
                        if (property.HasAttributes || property.HasElements ||
                            !StandardFastLiteralProperties.Contains(property.Name.LocalName) || property.Name.Namespace != XNamespace.None)
                            throw new IOException("Unsupported MSBuild property prevents Fast proof.");
                        StandardFastRequireLiteral(property.Value);
                        if (property.Name == "TargetFramework")
                        {
                            frameworks++;
                            if (!System.Text.RegularExpressions.Regex.IsMatch(property.Value.Trim(), @"\Anet(?:[89]|1[0-9])\.0\z"))
                                throw new IOException("Unsupported target framework for Fast no-op.");
                        }
                    }
                }
                else if (group.Name == "ItemGroup")
                {
                    foreach (var item in group.Elements())
                    {
                        if (item.Name == "Content" && string.Equals(project, startup, StringComparison.OrdinalIgnoreCase))
                        {
                            staticMappings.Add(ReadStandardFastStaticMapping(root, startup, item));
                            if (staticMappings.Count > StandardFastMaxStaticFiles)
                                throw new IOException("Too many independent static mappings.");
                            continue;
                        }
                        var include = (string?)item.Attribute("Include");
                        if (item.Name != "ProjectReference" || item.Attributes().Count() != 1 ||
                            item.HasElements || string.IsNullOrWhiteSpace(include))
                            throw new IOException("Package, custom content, analyzer or other item requires standard Publish.");
                        StandardFastRequireLiteral(include);
                        if (Path.IsPathRooted(include) || include.Contains(';') || include.Contains(':'))
                            throw new IOException("Nonlocal ProjectReference prevents Fast proof.");
                        pending.Enqueue(Path.GetFullPath(include, Path.GetDirectoryName(project)!));
                    }
                }
                else throw new IOException("Custom Target/Import/Choose prevents Fast proof.");
            }
            if (frameworks != 1) throw new IOException("A single literal TargetFramework is required for Fast proof.");
            if (frontendProject && (frontendExclude != 1 || frontendBuild != 1 || frontendPublish != 1))
                throw new IOException("Explicit independent frontend requires one exact exclusion and both product-owned targets.");
        }
        independentStatic = staticMappings.OrderBy(x => x.TargetRelative, StringComparer.Ordinal).ToArray();
        if (independentStatic.Select(x => x.TargetRelative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != independentStatic.Length ||
            independentStatic.Select(x => x.SourceRelative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != independentStatic.Length)
            throw new IOException("Ambiguous independent static mapping.");
        return projects.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void StandardFastCheckGlobalJson(string path)
    {
        using var doc = JsonDocument.Parse(SourceMetadata.ReadText(path, 128 * 1024),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new IOException("Unsupported global.json.");
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (property.Name != "sdk" || property.Value.ValueKind != JsonValueKind.Object ||
                property.Value.EnumerateObject().Any(x => x.Name is not ("version" or "rollForward" or "allowPrerelease")))
                throw new IOException("External/custom SDK resolution prevents Fast proof.");
        }
    }

    private static bool StandardFastHasPackageAssets(string path)
    {
        using var doc = JsonDocument.Parse(SourceMetadata.ReadText(path, 8 * 1024 * 1024));
        if (!doc.RootElement.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object)
            return true;
        return libraries.EnumerateObject().Any(x => !x.Value.TryGetProperty("type", out var type) ||
            type.GetString() != "project");
    }

    private StandardFastInputs? TryCaptureStandardFastInputs(DeploymentProfile profile, StandardDotNetOptions options, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var settings = _appData.GetSettings();
            if (settings.IsReadOnlyFallback) throw new IOException("Unreadable settings prevent Fast proof.");
            if (_iisAttempt is { IsDisposed: false } ||
                options.RuntimeIdentifier is not null || options.SelfContained == true)
                throw new IOException("Custom runtime or active deployment requires standard Publish.");
            var configuration = options.Configuration ?? "Release";
            if (configuration is not ("Debug" or "Release"))
                throw new IOException("Invalid configuration.");
            var mode = StandardDependencyMode(options.DependencyMode);
            var framework = options.TargetFramework is { } tfm ? StandardSdkIdentifier(tfm, "target framework") : null;
            var root = DeploymentPathSafety.RequireExclusiveLocalTarget(profile.SourceFolder);
            var project = DeploymentPathSafety.Normalize(profile.ApiProjectPath);
            var frontendContract = ReadStandardFastFrontendContract(root, project);
            if (profile.RequiresNode && frontendContract is null)
                throw new IOException("Frontend owner is not the explicit Standard Fast contract; ordinary SDK Publish retains ownership.");
            var projects = StandardFastProjects(root, project, ct, out var independentStatic, frontendContract);
            var projectDirs = projects.Select(x => Path.GetDirectoryName(x)!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (projects.Length != projectDirs.Length ||
                projectDirs.Any(dir => projectDirs.Any(other => !string.Equals(dir, other, StringComparison.OrdinalIgnoreCase) &&
                    DeploymentPathSafety.Contains(dir, other))))
                throw new IOException("Shared or nested project directories prevent Fast proof.");
            var native = projectDirs.SelectMany(x => new[] { Path.Combine(x, "bin"), Path.Combine(x, "obj") })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in projectDirs.Append(root).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                for (var parent = Directory.GetParent(dir); parent is not null; parent = parent.Parent)
                {
                    if (DeploymentPathSafety.Contains(root, parent.FullName)) continue;
                    foreach (var name in StandardFastExternalNames)
                        if (StandardFastExists(Path.Combine(parent.FullName, name)))
                            throw new IOException("Ancestor build configuration/source control is outside the covered source root.");
                }
            }
            // Only the two exact product-declared native frontend folders
            // may be excluded from authored bytes. No generic dist/cache glob.
            var generatedFrontend = frontendContract is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) :
                new[] { Path.Combine(frontendContract.ClientRoot, "node_modules"), Path.Combine(frontendContract.ClientRoot, "dist") }
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sourceFiles = StandardFastFiles(root, path =>
            {
                if (Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Source-control stamping is not covered; no Git probe is performed.");
                return native.Contains(path) || generatedFrontend.Contains(path);
            }, ct).ToArray();
            foreach (var file in sourceFiles)
            {
                var name = Path.GetFileName(file);
                var extension = Path.GetExtension(file);
                if ((name.Equals("package.json", StringComparison.OrdinalIgnoreCase) &&
                     (frontendContract is null || !string.Equals(file, Path.Combine(frontendContract.ClientRoot, "package.json"), StringComparison.OrdinalIgnoreCase))) ||
                    new[] { ".props", ".targets", ".rsp", ".proj", ".fsproj", ".vbproj", ".pubxml", ".user" }.Contains(extension, StringComparer.OrdinalIgnoreCase))
                    throw new IOException("Unqualified build metadata or frontend requires standard Publish.");
                if (name.Equals("global.json", StringComparison.OrdinalIgnoreCase)) StandardFastCheckGlobalJson(file);
            }
            // Only exact, opted-in Content mappings can be split from the
            // compiler scope. The csproj/declaration itself stays in that scope.
            var staticFiles = CaptureStandardFastStaticSources(profile, root, project, sourceFiles, independentStatic, ct);
            var independentPaths = (staticFiles ?? []).Select(x => x.SourceRelative).ToHashSet(StringComparer.Ordinal);
            // Only Markdown outside every covered project directory can be
            // ignored in this literal graph (no imports, custom items or
            // generators). Markdown inside a project is an ordinary input.
            var source = StandardFastHashFiles(root, sourceFiles.Where(file =>
                !independentPaths.Contains(Path.GetRelativePath(root, file).Replace('\\', '/')) &&
                (!Path.GetExtension(file).Equals(".md", StringComparison.OrdinalIgnoreCase) ||
                 projectDirs.Any(dir => DeploymentPathSafety.Contains(dir, file)))), ct, out var sourceInventory);
            var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .Select(x => new { Name = x.Key.ToString() ?? "", Value = x.Value?.ToString() })
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            // The SDK imports some machine/user hooks by convention. Refuse
            // externally redirected tool/build paths instead of claiming proof.
            var overrides = new[] { "MSBUILD", "DOTNET_MSBUILD", "CUSTOMBEFORE", "CUSTOMAFTER",
                "DIRECTORYBUILD", "DIRECTORYPACKAGES", "BASEINTERMEDIATEOUTPUTPATH", "INTERMEDIATEOUTPUTPATH",
                "OUTPUTPATH", "BASEOUTPUTPATH", "ARTIFACTSPATH", "USEARTIFACTSOUTPUT", "PUBLISHDIR",
                "ROSLYN", "CSCTOOL", "CSHARPTARGETSPATH", "LANGUAGETARGETS", "VSTOOLSPATH",
                "TARGETFRAMEWORKDIRECTORY", "REFERENCEPATH", "ASSEMBLYSEARCHPATHS", "RESOLVEASSEMBLY",
                "IMPORT", "ANALYZER", "CODEANALYSIS", "NUGETPACKAGEROOT", "NUGETFALLBACKPACKAGES",
                "VBCS", "RESTORE", "NUGET_PLUGIN", "NUGET_CREDENTIALPROVIDERS",
                "NUGET_PACKAGES", "NUGET_FALLBACK", "NUGET_HTTP_CACHE", "NUGET_SCRATCH",
                "FRAMEWORKPATHOVERRIDE", "TARGETFRAMEWORKROOTPATH", "TARGETINGPACKROOT",
                "NETCORESKDIR", "NETCORESDK", "IMPORTDIRECTORY", "IMPORTUSERLOCATIONS",
                "DOTNET_CLI_HOME", "DOTNET_ROOT", "DOTNET_HOST_PATH", "DOTNET_STARTUP_HOOKS",
                "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE", "DOTNETSDK_WORKLOAD" };
            if (env.Any(x => !string.IsNullOrWhiteSpace(x.Value) &&
                overrides.Any(prefix => x.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))))
                throw new IOException("External MSBuild/SDK environment override prevents Fast proof.");
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(local) || string.IsNullOrWhiteSpace(user))
                throw new IOException("User tool configuration root is unavailable.");
            foreach (var hooks in new[] { Path.Combine(local, "Microsoft", "MSBuild"),
                Path.Combine(user, ".dotnet", "sdk-resolvers"), Path.Combine(user, ".dotnet", "tools", ".store") })
                if (StandardFastExists(hooks))
                    throw new IOException("External user build hooks are outside the covered SDK.");
            var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
            if (!Path.IsPathFullyQualified(dotnet) || !SourceMetadata.OptionalFile(dotnet))
                throw new IOException("A fixed absolute .NET installation is required for Fast proof.");
            var sdkRoot = DeploymentPathSafety.RequireExclusiveLocalTarget(Path.GetDirectoryName(dotnet)!);
            if (!Directory.Exists(Path.Combine(sdkRoot, "sdk")) || !Directory.Exists(Path.Combine(sdkRoot, "packs")))
                throw new IOException("The .NET SDK/packs installation is incomplete.");
            // Strong byte proof, no version subprocess or installer inventory.
            // Bounded but potentially costly on multiple installed SDKs.
            var toolchain = StandardFastHashFiles(sdkRoot, StandardFastFiles(sdkRoot, null, ct), ct);
            var configRoots = new[] {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NuGet"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "NuGet", "Config"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NuGet", "Config")
            }.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var configProof = new List<object>();
            foreach (var dir in configRoots)
            {
                if (!Path.IsPathFullyQualified(dir)) throw new IOException("NuGet config root is unavailable.");
                if (StandardFastExists(dir))
                    configProof.Add(new { Path = dir, Digest = StandardFastHashFiles(dir, StandardFastFiles(dir, null, ct), ct) });
                else configProof.Add(new { Path = dir, Missing = true });
            }
            var offline = GetOfflinePaths(profile);
            var effectiveConfigValid = true;
            if (mode is "Offline Only" or "Hybrid")
            {
                // Both the planner and actual restore use the same generator.
                // Expected bytes are stable even on the first cold Publish;
                // absent/drifted actual config never authorizes a warm skip.
                var path = DeploymentPathSafety.Normalize(mode == "Offline Only" ? offline.Config :
                    Path.Combine(Path.GetDirectoryName(offline.Config)!, "NuGet.LocalFirst.config"));
                var expected = Convert.ToHexString(SHA256.HashData(new UTF8Encoding(false).GetBytes(
                    string.Join(Environment.NewLine, BuildNugetConfigLines(profile, mode == "Offline Only")) + Environment.NewLine)));
                configProof.Add(new { Path = path, Hash = expected });
                effectiveConfigValid = SourceMetadata.OptionalFile(path) && WorkspaceSynchronizer.Hash(path, ct) == expected;
            }
            else if (mode == "Online")
            {
                // Retain the conservative stage-2 identity for older receipts.
                var path = DeploymentPathSafety.Normalize(offline.Config);
                configProof.Add(new { Path = path, Hash = SourceMetadata.OptionalFile(path) ? WorkspaceSynchronizer.Hash(path, ct) : "MISSING" });
            }
            // Reuse the identical stage-2/3 scope serialization; the backend
            // partition substitutes only the non-C# inventory for source.
            string ScopeFor(StandardFastPayload scopeSource) => StandardFastDigest(new
            {
                Schema = 1, root, project, mode, configuration, framework, options.RuntimeIdentifier, options.SelfContained,
                profile.ApplicationName, profile.HostingRoot, profile.TargetMode, profile.TargetHost,
                profile.SiteName, profile.AppPoolName, profile.IisSiteSelection, profile.DeploymentLayout,
                profile.HttpPort, profile.HostHeader, profile.IisBindingIp, profile.IisAuthenticationMode,
                profile.PreserveProductionFiles, profile.PreserveProductionDirectories,
                profile.DeploymentRoot, profile.PersistentDataRoot, profile.DatabaseMode,
                profile.DatabaseFilePath, profile.DatabaseCreationDirectory, profile.DataProtectionKeyRingPath,
                profile.DeploymentRepositoryFolder, profile.InstallerCacheFolder, profile.WorkspaceRoot,
                profile.BackupRoot, profile.ApplicationBackupRoot, profile.RecoveryBackupRoot, profile.DatabaseBackupRoot,
                source = scopeSource, toolchain, configProof, Environment = env, Os = Environment.OSVersion.VersionString,
                Architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture,
                Manager = typeof(DeploymentService).Assembly.GetName().Version?.ToString()
            });
            var scope = ScopeFor(source);
            var frontend = frontendContract is null ? null : CaptureStandardFastFrontend(profile, root, projectDirs,
                frontendContract, sourceInventory, ScopeFor, staticFiles, mode, ct);
            if (frontend is not null)
                scope = StandardFastDigest(new { Scope = scope, frontend.IdentityHash, frontend.DependencyKey, frontend.BuildKey });
            var nativeFiles = new List<string>();
            var valid = effectiveConfigValid;
            foreach (var dir in native.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                var list = StandardFastFiles(dir, null, ct).ToArray();
                valid &= list.Length > 0;
                nativeFiles.AddRange(list);
            }
            foreach (var dir in projectDirs)
            {
                var assets = Path.Combine(dir, "obj", "project.assets.json");
                try { valid &= SourceMetadata.OptionalFile(assets) && !StandardFastHasPackageAssets(assets); }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // Malformed but readable restore metadata is invalid native
                    // state, not an unknown source graph. Preserve the bytes in
                    // the inventory so the clean isolated path can prove the
                    // ordinary cache was not changed.
                    valid = false;
                    _runner.Report("[FAST][BACKEND] Native restore metadata is invalid: " + SecretRedactor.Redact(ex.Message));
                }
            }
            if (staticFiles is not null)
                RequireStandardFastStaticManifestIndependent(nativeFiles, ct);
            if (frontend is not null)
                RequireStandardFastFrontendManifestIndependent(nativeFiles, ct);
            var cache = StandardFastHashFiles(root, nativeFiles, ct, out var cacheInventory);
            // The product explicitly excludes ClientApp from SDK items and
            // declares the two-way independence contract. Keep its authored
            // inputs in the overall proof, but not in the native C# partition.
            var backendInventory = frontend is null ? sourceInventory : sourceInventory.Where(x =>
                !IsStandardFastFrontendSourcePath(frontend.ClientRelative, x.Path)).ToArray();
            var backend = TryCaptureStandardFastBackend(profile, root, projects, configuration, options,
                backendInventory, cacheInventory, ScopeFor, staticFiles, ct);
            // Keep the original overall hashes; the optional backend receipt
            // adds partition evidence without changing existing no-op/static proof.
            return staticFiles is null
                ? new(scope, cache.Hash, nativeFiles.Count == 0, valid, Backend: backend, Frontend: frontend,
                    EffectiveConfigValid: effectiveConfigValid)
                : new(StandardFastDigest(new { Scope = scope, Files = staticFiles }), cache.Hash,
                    nativeFiles.Count == 0, valid, scope, staticFiles, backend, frontend, effectiveConfigValid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            System.Xml.XmlException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            _runner.Report("[FAST][EVIDENCE] Input proof unavailable: " + SecretRedactor.Redact(ex.Message));
            return null;
        }
    }

    private static bool StandardFastExcludedTarget(DeploymentProfile profile, string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);
        var target = DeploymentPathSafety.RelativeFile(profile.HostingRoot, relative);
        return MinimalMetadata(relative) || relative.Equals("gwd-release-integrity.json", StringComparison.OrdinalIgnoreCase) ||
            relative.Equals("web.config", StringComparison.OrdinalIgnoreCase) ||
            relative.Equals("app_offline.htm", StringComparison.OrdinalIgnoreCase) ||
            MinimalProtected(profile, relative) || MinimalMutableConfiguration(profile, relative) ||
            DirectConfiguredData(profile, target);
    }

    private StandardFastPayload? TryCaptureStandardFastPayload(DeploymentProfile profile, string root, CancellationToken ct)
    {
        try
        {
            return StandardFastHashFiles(root,
                StandardFastFiles(root, path => StandardFastExcludedTarget(profile, root, path), ct), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { _runner.Report("[FAST][EVIDENCE] Payload proof unavailable: " + SecretRedactor.Redact(ex.Message)); return null; }
    }

    private StandardFastHosted? TryCaptureStandardFastHosted(DeploymentProfile profile, CancellationToken ct,
        StandardFastStaticFile[]? independentStatic = null, StandardFastFrontendState? frontend = null)
    {
        try
        {
            var root = profile.HostingRoot;
            RequireStandardCopyTargetClear(root);
            if (StandardFastExists(Path.Combine(root, "app_offline.htm")))
                throw new IOException("Hosted application has an offline marker.");
            var app = PublishedWebApplication.Inspect(root, inspectTree: false);
            var payloadPaths = StandardFastFiles(root, path => StandardFastExcludedTarget(profile, root, path), ct);
            var payload = StandardFastHashFiles(root, payloadPaths, ct, out var inventory);
            if (payload.Count == 0) return null;
            var webConfig = WorkspaceSynchronizer.Hash(DeploymentPathSafety.RelativeFile(root, "web.config"), ct);
            // Existing environment configuration is never overwritten by the
            // planner. Track its actual bytes, separately from publish output.
            var config = new List<StandardFastEntry>();
            foreach (var name in new[] { "appsettings.json", "appsettings.Production.json" }
                .Concat(profile.PreserveProductionFiles ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var path = DeploymentPathSafety.RelativeFile(root, name);
                // Only configuration text, not protected user DB/key files.
                if (!Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase) ||
                    MinimalProtected(profile, name) || DirectConfiguredData(profile, path)) continue;
                if (SourceMetadata.OptionalFile(path)) config.Add(new(name, WorkspaceSynchronizer.Hash(path, ct)));
                else config.Add(new(name, "MISSING"));
            }
            // Legacy Full/recovery metadata is not copied by Fast, but a
            // changed marker cannot silently validate an older Fast receipt.
            foreach (var name in new[] { ".deployment-success", ".gwd-v345-cleanup-owner", "gwd-release-integrity.json" })
            {
                var path = DeploymentPathSafety.RelativeFile(root, name);
                config.Add(new(name, SourceMetadata.OptionalFile(path) ? WorkspaceSynchronizer.Hash(path, ct) : "MISSING"));
            }
            var orderedConfig = config.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            var hash = StandardFastDigest(new { app, payload, webConfig, Config = orderedConfig });
            string? staticInvariant = null, staticHash = null, frontendInvariant = null, frontendHash = null;
            var frontendCount = 0;
            if (independentStatic is not null)
            {
                var names = independentStatic.Select(x => x.TargetRelative).ToHashSet(StringComparer.Ordinal);
                var mapped = inventory.Where(x => names.Contains(x.Path)).ToArray();
                if (mapped.Length != names.Count ||
                    inventory.Any(x => IsStandardFastStaticFolderPath(x.Path) && !names.Contains(x.Path)))
                    throw new IOException("Independent static destination inventory is missing or ambiguous.");
                RequireStandardFastStaticManifestIndependent(
                    inventory.Select(x => DeploymentPathSafety.RelativeFile(root, x.Path)), ct);
                var stablePayload = StandardFastPayloadDigest(inventory.Where(x => !names.Contains(x.Path)));
                staticInvariant = StandardFastDigest(new { app, payload = stablePayload, webConfig, Config = orderedConfig });
                staticHash = StandardFastPayloadDigest(mapped).Hash;
            }
            if (frontend is not null)
            {
                // Inspect the dedicated frontend directory independently of
                // the protected-file pruning in the normal hosted inventory.
                // An excluded/user file inside it must never become owned.
                var folder = DeploymentPathSafety.RelativeFile(root, StandardFastFrontendDirectory);
                var actual = CaptureStandardFastFrontendOutput(profile, folder, ct, out _);
                var mapped = StandardFastPayloadDigest(inventory.Where(x => IsStandardFastFrontendHostedPath(x.Path))
                    .Select(x => new StandardFastEntry(x.Path[(StandardFastFrontendDirectory.Length + 1)..], x.Hash)));
                if (mapped != actual)
                    throw new IOException("Hosted frontend mapping is incomplete, protected or ambiguous.");
                RequireStandardFastFrontendManifestIndependent(
                    inventory.Select(x => DeploymentPathSafety.RelativeFile(root, x.Path)), ct);
                var stablePayload = StandardFastPayloadDigest(inventory.Where(x => !IsStandardFastFrontendHostedPath(x.Path)));
                frontendInvariant = StandardFastDigest(new { app, payload = stablePayload, webConfig, Config = orderedConfig });
                frontendHash = actual.Hash;
                frontendCount = actual.Count;
            }
            return new(hash, payload.Count, payload, staticInvariant, staticHash,
                frontendInvariant, frontendHash, frontendCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Xml.XmlException or ArgumentException)
        { _runner.Report("[FAST][EVIDENCE] Hosted proof unavailable: " + SecretRedactor.Redact(ex.Message)); return null; }
    }
}
