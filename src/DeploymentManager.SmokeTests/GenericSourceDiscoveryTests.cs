using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class GenericSourceDiscoveryTests
{
    internal static void Run(string root)
    {
        void Check(bool ok,string detail){if(!ok)throw new InvalidOperationException(detail);Console.WriteLine("PASS: "+detail);}
        void Write(string dir,string rel,string content){var file=Path.Combine(dir,rel);Directory.CreateDirectory(Path.GetDirectoryName(file)!);File.WriteAllText(file,content);}
        string web="<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";
        var source=Path.Combine(root,"arbitrarily-named-application");
        Write(source,"backend/Entry.csproj",web);
        Write(source,"demo.sln","solution metadata");
        Write(source,"backend/appsettings.json","{\"ConnectionStrings\":{\"Primary\":\"Server=localhost;Database=Demo;Integrated Security=true\"}}");
        Write(source,"backend/Properties/PublishProfiles/Test.pubxml","<Project/>");
        Write(source,"backend/Migrations/001.sql","SELECT 1;");
        Write(source,"docs/deployment.md","read only");
        Write(source,"backend/wwwroot/app.css","");
        Write(source,"backend/uploads/keep.txt","");
        Write(source,"tooling/package.json","{\"scripts\":{\"build\":\"echo tools\"}}");
        Write(source,"obj/Old.csproj",web);
        var initial=GenericSourceDiscovery.Inspect(source);
        Check(initial.Ready&&initial.WebProjects.Length==1&&initial.FrameworkMajor==10&&!initial.RequiresNode,"Unique web startup; unrelated npm tooling and obj excluded");
        Check(initial.Evidence["Solutions"].Length==1&&initial.Evidence["Publish profiles"].Length==1&&initial.Evidence["Migrations"].Length==1&&initial.Evidence["Static assets"].Length==1&&initial.Evidence["Persistent data candidates"].Length==1&&initial.Evidence["Documentation"].Length==1,"Read-only classified inventory");
        Write(source,"other/Second.csproj",web);
        var ambiguous=GenericSourceDiscovery.Inspect(source);
        Check(!ambiguous.Ready&&ambiguous.StartupProject is null&&ambiguous.WebProjects.Length==2,"Multiple startup projects cannot be guessed");
        Check(GenericSourceDiscovery.Inspect(source,Path.Combine(source,"other/Second.csproj")).Ready,"Explicit selection in standard source stage resolves ambiguity");
        Write(source,"ui/package.json","{\"scripts\":{\"build\":\"vite build\"}}");
        Write(source,"deployment.manifest.json","{\"schemaVersion\":1,\"version\":\"1.0.0\",\"backend\":{\"project\":\"backend/Entry.csproj\"},\"frontend\":{\"root\":\"ui\"},\"database\":{\"provider\":\"SqlServer\",\"connectionStringName\":\"Primary\"}}");
        var declared=GenericSourceDiscovery.Inspect(source);
        Check(declared.Ready&&declared.RequiresNode&&declared.FrontendRoot==Path.Combine(source,"ui"),"Explicit sibling frontend and backend use generic contract");
        Check(GenericSourceDiscovery.IsDeclaredFrontend(source,declared.StartupProject!,declared.FrontendRoot!),"Build association can be revalidated without name");
        Check(!GenericSourceDiscovery.Inspect(source,Path.Combine(source,"other/Second.csproj")).Ready,"Saved startup cannot override declared backend silently");
        var d=DatabaseContract.Detect(source,declared.StartupProject);
        var p=new DeploymentProfile();
        DatabaseContract.AdoptDetection(p,d,source,false);
        Check(p.DatabaseName=="Demo"&&p.SqlInstance=="localhost"&&p.ConnectionStringName=="Primary","SQL target inferred from existing named connection without retaining raw credentials");
        Write(source,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"Primary\":\"Server=localhost;Database=ProdDemo;Integrated Security=true\"}}");
        Check(DatabaseContract.Detect(source,declared.StartupProject).Name=="ProdDemo","Production configuration takes precedence");
        Write(source,"backend/appsettings.Production.json","{\"ConnectionStrings\":{\"Primary\":\"Server=localhost;Database=ProdDemo;Integrated Security=true\",\"primary\":\"Server=localhost;Database=Other;Integrated Security=true\"}}");
        Check(DatabaseContract.Detect(source,declared.StartupProject).Mode==DatabaseContract.Unknown,"Conflicting duplicate connection keys fail closed");
        var rootWeb=Path.Combine(root,"another-unrelated-project");
        Write(rootWeb,"Renamed.csproj",web);
        Check(GenericSourceDiscovery.Inspect(rootWeb).Ready,"Root-level web project without index.html or special adapter recognized");
        Write(rootWeb,"deployment.manifest.json","{\"schemaVersion\":1,\"backend\":{\"project\":\"../escape.csproj\"}}");
        bool blocked=false;try{GenericSourceDiscovery.Inspect(rootWeb);}catch(InvalidDataException){blocked=true;}
        Check(blocked,"Manifest traversal rejected");
        var legacy=Path.Combine(root,"legacy-connection-metadata");
        var config=Path.Combine(legacy,"web.config");
        Write(legacy,"Legacy.csproj","<Project />");
        void Legacy(string connections)=>Write(legacy,"web.config","<configuration>"+connections+"</configuration>");
        DatabaseContract.Detection LegacyDetection()=>DatabaseContract.Detect(legacy,Path.Combine(legacy,"Legacy.csproj"));
        Legacy("""<connectionStrings><clear/><add name="Primary" providerName="System.Data.SqlClient" connectionString="Server=localhost;Initial Catalog=Legacy;Integrated Security=True"/></connectionStrings>""");
        var sql=LegacyDetection();
        Check(sql.Provider=="SqlServer"&&sql.Name=="Legacy"&&sql.SqlInstance=="localhost"&&sql.Key=="Primary","Legacy web.config SQL provider detected from configuration without project dependency");
        Legacy("""<connectionStrings><add name="Primary" providerName="System.Data.SQLite" connectionString="Data Source=local.sqlite;Version=3"/></connectionStrings>""");
        var sqlite=LegacyDetection();
        Check(sqlite.Provider=="SQLite"&&sqlite.SuggestedFile=="local.sqlite","Legacy web.config SQLite provider and file detected");
        Legacy("""<connectionStrings><add name="Primary" providerName="System.Data.OleDb" connectionString="Provider=Microsoft.ACE.OLEDB.12.0;Data Source=local.accdb"/></connectionStrings>""");
        Check(LegacyDetection().Provider=="Access","Legacy web.config Access/ACE file detected");
        Legacy("""<connectionStrings><add name="Primary" providerName="Npgsql" connectionString="Server=localhost;Database=Other;User ID=postgres"/></connectionStrings>""");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"Unsupported explicit provider never guessed as SQL Server");
        Legacy("""<connectionStrings><add name="Primary" providerName="System.Data.SqlClient" connectionString="Server=localhost;Database=One"/><add name="primary" providerName="System.Data.SqlClient" connectionString="Server=localhost;Database=Two"/></connectionStrings>""");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"Duplicate XML connection names fail closed");
        Legacy("""<connectionStrings configSource="external.config"/>""");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"External configuration not executed or loaded");
        Write(legacy,"web.config","<!DOCTYPE configuration [<!ENTITY test 'test'>]><configuration/>");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"DTD rejected");
        Legacy("""<connectionStrings><add name="Primary" providerName="System.Data.SqlClient" connectionString="Server=localhost;Database=Legacy"/></connectionStrings>""");
        Write(legacy,"appsettings.json","{\"ConnectionStrings\":{\"Primary\":\"Server=localhost;Database=Other;Integrated Security=True\"}}");
        Check(LegacyDetection().Mode==DatabaseContract.Unknown,"Conflicting XML and JSON connection key fails closed");
        File.Delete(config);
        Check(LegacyDetection().Provider=="SqlServer","SQL-specific JSON connection evidence recognized without direct package reference");
        Console.WriteLine("Generic source discovery tests complete; no actual build, IIS, SQL or scripts executed.");
    }
}
