using System.Text.Json.Serialization;
using GenericWeb.DeploymentManager.Services;
namespace GenericWeb.DeploymentManager.Models;

public sealed class DeploymentProfile
{
    public string ApplicationName { get; set; } = "Web Application";
    public string TargetHost { get; set; } = Environment.MachineName;
    public string TargetMode { get; set; } = "Local Server";
    public int RemoteWinRmPort { get; set; } = 5985;
    public bool RemoteUseSsl { get; set; } = false;
    public string RemoteUserName { get; set; } = string.Empty;
    [JsonIgnore]
    public string RemotePassword { get => _remotePassword; set { _remotePassword = value ?? ""; SecretRedactor.Register(_remotePassword); } }
    private string _remotePassword = ""; // session-only; never persist
    public string SourceFolder { get; set; } = string.Empty;
    public string ApiProjectPath { get; set; } = string.Empty;
    public int TargetFrameworkMajor { get; set; } = 9;
    public bool RequiresNode { get; set; } = true;
    // Compatible (default): missing app-owned UI version is reported as unverified.
    // Strict: require an app-owned version file and an exact source-version match.
    public string UiVersionContractMode { get; set; } = "Compatible";
    public string ApiVersionContractMode { get; set; } = "Compatible";
    // Off by default: deployment does not require Git. Set to Strict to enforce repository provenance.
    public string GitSourceVerificationMode { get; set; } = "Off";
    public string BuildMode { get; set; } = "Fast Local Test";
    public bool DirectCheckoutBuild { get; set; } = false;
    public string LocalBuildConfiguration { get; set; } = "Release";
    public bool AutomaticallyCleanOldTestArtifacts { get; set; } = true;
    public int TestArtifactRetentionDays { get; set; } = 7;
    public bool BackgroundCleanupAfterSuccess { get; set; } = true;
    public bool OfflineBuild { get; set; } = false;
    public string DependencyResolutionMode { get; set; } = "Hybrid";
    public string ReadyPublishFolder { get; set; } = string.Empty;
    public bool SourceTestProjectStructure { get; set; } = true;
    public bool SourceTestTargetFramework { get; set; } = true;
    public bool SourceTestNodeAssets { get; set; } = true;
    public bool SourceTestWritable { get; set; } = true;

    public string InstallerCacheFolder { get; set; } = DefaultRepositoryRoot();
    public string DeploymentRepositoryFolder { get; set; } = DefaultRepositoryRoot();
    public string WorkspaceRoot { get; set; } = DefaultWorkspaceRoot();
    public string HostingBundleInstallerPath { get; set; } = string.Empty;
    public string DotNetSdkInstallerPath { get; set; } = string.Empty;
    public string NodeInstallerPath { get; set; } = string.Empty;
    public string SqlInstallerPath { get; set; } = string.Empty;

    public string DeploymentRoot { get; set; } = @"C:\WebDeployments"; // persistent Data/Logs/backup root
    public string BackupRoot { get; set; } = @"C:\WebDeploymentBackups";
    // Empty overrides retain the location of existing project data and receipts.
    public string PersistentDataRoot { get; set; } = "";
    public string ApplicationBackupRoot { get; set; } = "";
    public string RecoveryBackupRoot { get; set; } = "";
    public string DatabaseBackupRoot { get; set; } = "";
    public string[] PreserveProductionFiles { get; set; } = ["appsettings.json", "appsettings.Production.json"];
    // Literal relative data directories; conventional top-level data folders
    // are also detected. Prefer storage outside the replaceable payload.
    public string[] PreserveProductionDirectories { get; set; } = [];
    public string DataProtectionKeyRingPath { get; set; } = string.Empty;
    public bool DataProtectionRequiresUserProfile { get; set; }
    public string HostingRoot { get; set; } = @"C:\inetpub\wwwroot\WebApplication";
    public string DeploymentLayout { get; set; } = "Single Folder";
    public bool CleanupPreviousDeployments { get; set; } = true;
    public bool CreateBackupBeforeDeployment { get; set; } = false;
    // Missing fields in older profiles retain the application-backup defaults.
    public int ApplicationBackupRetentionDays { get; set; } = 7;
    public bool AutomaticallyCleanExpiredApplicationBackups { get; set; } = true;
    public bool KeepPreviousDeploymentForRollback { get; set; } = false;
    public int PreviousDeploymentRetentionCount { get; set; } = 1;
    public bool UseDefaultIisWebsite { get; set; } = false;
    public string SiteName { get; set; } = "WebApplication";
    public string AppPoolName { get; set; } = "WebApplication";
    public int HttpPort { get; set; } = 8080;
    public string HostHeader { get; set; } = string.Empty;
    public string IisBindingIp { get; set; } = ""; // Legacy profiles select by host and port.
    public string IisAuthenticationMode { get; set; } = "Preserve";
    public string IisSiteSelection { get; set; } = "By name";
    public string HealthPath { get; set; } = "/";

