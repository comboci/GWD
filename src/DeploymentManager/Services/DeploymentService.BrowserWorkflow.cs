using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    public const string BrowserReleaseManifest="gwd-browser-release.json";
    private sealed record BrowserRelease(int SchemaVersion,string OperationId,string Strategy,string Entry,Dictionary<string,string> Files,string? IdentityKind=null);
    private sealed record BrowserActivation(string Attempt,string Stage,string Target,string Site,string Pool,int Port,string Host,string OperationId,string ManifestSha);
    private BrowserActivation? _browserActivation;
    private bool _browserLiveVerified;

    // Build-only paths remain available without IIS mutation. New static IIS
    // activation uses the existing locked STOP/backup/swap/rollback workflow.
    private async Task<string> PublishTechnologyWorkflowAsync(DeploymentProfile profile,SourceDiscoveryResult source,TechnologyPackagePlan plan,CancellationToken ct)
    {
        if(profile.BuildMode=="Fast Local Test")
        {
            _runner.Report("[LOCAL] Technology package validation only; IIS, databases and hosted files remain unchanged.");
            return await PrepareTechnologyPackageAsync(profile,ct);
        }
        if(plan.IsClassic)return await PublishClassicWorkflowAsync(profile,source,plan,ct);
        if(!plan.IsBrowser)throw new IOException("No supported technology activation strategy.");
        RequireBrowserProfile(profile);
        foreach(var root in new[]{source.Root,MapInput(source.Root,plan.EntryRelative)}.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var database=DatabaseContract.Detect(root,null);
            if(database.Mode is DatabaseContract.SqlServer or DatabaseContract.Local)
                throw new IOException("Browser-only IIS mode conflicts with detected database provisioning evidence.");
        }
        if(source.Evidence.TryGetValue("Migrations",out var migrations)&&migrations.Length>0)
            throw new IOException("Browser-only deployment cannot execute or ignore detected database migrations.");
        await ValidateIisPreflightAsync(profile,ct);
        if(_authorizedInitialTarget is not null)await RequireAuthorizedAbsentTargetAsync(profile,ct);
        else await RequireBrowserTargetAsync(profile,ct);
        _runner.Report("[BROWSER] Fast update uses a fresh full package; no hosted artifact reuse.");
        if (plan.Strategy == TechnologyBuildStrategy.StaticCopy && !Protection.StableWorkspaceSync)
        {
            if (Protection.GitVerification) await VerifyIncomingGitProvenanceAsync(profile, ct);
            if (Protection.SourceSnapshot)
            {
                profile = CreateSourceSnapshot(profile, ct);
                source = GenericSourceDiscovery.Inspect(profile.SourceFolder, null, ct);
                var captured = GetTechnologyPackagePlan(source);
                if (!captured.CanPrepare || captured.Strategy != plan.Strategy || captured.EntryRelative != plan.EntryRelative)
                    throw new IOException("Static entry changed while capturing the source snapshot.");
                plan = captured;
            }
            var inputs = Protection.ExtendedSourceVerification
                ? WorkspaceSynchronizer.Scan(source.Root, ct, _runner.Report, "Static source before staging") : null;
            var stagePath = PrepareDirectStaticStaging(profile, source, plan, ct);
            VerifyExtendedSourceInputs(source.Root, inputs, ct);
            return stagePath;
        }
        var payload=await PrepareTechnologyPackageAsync(profile,ct);
        ct.ThrowIfCancellationRequested();
        // Promotion is only from this invocation's package output, never from an
        // externally selected folder or a user-edited package-only marker.
        var packageBase=DeploymentPathSafety.Normalize(Path.Combine(profile.DeploymentRoot,"BuildPackages"));
        payload=DeploymentPathSafety.Normalize(payload);
        if(!DeploymentPathSafety.Contains(packageBase,payload)||!string.Equals(Path.GetFileName(payload),"payload",StringComparison.Ordinal)||
            !File.Exists(Path.Combine(payload,TechnologyPackageOnlyMarker))||File.Exists(Path.Combine(payload,PackageIncompleteMarker)))
            throw new IOException("Package promotion requires a complete current package-only artifact.");
        DeploymentPathSafety.RequirePlainTree(payload);
        var receiptFile=DeploymentPathSafety.RelativeFile(Path.GetDirectoryName(payload)!,"gwd-package-receipt.json");
        if(new FileInfo(receiptFile).Length>16*1024*1024)throw new IOException("Package receipt is oversized.");
        using var receipt=JsonDocument.Parse(File.ReadAllText(receiptFile),new JsonDocumentOptions{MaxDepth=12});
        var doc=receipt.RootElement;
        if(doc.GetProperty("schemaVersion").GetInt32()!=1||doc.GetProperty("strategy").GetString()!=plan.Strategy.ToString()||
            doc.GetProperty("state").GetString()!="PACKAGE_PREPARED_NOT_DEPLOYED"||doc.GetProperty("deploymentAuthorized").GetBoolean())
            throw new IOException("Package receipt identity mismatch.");
        var expected=doc.GetProperty("files").Deserialize<Dictionary<string,string>>()??throw new IOException("Missing package inventory.");
        var inventory=PackageInventory(payload,ct,allowIncompleteMarker:true);
        if(expected.Count!=inventory.Count||inventory.Any(x=>!expected.TryGetValue(x.Key,out var sha)||sha!=x.Value))
            throw new IOException("Package receipt inventory mismatch before promotion.");
        foreach(var relative in inventory.Keys)
        {
            var segments=relative.Split('/');
            if(segments.Any(x=>x.StartsWith(".",StringComparison.Ordinal)||
                new[]{"App_Data","App_Code","bin"}.Contains(x,StringComparer.OrdinalIgnoreCase)||
                ConventionalPersistentDirectories.Contains(x,StringComparer.OrdinalIgnoreCase))||
                new[]{"web.config",BrowserReleaseManifest,"gwd-release-integrity.json","gwd-frontend-release.json"}.Contains(segments[^1],StringComparer.OrdinalIgnoreCase))
                throw new IOException("Browser IIS promotion requires a plain immutable browser payload without custom server configuration or release markers.");
            RequireBrowserAsset(DeploymentPathSafety.RelativeFile(payload,relative));
        }
        var entry=SelectBrowserEntry(inventory.Keys);
        var stagingRoot=DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(profile.DeploymentRoot,"Staging"));
        foreach(var path in new[]{profile.HostingRoot,profile.SourceFolder,profile.WorkspaceRoot,profile.BackupRoot,profile.DeploymentRepositoryFolder}
            .Where(x=>!string.IsNullOrWhiteSpace(x)))DeploymentPathSafety.RequireSeparate(stagingRoot,path);
        Directory.CreateDirectory(stagingRoot);
        var stage=Path.Combine(stagingRoot,"browser-"+Guid.NewGuid().ToString("N"));
        if(Directory.Exists(stage))throw new IOException("Browser staging collision.");
        Directory.CreateDirectory(stage);
        File.WriteAllText(Path.Combine(stage,PackageIncompleteMarker),DateTimeOffset.UtcNow.ToString("O"));
        foreach(var (relative,sha) in inventory)
        {
            ct.ThrowIfCancellationRequested();
            var from=DeploymentPathSafety.RelativeFile(payload,relative);
            var to=DeploymentPathSafety.RelativeFile(stage,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from,to,overwrite:false);
            if(!MatchesPackageFile(to,sha))throw new IOException("Browser package copy hash mismatch.");
        }
        // Only a literal default-document config is generated. Existing custom
        // web.config, URL Rewrite / SSR and server modules need separate review.
        var config=Path.Combine(stage,"web.config");
        File.WriteAllText(config,BrowserWebConfig(entry),new UTF8Encoding(false));
        inventory.Add("web.config",PackageFileProof(config));
        var release=new BrowserRelease(1,RequirePublishOperationId(),plan.Strategy.ToString(),entry,inventory,"GwdOperation");
        var manifest=Path.Combine(stage,BrowserReleaseManifest);
        File.WriteAllText(manifest,JsonSerializer.Serialize(release,new JsonSerializerOptions{WriteIndented=true}),new UTF8Encoding(false));
        _=ReadBrowserRelease(stage,ct);
        _browserActivation=new(_iisAttempt!.Id,stage,DeploymentPathSafety.Normalize(profile.HostingRoot),profile.SiteName,profile.AppPoolName,
            profile.HttpPort,profile.HostHeader,release.OperationId,WorkspaceSynchronizer.Hash(manifest));
        _browserLiveVerified=false;
        _v345CreatedStage=stage;
        SealInitialStaging(stage,ct);
        _runner.Report("[BROWSER] Verified current-attempt staging prepared. Package-only receipt retained separately; no package marker removed.");
        return stage;
    }


    private string PrepareDirectStaticStaging(DeploymentProfile profile, SourceDiscoveryResult source, TechnologyPackagePlan plan, CancellationToken ct)
    {
        var root=DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(profile.DeploymentRoot,"Staging"));
        foreach(var path in new[]{profile.HostingRoot,profile.SourceFolder,profile.BackupRoot,profile.DeploymentRepositoryFolder,
            profile.DatabaseFilePath,profile.DatabaseCreationDirectory,profile.DataProtectionKeyRingPath}
            .Where(x=>!string.IsNullOrWhiteSpace(x)))DeploymentPathSafety.RequireSeparate(root,path);
        var stage=Path.Combine(root,DateTime.Now.ToString("yyyyMMdd-HHmmss")+"-"+Guid.NewGuid().ToString("N"));
        DeploymentPathSafety.Normalize(stage);
        if(Directory.Exists(stage))throw new IOException("Direct static staging collision.");
        Directory.CreateDirectory(stage);
        LastPerformanceSnapshot?.Measure("Direct static source copy",
            ()=>CopyDirectStaticAssets(MapInput(source.Root,plan.EntryRelative),stage,ct),
            "No dotnet, npm, source mirror or intermediate package.");
        // Keep the existing browser release ABI: its per-file manifest protects
        // the immutable browser target. No Git or source-tree fingerprint needed.
        ValidateTechnologyPayload(TechnologyBuildStrategy.StaticCopy,stage,ct);
        var inventory=PackageInventory(stage,ct);
        var entry=SelectBrowserEntry(inventory.Keys);
        var config=Path.Combine(stage,"web.config");
        File.WriteAllText(config,BrowserWebConfig(entry),new UTF8Encoding(false));
        inventory.Add("web.config",PackageFileProof(config));
        var release=new BrowserRelease(1,RequirePublishOperationId(),plan.Strategy.ToString(),entry,inventory,"GwdOperation");
        var manifest=Path.Combine(stage,BrowserReleaseManifest);
        File.WriteAllText(manifest,JsonSerializer.Serialize(release,new JsonSerializerOptions{WriteIndented=true}),new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(stage,PackageIncompleteMarker),DateTimeOffset.UtcNow.ToString("O"));
        _=ReadBrowserRelease(stage,ct);
        _browserActivation=new(_iisAttempt!.Id,stage,DeploymentPathSafety.Normalize(profile.HostingRoot),profile.SiteName,profile.AppPoolName,
            profile.HttpPort,profile.HostHeader,release.OperationId,WorkspaceSynchronizer.Hash(manifest));
        _browserLiveVerified=false;
        _v345CreatedStage=stage;
        SealInitialStaging(stage,ct);
        _runner.Report("[BROWSER] Direct static staging prepared. No source mirror or package promotion.");
        return stage;
    }

    public static string SelectBrowserEntry(IEnumerable<string> files)
    {
        var rootHtml=files.Where(x=>!x.Contains('/')&&!x.Contains('\\')&&IsBrowserEntry(x)).ToArray();
        foreach(var name in new[]{"index.html","index.htm","default.htm","default.html"})
        {
            var matches=rootHtml.Where(x=>string.Equals(x,name,StringComparison.OrdinalIgnoreCase)).ToArray();
            if(matches.Length==1)return RequireEntryName(matches[0]);
            if(matches.Length>1)throw new IOException("Ambiguous browser entry identity.");
        }
        if(rootHtml.Length!=1)throw new IOException("No unique default browser document; choose the application root with a single HTML entry.");
        return RequireEntryName(rootHtml[0]);
    }

    private static string RequireEntryName(string entry)
    {
        if(!Regex.IsMatch(entry,@"\A[A-Za-z0-9][A-Za-z0-9._ -]{0,180}\.html?\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
            throw new IOException("Browser entry requires a safe literal HTML filename.");
        return entry;
    }
    private static string BrowserWebConfig(string entry)
    {
        RequireEntryName(entry);
        return new XElement("configuration",new XElement("system.webServer",
            new XElement("defaultDocument",new XAttribute("enabled","true"),new XElement("files",new XElement("clear"),new XElement("add",new XAttribute("value",entry)))),
            new XElement("directoryBrowse",new XAttribute("enabled","false")))).ToString(SaveOptions.DisableFormatting);
    }

    private void RequireBrowserProfile(DeploymentProfile profile)
    {
        if(profile.TargetMode!="Local Server"||!string.Equals(profile.DeploymentLayout,"Single Folder",StringComparison.OrdinalIgnoreCase)||
            profile.UseDefaultIisWebsite||profile.DatabaseMode!=DatabaseContract.None||
            ExtendedReleaseEnabled&&(string.Equals(profile.ApiVersionContractMode,"Strict",StringComparison.OrdinalIgnoreCase)||string.Equals(profile.UiVersionContractMode,"Strict",StringComparison.OrdinalIgnoreCase))||
            !string.IsNullOrWhiteSpace(profile.DataProtectionKeyRingPath)||profile.DataProtectionRequiresUserProfile||
            (profile.PreserveProductionDirectories??[]).Any(x=>!string.IsNullOrWhiteSpace(x))||
            (profile.PreserveProductionFiles??[]).Any(x=>!string.IsNullOrWhiteSpace(x)&&
                !new[]{"appsettings.json","appsettings.Production.json"}.Contains(x,StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Browser deployment requires dedicated local Single Folder site, No Database, Compatible identity mode and no server/persistent-data settings.");
    }

    public async Task RequireBrowserPoolAsync(DeploymentProfile profile,CancellationToken ct=default)
    {
        if(profile.TargetMode!="Local Server"||!new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost))
            throw new IOException("Browser IIS runtime inspection requires a local target.");
        var iis=Iis();
        _=await iis.ValidateAsync(profile.SiteName,profile.AppPoolName,ct);
        await iis.RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,ct);
        var runtime=await iis.CheckedAsync($"list apppool /name:\"{profile.AppPoolName}\" /text:managedRuntimeVersion",ct);
        var pipeline=await iis.CheckedAsync($"list apppool /name:\"{profile.AppPoolName}\" /text:managedPipelineMode",ct);
        if(!string.IsNullOrWhiteSpace(runtime.Output)||!pipeline.Output.Trim().Equals("Integrated",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Browser IIS target must use No Managed Code and Integrated pipeline. Existing pool configuration is not changed automatically.");
        var features=await CheckBrowserIisFeaturesAsync(ct);
        if(!features.Installed)throw new IOException(features.Detail);
    }

    internal async Task<PrerequisiteState> CheckBrowserIisFeaturesAsync(CancellationToken ct=default)
    {
        try
        {
            foreach(var feature in new[]{"IIS-StaticContent","IIS-DefaultDocument"})
            {
                var result=await _runner.RunAsync("dism.exe","/Online /Get-FeatureInfo /FeatureName:"+feature+" /English",ct:ct,timeout:TimeSpan.FromSeconds(60));
                if(result.ExitCode!=0||!result.Output.Contains("State : Enabled",StringComparison.OrdinalIgnoreCase))
                    return new(false,"Required IIS feature not verified: "+feature+". Enable it using the IIS setup page.");
            }
            return new(true,"IIS Static Content and Default Document enabled.");
        }
        catch(Exception ex) when(ex is not OperationCanceledException)
        {return new(false,"IIS browser feature check unavailable: "+SecretRedactor.Redact(ex.Message));}
    }

    internal async Task<PrerequisiteState> CheckClassicBuildToolchainAsync(TechnologyBuildStrategy strategy,string source,CancellationToken ct=default)
    {
        try
        {
            if(strategy==TechnologyBuildStrategy.ClassicMsBuild)
            {
                var tool=await FindClassicMsBuildAsync(source,source,ct);
                return new(true,"Visual Studio MSBuild and Web Application targets detected; exact targeting pack is validated during restore/build. "+tool);
            }
            if(strategy==TechnologyBuildStrategy.ClassicWebSiteCompiler)
            {
                var compiler=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"Microsoft.NET","Framework64","v4.0.30319","aspnet_compiler.exe");
                return File.Exists(compiler)?new(true,"ASP.NET Framework v4 x64 compiler detected."):new(false,"ASP.NET Framework v4 x64 compiler missing.");
            }
            return new(false,"Unsupported classic build toolchain.");
        }
        catch(Exception ex) when(ex is not OperationCanceledException)
        {return new(false,SecretRedactor.Redact(ex.Message));}
    }

    internal async Task<PrerequisiteState> CheckBrowserNodeToolchainAsync(string source,CancellationToken ct=default)
    {
        try
        {
            var node=FindPackageTool("node.exe",source,source,Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"nodejs","node.exe"));
            var npm=Path.Combine(Path.GetDirectoryName(node)!,"node_modules","npm","bin","npm-cli.js");
            if(!File.Exists(npm))return new(false,"npm CLI missing beside installed Node.js.");
            var n=await _runner.RunCheckedAsync(node,"--version",ct:ct,timeout:TimeSpan.FromSeconds(30));
            var m=await _runner.RunCheckedAsync(node,$"\"{npm}\" --version",ct:ct,timeout:TimeSpan.FromSeconds(30));
            return new(true,"Node "+n.Output.Trim()+" / npm "+m.Output.Trim()+" detected.");
        }
        catch(Exception ex) when(ex is not OperationCanceledException)
        {return new(false,SecretRedactor.Redact(ex.Message));}
    }

    private async Task RequireBrowserTargetAsync(DeploymentProfile profile,CancellationToken ct)
    {
        RequireBrowserProfile(profile);
        if(_iisAttempt is not {IsDisposed:false,Resolved:false}||_iisAttempt.RequiresFullRedeploy)
            throw new IOException("Browser IIS requires an active exclusive ordinary attempt; interrupted full recovery remains blocked.");
        await RequireBrowserPoolAsync(profile,ct);
        await RequireExclusivePhysicalTargetAsync(profile,ct);
        var target=DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        if(!Directory.Exists(target))throw new IOException("Prepare the exclusive IIS site physical folder first.");
        DeploymentPathSafety.RequirePlainTree(target);
        if(!Directory.EnumerateFileSystemEntries(target).Any())
        {
            var states=await Iis().ValidateAsync(profile.SiteName,profile.AppPoolName,ct);
            if(states.Site!="Stopped"||states.Pool!="Stopped")throw new IOException("First browser installation requires an empty, already stopped dedicated site and pool.");
        }
        else
        {
            if(!File.Exists(Path.Combine(target,".deployment-success"))||HasIncompletePayload(target))
                throw new IOException("Existing browser target has no completed GWD release; no unrelated website will be replaced.");
            _=ReadBrowserRelease(target,ct);
        }
    }

    private BrowserRelease ReadBrowserRelease(string root,CancellationToken ct)
    {
        DeploymentPathSafety.RequirePlainTree(root);
        if(Directory.EnumerateDirectories(root,"*",SearchOption.AllDirectories).Any(x=>
            ConventionalPersistentDirectories.Contains(Path.GetFileName(x),StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Browser target contains potentially persistent data; migration/recovery review required.");
        var path=DeploymentPathSafety.RelativeFile(root,BrowserReleaseManifest);
        if(!File.Exists(path)||new FileInfo(path).Length is <1 or >16*1024*1024)throw new IOException("Browser release manifest missing or oversized.");
        using var document = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { MaxDepth = 12 });
        var release = document.RootElement.Deserialize<BrowserRelease>() ?? throw new IOException("Invalid browser receipt.");
        release = release with { OperationId = ReadOperationId(document.RootElement, pascalCase: true) };
        if(release.SchemaVersion!=1||
            release.Strategy is not ("StaticCopy" or "NpmBrowserBuild")||release.Files is null||release.Files.Count==0)
            throw new IOException("Unsupported browser release contract.");
        RequireEntryName(release.Entry);
        var actual=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative=Path.GetRelativePath(root,file).Replace('\\','/');
            if(relative is BrowserReleaseManifest or ".deployment-incomplete" or ".deployment-success")continue;
            if(relative!="web.config")
            {
                if(relative.Split('/').Any(x=>x.StartsWith(".",StringComparison.Ordinal)||
                    new[]{"App_Data","App_Code","bin","web.config"}.Contains(x,StringComparer.OrdinalIgnoreCase)))
                    throw new IOException("Unexpected browser release path.");
                RequireBrowserAsset(file);
            }
            if (!release.Files.TryGetValue(relative, out var expected) || !MatchesPackageFile(file, expected))
                throw new IOException("Browser file differs from its declared inventory.");
            actual.Add(relative,expected);
        }
        if(actual.Count!=release.Files.Count||actual.Any(x=>!release.Files.TryGetValue(x.Key,out var hash)||hash!=x.Value)||
            !actual.ContainsKey(release.Entry)||!actual.ContainsKey("web.config")||
            File.ReadAllText(Path.Combine(root,"web.config"))!=BrowserWebConfig(release.Entry)||
            new FileInfo(Path.Combine(root,release.Entry)).Length is <1 or >16*1024*1024)
            throw new IOException("Browser release inventory, entry document or generated IIS configuration differs.");
        return release;
    }

    private void RequireCurrentBrowserRelease(DeploymentProfile profile,string folder,bool staging,CancellationToken ct)
    {
        RequireBrowserProfile(profile);
        if(_browserActivation is not { } proof||_iisAttempt is not {IsDisposed:false,Resolved:false}||proof.Attempt!=_iisAttempt.Id||
            !PathsEqual(folder,staging?proof.Stage:proof.Target)||!PathsEqual(profile.HostingRoot,proof.Target)||
            profile.SiteName!=proof.Site||profile.AppPoolName!=proof.Pool||profile.HttpPort!=proof.Port||profile.HostHeader!=proof.Host)
            throw new IOException("Browser release is not owned by the current locked deployment attempt.");
        if(ReadBrowserRelease(folder,ct).OperationId!=proof.OperationId||
            WorkspaceSynchronizer.Hash(Path.Combine(folder,BrowserReleaseManifest))!=proof.ManifestSha)
            throw new IOException("Browser release differs from current verified package.");
    }

    private async Task<HealthCheckResult> VerifyBrowserHttpAsync(DeploymentProfile profile,string folder,BrowserRelease release,CancellationToken ct)
    {
        if (!FullSha256Enabled) return await VerifySpecializedIdentityAsync(profile, BrowserReleaseManifest, release.OperationId, ct);
        var url=new UriBuilder("http",IisEndpoint.LocalHost(profile),profile.HttpPort,"/").Uri;
        try
        {
            // Connect to local IIS, not DNS for the configured Host Header.
            using var client=IisEndpoint.LocalClient(profile, TimeSpan.FromSeconds(12));
            async Task<bool> Matches(string relative,string localFile,string sha)
            {
                using var request=new HttpRequestMessage(HttpMethod.Get,new Uri(url,relative));
                if(!string.IsNullOrWhiteSpace(profile.HostHeader))request.Headers.Host=profile.HostHeader;
                request.Headers.TryAddWithoutValidation("Cache-Control","no-cache");
                using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct);
                if(response.StatusCode!=HttpStatusCode.OK)return false;
                var length=new FileInfo(localFile).Length;
                if(length>16*1024*1024)return false;
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(12));
                using var stream=await response.Content.ReadAsStreamAsync(timeout.Token);
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer=new byte[32768];long count=0;
                while(true)
                {
                    int n=await stream.ReadAsync(buffer.AsMemory(),timeout.Token);
                    if(n==0)break;
                    count+=n;if(count>length)return false;
                    hash.AppendData(buffer.AsSpan(0,n));
                }
                return count==length&&Convert.ToHexString(hash.GetHashAndReset())==sha;
            }
            var marker=Path.Combine(folder,BrowserReleaseManifest);
            var entry=Path.Combine(folder,release.Entry);
            if(!await Matches(BrowserReleaseManifest,marker,WorkspaceSynchronizer.Hash(marker))||
                !await Matches("",entry,release.Files[release.Entry]))
                return new(false,"Live IIS browser release marker or default document SHA-256 differs.","BROWSER_HTTP_RELEASE_MISMATCH",null,url.ToString());
            return new(true,"Live IIS browser release marker and default-document bytes verified.","BROWSER_RELEASE_VERIFIED",200,url.ToString());
        }
        catch(Exception ex) when(ex is not OperationCanceledException||!ct.IsCancellationRequested)
        {return new(false,SecretRedactor.Redact(ex.Message),"BROWSER_HTTP_RELEASE_FAILURE",null,url.ToString());}
    }
}
