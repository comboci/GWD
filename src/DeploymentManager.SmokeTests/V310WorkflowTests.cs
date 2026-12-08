using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using GenericWeb.DeploymentManager;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

// Synthetic source/profile and inventory fixtures. No SQL, IIS or application
// data mutations; actual provider/schema/permissions and IIS require isolated acceptance.
internal static class V310WorkflowTests
{
    internal static void Run(string root)
    {
        int count=0;
        void Check(bool ok,string detail){if(!ok)throw new InvalidOperationException(detail);count++;Console.WriteLine("PASS: "+detail);}
        void Reject(Action action,string detail){bool rejected=false;try{action();}catch(InvalidOperationException){rejected=true;}catch(IOException){rejected=true;}Check(rejected,detail);}
        void Write(string folder,string file,string content){var path=Path.Combine(folder,file);Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,content);}
        var source=Path.Combine(root,"synthetic-source");
        var api=Path.Combine(source,"App.csproj");
        Write(source,"App.csproj","<Project Sdk=\"Microsoft.NET.Sdk.Web\"/>");
        Write(source,"appsettings.json","{\"ConnectionStrings\":{\"App\":\"\"}}");
        Check(DatabaseContract.Detect(source,api).Mode==DatabaseContract.Unknown,"empty connection string is not a no-database declaration");
        Write(source,"deployment.manifest.json","{\"schemaVersion\":1,\"database\":{\"provider\":\"SqlServer\",\"connectionStringName\":\"App\"}}");
        Check(DatabaseContract.Detect(source,api) is {Mode:DatabaseContract.SqlServer,Key:"App",Name:""},"SQL declaration recognized without fabricating a database name");
        Write(source,"deployment.manifest.json","{\"schemaVersion\":1,\"database\":{\"provider\":\"SQLite\",\"connectionStringName\":\"App\"}}");
        Write(source,"appsettings.json","{\"ConnectionStrings\":{\"App\":\"Data Source=Data/app.sqlite;Mode=ReadWriteCreate\"}}");
        var detection=DatabaseContract.Detect(source,api);
        Check(detection is {Mode:DatabaseContract.Local,Provider:"SQLite",Key:"App"},"SQLite provider, connection name and file declaration identified");
        Write(source,"deployment.manifest.json","{\"schemaVersion\":1,\"database\":{\"provider\":\"Access\",\"connectionStringName\":\"App\"}}");
        Write(source,"appsettings.json","{\"ConnectionStrings\":{\"App\":\"Provider=Microsoft.ACE.OLEDB.12.0;Data Source=Data/app.mdb\"}}");
        Check(DatabaseContract.Detect(source,api) is {Mode:DatabaseContract.Local,Provider:"Access",Key:"App"},"Access MDB provider and file declaration identified");
        Write(source,"deployment.manifest.json","{\"schemaVersion\":1,\"database\":{\"provider\":\"none\"}}");
        Write(source,"appsettings.json","{}");
        Check(DatabaseContract.Detect(source,api).Mode==DatabaseContract.None,"explicit compatible no-database manifest recognized");
        Write(source,"deployment.manifest.json","{\"schemaVersion\":999,\"database\":{\"provider\":\"none\"}}");
        Check(DatabaseContract.Detect(source,api).Mode==DatabaseContract.Unknown,"unsupported manifest schema does not authorize no-database mode");

