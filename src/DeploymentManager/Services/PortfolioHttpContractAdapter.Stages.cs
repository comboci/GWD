using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

internal sealed partial class PortfolioHttpContractAdapter
{
    private static void RequireProfile(ProjectDeploymentRoute route,DeploymentProfile p)
    {
        if(p.ApplicationName!=AssemblyName||p.SiteName!=PortfolioDeployment.Site||p.AppPoolName!=PortfolioDeployment.Pool||
            p.HttpPort!=PortfolioDeployment.Port||p.HostHeader!=""||p.HealthPath!="/api/health"||p.UseDefaultIisWebsite||
            p.TargetMode!="Local Server"||!new EnvironmentService(new CommandRunner()).IsLocalTarget(p.TargetHost)||
            p.TargetFrameworkMajor!=10||p.RequiresNode||p.ConnectionStringName!="Portfolio"||!p.UseWindowsAuthentication)
            throw new InvalidOperationException("Profile conflicts with the detected dedicated HTTP hosting contract. Recheck Project Source.");
        if(p.DatabaseProvider=="SQLite")
        {
            if(!route.SupportsSQLite||p.DatabaseMode!=DatabaseContract.Local||p.DatabaseName!=""||p.SqlInstance!=""||
                p.DatabaseFilePath!=Path.Combine(p.PortfolioAssetRoot,"database","Portfolio.db"))
                throw new InvalidOperationException("SQLite selection conflicts with the detected provider or persistent data path.");
        }
        else if(p.DatabaseProvider!="SqlServer"||p.DatabaseMode!=DatabaseContract.SqlServer||p.DatabaseName!=PortfolioDeployment.Site||
            p.DatabaseFilePath!=""||p.DatabaseCreationPolicy is not ("SQL Server default" or "Custom directory"))
            throw new InvalidOperationException("SQL Server selection conflicts with the detected schema contract.");
    }

    private static void SelectProvider(ProjectDeploymentRoute route,DeploymentProfile p,string value)
    {
        if(value!="SqlServer"&&(value!="SQLite"||!route.SupportsSQLite))
            throw new InvalidOperationException("Provider is not supported by this validated source/package.");
        if(p.DatabaseProvider==value)return;
        var sqlite=value=="SQLite";
        p.DatabaseProvider=value;p.DatabaseMode=sqlite?DatabaseContract.Local:DatabaseContract.SqlServer;
        p.DatabaseName=sqlite?"":PortfolioDeployment.Site;p.ConnectionStringName="Portfolio";
        p.DatabaseFilePath=sqlite?Path.Combine(p.PortfolioAssetRoot,"database","Portfolio.db"):"";
        p.SqlInstance=sqlite?"":"localhost";p.SqlPassword="";p.SqlCredentialConfigured=false;
        p.SqlUserName="";p.UseWindowsAuthentication=true;
        p.DatabaseCreationDirectory=p.DatabaseCreationName=p.DatabaseCreationInstance="";
        p.DatabaseCreationPolicy=sqlite?"Application initializes":"SQL Server default";
    }

    public string DescribeStage(ProjectDeploymentRoute route,int stage)=>stage switch
    {
        5=>"Database provider is detected from the validated contract. Choose a supported provider only. SQL uses Windows Authentication and explicit schema initialization; SQLite is initialized only by approved fresh Install.",
        3=>"Dedicated local IIS, HTTP 5088 only; exact local IPv4, matching HTTP host, and named Windows access principals. No port 80, TLS binding, or unrelated IIS target changes.",
        6=>"Hosting, persistent data/assets and backup roots must remain separate. Fresh Install requires new directories; existing data is not overwritten.",
        7=>"Prepare/validate a package, choose an operation, run Check / Plan, then explicitly Apply that same fresh plan. Install, SQL initialization and activation remain separate operations. File rollback never means database data rollback.",
        _=>"Existing standard stage; contract-specific preflight is rechecked before Apply."
    };

