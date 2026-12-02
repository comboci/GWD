using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Separate adapter for the Portfolio HTTP-only, pre-provisioned/least-privilege
// deployment contract. Never route it through the generic SQL db_owner path.
public sealed record PortfolioDeploymentRequest
{
    public string Operation { get; init; } = "Validate";
    public bool Apply { get; init; }
    public string PackageFolder { get; init; } = "";
    public string HostingRoot { get; init; } = @"D:\NSPPortfolio";
    public string DataRoot { get; init; } = @"D:\NSPPortfolioData";
    public string BackupRoot { get; init; } = @"D:\NSPPortfolioBackups";
    public string DatabaseProvider { get; init; } = "SqlServer";
    public string SqlInstance { get; init; } = "localhost";
    public string DatabaseCreationPolicy { get; init; } = "SQL Server default";
    public string DatabaseCreationDirectory { get; init; } = "";
    public string IPAddress { get; init; } = "";
    public string HttpHost { get; init; } = "";
    public string[] ManagerUsers { get; init; } = [];
    public string[] ManagerGroups { get; init; } = [];
    public string[] ReaderUsers { get; init; } = [];
    public string[] ReaderGroups { get; init; } = [];
    public string ReleaseId { get; init; } = "";
    public string BackupFolder { get; init; } = "";
    public string RestoreRoot { get; init; } = "";
    // Optional for direct script/test callers; the common UI requires it for
    // activation operations and validates it under the adapter mutex.
    public string ExpectedActiveProof { get; init; } = "";
    // Bind the approved RestoreDrill to the exact manifest at execution.
    public string ExpectedBackupManifestHash { get; init; } = "";
    // Bind Install/Update/FastUpdate/Rollback to the exact approved release manifest.
    public string ExpectedReleaseManifestHash { get; init; } = "";
}