    public string SqlInstance { get; set; } = string.Empty;
    public string DatabaseName { get; set; } = string.Empty;
    // Existing profiles without a mode preserve the legacy SQL Server behavior.
    // New projects start Unknown and require source evidence or an explicit choice.
    public string DatabaseMode { get; set; } = "SQL Server";
    public string DatabaseProvider { get; set; } = "";
    public string ExternalConnectionTarget { get; set; } = "";
    public string ConnectionStringName { get; set; } = "";
    public string DatabaseFilePath { get; set; } = "";
    public string DatabaseCreationDirectory { get; set; } = "";
    public string DatabaseCreationPolicy { get; set; } = "";
    public string DatabaseCreationInstance { get; set; } = "";
    public string DatabaseCreationName { get; set; } = "";
    public string DatabaseSelectionSource { get; set; } = "";
    // New profiles omit these historical fields. Preserve them only when supplied by a saved profile.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortfolioAssetRoot { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortfolioIPAddress { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortfolioHttpHost { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortfolioManagerUsers { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortfolioManagerGroups { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortfolioReaderUsers { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PortfolioReaderGroups { get; set; }
    public bool UseWindowsAuthentication { get; set; } = true;
    public string SqlUserName { get; set; } = "sa";
    [JsonIgnore]
    public string SqlPassword { get => _sqlPassword; set { if (_sqlPassword != (value ?? "")) SqlCredentialConfigured = !string.IsNullOrEmpty(value); _sqlPassword = value ?? ""; SecretRedactor.Register(_sqlPassword); } }
    private string _sqlPassword = "";
    [JsonIgnore]
    public bool SqlCredentialConfigured { get; set; } // session-only suggestion/user input; never persist
    internal static string DefaultRepositoryRoot() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GenericWebDeploymentManager", "Repository");
    internal static string DefaultWorkspaceRoot() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GenericWebDeploymentManager", "Workspaces");

    // The health consumer reads only scalar fields and never gets the UI profile.
    internal DeploymentProfile SnapshotForHealth()
    {
        var copy = (DeploymentProfile)MemberwiseClone();
        copy.PreserveProductionFiles = PreserveProductionFiles?.ToArray() ?? [];
        copy.PreserveProductionDirectories = PreserveProductionDirectories?.ToArray() ?? [];
        copy.SqlInstance ??= string.Empty;
        copy.DatabaseName ??= string.Empty;
        copy.HealthPath ??= string.Empty;
        copy._remotePassword = string.Empty; // the loopback/SQL monitor never uses remote credentials
        return copy;
    }

    public string SqlExpressVersion { get; set; } = "SQL Server 2019 Express";
}

public sealed record SqlInstanceInfo(string ServerName, string Edition, string ProductVersion)
{
    public override string ToString() => string.IsNullOrWhiteSpace(Edition)
        ? ServerName
        : $"{ServerName} — {Edition} — {ProductVersion}";
}

public sealed record PrerequisiteState(bool Installed, string Detail);