    public ContractStageField[] DescribeFields(ProjectDeploymentRoute route,DeploymentProfile p,int stage)
    {
        var sqlite=p.DatabaseProvider=="SQLite";
        return stage switch
        {
            5=>[
                new("Database provider",p.DatabaseProvider,v=>SelectProvider(route,p,v),
                    Choices:route.SupportsSQLite?["SQLite","SqlServer"]:["SqlServer"],Rebuild:true),
                new("Connection string name","Portfolio"),
                new("Authentication","Windows Authentication for SQL Server; dedicated application identity"),
                new("Local SQL instance",sqlite?"Not applicable":p.SqlInstance,sqlite?null:v=>{p.SqlInstance=v;p.DatabaseCreationInstance="";p.DatabaseCreationName="";}),
                new("First SQL storage policy",sqlite?"Application initializes":p.DatabaseCreationPolicy,sqlite?null:v=>{
                    p.DatabaseCreationPolicy=v;
                    if(v=="SQL Server default")p.DatabaseCreationDirectory="";
                },Choices:sqlite?null:["SQL Server default","Custom directory"],Rebuild:true),
                new("SQL MDF/LDF directory",sqlite?"Not applicable":p.DatabaseCreationDirectory,
                    !sqlite&&p.DatabaseCreationPolicy=="Custom directory"?v=>p.DatabaseCreationDirectory=v:null,Folder:true),
                new("Persistent data / asset root",p.PortfolioAssetRoot,v=>{
                    p.PortfolioAssetRoot=v;
                    if(sqlite)p.DatabaseFilePath=Path.Combine(v,"database","Portfolio.db");
                },Folder:true,Rebuild:false),
                new("SQLite database file",sqlite?p.DatabaseFilePath:"Not applicable",
                    RefreshValue:()=>p.DatabaseProvider=="SQLite"?p.DatabaseFilePath:"Not applicable")
            ],
            3=>[
                new("IIS site",PortfolioDeployment.Site),new("Application pool",PortfolioDeployment.Pool),
                new("HTTP port","5088"),new("Health endpoint","/api/health"),
                new("Local server IPv4",p.PortfolioIPAddress,v=>p.PortfolioIPAddress=v),
                new("HTTP host / IPv4",p.PortfolioHttpHost,v=>p.PortfolioHttpHost=v),
                new("Manager users (; separated)",p.PortfolioManagerUsers,v=>p.PortfolioManagerUsers=v),
                new("Manager groups (; separated)",p.PortfolioManagerGroups,v=>p.PortfolioManagerGroups=v),
                new("Reader users (; separated)",p.PortfolioReaderUsers,v=>p.PortfolioReaderUsers=v),
                new("Reader groups (; separated)",p.PortfolioReaderGroups,v=>p.PortfolioReaderGroups=v)
            ],
            6=>[
                new("Hosting root",p.HostingRoot,v=>p.HostingRoot=v,Folder:true),
                new("Persistent data / asset root",p.PortfolioAssetRoot,v=>{
                    p.PortfolioAssetRoot=v;if(sqlite)p.DatabaseFilePath=Path.Combine(v,"database","Portfolio.db");
                },Folder:true),
                new("Backup root",p.BackupRoot,v=>p.BackupRoot=v,Folder:true),
                new("Build workspace",p.WorkspaceRoot,v=>p.WorkspaceRoot=v,Folder:true),
                new("Dependency repository",p.DeploymentRepositoryFolder,v=>{
                    p.DeploymentRepositoryFolder=v;p.InstallerCacheFolder=Path.Combine(v,"Installers");
                },Folder:true)
            ],
            7=>[
                new("Detected contract",route.Detail),
                new("Verified publish folder",route.PackageFolder??p.ReadyPublishFolder,
                    route.PackageFolder is null?v=>p.ReadyPublishFolder=v:null,Folder:true),
                new("Build dependency policy",p.DependencyResolutionMode),
                new("Hosting / data / backup",p.HostingRoot+" | "+p.PortfolioAssetRoot+" | "+p.BackupRoot),
                new("Database",p.DatabaseProvider+(sqlite?" | "+p.DatabaseFilePath:" | "+p.SqlInstance)),
                new("HTTP target",p.PortfolioHttpHost+":5088")
            ],
            _=>[]
        };
    }