public static class PortfolioDeployment
{
    public const string Site = "NSPPortfolio";
    public const string Pool = "NSPPortfolioPool";
    public const int Port = 5088;
    public const string ResourcePrefix = "Gwd.Portfolio.";
    public static readonly string[] Operations = ["Validate","Install","InitializeSql","Activate","Update","FastUpdate","Health","Rollback","Backup","RestoreDrill"];
    private static readonly string[] ScriptFiles = [
        "Invoke-PortfolioOperation.ps1","NSPPortfolio.Common.ps1","NSPPortfolio.Sql.ps1",
        "Install-NSPPortfolioIis.ps1","Initialize-NSPPortfolioSql.ps1","Activate-NSPPortfolioRelease.ps1",
        "Backup-NSPPortfolio.ps1","Test-NSPPortfolioRestore.ps1",
        "NSPPortfolio.SQLite.ps1","Invoke-NSPPortfolioSqliteRecovery.ps1",
        "Sql/001_baseline.sql","Sql/002_workspace_receipts.sql","Sql/003_page_assets.sql"];
    public static bool IsReservedTarget(DeploymentProfile profile) =>
        string.Equals(profile.ApplicationName,Site,StringComparison.OrdinalIgnoreCase) ||
        string.Equals(profile.SiteName,Site,StringComparison.OrdinalIgnoreCase) ||
        string.Equals(profile.AppPoolName,Pool,StringComparison.OrdinalIgnoreCase) ||
        string.Equals(profile.DatabaseName,Site,StringComparison.OrdinalIgnoreCase);
    public static void RequireGenericTarget(DeploymentProfile profile)
    {
        if(IsReservedTarget(profile))
            throw new InvalidOperationException("Reserved HTTP Schema 3 target requires its detected contract adapter in the standard deployment stages. Generic deploy/SQL preparation is blocked.");
        ProjectDeploymentRouter.RequireGenericSource(profile);
    }
    public static bool ValidActiveProof(string? value)=>value is not null&&
        System.Text.RegularExpressions.Regex.IsMatch(value,@"\A[1-9][0-9]*\|0\.4\.[0-9]+-[a-f0-9]{12}\|(Started|Stopped)\|(Started|Stopped)\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static void ValidateRequest(PortfolioDeploymentRequest request)
    {
        if(!Operations.Contains(request.Operation,StringComparer.Ordinal))throw new ArgumentException("Unsupported Portfolio operation.");
        if(request.DatabaseProvider is not ("SQLite" or "SqlServer"))throw new ArgumentException("Unsupported Portfolio database provider.");
        if(request.DatabaseProvider=="SQLite" && request.Operation=="InitializeSql")
            throw new ArgumentException("SQL initialization is not available for SQLite.");
        if(!string.IsNullOrEmpty(request.ExpectedBackupManifestHash)&&(!request.Apply||request.Operation!="RestoreDrill"||
            !System.Text.RegularExpressions.Regex.IsMatch(request.ExpectedBackupManifestHash,@"\A[0-9A-Fa-f]{64}\z")))
            throw new ArgumentException("Invalid expected restore manifest hash.");
        if(!string.IsNullOrEmpty(request.ExpectedReleaseManifestHash)&&(
            request.Operation is not ("Install" or "Update" or "FastUpdate" or "Rollback")||
            !System.Text.RegularExpressions.Regex.IsMatch(request.ExpectedReleaseManifestHash,@"\A[0-9A-Fa-f]{64}\z")))
            throw new ArgumentException("Invalid expected release manifest hash.");
        if(request.Operation is ("Validate" or "Health") && request.Apply)throw new ArgumentException("Validate and Health are read-only.");
        if(!string.IsNullOrEmpty(request.ExpectedActiveProof)&&(!request.Apply||
            request.Operation is not ("Activate" or "Update" or "FastUpdate" or "Rollback")||
            !ValidActiveProof(request.ExpectedActiveProof)))
            throw new ArgumentException("Invalid expected active release proof.");
        if(request.Operation is "Validate" or "Install" or "Update" or "FastUpdate")
        {
            if(string.IsNullOrWhiteSpace(request.PackageFolder)||!Path.IsPathFullyQualified(request.PackageFolder))
                throw new ArgumentException("Choose the verified HTTP package's publish directory.");
            if(request.DatabaseProvider=="SQLite"&&!PortfolioHttpContractAdapter.ValidatePackage(request.PackageFolder,CancellationToken.None).SupportsSQLite)
                throw new ArgumentException("Selected package does not implement the qualified server-only SQLite contract.");
        }
        if(request.Operation is "Install" or "Activate" or "Update" or "FastUpdate" or "Health" or "Rollback")
        {
            if(string.IsNullOrWhiteSpace(request.HttpHost)||!System.Text.RegularExpressions.Regex.IsMatch(request.HttpHost,@"\A[A-Za-z0-9.-]+\z"))
                throw new ArgumentException("Enter the server IPv4 or DNS name (no URL or port).");
        }
        if(request.Operation=="Install")
        {
            if(!System.Net.IPAddress.TryParse(request.IPAddress,out var ip)||ip.AddressFamily!=System.Net.Sockets.AddressFamily.InterNetwork||
               ip.ToString()!=request.IPAddress||ip.Equals(System.Net.IPAddress.Any))
                throw new ArgumentException("Specify an exact local IPv4.");
            if(request.ManagerUsers.Length+request.ManagerGroups.Length==0)
                throw new ArgumentException("At least one named Windows manager/group is required.");
        }
        if(request.Operation=="Rollback"&&!System.Text.RegularExpressions.Regex.IsMatch(request.ReleaseId,@"\A0\.4\.[0-9]+-[a-f0-9]{12}\z"))
            throw new ArgumentException("Enter a retained HTTP release ID.");
        if(request.Operation=="RestoreDrill"&&(!Path.IsPathFullyQualified(request.BackupFolder)||!Path.IsPathFullyQualified(request.RestoreRoot)))
            throw new ArgumentException("Specify the backup package and a new isolated restore directory.");
        if(request.Operation!="Validate"&&new[]{request.HostingRoot,request.DataRoot,request.BackupRoot}.Any(p=>!Path.IsPathFullyQualified(p)))
            throw new ArgumentException("Hosting, data and backup roots must be absolute local paths.");
        if(request.Operation=="InitializeSql"&&request.DatabaseCreationPolicy is not ("SQL Server default" or "Custom directory"))
            throw new ArgumentException("Select first database storage policy.");
        if(request.Operation=="InitializeSql"&&request.DatabaseCreationPolicy=="Custom directory")
        {
            var directory=DeploymentPathSafety.RequireExclusiveLocalTarget(request.DatabaseCreationDirectory);
            if(!Directory.Exists(directory))throw new IOException("Choose an existing dedicated SQL storage directory.");
            foreach(var other in new[]{request.HostingRoot,request.DataRoot,request.BackupRoot,request.PackageFolder}.Where(p=>!string.IsNullOrWhiteSpace(p)))
                DeploymentPathSafety.RequireSeparate(directory,other);
        }
        // The embedded PowerShell contract independently verifies real IIS,
        // paths, manifests, principals, SQL and backup/restore invariants.
    }

    public static string WriteEmbeddedScripts(string directory)
    {
        Directory.CreateDirectory(directory);
        var assembly=typeof(PortfolioDeployment).Assembly;
        foreach(var file in ScriptFiles)
        {
            var target=Path.Combine(directory,file.Replace('/',Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input=assembly.GetManifestResourceStream(ResourcePrefix+file)
                ??throw new IOException("Missing embedded Portfolio deployment component: "+file);
            using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            input.CopyTo(output);
        }
        return Path.Combine(directory,ScriptFiles[0]);
    }

    public static async Task RunAsync(PortfolioDeploymentRequest request,IProgress<string> progress)
    {
        ValidateRequest(request);
        if(request.Apply)
        {
            using var identity=WindowsIdentity.GetCurrent();
            if(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("Run GWD as administrator for Apply.");
        }
        // Only scripts embedded in this GWD assembly are executed. The selected
        // package supplies verified publish files, never executable PS scripts.
        var directory=Path.Combine(Path.GetTempPath(),"GwdPortfolio-"+Guid.NewGuid().ToString("N"));
        try
        {
            var script=WriteEmbeddedScripts(directory);
            var input=Path.Combine(directory,"request.json");
            await File.WriteAllTextAsync(input,JsonSerializer.Serialize(request),new UTF8Encoding(true));
            var exe=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                @"System32\WindowsPowerShell\v1.0\powershell.exe");
            if(!File.Exists(exe))throw new FileNotFoundException("Windows PowerShell is required.",exe);
            var info=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=directory};
            // A GWD process launched by pwsh 7 inherits its module search path.
            // Windows PowerShell 5.1 must resolve its own trusted system modules.
            var systemModules=Path.Combine(Path.GetDirectoryName(exe)!,"Modules");
            var installedModules=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"WindowsPowerShell","Modules");
            info.Environment["PSModulePath"]=systemModules+";"+installedModules;
            // No shell interpolation of input; process-scoped policy for the
            // application's own embedded local scripts, not arbitrary package code.
            foreach(var arg in new[]{"-NoLogo","-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",script,"-RequestPath",input})
                info.ArgumentList.Add(arg);
            using var process=new Process{StartInfo=info};
            if(!process.Start())throw new IOException("Could not start Portfolio deployment operation.");
            async Task ReadAsync(StreamReader reader)
            {
                while(await reader.ReadLineAsync() is { } line)
                    progress.Report(SecretRedactor.Redact(line));
            }
            await Task.WhenAll(ReadAsync(process.StandardOutput),ReadAsync(process.StandardError),process.WaitForExitAsync());
            if(process.ExitCode!=0)
                throw new IOException("Portfolio "+request.Operation+" failed (exit "+process.ExitCode+"). Inspect the output; do not retry an incomplete installation blindly.");
        }
        finally
        {
            try{if(Directory.Exists(directory))Directory.Delete(directory,true);}
            catch(Exception e){progress.Report("Temporary script cleanup warning: "+e.Message);}
        }
    }
}