        // V319: selected startup settings, environment overrides and ambiguous
        // providers. These fixtures do not connect to databases or mutate IIS.
        var multi=Path.Combine(root,"unrelated-application");
        var selected=Path.Combine(multi,"backend","Host.csproj");
        Write(multi,"backend/Host.csproj","<Project Sdk=\"Microsoft.NET.Sdk.Web\"><ItemGroup><PackageReference Include=\"Microsoft.Data.SqlClient\"/><PackageReference Include=\"Microsoft.Data.Sqlite\"/></ItemGroup></Project>");
        Write(multi,"appsettings.json","{\"ConnectionStrings\":{\"Unrelated\":\"Server=other;Database=OtherDb\"}}");
        Write(multi,"backend/appsettings.json","{\"ConnectionStrings\":{\"App\":\"Data Source=base.db\"}}");
        Write(multi,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"App\":\"Data Source=production.db\"}}");
        Check(DatabaseContract.Detect(multi,selected) is {Mode:DatabaseContract.Local,Provider:"SQLite",Key:"App",SuggestedFile:"production.db"},"selected startup settings override unrelated root and production overrides base");
        Write(multi,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"App\":\"Data Source=sql.db;Initial Catalog=LiveDb;Integrated Security=True\"}}");
        Check(DatabaseContract.Detect(multi,selected) is {Mode:DatabaseContract.SqlServer,Name:"LiveDb"},"SQL catalog disambiguates hostname ending in .db");
        Write(multi,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"App\":\"Data Source=production.db\",\"Other\":\"Host=postgres;Database=Other\"}}");
        Check(DatabaseContract.Detect(multi,selected).Mode==DatabaseContract.Unknown,"additional configured connection cannot silently be ignored");
        Write(multi,"deployment.manifest.json","{\"schemaVersion\":1,\"database\":{\"provider\":\"SQLite\",\"connectionStringName\":\"App\"}}");
        Check(DatabaseContract.Detect(multi,selected) is {Provider:"SQLite",Key:"App"},"explicit manifest selects connection without guessing");
        Write(multi,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"App\":\"Data Source=one.db;Filename=two.db\"}}");
        Check(DatabaseContract.Detect(multi,selected).Mode==DatabaseContract.Unknown,"conflicting file aliases rejected");
        Write(multi,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"App\":\"Host=postgres;Database=Other\"}}");
        Check(DatabaseContract.Detect(multi,selected).Mode==DatabaseContract.Unknown,"unsupported populated connection cannot be replaced by manifest defaults");
        File.Delete(Path.Combine(multi,"deployment.manifest.json"));
        Write(multi,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"App\":\"\"}}");
        var ambiguous = DatabaseContract.Detect(multi,selected);
        Check(ambiguous.Mode == DatabaseContract.Unknown && ambiguous.Detail.Contains("SQL Server") && ambiguous.Detail.Contains("SQLite"),
            "both referenced providers are named when an empty connection cannot identify the active provider");
        Write(multi,"backend/Host.csproj","<Project Sdk=\"Microsoft.NET.Sdk.Web\"><ItemGroup><PackageReference Include=\"Microsoft.Data.Sqlite\"/></ItemGroup></Project>");
        Check(DatabaseContract.Detect(multi,selected) is {Mode:DatabaseContract.Local,Provider:"SQLite",Key:"App",SuggestedFile:""},"single SQLite dependency and empty named connection guide first setup without creating a file");
        