    public void ValidateStage(ProjectDeploymentRoute route,DeploymentProfile p,int stage)
    {
        RequireProfile(route,p);
        if(stage==5&&p.DatabaseProvider=="SqlServer")
        {
            if(SqlServerService.LocalSaRecoveryInstance(p.SqlInstance) is null)
                throw new IOException("Enter a supported local SQL instance; remote provisioning is not qualified.");
            if(p.DatabaseCreationPolicy=="Custom directory")
                _=DeploymentPathSafety.RequireExclusiveLocalTarget(p.DatabaseCreationDirectory);
        }
        if(stage==6)
        {
            var roots=new[]{p.HostingRoot,p.PortfolioAssetRoot,p.BackupRoot};
            foreach(var root in roots)_=DeploymentPathSafety.RequireExclusiveLocalTarget(root);
            for(int i=0;i<roots.Length;i++)for(int j=i+1;j<roots.Length;j++)DeploymentPathSafety.RequireSeparate(roots[i],roots[j]);
        }
        // Operation-specific IP, principals, SQL, package and backup evidence
        // are checked by the selected operation, not fabricated for navigation.
    }

    public ContractOperationChoice[] Operations(ProjectDeploymentRoute route,DeploymentProfile p)
        =>PortfolioDeployment.Operations.Where(x=>p.DatabaseProvider!="SQLite"||x!="InitializeSql")
            .Select(x=>new ContractOperationChoice(x,x is "Validate" or "Install" or "Update" or "FastUpdate",
                x is not ("Validate" or "Health")&&p.BuildMode!="Fast Local Test",x switch
                {
                    "Validate"=>"Read-only package verification.",
                    "Install"=>"Fresh dedicated IIS and storage provisioning; does not activate. SQLite initializes here.",
                    "InitializeSql"=>"Explicit local SQL Schema 3 initialization with scoped runtime grants.",
                    "Activate"=>"Start and verify the installed release.",
                    "Update"=>"Verified package switch and HTTP health; prior release retained.",
                    "FastUpdate"=>"Verified identical-release no-op or guarded release switch.",
                    "Health"=>"Read-only active release and HTTP identity verification.",
                    "Rollback"=>"Select a retained release ID; data is not rolled back.",
                    "Backup"=>p.DatabaseProvider=="SQLite"?"Cold SQLite snapshot and verified assets. Dedicated site and pool must already be stopped; no automatic stop/start.":"Native SQL backup and verified persistent assets.",
                    _=>p.DatabaseProvider=="SQLite"?"Verify and copy SQLite database and assets to a NEW isolated data root. No production cutover.":"Restore SQL to a new isolated test destination and verify referenced assets."
                })).ToArray();

