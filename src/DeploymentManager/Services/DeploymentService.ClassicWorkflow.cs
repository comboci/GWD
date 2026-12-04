using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    public const string ClassicReleaseManifest="gwd-classic-release.json";
    private sealed record ClassicRelease(int SchemaVersion,string OperationId,string Strategy,string HealthPath,string DatabaseBinding,Dictionary<string,string> Files,string? IdentityKind=null);
    private sealed record ClassicActivation(string Attempt,string Stage,string Target,string Site,string Pool,int Port,string Host,string OperationId,string ManifestSha,string DatabaseBinding,string HealthPath);
    private ClassicActivation? _classicActivation;
    private bool _classicLiveVerified;

    public static string ValidateClassicHealthPath(string path)
    {
        // Explicit application route, not a generated static probe or optional
        // root fallback. Restrict to literal paths without query/fragment/escape.
        if(string.IsNullOrWhiteSpace(path)||path.Length>240||
            !Regex.IsMatch(path,@"\A/[A-Za-z0-9][A-Za-z0-9._/-]*\z",RegexOptions.CultureInvariant)||
            path.Split('/').Skip(1).Any(x=>x is "" or "." or ".."||x.StartsWith(".",StringComparison.Ordinal)||
                new[]{"bin","App_Data","App_Code"}.Contains(x,StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Set an explicit application-owned health route, e.g. /Default.aspx or /health, in IIS settings.");
        var extension=Path.GetExtension(path);
        if(extension.Length>0&&!new[]{".aspx",".ashx",".asmx"}.Contains(extension,StringComparer.OrdinalIgnoreCase))
            throw new IOException("Classic health path must be a dynamic application route, not a static asset.");
        return path;
    }

    private static string ClassicDatabaseBinding(DeploymentProfile p)
        =>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]{
            p.DatabaseMode,p.DatabaseProvider,p.ConnectionStringName,p.SqlInstance,p.DatabaseName,p.DatabaseFilePath,
            p.ExternalConnectionTarget,p.UseWindowsAuthentication?"Windows":"Other"}))));

    private void RequireClassicProfile(DeploymentProfile profile)
    {
        DatabaseContract.RequireSelection(profile);
        IisHostingContract.ValidateNewIdentity(profile.SiteName,profile.AppPoolName,profile.HttpPort,profile.HostHeader);
        _=ValidateClassicHealthPath(profile.HealthPath);
        if(profile.TargetMode!="Local Server"||!new EnvironmentService(new CommandRunner()).IsLocalTarget(profile.TargetHost)||
            profile.DeploymentLayout!="Single Folder"||profile.UseDefaultIisWebsite||
            ExtendedReleaseEnabled&&(!string.Equals(profile.ApiVersionContractMode,"Compatible",StringComparison.OrdinalIgnoreCase)||
            !string.Equals(profile.UiVersionContractMode,"Compatible",StringComparison.OrdinalIgnoreCase))||
            !string.IsNullOrWhiteSpace(profile.DataProtectionKeyRingPath)||profile.DataProtectionRequiresUserProfile||
            (profile.PreserveProductionDirectories??[]).Any(x=>!string.IsNullOrWhiteSpace(x))||
            (profile.PreserveProductionFiles??[]).Any(x=>!string.IsNullOrWhiteSpace(x)&&
                !new[]{"appsettings.json","appsettings.Production.json"}.Contains(x,StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Classic deployment requires dedicated local Single Folder site, Compatible version modes and external mutable data; custom configuration preservation is not qualified.");
        if(DatabaseContract.NeedsSql(profile)&&(!profile.UseWindowsAuthentication||
            SqlServerService.LocalSaRecoveryInstance(profile.SqlInstance) is null||string.IsNullOrWhiteSpace(profile.ConnectionStringName)))
            throw new IOException("Classic SQL requires existing local SQL Server, named connection and Windows Authentication; runtime pool identity must be provisioned independently.");
        if(profile.DatabaseMode==DatabaseContract.Local)
        {
            var file=DatabaseContract.RequireExistingLocalFile(profile);
            DeploymentPathSafety.RequireSeparate(Path.GetDirectoryName(file)!,Path.Combine(profile.DeploymentRoot,"Staging"));
            DeploymentPathSafety.RequireSeparate(Path.GetDirectoryName(file)!,Path.Combine(profile.DeploymentRoot,"BuildPackages"));
        }
    }

    internal async Task<PrerequisiteState> CheckClassicRuntimeFeaturesAsync(CancellationToken ct=default)
    {
        try{return await CheckInitialRuntimeFeaturesAsync(IisHostingContract.For(TechnologyBuildStrategy.ClassicMsBuild),ct);}
        catch(Exception ex) when(ex is not OperationCanceledException)
        {return new(false,SecretRedactor.Redact(ex.Message));}
    }

    public async Task RequireClassicPoolAsync(DeploymentProfile profile,CancellationToken ct=default)
    {
        if(profile.TargetMode!="Local Server"||!new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost))
            throw new IOException("Classic IIS pool inspection requires a local target.");
        var iis=Iis();
        _=await iis.ValidateAsync(profile.SiteName,profile.AppPoolName,ct);
        await iis.RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,ct);
        async Task<string> Property(string name)
            =>(await iis.CheckedAsync($"list apppool /name:\"{profile.AppPoolName}\" /text:{name}",ct)).Output.Trim();
        if(!string.Equals(await Property("managedRuntimeVersion"),"v4.0",StringComparison.OrdinalIgnoreCase)||
            !string.Equals(await Property("managedPipelineMode"),"Integrated",StringComparison.OrdinalIgnoreCase)||
            !string.Equals(await Property("enable32BitAppOnWin64"),"false",StringComparison.OrdinalIgnoreCase)||
            !string.Equals(await Property("processModel.identityType"),"ApplicationPoolIdentity",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Classic target requires CLR v4.0, Integrated, x64, ApplicationPoolIdentity. Existing pool is not converted.");
        var features=await CheckClassicRuntimeFeaturesAsync(ct);
        if(!features.Installed)throw new IOException(features.Detail);
    }

    // Only read-only checks: the generic SQL preparation can create DBs, grant
    // db_owner, or change runtime credentials; none of those is permitted here.
    internal async Task<DatabaseLifecycle.Placement> RequireClassicDatabaseAsync(DeploymentProfile profile,CancellationToken ct=default,string? publishedFolder=null)
    {
        DatabaseContract.RequireSelection(profile);
        if(profile.BuildMode=="Fast Local Test"||profile.DatabaseMode==DatabaseContract.None)
            return new(false,"Classic database provisioning not applicable.");
        if(profile.DatabaseMode==DatabaseContract.External || profile.DatabaseProvider=="Access")
            return new(true,await DatabaseProviderProbe.VerifyAsync(profile,publishedFolder,ct,verifyPublished:publishedFolder is not null));
        if(profile.DatabaseMode==DatabaseContract.Local)
        {
            var file=DatabaseContract.RequireExistingLocalFile(profile);
            DeploymentPathSafety.RequireSeparate(Path.GetDirectoryName(file)!,Path.Combine(profile.DeploymentRoot,"Staging"));
            DeploymentPathSafety.RequireSeparate(Path.GetDirectoryName(file)!,Path.Combine(profile.DeploymentRoot,"BuildPackages"));
            await Task.Run(()=>SqliteSnapshotIntegrity.OpenExistingReadOnly(file),ct);
            return new(true,"Existing SQLite database opened read-only.");
        }
        if(!DatabaseContract.NeedsSql(profile)||!profile.UseWindowsAuthentication||
            SqlServerService.LocalSaRecoveryInstance(profile.SqlInstance) is null||string.IsNullOrWhiteSpace(profile.ConnectionStringName))
            throw new IOException("Classic SQL supports an existing local database with named Windows-authenticated connection only.");
        // Use the ordinary verified administrative connection for read-only
        // inventory. Never place its credentials in the classic application.
        if(!(await _sql.InspectDatabasePlacementAsync(profile,ct)).Exists)
            throw new IOException("Classic database must already exist; GWD will not create or migrate it.");
        await using var connection=await _sql.Connections.OpenAsync(profile,profile.DatabaseName,ct);
        if(!_sql.Connections.State(profile).Integrated)
            throw new IOException("Classic SQL metadata inspection requires verified Windows Authentication, not fallback SQL credentials.");
        await using var query=connection.CreateCommand();
        query.CommandText="""
SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ComputerNamePhysicalNetBIOS')),DB_NAME(),
       CASE WHEN EXISTS(
          SELECT 1 FROM sys.server_principals s JOIN sys.database_principals d ON s.sid=d.sid
          WHERE s.name=@pool AND s.type='U' AND s.is_disabled=0 AND d.type='U'
       ) THEN 1 ELSE 0 END;
""";
        query.Parameters.AddWithValue("@pool","IIS APPPOOL\\"+profile.AppPoolName);
        await using var reader=await query.ExecuteReaderAsync(ct);
        if(!await reader.ReadAsync(ct)||reader.IsDBNull(0)||reader.IsDBNull(1)||
            !string.Equals(reader.GetString(0),Environment.MachineName,StringComparison.OrdinalIgnoreCase)||
            !string.Equals(reader.GetString(1),profile.DatabaseName,StringComparison.OrdinalIgnoreCase)||reader.GetInt32(2)!=1)
            throw new IOException("Existing SQL database and mapped local application-pool Windows principal could not be verified. No login or permission was changed.");
        return new(true,"Existing local SQL database and application-pool principal checked; permissions/schema and database contents are not modified by GWD.");
    }

    private async Task RequireClassicTargetAsync(DeploymentProfile profile,CancellationToken ct)
    {
        RequireClassicProfile(profile);
        if(_iisAttempt is not {IsDisposed:false,Resolved:false}||_iisAttempt.RequiresFullRedeploy)
            throw new IOException("Classic activation requires current ordinary exclusive attempt; interrupted full recovery is not qualified.");
        await RequireClassicPoolAsync(profile,ct);
        await RequireExclusivePhysicalTargetAsync(profile,ct);
        var target=DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        if(!Directory.Exists(target))throw new IOException("Prepare dedicated classic site folder first.");
        DeploymentPathSafety.RequirePlainTree(target);
        if(!Directory.EnumerateFileSystemEntries(target).Any())
        {
            if(await Iis().ValidateAsync(profile.SiteName,profile.AppPoolName,ct)!=("Stopped","Stopped"))
                throw new IOException("Empty classic target must be stopped before first installation.");
        }
        else
        {
            if(!File.Exists(Path.Combine(target,".deployment-success"))||HasIncompletePayload(target))
                throw new IOException("Existing classic target lacks a completed verified GWD release; do not overwrite unrelated applications.");
            var prior=ReadClassicRelease(target,ct);
            if(prior.DatabaseBinding!=ClassicDatabaseBinding(profile))
                throw new IOException("Classic database identity change requires separate migration and recovery review.");
            if(prior.HealthPath!=profile.HealthPath)
                throw new IOException("Changing an established classic health route requires explicit recovery review; rollback must verify the previous route.");
        }
    }

    private async Task<string> PublishClassicWorkflowAsync(DeploymentProfile profile,SourceDiscoveryResult source,TechnologyPackagePlan plan,CancellationToken ct)
    {
        RequireClassicProfile(profile);
        if(source.Evidence.TryGetValue("Migrations",out var migrations)&&migrations.Length>0)
            throw new IOException("Classic source has migration evidence. Coordinated database migration/rollback is not yet qualified.");
        await ValidateIisPreflightAsync(profile,ct);
        if(_authorizedInitialTarget is not null)await RequireAuthorizedAbsentTargetAsync(profile,ct);
        else await RequireClassicTargetAsync(profile,ct);
        await RequireClassicDatabaseAsync(profile,ct);
        var payload=await PrepareTechnologyPackageAsync(profile,ct);
        ct.ThrowIfCancellationRequested();
        var packageBase=DeploymentPathSafety.Normalize(Path.Combine(profile.DeploymentRoot,"BuildPackages"));
        payload=DeploymentPathSafety.Normalize(payload);
        if(!DeploymentPathSafety.Contains(packageBase,payload)||Path.GetFileName(payload)!="payload"||
            !File.Exists(Path.Combine(payload,TechnologyPackageOnlyMarker))||File.Exists(Path.Combine(payload,PackageIncompleteMarker)))
            throw new IOException("Classic promotion requires complete current package-only output.");
        DeploymentPathSafety.RequirePlainTree(payload);
        var receiptFile=DeploymentPathSafety.RelativeFile(Path.GetDirectoryName(payload)!,"gwd-package-receipt.json");
        if(new FileInfo(receiptFile).Length>16*1024*1024)throw new IOException("Classic package receipt oversized.");
        using var receipt=JsonDocument.Parse(File.ReadAllText(receiptFile),new JsonDocumentOptions{MaxDepth=12});
        var doc=receipt.RootElement;
        if(doc.GetProperty("schemaVersion").GetInt32()!=1||doc.GetProperty("strategy").GetString()!=plan.Strategy.ToString()||
            doc.GetProperty("state").GetString()!="PACKAGE_PREPARED_NOT_DEPLOYED"||doc.GetProperty("deploymentAuthorized").GetBoolean())
            throw new IOException("Classic package receipt identity mismatch.");
        var expected=doc.GetProperty("files").Deserialize<Dictionary<string,string>>()??throw new IOException("Missing classic package inventory.");
        var inventory=PackageInventory(payload,ct,allowIncompleteMarker:true);
        if(expected.Count!=inventory.Count||inventory.Any(x=>!expected.TryGetValue(x.Key,out var sha)||sha!=x.Value))
            throw new IOException("Classic package receipt inventory mismatch.");
        RequireClassicImmutableTree(payload,ct,packageOnly:true);
        var stagingRoot=DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(profile.DeploymentRoot,"Staging"));
        foreach(var path in new[]{profile.HostingRoot,profile.SourceFolder,profile.WorkspaceRoot,profile.BackupRoot,profile.DeploymentRepositoryFolder}
            .Where(x=>!string.IsNullOrWhiteSpace(x)))DeploymentPathSafety.RequireSeparate(stagingRoot,path);
        Directory.CreateDirectory(stagingRoot);
        var stage=Path.Combine(stagingRoot,"classic-"+Guid.NewGuid().ToString("N"));
        if(Directory.Exists(stage))throw new IOException("Classic staging collision.");
        Directory.CreateDirectory(stage);
        TrackTemporaryPublishFolder(stage);
        File.WriteAllText(Path.Combine(stage,PackageIncompleteMarker),DateTimeOffset.UtcNow.ToString("O"));
        foreach(var (relative,sha) in inventory)
        {
            ct.ThrowIfCancellationRequested();
            var from=DeploymentPathSafety.RelativeFile(payload,relative);
            var to=DeploymentPathSafety.RelativeFile(stage,relative);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from,to,overwrite:false);
            if(!MatchesPackageFile(to,sha))throw new IOException("Classic staging copy differs from package.");
        }
        // Explicit named XML connection binding before any IIS mutation.
        var config=Path.Combine(stage,"web.config");
        var bound=ClassicDatabaseConfiguration.Bind(config,profile);
        File.WriteAllText(config,bound,new UTF8Encoding(false));
        inventory["web.config"]=PackageFileProof(config);
        var health=ValidateClassicHealthPath(profile.HealthPath);
        ValidateClassicHealthAsset(health,inventory.Keys);
        var release=new ClassicRelease(1,RequirePublishOperationId(),plan.Strategy.ToString(),health,ClassicDatabaseBinding(profile),inventory,"GwdOperation");
        var manifest=Path.Combine(stage,ClassicReleaseManifest);
        File.WriteAllText(manifest,JsonSerializer.Serialize(release,new JsonSerializerOptions{WriteIndented=true}),new UTF8Encoding(false));
        _=ReadClassicRelease(stage,ct);
        _classicActivation=new(_iisAttempt!.Id,stage,DeploymentPathSafety.Normalize(profile.HostingRoot),profile.SiteName,profile.AppPoolName,
            profile.HttpPort,profile.HostHeader,release.OperationId,WorkspaceSynchronizer.Hash(manifest),release.DatabaseBinding,health);
        _classicLiveVerified=false;
        _v345CreatedStage=stage;
        SealInitialStaging(stage,ct);
        _runner.Report("[CLASSIC] Verified current-attempt staging; database settings bound in web.config without changing source or database. Fast update uses fresh full package.");
        return stage;
    }

    private static void ValidateClassicHealthAsset(string health,IEnumerable<string> files)
    {
        var relative=health.TrimStart('/');
        if(files.Any(x=>string.Equals(x,relative,StringComparison.OrdinalIgnoreCase))&&
            !new[]{".aspx",".ashx",".asmx"}.Contains(Path.GetExtension(relative),StringComparer.OrdinalIgnoreCase))
            throw new IOException("Classic health route resolves to a static file rather than an application endpoint.");
    }

    private static void RequireClassicImmutableTree(string root,CancellationToken ct,bool packageOnly=false)
    {
        DeploymentPathSafety.RequirePlainTree(root);
        foreach(var directory in Directory.EnumerateDirectories(root,"*",SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if(ConventionalPersistentDirectories.Contains(Path.GetFileName(directory),StringComparer.OrdinalIgnoreCase))
                throw new IOException("Classic payload has potential mutable data; use reviewed external storage.");
        }
        foreach(var file in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative=Path.GetRelativePath(root,file).Replace('\\','/');
            if(packageOnly&&relative==TechnologyPackageOnlyMarker)continue;
            if(!packageOnly&&relative is ClassicReleaseManifest or ".deployment-incomplete" or ".deployment-success")continue;
            var name=Path.GetFileName(file);
            if(GenericSourceDiscovery.IsPhpEvidence(name)||name.StartsWith(".",StringComparison.Ordinal)||
                new[]{ClassicReleaseManifest,BrowserReleaseManifest,TechnologyPackageOnlyMarker,"gwd-release-integrity.json","gwd-frontend-release.json",
                    "appsettings.json","appsettings.Production.json"}.Contains(name,StringComparer.OrdinalIgnoreCase)||
                new[]{".mdb",".accdb",".db",".sqlite",".sqlite3",".db3",".mdf",".ldf",".bak",".sql"}.Contains(Path.GetExtension(file),StringComparer.OrdinalIgnoreCase)||
                (name.Equals("web.config",StringComparison.OrdinalIgnoreCase)&&relative!="web.config"))
                throw new IOException("Classic immutable deployment rejects embedded database, nested web.config, mutable/private settings or foreign release markers.");
        }
    }

    private ClassicRelease ReadClassicRelease(string root,CancellationToken ct)
    {
        RequireClassicImmutableTree(root,ct);
        var manifest=DeploymentPathSafety.RelativeFile(root,ClassicReleaseManifest);
        if(!File.Exists(manifest)||new FileInfo(manifest).Length is <1 or >16*1024*1024)
            throw new IOException("Classic release manifest missing or oversized.");
        using var document = JsonDocument.Parse(File.ReadAllText(manifest), new JsonDocumentOptions { MaxDepth = 12 });
        var release = document.RootElement.Deserialize<ClassicRelease>() ?? throw new IOException("Invalid classic receipt.");
        release = release with { OperationId = ReadOperationId(document.RootElement, pascalCase: true) };
        if(release.SchemaVersion!=1||
            release.Strategy is not ("ClassicMsBuild" or "ClassicWebSiteCompiler")||
            !Regex.IsMatch(release.DatabaseBinding??"", @"\A[0-9A-F]{64}\z")||release.Files is null||release.Files.Count==0)
            throw new IOException("Unsupported classic release contract.");
        _=ValidateClassicHealthPath(release.HealthPath);
        ValidateClassicHealthAsset(release.HealthPath,release.Files.Keys);
        var actual=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var file in Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative=Path.GetRelativePath(root,file).Replace('\\','/');
            if(relative is ClassicReleaseManifest or ".deployment-incomplete" or ".deployment-success")continue;
            if (!release.Files.TryGetValue(relative, out var expected) || !MatchesPackageFile(file, expected))
                throw new IOException("Classic file differs from its declared inventory.");
            actual.Add(relative,expected);
        }
        if(actual.Count!=release.Files.Count||actual.Any(x=>!release.Files.TryGetValue(x.Key,out var hash)||hash!=x.Value)||
            !actual.ContainsKey("web.config")||!actual.Keys.Any(x=>x.StartsWith("bin/",StringComparison.OrdinalIgnoreCase)&&x.EndsWith(".dll",StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Classic activated payload differs from release inventory.");
        return release;
    }

    private void RequireCurrentClassicRelease(DeploymentProfile profile,string folder,bool staging,CancellationToken ct)
    {
        RequireClassicProfile(profile);
        if(_classicActivation is not { } proof||_iisAttempt is not {IsDisposed:false,Resolved:false}||proof.Attempt!=_iisAttempt.Id||
            !PathsEqual(folder,staging?proof.Stage:proof.Target)||!PathsEqual(profile.HostingRoot,proof.Target)||
            profile.SiteName!=proof.Site||profile.AppPoolName!=proof.Pool||profile.HttpPort!=proof.Port||profile.HostHeader!=proof.Host||
            proof.DatabaseBinding!=ClassicDatabaseBinding(profile)||proof.HealthPath!=profile.HealthPath)
            throw new IOException("Classic release does not belong to the current locked attempt and database selection.");
        if(ReadClassicRelease(folder,ct).OperationId!=proof.OperationId||
            WorkspaceSynchronizer.Hash(Path.Combine(folder,ClassicReleaseManifest))!=proof.ManifestSha)
            throw new IOException("Classic release differs from current verified package.");
    }

    private async Task<HealthCheckResult> VerifyClassicHttpAsync(DeploymentProfile profile,string folder,ClassicRelease release,CancellationToken ct)
    {
        if (!FullSha256Enabled) return await VerifySpecializedIdentityAsync(profile, ClassicReleaseManifest, release.OperationId, ct);
        var url=new UriBuilder("http",IisEndpoint.LocalHost(profile),profile.HttpPort,"/").Uri;
        try
        {
            using var client=IisEndpoint.LocalClient(profile, TimeSpan.FromSeconds(12));
            HttpRequestMessage Request(string path)
            {
                var request=new HttpRequestMessage(HttpMethod.Get,new Uri(url,path));
                if(!string.IsNullOrWhiteSpace(profile.HostHeader))request.Headers.Host=profile.HostHeader;
                request.Headers.TryAddWithoutValidation("Cache-Control","no-cache");
                return request;
            }
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var manifest=Path.Combine(folder,ClassicReleaseManifest);
            var expectedLength=new FileInfo(manifest).Length;
            using var markerRequest=Request(ClassicReleaseManifest);
            using var marker=await client.SendAsync(markerRequest,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
            if(marker.StatusCode!=HttpStatusCode.OK)return new(false,"Classic release marker unavailable.","CLASSIC_RELEASE_MARKER", (int)marker.StatusCode,url.ToString());
            using var input=await marker.Content.ReadAsStreamAsync(timeout.Token);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer=new byte[32768];long count=0;
            while(true)
            {
                int n=await input.ReadAsync(buffer.AsMemory(),timeout.Token);if(n==0)break;
                count+=n;if(count>expectedLength)return new(false,"Classic marker length mismatch.","CLASSIC_RELEASE_MARKER",null,url.ToString());
                hash.AppendData(buffer.AsSpan(0,n));
            }
            if(count!=expectedLength||Convert.ToHexString(hash.GetHashAndReset())!=WorkspaceSynchronizer.Hash(manifest))
                return new(false,"Live classic release marker SHA-256 differs.","CLASSIC_RELEASE_MARKER",null,url.ToString());
            using var healthRequest=Request(release.HealthPath);
            using var health=await client.SendAsync(healthRequest,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
            if(health.StatusCode!=HttpStatusCode.OK)
                return new(false,"Application-owned classic health route did not return HTTP 200; no redirect or root fallback accepted.",
                    "CLASSIC_APPLICATION_UNHEALTHY",(int)health.StatusCode,new Uri(url,release.HealthPath).ToString());
            return new(true,"Classic disk inventory, live release marker and configured application HTTP route passed. Semantic running assembly version and database schema are not asserted.",
                "CLASSIC_HTTP_RELEASE_VERIFIED",200,new Uri(url,release.HealthPath).ToString());
        }
        catch(Exception ex) when(ex is not OperationCanceledException||!ct.IsCancellationRequested)
        {return new(false,SecretRedactor.Redact(ex.Message),"CLASSIC_HTTP_RELEASE_FAILURE",null,url.ToString());}
    }
}
