using System.Reflection;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class GenericPublishContractTests
{
    internal static void Run(string root)
    {
        void Check(bool ok,string detail){if(!ok)throw new InvalidOperationException(detail);Console.WriteLine("PASS: "+detail);}
        void Write(string dir,string rel,string content){var path=Path.Combine(dir,rel);Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,content);}
        string WebConfig(string entry)=>"<configuration><system.webServer><aspNetCore processPath=\"dotnet\" arguments=\""+entry+"\" hostingModel=\"inprocess\" /></system.webServer></configuration>";
        var offlineEnvironment=typeof(CommandRunner).GetMethod("CreateOfflineNpmEnvironment",BindingFlags.Static|BindingFlags.NonPublic)!;
        var cache=Path.Combine(root,"synthetic-npm-cache");
        var npmPolicy=(IReadOnlyDictionary<string,string>)offlineEnvironment.Invoke(null,[cache])!;
        Check(npmPolicy["npm_config_offline"]=="true"&&npmPolicy["npm_config_cache"]==Path.GetFullPath(cache)
            &&npmPolicy["npm_config_audit"]=="false"&&npmPolicy["npm_config_fund"]=="false",
            "Project-owned npm inherits the selected offline dependency policy");
        Check(!Directory.Exists(cache),"Constructing offline process environment does not create cache directories");
        var published=Path.Combine(root,"server-rendered-different-name");
        Write(published,"web.config",WebConfig(".\\Actual.Web.dll"));
        Write(published,"AAA.Dependency.dll","synthetic dependency");
        Write(published,"Actual.Web.dll","synthetic startup");
        Write(published,"Actual.Web.deps.json","{}");
        Write(published,"Actual.Web.runtimeconfig.json","{\"runtimeOptions\":{\"tfm\":\"net10.0\"}}");
        Write(published,"InternalViews/editor.html.in","server-served resource");
        Write(published,"appsettings.json","{}");
        var entry=DeploymentService.ValidatePreparedPublish(published);
        Check(entry.Ok&&entry.ApplicationBinary=="Actual.Web.dll"&&entry.FrameworkMajor==10&&!Directory.Exists(Path.Combine(published,"wwwroot")),"ANCM entry detected; decoy dependency DLL ignored; no wwwroot required");
        Write(published,"InternalViews/nested/blocked.php","synthetic unsupported payload");
        Check(!DeploymentService.ValidatePreparedPublish(published).Ok,"PERF-12 nested PHP is rejected in the combined tree scan");
        File.Delete(Path.Combine(published,"InternalViews","nested","blocked.php"));
        Write(published,"InternalViews/nested/composer.json","{}");
        Check(!DeploymentService.ValidatePreparedPublish(published).Ok,"PERF-12 nested Composer evidence is rejected");
        File.Delete(Path.Combine(published,"InternalViews","nested","composer.json"));
        Check(DeploymentService.ValidatePreparedPublish(published).Ok,"PERF-12 fresh tree inspection after removal");
        Write(published,"web.config",WebConfig("..\\escape.dll"));
        Check(!DeploymentService.ValidatePreparedPublish(published).Ok,"Traversal hosting entry rejected");
        Write(published,"web.config",WebConfig(".\\Missing.dll"));
        Check(!DeploymentService.ValidatePreparedPublish(published).Ok,"Missing declared startup blocked despite other DLLs");
        Write(published,"web.config","<!DOCTYPE configuration [<!ENTITY x SYSTEM 'file:///secret'>]><configuration>&x;</configuration>");
        Check(!DeploymentService.ValidatePreparedPublish(published).Ok,"Unsafe XML rejected");
        Write(published,"web.config",WebConfig(".\\Actual.Web.dll"));
        var source=Path.Combine(root,"source-unrelated-name");
        Write(source,"Actual.Web.csproj","<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        Write(source,"deployment.manifest.json","{\"schemaVersion\":1,\"version\":\"1.0.0\",\"backend\":{\"project\":\"Actual.Web.csproj\"}}");
        var p=new DeploymentProfile{SourceFolder=source,ApiProjectPath=Path.Combine(source,"Actual.Web.csproj"),RequiresNode=false};
        var type=typeof(DeploymentService);
        var write=type.GetMethod("WriteServerHostedReleaseManifest",BindingFlags.Static|BindingFlags.NonPublic)!;
        var verify=type.GetMethod("RequireServerHostedIntegrity",BindingFlags.Static|BindingFlags.NonPublic)!;
        write.Invoke(null,[p,published]);
        using var manifest=JsonDocument.Parse(File.ReadAllText(Path.Combine(published,"gwd-release-integrity.json")));
        verify.Invoke(null,[published,manifest.RootElement]);
        Check(manifest.RootElement.GetProperty("frontendMode").GetString()=="ServerHosted","Explicit server-hosted integrity manifest generated without frontend marker");
        Write(published,"appsettings.Production.json","{\"Runtime\":\"target-specific\"}");
        verify.Invoke(null,[published,manifest.RootElement]);
        Check(true,"Mutable production settings do not invalidate immutable resource digest");
        // Current direct publish validates the exact produced manifest and
        // actual disk bytes without a fabricated source-state fingerprint.
        var readDigest=type.GetMethod("DirectReleaseManifestDigest",BindingFlags.Static|BindingFlags.NonPublic)!;
        var validateDirect=type.GetMethod("ValidateDirectPublishDisk",BindingFlags.Static|BindingFlags.NonPublic)!;
        var manifestDigest=(string)readDigest.Invoke(null,[File.ReadAllText(Path.Combine(published,"gwd-release-integrity.json"))])!;
        validateDirect.Invoke(null,[published,false,manifestDigest]);
        Check(!File.Exists(Path.Combine(published,".smart-deploy-state.json")),"Direct published payload validation does not require or generate a smart-state fingerprint");
        var originalManifest=File.ReadAllText(Path.Combine(published,"gwd-release-integrity.json"));
        Write(published,"gwd-release-integrity.json",originalManifest+" ");
        bool manifestRejected=false;
        try{validateDirect.Invoke(null,[published,false,manifestDigest]);}catch(TargetInvocationException ex) when(ex.InnerException is IOException){manifestRejected=true;}
        Check(manifestRejected,"A changed release manifest is rejected even when its JSON content remains valid");
        Write(published,"gwd-release-integrity.json",originalManifest);
        Write(published,"InternalViews/editor.html.in","unexpected changed resource");
        bool directRejected=false;
        try{validateDirect.Invoke(null,[published,false,manifestDigest]);}catch(TargetInvocationException ex) when(ex.InnerException is IOException){directRejected=true;}
        Check(directRejected,"Direct source publish still rejects changed immutable payload bytes");
        bool rejected=false;
        try{verify.Invoke(null,[published,manifest.RootElement]);}catch(TargetInvocationException ex) when(ex.InnerException is IOException){rejected=true;}
        Check(rejected,"Server-served resources outside wwwroot are verified and tampering is blocked");
        p.RequiresNode=true;rejected=false;
        try{write.Invoke(null,[p,published]);}catch(TargetInvocationException ex) when(ex.InnerException is InvalidOperationException){rejected=true;}
        Check(rejected,"Independent frontend cannot opt out of marker verification");
        // Generic declared startup authorization fixture: no project name,
        // external script, executable invocation or IIS mutation is involved.
        var sqliteSource=Path.Combine(root,"sqlite-startup-contract");
        var sqliteData=Path.Combine(root,"sqlite-startup-data");
        var sqliteFile=Path.Combine(sqliteData,"database","Sample.db");

        Write(sqliteSource,"deployment.manifest.json","{\"schemaVersion\":1,\"version\":\"1.0.0\",\"database\":{\"provider\":\"SQLite\",\"connectionStringName\":\"Sample\",\"initialization\":{\"mode\":\"GwdStartupOnceV1\",\"relativeFile\":\"database/Sample.db\"}}}");
        var sqliteProfile=new DeploymentProfile{SourceFolder=sqliteSource,DatabaseMode=DatabaseContract.Local,DatabaseProvider="SQLite",
            ConnectionStringName="Sample",DatabaseFilePath=sqliteFile,PersistentDataRoot=sqliteData,DatabaseCreationPolicy="Application initializes"};
        var initType=typeof(DatabaseContract).Assembly.GetType("GenericWeb.DeploymentManager.Services.SqliteStartupInitialization")!;
        var read=initType.GetMethod("ReadRelativeFile",BindingFlags.Static|BindingFlags.NonPublic)!;
        var authorize=initType.GetMethod("Authorize",BindingFlags.Static|BindingFlags.NonPublic)!;
        var relative=(string)read.Invoke(null,[sqliteSource,sqliteProfile])!;
        Check(relative=="database/Sample.db","Generic SQLite startup declaration read without project-specific routing");
        void RejectAuthorization(bool fresh,string detail)
        {
            bool refused=false;
            try{authorize.Invoke(null,[sqliteProfile,sqliteFile,relative,fresh]);}
            catch(TargetInvocationException ex) when(ex.InnerException is IOException){refused=true;}
            Check(refused,detail);
        }
        var preview=initType.GetMethod("ValidatePlacement",BindingFlags.Static|BindingFlags.NonPublic)!;
        preview.Invoke(null,[sqliteProfile,sqliteFile,relative]);
        Check(!Directory.Exists(sqliteData),"A first-install preview leaves the data folder untouched");
        RejectAuthorization(false,"Missing database on existing or retried target cannot receive initialization authorization");
        sqliteProfile.DatabaseCreationPolicy="";
        RejectAuthorization(true,"One-time SQLite creation requires operator consent");
        sqliteProfile.DatabaseCreationPolicy="Application initializes";
        Check(!Directory.Exists(sqliteData),"Declining first-install consent leaves missing folders untouched");
        Directory.CreateDirectory(sqliteData);
        File.WriteAllText(Path.Combine(sqliteData,"old-asset.txt"),"retain");
        RejectAuthorization(true,"Existing persistent data blocks fresh SQLite authorization");
        File.Delete(Path.Combine(sqliteData,"old-asset.txt"));
        Directory.Delete(sqliteData);
        var rootForExisting=initType.GetMethod("RootForExistingFile",BindingFlags.Static|BindingFlags.NonPublic)!;
        Check(Equals(rootForExisting.Invoke(null,[sqliteFile,relative]),sqliteData),"Migration derives the persistent root from the entire declared relative path");
        authorize.Invoke(null,[sqliteProfile,sqliteFile,relative,true]);
        Check(File.ReadAllText(sqliteFile+".gwd-initialize")=="GWD-SQLITE-INITIALIZE-V1\n"&&!File.Exists(sqliteFile),
            "Fresh consent writes a marker only; no database or schema is fabricated");
        RejectAuthorization(true,"Existing marker cannot be overwritten or reissued");
        var consumed=initType.GetMethod("VerifyConsumed",BindingFlags.Static|BindingFlags.NonPublic)!;
        bool notConsumed=false;
        try{consumed.Invoke(null,[sqliteFile]);}catch(TargetInvocationException ex) when(ex.InnerException is IOException){notConsumed=true;}
        Check(notConsumed,"Successful completion requires consumed initialization authorization");
        File.Move(sqliteFile+".gwd-initialize",sqliteFile+".gwd-initialize.claimed");
        consumed.Invoke(null,[sqliteFile]);
        Check(true,"Durable claimed authorization is recognized");
        RejectAuthorization(true,"A claimed authorization is not an unused persistent root");
        Console.WriteLine("Generic publish contract fixtures passed; no actual compiled application or IIS mutation in these tests.");
    }
}