    public ContractOperationPlan CaptureOperation(ProjectDeploymentRoute route,DeploymentProfile p,ContractOperationInput input,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireProfile(route,p);
        var choice=Operations(route,p).SingleOrDefault(x=>x.Name==input.Operation)
            ??throw new IOException("Operation is not supported by this selected provider.");
        string[] Split(string value)=>value.Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var sqlite=p.DatabaseProvider=="SQLite";
        var request=new PortfolioDeploymentRequest{
            Operation=input.Operation,Apply=false,DatabaseProvider=p.DatabaseProvider,PackageFolder=route.PackageFolder??p.ReadyPublishFolder,
            HostingRoot=p.HostingRoot,DataRoot=p.PortfolioAssetRoot,BackupRoot=p.BackupRoot,SqlInstance=sqlite?"":p.SqlInstance,
            DatabaseCreationPolicy=sqlite?"Application initializes":p.DatabaseCreationPolicy,
            DatabaseCreationDirectory=sqlite||p.DatabaseCreationPolicy!="Custom directory"?"":p.DatabaseCreationDirectory,
            IPAddress=p.PortfolioIPAddress,HttpHost=p.PortfolioHttpHost,
            ManagerUsers=Split(p.PortfolioManagerUsers),ManagerGroups=Split(p.PortfolioManagerGroups),
            ReaderUsers=Split(p.PortfolioReaderUsers),ReaderGroups=Split(p.PortfolioReaderGroups),
            ReleaseId=input.ReleaseId,BackupFolder=input.BackupFolder,RestoreRoot=input.RestoreRoot
        };
        PortfolioDeployment.ValidateRequest(request);
        if(request.Operation!="Validate")
        {
            ValidateStage(route,p,5);ValidateStage(route,p,6);
        }
        string packageProof="",recoveryProof="";
        if(choice.RequiresPackage)
        {
            var package=ValidatePackage(request.PackageFolder,ct);
            if(sqlite&&!package.SupportsSQLite)throw new IOException("Selected package does not support the selected provider.");
            packageProof=package.ReleaseId+"|"+package.Commit+"|"+WorkspaceSynchronizer.Hash(Path.Combine(request.PackageFolder,ReleaseManifest));
        }
        if(request.Operation=="Rollback")
        {
            var retained=DeploymentPathSafety.RelativeFile(request.HostingRoot,"releases/"+request.ReleaseId);
            var identity=ValidatePackage(retained,ct);
            if(identity.ReleaseId!=request.ReleaseId||sqlite&&!identity.SupportsSQLite)
                throw new IOException("Retained release does not match rollback selection.");
            recoveryProof=WorkspaceSynchronizer.Hash(Path.Combine(retained,ReleaseManifest));
        }
        if(request.Operation=="RestoreDrill")
        {
            var backup=DeploymentPathSafety.RequireExclusiveLocalTarget(request.BackupFolder);
            var manifest=DeploymentPathSafety.RelativeFile(backup,"backup-manifest.json");
            if(!File.Exists(manifest)||new FileInfo(manifest).Length is <1 or >16*1024*1024)
                throw new IOException("Restore backup manifest is missing or oversized.");
            recoveryProof=WorkspaceSynchronizer.Hash(manifest);
        }
        if(request.Operation=="Install"&&sqlite)
        {
            var root=DeploymentPathSafety.RequireExclusiveLocalTarget(request.DataRoot);
            if(File.Exists(root)||Directory.Exists(root))throw new IOException("Fresh SQLite Install requires a new data root. Select it on Database or Deployment Location.");
        }
        var fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{route,request,packageProof,recoveryProof,p.BuildMode}))));
        var detail=choice.Detail+(packageProof.Length==0?"":" Package: "+packageProof.Split('|')[0])+
            (request.Operation=="Install"&&sqlite?" New database: "+p.DatabaseFilePath:"")+
            (request.Operation=="InitializeSql"?" Storage: "+request.DatabaseCreationPolicy+" "+request.DatabaseCreationDirectory:"");
        return new(fingerprint,request.Operation,choice.CanApply,detail,
            async (apply,proof,progress)=>{
                if(apply&&!choice.CanApply)throw new InvalidOperationException("This operation is read-only or Fast Local Test is selected. Select a deployment build mode before applying.");
                var requiresActive=request.Operation is "Activate" or "Update" or "FastUpdate" or "Rollback";
                if(apply&&requiresActive&&!PortfolioDeployment.ValidActiveProof(proof))
                    throw new IOException("Apply requires the observed active site/release/state from Check / Plan.");
                var collector=new ActiveProofProgress(progress);
                await PortfolioDeployment.RunAsync(request with{Apply=apply,ExpectedActiveProof=apply&&requiresActive?proof:"",
                    ExpectedBackupManifestHash=apply&&request.Operation=="RestoreDrill"?recoveryProof:""},collector);
                if(!apply&&requiresActive)
                {
                    var found=collector.Proofs.ToArray();
                    if(found.Length!=1||!PortfolioDeployment.ValidActiveProof(found[0]))
                        throw new IOException("No unique active release proof was produced by the plan.");
                    return found[0];
                }
                return "";
            });
    }

    private sealed class ActiveProofProgress(IProgress<string> progress):IProgress<string>
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Proofs=new();
        public void Report(string value)
        {
            const string prefix="GWD_ACTIVE_PROOF=";
            if(value.StartsWith(prefix,StringComparison.Ordinal))Proofs.Enqueue(value[prefix.Length..]);
            progress.Report(value);
        }
    }
}
