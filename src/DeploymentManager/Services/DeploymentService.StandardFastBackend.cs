using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Stage 4: a project, not a C# file, is the unit of native compilation.
    // These records describe the already supported closed literal SDK graph.
    // No claim about evaluated custom imports, arbitrary package generators,
    // a Node-owned target or a redirected MSBuild output layout is made here.
    private sealed record StandardFastProjectCompiler(
        string ProjectRelative, string CodeHash, string IntermediateRelative, string BinaryRelative,
        string OtherCacheHash, string? IntermediateHash, string? BinaryHash, bool LayoutVerified,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string[]? References = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? OtherCacheStampHash = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        long? IntermediateWriteTicks = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        long? BinaryWriteTicks = null);
    private sealed record StandardFastNativeStamp(string Path, long Ticks);
    private sealed record StandardFastBackendEvidence(int Schema, string ScopeHash,
        StandardFastProjectCompiler[] Projects, bool ClockSafe)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Complete => ClockSafe && Projects.Length > 0 && Projects.All(p => p.LayoutVerified &&
            p.IntermediateHash is not null && p.IntermediateHash == p.BinaryHash);
    }
    private sealed record StandardFastBackendPlan(StandardFastProjectCompiler[] Recompile,
        StandardFastProjectCompiler[] RestoreOutput);

    private static bool IsStandardFastSimpleName(string? name)
        => name is { Length: > 0 and <= 100 } &&
           Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z", RegexOptions.CultureInvariant) &&
           !name.EndsWith('.') && !Regex.IsMatch(name.Split('.')[0], @"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z",
               RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string StandardFastRelative(string root, string path)
        => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string StandardFastBackendDigest(StandardFastReceipt receipt)
        => StandardFastDigest(new { receipt.AuditGeneration, receipt.InputsHash, receipt.CacheHash, receipt.HostedHash, receipt.Backend });

    private static bool IsValidStandardFastBackendReceipt(StandardFastReceipt receipt)
    {
        if (receipt.Backend is null) return receipt.BackendDigest is null; // stage 2/3 receipt
        var backend = receipt.Backend;
        if (backend.Schema is not (1 or 2) || !IsStandardFastDigest(backend.ScopeHash) ||
            backend.Projects is not { Length: > 0 and <= 64 } projects ||
            !backend.ClockSafe || !IsStandardFastDigest(receipt.BackendDigest)) return false;
        if (projects.Any(p => p is null || !p.LayoutVerified ||
            p.ProjectRelative is not { Length: > 0 and <= 240 } ||
            p.IntermediateRelative is not { Length: > 0 and <= 320 } ||
            p.BinaryRelative is not { Length: > 0 and <= 320 } ||
            !IsStandardFastDigest(p.CodeHash) || !IsStandardFastDigest(p.OtherCacheHash) ||
            !IsStandardFastDigest(p.IntermediateHash) || p.BinaryHash != p.IntermediateHash)) return false;
        if (projects.Select(p => p.ProjectRelative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != projects.Length ||
            projects.Select(p => Path.GetFileName(p.BinaryRelative)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != projects.Length)
            return false;
        // Schema 2 binds the literal dependency graph and native
        // timestamps used by MSBuild's incremental checks. The outer
        // audit generation rejects all pre-audit receipts.
        if (backend.Schema == 2)
        {
            var names = projects.Select(p => p.ProjectRelative).ToHashSet(StringComparer.Ordinal);
            if (projects.Any(p => !IsStandardFastDigest(p.OtherCacheStampHash) ||
                p.IntermediateWriteTicks is not > 0 || p.BinaryWriteTicks is not > 0 ||
                p.References is null || p.References.Length > 64 ||
                p.References.Distinct(StringComparer.Ordinal).Count() != p.References.Length ||
                p.References.Any(r => string.IsNullOrEmpty(r) || !names.Contains(r) || r == p.ProjectRelative)))
                return false;
        }
        else if (projects.Any(p => p.References is not null || p.OtherCacheStampHash is not null ||
            p.IntermediateWriteTicks is not null || p.BinaryWriteTicks is not null)) return false;
        return receipt.BackendDigest == StandardFastBackendDigest(receipt);
    }

    private static bool StandardFastNativeLayoutRecorded(string root, StandardFastProjectCompiler project,
        string listPath, CancellationToken ct)
    {
        if (!SourceMetadata.OptionalFile(listPath)) return false;
        var intermediate = DeploymentPathSafety.RelativeFile(root, project.IntermediateRelative);
        var binary = DeploymentPathSafety.RelativeFile(root, project.BinaryRelative);
        bool hasIntermediate = false, hasBinary = false;
        foreach (var line in SourceMetadata.ReadText(listPath, 4 * 1024 * 1024).Split('\n'))
        {
            ct.ThrowIfCancellationRequested();
            var value = line.TrimEnd('\r').Trim().Replace('/', Path.DirectorySeparatorChar);
            if (!Path.IsPathFullyQualified(value)) continue;
            // Do not normalize/inspect unrelated paths from a compiler list.
            // Exact expected relative outputs, derived from the current graph,
            // are the only paths this list may corroborate.
            hasIntermediate |= string.Equals(value, intermediate, StringComparison.OrdinalIgnoreCase);
            hasBinary |= string.Equals(value, binary, StringComparison.OrdinalIgnoreCase);
        }
        return hasIntermediate && hasBinary;
    }

    private static bool StandardFastAssemblyIdentity(string path, string name)
    {
        try { return string.Equals(AssemblyName.GetAssemblyName(path).Name, name, StringComparison.Ordinal); }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException or ArgumentException)
        { return false; }
    }

    private StandardFastBackendEvidence? TryCaptureStandardFastBackend(DeploymentProfile profile, string root,
        string[] projects, string configuration, StandardDotNetOptions options,
        StandardFastEntry[] source, StandardFastEntry[] cache, Func<StandardFastPayload, string> scopeFor,
        StandardFastStaticFile[]? staticFiles, CancellationToken ct)
    {
        try
        {
            // The repair adapter needs literal conventional bin/obj locations
            // and unambiguous project/assembly names. More general evaluated
            // graphs are left to standard SDK Publish, not guessed here.
            if (options.TargetFramework is not null || options.RuntimeIdentifier is not null || options.SelfContained == true)
                throw new IOException("An explicitly redirected target framework/runtime is outside the backend repair adapter.");
            var names = projects.Select(p => Path.GetFileNameWithoutExtension(p)).ToArray();
            if (names.Any(n => !IsStandardFastSimpleName(n)) ||
                names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
                throw new IOException("SDK artifact layout requires unique, literal project names.");
            if (source.Any(x => Path.GetExtension(x.Path).Equals(".resx", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Resource generation/indirection is outside the C#-only repair adapter.");
            // MSBuild treats environment variables as properties. Refuse
            // output-name, build graph, compile/reference and glob overrides.
            var forbidden = new[] { "AssemblyName", "TargetName", "TargetExt", "TargetFileName", "OutputType",
                "OutDir", "Platform", "Configuration", "TargetFramework", "RuntimeIdentifier", "SelfContained",
                "AppendTargetFrameworkToOutputPath", "AppendRuntimeIdentifierToOutputPath",
                "AppendPlatformToOutputPath", "MSBuildProjectExtensionsPath", "ArtifactsProjectName",
                "IncludeProjectNameInArtifactsPaths", "UseArtifactsIntermediateOutput", "ArtifactsPivots",
                "DefaultItemExcludes", "EnableDefault", "BuildProjectReferences", "SkipCompilerExecution",
                "SkipCopyBuildProduct", "ProduceReferenceAssembly", "IntermediateAssembly",
                "CoreCompile", "CustomAdditionalCompile", "CompilerResponseFile", "DefineConstants" };
            if (Environment.GetEnvironmentVariables().Keys.Cast<object>().Any(k =>
                forbidden.Any(n => (k.ToString() ?? "").StartsWith(n, StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(k.ToString()!))))
                throw new IOException("External compiler/output property prevents backend cache proof.");

            var codePaths = new HashSet<string>(StringComparer.Ordinal);
            var results = new List<StandardFastProjectCompiler>();
            var assemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cacheByPath = cache.ToDictionary(x => x.Path, x => x.Hash, StringComparer.OrdinalIgnoreCase);
            var clockLimit = DateTime.UtcNow.Ticks;
            // A regenerated reference assembly must be able to invalidate a
            // dependent CoreCompile. Reject future-dated native state rather
            // than assume the compiler can repair a clock-skewed cache.
            var clockSafe = true;
            foreach (var project in projects)
            {
                ct.ThrowIfCancellationRequested();
                var dir = Path.GetDirectoryName(project)!;
                var xml = XDocument.Parse(SourceMetadata.ReadText(project, 1024 * 1024));
                var props = xml.Root!.Elements("PropertyGroup").SelectMany(x => x.Elements()).ToArray();
                var tfm = props.Where(x => x.Name == "TargetFramework").Select(x => x.Value.Trim()).Single();
                var assemblies = props.Where(x => x.Name == "AssemblyName").Select(x => x.Value.Trim()).ToArray();
                var assembly = assemblies.Length == 0 ? Path.GetFileNameWithoutExtension(project) : assemblies.Single();
                if (!IsStandardFastSimpleName(assembly) || !assemblyNames.Add(assembly))
                    throw new IOException("Ambiguous native assembly name.");
                var intermediate = DeploymentPathSafety.RelativeFile(dir, Path.Combine("obj", configuration, tfm, assembly + ".dll"));
                var binary = DeploymentPathSafety.RelativeFile(dir, Path.Combine("bin", configuration, tfm, assembly + ".dll"));
                var ir = StandardFastRelative(root, intermediate);
                var br = StandardFastRelative(root, binary);
                var pr = StandardFastRelative(root, project);
                if (pr.Length > 240 || ir.Length > 320 || br.Length > 320)
                    throw new IOException("Native output mapping exceeds the receipt budget.");
                var code = source.Where(x => Path.GetExtension(x.Path).Equals(".cs", StringComparison.OrdinalIgnoreCase) &&
                    DeploymentPathSafety.Contains(dir, Path.Combine(root, x.Path.Replace('/', Path.DirectorySeparatorChar)))).ToArray();
                foreach (var entry in code)
                    if (!codePaths.Add(entry.Path)) throw new IOException("Overlapping compiler input ownership.");
                var binRoot = Path.Combine(dir, "bin");
                var objRoot = Path.Combine(dir, "obj");
                var native = cache.Where(x =>
                {
                    var path = Path.Combine(root, x.Path.Replace('/', Path.DirectorySeparatorChar));
                    return DeploymentPathSafety.Contains(binRoot, path) || DeploymentPathSafety.Contains(objRoot, path);
                }).ToArray();
                var stamps = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in native)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = DeploymentPathSafety.RelativeFile(root, entry.Path);
                    if (!SourceMetadata.OptionalFile(path)) throw new IOException("Native compiler cache changed during evidence capture.");
                    var ticks = File.GetLastWriteTimeUtc(path).Ticks;
                    if (ticks > clockLimit) clockSafe = false;
                    stamps.Add(entry.Path, ticks);
                }
                var references = xml.Root!.Elements("ItemGroup").Elements("ProjectReference")
                    .Select(x => DeploymentPathSafety.Normalize(Path.GetFullPath((string)x.Attribute("Include")!, dir)))
                    .ToArray();
                if (references.Any(r => !projects.Contains(r, StringComparer.OrdinalIgnoreCase) ||
                    string.Equals(r, project, StringComparison.OrdinalIgnoreCase)) ||
                    references.Distinct(StringComparer.OrdinalIgnoreCase).Count() != references.Length)
                    throw new IOException("Ambiguous native reference graph.");
                var referenceNames = references.Select(r => StandardFastRelative(root,
                        projects.Single(p => string.Equals(p, r, StringComparison.OrdinalIgnoreCase))))
                    .OrderBy(x => x, StringComparer.Ordinal).ToArray();
                cacheByPath.TryGetValue(ir, out var ih);
                cacheByPath.TryGetValue(br, out var bh);
                var otherFiles = native.Where(x =>
                    !string.Equals(x.Path, ir, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(x.Path, br, StringComparison.OrdinalIgnoreCase)).ToArray();
                var other = StandardFastPayloadDigest(otherFiles).Hash;
                var otherStamps = StandardFastDigest(otherFiles.OrderBy(x => x.Path, StringComparer.Ordinal)
                    .Select(x => new StandardFastNativeStamp(x.Path, stamps[x.Path])).ToArray());
                var entryProof = new StandardFastProjectCompiler(pr, StandardFastPayloadDigest(code).Hash,
                    ir, br, other, ih, bh, false, referenceNames, otherStamps,
                    ih is null ? null : stamps[ir], bh is null ? null : stamps[br]);
                var list = Path.Combine(Path.GetDirectoryName(intermediate)!, Path.GetFileName(project) + ".FileListAbsolute.txt");
                var layout = false;
                try
                {
                    layout = StandardFastNativeLayoutRecorded(root, entryProof, list, ct) &&
                        (ih is null || StandardFastAssemblyIdentity(intermediate, assembly)) &&
                        (bh is null || StandardFastAssemblyIdentity(binary, assembly)) &&
                        (ih is null || bh is null || ih == bh);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // Bad compiler ownership metadata is not a reason to
                    // discard the literal project graph. It prevents targeted
                    // deletion, but a clean isolated SDK Publish remains possible.
                    _runner.Report("[FAST][BACKEND] Native file-list proof unavailable: " + SecretRedactor.Redact(ex.Message));
                }
                results.Add(entryProof with { LayoutVerified = layout });
            }
            // All non-C# bytes (including csproj, refs, Razor, version,
            // configs, etc.) and tool/policy identities remain global. Static
            // opt-in file bytes also stay unchanged for this backend-only plan.
            var nonCode = StandardFastPayloadDigest(source.Where(x => !codePaths.Contains(x.Path)));
            var scope = StandardFastDigest(new { Scope = scopeFor(nonCode), Static = staticFiles });
            return new(2, scope, results.OrderBy(x => x.ProjectRelative, StringComparer.Ordinal).ToArray(), clockSafe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or System.Xml.XmlException or NotSupportedException)
        {
            _runner.Report("[FAST][BACKEND] Native repair proof unavailable: " + SecretRedactor.Redact(ex.Message));
            return null;
        }
    }

    private static StandardFastBackendPlan? PlanStandardFastBackend(StandardFastReceipt? prior, StandardFastInputs current)
    {
        if (prior?.Backend is not { Schema: 2, Complete: true } previous ||
            current.Backend is not { Schema: 2, ClockSafe: true } now || !current.NativeValid ||
            previous.ScopeHash != now.ScopeHash || previous.Projects.Length != now.Projects.Length) return null;
        var recompile = new List<StandardFastProjectCompiler>();
        var restore = new List<StandardFastProjectCompiler>();
        for (var i = 0; i < now.Projects.Length; i++)
        {
            var old = previous.Projects[i];
            var next = now.Projects[i];
            if (!next.LayoutVerified || old.ProjectRelative != next.ProjectRelative ||
                old.IntermediateRelative != next.IntermediateRelative || old.BinaryRelative != next.BinaryRelative ||
                old.OtherCacheHash != next.OtherCacheHash || old.OtherCacheStampHash != next.OtherCacheStampHash ||
                old.References is null || next.References is null ||
                !old.References.SequenceEqual(next.References, StringComparer.Ordinal) ||
                (next.IntermediateHash is not null && (next.IntermediateHash != old.IntermediateHash ||
                    next.IntermediateWriteTicks != old.IntermediateWriteTicks)) ||
                (next.BinaryHash is not null && (next.BinaryHash != old.BinaryHash ||
                    next.BinaryWriteTicks != old.BinaryWriteTicks)))
                return null; // unknown cache drift is never overwritten/deleted as proven ownership
            if (old.CodeHash != next.CodeHash || next.IntermediateHash is null) recompile.Add(next);
            else if (next.BinaryHash is null) restore.Add(next);
        }
        // A changed library can change public API, constants or generated
        // reference assemblies even if an old timestamp would suppress the
        // dependent CoreCompile. Conservatively invalidate its transitive
        // consumers, not unrelated projects. No manual compile command.
        var affected = recompile.Select(x => x.ProjectRelative).ToHashSet(StringComparer.Ordinal);
        bool grew;
        do
        {
            grew = false;
            foreach (var project in now.Projects)
                if (project.References!.Any(affected.Contains) && affected.Add(project.ProjectRelative))
                    grew = true;
        } while (grew);
        recompile = now.Projects.Where(p => affected.Contains(p.ProjectRelative)).ToList();
        restore.RemoveAll(p => affected.Contains(p.ProjectRelative));
        return recompile.Count + restore.Count > 0 ? new(recompile.ToArray(), restore.ToArray()) : null;
    }

    private void ApplyStandardFastBackendPlan(DeploymentProfile profile, StandardFastBackendPlan plan, CancellationToken ct)
    {
        // Preflight every deletion before any mutation. Only a current literal
        // intermediate assembly whose bytes match the prior owned compiler
        // output can be retired. Never delete bin, obj, NuGet, node_modules,
        // source, a foreign file, or another project's valid output.
        var retire = new List<(string Path, string Hash, long Ticks)>();
        foreach (var project in plan.Recompile)
        {
            ct.ThrowIfCancellationRequested();
            var path = DeploymentPathSafety.RelativeFile(profile.SourceFolder, project.IntermediateRelative);
            if (DirectConfiguredData(profile, path))
                throw new IOException("Native intermediate overlaps a configured data/keyring location.");
            foreach (var reserved in new[] { profile.HostingRoot, _appData.Root, profile.BackupRoot,
                profile.ApplicationBackupRoot, profile.RecoveryBackupRoot, profile.DatabaseBackupRoot,
                profile.ReadyPublishFolder, profile.DeploymentRepositoryFolder, profile.InstallerCacheFolder, profile.WorkspaceRoot })
                if (!string.IsNullOrWhiteSpace(reserved) && Path.IsPathFullyQualified(reserved))
                {
                    DeploymentPathSafety.RequireSeparate(path, reserved);
                    if (Path.GetPathRoot(reserved) is { Length: 3 } drive && drive[1] == ':')
                        DeploymentPathSafety.RequireSeparateLocalVolumePaths(path, reserved);
                }
            if (project.IntermediateHash is null)
            {
                if (SourceMetadata.OptionalFile(path)) throw new IOException("Missing intermediate appeared during plan.");
                continue; // MSBuild already sees a missing CoreCompile output.
            }
            if (project.IntermediateWriteTicks is not long ticks ||
                !SourceMetadata.OptionalFile(path) || WorkspaceSynchronizer.Hash(path, ct) != project.IntermediateHash ||
                File.GetLastWriteTimeUtc(path).Ticks != ticks)
                throw new IOException("Verified compiler intermediate changed before retirement.");
            retire.Add((path, project.IntermediateHash, ticks));
        }

        foreach (var file in retire)
        {
            ct.ThrowIfCancellationRequested();
            if (!SourceMetadata.OptionalFile(file.Path) || WorkspaceSynchronizer.Hash(file.Path, ct) != file.Hash ||
                File.GetLastWriteTimeUtc(file.Path).Ticks != file.Ticks)
                throw new IOException("Compiler intermediate changed during repair.");
            File.Delete(file.Path);
            if (SourceMetadata.OptionalFile(file.Path)) throw new IOException("Intermediate retirement did not complete.");
        }
        _runner.Report($"[FAST][BACKEND] Retired {retire.Count} proven intermediate DLL(s); " +
            $"projects requiring CoreCompile={plan.Recompile.Length}; missing final outputs={plan.RestoreOutput.Length}. " +
            "Changed projects and their transitive consumers are invalidated; unrelated project outputs remain. MSBuild owns compilation and copy/restore.");
        foreach (var project in plan.Recompile)
            _runner.Report("[FAST][BACKEND] COMPILE_REQUIRED: " + project.ProjectRelative);
        foreach (var project in plan.RestoreOutput)
            _runner.Report("[FAST][BACKEND] OUTPUT_MISSING: " + project.ProjectRelative);
    }

    private static void RequireStandardFastBackendPayload(DeploymentProfile profile, StandardFastBackendEvidence backend,
        string folder, CancellationToken ct)
    {
        if (!backend.Projects.All(p => p.LayoutVerified && p.IntermediateHash is not null && p.BinaryHash == p.IntermediateHash))
            throw new IOException("Native compiler output proof is incomplete.");
        foreach (var project in backend.Projects)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(project.BinaryRelative);
            var file = DeploymentPathSafety.RelativeFile(folder, name);
            var target = DeploymentPathSafety.RelativeFile(profile.HostingRoot, name);
            if (StandardFastExcludedTarget(profile, profile.HostingRoot, target) ||
                !SourceMetadata.OptionalFile(file) || WorkspaceSynchronizer.Hash(file, ct) != project.IntermediateHash)
                throw new IOException("Publish/hosted project assembly does not match the native compiler output: " + name);
        }
    }

    private static void RequireStandardFastIsolatedPayload(DeploymentProfile profile, StandardFastBackendEvidence backend,
        string artifacts, string output, string configuration, CancellationToken ct)
    {
        // The SDK's single-TFM artifacts layout is documented for SDK 8+.
        // Confirm actual private output files, not merely command exit 0.
        var pivot = configuration.ToLowerInvariant();
        foreach (var project in backend.Projects)
        {
            ct.ThrowIfCancellationRequested();
            var projectName = Path.GetFileNameWithoutExtension(project.ProjectRelative);
            var name = Path.GetFileName(project.BinaryRelative);
            var bin = DeploymentPathSafety.RelativeFile(artifacts, Path.Combine("bin", projectName, pivot, name));
            var obj = DeploymentPathSafety.RelativeFile(artifacts, Path.Combine("obj", projectName, pivot, name));
            var assets = DeploymentPathSafety.RelativeFile(artifacts, Path.Combine("obj", projectName, "project.assets.json"));
            var published = DeploymentPathSafety.RelativeFile(output, name);
            if (StandardFastExcludedTarget(profile, profile.HostingRoot, DeploymentPathSafety.RelativeFile(profile.HostingRoot, name)) ||
                !SourceMetadata.OptionalFile(bin) || !SourceMetadata.OptionalFile(obj) ||
                !SourceMetadata.OptionalFile(assets) || !SourceMetadata.OptionalFile(published) ||
                StandardFastHasPackageAssets(assets) ||
                !StandardFastAssemblyIdentity(obj, Path.GetFileNameWithoutExtension(name)))
                throw new IOException("Isolated SDK output layout/provenance is not established for " + project.ProjectRelative);
            var hash = WorkspaceSynchronizer.Hash(obj, ct);
            if (WorkspaceSynchronizer.Hash(bin, ct) != hash || WorkspaceSynchronizer.Hash(published, ct) != hash)
                throw new IOException("Isolated compiler and publish assembly bytes differ: " + name);
        }
    }
}
