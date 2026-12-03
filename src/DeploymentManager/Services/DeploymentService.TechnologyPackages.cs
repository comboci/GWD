using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Keep a package-only boundary until the common IIS/rollback engine knows
    // the hosting contract of each strategy. This is not a successful deploy.
    public const string TechnologyPackageOnlyMarker = ".gwd-package-only";
    private const string PackageIncompleteMarker = ".deployment-incomplete";

    public static TechnologyPackagePlan GetTechnologyPackagePlan(SourceDiscoveryResult source) => TechnologyPackagePlan.Inspect(source);

    public async Task<string> PrepareTechnologyPackageAsync(DeploymentProfile selection,CancellationToken ct=default)
    {
        ProjectStorage.Validate(selection);
        var previous = _buildProtection;
        _buildProtection = Protection;
        try { return await PrepareTechnologyPackageCoreAsync(selection, ct); }
        finally { _buildProtection = previous; }
    }

    private async Task<string> PrepareTechnologyPackageCoreAsync(DeploymentProfile selection,CancellationToken ct)
    {
        // Explicit package preparation never writes deployment settings or uses
        // SQL credentials. The established Deploy/fast-artifact pipeline stays unchanged.
        var profile=selection.SnapshotForHealth();
        profile.SqlPassword="";profile.SqlCredentialConfigured=false;
        profile.BuildMode="Full IIS Deploy";
        var protection = Protection;
        if (protection.IsReadOnlyFallback) throw new IOException("Build protection settings are unreadable.");
        profile.GitSourceVerificationMode = protection.GitVerification ? "Strict" : "Off";
        if (protection.GitVerification) await VerifyIncomingGitProvenanceAsync(profile, ct);
        if (protection.SourceSnapshot) profile = CreateSourceSnapshot(profile, ct);
        var root=DeploymentPathSafety.Normalize(Path.GetFullPath(profile.SourceFolder));
        var incoming=GenericSourceDiscovery.Inspect(root,string.IsNullOrWhiteSpace(profile.ApiProjectPath)?null:profile.ApiProjectPath,ct);
        var plan=TechnologyPackagePlan.Inspect(incoming);
        if(!plan.CanPrepare)throw new InvalidOperationException(plan.Detail);
        profile.DependencyResolutionMode=NormalizeDependencyMode(profile.DependencyResolutionMode);
        profile.OfflineBuild=IsOfflineOnly(profile);
        var trace=new BuildPerformanceTrace("Prepare verified package",profile.DependencyResolutionMode);
        LastPerformanceSnapshot=trace;
        try
        {
            if (plan.Strategy == TechnologyBuildStrategy.StaticCopy && (!protection.StableWorkspaceSync || protection.SourceSnapshot))
            {
                var before = protection.ExtendedSourceVerification
                    ? WorkspaceSynchronizer.Scan(root, ct, _runner.Report, "Static source before packaging") : null;
                var result = PrepareDirectStaticPackage(profile, root, plan, trace, ct);
                VerifyExtendedSourceInputs(root, before, ct);
                return result;
            }
            var useWorkspace = protection.StableWorkspaceSync && !protection.SourceSnapshot;
            var workspaceBase=DeploymentPathSafety.RequireExclusiveLocalTarget(useWorkspace ? profile.WorkspaceRoot : Path.Combine(_appData.Root, "PackageOperations"));
            var packageBase=DeploymentPathSafety.RequireExclusiveLocalTarget(profile.DeploymentRoot);
            var workRoot=DeploymentPathSafety.Normalize(Path.Combine(workspaceBase,"TechnologyPackages"));
            var packageRoot=DeploymentPathSafety.Normalize(Path.Combine(packageBase,"BuildPackages"));
            DeploymentPathSafety.RequireSeparate(root,workRoot);
            DeploymentPathSafety.RequireSeparate(root,packageRoot);
            DeploymentPathSafety.RequireSeparate(workRoot,packageRoot);
            foreach(var protectedPath in new[]{profile.HostingRoot,profile.BackupRoot,profile.DatabaseFilePath,profile.DatabaseCreationDirectory}
                .Where(x=>!string.IsNullOrWhiteSpace(x)))
            {
                DeploymentPathSafety.RequireSeparate(workRoot,protectedPath);
                DeploymentPathSafety.RequireSeparate(packageRoot,protectedPath);
            }
            // Shared cache is allowed to contain the workspace, never the incoming source or output package.
            var repository=GetOfflinePaths(profile).Root;
            if(plan.RequiresNode||plan.Strategy is TechnologyBuildStrategy.DotNetPublish or TechnologyBuildStrategy.ClassicMsBuild)
            {
                var safeRepository=DeploymentPathSafety.RequireExclusiveLocalTarget(repository);
                DeploymentPathSafety.RequireSeparate(root,safeRepository);
                DeploymentPathSafety.RequireSeparate(packageRoot,safeRepository);
                if(!string.IsNullOrWhiteSpace(profile.HostingRoot))DeploymentPathSafety.RequireSeparate(safeRepository,profile.HostingRoot);
                if(!string.IsNullOrWhiteSpace(profile.BackupRoot))DeploymentPathSafety.RequireSeparate(safeRepository,profile.BackupRoot);
                foreach(var db in new[]{profile.DatabaseFilePath,profile.DatabaseCreationDirectory}.Where(x=>!string.IsNullOrWhiteSpace(x)))
                    DeploymentPathSafety.RequireSeparate(safeRepository,db);
            }
            // A plain static site may have authored assets under names that the
            // standard source mirror treats as generated. Refuse silent omission.
            if(plan.Strategy==TechnologyBuildStrategy.StaticCopy)
                RequireStaticSourceCoverage(MapInput(root,plan.EntryRelative),ct);
            ct.ThrowIfCancellationRequested();
            var id=DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N");
            var attempt=Path.Combine(workRoot,id);
            var finalAttempt=Path.Combine(packageRoot,id);
            DeploymentPathSafety.Normalize(attempt);DeploymentPathSafety.Normalize(finalAttempt);
            if(Directory.Exists(attempt)||Directory.Exists(finalAttempt))throw new IOException("Package attempt directory collision.");
            Directory.CreateDirectory(attempt);
            using var lease=new FileStream(Path.Combine(attempt,".gwd-package.lock"),FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
            var work=useWorkspace ? Path.Combine(attempt,"source") : root;
            var generated=Path.Combine(attempt,"generated");
            Directory.CreateDirectory(generated);
            _runner.Report("[PACKAGE] "+plan.Strategy+" — "+plan.Detail);
            _runner.Report("[PACKAGE] Verified isolated workspace; source scripts run only after explicit package request. This is not a process sandbox.");
            if (useWorkspace)
            {
                var sync=trace.Measure("Verified package source mirror",
                    ()=>WorkspaceSynchronizer.Sync(root,work,_runner.Report,ct,(phase,done,total)=>trace.UpdateWork(phase,done,total)),
                    "Explicit Stable Workspace Sync; source-copy safety verification.");
                _runner.CodeQuality?.BindVerifiedSourceFingerprint(sync.VerifiedSourceFiles);
            }
            else trace.AddSkipped("Package source mirror", "Stable Workspace Sync OFF: compile directly from the selected source or explicitly requested snapshot.");
            var workspaceProject=plan.ProjectRelative.Length==0?null:MapInput(work,plan.ProjectRelative);
            var workDiscovery=GenericSourceDiscovery.Inspect(work,workspaceProject,ct);
            var confirmed=TechnologyPackagePlan.Inspect(workDiscovery);
            if(!confirmed.CanPrepare||confirmed!=plan)
                throw new IOException("Package plan changed during verified source transfer. Reinspect the original source.");
            profile.SourceFolder=work;
            profile.ApiProjectPath=workspaceProject??"";
            profile.RequiresNode=plan.RequiresNode;
            if(plan.FrameworkMajor>0)profile.TargetFrameworkMajor=plan.FrameworkMajor;
            var extendedInputs = protection.ExtendedSourceVerification
                ? WorkspaceSynchronizer.Scan(work, ct, _runner.Report, "Extended package source verification") : null;
            var entry=MapInput(work,plan.EntryRelative);
            string? nodeOutput=null;
            if(plan.RequiresNode)
                nodeOutput=await BuildLockedBrowserPackageAsync(profile,plan,root,work,trace,ct);
            switch(plan.Strategy)
            {
                case TechnologyBuildStrategy.DotNetPublish:
                {
                    var dotnet=FindPackageTool("dotnet.exe",root,attempt,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"dotnet","dotnet.exe"));
                    var paths=GetOfflinePaths(profile);
                    string? config=null;
                    if(profile.DependencyResolutionMode!="Neutral")Directory.CreateDirectory(paths.NugetPackages);
                    if(profile.DependencyResolutionMode is "Offline Only" or "Hybrid")config=WriteNugetConfig(profile,profile.OfflineBuild);
                    var args=BuildSourceRestoreArguments(profile,paths.NugetPackages,config,profile.OfflineBuild);
                    await trace.MeasureAsync("Package dotnet restore",()=>_runner.RunCheckedAsync(dotnet,args,work,ct,TimeSpan.FromMinutes(15)));
                    await trace.MeasureAsync("Package dotnet publish",()=>_runner.RunCheckedAsync(dotnet,
                        $"publish \"{profile.ApiProjectPath}\" -c Release --no-restore -o \"{generated}\" -p:SkipClientBuild=true --verbosity minimal",work,ct,TimeSpan.FromMinutes(30)));
                    if(nodeOutput is not null)
                    {
                        var wwwroot=Path.Combine(generated,"wwwroot");
                        DeploymentPathSafety.Normalize(wwwroot);
                        if(Directory.Exists(wwwroot))
                        {
                            DeploymentPathSafety.RequirePlainTree(wwwroot);
                            Directory.Delete(wwwroot,true); // generated attempt output only
                        }
                        CopyDirectory(nodeOutput,wwwroot,ct);
                        if(FullSha256Enabled && HashDirectory(nodeOutput)!=HashDirectory(wwwroot))throw new IOException("Fresh frontend overlay differs from generated browser output.");
                    }
                    break;
                }
                case TechnologyBuildStrategy.ClassicMsBuild:
                {
                    var msbuild=await FindClassicMsBuildAsync(root,attempt,ct);
                    var config=profile.DependencyResolutionMode is "Offline Only" or "Hybrid"?WriteNugetConfig(profile,profile.OfflineBuild):null;
                    var restore=$"\"{profile.ApiProjectPath}\" /t:Restore /p:RestorePackagesConfig=true /p:Configuration=Release /nologo";
                    if(config is not null)restore+=$" \"/p:RestoreConfigFile={config}\"";
                    if(profile.OfflineBuild)restore+=" /p:RestoreNoCache=true";
                    await trace.MeasureAsync("Classic NuGet restore",()=>_runner.RunCheckedAsync(msbuild,restore,work,ct,TimeSpan.FromMinutes(15)));
                    var publish=$"\"{profile.ApiProjectPath}\" /t:Build /p:Configuration=Release /p:BuildProjectReferences=true /p:DeployOnBuild=true /p:WebPublishMethod=FileSystem \"/p:PublishUrl={generated}\" /p:DeleteExistingFiles=false /nologo /verbosity:minimal";
                    await trace.MeasureAsync("Classic MSBuild web publish",()=>_runner.RunCheckedAsync(msbuild,publish,work,ct,TimeSpan.FromMinutes(30)));
                    break;
                }
                case TechnologyBuildStrategy.ClassicWebSiteCompiler:
                {
                    var compiler=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"Microsoft.NET","Framework64","v4.0.30319","aspnet_compiler.exe");
                    if(!File.Exists(compiler))throw new FileNotFoundException("ASP.NET Framework v4 x64 compiler is not installed.",compiler);
                    await trace.MeasureAsync("Classic Web Site precompile",()=>_runner.RunCheckedAsync(compiler,
                        $"-v / -p \"{entry}\" \"{generated}\"",work,ct,TimeSpan.FromMinutes(30)));
                    break;
                }
                case TechnologyBuildStrategy.StaticCopy:
                    trace.Measure("Static site package",()=>CopyStaticAssets(entry,generated,ct));
                    break;
                case TechnologyBuildStrategy.NpmBrowserBuild:
                    if(nodeOutput is null)throw new IOException("Frontend build returned no fresh browser output.");
                    trace.Measure("Browser output staging",()=>CopyDirectory(nodeOutput,generated,ct));
                    break;
                default:throw new InvalidOperationException("Unimplemented technology package strategy.");
            }
            ct.ThrowIfCancellationRequested();
            trace.Measure("Validate technology package",()=>ValidateTechnologyPayload(plan.Strategy,generated,ct));
            VerifyExtendedSourceInputs(work, extendedInputs, ct);
            // No package visible as complete until copied bytes and inventory match.
            var inventory=PackageInventory(generated,ct);
            Directory.CreateDirectory(finalAttempt);
            var payload=Path.Combine(finalAttempt,"payload");
            Directory.CreateDirectory(payload);
            // Establish the non-deployable state before any payload bytes are copied.
            File.WriteAllText(Path.Combine(payload,TechnologyPackageOnlyMarker),"Package-only output. Common IIS activation contract not yet qualified.");
            File.WriteAllText(Path.Combine(payload,PackageIncompleteMarker),"Package preparation incomplete.");
            CopyDirectory(generated,payload,ct);
            var copied=PackageInventory(payload,ct,allowIncompleteMarker:true);
            if(inventory.Count!=copied.Count||inventory.Any(x=>!copied.TryGetValue(x.Key,out var sha)||sha!=x.Value))
                throw new IOException("Package copy failed SHA-256 verification.");
            var receipt=new
            {
                schemaVersion=1,strategy=plan.Strategy.ToString(),state="PACKAGE_PREPARED_NOT_DEPLOYED",
                source=plan.ProjectRelative,entry=plan.EntryRelative,frontend=plan.FrontendRelative,
                createdUtc=DateTimeOffset.UtcNow,files=inventory,
                sourceVerification=useWorkspace ? "Verified workspace mirror" : "DIRECT_SOURCE",dependencyMode=profile.DependencyResolutionMode,
                deploymentAuthorized=false
            };
            File.WriteAllText(Path.Combine(finalAttempt,"gwd-package-receipt.json"),JsonSerializer.Serialize(receipt,new JsonSerializerOptions{WriteIndented=true}));
            ct.ThrowIfCancellationRequested();
            File.Delete(Path.Combine(payload,PackageIncompleteMarker));
            _runner.Report("[PACKAGE] Package prepared and SHA-256 verified (NOT DEPLOYED): "+payload);
            return payload;
        }
        finally{trace.Complete();}
    }

    private static string MapInput(string root,string relative)
    {
        if(relative==".")return DeploymentPathSafety.Normalize(root);
        return DeploymentPathSafety.RelativeFile(root,relative);
    }

    private static string FindPackageTool(string name,string source,string attempt,params string[] preferred)
    {
        var path=(Environment.GetEnvironmentVariable("PATH")??"").Split(Path.PathSeparator,StringSplitOptions.RemoveEmptyEntries)
            .Select(x=>x.Trim().Trim('"')).Where(Path.IsPathFullyQualified).Select(x=>Path.Combine(x,name));
        foreach(var candidate in preferred.Concat(path))
        {
            if(!File.Exists(candidate))continue;
            var full=Path.GetFullPath(candidate);
            if(DeploymentPathSafety.Contains(source,full)||DeploymentPathSafety.Contains(attempt,full))continue;
            return full;
        }
        throw new FileNotFoundException("Required installed build tool is missing: "+name);
    }

    private async Task<string> FindClassicMsBuildAsync(string source,string attempt,CancellationToken ct)
    {
        var vswhere=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"Microsoft Visual Studio","Installer","vswhere.exe");
        if(!File.Exists(vswhere))throw new FileNotFoundException("Visual Studio Installer / vswhere is required. Install MSBuild and Web Build Tools.",vswhere);
        var found=await _runner.RunCheckedAsync(vswhere,"-products * -requires Microsoft.Component.MSBuild -property installationPath",null,ct,TimeSpan.FromSeconds(30));
        foreach(var line in found.Output.Split(new[]{'\r','\n'},StringSplitOptions.RemoveEmptyEntries))
        {
            var root=line.Trim();
            if(!Path.IsPathFullyQualified(root)||!Directory.Exists(root))continue;
            root=Path.GetFullPath(root);
            if(DeploymentPathSafety.Contains(source,root)||DeploymentPathSafety.Contains(attempt,root))continue;
            var executable=Path.Combine(root,"MSBuild","Current","Bin","MSBuild.exe");
            var targets=Path.Combine(root,"MSBuild","Microsoft","VisualStudio");
            if(File.Exists(executable)&&Directory.Exists(targets)&&Directory.EnumerateDirectories(targets,"v*")
                .Any(x=>File.Exists(Path.Combine(x,"WebApplications","Microsoft.WebApplication.targets"))))
                return executable;
        }
        throw new InvalidOperationException("No installed Visual Studio MSBuild with Web Application targets found. Install the Web Build Tools workload and required .NET Framework targeting pack.");
    }

    private async Task<string> BuildLockedBrowserPackageAsync(DeploymentProfile profile,TechnologyPackagePlan plan,string sourceRoot,string work,BuildPerformanceTrace trace,CancellationToken ct)
    {
        var client=MapInput(work,plan.FrontendRelative);
        var candidates=plan.FrontendOutput.Length>0?new[]{MapInput(client,plan.FrontendOutput)}:
            new[]{"dist","build","out"}.Select(x=>Path.Combine(client,x)).ToArray();
        // Never delete source-owned build directories or trust old output.
        foreach(var candidate in candidates)
            if(Directory.Exists(candidate)||File.Exists(candidate))
                throw new IOException("Frontend output path already exists before build. Use a fresh generated output directory or declare frontend.output.");
        var node=FindPackageTool("node.exe",sourceRoot,Path.GetDirectoryName(work)!,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"nodejs","node.exe"));
        var npmCli=Path.Combine(Path.GetDirectoryName(node)!,"node_modules","npm","bin","npm-cli.js");
        if(!File.Exists(npmCli))throw new FileNotFoundException("npm CLI was not found beside the installed node.exe.",npmCli);
        var cache=GetFastCachePaths(profile).NpmCache;
        if(profile.DependencyResolutionMode is "Hybrid" or "Offline Only")Directory.CreateDirectory(cache);
        var install=BuildNpmInstallArguments(profile.DependencyResolutionMode,cache,"ci",ignoreScripts:false);
        _runner.Report("[PACKAGE] npm ci uses the selected dependency policy; project scripts are trusted code, not sandboxed network execution.");
        await trace.MeasureAsync("Locked npm restore",()=>_runner.RunCheckedAsync(node,$"\"{npmCli}\" {install}",client,ct,TimeSpan.FromMinutes(20)));
        foreach(var candidate in candidates)
            if(Directory.Exists(candidate)||File.Exists(candidate))
                throw new IOException("Dependency restore created the designated browser output. Fresh build output cannot be established.");
        await trace.MeasureAsync("Browser frontend build",()=>_runner.RunCheckedAsync(node,$"\"{npmCli}\" run build --loglevel=error",client,ct,TimeSpan.FromMinutes(30)));
        var roots=new List<string>();
        foreach(var candidate in candidates.Where(Directory.Exists))
        {
            DeploymentPathSafety.RequirePlainTree(candidate);
            var directories=Directory.EnumerateFiles(candidate,"*",SearchOption.AllDirectories)
                .Where(IsBrowserEntry).Select(x=>Path.GetDirectoryName(x)!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            roots.AddRange(directories.Where(x=>!directories.Any(y=>!string.Equals(x,y,StringComparison.OrdinalIgnoreCase)&&DeploymentPathSafety.Contains(y,x))));
        }
        if(roots.Count!=1)throw new IOException("No unique fresh browser output root. Declare frontend.output with the actual browser publish directory.");
        if(plan.FrontendOutput.Length>0&&!string.Equals(roots[0],candidates[0],StringComparison.OrdinalIgnoreCase))
            throw new IOException("Declared frontend.output must itself contain the browser entry document.");
        ValidateTechnologyPayload(TechnologyBuildStrategy.NpmBrowserBuild,roots[0],ct);
        return roots[0];
    }

    private static bool IsBrowserEntry(string path)=>new[]{".html",".htm"}.Contains(Path.GetExtension(path),StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> BrowserAssetExtensions=new(StringComparer.OrdinalIgnoreCase)
    {
        ".html",".htm",".css",".js",".mjs",".json",".svg",".png",".jpg",".jpeg",".gif",".webp",".avif",".ico",".bmp",
        ".woff",".woff2",".ttf",".otf",".eot",".txt",".xml",".webmanifest",".map",".wasm",".pdf",".mp3",".ogg",
        ".wav",".mp4",".webm",".vtt",".csv",".m4a"
    };
    private static bool IsStaticMetadata(string name)=>name.Equals(".gwd-workspace-manifest.json",StringComparison.OrdinalIgnoreCase)||
        name.Equals("deployment.manifest.json",StringComparison.OrdinalIgnoreCase)||
        name.Equals("package.json",StringComparison.OrdinalIgnoreCase)||name.Equals("package-lock.json",StringComparison.OrdinalIgnoreCase)||
        name.Equals("npm-shrinkwrap.json",StringComparison.OrdinalIgnoreCase)||name.Equals("README.md",StringComparison.OrdinalIgnoreCase)||
        name.Equals("LICENSE",StringComparison.OrdinalIgnoreCase)||name.Equals("LICENSE.md",StringComparison.OrdinalIgnoreCase)||
        name.Equals(".gitignore",StringComparison.OrdinalIgnoreCase)||name.Equals(".gitattributes",StringComparison.OrdinalIgnoreCase);


    // Direct static source traversal: skip only explicit repository/editor metadata;
    // never traverse .git, do not invoke a compiler or copy a source mirror.
    private static void CopyDirectStaticAssets(string source, string destination, CancellationToken ct)
    {
        DeploymentPathSafety.RequireSeparate(source, destination);
        void Visit(string directory)
        {
            ct.ThrowIfCancellationRequested();
            DeploymentPathSafety.Normalize(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (new[] { ".git", ".vs", ".worktrees" }.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                if (IsStaticMetadata(name)) continue;
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked static source input: " + path);
                var relative = Path.GetRelativePath(source, path);
                if (relative.Split(Path.DirectorySeparatorChar).Any(x =>
                    x.StartsWith(".", StringComparison.Ordinal) ||
                    ConventionalPersistentDirectories.Contains(x, StringComparer.OrdinalIgnoreCase) ||
                    new[] { "App_Code", "bin", "obj", "node_modules" }.Contains(x, StringComparer.OrdinalIgnoreCase)))
                    throw new IOException("Private, generated or persistent directory in static source: " + relative);
                if ((attributes & FileAttributes.Directory) != 0) { Visit(path); continue; }
                RequireBrowserAsset(path);
                if (name.Equals("web.config", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Custom web.config requires the explicit reviewed package workflow.");
                var next = DeploymentPathSafety.RelativeFile(destination, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(next)!);
                File.Copy(path, next, overwrite: false);
            }
        }
        Visit(source);
    }

    private string PrepareDirectStaticPackage(DeploymentProfile profile, string source, TechnologyPackagePlan plan,
        BuildPerformanceTrace trace, CancellationToken ct)
    {
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(profile.DeploymentRoot, "BuildPackages"));
        DeploymentPathSafety.RequireSeparate(root, source);
        foreach (var path in new[] { profile.HostingRoot, profile.BackupRoot, profile.DatabaseFilePath,
            profile.DatabaseCreationDirectory, profile.DataProtectionKeyRingPath, profile.DeploymentRepositoryFolder }
            .Where(x => !string.IsNullOrWhiteSpace(x)))
            DeploymentPathSafety.RequireSeparate(root, path);
        var attempt = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var payload = Path.Combine(attempt, "payload");
        DeploymentPathSafety.Normalize(payload);
        if (Directory.Exists(attempt)) throw new IOException("Static package collision.");
        Directory.CreateDirectory(payload);
        trace.Measure("Direct static source copy", () => CopyDirectStaticAssets(MapInput(source, plan.EntryRelative), payload, ct),
            "No source mirror, dotnet or npm. One copy into the requested local package.");
        ValidateTechnologyPayload(TechnologyBuildStrategy.StaticCopy, payload, ct);
        File.WriteAllText(Path.Combine(payload, TechnologyPackageOnlyMarker), "Package-only static output; not deployed.");
        // A package-only local result must not be silently promoted to IIS.
        File.WriteAllText(Path.Combine(attempt, "gwd-package-receipt.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1, strategy = plan.Strategy.ToString(), state = "LOCAL_STATIC_PACKAGE_NOT_DEPLOYED",
            sourceVerification = "DIRECT_COPY", deploymentAuthorized = false
        }));
        _runner.Report("[PACKAGE] SUCCESS — direct static package (NOT DEPLOYED): " + payload);
        return payload;
    }

    private static void RequireStaticSourceCoverage(string root,CancellationToken ct)
    {
        var pending=new Queue<string>();pending.Enqueue(root);
        while(pending.TryDequeue(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            foreach(var child in Directory.EnumerateDirectories(directory))
            {
                var name=Path.GetFileName(child);
                if(name is ".git" or ".vs" or ".worktrees")continue;
                if((File.GetAttributes(child)&FileAttributes.ReparsePoint)!=0)throw new IOException("Static source contains a linked directory.");
                if(WorkspaceSynchronizer.IsExcludedDirectoryName(name))
                    throw new IOException("Static source contains a directory omitted by the standard source mirror. Select the actual website root or review the layout.");
                pending.Enqueue(child);
            }
        }
    }

    private static void RequireBrowserAsset(string file)
    {
        var name=Path.GetFileName(file);
        if(GenericSourceDiscovery.IsPhpEvidence(name)||name.StartsWith(".",StringComparison.Ordinal)||
            name.StartsWith("appsettings",StringComparison.OrdinalIgnoreCase)||name.Equals("secrets.json",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Non-browser or private configuration in static payload: "+name);
        if(name.Equals("web.config",StringComparison.OrdinalIgnoreCase))
        {
            if(new FileInfo(file).Length>1024*1024)throw new IOException("Static web.config is oversized.");
            using var reader=XmlReader.Create(file,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=1024*1024});
            var xml=XDocument.Load(reader);
            if(xml.Root?.Name!="configuration"||xml.Descendants().Any(x=>x.Name.LocalName is "aspNetCore" or "system.web" or "connectionStrings" or "handlers" or "modules"))
                throw new IOException("Static package contains server-runtime configuration; a reviewed hosting contract is required.");
            return;
        }
        if(!BrowserAssetExtensions.Contains(Path.GetExtension(name)))
            throw new IOException("Unrecognized static asset: "+name+". No file was silently published or discarded.");
    }

    private static void CopyStaticAssets(string source,string output,CancellationToken ct)
    {
        DeploymentPathSafety.RequirePlainTree(source);
        foreach(var file in Directory.EnumerateFiles(source,"*",SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if(IsStaticMetadata(Path.GetFileName(file)))continue;
            RequireBrowserAsset(file);
            var target=DeploymentPathSafety.RelativeFile(output,Path.GetRelativePath(source,file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file,target,overwrite:false);
            if(WorkspaceSynchronizer.Hash(file)!=WorkspaceSynchronizer.Hash(target))throw new IOException("Static asset copy verification failed.");
        }
    }

    public static void ValidateTechnologyPayload(TechnologyBuildStrategy strategy,string output,CancellationToken ct=default)
    {
        DeploymentPathSafety.RequirePlainTree(output);
        var files=Directory.EnumerateFiles(output,"*",SearchOption.AllDirectories).ToArray();
        if(files.Length==0)throw new IOException("Generated package is empty.");
        foreach(var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if(GenericSourceDiscovery.IsPhpEvidence(Path.GetFileName(file)))throw new IOException("PHP output is outside the package scope.");
            if(new[]{TechnologyPackageOnlyMarker,PackageIncompleteMarker,".deployment-success"}.Contains(Path.GetFileName(file),StringComparer.OrdinalIgnoreCase))
                throw new IOException("A generated package contains a reserved GWD state marker.");
        }
        if(strategy==TechnologyBuildStrategy.DotNetPublish)
        {
            _=PublishedWebApplication.Inspect(output);
            return;
        }
        if(strategy is TechnologyBuildStrategy.ClassicMsBuild or TechnologyBuildStrategy.ClassicWebSiteCompiler)
        {
            var config=Path.Combine(output,"web.config");
            if(!File.Exists(config)||new FileInfo(config).Length==0||new FileInfo(config).Length>2*1024*1024)
                throw new IOException("Classic publish has no valid bounded web.config.");
            using var reader=XmlReader.Create(config,new XmlReaderSettings{DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=2*1024*1024});
            var xml=XDocument.Load(reader);
            if(xml.Root?.Name!="configuration"||xml.Descendants().Any(x=>x.Name.LocalName=="aspNetCore"))
                throw new IOException("Classic package has incompatible ASP.NET Core hosting metadata.");
            var bin=Path.Combine(output,"bin");
            if(!Directory.Exists(bin)||!Directory.EnumerateFiles(bin,"*.dll",SearchOption.TopDirectoryOnly).Any(x=>new FileInfo(x).Length>0))
                throw new IOException("Classic publish does not contain compiled bin assemblies.");
            return;
        }
        if(strategy is not (TechnologyBuildStrategy.StaticCopy or TechnologyBuildStrategy.NpmBrowserBuild))
            throw new InvalidOperationException("Unknown package payload strategy.");
        if(!Directory.EnumerateFiles(output,"*",SearchOption.TopDirectoryOnly).Any(x=>IsBrowserEntry(x)&&new FileInfo(x).Length>0))
            throw new IOException("Browser package has no nonempty root HTML entry.");
        foreach(var file in files)RequireBrowserAsset(file);
    }

    private Dictionary<string,string> PackageInventory(string root,CancellationToken ct,bool allowIncompleteMarker=false)
    {
        DeploymentPathSafety.RequirePlainTree(root);
        var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var name=Path.GetRelativePath(root,file);
            if(allowIncompleteMarker&&(name==PackageIncompleteMarker||name==TechnologyPackageOnlyMarker))continue;
            if(!result.TryAdd(name.Replace('\\','/'),PackageFileProof(file)))throw new IOException("Duplicate package file identity.");
        }
        return result;
    }
}
