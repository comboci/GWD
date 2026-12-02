using GenericWeb.DeploymentManager.Services;
using GenericWeb.DeploymentManager.Models;
using System.Reflection;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class WorkspaceSyncTests
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new InvalidOperationException(label);
        Console.WriteLine("PASS: " + label);
    }
    public static void Run(string root)
    {
        var incoming = Path.Combine(root, "incoming");
        var workspaceRoot = Path.Combine(root, "workspaces");
        var workspace = Path.Combine(workspaceRoot, "NSPOffice");
        const string relative = "src/NSPOffice.Api/Program.cs";
        void Write(string folder, string path, string text)
        {
            var full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
        // Synthetic health-route regression, padded to equal byte count to expose V71's bug.
        const string routes = "app.MapGet(\"/api/v1/health\", () => \"OK\");\napp.MapGet(\"/api/v1/health/live\", () => \"OK\");\n";
        var old = routes + routes;
        var fresh = routes.PadRight(old.Length, ' ');
        Write(incoming, relative, fresh);
        Write(incoming, "src/NSPOffice.Api/NSPOffice.Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net9.0</TargetFramework></PropertyGroup></Project>");
        Write(incoming, "Directory.Build.props", "<Project />");
        Write(incoming, "global.json", "{}");
        Write(incoming, "package-lock.json", "{}");
        var first = WorkspaceSynchronizer.Sync(incoming, workspace, Console.WriteLine);
        Check(first.Added == 5 && first.Verified == 5, "Initial sync verifies all source and build-critical files");
        Write(workspace, relative, old);
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(incoming, relative), stamp);
        File.SetLastWriteTimeUtc(Path.Combine(workspace, relative), stamp);
        Check(new FileInfo(Path.Combine(incoming, relative)).Length == new FileInfo(Path.Combine(workspace, relative)).Length,
            "Regression fixture has identical sizes and timestamps, manifest already trusts Incoming");
        Write(workspace, "src/NSPOffice.Api/Removed.cs", "// untracked stale compile input");
        foreach (var excluded in new[] { ".git", "IIS-Publish", "bin", "obj", "node_modules", ".vs", "dist", "out" })
        {
            Write(incoming, excluded + "/excluded.cs", "source-cache");
            Write(workspace, excluded + "/excluded.cs", "workspace-cache");
        }
        var runner = new CommandRunner(); runner.Output += Console.WriteLine;
        var deployment = new DeploymentService(runner, new SqlServerService(runner, new PrerequisiteService(runner)), new AppDataService());
        var profile = new DeploymentProfile { SourceFolder = incoming, WorkspaceRoot = workspaceRoot, ApplicationName = "NSPOffice",
            ApiProjectPath = Path.Combine(incoming, "src/NSPOffice.Api/NSPOffice.Api.csproj"), TargetFrameworkMajor=9, RequiresNode=false };
        var result = typeof(DeploymentService).GetMethod("PrepareStableWorkspace", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(deployment, new object[] { profile, CancellationToken.None })!;
        var builtProfile = (DeploymentProfile)result.GetType().GetProperty("Profile")!.GetValue(result)!;
        Check(builtProfile.SourceFolder == workspace && builtProfile.ApiProjectPath.StartsWith(workspace), "Production pipeline remaps build to verified workspace");
        Check(File.ReadAllText(Path.Combine(workspace, relative)) == fresh && WorkspaceSynchronizer.Hash(Path.Combine(incoming, relative)) == WorkspaceSynchronizer.Hash(Path.Combine(workspace, relative)),
            "Production sync overwrites stale Program.cs despite equal metadata and trusted manifest; SHA256 equal");
        Check(File.GetLastWriteTimeUtc(Path.Combine(workspace, relative)) > stamp,
            "Changed build input gets fresh timestamp so incremental compiler cannot trust old source timestamp");
        Check(!File.Exists(Path.Combine(workspace, "src/NSPOffice.Api/Removed.cs")), "Untracked stale .cs removed without relying on manifest");
        Check(new[] { ".git", "IIS-Publish", "bin", "obj", "node_modules", ".vs", "dist", "out" }.All(d => File.ReadAllText(Path.Combine(workspace, d, "excluded.cs")) == "workspace-cache"), "Explicit cache exclusions preserved");
        // Real source projects inside tests/ stay included; archived copies and
        // their duplicate Web projects/Node packages never enter the workspace.
        var archiveFolders = new[] { ".closeout", ".recovery", "TestResults", "tests/Old/TestResults" };
        foreach (var archive in archiveFolders)
        {
            Write(incoming, archive + "/OldApi/OldApi.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
            Write(incoming, archive + "/OldApi/package.json", "{}");
            Write(workspace, archive + "/retained.txt", "old local evidence");
        }
        var env = new EnvironmentService(runner);
        // Path.Combine with a slash-delimited relative fixture can retain '/'
        // on Windows; directory enumeration returns canonical '\\' paths.
        // Compare the actual normalized path, not separator spelling.
        var detectedApi = env.DetectApiProject(incoming);
        Check(detectedApi is not null &&
            string.Equals(Path.GetFullPath(detectedApi), Path.GetFullPath(profile.ApiProjectPath), StringComparison.OrdinalIgnoreCase),
            "Discovery chooses actual API rather than a copied archive project");
        // Root package-lock.json is not package.json. Only archived folders have npm manifests.
        Check(!env.DetectNodeRequirement(incoming, profile.ApiProjectPath), "Archived npm manifests do not require Node");
        Check(DeploymentService.ResolveCanonicalSourceRoot(incoming, Path.Combine(incoming, ".closeout", "OldApi", "OldApi.csproj")) == incoming,
            "Stale archive project selection cannot change canonical source root");
        Check(archiveFolders.All(folder => WorkspaceSynchronizer.IsExcluded(folder + "/OldApi/OldApi.csproj")) &&
            !WorkspaceSynchronizer.IsExcluded("tests/RegressionTests/Fixture.cs") &&
            !WorkspaceSynchronizer.IsExcluded("src/TestResultsService.cs"), "Generated output exclusions never exclude ordinary test source");
        var repeat = WorkspaceSynchronizer.Sync(incoming, workspace, Console.WriteLine);
        Check(archiveFolders.All(folder => !File.Exists(Path.Combine(workspace, folder, "OldApi", "OldApi.csproj")) &&
            File.ReadAllText(Path.Combine(workspace, folder, "retained.txt")) == "old local evidence"),
            "Old archive payload neither copied nor deleted; existing evidence remains outside the verified inventory");
        Check(repeat.Unchanged == 5 && repeat.Verified == 5 && repeat.Updated == 0, "Unchanged still receives full mandatory hash verification");
        var beforeFailure = File.ReadAllText(Path.Combine(workspace, ".gwd-workspace-manifest.json"));
        bool mutated = false, blocked = false; var logs = new List<string>();
        try
        {
            WorkspaceSynchronizer.Sync(incoming, workspace, line =>
            {
                logs.Add(line); Console.WriteLine(line);
                if (!mutated && line.Contains("Unchanged:")) { mutated = true; Write(workspace, relative, old); }
            });
        }
        catch (InvalidOperationException ex) { blocked = ex.Message.Contains("Build/Publish blocked"); }
        Check(blocked && logs.Any(l => l.Contains("Mismatch: " + relative) && l.Contains("source SHA256=") && l.Contains("workspace SHA256=")), "Post-sync corruption blocks Build/Publish with path and both hashes");
        Check(File.ReadAllText(Path.Combine(workspace, ".gwd-workspace-manifest.json")) == beforeFailure, "Failed verification cannot promote manifest");
        WorkspaceSynchronizer.Sync(incoming, workspace, Console.WriteLine);
        mutated = false; blocked = false;
        try
        {
            WorkspaceSynchronizer.Sync(incoming, workspace, line =>
            {
                if (!mutated && line.Contains("Unchanged:")) { mutated = true; Write(incoming, relative, old); Write(workspace, relative, old); }
            });
        }
        catch (InvalidOperationException) { blocked = true; }
        Check(blocked, "Incoming mutation during sync rejected even when both current hashes match");
        Write(incoming, relative, fresh);
        File.WriteAllText(Path.Combine(workspace, ".gwd-workspace-manifest.json"), "broken manifest");
        Check(WorkspaceSynchronizer.Sync(incoming, workspace, Console.WriteLine).Verified == 5, "Corrupt legacy manifest cannot suppress repair or verification");
        var publishRunner = new CommandRunner();
        var commands = 0; mutated = false; blocked = false;
        publishRunner.Output += line =>
        {
            Console.WriteLine(line);
            if (line.StartsWith(">>>")) commands++;
            if (!mutated && line.Contains("Unchanged:")) { mutated = true; Write(workspace, relative, old); }
        };
        var publisher = new DeploymentService(publishRunner, new SqlServerService(publishRunner, new PrerequisiteService(publishRunner)), new AppDataService());
        profile.BuildMode = "Fast Local Test";
        profile.DeploymentRoot = Path.Combine(root, "deployment");
        try { publisher.PublishAsync(profile).GetAwaiter().GetResult(); }
        catch (InvalidOperationException ex) { blocked = ex.Message.Contains("Build/Publish blocked"); }
        Check(blocked && commands == 0 && !Directory.Exists(Path.Combine(profile.DeploymentRoot, "Staging")),
            "Actual PublishAsync mismatch stops before staging or any external build/publish command");
        WorkspaceSynchronizer.Sync(incoming, workspace, Console.WriteLine);
        var acquire = typeof(DeploymentService).GetMethod("AcquireWorkspaceLease", BindingFlags.Static | BindingFlags.NonPublic)!;
        using (var lease = (FileStream)acquire.Invoke(null, new object[] { profile })!)
        {
            blocked = false;
            try { publisher.PublishAsync(profile).GetAwaiter().GetResult(); }
            catch (IOException) { blocked = true; }
            Check(blocked && commands == 0, "Concurrent pipeline cannot modify/build a leased workspace");
        }
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel(); blocked = false;
        try { WorkspaceSynchronizer.Sync(incoming, workspace, Console.WriteLine, cancelled.Token); }
        catch (OperationCanceledException) { blocked = true; }
        Check(blocked, "Cancellation stops pipeline");
        // A large unchanged repeat must still hash all four inventories, without
        // emitting two per-file success log records or losing terminal progress.
        var manySource = Path.Combine(root, "many-source");
        var manyWorkspace = Path.Combine(root, "many-workspace");
        const int fileCount = 300;
        for (var i = 0; i < fileCount; i++) Write(manySource, $"src/item-{i:D4}.txt", "x");
        WorkspaceSynchronizer.Sync(manySource, manyWorkspace, _ => { });
        var quietLogs = new List<string>();
        var progressEvents = new List<(string Phase, int Done, int? Total)>();
        var quietRepeat = WorkspaceSynchronizer.Sync(manySource, manyWorkspace, quietLogs.Add,
            reportProgress: (phase, done, total) => progressEvents.Add((phase, done, total)));
        Check(quietRepeat.Unchanged == fileCount && quietRepeat.Verified == fileCount && quietRepeat.Mismatch == 0,
            "Quiet repeat retains full byte verification");
        Check(quietLogs.Count(line => line.StartsWith("[WORKSPACE] Unchanged:")) == 1 &&
            quietLogs.Count(line => line.StartsWith("[WORKSPACE] Verified:")) == 1,
            "Ordinary unchanged and verified logs bounded to one sample each");
        var phases = new[] { "Incoming source scan", "Existing workspace scan", "Verify incoming source", "Verify synchronized workspace" };
        Check(phases.All(phase => quietLogs.Any(line => line.Contains(phase + " completed:") &&
            line.Contains("hashBytes=300;") && line.Contains("elapsedMs="))),
            "Every mandatory scan reports actual bytes read and elapsed time");
        Check(phases.Concat(new[] { "Workspace sync", "Workspace SHA256 comparison" }).All(phase =>
            progressEvents.Any(e => e.Phase == phase && e.Done == fileCount && e.Total == fileCount)),
            "Throttling preserves exact terminal progress for all phases");
        // Preserve the aggregate fingerprint wire format when scratch storage is reused.
        var hashFiles = typeof(DeploymentService).GetMethod("HashFiles", BindingFlags.Static | BindingFlags.NonPublic)!;
        var a = Path.Combine(manySource, "src", "item-0000.txt");
        var b = Path.Combine(manySource, "src", "item-0001.txt");
        var aggregate = (string)hashFiles.Invoke(null, new object[] { new[] { b, a }, manySource })!;
        var expectedAggregate = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("src/item-0000.txt\nxsrc/item-0001.txt\nx")));
        Check(aggregate == expectedAggregate, "Aggregate fingerprint bytes and ordering remain identical");
        // V302 compares the grouped implementation against the real V3 hash
        // function, including duplicate paths (nested frontend roots).
        var hashGroups = typeof(DeploymentService).GetMethod("HashFingerprintGroups", BindingFlags.Static | BindingFlags.NonPublic)!;
        var groupLogs = new List<string>();
        string[] CompareGroups(string[][] groups)
        {
            var grouped = (string[])hashGroups.Invoke(null, new object[] { manySource, groups, (Action<string>)groupLogs.Add })!;
            var independent = groups.Select(g => (string)hashFiles.Invoke(null, new object[] { g, manySource })!).ToArray();
            Check(grouped.SequenceEqual(independent), "Grouped digest equals independent V3 SHA256 for every group");
            return grouped;
        }
        var normalGroups = new[] { new[] { b, a }, new[] { a }, new[] { b }, Array.Empty<string>() };
        var firstGrouped = CompareGroups(normalGroups);
        Check(groupLogs.Any(l => l.Contains("memberships=4; fileReads=2; hashBytes=2; independentOrder=False")),
            "Overlapping groups read each physical input once in ordinary case");
        CompareGroups(new[] { new[] { b, a, a }, new[] { a, b }, Array.Empty<string>() });
        Check(groupLogs.Any(l => l.Contains("memberships=5; fileReads=5; hashBytes=5; independentOrder=True")),
            "Duplicate membership uses legacy independent ordering without deduplication");
        var sameStamp = File.GetLastWriteTimeUtc(a);
        File.WriteAllText(a, "y");
        File.SetLastWriteTimeUtc(a, sameStamp);
        Check(!CompareGroups(normalGroups).SequenceEqual(firstGrouped),
            "Grouped digest reads real bytes despite unchanged length and timestamp");
        bool missingBlocked = false;
        try
        {
            hashGroups.Invoke(null, new object[] { manySource, new[] { new[] { Path.Combine(manySource, "missing.txt") } }, (Action<string>)groupLogs.Add });
        }
        catch (TargetInvocationException ex) when (ex.InnerException is IOException) { missingBlocked = true; }
        Check(missingBlocked, "Disappeared fingerprint input fails closed");

        // Production group selection: root frontend, nested package and sibling
        // backend paths, with SQL, configuration and unknown source extensions.
        var fpRoot = Path.Combine(root, "grouped-fingerprint");
        var sourcePaths = new[] { "package.json", "package-lock.json", "src/App.cs", "src/custom.xyz", "db/Migrations/init.sql",
            "Directory.Build.props", "client/package.json", "client/package-lock.json", "client/app.ts",
            "client/inner/package.json", "client/inner/nested.ts", "client/build/generated.txt",
            "TestResults/old.txt", "client/node_modules/cache.txt", "version.txt" };
        foreach (var path in sourcePaths) Write(fpRoot, path, path == "version.txt" ? "302.0.0" : path);
        var fingerprintProfile = new DeploymentProfile { SourceFolder = fpRoot, ApiProjectPath = Path.Combine(fpRoot, "src/App.cs") };
        var compute = typeof(DeploymentService).GetMethod("ComputeSmartState", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var state = compute.Invoke(deployment, new object[] { fingerprintProfile, "frontend-output" })!;
        string Legacy(params string[] paths) => (string)hashFiles.Invoke(null, new object[] { paths.Select(p => Path.GetFullPath(Path.Combine(fpRoot, p))).ToArray(), fpRoot })!;
        string Property(string name) => (string)state.GetType().GetProperty(name)!.GetValue(state)!;
        Check(Property("FrontendHash") == Legacy("src/App.cs", "src/custom.xyz", "db/Migrations/init.sql", "Directory.Build.props",
                "client/package.json", "client/package-lock.json", "client/app.ts", "client/inner/package.json", "client/inner/nested.ts",
                "version.txt", "client/app.ts", "client/inner/package.json", "client/inner/nested.ts", "client/inner/nested.ts") &&
            Property("DependencyHash") == Legacy("package.json", "package-lock.json", "client/package.json", "client/package-lock.json", "client/inner/package.json") &&
            Property("BackendHash") == Legacy("package.json", "package-lock.json", "src/App.cs", "src/custom.xyz", "db/Migrations/init.sql", "Directory.Build.props", "version.txt") &&
            Property("MigrationHash") == Legacy("db/Migrations/init.sql") &&
            Property("BackendDependencyHash") == Legacy("Directory.Build.props") &&
            Property("SourceVersion") == "302.0.0",
            "Production grouping preserves V3 coverage, nested duplicates, dependency paths and source version");
        // V303: match the real NSPOffice root deployment manifest shape,
        // with separately named human release label and API version.
        var metadataRoot = Path.Combine(root, "release-metadata");
        var metadataProfile = new DeploymentProfile { SourceFolder = metadataRoot,
            ApiProjectPath = Path.Combine(metadataRoot, "src", "Api", "Api.csproj") };
        Write(metadataRoot, "src/Api/Api.csproj", "<Project />");
        Write(metadataRoot, "version.txt", "old-legacy");
        Write(metadataRoot, "nested/version.txt", "unrelated");
        const string manifest = "{\"schemaVersion\":1,\"version\":\"897.0.0\",\"releaseLabel\":\"V897\",\"backend\":{\"project\":\"src/Api/Api.csproj\"}}";
        const string props = "<Project><PropertyGroup><ProductVersion>897.0.0</ProductVersion><ProductReleaseLabel>V897</ProductReleaseLabel><Version>$(ProductVersion)</Version></PropertyGroup></Project>";
        Write(metadataRoot, "deployment.manifest.json", manifest);
        Write(metadataRoot, "Directory.Build.props", props);
        var resolveVersion = typeof(DeploymentService).GetMethod("TryReadSourceVersionFromInventory", BindingFlags.Static | BindingFlags.NonPublic)!;
        string ReadVersion(IEnumerable<string>? inventory = null) =>
            (string)resolveVersion.Invoke(null, new object?[] { metadataProfile, inventory })!;
        Check(ReadVersion() == "897.0.0", "Explicit deployment manifest version wins over legacy files and human label");
        Check(ReadVersion(Directory.EnumerateFiles(metadataRoot, "*", SearchOption.AllDirectories)) == "897.0.0",
            "Source release discovery works with supplied inventory");
        Check(ReadVersion(new[] { Path.Combine(metadataRoot, "version.txt") }) == "",
            "New manifest outside verified inventory cannot establish version");
        Write(metadataRoot, "Directory.Build.props", props.Replace("897.0.0", "896.0.0"));
        Check(ReadVersion() == "", "Conflicting build properties prohibit release reuse");
        Write(metadataRoot, "Directory.Build.props", props);
        Write(metadataRoot, "deployment.manifest.json", manifest.Replace("src/Api/Api.csproj", "src/Other/Other.csproj"));
        Check(ReadVersion() == "", "Manifest for different API cannot establish selected release");
        Write(metadataRoot, "deployment.manifest.json", "{broken");
        Check(ReadVersion() == "", "Invalid authoritative manifest never falls back to legacy metadata");
        var beforeManifestRemoval = Directory.GetFiles(metadataRoot, "*", SearchOption.AllDirectories);
        File.Delete(Path.Combine(metadataRoot, "deployment.manifest.json"));
        Check(ReadVersion(beforeManifestRemoval) == "", "Removed authoritative manifest cannot fall back within verified inventory");
        Check(ReadVersion() == "old-legacy", "Legacy root version preferred over unrelated nested version");
        Write(metadataRoot, "version.json", "{\"version\":\"different\"}");
        Check(ReadVersion() == "", "Ambiguous legacy version fails closed");
        Write(metadataRoot, "version.json", "{\"Version\":\"old-legacy\"}");
        Check(ReadVersion() == "old-legacy", "Consistent legacy version declarations accepted");
        // V304: speculative capture is read-only and the initial scan may be
        // adopted only after a same-root name/metadata recheck; final content
        // scans are still independent and authoritative.
        var warmSource = Path.Combine(root, "warm-source");
        var warmWorkspace = Path.Combine(root, "warm-workspace");
        Write(warmSource, "src/input.txt", "a");
        var captureSource = typeof(WorkspaceSynchronizer).GetMethod("CaptureSourceInventory", BindingFlags.Static | BindingFlags.NonPublic)!;
        var syncWithInventory = typeof(WorkspaceSynchronizer).GetMethod("SyncWithSourceInventory", BindingFlags.Static | BindingFlags.NonPublic)!;
        object CaptureWarm() => captureSource.Invoke(null, new object[] { warmSource, CancellationToken.None })!;
        var warmLogs = new List<string>();
        WorkspaceSynchronizer.Result UseWarm(object inventory, string? source = null) =>
            (WorkspaceSynchronizer.Result)syncWithInventory.Invoke(null, new object?[] { source ?? warmSource, warmWorkspace,
                (Action<string>)warmLogs.Add, CancellationToken.None, null, inventory })!;
        var warm = CaptureWarm();
        Check(!Directory.Exists(warmWorkspace) && !File.Exists(Path.Combine(warmSource, ".gwd-workspace-manifest.json")),
            "Read-only prefetch never creates or modifies workspace or source manifest");
        Check(UseWarm(warm).Verified == 1 && warmLogs.Any(l => l.Contains("Prefetch adopted:")) &&
            warmLogs.Any(l => l.Contains("Validate prefetched source metadata completed:") && l.Contains("hashBytes=0;")) &&
            warmLogs.Any(l => l.Contains("Verify incoming source completed:") && l.Contains("hashBytes=1;")) &&
            warmLogs.Any(l => l.Contains("Verify synchronized workspace completed:") && l.Contains("hashBytes=1;")),
            "Completed prefetch avoids one timed byte scan but retains both final full SHA256 passes");
        warm = CaptureWarm();
        Write(warmSource, "src/added.txt", "b");
        warmLogs.Clear();
        Check(UseWarm(warm).Added == 1 && warmLogs.Any(l => l.Contains("Prefetch rejected:")) &&
            warmLogs.Any(l => l.Contains("Incoming source scan completed:") && l.Contains("hashBytes=2;")),
            "Changed file inventory rejects prefetch before workspace mutation and uses full initial scan");
        warm = CaptureWarm();
        var warmFile = Path.Combine(warmSource, "src", "input.txt");
        var warmStamp = File.GetLastWriteTimeUtc(warmFile);
        var warmCreated = File.GetCreationTimeUtc(warmFile);
        var warmManifest = File.ReadAllText(Path.Combine(warmWorkspace, ".gwd-workspace-manifest.json"));
        File.WriteAllText(warmFile, "z");
        File.SetLastWriteTimeUtc(warmFile, warmStamp);
        File.SetCreationTimeUtc(warmFile, warmCreated);
        warmLogs.Clear();
        bool staleBytesBlocked = false;
        try { UseWarm(warm); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException inner &&
            inner.Message.Contains("Build/Publish blocked")) { staleBytesBlocked = true; }
        Check(staleBytesBlocked && warmLogs.Any(l => l.Contains("Prefetch adopted:")) &&
            File.ReadAllText(Path.Combine(warmWorkspace, ".gwd-workspace-manifest.json")) == warmManifest,
            "Same-size same-timestamp mutation after capture fails final byte verification without manifest promotion");
        Check(WorkspaceSynchronizer.Sync(warmSource, warmWorkspace, _ => { }).Updated == 1,
            "Ordinary next attempt repairs stale workspace after rejected byte verification");
        var differentSource = Path.Combine(root, "other-warm-source");
        Write(differentSource, "src/input.txt", "q");
        warmLogs.Clear();
        Check(UseWarm(CaptureWarm(), differentSource).Verified == 1 &&
            warmLogs.Any(l => l.Contains("Prefetch not adopted: source root changed")),
            "Different source root cannot consume speculative evidence");
        // V306: combined offline clean installation is eligible only when
        // npm must create node_modules and a real lockfile is present.
        var depsRoot = Path.Combine(root, "offline-dependency-fixture");
        Write(depsRoot, "package.json", "{\"name\":\"fixture\",\"version\":\"1.0.0\"}");
        var combine = typeof(DeploymentService).GetMethod("CanCombineOfflineFrontendInstall", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool CanCombine() => (bool)combine.Invoke(null, new object[] { depsRoot })!;
        Check(!CanCombine(), "Unlocked frontend retains isolated offline validation");
        Write(depsRoot, "package-lock.json", "{}");
        Check(CanCombine(), "Locked frontend with no node_modules qualifies for single clean workspace installation");
        Directory.CreateDirectory(Path.Combine(depsRoot, "node_modules"));
        Check(!CanCombine(), "Existing node_modules remains intact and uses ordinary dependency validation");
        Directory.Delete(Path.Combine(depsRoot, "node_modules"));
        Write(depsRoot, "node_modules", "not a directory");
        Check(!CanCombine(), "Non-directory node_modules does not qualify");
        File.Delete(Path.Combine(depsRoot, "node_modules"));
        File.Delete(Path.Combine(depsRoot, "package-lock.json"));
        Write(depsRoot, "npm-shrinkwrap.json", "{}");
        Check(CanCombine(), "npm shrinkwrap is accepted as a locked clean-install input");
        Directory.CreateDirectory(Path.Combine(depsRoot, "package-lock.json"));
        Check(!CanCombine(), "Unsafe alternate lockfile cannot qualify for combined install");
        Directory.Delete(Path.Combine(depsRoot, "package-lock.json"));
        File.Delete(Path.Combine(depsRoot, "package.json"));
        Check(!CanCombine(), "Missing frontend package manifest cannot qualify");
        // V307: the restore graph must use the same configuration as its build.
        var restoreArgsMethod = typeof(DeploymentService).GetMethod("BuildSourceRestoreArguments", BindingFlags.Static | BindingFlags.NonPublic)!;
        var restoreProfile = new DeploymentProfile { ApiProjectPath = Path.Combine(root, "API source", "App.csproj"), BuildMode = "Full IIS Deploy" };
        string RestoreArgs(string? config, bool offline) =>
            (string)restoreArgsMethod.Invoke(null, new object?[] { restoreProfile, Path.Combine(root, "NuGet packages"), config, offline })!;
        var configPath = Path.Combine(root, "NuGet config", "test.config");
        var releaseArgs = RestoreArgs(configPath, true);
        Check(releaseArgs.Contains("-p:Configuration=Release -p:SkipClientBuild=true") &&
            releaseArgs.Contains("--no-http-cache") && releaseArgs.Contains($"--configfile \"{configPath}\"") &&
            releaseArgs.Contains($"\"{restoreProfile.ApiProjectPath}\""),
            "Offline Release restore matches publish configuration with local-only arguments");
        restoreProfile.BuildMode = "Fast Local Test";
        var debugArgs = RestoreArgs(configPath, false);
        Check(debugArgs.Contains("-p:Configuration=Debug -p:SkipClientBuild=true") && !debugArgs.Contains("--no-http-cache") &&
            debugArgs.Contains("--configfile"), "Hybrid Debug restore matches local build configuration");
        Check(!RestoreArgs(null, false).Contains("--configfile"), "Online restore retains project and system NuGet configuration");
        bool offlineConfigRequired = false;
        try { RestoreArgs(null, true); } catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { offlineConfigRequired = true; }
        Check(offlineConfigRequired, "Offline restore refuses missing explicit local-only config");
        var writeConfig = typeof(DeploymentService).GetMethod("WriteNugetConfigIfChanged", BindingFlags.Static | BindingFlags.NonPublic)!;
        Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
        void Config(params string[] lines) => writeConfig.Invoke(null, new object[] { configPath, lines });
        Config("<configuration />");
        var oldConfigTime = new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(configPath, oldConfigTime);
        var stableConfigTime = File.GetLastWriteTimeUtc(configPath);
        Config("<configuration />");
        Check(File.GetLastWriteTimeUtc(configPath) == stableConfigTime, "Identical NuGet configuration preserves timestamp");
        Config("<configuration><packageSources><clear /></packageSources></configuration>");
        Check(File.ReadAllText(configPath).Contains("<clear />") && File.GetLastWriteTimeUtc(configPath) != stableConfigTime &&
            !Directory.EnumerateFiles(Path.GetDirectoryName(configPath)!, "*.tmp").Any(),
            "Changed NuGet configuration is replaced with complete content and no temporary files");
        // V308: a result that says Ok=false must never look DONE in a
        // benchmark simply because the dependency probe returned normally.
        var outcomeTrace = new BuildPerformanceTrace("Fast IIS Update", "Offline Only");
        outcomeTrace.Measure("Probe", () => (Ok: false, Detail: "missing local tool"));
        outcomeTrace.MeasureAsync("Offline validation", () =>
            Task.FromResult(new DeploymentService.OfflinePackageValidation(false, "package unavailable"))).GetAwaiter().GetResult();
        outcomeTrace.MeasureAsync("Healthy probe", () => Task.FromResult((Ok: true, Detail: "available"))).GetAwaiter().GetResult();
        outcomeTrace.Measure("Process", () => new CommandResult(2, "", "failure"));
        outcomeTrace.AddSkipped("Skipped", "not required");
        outcomeTrace.Complete();
        Check(outcomeTrace.Stages.Select(stage => stage.Status).SequenceEqual(new[] { "FAILED", "FAILED", "DONE", "FAILED", "SKIPPED" }) &&
            outcomeTrace.Stages[0].Detail.Contains("missing local tool") &&
            outcomeTrace.Stages[1].Detail.Contains("package unavailable"),
            "Performance reports distinguish negative dependency results, nonzero exits, success and skipped stages");
        Console.WriteLine("WORKSPACE REGRESSION TESTS COMPLETE");
    }
}
