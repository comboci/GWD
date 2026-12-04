using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Exact, product-owned opt-in. The ordinary SDK target still works for
    // Direct/Compile/Full and unproved Fast graphs. GWD may prepare this one
    // target only after validating its complete declaration and current bytes.
    private const string StandardFastFrontendDirectory = "GwdFrontend";
    private const string StandardFastFrontendContractName = "gwd-independent-v1";
    private sealed record StandardFastFrontendContract(string ClientRoot, string ClientRelative, string DeclarationHash);
    private sealed record StandardFastFrontendState(string ClientRelative, string IdentityHash,
        string BackendScopeHash, string DependencyKey, string BuildKey, string? ModulesHash,
        string? OutputHash, int OutputCount)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Ready => IsStandardFastDigest(ModulesHash) && IsStandardFastDigest(OutputHash) && OutputCount > 0;
    }

    private static StandardFastFrontendContract? ReadStandardFastFrontendContract(string root, string startup)
    {
        var path = DeploymentPathSafety.RelativeFile(root, "gwd-fast-update.json");
        if (!SourceMetadata.OptionalFile(path)) return null;
        var text = SourceMetadata.ReadText(path, 32768);
        using var doc = JsonDocument.Parse(text);
        var obj = doc.RootElement;
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty("standardFastFrontend", out var optIn))
            return null;
        static bool True(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        static string? Value(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        var client = DeploymentPathSafety.RelativeFile(Path.GetDirectoryName(startup)!, "ClientApp");
        var relative = StandardFastRelative(root, client);
        if (optIn.ValueKind != JsonValueKind.String || optIn.GetString() != StandardFastFrontendContractName ||
            !obj.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out var version) || version != 1 ||
            !True(obj, "backendIndependentOfFrontend") || !True(obj, "frontendIndependentOfBackend") ||
            !True(obj, "retireOwnedFrontendFiles") || Value(obj, "outputDirectory") != "dist" ||
            Value(obj, "publishDirectory") != StandardFastFrontendDirectory ||
            Value(obj, "frontendPath")?.Replace('\\', '/') != relative ||
            relative.Length > 240 || !DeploymentPathSafety.Contains(root, client) || !Directory.Exists(client))
            throw new IOException("Unsupported or incomplete Standard Fast frontend ownership declaration.");
        return new(client, relative, StandardFastDigest(text));
    }

    private static int StandardFastFrontendTargetKind(XElement target)
    {
        // Exact XML shape (including the product's explicit prepared flag).
        // The publish item is outside wwwroot and the SDK asset graph. Never
        // infer a SkipClientBuild switch or skip an unknown target.
        var build = XElement.Parse("""
            <Target Name="GwdBuildFrontend" BeforeTargets="PrepareForBuild" Condition="'$(DesignTimeBuild)' != 'true' And '$(GwdFrontendPrepared)' != 'true'">
              <Exec WorkingDirectory="$(MSBuildProjectDirectory)/ClientApp" Command="npm ci --include=dev --include=optional --include=peer --no-audit --no-fund" />
              <Exec WorkingDirectory="$(MSBuildProjectDirectory)/ClientApp" Command="npm run build" />
            </Target>
            """);
        var collect = XElement.Parse("""
            <Target Name="GwdPublishFrontend" AfterTargets="ComputeFilesToPublish">
              <ItemGroup>
                <ResolvedFileToPublish Include="$(MSBuildProjectDirectory)/ClientApp/dist/**/*">
                  <RelativePath>GwdFrontend/%(RecursiveDir)%(Filename)%(Extension)</RelativePath>
                  <CopyToPublishDirectory>Always</CopyToPublishDirectory>
                </ResolvedFileToPublish>
              </ItemGroup>
            </Target>
            """);
        return XNode.DeepEquals(target, build) ? 1 : XNode.DeepEquals(target, collect) ? 2 : 0;
    }

    private static bool IsValidStandardFastFrontendReceipt(StandardFastReceipt receipt)
    {
        if (receipt.Frontend is not { } frontend) return receipt.FrontendDigest is null && !receipt.FrontendOnlyReceipt;
        if (receipt.FrontendOnlyReceipt && (receipt.Backend is not null || receipt.BackendDigest is not null)) return false;
        return frontend.Ready && frontend.ClientRelative is { Length: > 0 and <= 240 } &&
            (frontend.ClientRelative == "ClientApp" || frontend.ClientRelative.EndsWith("/ClientApp", StringComparison.Ordinal)) &&
            IsStandardFastDigest(frontend.IdentityHash) && IsStandardFastDigest(frontend.BackendScopeHash) &&
            IsStandardFastDigest(frontend.DependencyKey) && IsStandardFastDigest(frontend.BuildKey) &&
            frontend.OutputCount <= StandardFastMaxFiles && IsStandardFastDigest(receipt.FrontendDigest) &&
            receipt.FrontendDigest == StandardFastFrontendDigest(receipt);
    }

    private static string StandardFastFrontendDigest(StandardFastReceipt receipt)
        => StandardFastDigest(new { receipt.AuditGeneration, receipt.InputsHash, receipt.CacheHash, receipt.HostedHash,
            receipt.Frontend, receipt.FrontendOnlyReceipt });

    private static bool MatchesStandardFastFrontendReceipt(StandardFastFrontendState? old, StandardFastFrontendState? current)
        => old is null ? current is null : current is { Ready: true } && old == current;

    // A mapped static-only edit changes BackendScopeHash (it includes
    // static file bytes) but cannot change the independent UI build proof.
    // The static planner separately requires the whole nonstatic scope.
    private static bool MatchesStandardFastFrontendBuild(StandardFastFrontendState? old, StandardFastFrontendState? current)
        => old is null ? current is null : current is { Ready: true } &&
            old == (current with { BackendScopeHash = old.BackendScopeHash });

    private static bool StandardFastFrontendBackendUnchanged(StandardFastReceipt? prior, StandardFastInputs current)
        => prior is { FrontendOnlyReceipt: false, IsolatedHostDigest: null, Frontend: { Ready: true } old } &&
           current.Frontend is { } now &&
           old.IdentityHash == now.IdentityHash && old.BackendScopeHash == now.BackendScopeHash &&
           prior.CacheHash == current.CacheHash && current.NativeValid;

    private static bool IsStandardFastFrontendOnly(StandardFastReceipt? prior, StandardFastInputs current)
        => StandardFastFrontendBackendUnchanged(prior, current) &&
           !MatchesStandardFastFrontendReceipt(prior!.Frontend, current.Frontend);

    private static bool IsStandardFastFrontendOutputPath(string relative)
    {
        if (relative.Length is 0 or > 240 || relative.Contains('\\')) return false;
        foreach (var part in relative.Split('/'))
        {
            if (part.Length is 0 or > 120 || part is "." or ".." || part.EndsWith('.') ||
                !Regex.IsMatch(part, @"\A[A-Za-z0-9_.-]+\z", RegexOptions.CultureInvariant) ||
                Regex.IsMatch(part.Split('.')[0], @"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        }
        // Only ordinary served assets and frontend manifests/chunks; never
        // IIS config, executable, data, keyring or arbitrary deployment files.
        return new[] { ".html", ".htm", ".js", ".mjs", ".css", ".json", ".map", ".webmanifest",
            ".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp", ".avif", ".ico", ".woff", ".woff2",
            ".ttf", ".otf", ".eot", ".wasm", ".txt", ".xml", ".pdf", ".csv", ".mp4", ".webm", ".mp3", ".ogg" }
            .Contains(Path.GetExtension(relative), StringComparer.OrdinalIgnoreCase) &&
            !Path.GetFileName(relative).Equals("app_offline.htm", StringComparison.OrdinalIgnoreCase);
    }

    private static StandardFastPayload CaptureStandardFastFrontendOutput(DeploymentProfile profile, string folder,
        CancellationToken ct, out StandardFastEntry[] entries)
    {
        var payload = StandardFastHashFiles(folder, StandardFastFiles(folder, null, ct), ct, out entries);
        if (entries.Length == 0 || !entries.Any(x => x.Path == "index.html") ||
            !SourceMetadata.OptionalFile(DeploymentPathSafety.RelativeFile(folder, "index.html")) ||
            new FileInfo(DeploymentPathSafety.RelativeFile(folder, "index.html")).Length == 0 ||
            entries.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
            throw new IOException("Frontend output must be a nonempty unambiguous dist with index.html.");
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            var relative = StandardFastFrontendDirectory + "/" + entry.Path;
            if (!IsStandardFastFrontendOutputPath(entry.Path) ||
                StandardFastExcludedTarget(profile, profile.HostingRoot,
                    DeploymentPathSafety.RelativeFile(profile.HostingRoot, relative)))
                throw new IOException("Unsupported or protected independent frontend output path.");
        }
        return payload;
    }

    private static bool MatchesStandardFastFrontendHosted(StandardFastFrontendState? expected, StandardFastHosted hosted)
        => expected is null ? hosted.FrontendHash is null :
            expected.Ready && hosted.FrontendInvariantHash is not null &&
            hosted.FrontendHash == expected.OutputHash && hosted.FrontendCount == expected.OutputCount;

    private static bool IsStandardFastFrontendSourcePath(string client, string path)
        => path.StartsWith(client + "/", StringComparison.OrdinalIgnoreCase);

    private static string StandardFastFrontendNpmPath()
    {
        var npm = EnvironmentService.ResolveExecutable("npm.cmd", @"C:\Program Files\nodejs\npm.cmd");
        if (!Path.IsPathFullyQualified(npm) || !SourceMetadata.OptionalFile(npm))
            throw new IOException("The independent frontend requires a fixed absolute npm installation.");
        var directory = Path.GetDirectoryName(npm)!;
        if (!SourceMetadata.OptionalFile(Path.Combine(directory, "node.exe")) ||
            !SourceMetadata.OptionalFile(Path.Combine(directory, "node_modules", "npm", "bin", "npm-cli.js")))
            throw new IOException("Node and the actual npm CLI must be installed together.");
        return npm;
    }

    private static bool StandardFastFrontendUsesTypeScript(string client)
    {
        using var manifest = JsonDocument.Parse(SourceMetadata.ReadText(Path.Combine(client, "package.json"), 1024 * 1024));
        using var locked = JsonDocument.Parse(SourceMetadata.ReadText(Path.Combine(client, "package-lock.json"), 32 * 1024 * 1024));
        var pkg = manifest.RootElement;
        var lockRoot = locked.RootElement;
        if (pkg.ValueKind != JsonValueKind.Object || pkg.TryGetProperty("workspaces", out _) ||
            !lockRoot.TryGetProperty("lockfileVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var value) || value != 3 ||
            !lockRoot.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Object ||
            !packages.TryGetProperty("", out _) ||
            SourceMetadata.OptionalFile(Path.Combine(client, "npm-shrinkwrap.json")))
            throw new IOException("The frontend requires an ordinary npm v3 lockfile without workspaces/shrinkwrap.");
        foreach (var package in packages.EnumerateObject())
        {
            if (package.Name == "") continue;
            if (!package.Name.StartsWith("node_modules/", StringComparison.Ordinal) ||
                package.Value.ValueKind != JsonValueKind.Object ||
                (package.Value.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.True) ||
                !package.Value.TryGetProperty("resolved", out var resolved) || resolved.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(resolved.GetString(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                !package.Value.TryGetProperty("integrity", out var integrity) || integrity.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(integrity.GetString()))
                throw new IOException("Linked, external-local or unqualified npm packages are outside the frontend proof.");
            _ = DeploymentPathSafety.RelativeFile(client, package.Name);
        }
        if (!pkg.TryGetProperty("scripts", out var scripts) || scripts.ValueKind != JsonValueKind.Object ||
            !scripts.TryGetProperty("build", out var build) || build.ValueKind != JsonValueKind.String ||
            new[] { "prebuild", "postbuild", "preinstall", "install", "postinstall", "prepare",
                "preprepare", "postprepare", "prepublish", "prepublishOnly", "dependencies" }
                .Any(name => scripts.TryGetProperty(name, out _)))
            throw new IOException("Frontend build/install script ownership is not the supported literal contract.");
        return build.GetString() switch
        {
            "tsc --noEmit --incremental false && vite build --outDir dist --emptyOutDir" => true,
            "tsc -b --force && vite build --outDir dist --emptyOutDir" => true,
            "vite build --outDir dist --emptyOutDir" => false,
            _ => throw new IOException("Frontend build must use the declared local tsc/Vite command and clean generated dist.")
        };
    }

    private static void RequireStandardFastFrontendConfiguration(string root, string client, string npm)
    {
        // The initial adapter does not infer external npm config/prefix,
        // linked workspaces or module resolution. Offline/Hybrid policy is
        // supplied only by the existing GWD runner and install arguments.
        foreach (System.Collections.DictionaryEntry value in Environment.GetEnvironmentVariables())
        {
            var name = value.Key.ToString() ?? "";
            if ((name.StartsWith("npm_config_", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("NODE_PATH", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("GwdFrontendPrepared", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(value.Value?.ToString()))
                throw new IOException("External npm/MSBuild ownership override prevents independent frontend proof.");
        }
        for (string? directory = client; directory is not null; directory = Path.GetDirectoryName(directory))
        {
            if (StandardFastExists(Path.Combine(directory, ".npmrc")))
                throw new IOException("Project/ancestor npm configuration is outside the initial frontend adapter.");
            if (!string.Equals(directory, client, StringComparison.OrdinalIgnoreCase) &&
                StandardFastExists(Path.Combine(directory, "package.json")))
                throw new IOException("An ancestor npm project/workspace is outside the independent frontend adapter.");
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!Path.IsPathFullyQualified(home) || !Path.IsPathFullyQualified(roaming))
            throw new IOException("User npm configuration location is unavailable.");
        foreach (var path in new[] { Path.Combine(home, ".npmrc"), Path.Combine(roaming, "npm", "etc", "npmrc"),
            Path.Combine(Path.GetDirectoryName(npm)!, "etc", "npmrc") })
            if (StandardFastExists(path)) throw new IOException("External user/global npm configuration prevents proof.");
        if (!DeploymentPathSafety.Contains(root, client)) throw new IOException("Frontend outside source.");
    }

    private void RequireStandardFastFrontendGeneratedPaths(DeploymentProfile profile, string client)
    {
        foreach (var folder in new[] { "node_modules", "dist" })
        {
            var path = DeploymentPathSafety.RelativeFile(client, folder);
            foreach (var reserved in new[] { _appData.Root, profile.HostingRoot, profile.ReadyPublishFolder, profile.DeploymentRoot,
                profile.BackupRoot, profile.PersistentDataRoot, profile.ApplicationBackupRoot, profile.RecoveryBackupRoot,
                profile.DatabaseBackupRoot, profile.WorkspaceRoot, profile.DeploymentRepositoryFolder,
                profile.InstallerCacheFolder, profile.DatabaseFilePath, profile.DatabaseCreationDirectory,
                profile.DataProtectionKeyRingPath })
                if (!string.IsNullOrWhiteSpace(reserved) && Path.IsPathFullyQualified(reserved))
                {
                    DeploymentPathSafety.RequireSeparate(path, reserved);
                    if (Path.GetPathRoot(reserved) is { Length: 3 } drive && drive[1] == ':')
                        DeploymentPathSafety.RequireSeparateLocalVolumePaths(path, reserved);
                }
            if (StandardFastExists(path))
            {
                if (!Directory.Exists(path)) throw new IOException("Generated frontend path is not a directory.");
                DeploymentPathSafety.RequirePlainTree(path);
            }
        }
    }

    private StandardFastFrontendState CaptureStandardFastFrontend(DeploymentProfile profile, string root,
        string[] projectDirs, StandardFastFrontendContract contract, StandardFastEntry[] source,
        Func<StandardFastPayload, string> scopeFor, StandardFastStaticFile[]? staticFiles, string mode,
        CancellationToken ct)
    {
        var client = contract.ClientRoot;
        var npm = StandardFastFrontendNpmPath();
        RequireStandardFastFrontendConfiguration(root, client, npm);
        RequireStandardFastFrontendGeneratedPaths(profile, client);
        var usesTsc = StandardFastFrontendUsesTypeScript(client);
        var toolRoot = Path.GetDirectoryName(npm)!;
        var toolchain = StandardFastHashFiles(toolRoot, StandardFastFiles(toolRoot, null, ct), ct);
        var dependencyInput = StandardFastPayloadDigest(source.Where(x =>
            x.Path == contract.ClientRelative + "/package.json" || x.Path == contract.ClientRelative + "/package-lock.json"));
        if (dependencyInput.Count != 2) throw new IOException("Frontend dependency inputs are not covered by the source inventory.");
        var env = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Select(x => new { Name = x.Key.ToString() ?? "", Value = x.Value?.ToString() })
            .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var key = StandardFastDigest(new { Schema = 1, root, contract.ClientRelative, toolRoot, toolchain, mode,
            Cache = GetFastCachePaths(profile).NpmCache, dependencyInput, Environment = env });
        var frontendInputs = StandardFastPayloadDigest(source.Where(x =>
            IsStandardFastFrontendSourcePath(contract.ClientRelative, x.Path) ||
            !Path.GetExtension(x.Path).Equals(".cs", StringComparison.OrdinalIgnoreCase) ||
            !projectDirs.Any(dir => DeploymentPathSafety.Contains(dir, Path.Combine(root, x.Path)))));
        var backendInputs = StandardFastPayloadDigest(source.Where(x =>
            !IsStandardFastFrontendSourcePath(contract.ClientRelative, x.Path)));
        // All non-C# authored metadata/version/config inputs remain possible
        // frontend inputs. The contract only separates backend C# from UI.
        var buildKey = StandardFastDigest(new { Scope = scopeFor(frontendInputs), DependencyKey = key });
        var backendScope = StandardFastDigest(new { Scope = scopeFor(backendInputs), Static = staticFiles });
        var identity = StandardFastDigest(new { Scope = scopeFor(StandardFastPayloadDigest(Array.Empty<StandardFastEntry>())),
            contract.ClientRelative, contract.DeclarationHash });
        string? modulesHash = null, outputHash = null;
        var count = 0;
        try
        {
            var modules = DeploymentPathSafety.RelativeFile(client, "node_modules");
            if (Directory.Exists(modules) && MatchesPreparedNpmInstallation(client) &&
                SourceMetadata.OptionalFile(Path.Combine(modules, ".bin", "vite.cmd")) &&
                (!usesTsc || SourceMetadata.OptionalFile(Path.Combine(modules, ".bin", "tsc.cmd"))))
            {
                var installed = StandardFastHashFiles(modules, StandardFastFiles(modules, null, ct), ct);
                if (installed.Count > 0) modulesHash = installed.Hash;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException)
        { _runner.Report("[FAST][FRONTEND] Installed tree evidence unavailable: " + SecretRedactor.Redact(ex.Message)); }
        try
        {
            var output = CaptureStandardFastFrontendOutput(profile, DeploymentPathSafety.RelativeFile(client, "dist"), ct, out _);
            outputHash = output.Hash;
            count = output.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { _runner.Report("[FAST][FRONTEND] Generated output evidence unavailable: " + SecretRedactor.Redact(ex.Message)); }
        return new(contract.ClientRelative, identity, backendScope, key, buildKey, modulesHash, outputHash, count);
    }

    private async Task<StandardFastInputs> PrepareStandardFastFrontendAsync(DeploymentProfile profile,
        StandardDotNetOptions options, StandardFastReceipt? prior, StandardFastInputs before,
        BuildPerformanceTrace trace, CancellationToken ct)
    {
        var current = before.Frontend ?? throw new IOException("No independent frontend declaration.");
        var old = prior?.Frontend;
        var install = current.ModulesHash is null || old is null || old.DependencyKey != current.DependencyKey ||
            old.ModulesHash != current.ModulesHash;
        var build = install || !current.Ready || old is null || old.BuildKey != current.BuildKey ||
            old.OutputHash != current.OutputHash || old.OutputCount != current.OutputCount;
        if (!install && !build)
        {
            trace.AddSkipped("npm ci", "Locked package metadata, actual installed bytes and toolchain match prior success.");
            trace.AddSkipped("npm run build", "All effective frontend inputs and generated output match prior success.");
            _runner.Report("[FAST][FRONTEND] REUSE: npm ci=0; npm run build=0; tsc=0; Vite=0.");
            return before;
        }

        // Reconfirm declaration, paths and source before npm can mutate the
        // explicitly reserved native node_modules or generated dist folders.
        var confirmed = TryCaptureStandardFastInputs(profile, options, ct);
        if (!SameStandardFastInputs(confirmed, before))
            throw new IOException("Frontend source, dependency or output evidence changed before preparation.");
        var root = DeploymentPathSafety.Normalize(profile.SourceFolder);
        var startup = DeploymentPathSafety.Normalize(profile.ApiProjectPath);
        var contract = ReadStandardFastFrontendContract(root, startup) ??
            throw new IOException("Independent frontend ownership no longer exists.");
        if (contract.ClientRelative != current.ClientRelative)
            throw new IOException("Frontend identity changed before preparation.");
        var client = contract.ClientRoot;
        var npm = StandardFastFrontendNpmPath();
        RequireStandardFastFrontendConfiguration(root, client, npm);
        RequireStandardFastFrontendGeneratedPaths(profile, client);
        var mode = StandardDependencyMode(options.DependencyMode);
        var policy = profile.SnapshotForHealth();
        policy.DependencyResolutionMode = mode;
        policy.OfflineBuild = IsOfflineOnly(policy);
        var cache = GetFastCachePaths(policy).NpmCache;
        var environment = new Dictionary<string, string?>
        {
            ["PATH"] = Path.GetDirectoryName(npm) + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? "")
        };
        using var offline = policy.OfflineBuild ? _runner.BeginOfflineNpmEnvironment(cache) : null;
        using var commandTrace = _runner.BeginPerformanceTrace(trace);
        _runner.Report($"[FAST][FRONTEND] PREPARE: npm ci={(install ? 1 : 0)}; npm run build={(build ? 1 : 0)}; policy={mode}. Child process counts require actual runtime evidence.");
        if (install)
        {
            OperationPerformanceBaseline.Current?.MarkPhase("Locked frontend dependency install");
            var arguments = BuildNpmInstallArguments(mode, cache, "ci", ignoreScripts: false) +
                " --include=dev --include=optional --include=peer";
            var result = await trace.MeasureAsync("npm ci", () => _runner.RunAsync(npm, arguments, client, ct,
                environment: environment));
            if (result.ExitCode != 0) ThrowBuildFailure(npm, result);
            ct.ThrowIfCancellationRequested();
            var installed = TryCaptureStandardFastInputs(profile, options, ct);
            if (!SameStandardFastFrontendAuthored(before, installed) || installed!.Frontend!.ModulesHash is null)
                throw new IOException("npm ci did not establish the locked installed tree or changed authored inputs.");
        }
        else trace.AddSkipped("npm ci", "Verified package-lock, toolchain and actual installed tree unchanged.");

        if (build)
        {
            RequireStandardFastFrontendGeneratedPaths(profile, client);
            OperationPerformanceBaseline.Current?.MarkPhase("Independent frontend build");
            var started = DateTime.UtcNow;
            var result = await trace.MeasureAsync("npm run build", () => _runner.RunAsync(npm, "run build --loglevel=error",
                client, ct, environment: environment));
            if (result.ExitCode != 0) ThrowBuildFailure(npm, result);
            // The declared build must actually produce its entrypoint. A
            // successful Vite command that redirected output elsewhere may
            // not certify an old dist merely because it still exists.
            var index = DeploymentPathSafety.RelativeFile(client, "dist/index.html");
            if (!SourceMetadata.OptionalFile(index) || File.GetLastWriteTimeUtc(index) < started)
                throw new IOException("Frontend build did not produce a fresh declared dist/index.html.");
        }
        ct.ThrowIfCancellationRequested();
        var after = TryCaptureStandardFastInputs(profile, options, ct);
        if (!SameStandardFastFrontendAuthored(before, after) || after!.Frontend is not { Ready: true })
            throw new IOException("Frontend preparation changed covered source/native cache or lacks a valid locked tree and dist.");
        return after;
    }

    private static bool SameStandardFastFrontendAuthored(StandardFastInputs before, StandardFastInputs? after)
        => after?.Frontend is { } next && before.Frontend is { } old &&
           after.InputsHash == before.InputsHash && after.CacheHash == before.CacheHash &&
           next.ClientRelative == old.ClientRelative && next.IdentityHash == old.IdentityHash &&
           next.BackendScopeHash == old.BackendScopeHash && next.DependencyKey == old.DependencyKey &&
           next.BuildKey == old.BuildKey;
}
