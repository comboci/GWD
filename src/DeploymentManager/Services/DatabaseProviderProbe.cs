using System.Data.Common;
using System.Text;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

internal static class DatabaseProviderProbe
{
    // Use the machine's x64 provider registry. Application assemblies are never
    // loaded into the manager. Connection contents stay out of arguments and logs.
    private const string OpenConnection = """
$ErrorActionPreference='Stop'
$conn=$null
try {
    Add-Type -AssemblyName System.Data
    try { $factory=[System.Data.Common.DbProviderFactories]::GetFactory($env:GWD_DB_PROVIDER) }
    catch { exit 2 }
    if ($env:GWD_DB_INSPECT_ONLY -eq '1') { exit 4 }
    $conn=$factory.CreateConnection()
    $conn.ConnectionString=$env:GWD_DB_CONNECTION
    $conn.Open()
    if ($conn.State -ne [System.Data.ConnectionState]::Open) { exit 3 }
    if ($env:GWD_DB_PROVIDER -eq 'System.Data.OleDb') { [void]$conn.GetSchema('Tables') }
} catch { exit 3 }
finally { if ($null -ne $conn) { $conn.Dispose() } }
""";

    internal static async Task<string> VerifyAsync(DeploymentProfile profile, string? folder = null, CancellationToken ct = default, bool verifyPublished = false)
    {
        ct.ThrowIfCancellationRequested();
        var value = DatabaseContract.SelectedConnection(profile, folder, verifyPublished);
        var provider = profile.DatabaseProvider;
        bool inspectOnly = false;
        if (profile.DatabaseMode == DatabaseContract.Local && provider == "Access")
        {
            var path = DatabaseContract.RequireExistingLocalFile(profile);
            var template = new DbConnectionStringBuilder { ConnectionString = DatabaseContract.RewriteLocalConnection(value,profile) };
            string[] supported = ["Provider","Data Source","DataSource","Filename","File Name","Mode","Jet OLEDB:Database Password","User ID","Password","Persist Security Info"];
            if (template.Keys.Cast<string>().Any(k=>!supported.Contains(k,StringComparer.OrdinalIgnoreCase)))
                throw new IOException("Access connection has additional options that require provider-specific verification.");
            var read = new DbConnectionStringBuilder { ["Provider"] = template["Provider"], ["Data Source"] = path, ["Mode"] = "Read" };
            foreach (var key in new[] { "Jet OLEDB:Database Password", "User ID", "Password" })
                if (template.TryGetValue(key,out var option)) read[key] = option;
            value = read.ConnectionString;
            provider = "System.Data.OleDb";
        }
        else
        {
            if (profile.DatabaseMode != DatabaseContract.External || !DatabaseContract.IsProviderName(provider))
                throw new IOException("Choose a database provider and connection key first.");
            var options = new DbConnectionStringBuilder { ConnectionString = value };
            // Only reviewed server/DSN options may be opened. In particular,
            // never pass driver DLL paths, startup commands or attach options.
            string[] allowed = provider switch
            {
                "System.Data.Odbc" when options.ContainsKey("DSN") => ["DSN","UID","PWD"],
                "Npgsql" => ["Host","Port","Database","Username","User ID","Password","SSL Mode","Timeout","Pooling"],
                "MySql.Data.MySqlClient" or "MySqlConnector" => ["Server","Port","Database","User ID","Uid","Password","Pwd","SslMode","Pooling"],
                _ => []
            };
            if (provider=="System.Data.Odbc" && options.Values.Cast<object>().Any(v =>
                (Convert.ToString(v)??"").IndexOfAny([';', '{', '}', '"', (char)39, '\r', '\n'])>=0))
                throw new IOException("ODBC probe requires unambiguous DSN and credential values.");
            inspectOnly = allowed.Length == 0 || options.Keys.Cast<string>().Any(k => !allowed.Contains(k,StringComparer.OrdinalIgnoreCase));
        }
        var exe = Path.Combine(Environment.SystemDirectory,"WindowsPowerShell","v1.0","powershell.exe");
        var command = Convert.ToBase64String(Encoding.Unicode.GetBytes(OpenConnection));
        var result = await new CommandRunner().RunAsync(exe, "-NoProfile -NonInteractive -EncodedCommand "+command,
            ct:ct,timeout:TimeSpan.FromSeconds(20),environment:new Dictionary<string,string?>
            {
                ["GWD_DB_PROVIDER"]=provider, ["GWD_DB_CONNECTION"]=inspectOnly ? null : value,
                ["GWD_DB_INSPECT_ONLY"]=inspectOnly ? "1" : "0"
            });
        if (result.ExitCode == 2) throw new IOException("The x64 provider is not registered: "+provider);
        if (result.ExitCode == 4) throw new IOException("Provider is registered. This connection has no reviewed verification adapter; access is unverified.");
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error))
            throw new IOException("Provider could not open the selected existing database under the current account: "+provider);
        return provider == "System.Data.OleDb" ? "Access database opened read-only; table metadata was readable." :
            "Provider opened the existing connection under the current account: "+provider;
    }
}
