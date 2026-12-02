using System.Net;
using System.Security.Principal;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class PortfolioDeploymentTests
{
    internal static async Task Run(string root,bool realIis)
    {
        int count=0;
        void Check(bool ok,string name){if(!ok)throw new InvalidOperationException(name);count++;Console.WriteLine("PASS "+name);}
        void Reject(Action action,string name)
        {
            bool failed=false;try{action();}catch(ArgumentException){failed=true;}catch(InvalidOperationException){failed=true;}
            Check(failed,name);
        }
        var office=new DeploymentProfile{ApplicationName="NSPOffice",SiteName="NSPOfficeAutomation",
            AppPoolName="NSPOfficeAutomation",DatabaseName="NSPOfficeAutomation",HttpPort=80};
        string before=JsonSerializer.Serialize(office);
        PortfolioDeployment.RequireGenericTarget(office);
        Check(before==JsonSerializer.Serialize(office),"existing NSPOffice profile untouched");
        foreach(var p in new[]{
            new DeploymentProfile{ApplicationName="NSPPortfolio"},
            new DeploymentProfile{SiteName="NSPPortfolio"},
            new DeploymentProfile{AppPoolName="NSPPortfolioPool"},
            new DeploymentProfile{DatabaseName="NSPPortfolio"}})
            Reject(()=>PortfolioDeployment.RequireGenericTarget(p),"reserved Portfolio identity cannot use generic deployment");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="DeployOther"}),"unknown operation rejected");
        var sqliteRecovery=new PortfolioDeploymentRequest{DatabaseProvider="SQLite",HostingRoot=Path.Combine(root,"sqlite-host"),
            DataRoot=Path.Combine(root,"sqlite-data"),BackupRoot=Path.Combine(root,"sqlite-backup"),BackupFolder=Path.Combine(root,"sqlite-backup","snapshot"),
            RestoreRoot=Path.Combine(root,"sqlite-restore"),SqlInstance=""};
        PortfolioDeployment.ValidateRequest(sqliteRecovery with{Operation="Backup"});
        PortfolioDeployment.ValidateRequest(sqliteRecovery with{Operation="RestoreDrill"});
        Check(true,"SQLite recovery routes accepted by provider validation");
        Reject(()=>PortfolioDeployment.ValidateRequest(sqliteRecovery with{Operation="InitializeSql"}),"SQLite cannot initialize SQL");
        Reject(()=>PortfolioDeployment.ValidateRequest(sqliteRecovery with{Operation="RestoreDrill",Apply=true,ExpectedBackupManifestHash="bad"}),"malformed restore proof rejected");
        Reject(()=>PortfolioDeployment.ValidateRequest(sqliteRecovery with{Operation="Backup",Apply=true,ExpectedBackupManifestHash=new string('a',64)}),"restore proof cannot authorize backup");
        Reject(()=>PortfolioDeployment.ValidateRequest(sqliteRecovery with{Operation="RestoreDrill",ExpectedBackupManifestHash=new string('a',64)}),"restore proof not accepted for read-only plan");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="Backup",ExpectedReleaseManifestHash=new string('a',64)}),"release proof cannot authorize backup");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="Rollback",ExpectedReleaseManifestHash="invalid"}),"malformed release proof rejected");
        PortfolioDeployment.ValidateRequest(new(){Operation="Rollback",HttpHost="localhost",ReleaseId="0.4.3-0123456789ab",ExpectedReleaseManifestHash=new string('a',64)});
        Check(true,"valid release proof accepted for rollback plan");
        const string proof="123|0.4.3-0123456789ab|Started|Stopped";
        Check(PortfolioDeployment.ValidActiveProof(proof)&&!PortfolioDeployment.ValidActiveProof("123|0.4.3-0123456789ab|Starting|Stopped"),
            "Active plan proof binds exact stable site/pool states and release identity");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="RestoreDrill",Apply=true,ExpectedActiveProof=proof}),"active proof cannot authorize unrelated operation");
        PortfolioDeployment.ValidateRequest(new(){Operation="Backup",Apply=true,ExpectedActiveProof=proof});
        Check(true,"backup target proof accepted for Apply");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="Backup",ExpectedActiveProof=proof}),"backup proof cannot authorize plan");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="Activate",Apply=false,ExpectedActiveProof=proof,HttpHost="localhost"}),"active proof is not accepted on read-only plan");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="Activate",Apply=true,ExpectedActiveProof="invalid",HttpHost="localhost"}),"invalid active proof rejected");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="Validate",Apply=true}),"validation cannot mutate");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="Install",HttpHost="https://host:5088",IPAddress="127.0.0.1",PackageFolder=root,ManagerUsers=["fixture"]}),"URL scheme cannot be injected");
        Reject(()=>PortfolioDeployment.ValidateRequest(new(){Operation="Rollback",HttpHost="localhost",ReleaseId="..\\other"}),"rollback traversal rejected");
        var embedded=Path.Combine(root,"embedded");
        var runner=PortfolioDeployment.WriteEmbeddedScripts(embedded);
        Check(File.Exists(Path.Combine(embedded,"NSPPortfolio.SQLite.ps1"))&&File.Exists(Path.Combine(embedded,"Gwd.SQLiteBackup.ps1"))&&File.Exists(Path.Combine(embedded,"Invoke-NSPPortfolioSqliteRecovery.ps1")),"embedded SQLite recovery components extracted");
        Check(File.Exists(runner)&&File.Exists(Path.Combine(embedded,"Sql","003_page_assets.sql")),"embedded scripts and migrations extracted");
        Check(!File.ReadAllText(Path.Combine(embedded,"Install-NSPPortfolioIis.ps1")).Contains("'https',"),"HTTP-only embedded binding");
        var package=Environment.GetEnvironmentVariable("GWD_PORTFOLIO_FIXTURE_A")??throw new InvalidOperationException("Fixture A missing.");
        var b=Environment.GetEnvironmentVariable("GWD_PORTFOLIO_FIXTURE_B")??throw new InvalidOperationException("Fixture B missing.");
        var bad=Environment.GetEnvironmentVariable("GWD_PORTFOLIO_FIXTURE_BAD")??throw new InvalidOperationException("Bad fixture missing.");
        string Id(string path)
        {
            using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(path,"nsp-portfolio-release.json")));
            return doc.RootElement.GetProperty("releaseId").GetString()!;
        }
        var progress=new InlineProgress();
        using var identity=WindowsIdentity.GetCurrent();
        var request=new PortfolioDeploymentRequest{
            PackageFolder=package,HostingRoot=Path.Combine(root,"host"),DataRoot=Path.Combine(root,"data"),
            BackupRoot=Path.Combine(root,"backups"),IPAddress="127.0.0.1",HttpHost="127.0.0.1",ManagerUsers=[identity.Name]
        };
        async Task Run(string op,bool apply=false,string? source=null,string? id=null)
            =>await PortfolioDeployment.RunAsync(request with{Operation=op,Apply=apply,PackageFolder=source??package,ReleaseId=id??""},progress);
        await Run("Validate");
        Check(!Directory.Exists(request.HostingRoot)&&!Directory.Exists(request.DataRoot),"embedded Validate executes read-only");
        // A tampered external package must never be accepted or its scripts run.
        var tampered=Path.Combine(root,"tampered");
        foreach(var f in Directory.EnumerateFiles(package,"*",SearchOption.AllDirectories)){
            var dest=Path.Combine(tampered,Path.GetRelativePath(package,f));Directory.CreateDirectory(Path.GetDirectoryName(dest)!);File.Copy(f,dest);
        }
        File.AppendAllText(Path.Combine(tampered,"EditorSource","index.html"),"tampered");
        bool rejected=false;try{await Run("Validate",source:tampered);}catch(IOException){rejected=true;}
        Check(rejected,"actual embedded package validation rejects tampering");
        if(!realIis){Console.WriteLine($"{count} Portfolio contract checks; live IIS NOT_RUN.");return;}
        if(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true"||Environment.GetEnvironmentVariable("GWD_PORTFOLIO_IIS_TEST")!="1")
            throw new InvalidOperationException("Real IIS fixture is restricted to the isolated GitHub Windows runner.");
        await Run("Install");
        Check(!Directory.Exists(request.HostingRoot),"IIS install plan leaves target absent");
        await Run("Install",true);
        // Synthetic fixture has no SQL. The real InitializeSql Plan now
        // checks SQL connectivity and file inventory, so it is exercised only
        // by the independent real SQL/IIS acceptance harness.
        Console.WriteLine("NOT_RUN: SQL placement plan in synthetic IIS-only fixture.");
        using var client=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){Timeout=TimeSpan.FromSeconds(8)};
        async Task Live(string expected)
        {
            using var response=await client.GetAsync("http://127.0.0.1:5088/api/health");
            response.EnsureSuccessStatusCode();
            using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Check(doc.RootElement.GetProperty("releaseId").GetString()==expected,"live HTTP release "+expected);
        }
        await Run("Activate");await Run("Activate",true);await Live(Id(package));
        // Real isolated IIS regression: a stale plan cannot apply to the
        // same release when its captured site identity or state differs.
        var staleRejected=false;
        try{await PortfolioDeployment.RunAsync(request with{Operation="Activate",Apply=true,ExpectedActiveProof="2147483647|"+Id(package)+"|Started|Started"},progress);}
        catch(IOException){staleRejected=true;}
        Check(staleRejected,"stale active identity rejected under deployment mutex");
        await Live(Id(package));
        using(var response=await client.GetAsync("http://127.0.0.1:5088/"))
            Check(response.StatusCode==HttpStatusCode.Unauthorized,"IIS denies anonymous editor");
        var sentinel=Path.Combine(request.DataRoot,"assets","qa-sentinel.txt");File.WriteAllText(sentinel,"persistent test data");
        await Run("Update",source:b);await Run("Update",true,b);await Live(Id(b));
        await Run("Rollback",id:Id(package));await Run("Rollback",true,id:Id(package));await Live(Id(package));
        await Run("Update",source:bad);bool badRejected=false;
        try{await Run("Update",true,bad);}catch(IOException){badRejected=true;}
        Check(badRejected,"failed health blocks update");
        await Live(Id(package));
        Check(File.ReadAllText(sentinel)=="persistent test data","update/rollback leaves external data intact");
        Console.WriteLine($"{count} Portfolio contract and real isolated IIS fixture checks; actual Portfolio SQL and owner Windows identities NOT_RUN in this fixture.");
    }
    private sealed class InlineProgress:IProgress<string>{public void Report(string value)=>Console.WriteLine(value);}
}