        var data=Path.Combine(root,"external-db");Directory.CreateDirectory(data);
        var profile=new DeploymentProfile{ApplicationName="Fixture",SiteName="FixtureSite",AppPoolName="IndependentPool",
            SourceFolder=source,ApiProjectPath=api,HostingRoot=Path.Combine(root,"host"),DeploymentRoot=Path.Combine(root,"deploy"),
            BackupRoot=Path.Combine(root,"backup"),DeploymentRepositoryFolder=Path.Combine(root,"repo"),WorkspaceRoot=Path.Combine(root,"workspace"),
            DatabaseMode=DatabaseContract.Local,DatabaseProvider="SQLite",ConnectionStringName="App",DatabaseName="",SqlInstance="",
            DatabaseFilePath=Path.Combine(data,"app.sqlite"),DatabaseSelectionSource=source,DatabaseCreationPolicy="Application initializes"};
        Check(DatabaseContract.RequireLocalFile(profile)==profile.DatabaseFilePath&&!File.Exists(profile.DatabaseFilePath),"missing SQLite path accepted only with explicit app initialization; no database created by GWD");
        Reject(()=>DatabaseContract.RequireExistingLocalFile(profile),"HTTP readiness must not substitute for existence of the selected SQLite file after startup");
        File.WriteAllText(profile.DatabaseFilePath+"-wal","orphan journal fixture");
        Reject(()=>DatabaseContract.RequireLocalFile(profile),"missing main file with orphan WAL cannot authorize new initialization");
        File.Delete(profile.DatabaseFilePath+"-wal");
        File.WriteAllBytes(profile.DatabaseFilePath,new byte[16]);
        Reject(()=>DatabaseContract.RequireExistingLocalFile(profile),"truncated SQLite header is rejected");
        var header=new byte[100];
        System.Text.Encoding.ASCII.GetBytes("SQLite format 3\0").CopyTo(header,0);
        File.WriteAllBytes(profile.DatabaseFilePath,header);
        Check(DatabaseContract.RequireExistingLocalFile(profile)==profile.DatabaseFilePath,"readable format signature accepted as structural evidence only");
        File.Delete(profile.DatabaseFilePath);
        var rewritten=DatabaseContract.RewriteLocalConnection("Data Source=old.sqlite;Mode=ReadWriteCreate",profile);
        Check(new System.Data.Common.DbConnectionStringBuilder{ConnectionString=rewritten}["data source"].ToString()==profile.DatabaseFilePath,"connection string rewrites exact data source path");
        Reject(()=>DatabaseContract.RewriteLocalConnection("Data Source=old.sqlite;Mode=ReadOnly",profile),"missing read-only SQLite file blocks creation");
        profile.DatabaseProvider="Access";profile.DatabaseFilePath=Path.Combine(data,"app.mdb");profile.DatabaseCreationPolicy="";
        Check(DatabaseContract.ValidateLocalFileSelection(profile)==profile.DatabaseFilePath,"intended missing MDB path can be saved");
        Reject(()=>DatabaseContract.RequireLocalFile(profile),"missing Access database blocked; no fabricated MDB");
        profile.DatabaseProvider="SQLite";profile.DatabaseFilePath=Path.Combine(data,"app.sqlite");profile.DatabaseCreationPolicy="Application initializes";
        var write=typeof(WizardForm).GetMethod("WriteProjectProfileFile",BindingFlags.Static|BindingFlags.NonPublic)!;
        var read=typeof(WizardForm).GetMethod("ReadProjectProfileFile",BindingFlags.Static|BindingFlags.NonPublic)!;
        var saved=Path.Combine(root,"profile-v310.json");
        write.Invoke(null,[saved,profile,true]);
        var loaded=((DeploymentProfile Profile,bool SourceLocked))read.Invoke(null,[saved])!;
        Check(loaded.SourceLocked&&loaded.Profile.AppPoolName=="IndependentPool"&&loaded.Profile.DatabaseMode==DatabaseContract.Local&&loaded.Profile.DatabaseFilePath==profile.DatabaseFilePath&&loaded.Profile.ConnectionStringName=="App","profile round-trip retains independent app pool, provider, file and connection key");
        loaded.Profile.SiteName="RenamedSite";
        Check(loaded.Profile.AppPoolName=="IndependentPool","site and pool remain independent profile fields");
        profile.DatabaseMode=DatabaseContract.SqlServer;profile.DatabaseProvider="SqlServer";profile.DatabaseName="FixtureDB";profile.SqlInstance="localhost";profile.DatabaseFilePath="";
        profile.DatabaseCreationPolicy="SQL Server default";profile.DatabaseCreationName="FixtureDB";profile.DatabaseCreationInstance="localhost";
        Check(SqlServerService.HasCreationSelection(profile),"first database placement is scoped to the selected instance and database");
        profile.SqlInstance=@"localhost\Other";
        Check(!SqlServerService.HasCreationSelection(profile),"changing SQL instance invalidates creation approval");
        Reject(()=>SqlServerService.RequireCreationSelection(profile),"stale SQL placement rejected before review can deploy");
        SqlServerService.ConfirmCreationSelection(profile,"SQL Server default","");
        Check(SqlServerService.HasCreationSelection(profile),"explicit storage confirmation scopes approval to the new instance");
        SqlServerService.RequireCreationSelection(profile);
        var approvedInstance=profile.DatabaseCreationInstance;
        Reject(()=>SqlServerService.ConfirmCreationSelection(profile,"unrecognized policy",""),"invalid placement policy cannot be adopted");
        Check(profile.DatabaseCreationPolicy=="SQL Server default"&&profile.DatabaseCreationInstance==approvedInstance,"failed confirmation preserves the prior valid selection");
        profile.DatabaseName="RenamedDatabase";
        Reject(()=>SqlServerService.RequireCreationSelection(profile),"database rename requires new first-install placement approval");
        profile.DatabaseMode=DatabaseContract.Unknown;
        Reject(()=>DatabaseContract.RequireSelection(profile),"unknown database mode blocks deployment");

