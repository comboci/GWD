using Microsoft.Win32;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public enum BrowseContext
{
    General,
    Source,
    Publish,
    Installer,
    Repository,
    Workspace,
    Hosting,
    ReleaseOutput
}

public sealed class AppDataService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    public string Root { get; } = ResolveRoot();
    private const long MaximumSettingsBytes = 1024 * 1024;
    public string Logs => Path.Combine(Root, "Logs");
    public string Cache => Path.Combine(Root, "Cache");
    public string NpmCache => Path.Combine(Cache, "npm");
    public string StateFile => Path.Combine(Root, "deployment-state.json");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string ErrorReports => Path.Combine(Root, "ErrorReports");
    public string CrashReports => Path.Combine(Root, "CrashReports");
    public string Profiles => Path.Combine(Root, "Profiles");
    public string Projects => Profiles; // compatibility API; only one active catalog
    internal string LegacyProjects => Path.Combine(Root, "Projects");
    public string InternalDiagnosticsFolder => Path.Combine(Root, "InternalDiagnostics");
    private const string RegistryPath = @"Software\NSP\DeploymentManager";

    public AppDataService()
    {
        InternalDiagnostics.Configure(Root);
        EnsureDirectory(Root, nameof(Root));
        EnsureDirectory(Logs, nameof(Logs));
        EnsureDirectory(Cache, nameof(Cache));
        EnsureDirectory(NpmCache, nameof(NpmCache));
        EnsureDirectory(ErrorReports, nameof(ErrorReports));
        EnsureDirectory(CrashReports, nameof(CrashReports));
        EnsureDirectory(Profiles, nameof(Profiles));
        EnsureDirectory(InternalDiagnosticsFolder, nameof(InternalDiagnosticsFolder));
    }

    public DeploymentManagerSettings GetSettings() => LoadSettings();

    public void SaveSettings(DeploymentManagerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        WithSettingsWriter(() =>
        {
            var current = ReadSettingsCore();
            if (settings.IsReadOnlyFallback || settings.Revision != current.Revision)
                throw new InvalidOperationException("Settings changed; reload before saving a complete snapshot.");
            // The bulk API must not bypass the credential writer or copy older
            // protected bytes back into a credential that was explicitly erased.
            var snapshot = JsonSerializer.Deserialize<DeploymentManagerSettings>(JsonSerializer.Serialize(settings))!;
            snapshot.RemoteHost = current.RemoteHost;
            snapshot.RemoteUserName = current.RemoteUserName;
            snapshot.RemotePasswordProtected = current.RemotePasswordProtected;
            snapshot.RememberRemoteCredential = current.RememberRemoteCredential;
            snapshot.RemoteCredentialGeneration = current.RemoteCredentialGeneration;
            SaveSettingsCore(snapshot);
            settings.Revision = snapshot.Revision;
            return true;
        });
    }

    public string GetInstallerCacheFolder()
    {
        var settings = LoadSettings();
        if (!string.IsNullOrWhiteSpace(settings.InstallerCacheFolder)) return settings.InstallerCacheFolder;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
            var registryValue = key?.GetValue("InstallerCacheFolder") as string;
            if (!string.IsNullOrWhiteSpace(registryValue)) return registryValue;
        }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Read InstallerCacheFolder registry"); }

        return GetDefaultRepositoryFolder();
    }

    public void SaveInstallerCacheFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        UpdateSettings(settings =>
        {
            settings.InstallerCacheFolder = folder;
            settings.DeploymentRepositoryFolder = folder;
        }, () => MirrorInstallerCacheFolder(folder));
    }

    public string GetDeploymentRepositoryFolder()
    {
        var settings = LoadSettings();
        return !string.IsNullOrWhiteSpace(settings.DeploymentRepositoryFolder) ? settings.DeploymentRepositoryFolder : GetInstallerCacheFolder();
    }

    public void SaveDeploymentRepositoryFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        SaveInstallerCacheFolder(folder);
        EnsureRepositoryDirectories(folder);
    }

    private static void EnsureRepositoryDirectories(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            foreach (var relative in new[] { "NuGet\\packages", "NuGet\\feed", "DotNet", "Node\\npm-cache", "Tools", "Installers", "Cache", "Scripts", "Config", "Projects", "BuildState" })
                Directory.CreateDirectory(Path.Combine(folder, relative));
        }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Create deployment repository structure"); }
    }

    public string GetWorkspaceRoot()
    {
        var settings = LoadSettings();
        return !string.IsNullOrWhiteSpace(settings.WorkspaceRoot) ? settings.WorkspaceRoot : DeploymentProfile.DefaultWorkspaceRoot();
    }

    public void SaveWorkspaceRoot(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        try { Directory.CreateDirectory(folder); }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Create workspace root"); }
        UpdateSettings(settings => settings.WorkspaceRoot = folder);
    }

    public string GetManagerReleaseRoot()
    {
        var settings = LoadSettings();
        if (!string.IsNullOrWhiteSpace(settings.ManagerReleaseRoot)) return settings.ManagerReleaseRoot;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "GenericWebDeploymentManager", "Releases");
    }

    public void SaveManagerReleaseRoot(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        UpdateSettings(settings => settings.ManagerReleaseRoot = Path.GetFullPath(folder));
    }

    public void SaveManagerPaths(Guid expectedRevision, string? release, string? repository, string? workspace,
        bool? stableWorkspaceSync = null, bool? extendedSourceVerification = null,
        bool? automaticRecoveryBackup = null, bool? advancedHealthCheck = null,
        bool? remoteVersionCheck = null, bool? sourceSnapshot = null, bool? fullSha256Verification = null,
        bool? extendedReleaseVerification = null, bool? keepPreviousDeployment = null, bool? automaticRollback = null,
        BuildCleanupPolicy? buildCleanup = null)
    {
        WithSettingsWriter(() =>
        {
            var current = ReadSettingsCore();
            if (current.Revision != expectedRevision)
                throw new InvalidOperationException("Settings changed in another window. Reopen Settings before saving.");
            if (release is not null) current.ManagerReleaseRoot = release;
            if (repository is not null)
            {
                current.DeploymentRepositoryFolder = repository;
                current.InstallerCacheFolder = repository;
            }
            if (workspace is not null) current.WorkspaceRoot = workspace;
            if (stableWorkspaceSync is not null) current.StableWorkspaceSync = stableWorkspaceSync.Value;
            if (extendedSourceVerification is not null) current.ExtendedSourceVerification = extendedSourceVerification.Value;
            if (automaticRecoveryBackup is not null) current.AutomaticRecoveryBackup = automaticRecoveryBackup.Value;
            if (advancedHealthCheck is not null) current.AdvancedHealthCheck = advancedHealthCheck.Value;
            if (remoteVersionCheck is not null) current.RemoteVersionCheck = remoteVersionCheck.Value;
            if (sourceSnapshot is not null) current.SourceSnapshot = sourceSnapshot.Value;
            if (fullSha256Verification is not null) current.FullSha256Verification = fullSha256Verification.Value;
            if (extendedReleaseVerification is not null) current.ExtendedReleaseVerification = extendedReleaseVerification.Value;
            if (keepPreviousDeployment is not null) current.KeepPreviousDeployment = keepPreviousDeployment.Value;
            if (automaticRollback is not null) current.AutomaticRollback = automaticRollback.Value;
            if (buildCleanup is not null) { buildCleanup.Validate(); current.BuildCleanup = buildCleanup; }
            if (current.SourceSnapshot && current.StableWorkspaceSync)
                throw new InvalidOperationException("Choose either Source Snapshot or Stable Workspace Sync.");
            SaveSettingsCore(current);
            if (repository is not null) MirrorInstallerCacheFolder(repository);
            return true;
        });
        if (repository is not null) EnsureRepositoryDirectories(repository);
        if (workspace is not null) EnsureDirectory(workspace, "workspace root");
    }

    // JSON is canonical after its first successful write. The legacy mirror
    // remains best-effort for registry-only consumers, never for recovery.
    private static void MirrorInstallerCacheFolder(string folder)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
            key.SetValue("InstallerCacheFolder", folder, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            InternalDiagnostics.Record(new IOException("Legacy registry mirror failed (" + ex.GetType().Name + ")."), "Settings registry");
        }
    }

    public string GetDefaultProjectFolder()
    {
        var settings = LoadSettings();
        return ResolveExistingFolder(settings.DefaultProjectFolder);
    }

    public void SaveDefaultProjectFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return;
        UpdateSettings(settings => settings.DefaultProjectFolder = Path.GetFullPath(folder));
    }

    public string GetLastBrowseFolder(BrowseContext context = BrowseContext.General)
    {
        var settings = LoadSettings();
        var candidate = context switch
        {
            BrowseContext.Source => settings.LastSourceBrowseFolder,
            BrowseContext.Publish => settings.LastPublishBrowseFolder,
            BrowseContext.Installer => settings.LastInstallerBrowseFolder,
            BrowseContext.Repository => settings.LastRepositoryBrowseFolder,
            BrowseContext.Workspace => settings.LastWorkspaceBrowseFolder,
            BrowseContext.Hosting => settings.LastHostingBrowseFolder,
            BrowseContext.ReleaseOutput => settings.LastReleaseOutputBrowseFolder,
            _ => settings.LastBrowseFolder
        };

        var resolved = ResolveExistingFolder(candidate);
        if (!string.IsNullOrWhiteSpace(resolved)) return resolved;

        resolved = ResolveExistingFolder(settings.LastBrowseFolder);
        if (!string.IsNullOrWhiteSpace(resolved)) return resolved;

        if (context == BrowseContext.Source)
        {
            // Source selection is driven only by actual last-used source history/state.
            // Legacy DefaultProjectFolder is intentionally ignored from V55 onward.
            resolved = ResolveExistingFolder(LoadState().LastSourceFolder);
            if (!string.IsNullOrWhiteSpace(resolved)) return resolved;
        }

        return string.Empty;
    }

    public void SaveLastBrowseFolder(string selectedPath, BrowseContext context = BrowseContext.General, bool throwOnFailure = false)
    {
        if (string.IsNullOrWhiteSpace(selectedPath)) return;
        try
        {
            var folder = Directory.Exists(selectedPath) ? selectedPath : Path.GetDirectoryName(selectedPath);
            if (string.IsNullOrWhiteSpace(folder)) return;
            folder = Path.GetFullPath(folder);
            UpdateSettings(settings =>
            {
                settings.LastBrowseFolder = folder;
                switch (context)
                {
                    case BrowseContext.Source: settings.LastSourceBrowseFolder = folder; break;
                    case BrowseContext.Publish: settings.LastPublishBrowseFolder = folder; break;
                    case BrowseContext.Installer: settings.LastInstallerBrowseFolder = folder; break;
                    case BrowseContext.Repository: settings.LastRepositoryBrowseFolder = folder; break;
                    case BrowseContext.Workspace: settings.LastWorkspaceBrowseFolder = folder; break;
                    case BrowseContext.Hosting: settings.LastHostingBrowseFolder = folder; break;
                    case BrowseContext.ReleaseOutput: settings.LastReleaseOutputBrowseFolder = folder; break;
                }
            });
        }
        catch (Exception ex) when (!throwOnFailure) { InternalDiagnostics.Record(ex, $"Save browse folder ({context})"); }
    }

    public static string ResolveExistingFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        try
        {
            var candidate = path.Trim().Trim('"');
            if (File.Exists(candidate)) candidate = Path.GetDirectoryName(candidate) ?? string.Empty;
            while (!string.IsNullOrWhiteSpace(candidate))
            {
                if (Directory.Exists(candidate)) return candidate;
                var root = Path.GetPathRoot(candidate);
                var parent = Path.GetDirectoryName(candidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(parent) || string.Equals(parent, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root)) return root;
                    break;
                }
                candidate = parent;
            }
        }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Resolve browse fallback folder"); }
        return string.Empty;
    }

    public (string Host, string UserName, string Password, bool Remember) GetRemoteCredential() =>
        GetRemoteCredential(out _);

    public (string Host, string UserName, string Password, bool Remember) GetRemoteCredential(out Guid generation)
    {
        generation = Guid.Empty;
        try
        {
            var settings = ReadSettingsCore();
            generation = settings.RemoteCredentialGeneration;
            if (!settings.RememberRemoteCredential || string.IsNullOrWhiteSpace(settings.RemotePasswordProtected))
                return (settings.RemoteHost, settings.RemoteUserName, "", false);
            var protectedBytes = Convert.FromBase64String(settings.RemotePasswordProtected);
            var clear = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            try { return (settings.RemoteHost, settings.RemoteUserName, Encoding.UTF8.GetString(clear), true); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception ex)
        {
            generation = Guid.Empty;
            InternalDiagnostics.Record(new IOException("Remote credential read failed (" + ex.GetType().Name + ")."), "Read remote credential");
            return ("", "", "", false);
        }
    }

    public void SaveRemoteCredential(string host, string userName, string password, bool remember)
    {
        try { SetRemoteCredentialPreference(host, userName, password, remember); }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Save remote credential"); }
    }

    // Explicit preference changes fence every previously queued credential edit.
    public Guid SetRemoteCredentialPreference(string host, string userName, string password, bool remember) =>
        WithSettingsWriter(() =>
        {
            var settings = ReadSettingsCore();
            settings.RemoteCredentialGeneration = Guid.NewGuid();
            SetCredentialFields(settings, host, userName, password, remember);
            SaveSettingsCore(settings);
            return settings.RemoteCredentialGeneration;
        });

    public bool SaveRememberedRemoteCredential(Guid generation, string host, string userName, string password) =>
        WithSettingsWriter(() =>
        {
            var settings = ReadSettingsCore();
            if (!settings.RememberRemoteCredential || settings.RemoteCredentialGeneration != generation)
                return false;
            SetCredentialFields(settings, host, userName, password, true);
            SaveSettingsCore(settings);
            return true;
        });

    private static void SetCredentialFields(DeploymentManagerSettings settings, string host, string userName, string password, bool remember)
    {
        settings.RemoteHost = remember ? host : "";
        settings.RemoteUserName = remember ? userName : "";
        settings.RememberRemoteCredential = remember;
        if (!remember) { settings.RemotePasswordProtected = ""; return; }
        var clear = Encoding.UTF8.GetBytes(password);
        try { settings.RemotePasswordProtected = Convert.ToBase64String(ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public BuildDependencyModes GetBuildDependencyModes()
    {
        var settings = LoadSettings();
        return (settings.BuildDependencyModes ?? BuildDependencyModes.FromLegacy(settings.DependencyResolutionMode)).Normalized();
    }

    public void SaveBuildDependencyModes(BuildDependencyModes modes) =>
        UpdateSettings(settings => settings.BuildDependencyModes = modes.Normalized());

    public string GetDependencyResolutionMode()
    {
        var settings = LoadSettings();
        return !string.IsNullOrWhiteSpace(settings.DependencyResolutionMode) ? settings.DependencyResolutionMode : "Hybrid";
    }

    public void SaveDependencyResolutionMode(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return;
        UpdateSettings(settings => settings.DependencyResolutionMode = mode);
    }

    private static string GetDefaultRepositoryFolder() => DeploymentProfile.DefaultRepositoryRoot();

    public (string HostingRoot, string DeploymentLayout, bool CleanupPreviousDeployments, bool UseDefaultIisWebsite) GetHostingSettings() =>
        ReadHostingSettings(strict: false);

    private static (string HostingRoot, string DeploymentLayout, bool CleanupPreviousDeployments, bool UseDefaultIisWebsite) ReadHostingSettings(bool strict)
    {
        var defaultRoot = @"C:\inetpub\wwwroot\WebApplication";
        var defaultLayout = "Single Folder";
        var cleanup = true;
        var useDefaultIisWebsite = false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
            var root = key?.GetValue("HostingRoot") as string;
            var layout = key?.GetValue("DeploymentLayout") as string;
            var cleanupValue = key?.GetValue("CleanupPreviousDeployments");
            var defaultSiteValue = key?.GetValue("UseDefaultIisWebsite");
            if (!string.IsNullOrWhiteSpace(root)) defaultRoot = root;
            if (!string.IsNullOrWhiteSpace(layout)) defaultLayout = layout;
            if (cleanupValue is int i) cleanup = i != 0;
            if (defaultSiteValue is int d) useDefaultIisWebsite = d != 0;
        }
        catch (Exception ex) when (!strict) { InternalDiagnostics.Record(ex, "Read hosting settings registry"); }
        return (defaultRoot, defaultLayout, cleanup, useDefaultIisWebsite);
    }

    public void SaveHostingSettings(string hostingRoot, string deploymentLayout, bool cleanupPreviousDeployments, bool useDefaultIisWebsite = false, bool throwOnFailure = false,
        (string HostingRoot, string DeploymentLayout, bool CleanupPreviousDeployments, bool UseDefaultIisWebsite)? expected = null)
    {
        if (string.IsNullOrWhiteSpace(hostingRoot)) return;
        try
        {
            WithSettingsWriter(() =>
            {
                _ = ReadSettingsCore();
                if (expected.HasValue && ReadHostingSettings(strict: true) != expected.Value)
                    throw new InvalidOperationException("Hosting settings changed in another window; reopen Deployment Manager.");
                using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
                key.SetValue("HostingRoot", hostingRoot, RegistryValueKind.String);
                key.SetValue("DeploymentLayout", deploymentLayout, RegistryValueKind.String);
                key.SetValue("CleanupPreviousDeployments", cleanupPreviousDeployments ? 1 : 0, RegistryValueKind.DWord);
                key.SetValue("UseDefaultIisWebsite", useDefaultIisWebsite ? 1 : 0, RegistryValueKind.DWord);
                return true;
            });
        }
        catch (Exception ex) when (!throwOnFailure) { InternalDiagnostics.Record(ex, "Write hosting settings registry"); }
    }

    public (string ApplicationName, string SiteName, string DatabaseName) GetDeploymentIdentitySettings() =>
        ReadDeploymentIdentitySettings(strict: false);

    private static (string ApplicationName, string SiteName, string DatabaseName) ReadDeploymentIdentitySettings(bool strict)
    {
        var app = "Web Application";
        var site = "WebApplication";
        var db = string.Empty;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
            app = key?.GetValue("ApplicationName") as string ?? app;
            site = key?.GetValue("SiteName") as string ?? site;
            db = key?.GetValue("DatabaseName") as string ?? db;
        }
        catch (Exception ex) when (!strict) { InternalDiagnostics.Record(ex, "Read deployment identity registry"); }
        return (app, site, db);
    }

    public void SaveDeploymentIdentitySettings(string applicationName, string siteName, string databaseName, bool throwOnFailure = false,
        (string ApplicationName, string SiteName, string DatabaseName)? expected = null)
    {
        try
        {
            WithSettingsWriter(() =>
            {
                _ = ReadSettingsCore();
                if (expected.HasValue && ReadDeploymentIdentitySettings(strict: true) != expected.Value)
                    throw new InvalidOperationException("Identity settings changed in another window; reopen Deployment Manager.");
                using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
                key.SetValue("ApplicationName", applicationName, RegistryValueKind.String);
                key.SetValue("SiteName", siteName, RegistryValueKind.String);
                key.SetValue("DatabaseName", databaseName, RegistryValueKind.String);
                return true;
            });
        }
        catch (Exception ex) when (!throwOnFailure) { InternalDiagnostics.Record(ex, "Write deployment identity registry"); }
    }

    public string SaveErrorReport(string content)
    {
        Directory.CreateDirectory(ErrorReports);
        var name = $"Deployment-Error-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        var path = Path.Combine(ErrorReports, name + ".txt");
        var temp = Path.Combine(ErrorReports, name + ".tmp");
        var ownsTemp = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemp = true;
                using var writer = new StreamWriter(stream);
                writer.Write(SecretRedactor.Redact(content));
            }
            File.Move(temp, path, overwrite: false);
            ownsTemp = false;
            return path;
        }
        finally
        {
            if (ownsTemp)
            {
                try { File.Delete(temp); }
                catch (Exception ex) { InternalDiagnostics.Record(ex, "Clean temporary deployment error report"); }
            }
        }
    }

    private const string StateContentWarning = "deployment-state.json is invalid. No automatic reset was performed. Preserve the file and restore a valid state before reopening GWD.";
    private const string StateAccessWarning = "deployment-state.json could not be read. No automatic reset was performed. Check folder permissions or file locks before reopening GWD.";

    public void SaveState(DeploymentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.PersistenceReadWarning is string warning) throw new IOException(warning);
        // Serialize validation and replacement across current GWD instances.
        using var gate = new Mutex(false, @"Global\NSP.DeploymentManager.DeploymentState.V1");
        bool acquired = false;
        try
        {
            try { acquired = gate.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("The deployment state file is busy.");
            var exists = ReadStateCore() is not null;
            WriteJsonAtomic(StateFile, state, replaceExisting: exists, overwriteOnMove: false);
        }
        finally { if (acquired) gate.ReleaseMutex(); }
    }

    public DeploymentState LoadState()
    {
        try { return ReadStateCore() ?? new(); }
        catch (DeploymentStateContentException ex)
        {
            InternalDiagnostics.Record(ex, "Load deployment state");
            return new() { CurrentProjectHasRecordedResult = false, PersistenceReadWarning = StateContentWarning };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            InternalDiagnostics.Record(new IOException("Deployment state read failed (" + ex.GetType().Name + ")."), "Load deployment state");
            return new() { CurrentProjectHasRecordedResult = false, PersistenceReadWarning = StateAccessWarning };
        }
    }

    private DeploymentState? ReadStateCore()
    {
        try
        {
            using var input = new FileStream(StateFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var state = JsonSerializer.Deserialize<DeploymentState>(input) ?? throw new DeploymentStateContentException();
            if (state.LastResult is null || state.LastRuntimeVerification is null || state.LastSourceFolder is null ||
                state.LastSiteName is null || state.LastStage is null)
                throw new DeploymentStateContentException();
            return state;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (JsonException) { throw new DeploymentStateContentException(); }
    }

    private sealed class DeploymentStateContentException : IOException
    {
        internal DeploymentStateContentException() : base(StateContentWarning) { }
    }

    // Retained for explicit API compatibility; UI deployment no longer writes a
    // second automatic profile. All readers and writers use the same catalog.
    public void SaveProjectProfile(DeploymentProfile profile)
        => new RecentProjectStore(this).SaveByIdentity(profile);

    public DeploymentProfile? LoadProjectProfile(string projectName)
    {
        return FindManagedProfile(projectName)?.Profile;
    }

    internal string? ResolveManagedProjectPath(string projectName) => FindManagedProfile(projectName)?.Path;

    private RecentProject? FindManagedProfile(string projectName)
    {
        if (string.IsNullOrWhiteSpace(projectName)) return null;
        var entries = new RecentProjectStore(this).List().Where(x => x.Valid && x.Profile is not null).ToArray();
        var byFile = entries.SingleOrDefault(x => string.Equals(x.Name, projectName, StringComparison.OrdinalIgnoreCase));
        if (byFile is not null) return byFile;
        var byApp = entries.Where(x => string.Equals(x.Profile!.ApplicationName, projectName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (byApp.Length > 1) throw new IOException("Multiple projects have this application name. Select the unique managed profile filename.");
        return byApp.SingleOrDefault();
    }

    public string ImportProjectSource(string projectName, string zip, string destination)
    {
        var entry = FindManagedProfile(projectName) ?? throw new IOException("Managed project was not found: " + projectName);
        if (entry.SourceLocked) throw new IOException("Unlock and save the project source before importing.");
        var profile = entry.Profile!;
        var source = SourceArchive.Import(profile, zip, destination);
        try
        {
            string? preferred = null;
            if (Path.IsPathFullyQualified(profile.SourceFolder) && Path.IsPathFullyQualified(profile.ApiProjectPath))
            {
                var oldRoot = DeploymentPathSafety.Normalize(profile.SourceFolder);
                if (DeploymentPathSafety.Contains(oldRoot, DeploymentPathSafety.Normalize(profile.ApiProjectPath)))
                    preferred = Path.Combine(source, Path.GetRelativePath(oldRoot, profile.ApiProjectPath));
            }
            var discovery = GenericSourceDiscovery.Inspect(source, File.Exists(preferred) ? preferred : null);
            if (discovery.WebProjects.Length > 1 && discovery.StartupProject is null)
                throw new IOException("Select the startup project in the source page.");
            profile.SourceFolder = source;
            profile.ApiProjectPath = discovery.StartupProject ?? "";
            profile.RequiresNode = discovery.RequiresNode;
            if (discovery.FrameworkMajor > 0) profile.TargetFrameworkMajor = discovery.FrameworkMajor;
            GetSettings().ApplyOperationPolicy(profile);
            ProjectStorage.Validate(profile);
            new RecentProjectStore(this).Save(entry.Path, profile, entry.SourceLocked, entry.FileHash);
            return source;
        }
        catch (Exception ex) { throw new IOException("Imported source is available at " + source + ". " + ex.Message, ex); }
    }

    public IReadOnlyList<(string ProfileName, DeploymentProfile Profile)> ListManagedProjectProfiles()
        => new RecentProjectStore(this).List().Where(x=>x.Valid&&x.Profile is not null).Select(x=>(x.Name,x.Profile!)).ToArray();

    public IReadOnlyList<DeploymentProfile> ListProjectProfiles()
        => ListManagedProjectProfiles().Select(x=>x.Profile).ToArray();

    // The deployment manager is Windows-only; a single named mutex covers
    // settings writes from other windows/instances, including registry writes.
    private static T WithSettingsWriter<T>(Func<T> write)
    {
        using var gate = new Mutex(false, @"Global\NSP.DeploymentManager.Settings.V1");
        bool acquired = false;
        try
        {
            try { acquired = gate.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("The settings file is busy. Try saving again.");
            return write();
        }
        finally { if (acquired) gate.ReleaseMutex(); }
    }

    private void UpdateSettings(Action<DeploymentManagerSettings> update, Action? afterSave = null) =>
        WithSettingsWriter(() =>
        {
            var current = ReadSettingsCore();
            update(current);
            SaveSettingsCore(current);
            afterSave?.Invoke();
            return true;
        });

    public (string? Warning, bool CanReset) GetSettingsAccessStatus()
    {
        try { _ = ReadSettingsCore(); return (null, false); }
        catch (SettingsContentException)
        {
            return ("settings.json is malformed or contains unsupported values. Existing settings were not overwritten. Restore a valid file or explicitly preserve and reset it in Settings.", true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return ("settings.json could not be accessed. Existing settings were not overwritten. Check folder permissions or file locks, then reopen Settings.", false);
        }
    }

    // Called only after explicit UI confirmation. The mutex rechecks content,
    // and Replace preserves the corrupt original in a separate file atomically.
    // A valid, absent, or inaccessible file is never reset by this path.
    public string PreserveAndResetCorruptSettings() => WithSettingsWriter(() =>
    {
        try { _ = ReadSettingsCore(); }
        catch (SettingsContentException)
        {
            var backup = SettingsFile + ".corrupt-" + Guid.NewGuid().ToString("N") + ".bak";
            var reset = new DeploymentManagerSettings
            {
                Revision = Guid.NewGuid(),
                RemoteCredentialGeneration = Guid.NewGuid()
            };
            WriteJsonAtomic(SettingsFile, reset, flushToDisk: true, replaceExisting: true, backupPath: backup);
            return backup;
        }
        throw new InvalidOperationException("No corrupt settings file remains. Reopen Settings to load the current file.");
    });

    private DeploymentManagerSettings LoadSettings()
    {
        try { return ReadSettingsCore(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            InternalDiagnostics.Record(new IOException("Settings read failed (" + ex.GetType().Name + ")."), "Load settings.json");
            return new() { IsReadOnlyFallback = true };
        }
    }

    private sealed class SettingsContentException : IOException
    {
        internal SettingsContentException() : base("settings.json is malformed or unsupported.") { }
    }

    private DeploymentManagerSettings ReadSettingsCore() => ReadSettingsFile(SettingsFile);

    // Workers read the same settings file for their actual queue root.
    internal static DeploymentManagerSettings ReadOperationSettings(string appRoot) =>
        ReadSettingsFile(Path.Combine(appRoot, "settings.json"));

    private static DeploymentManagerSettings ReadSettingsFile(string settingsFile)
    {
        try
        {
            using var input = new FileStream(settingsFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length == 0 || input.Length > MaximumSettingsBytes) throw new SettingsContentException();
            using var json = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 32 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new SettingsContentException();
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in json.RootElement.EnumerateObject())
                if (!fields.Add(property.Name) || (property.Value.ValueKind == JsonValueKind.Null &&
                    typeof(DeploymentManagerSettings).GetProperty(property.Name)?.PropertyType == typeof(string)))
                    throw new SettingsContentException();
            var settings = json.RootElement.Deserialize<DeploymentManagerSettings>() ?? throw new SettingsContentException();
            // Obsolete settings are inert and omitted on the next ordinary save;
            // other extension fields must still round-trip unchanged.
            if (settings.AdditionalFields is { } extra)
                foreach (var key in extra.Keys.Where(k => k.Equals("GitVerification", StringComparison.OrdinalIgnoreCase)).ToArray()) extra.Remove(key);
            if (settings.BuildCleanup is null) throw new SettingsContentException();
            try { settings.BuildCleanup.Validate(); }
            catch (IOException) { throw new SettingsContentException(); }
            return settings;
        }
        catch (FileNotFoundException) { return new(); }
        catch (JsonException) { throw new SettingsContentException(); }
    }

    private void SaveSettingsCore(DeploymentManagerSettings settings)
    {
        settings.Revision = Guid.NewGuid();
        WriteJsonAtomic(SettingsFile, settings, flushToDisk: true, replaceExisting: true);
    }

    private static void WriteJsonAtomic<T>(string path, T value, bool flushToDisk = false, bool replaceExisting = false, string? backupPath = null, bool overwriteOnMove = true)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (flushToDisk)
            {
                using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(output, value, JsonOptions);
                if (output.Length > MaximumSettingsBytes) throw new IOException("The settings exceed the allowed size.");
                output.Flush(flushToDisk: true);
            }
            else File.WriteAllText(temp, JsonSerializer.Serialize(value, JsonOptions));
            if (!replaceExisting) File.Move(temp, path, overwriteOnMove);
            else
            {
                try { File.Replace(temp, path, backupPath); }
                catch (FileNotFoundException) when (backupPath is null) { File.Move(temp, path, overwrite: false); }
            }
        }
        catch (Exception ex)
        {
            InternalDiagnostics.Record(new IOException("Atomic JSON save failed (" + ex.GetType().Name + ")."), "Atomic JSON save");
            throw;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Cleanup atomic JSON temporary file"); }
        }
    }

    private static void EnsureDirectory(string path, string context)
    {
        try { Directory.CreateDirectory(path); }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Create directory: " + context); }
    }

    private static DeploymentProfile CloneWithoutSecrets(DeploymentProfile profile)
    {
        var clone = JsonSerializer.Deserialize<DeploymentProfile>(JsonSerializer.Serialize(profile)) ?? new DeploymentProfile();
        clone.RemotePassword = "";
        clone.SqlPassword = "";
        return clone;
    }

    private static string SafeProjectFileName(string value)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '-');
        return string.IsNullOrWhiteSpace(value) ? "project" : value.Trim();
    }

    private static string ResolveRoot()
    {
        var overridden = Environment.GetEnvironmentVariable("GWDM_APPDATA_ROOT");
        return string.IsNullOrWhiteSpace(overridden)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NSP", "DeploymentManager")
            : Path.GetFullPath(overridden);
    }
}

public sealed class DeploymentState
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? PersistenceReadWarning { get; init; }

    public string LastSourceFolder { get; set; } = "";
    public string LastSiteName { get; set; } = "";
    public string LastStage { get; set; } = "Welcome";
    public int FooterPanelHeight { get; set; } = 104; // logical 96-DPI pixels
    public string LastResult { get; set; } = "NotStarted";
    // Legacy failed/cancelled outcomes remain conservative until explicit evidence exists.
    public bool LastAttemptRejectedBeforeMutation { get; set; }
    public bool PriorRecoveryReviewRequired { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RequiresRecoveryReview => LastResult is "InProgress" or "RecoveryFailed" ||
        (LastResult is "Failed" or "Cancelled") && (!LastAttemptRejectedBeforeMutation || PriorRecoveryReviewRequired);
    // Older state files must not be interpreted as verified runtime results.
    public string LastRuntimeVerification { get; set; } = "UNKNOWN";
    public bool CurrentProjectHasRecordedResult { get; set; } = true;
    public DateTime UpdatedAt { get; set; } = DateTime.Now;
}

public sealed class DeploymentManagerSettings
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal bool IsReadOnlyFallback { get; set; }

    // Public, read-only view of the same snapshot used by operation policy.
    // Do not serialize it or allow callers to override the fail-closed state.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsReadableForOperations => !IsReadOnlyFallback;

    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalFields { get; set; }
    public Guid Revision { get; set; }
    public Guid RemoteCredentialGeneration { get; set; }
    public string InstallerCacheFolder { get; set; } = string.Empty;
    public string DeploymentRepositoryFolder { get; set; } = string.Empty;
    public string WorkspaceRoot { get; set; } = string.Empty;
    public string ManagerReleaseRoot { get; set; } = string.Empty;
    // V346: opt-ins for generic local ASP.NET Core. Missing legacy fields are OFF.
    public bool StableWorkspaceSync { get; set; } = false;
    public bool ExtendedSourceVerification { get; set; } = false;
    public bool AutomaticRecoveryBackup { get; set; } = false;
    public bool AdvancedHealthCheck { get; set; } = false;
    public bool RemoteVersionCheck { get; set; } = false;
    public bool SourceSnapshot { get; set; } = false;
    public bool FullSha256Verification { get; set; } = false;
    public bool ExtendedReleaseVerification { get; set; } = false;
    public bool KeepPreviousDeployment { get; set; } = false;
    public bool AutomaticRollback { get; set; } = false;
    // Rollback never implicitly authorizes retention of a previous deployment.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool EffectiveAutomaticRollback => AutomaticRollback && KeepPreviousDeployment;
    public BuildCleanupPolicy BuildCleanup { get; set; } = new();

    public void ApplyOperationPolicy(DeploymentProfile profile)
    {
        if (IsReadOnlyFallback) throw new IOException("Software settings are unreadable; operation was not started.");
        BuildCleanup.ApplyTo(profile, KeepPreviousDeployment);
    }
    public string DefaultProjectFolder { get; set; } = string.Empty;
    public string DependencyResolutionMode { get; set; } = "Hybrid";
    public BuildDependencyModes? BuildDependencyModes { get; set; }
    public string RemoteHost { get; set; } = string.Empty;
    public string RemoteUserName { get; set; } = string.Empty;
    public string RemotePasswordProtected { get; set; } = string.Empty;
    public bool RememberRemoteCredential { get; set; }
    public string LastBrowseFolder { get; set; } = string.Empty;
    public string LastSourceBrowseFolder { get; set; } = string.Empty;
    public string LastPublishBrowseFolder { get; set; } = string.Empty;
    public string LastInstallerBrowseFolder { get; set; } = string.Empty;
    public string LastRepositoryBrowseFolder { get; set; } = string.Empty;
    public string LastWorkspaceBrowseFolder { get; set; } = string.Empty;
    public string LastHostingBrowseFolder { get; set; } = string.Empty;
    public string LastReleaseOutputBrowseFolder { get; set; } = string.Empty;
}
