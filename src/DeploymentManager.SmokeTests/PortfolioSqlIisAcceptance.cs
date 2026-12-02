using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Services;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.SmokeTests;

// Deliberately separate from the synthetic IIS fixture. Only an explicitly
// designated disposable Windows VM with no user DBs may execute this test.
internal static class PortfolioSqlIisAcceptance
{
    private static string Env(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException("BLOCKED: missing " + name);
    private static void Check(bool ok,string detail)
    {
        if(!ok) throw new InvalidOperationException("FAIL: "+detail);
        Console.WriteLine("PASS: "+detail);
    }
    private sealed class Progress : IProgress<string> { public void Report(string value)=>Console.WriteLine(value); }
    private static async Task<string[]> IisInventory(string kind, string element, string key, string omitted)
    {
        var exe=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),@"System32\inetsrv\appcmd.exe");
        var info=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(var arg in new[]{"list",kind,"/xml"})info.ArgumentList.Add(arg);
        using var process=Process.Start(info)??throw new IOException("appcmd could not start.");
        var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if(process.ExitCode!=0)throw new IOException(await stderr);
        return XDocument.Parse(await stdout).Descendants(element).Where(e=>(string?)e.Attribute(key)!=omitted)
            .Select(e=>e.ToString(SaveOptions.DisableFormatting)).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
    }
    private static SqlConnection Connection(string instance,string database)
    {
        var cs=new SqlConnectionStringBuilder();
        cs["Data Source"]=instance;cs["Initial Catalog"]=database;cs["Integrated Security"]=true;
        cs["Encrypt"]="True";cs["TrustServerCertificate"]=false;cs["Connect Timeout"]=8;
        return new SqlConnection(cs.ConnectionString);
    }
    private static async Task<int> Scalar(string instance,string database,string sql)
    {
        await using var cn=Connection(instance,database);await cn.OpenAsync();
        await using var cmd=cn.CreateCommand();cmd.CommandText=sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }
    private static string ReleaseId(string package)
    {
        using var doc=JsonDocument.Parse(File.ReadAllText(Path.Combine(package,"nsp-portfolio-release.json")));
        return doc.RootElement.GetProperty("releaseId").GetString()!;
    }
    internal static async Task Run()
    {
        if (!OperatingSystem.IsWindows() || Env("GWD_ISOLATED_SQL_IIS_CONFIRM") != Environment.MachineName+":DISPOSABLE")
            throw new InvalidOperationException("BLOCKED: a separately designated disposable Windows VM is mandatory.");
        using var identity=WindowsIdentity.GetCurrent();
        if(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))throw new InvalidOperationException("BLOCKED: elevated disposable VM operator required.");
        var root=DeploymentPathSafety.RequireApplicationDirectory(Env("GWD_ISOLATED_SQL_IIS_ROOT"));
        if(Directory.Exists(root)||File.Exists(root))throw new IOException("BLOCKED: choose a new isolated evidence directory.");
        var a=DeploymentPathSafety.Normalize(Env("GWD_REAL_PORTFOLIO_PACKAGE_A"));var b=DeploymentPathSafety.Normalize(Env("GWD_REAL_PORTFOLIO_PACKAGE_B"));
        var sql=Env("GWD_ISOLATED_SQL_INSTANCE");
        if(!Regex.IsMatch(sql,@"\A(?:localhost|\.|\(local\)|"+Regex.Escape(Environment.MachineName)+@")(?:(?:\\)[A-Za-z0-9_]+)?\z",RegexOptions.IgnoreCase))throw new InvalidOperationException("BLOCKED: only local SQL instance allowed.");
        DeploymentPathSafety.RequireSeparate(root,a);DeploymentPathSafety.RequireSeparate(root,b);
        // A live production SQL instance (including NSPOffice) is rejected
        // without creating, deleting or changing ANY database.
        if(await Scalar(sql,"master","SELECT COUNT(*) FROM sys.databases WHERE database_id > 4;")!=0)
            throw new InvalidOperationException("BLOCKED: isolated SQL instance must contain no user databases.");
        var allSites=await IisInventory("site","SITE","SITE.NAME","");
        var allPools=await IisInventory("apppool","APPPOOL","APPPOOL.NAME","");
        if(allSites.Any(x=>x.Contains("NSPPortfolio",StringComparison.OrdinalIgnoreCase)||x.Contains("NSPOffice",StringComparison.OrdinalIgnoreCase)) ||
            allPools.Any(x=>x.Contains("NSPPortfolio",StringComparison.OrdinalIgnoreCase)||x.Contains("NSPOffice",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("BLOCKED: this VM already contains application IIS identities.");
        // Require two distinct, real prepared application releases. No synthetic
        // fixture accepts the SQL test; live health is additionally checked.
        if(ReleaseId(a)==ReleaseId(b))throw new InvalidOperationException("BLOCKED: A and B must be distinct releases.");
        foreach(var package in new[]{a,b})
            if(File.Exists(Path.Combine(package,"fixture-fail-health")) || !File.Exists(Path.Combine(package,"Microsoft.Data.SqlClient.dll")) ||
                !File.ReadAllText(Path.Combine(package,"NSP.Portfolio.Server.deps.json")).Contains("Microsoft.Data.SqlClient/",StringComparison.Ordinal))
                throw new InvalidOperationException("BLOCKED: use real application packages with the SQL client dependency, not a synthetic IIS fixture.");
        var progress=new Progress();
        var request=new PortfolioDeploymentRequest{PackageFolder=a,HostingRoot=Path.Combine(root,"host"),DataRoot=Path.Combine(root,"data"),BackupRoot=Path.Combine(root,"backup"),
            SqlInstance=sql,IPAddress="127.0.0.1",HttpHost="127.0.0.1",ManagerUsers=[identity.Name]};
        Task Run(string op,bool apply=false,string? package=null,string? id=null,string? backup=null,string? restore=null)=>
            PortfolioDeployment.RunAsync(request with{Operation=op,Apply=apply,PackageFolder=package??a,ReleaseId=id??"",BackupFolder=backup??"",RestoreRoot=restore??""},progress);
        await Run("Validate",package:a);await Run("Validate",package:b);
        Directory.CreateDirectory(root);
        try
        {
            await Run("Install");await Run("Install",true);
            await Run("InitializeSql");await Run("InitializeSql",true);
            Check(await Scalar(sql,"NSPPortfolio","SELECT MAX([Version]) FROM dbo.PB_Schema;")==3,"Real SQL Schema 3 through corrected embedded Windows PowerShell connection builder");
            Check(await Scalar(sql,"NSPPortfolio","SELECT COUNT(*) FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id=m.role_principal_id WHERE m.member_principal_id=DATABASE_PRINCIPAL_ID(N'IIS APPPOOL\\NSPPortfolioPool') AND r.name=N'db_owner';")==0,"Runtime principal not db_owner");
            await Run("Activate");await Run("Activate",true);await Run("Health");
            using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false}){Timeout=TimeSpan.FromSeconds(15)};
            async Task Live(string package)
            {
                using var response=await http.GetAsync("http://127.0.0.1:5088/api/health");response.EnsureSuccessStatusCode();
                using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());var result=doc.RootElement;
                Check(result.GetProperty("releaseId").GetString()==ReleaseId(package)&&result.GetProperty("schema").GetInt32()==3&&result.GetProperty("protocol").GetString()=="http","Live HTTP identity and Schema 3: "+ReleaseId(package));
            }
            await Live(a);
            using(var response=await http.GetAsync("http://127.0.0.1:5088/"))Check(response.StatusCode==HttpStatusCode.Unauthorized,"Editor remains Windows-authenticated; no HTTPS redirect");
            await Run("Backup");await Run("Backup",true);
            var backup=Directory.GetDirectories(request.BackupRoot).Single(d=>File.Exists(Path.Combine(d,"backup-manifest.json")));
            await Run("RestoreDrill",backup:backup,restore:Path.Combine(root,"restore"));
            await Run("RestoreDrill",true,backup:backup,restore:Path.Combine(root,"restore"));
            var journalsBefore=Directory.GetFiles(request.HostingRoot,"activation-*.json").Length;
            await Run("FastUpdate",package:a);await Run("FastUpdate",true,package:a);await Live(a);
            Check(Directory.GetFiles(request.HostingRoot,"activation-*.json").Length==journalsBefore,"Same-release FastUpdate creates no activation journal and performs no release switch");
            await Run("FastUpdate",package:b);await Run("FastUpdate",true,package:b);await Live(b);
            await Run("Rollback",id:ReleaseId(a));await Run("Rollback",true,id:ReleaseId(a));await Live(a);
            var finalSites=await IisInventory("site","SITE","SITE.NAME",PortfolioDeployment.Site);
            var finalPools=await IisInventory("apppool","APPPOOL","APPPOOL.NAME",PortfolioDeployment.Pool);
            Check(Enumerable.SequenceEqual(allSites,finalSites),"Unrelated IIS site inventory (including any port 80 binding) unchanged");
            Check(Enumerable.SequenceEqual(allPools,finalPools),"Unrelated IIS pools unchanged");
            Check(await Scalar(sql,"NSPPortfolio","SELECT MAX([Version]) FROM dbo.PB_Schema;")==3,"SQL Schema 3 unchanged through update and release rollback");
            Console.WriteLine("PORTFOLIO REAL SQL/IIS ACCEPTANCE COMPLETE; dedicated VM retained for inspection.");
        }
        catch { Console.Error.WriteLine("FAILED: retained isolated evidence at "+root+"; do not retry an incomplete installation blindly.");throw; }
    }
}