        // V347: existing declared connection keys, never product aliases.
        // These tests only rewrite synthetic publish JSON; no SQL connection.
        var runner = new CommandRunner();
        var engine = new DeploymentService(runner,new SqlServerService(runner,new PrerequisiteService(runner)),new AppDataService());
        var publish=Path.Combine(root,"generic-published-connections");
        var legacy=new DeploymentProfile{ApplicationName="NeutralFixture",DatabaseMode=DatabaseContract.SqlServer,
            DatabaseName="FixtureDb",SqlInstance="localhost",UseWindowsAuthentication=true,
            ConnectionStringName="",DatabaseSelectionSource=""};
        string BaseSettings()=>File.ReadAllText(Path.Combine(publish,"appsettings.json"));
        string ProductionSettings()=>File.ReadAllText(Path.Combine(publish,"appsettings.Production.json"));
        Write(publish,"appsettings.json","{\"Keep\":\"original\",\"ConnectionStrings\":{\"CustomKey\":\"Server=old;Database=OldDb;Integrated Security=true\"}}");
        Write(publish,"appsettings.Production.json","{\"ConnectionStrings\":{\"customkey\":\"Server=old;Database=OldDb;Integrated Security=true\"}}");
        engine.WriteConnectionString(publish,legacy);
        var baseJson=JsonNode.Parse(BaseSettings())!.AsObject();
        var prodJson=JsonNode.Parse(ProductionSettings())!.AsObject();
        Check(baseJson["ConnectionStrings"]!.AsObject().Count==1&&prodJson["ConnectionStrings"]!.AsObject().Count==1&&
            baseJson["Keep"]!.GetValue<string>()=="original"&&
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(baseJson["ConnectionStrings"]!["CustomKey"]!.GetValue<string>()).InitialCatalog=="FixtureDb"&&
            new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(prodJson["ConnectionStrings"]!["customkey"]!.GetValue<string>()).InitialCatalog=="FixtureDb",
            "legacy profile infers one declared key across case-insensitive environment overrides without fabricating aliases");
        Write(publish,"appsettings.Production.json","{\"ConnectionStrings\":{\"OtherKey\":\"Server=other;Database=OtherDb\"}}");
        var beforeBase=BaseSettings();var beforeProduction=ProductionSettings();
        Reject(()=>engine.WriteConnectionString(publish,legacy),"ambiguous connection names require explicit selection");
        Check(BaseSettings()==beforeBase&&ProductionSettings()==beforeProduction,"ambiguous published settings remain byte-for-byte unchanged");
        legacy.ConnectionStringName="CustomKey";
        engine.WriteConnectionString(publish,legacy);
        Check(ProductionSettings()==beforeProduction&&JsonNode.Parse(BaseSettings())!["ConnectionStrings"]!.AsObject().Count==1,
            "explicit connection selection leaves unrelated override untouched");
        legacy.ConnectionStringName="";
        Write(publish,"appsettings.json","{\"Keep\":true}");
        Write(publish,"appsettings.Production.json","{}");
        beforeBase=BaseSettings();beforeProduction=ProductionSettings();
        Reject(()=>engine.WriteConnectionString(publish,legacy),"missing declared connection key never authorizes synthetic aliases");
        Check(BaseSettings()==beforeBase&&ProductionSettings()==beforeProduction,"missing connection sections are not created");
        legacy.ConnectionStringName="Missing";
        Reject(()=>engine.WriteConnectionString(publish,legacy),"missing explicitly selected key blocks before writing");
        legacy.DatabaseMode=DatabaseContract.None;legacy.DatabaseName="";legacy.SqlInstance="";legacy.ConnectionStringName="";
        engine.WriteConnectionString(publish,legacy);
        Check(BaseSettings()==beforeBase&&ProductionSettings()==beforeProduction,"No Database does not rewrite published configuration");

        var own=new IisPortSafety.Binding("FixtureSite","Started","http","*",5088,"");
        Check(!IisPortSafety.Evaluate(5088,"FixtureSite","",[own],true,false).BlocksDeployment,"same-site HTTP update not treated as conflict");
        Check(IisPortSafety.Evaluate(5088,"Other","",[own],true,false) is {BlocksDeployment:true,Conflict:true},"overlapping HTTP binding blocks deployment");
        Check(IisPortSafety.Evaluate(5088,"Other","named.example",[own],true,false) is {BlocksDeployment:false,Potential:true},"distinct host header classified as potential overlap");
        Check(IisPortSafety.Evaluate(5088,"Other","",Array.Empty<IisPortSafety.Binding>(),false,true) is {BlocksDeployment:false,Potential:true},"URL reservation alone is not a definite conflict");
        Check(IisPortSafety.Evaluate(5088,"Other","",Array.Empty<IisPortSafety.Binding>(),true,false).BlocksDeployment,"unaccounted TCP listener blocks deployment");
        Check(IisInventoryParser.ParseSiteNames("<appcmd />").Count==0,"successful empty IIS inventory proves absence");
        bool bad=false;try{IisInventoryParser.ParseSiteNames("<invalid />");}catch(FormatException){bad=true;}
        Check(bad,"invalid IIS inventory cannot prove absence");
        Console.WriteLine($"{count} V310 synthetic workflow/database/inventory checks; Windows UI, provider runtime, SQL and IIS acceptance remain separate.");
    }
}
