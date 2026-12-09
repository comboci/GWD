using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private const int ProjectFileSchema = 2;
    private bool _projectOutcomeIsCurrent = true;
    private string CurrentProjectResult => _projectOutcomeIsCurrent ? _persistentState.LastResult : "NotStarted";

    // Complete flat JSON remains compatible with DeploymentProfile readers.
    // The model's JsonIgnore contract excludes passwords and verification state.
    private static JsonObject ProjectOnlyProfileNode(DeploymentProfile profile)
    {
        var node = JsonSerializer.SerializeToNode(profile)!.AsObject();
        foreach (var field in BuildCleanupPolicy.ProfileFields) node.Remove(field);
        var mode = NormalizeDependencyMode(profile.DependencyResolutionMode);
        node[nameof(DeploymentProfile.DependencyResolutionMode)] = mode;
        node[nameof(DeploymentProfile.OfflineBuild)] = mode == "Offline Only";
        return node;
    }

    // Compare the actual persisted contract, not transient global or derived fields.
    // Never print settings values in diagnostic errors.
    internal static void VerifyProjectProfile(DeploymentProfile expected, bool sourceLocked,
        (DeploymentProfile Profile, bool SourceLocked) actual)
    {
        var before = ProjectOnlyProfileNode(expected);
        var after = ProjectOnlyProfileNode(actual.Profile);
        var differences = before.Select(x => x.Key).Union(after.Select(x => x.Key), StringComparer.Ordinal)
            .Where(key => !JsonNode.DeepEquals(before[key], after[key])).ToList();
        if (sourceLocked != actual.SourceLocked) differences.Add("SourceLocked");
        if (differences.Count != 0)
            throw new IOException("Saved profile verification differs in: " + string.Join(", ", differences));
    }

    internal static void WriteProjectProfileFile(string path, DeploymentProfile profile, bool sourceLocked)
        => WriteProjectProfileFileCore(path, profile, sourceLocked, verifyBeforeReplace: false);

    internal static void WriteVerifiedProjectProfileFile(string path, DeploymentProfile profile, bool sourceLocked)
        => WriteProjectProfileFileCore(path, profile, sourceLocked, verifyBeforeReplace: true);

    private static void WriteProjectProfileFileCore(string path, DeploymentProfile profile, bool sourceLocked, bool verifyBeforeReplace)
    {
        var node = ProjectOnlyProfileNode(profile);
        node["SchemaVersion"] = ProjectFileSchema;
        node["SourceLocked"] = sourceLocked;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, node, new JsonSerializerOptions { WriteIndented = true });
                output.Flush(flushToDisk: true);
            }
            if (verifyBeforeReplace) VerifyProjectProfile(profile, sourceLocked, ReadProjectProfileFile(temp));
            File.Move(temp, path, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static (DeploymentProfile Profile, bool SourceLocked) ReadProjectProfileFile(string path)
    {
        var snapshot = ReadProjectProfileSnapshot(path);
        return (snapshot.Profile, snapshot.SourceLocked);
    }

    // Hash exactly the bytes that are parsed, under the same read handle.
    // A later file replacement cannot be mistaken for the loaded configuration.
    private static (DeploymentProfile Profile, bool SourceLocked, string FileHash) ReadProjectProfileSnapshot(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 2 or > 2097152) throw new InvalidDataException("Profile is empty or too large.");
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new IOException("Profile changed while reading.");
        var fileHash = Convert.ToHexString(SHA256.HashData(bytes));
        var json = bytes.AsMemory();
        if (bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf) json = json[3..];
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Profile must be a JSON object.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in root.EnumerateObject())
            if (!names.Add(field.Name)) throw new InvalidDataException("Duplicate profile property: " + field.Name);
        DeploymentProfile profile;
        bool locked;
        if (root.TryGetProperty("SchemaVersion", out var schema))
        {
            if (!schema.TryGetInt32(out var version) || version != ProjectFileSchema ||
                !root.TryGetProperty("SourceLocked", out var sourceLocked) ||
                sourceLocked.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Unsupported or incomplete profile schema.");
            foreach (var property in typeof(DeploymentProfile).GetProperties())
            {
                if (Attribute.IsDefined(property, typeof(JsonIgnoreAttribute)) || BuildCleanupPolicy.ProfileFields.Contains(property.Name)) continue;
                if (!root.TryGetProperty(property.Name, out var value))
                {
                    if (V310OptionalProfileFields.Contains(property.Name) ||
                        property.Name is nameof(DeploymentProfile.DirectCheckoutBuild)
                            or nameof(DeploymentProfile.PersistentDataRoot)
                            or nameof(DeploymentProfile.ApplicationBackupRoot)
                            or nameof(DeploymentProfile.RecoveryBackupRoot)
                            or nameof(DeploymentProfile.DatabaseBackupRoot)
                            or nameof(DeploymentProfile.ExternalConnectionTarget)
                            or nameof(DeploymentProfile.IisBindingIp)
                            or nameof(DeploymentProfile.IisAuthenticationMode)
                            or nameof(DeploymentProfile.IisSiteSelection)
                            or nameof(DeploymentProfile.LocalBuildConfiguration)
                            or nameof(DeploymentProfile.AutomaticallyCleanOldTestArtifacts)
                            or nameof(DeploymentProfile.TestArtifactRetentionDays)
                            or nameof(DeploymentProfile.BackgroundCleanupAfterSuccess)
                            or nameof(DeploymentProfile.ApplicationBackupRetentionDays)
                            or nameof(DeploymentProfile.AutomaticallyCleanExpiredApplicationBackups)) continue;
                    throw new InvalidDataException("Profile is missing required field: " + property.Name);
                }
                if (value.ValueKind == JsonValueKind.Null)
                    throw new InvalidDataException("Profile has a null field: " + property.Name);
            }
            profile = root.Deserialize<DeploymentProfile>() ?? throw new InvalidDataException("Profile is empty.");
            locked = sourceLocked.GetBoolean();
        }
        else if (root.TryGetProperty("TargetMode", out _) && root.TryGetProperty("RemoteWinRmPort", out _) &&
            root.TryGetProperty("CreateBackupBeforeDeployment", out _))
        {
            profile = root.Deserialize<DeploymentProfile>() ?? throw new InvalidDataException("Profile is empty.");
            locked = root.TryGetProperty("SourceLocked", out var lockValue) && lockValue.ValueKind == JsonValueKind.True;
        }
        else
        {
            // Previous Save Profile used a partial DTO. Missing fields are
            // supplied from a fresh model, never another live project's values.
            var dto = root.Deserialize<DeploymentProfileSnapshot>() ?? throw new InvalidDataException("Profile is empty.");
            if (dto.ApplicationName is null || dto.SiteName is null || dto.DatabaseName is null ||
                dto.SourceFolder is null || dto.ReadyPublishFolder is null || dto.BuildMode is null ||
                dto.DependencyResolutionMode is null || dto.DeploymentRepositoryFolder is null || dto.WorkspaceRoot is null)
                throw new InvalidDataException("Legacy profile is missing required fields.");
            profile = new DeploymentProfile();
            dto.ApplyTo(profile);
            profile.InstallerCacheFolder = Path.Combine(profile.DeploymentRepositoryFolder, "Installers");
            locked = dto.SourceLocked;
        }
        foreach (var property in typeof(DeploymentProfile).GetProperties())
        {
            if (Attribute.IsDefined(property, typeof(JsonIgnoreAttribute)) || BuildCleanupPolicy.ProfileFields.Contains(property.Name)) continue;
            if (property.GetValue(profile) is null)
                throw new InvalidDataException("Null profile field: " + property.Name);
        }
        if ((!BuildDependencyModes.IsSelectableMode(profile.BuildMode) && profile.BuildMode != "Visual Studio prepared") ||
            profile.TargetMode is not ("Local Server" or "Remote IIS Server") ||
            profile.HttpPort is < 1 or > 65535 || profile.RemoteWinRmPort is < 1 or > 65535 ||
            profile.DeploymentLayout is not ("Single Folder" or "Versioned Folders"))
            throw new InvalidDataException("Profile has an unsupported mode, port, layout or retention count.");
        IisEndpoint.Validate(profile);
        DatabaseContract.ValidateMode(profile);
        profile.DependencyResolutionMode = NormalizeDependencyMode(profile.DependencyResolutionMode);
        profile.OfflineBuild = profile.DependencyResolutionMode == "Offline Only";
        profile.SqlPassword = "";
        profile.SqlCredentialConfigured = false;
        profile.RemotePassword = "";
        return (profile, locked, fileHash);
    }

    private async Task SaveProfileFromMenuAsync()
    {
        if (!CanNavigateInteractively()) return;
        await SaveSelectedProjectAsync(choosePath: false);
    }

    private async Task LoadProfileFromMenuAsync()
    {
        if (!CanStartProjectSwitch()) return;
        var ownsPageAction = false;
        try
        {
            Directory.CreateDirectory(ProfilesFolder);
            using var dialog = new OpenFileDialog { Title = "Load deployment profile",
                Filter = "Deployment profile (*.json)|*.json", InitialDirectory = ProfilesFolder };
            if (dialog.ShowDialog(this) != DialogResult.OK || !CanStartProjectSwitch() || !await ConfirmProjectSwitchAsync() || !CanStartProjectSwitch() || !DrainSettingsSaves()) return;
            _pageActionRunning = ownsPageAction = true;
            UpdateNavigationState();
            var path = await Task.Run(() => new RecentProjectStore(_appData).Import(dialog.FileName));
            // Validate the managed copy before replacing live state.
            var imported = await Task.Run(() => ReadProjectProfileSnapshot(path));
            if (IsDisposed || Disposing) return;
            ApplyLoadedProject(path, imported);
            AppendLog("[PROFILE] Loaded: " + path + " (credentials must be entered again; global dependency policies unchanged).");
            NotifyUi(UiNoticeKind.Info, "Profile loaded. Source and target checks will be performed again.");
        }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Load deployment profile"); MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Profile load failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { if (ownsPageAction) { _pageActionRunning = false; if (!IsDisposed && !Disposing) UpdateNavigationState(); } }
    }

    private static DeploymentProfile CreateBlankProject(string repository, string workspace, BuildDependencyModes policies)
    {
        var mode = policies.ForBuild("Fast Local Test");
        return new DeploymentProfile
        {
            ApplicationName = "", SiteName = "", AppPoolName = "", DatabaseName = "",
            SourceFolder = "", ApiProjectPath = "", ReadyPublishFolder = "", HostingRoot = "",
            TargetHost = Environment.MachineName, TargetMode = "Local Server",
            DeploymentRepositoryFolder = repository, WorkspaceRoot = workspace,
            InstallerCacheFolder = Path.Combine(repository, "Installers"),
            DependencyResolutionMode = mode, OfflineBuild = mode == "Offline Only", BuildMode = "Fast Local Test",
            DatabaseMode = "Unknown",
            BackupRoot = @"C:\WebDeploymentBackups"
        };
    }

    private async Task NewProjectAsync()
    {
        if (!CanStartProjectSwitch()) return;
        if (!await ConfirmProjectSwitchAsync() || !CanStartProjectSwitch()) return;
        if (MessageBox.Show(this, "Start a new blank project? Session credentials will be cleared. Saved profiles, shared settings, logs on disk, IIS, databases, backups and recovery evidence will not be deleted.",
            "New Project", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes ||
            !CanStartProjectSwitch() || !DrainSettingsSaves()) return;
        _pageActionRunning = true;
        try
        {
            UpdateNavigationState();
            var policies = _dependencyModes;
            var fresh = await Task.Run(() => CreateBlankProject(_appData.GetDeploymentRepositoryFolder(), _appData.GetWorkspaceRoot(), policies));
            if (IsDisposed || Disposing) return;
            ResetProjectSession(fresh, false);
            _savedProfileFingerprint = ProfileFingerprint();
            AppendLog("[PROJECT] New project created; previous operational evidence and saved profiles retained. Auto Deploy OFF.");
        }
        catch (Exception ex) { MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "New Project failed", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { _pageActionRunning = false; if (!IsDisposed && !Disposing) UpdateNavigationState(); }
    }

    private void ResetProjectSession(DeploymentProfile next, bool locked) => ResetProjectSessionCore(next, locked, render: true);

    private void ResetProjectSessionCore(DeploymentProfile next, bool locked, bool render, bool clearLog = true, bool retainSelection = false)
        => ProjectSessionReset(next, locked, render, clearLog, retainSelection);

    // All entry points use this boundary. Only durable user settings, history,
    // recovery evidence and validated on-disk caches outlive a project session.
    private void ProjectSessionReset(DeploymentProfile next, bool locked, bool render, bool clearLog, bool retainSelection)
    {
        if (_projectResetting || _operationRunning || _autoDeployRunning || _dependencySyncRunning ||
            _navigationInProgress || _utilityMutationRunning || HasActiveUtilityWork || !_deployment.CanRetireProjectSession)
            throw new InvalidOperationException("Finish or cancel active work before switching the project session.");
        if (ReferenceEquals(next, _profile))
            throw new InvalidOperationException("A new project session requires a fresh profile object.");
        if (!DrainSettingsSaves())
            throw new IOException("Pending settings writes must finish before switching projects.");

        var selection = (_selectedProjectPath, _savedProfileFingerprint, _savedProfileFileHash, _savedIisBinding, _loadedProjectProfile);
        var previousPage = _pageIndex;
        var retainedRecovery = retainSelection && _projectOutcomeIsCurrent && _persistentState.RequiresRecoveryReview;
        var disposedPage = false;
        var replaced = false;
        _projectResetting = true;
        try
        {
            // Cancel request identities before disposing views. Workers own their
            // CTS disposal; no cancellation or journal is forcibly resolved.
            InvalidateSqlAdvisory();
            _deployment.CancelSourceInventoryPrefetch();
            InvalidateNavigationSourceReadiness();
            CancelBackgroundVerification();
            CancelEnvironmentScan();
            CancelIisPageReads();
            _environmentPrefetchAttempt = null;
            DisposeContentControls();
            disposedPage = true;
            // Disposal/Leave may have queued one final edit for the OLD profile.
            if (!DrainSettingsSaves())
                throw new IOException("Outgoing project settings are still being saved; retry the switch.");
            CloseIndependentUtilities();
            if (_dashboardWindow is { IsDisposed: false }) _dashboardWindow.Close();
            if (_liveLogWindow is { IsDisposed: false }) _liveLogWindow.Close();
            if (_noticeWindow is { IsDisposed: false }) _noticeWindow.Close();
            _dashboardWindow = null;
            _liveLogWindow = null; _liveLogPath = null;
            _noticeWindow = null; _noticeHistoryText = null;

            var previous = _profile;
            previous.SqlPassword = "";
            previous.SqlCredentialConfigured = false;
            previous.SqlFullDeployConnectionString = null;
            previous.RemotePassword = "";
            next.SqlPassword = "";
            next.SqlCredentialConfigured = false;
            next.SqlFullDeployConnectionString = null;
            next.RemotePassword = "";
            _sql.Connections.Invalidate(previous, "Project session retired");
            RetireProjectHealthMonitor();

            // Old command runners retain their original identity and disk log;
            // fresh services have no previous attempt, staging, SQL or rollback state.
            AdvanceProjectSession(clearLog);
            _profile = next;
            CreateFreshProjectServices();
            replaced = true;
            RefreshSoftwareOperationPolicy();
            _standardBuildStrategy = TechnologyBuildStrategy.DotNetPublish;
            _sourceLocked = locked;
            _sourcePresenterFresh = null;
            _explicitCompileEntry = null;
            _directCompileResultKey = null;
            _directCompileResult = "Ready to compile";
            _directCompileResultColor = Color.DimGray;
            _confirmedSqliteInstall = null;
            _databaseStageRequested = false;
            _verifiedIisTarget = null;
            _iisPageInventoryTask = null;
            _iisPageReadLifetime = null;
            _environmentCheckedAt = _laterChecksCompletedAt = _iisTargetCheckedAt = _locationCheckedAt = 0;
            _selectedProjectPath = retainSelection ? selection._selectedProjectPath : null;
            _loadedProjectProfile = retainSelection && selection._loadedProjectProfile;
            _iisUtilityReturnPage = null;
            _prerequisiteUtilityReturnPage = null;
            _savedProfileFingerprint = retainSelection ? selection._savedProfileFingerprint : null;
            _savedProfileFileHash = retainSelection ? selection._savedProfileFileHash : null;
            _savedIisBinding = retainSelection ? selection._savedIisBinding : null;
            _autoDeployAllowed = false;
            _showFullSqlAfterAuto = false;
            _sqlResetAttempted = false;
            _deploymentCancelConfirmationOpen = false;
            _deploymentCts?.Cancel(); _deploymentCts?.Dispose(); _deploymentCts = null;
            _autoDeployCts?.Cancel(); _autoDeployCts?.Dispose(); _autoDeployCts = null;
            _sql.Connections.Invalidate(_profile, "New project session — verification required");
            _healthMonitor.ResetForProfile(_profile);
            _deployment.ResetPerformanceSnapshot();
            _offlineDependenciesReady = false;
            _offlineDependenciesDetail = "Not checked";
            _scanCompleted = false;
            _verifiedLocation = null;
            _iisAutoVerified = _runtimesAutoVerified = _deploymentLocationAutoVerified = false;
            _iisState = new(false, "Not scanned");
            _hostingState = new(false, "Not scanned");
            _sdkState = new(false, "Not scanned");
            _nodeState = new(false, "Not scanned");
            _sqlInstances = new();
            _lastErrorReportPath = null;
            _lastSuccessfulPublishPath = null;
            _projectOutcomeIsCurrent = false;
            _persistentState.CurrentProjectHasRecordedResult = false;
            _autoSelectedSqlInstance = false;
            _deploymentStatus = retainedRecovery ? "PREVIOUS DEPLOYMENT — RECOVERY REVIEW REQUIRED" : "Not started";
            _historicalRecoveryNoticeLogged = false;
            _deploymentElapsedText = "Elapsed: 00:00:00";
            _deploymentUiWork = null;
            Interlocked.Exchange(ref _lastDeploymentLogStamp, 0);
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
            _notices.Clear();
            _pendingNotices.Clear();
            _unshownNotices = 0;
            _noticeSequence = 0;
            _lastNotifiedStatus = null;
            DismissNotice();
            AcknowledgeTrayAlert();
            ResetProjectHealthHeader();
            _activity.Text = "Ready";
            _lastLoggedPageIndex = -1;
            _lastLogStateSaveUtc = DateTime.MinValue;
        }
        finally
        {
            _projectResetting = false;
            // Do not leave a disposed presenter if an outgoing save blocked the switch.
            if (!replaced && disposedPage && !IsDisposed && !Disposing) ShowPage(previousPage);
        }
        if (render) ShowPage(0);
    }

    private void ExportSourceFromMenu()
    {
        if (!CanNavigateInteractively()) return;
        var src = _profile.SourceFolder.Trim();
        if (!Directory.Exists(src)) { MessageBox.Show(this, "Select a valid source folder first.", "Clean Source Export", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
        using var options = new CleanExportOptionsForm();
        if (options.ShowDialog(this) != DialogResult.OK) return;
        using var dialog = new SaveFileDialog { Title = "Export clean source ZIP", Filter = "ZIP archive (*.zip)|*.zip",
            FileName = SanitizeFileName(_profile.ApplicationName) + "-Last-Sources.zip" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            _pageActionRunning = true;
            UpdateNavigationState();
            ExportCleanSourceWithProgress(src, dialog.FileName, options.Exclusions);
            MessageBox.Show(this, "Clean source ZIP created successfully.\r\n" + dialog.FileName, "Clean Source Export", MessageBoxButtons.OK, MessageBoxIcon.Information);
            AppendLog("[EXPORT] Clean source ZIP: " + dialog.FileName);
        }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Clean source export"); MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Clean Source Export", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally { _pageActionRunning = false; if (!IsDisposed && !Disposing) UpdateNavigationState(); }
    }
}
