using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO.Compression;
using GenericWeb.DeploymentManager.UI.Pages;
using static GenericWeb.DeploymentManager.UI.Controls.StatusCardUi;
using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm : GwdForm
{
    private DeploymentProfile _profile = new();
    private readonly AppDataService _appData = new();
    private readonly LogService _logService;
    private DeploymentState _persistentState = new();
    private bool _operationRunning;
    private readonly CommandRunner _runner = new();
    private readonly EnvironmentService _environment;
    private readonly PrerequisiteService _prereq;
    private readonly SqlServerService _sql;
    private readonly DeploymentService _deployment;
    private readonly DeploymentHistoryService _history;
    private readonly RemoteDeploymentService _remote;
    private readonly RuntimeMetricsService _runtimeMetrics = new();
    private readonly BackgroundHealthMonitor _healthMonitor;
    private readonly NotifyIcon _trayIcon = new();
    private readonly System.Windows.Forms.Timer _trayBlinkTimer = new() { Interval = 550 };
    private readonly Icon _traySuccessIcon = CreateTrayStatusIcon(Color.ForestGreen, true);
    private readonly Icon _trayFailureIcon = CreateTrayStatusIcon(Color.Firebrick, false);
    private bool _trayBlinkVisible = true;
    private bool _trayAlertActive;
    private readonly Label _iisHealth = new() { AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(8, 8, 2, 0), Text = "○ IIS" };
    private readonly Label _sqlHealth = new() { AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(4, 8, 2, 0), Text = "○ SQL" };
    private readonly Label _httpHealth = new() { AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(4, 8, 2, 0), Text = "○ HTTP" };
    private readonly Label _healthChecked = new() { AutoSize = true, ForeColor = Color.Gray, Padding = new Padding(6, 8, 8, 0), Text = "Checked: —" };
    private readonly Label _deploymentIndicator = new() { Dock = DockStyle.Fill, AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 2, 6, 2), ForeColor = Color.DimGray, Text = "Recorded deployment result: Not started" };
    private readonly ToolTip _healthTip = new() { AutoPopDelay = 20000, InitialDelay = 350, ReshowDelay = 100 };
    private readonly System.Windows.Forms.Timer _runtimeMetricsTimer = new() { Interval = 5000 };
    private Task<RuntimeMetricSample>? _runtimeMetricsPending;
    private bool _runtimeMetricsClosing;
    private readonly Label _resourceUsage = new() { AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(8, 8, 8, 0), Text = "CPU/RAM: sampling..." };
    // Persistent settings are coalesced on the UI thread, not written for each
    // TextChanged character. Flush before a page's controls are disposed.
    private readonly System.Windows.Forms.Timer _settingsSaveTimer = new() { Interval = 650 };
    private readonly Dictionary<string, (long Order, Action Save)> _deferredSettingsSaves = new(StringComparer.Ordinal);
    private readonly OrderedSettingsWriter _settingsWriter = new();
    private long _settingsWriteOrder;


    private readonly List<Button> _stepLabels = new();
    private readonly FlowLayoutPanel _stepPanel = new();
    private readonly Panel _content = new();
    private readonly Button _back = new() { Text = "< Back", Width = 135, Height = 40 };
    private readonly Button _next = new() { Text = "Next >", Width = 135, Height = 40 };
    private readonly Button _autoDeploy = new() { Text = "Auto Deploy", Width = 145, Height = 40 };
    private bool _autoDeployRunning;
    private bool _offlineDependenciesReady;
    private bool _dependencySyncRunning;
    private string _offlineDependenciesDetail = "Not checked";
    private readonly Label _pageTitle = new() { AutoSize = true, Font = GwdUi.Heading };
    private readonly Label _pageDescription = new() { AutoSize = true, MaximumSize = new Size(820, 0), ForeColor = Color.DimGray };
    private readonly Label _stepIndicator = new() { AutoSize = true, ForeColor = Color.DimGray, Font = GwdUi.Small };
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = GwdUi.Mono };
    private readonly ProgressBar _progress = new() { Dock = DockStyle.Bottom, Height = 16 };
    private readonly Label _activity = new() { AutoSize = false, Dock = DockStyle.Fill, Height = 36, Padding = new Padding(8, 0, 8, 0), TextAlign = ContentAlignment.MiddleLeft, ForeColor = Color.DimGray, Text = "Ready" };

    private CheckBox? _lockSourceAction;
    private bool _sourceLocked;
    private TechnologyBuildStrategy _standardBuildStrategy=TechnologyBuildStrategy.DotNetPublish;
    private bool BrowserWorkflow => _standardBuildStrategy is TechnologyBuildStrategy.StaticCopy or TechnologyBuildStrategy.NpmBrowserBuild;
    private bool ClassicWorkflow => _standardBuildStrategy is TechnologyBuildStrategy.ClassicMsBuild or TechnologyBuildStrategy.ClassicWebSiteCompiler;
    private bool UsesModernDotNet => !BrowserWorkflow&&!ClassicWorkflow;
    private bool SimpleIisCopyMode => UsesModernDotNet && BuildDependencyModes.IsSimpleIisMode(_profile.BuildMode);
    private bool StandardModeAllowed => BuildDependencyModes.IsSelectableMode(_profile.BuildMode) &&
        (UsesModernDotNet || _profile.BuildMode is ("Fast Local Test" or "Full IIS Deploy")) &&
        (!SimpleIisCopyMode || (!IsRemoteTarget && _profile.DeploymentLayout == "Single Folder"));
    private bool BrowserDatabaseAllowed => !BrowserWorkflow||_profile.BuildMode=="Fast Local Test"||_profile.DatabaseMode==DatabaseContract.None;
    private bool ClassicDatabaseAllowed => !ClassicWorkflow||_profile.BuildMode=="Fast Local Test"||
        !DatabaseContract.NeedsSql(_profile)||(_profile.UseWindowsAuthentication&&SqlServerService.LocalSaRecoveryInstance(_profile.SqlInstance) is not null);
    private bool TechnologyDatabaseAllowed => BrowserDatabaseAllowed&&ClassicDatabaseAllowed;
    private void ApplyWorkflowTechnology(SourcePreview preview)
    {
        _standardBuildStrategy=preview.PackagePlan is {CanPrepare:true} plan
            ?plan.Strategy:TechnologyBuildStrategy.DotNetPublish;
    }
    private int _pageIndex;
    private int _renderedPageIndex = -1;
    private bool _navigationInProgress;
    private bool _pageActionRunning;
    private EnvironmentScanView? _scanView;
    private int _lastLoggedPageIndex = -1;
    private bool _scanCompleted;
    private PrerequisiteState _iisState = new(false, "Not scanned");
    private PrerequisiteState _hostingState = new(false, "Not scanned");
    private PrerequisiteState _sdkState = new(false, "Not scanned");
    private PrerequisiteState _nodeState = new(false, "Not scanned");
    private List<SqlInstanceInfo> _sqlInstances = new();
    private bool _sqlAdminConnectionVerified => _sql.Connections.State(_profile).Verified;
    private bool _databaseConnectionVerified => _sqlAdminConnectionVerified && !string.IsNullOrWhiteSpace(_profile.DatabaseName);
    private bool _iisAutoVerified;
    private IisCheckKey? _verifiedIisTarget;
    private long _iisTargetCheckedAt;
    private Task? _iisPageInventoryTask;
    private sealed record IisCheckKey(EnvironmentCheckKey Environment, LocationCheckKey Location, string HealthPath);
    private IisCheckKey CurrentIisKey() => new(CurrentEnvironmentKey(), CurrentLocationKey(), _profile.HealthPath);
    private bool FreshIisTarget => _iisAutoVerified && _verifiedIisTarget == CurrentIisKey() &&
        Environment.TickCount64 - _iisTargetCheckedAt < 120000;
    private bool _runtimesAutoVerified;
    private bool _sqlDatabaseAutoVerified => _databaseConnectionVerified;
    private bool _deploymentLocationAutoVerified;
    private CancellationTokenSource? _backgroundVerifyCts;
    private readonly SemaphoreSlim _environmentScanSlots = new(1, 1);
    private CancellationTokenSource? _environmentScanCts;
    private Task? _environmentScanTask;
    private EnvironmentCheckKey? _environmentScanKey;
    private LaterCheckKey? _environmentPrefetchAttempt;
    private LaterCheckKey? _activeLaterCheck;
    private Task? _backgroundVerifyTask;
    private Task? _backgroundSqlTask;
    private long _laterChecksCompletedAt;
    private long _locationCheckedAt;
    private LocationCheckKey? _verifiedLocation;
    private sealed record LocationCheckKey(string Application, string Hosting, string Deployment, string Backup,
        string Source, string Prepared, string BuildMode, string TargetMode, string Site, string Pool, int Port,
        string HostHeader, string Layout, bool DefaultSite, string BindingIp, string Authentication, string SiteSelection, string DataRoot, string AppBackup, string RecoveryBackup, string DbBackup, string Repository, string Workspace);
    private LocationCheckKey CurrentLocationKey() => new(_profile.ApplicationName, _profile.HostingRoot, _profile.DeploymentRoot,
        _profile.BackupRoot, _profile.SourceFolder, _profile.ReadyPublishFolder, _profile.BuildMode, _profile.TargetMode,
        _profile.SiteName, _profile.AppPoolName, _profile.HttpPort, _profile.HostHeader, _profile.DeploymentLayout, _profile.UseDefaultIisWebsite, _profile.IisBindingIp, _profile.IisAuthenticationMode, _profile.IisSiteSelection,
        _profile.PersistentDataRoot, _profile.ApplicationBackupRoot, _profile.RecoveryBackupRoot, _profile.DatabaseBackupRoot, _profile.DeploymentRepositoryFolder, _profile.WorkspaceRoot);
    private sealed record LaterCheckKey(DeploymentProfile Owner, EnvironmentCheckKey Environment, LocationCheckKey Location,
        string SqlFingerprint, string InstallerRoot, string SqlVersion);
    private LaterCheckKey CurrentLaterKey() => new(_profile, CurrentEnvironmentKey(), CurrentLocationKey(),
        _sql.Connections.Fingerprint(_profile), _profile.InstallerCacheFolder, _profile.SqlExpressVersion);
    private bool FreshEnvironment => _scanCompleted && _environmentScanKey == CurrentEnvironmentKey() &&
        Environment.TickCount64 - _environmentCheckedAt < 120000;
    private bool FreshSql => _sql.Connections.HasRecentSuccessfulSql(_profile, TimeSpan.FromMinutes(2));
    private bool FreshLocation => _deploymentLocationAutoVerified && _verifiedLocation == CurrentLocationKey() &&
        Environment.TickCount64 - _locationCheckedAt < 120000;
    private long _environmentCheckedAt;
    private sealed record EnvironmentCheckKey(string Mode, string Source, string Prepared, string TargetMode, string TargetHost, int Major, bool Node, string DatabaseMode,TechnologyBuildStrategy Strategy);
    private EnvironmentCheckKey CurrentEnvironmentKey() => new(_profile.BuildMode, _profile.SourceFolder,
        _profile.ReadyPublishFolder, _profile.TargetMode, _profile.TargetHost, _profile.TargetFrameworkMajor, _profile.RequiresNode, _profile.DatabaseMode,_standardBuildStrategy);
    // Navigation consumes only the latest source readiness snapshot. Actual deploy
    // and Next validation still perform their original authoritative checks.
    private (bool Prepared, string Folder)? _navigationSourceKey;
    private bool _navigationSourceReady;
    private CancellationTokenSource? _navigationProbeCts;
    private string? _lastErrorReportPath;
    private const string InterruptedDeploymentStatus = "PREVIOUS DEPLOYMENT INTERRUPTED — RECOVERY UNVERIFIED";
    private string _deploymentStatus = "Not started";
    private string? _lastSuccessfulPublishPath;
    private string _deploymentElapsedText = "Elapsed: 00:00:00";
    private DeploymentWorkProgress? _deploymentUiWork;
    private long _lastDeploymentLogStamp;
    private LogViewMode _logViewMode = LogViewMode.Normal;
    private readonly List<(DateTime At, string Line)> _uiLogLines = new();
    private const int MaxPendingUiLogLines = 2_048;
    private const int MaxUiLogLinesPerFlush = 256;
    private const int MaxUiLineChars = 4_096;
    private const int MaxUiBatchChars = 64_000;
    private const int MaxUiHistoryChars = 1_000_000;
    private int _uiLogChars;
    private readonly object _pendingUiLogSync = new();
    private readonly Queue<(DateTime At, string Line)> _pendingUiLogLines = new();
    private readonly System.Windows.Forms.Timer _uiLogFlushTimer = new() { Interval = 100 };
    private int _droppedUiLogLines;
    private volatile bool _acceptUiLogLines = true;
    private ReviewStageView? _reviewView;
    private DeploymentLocationView? _locationView;
    private CancellationTokenSource? _deploymentCts;
    private bool _deploymentCancelConfirmationOpen;
    private CancellationTokenSource? _autoDeployCts;
    private string ProfilesFolder => _appData.Profiles;

    private bool _ownedResourcesReleased;
    private readonly IisLiveInventory? _liveIisInventory;

    public WizardForm() : this(startBackgroundHealth: true) { }

    // The isolated Windows owner fixture exercises disposal without host probes.
    private WizardForm(bool startBackgroundHealth) : this(startBackgroundHealth, null) { }

    internal WizardForm(IisLiveInventory inventory) : this(true, inventory) { }

    private WizardForm(bool startBackgroundHealth, IisLiveInventory? inventory)
    {
        _liveIisInventory = inventory ?? (startBackgroundHealth ? new IisLiveInventory(_appData.Root) : null);
        _liveIisInventory?.Start();
        _logService = new LogService(_appData);
        _persistentState = _appData.LoadState();
        _projectOutcomeIsCurrent = _persistentState.CurrentProjectHasRecordedResult;
        _deploymentStatus = !_projectOutcomeIsCurrent
            ? "Not started"
            : _persistentState.LastResult switch
        {
            "RecoveryFailed" => "PREVIOUS DEPLOYMENT — RECOVERY FAILED",
            // A persisted InProgress result survives a crash and is not proof of a clean start.
            "InProgress" => InterruptedDeploymentStatus,
            "Failed" when _persistentState.LastAttemptRejectedBeforeMutation => "PREVIOUS DEPLOYMENT REJECTED — NO IIS OR HOSTED FILE MUTATION",
            "Cancelled" when _persistentState.LastAttemptRejectedBeforeMutation => "PREVIOUS DEPLOYMENT CANCELLED — NO IIS OR HOSTED FILE MUTATION",
            "Failed" => "PREVIOUS DEPLOYMENT UNSUCCESSFUL",
            "Cancelled" => "PREVIOUS DEPLOYMENT CANCELLED",
            "Successful" => "PREVIOUS DEPLOYMENT SUCCESSFUL — Runtime: " + (_persistentState.LastRuntimeVerification == "VERIFIED" ? "LEGACY_VERIFIED (scope unknown)" : _persistentState.LastRuntimeVerification),
            _ => "Not started"
        };
        _environment = new EnvironmentService(_runner);
        _prereq = new PrerequisiteService(_runner);
        _sql = new SqlServerService(_runner, _prereq);
        _deployment = new DeploymentService(_runner, _sql, _appData);
        _history = new DeploymentHistoryService();
        _remote = new RemoteDeploymentService(_runner, _prereq);
        _healthMonitor = new BackgroundHealthMonitor(_environment, _sql, _profile,
            () => _appData.GetSettings() is { IsReadOnlyFallback: false, AdvancedHealthCheck: true });
        _profile.InstallerCacheFolder = _appData.GetInstallerCacheFolder();
        _profile.DeploymentRepositoryFolder = _appData.GetDeploymentRepositoryFolder();
        _profile.WorkspaceRoot = _appData.GetWorkspaceRoot();
        _profile.InstallerCacheFolder = Path.Combine(_profile.DeploymentRepositoryFolder, "Installers");
        // V40: the selected dependency mode is authoritative and persists across page rebuilds/restarts.
        _dependencyModes = _appData.GetBuildDependencyModes();
        _profile.DependencyResolutionMode = _dependencyModes.ForBuild(_profile.BuildMode);
        _profile.OfflineBuild = string.Equals(_profile.DependencyResolutionMode, "Offline Only", StringComparison.OrdinalIgnoreCase);
        var identity = _identitySettingsBaseline = _appData.GetDeploymentIdentitySettings();
        _profile.ApplicationName = identity.ApplicationName;
        _profile.SiteName = identity.SiteName;
        _profile.AppPoolName = identity.SiteName;
        _profile.DatabaseName = identity.DatabaseName;
        var savedRemote = _appData.GetRemoteCredential();
        if (savedRemote.Remember)
        {
            // Remembered remote credentials do not select a remote deployment target.
            _profile.RemoteUserName = savedRemote.UserName;
            _profile.RemotePassword = savedRemote.Password;
        }
        var hostingSettings = _hostingSettingsBaseline = _appData.GetHostingSettings();
        _profile.HostingRoot = NormalizeAutoHostingRoot(hostingSettings.HostingRoot, identity.ApplicationName);
        _profile.DeploymentLayout = hostingSettings.DeploymentLayout;
        _profile.CleanupPreviousDeployments = hostingSettings.CleanupPreviousDeployments;
        _profile.UseDefaultIisWebsite = hostingSettings.UseDefaultIisWebsite;
        RefreshSoftwareOperationPolicy();
        // Legacy default-root registry settings are not permission to publish
        // a new project into the shared root. Saved project profiles are loaded separately.
        if (_profile.UseDefaultIisWebsite)
        {
            _profile.UseDefaultIisWebsite = false;
            _profile.HostingRoot = IisHostingPathPolicy.Suggest(_profile.ApplicationName);
            _profile.DeploymentLayout = "Single Folder";
            _profile.HttpPort = 80;
            _profile.HostHeader = string.Empty;
        }
        _runner.Output += AppendLog;

        Text = $"Generic Web Deployment Manager {ProductInfo.DisplayVersion} — Unified Diagnostics & Smart Settings";
        Width = 1280;
        Height = 860;
        MinimumSize = new Size(800, 480);
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = FormWindowState.Maximized;
        GwdUi.ConfigureForm(this);

        BuildShell();
        _settingsSaveTimer.Tick += (_, _) => FlushDeferredSettingsSaves();
        _uiLogFlushTimer.Tick += (_, _) => FlushPendingUiLogLines();
        _uiLogFlushTimer.Start();
        _trayIcon.Icon = Icon ?? SystemIcons.Application;
        _trayIcon.Text = "GWD — Ready";
        _trayIcon.Visible = true;
        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            AcknowledgeTrayAlert();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Show();
            Activate();
        };
        _trayBlinkTimer.Tick += (_, _) =>
        {
            if (!_trayAlertActive) return;
            _trayBlinkVisible = !_trayBlinkVisible;
            _trayIcon.Icon = _trayBlinkVisible ? (_persistentState.LastResult == "Successful" ? _traySuccessIcon : _trayFailureIcon) : (Icon ?? SystemIcons.Application);
        };
        _runtimeMetricsTimer.Tick += async (_, _) =>
        {
            RefreshProjectBindingCaption();
            await UpdateRuntimeMetricsAsync();
        };
        _cleanupSchedule.Tick += (_, _) => StartV345Cleanup();
        Shown += (_, _) => { _cleanupSchedule.Start(); StartV345Cleanup(); };
        Disposed += (_, _) => { _cleanupSchedule.Dispose(); _v345CleanupCancellation?.Cancel(); };
        Shown += async (_, _) =>
        {
            if (_runtimeMetricsClosing) return;
            _runtimeMetricsTimer.Start();
            await UpdateRuntimeMetricsAsync();
        };
        Disposed += (_, _) => ReleaseOwnedResources();
        FormClosing += WizardForm_FormClosing;
        Shown += (_, _) =>
        {
            UpdateNavigationState();
            var status = _appData.GetSettingsAccessStatus();
            if (status.Warning is string warning)
                MessageBox.Show(this, warning, "Settings read-only", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };
        Disposed += (_, _) => InvalidateSqlAdvisory();
        _healthMonitor.Updated += OnHealthUpdated;
        if (startBackgroundHealth) _healthMonitor.Start();
        ShowPage(0);
        AppendLog($"Deployment Manager {ProductInfo.DisplayVersion} started. GUI and headless CLI share the deployment services. Persistent state: {_appData.StateFile}");
        AppendLog("Deployment history: " + _history.Root);
        AppendLog("Deployment Repository: " + _profile.DeploymentRepositoryFolder);
        AppendLog("Stable Build Workspace Root: " + _profile.WorkspaceRoot);
        if (_persistentState.LastResult == "InProgress")
            AppendLog("[RECOVERY] Previous deployment has no recorded final result. Verify IIS states, recovery markers, owned backups and HTTP health before retrying. No markers or backups were cleared.");
    }

    private void OnHealthUpdated(HealthSnapshot snapshot)
    {
        if (IsDisposed || Disposing || !IsHandleCreated || _visualResourcesStopped) return;
        try
        {
            BeginInvoke((Action)(() =>
            {
                // A scheduled health callback can arrive after the form closes.
                if (IsDisposed || Disposing || _visualResourcesStopped || !_healthMonitor.IsCurrent(snapshot)) return;
                if (_profile.BuildMode == "Fast Local Test" || SimpleIisCopyMode)
                {
                    _iisHealth.Text = SimpleIisCopyMode ? "IIS: checked at copy" : "IIS: not required"; _sqlHealth.Text = "SQL: not required"; _httpHealth.Text = "HTTP: not checked";
                    _iisHealth.ForeColor = _sqlHealth.ForeColor = _httpHealth.ForeColor = Color.DimGray;
                    _healthChecked.Text = SimpleIisCopyMode ? "Direct file transfer — no background probes" : "Compile Only — no deployment health checks";
                    foreach (var label in new[] { _iisHealth, _sqlHealth, _httpHealth, _healthChecked })
                        _healthTip.SetToolTip(label, "Setup and diagnostics are available in Utilities.");
                    UpdateStepIndicator();
                    return;
                }
                _iisHealth.Text = snapshot.IisInstalled ? "✓ IIS installed" : "○ IIS unverified";
                _iisHealth.ForeColor = snapshot.IisInstalled ? Color.ForestGreen : Color.DarkOrange;
                var iisDetail = snapshot.IisInstalled
                    ? $"IIS installed; {snapshot.SiteCount} site(s), {snapshot.AppPoolCount} app pool(s). Target site and release identity NOT verified."
                    : "IIS not verified/available. A SQL-only update is not an IIS health check.";
                _healthTip.SetToolTip(_iisHealth, iisDetail);

                var sqlConnected = snapshot.SqlOk == true;
                _sqlHealth.Text = sqlConnected ? "✓ SQL connected" : snapshot.SqlOk == false ? "✕ SQL unavailable" : "○ SQL unchecked";
                _sqlHealth.ForeColor = sqlConnected ? Color.ForestGreen : snapshot.SqlOk == false ? Color.Firebrick : Color.DimGray;
                _healthTip.SetToolTip(_sqlHealth, SecretRedactor.Redact(snapshot.SqlDetail) + " — SQL connection is not proof of database/schema health.");
                if (IndependentSqlWorkflow) RenderSqlAdvisoryHeader();

                var httpResponded = snapshot.HttpStatus is >= 200 and < 300;
                _httpHealth.Text = snapshot.HttpStatus is null ? "○ HTTP unchecked" : $"HTTP {snapshot.HttpStatus} (probe)";
                _httpHealth.ForeColor = snapshot.HttpStatus is null ? Color.Gray : httpResponded ? Color.DarkGreen : Color.Firebrick;
                _healthTip.SetToolTip(_httpHealth, SecretRedactor.Redact(snapshot.HttpDetail) +
                    " — A localhost HTTP response does NOT verify IIS site ownership, API/frontend version, or release identity.");
                _healthChecked.Text = snapshot.CheckedAt == default ? "Full health: not checked" : $"Checked: {snapshot.CheckedAt:HH:mm:ss}";
                static string TimeLabel(DateTime? at) => at?.ToString("HH:mm:ss") ?? "not checked";
                _healthTip.SetToolTip(_healthChecked, $"IIS: {TimeLabel(snapshot.IisCheckedAt)}; SQL: {TimeLabel(snapshot.SqlCheckedAt)}; HTTP: {TimeLabel(snapshot.HttpCheckedAt)}. Health is not deployment/recovery proof.");
                UpdateStepIndicator();
            }));
        }
        catch (InvalidOperationException) when (IsDisposed || Disposing || !IsHandleCreated) { }
        catch (ObjectDisposedException) when (IsDisposed || Disposing) { }
    }

    private bool _historicalRecoveryNoticeLogged;
    private bool _showFullSqlAfterAuto;

    private void UpdateDeploymentIndicator()
    {
        if (_deploymentIndicator.IsDisposed) return;
        // A previous project result is historical, not a failure of this target.
        // Durable attempt markers are independently checked under the IIS lease.
        if (!_projectOutcomeIsCurrent && _persistentState.RequiresRecoveryReview && !_historicalRecoveryNoticeLogged)
        {
            _historicalRecoveryNoticeLogged = true;
            AppendLog("[RECOVERY][HISTORY] Previous project review evidence retained; current target will be checked independently. No recovery marker has been cleared.");
        }
        var needsReview = _deploymentStatus.Contains("INTERRUPTED", StringComparison.OrdinalIgnoreCase)
            || _deploymentStatus.Contains("RECOVERY FAILED", StringComparison.OrdinalIgnoreCase)
            || _deploymentStatus.Contains("UNSUCCESSFUL", StringComparison.OrdinalIgnoreCase)
            || _deploymentStatus.Contains("RECOVERY REVIEW REQUIRED", StringComparison.OrdinalIgnoreCase)
            || _deploymentStatus.Contains("FAILED", StringComparison.OrdinalIgnoreCase)
            || _deploymentStatus.Contains("CANCELLED", StringComparison.OrdinalIgnoreCase);
        var rejectedBeforeMutation = _projectOutcomeIsCurrent && _persistentState.LastAttemptRejectedBeforeMutation &&
            _persistentState.LastResult is ("Failed" or "Cancelled");
        if (rejectedBeforeMutation) needsReview = _persistentState.PriorRecoveryReviewRequired;
        _deploymentIndicator.Text = needsReview
            ? (rejectedBeforeMutation ? "⚠ PRIOR RECOVERY REVIEW REQUIRED — " : "⚠ RECOVERY REVIEW REQUIRED — ") + _deploymentStatus + " (inspect IIS, markers and backups)"
            : "Recorded result: " + _deploymentStatus + " — live release identity not verified here";
        _deploymentIndicator.ForeColor = needsReview || rejectedBeforeMutation ? Color.Firebrick
            : _deploymentStatus.Contains("SUCCESSFUL", StringComparison.OrdinalIgnoreCase) ? Color.DarkGreen
            : _deploymentStatus.Contains("IN PROGRESS", StringComparison.OrdinalIgnoreCase) ? Color.RoyalBlue : Color.DimGray;
        _healthTip.SetToolTip(_deploymentIndicator, needsReview
            ? "Do not infer successful recovery from IIS status or HTTP response. Review the attempt Journal, recovery markers, backups and actual site/API/frontend state before retrying."
            : "Recorded process outcome only; check actual IIS target, HTTP endpoint and running release identity independently.");
        if (!DirectCompileOnly) _reviewView?.ShowStatus(_deploymentStatus, _deploymentIndicator.ForeColor);
        ObserveRecordedStatus(needsReview);
        UpdateDashboard();
    }

    private void BuildShell()
    {
        // Independent health/status row and full-width action footer avoid the
        // old competition for horizontal space at 125%/150% DPI.
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 246));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _stepPanel.Dock = DockStyle.Fill;
        _stepPanel.FlowDirection = FlowDirection.TopDown;
        _stepPanel.WrapContents = false;
        _stepPanel.AutoScroll = true;
        _stepPanel.BackColor = GwdUi.HighContrast ? SystemColors.Control : Color.FromArgb(223, 231, 240);
        _stepPanel.Padding = new Padding(10, 16, 10, 8);
        _stepPanel.Controls.Add(new Label { Text = "GWD / " + ProductInfo.DisplayVersion, AutoSize = true, Font = GwdUi.Section, Margin = new Padding(8, 3, 3, 8) });
        _stepPanel.Controls.Add(new Label { Text = "DEPLOYMENT WORKFLOW", AutoSize = true, Font = GwdUi.Small, Margin = new Padding(8, 5, 3, 7) });
        foreach (var step in _steps)
        {
            var label = new Button
            {
                Text = step, AccessibleName = step, TabStop = true, AutoSize = false, AutoEllipsis = true,
                Width = 212, Height = 52, Padding = new Padding(8, 3, 5, 3),
                Margin = new Padding(2, 2, 2, 4), TextAlign = ContentAlignment.MiddleLeft,
                Font = GwdUi.Body, Cursor = Cursors.Hand
            };
            var stepIndex = _stepLabels.Count;
            label.Click += (_, _) => { if (CanNavigateInteractively()) ShowPage(stepIndex); };
            _stepLabels.Add(label);
            _stepPanel.Controls.Add(label);
        }
        // The list remains indexed by stable stage ID; only sidebar order changes.
        for (var position = 0; position < StageOrder.Length; position++)
            _stepPanel.Controls.SetChildIndex(_stepLabels[StageOrder[position]], position + 2);
        // Independent, read-only inspection remains available during deploy.
        // These shortcuts are deliberately not numbered wizard stages.
        _stepPanel.Controls.Add(new Label { Text = "UTILITIES", AutoSize = true, Font = GwdUi.Small, Margin = new Padding(8, 20, 3, 7) });
        var utilityShortcuts = new List<Button>();
        void AddUtilityShortcut(string name, string caption, Action open)
        {
            var button = new Button
            {
                Name = name, Text = caption, AccessibleName = caption,
                TabStop = true, AutoSize = false, AutoEllipsis = true, Width = 212, Height = 38,
                Padding = new Padding(8, 3, 5, 3), Margin = new Padding(2, 2, 2, 4),
                TextAlign = ContentAlignment.MiddleLeft, Font = GwdUi.Body, Cursor = Cursors.Hand
            };
            button.Click += (_, _) => open();
            utilityShortcuts.Add(button);
            _stepPanel.Controls.Add(button);
        }
        AddUtilityShortcut("MainIisUtilityShortcut", "IIS Utility", OpenIisUtility);
        AddUtilityShortcut("MainSqlUtilityShortcut", "SQL Database Utility", OpenSqlDatabaseUtility);
        AddUtilityShortcut("MainLogUtilityShortcut", "Log Utility", OpenIndependentLogUtility);
        _stepPanel.ClientSizeChanged += (_, _) =>
        {
            var width = _stepPanel.ClientSize.Width - _stepPanel.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 6;
            if (width > 0) foreach (var button in _stepLabels.Concat(utilityShortcuts)) button.Width = width;
        };
        root.ClientSizeChanged += (_, _) =>
        {
            if (root.ClientSize.Width <= 0) return;
            var sidebar = Math.Clamp(root.ClientSize.Width / 5, UI.Controls.ResponsiveLayout.Pixels(this, 124),
                UI.Controls.ResponsiveLayout.Pixels(this, 246));
            if (root.ColumnStyles[0].Width != sidebar) root.ColumnStyles[0].Width = sidebar;
        };
        root.Controls.Add(_stepPanel, 0, 0);
        root.SetRowSpan(_stepPanel, 2);

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new Padding(18, 14, 18, 4) };
        right.BackColor = GwdUi.HighContrast ? SystemColors.Control : Color.FromArgb(248, 250, 252);
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.Controls.Add(BuildDashboard(), 0, 0);
        _pageTitle.Font = GwdUi.Heading;

        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 2 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(_pageTitle, 0, 0);
        _stepIndicator.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        header.Controls.Add(_stepIndicator, 1, 0);
        header.Controls.Add(_projectBindingContext, 0, 1);
        header.SetColumnSpan(_projectBindingContext, 2);

        right.Controls.Add(header, 0, 1);
        right.Controls.Add(_pageDescription, 0, 2);
        right.ClientSizeChanged += (_, _) =>
        {
            var width = Math.Max(160, right.ClientSize.Width - right.Padding.Horizontal - 16);
            _pageDescription.MaximumSize = new Size(width, 0);
            _projectBindingContext.MaximumSize = new Size(width, 0);
            _pageTitle.MaximumSize = new Size(Math.Max(140, width - _stepIndicator.PreferredSize.Width - 16), 0);
        };
        _content.Dock = DockStyle.Fill;
        // Auto-sized wizard rows can exceed the available height, especially at 125%/150% DPI.
        // Keep the footer visible and scroll the page instead of clipping/overlapping fields.
        _content.AutoScroll = true;
        _content.Padding = new Padding(0, 18, 0, 0);
        right.Controls.Add(_content, 0, 3);
        root.Controls.Add(right, 1, 0);

        // These health labels were updated by OnHealthUpdated but were never
        // parented to a visible control. Keep the recovery warning in the top
        // line, with horizontally scrollable status details below it.
        var healthBar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Padding = new Padding(12, 4, 12, 6), Margin = new Padding(0) };
        healthBar.BackColor = GwdUi.HighContrast ? SystemColors.Control : Color.FromArgb(231, 237, 244);
        healthBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        healthBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        healthBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _deploymentIndicator.AutoSize = true;
        _deploymentIndicator.AutoEllipsis = false;
        _deploymentIndicator.Dock = DockStyle.Top;
        _deploymentIndicator.Font = GwdUi.Section;
        healthBar.Controls.Add(_deploymentIndicator, 0, 0);
        healthBar.ClientSizeChanged += (_, _) =>
            _deploymentIndicator.MaximumSize = new Size(Math.Max(160, healthBar.ClientSize.Width - healthBar.Padding.Horizontal - 8), 0);
        var healthDetails = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true, AutoSize = true, Margin = new Padding(0), Padding = new Padding(3, 0, 3, 0)
        };
        healthDetails.Controls.Add(_iisHealth);
        healthDetails.Controls.Add(_sqlHealth);
        healthDetails.Controls.Add(_httpHealth);
        healthDetails.Controls.Add(_healthChecked);
        healthBar.Controls.Add(healthDetails, 0, 1);
        root.Controls.Add(healthBar, 1, 1);
        var footer = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 3, Padding = new Padding(10, 4, 10, 6) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 3; i++) footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _activity.AutoEllipsis = true;
        _activity.Dock = DockStyle.Top;
        _activity.Height = 28;
        footer.Controls.Add(_activity, 0, 0);
        _resourceUsage.Padding = new Padding(8, 2, 0, 2);
        footer.Controls.Add(_resourceUsage, 0, 1);
        footer.Controls.Add(BuildNotificationBar(), 0, 2);

        var footerButtons = new FlowLayoutPanel { Name = "MainCommandBar", AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = true, Margin = new Padding(0), Padding = new Padding(10, 4, 10, 6) };
        foreach (var button in new[] { _next, _back, _autoDeploy })
        {
            button.AutoSize = true;
            button.MinimumSize = new Size(108, 36);
            button.Padding = new Padding(8, 3, 8, 3);
        }
        footerButtons.Controls.Add(_next);
        footerButtons.Controls.Add(_back);
        var resetWizard = new Button { Text = "Start Over", AutoSize = true, MinimumSize = new Size(108, 36) };
        var startOverMenu = new ContextMenuStrip();
        resetWizard.ContextMenuStrip = startOverMenu;
        startOverMenu.Items.Add("Start Over — Clear Log", null, (_, _) => ResetWizard(clearLog: true));
        startOverMenu.Items.Add("Start Over — Keep Log", null, (_, _) => ResetWizard(clearLog: false));
        resetWizard.Click += (_, _) => { if (CanNavigateInteractively()) startOverMenu.Show(resetWizard, new Point(0, resetWizard.Height)); };
        footerButtons.Controls.Add(resetWizard);
        footerButtons.Controls.Add(_autoDeploy);
        // Only the activity/resource/notification region is resizable. The
        // main commands occupy a separate auto-sized row and cannot be hidden
        // by dragging the splitter or by a small display.
        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0) };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var footerSplit = new SplitContainer
        {
            Name = "FooterResizeSplit", AccessibleName = "Resize activity and system status panel",
            Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, FixedPanel = FixedPanel.Panel2,
            SplitterWidth = 7, Panel1MinSize = 0, Panel2MinSize = 0, Size = new Size(800, 500)
        };
        var footerColor = GwdUi.HighContrast ? SystemColors.Control : Color.FromArgb(231, 237, 244);
        footerSplit.BackColor = GwdUi.HighContrast ? SystemColors.ControlDark : Color.FromArgb(190, 205, 221);
        footerSplit.Panel2.BackColor = footerColor;
        footerButtons.BackColor = footerColor;
        footerSplit.Panel2.AutoScroll = true;
        footerSplit.Panel1.Controls.Add(root);
        footerSplit.Panel2.Controls.Add(footer);
        shell.Controls.Add(footerSplit, 0, 0);
        shell.Controls.Add(footerButtons, 0, 1);
        bool footerReady = false, positioningFooter = false;
        void PositionFooter()
        {
            if (!footerReady || positioningFooter || footerSplit.IsDisposed || footerSplit.Disposing) return;
            var available = footerSplit.ClientSize.Height - footerSplit.SplitterWidth;
            if (available < 2) return;
            var mainMin = Math.Min(UI.Controls.ResponsiveLayout.Pixels(this, 160), available / 2);
            var footerMin = Math.Min(UI.Controls.ResponsiveLayout.Pixels(this, 60), available - mainMin);
            var wanted = UI.Controls.ResponsiveLayout.Pixels(this, Math.Clamp(_persistentState.FooterPanelHeight, 60, 480));
            var distance = available - Math.Clamp(wanted, footerMin, available - mainMin);
            positioningFooter = true;
            try { if (footerSplit.SplitterDistance != distance) footerSplit.SplitterDistance = distance; }
            finally { positioningFooter = false; }
        }
        footerSplit.SizeChanged += (_, _) => PositionFooter();
        footerSplit.SplitterMoved += (_, _) =>
        {
            if (!footerReady || positioningFooter || footerSplit.IsDisposed) return;
            var height = footerSplit.ClientSize.Height - footerSplit.SplitterDistance - footerSplit.SplitterWidth;
            _persistentState.FooterPanelHeight = Math.Clamp((int)Math.Round(height * 96.0 / Math.Max(96, DeviceDpi)), 60, 480);
            PositionFooter();
        };
        Shown += (_, _) => { footerReady = true; PositionFooter(); };
        DpiChanged += (_, _) => PositionFooter();

        Controls.Add(shell);
        Controls.Add(_progress);
        _progress.AccessibleName = "Wizard position (not deployment completion)";
        var menu = new MenuStrip { Dock = DockStyle.Top };
        var fileMenu = new ToolStripMenuItem("&File");
        var newProjectMenu = new ToolStripMenuItem("New Project") { ShortcutKeys = Keys.Control | Keys.N };
        newProjectMenu.Click += async (_, _) => await NewProjectAsync();
        var saveMenu = new ToolStripMenuItem("Save Profile") { ShortcutKeys = Keys.Control | Keys.S };
        saveMenu.Click += async (_, _) => await SaveProfileFromMenuAsync();
        var loadMenu = new ToolStripMenuItem("Load Profile") { ShortcutKeys = Keys.Control | Keys.O };
        loadMenu.Click += async (_, _) => await LoadProfileFromMenuAsync();
        fileMenu.DropDownItems.Add(newProjectMenu);
        fileMenu.DropDownItems.Add(saveMenu);
        fileMenu.DropDownItems.Add(loadMenu);
        fileMenu.DropDownOpening += (_, _) => newProjectMenu.Enabled = saveMenu.Enabled = loadMenu.Enabled = CanNavigateInteractively();
        fileMenu.DropDownItems.Add(new ToolStripSeparator());
        var settingsMenu = new ToolStripMenuItem("Settings");
        settingsMenu.Click += (_, _) => OpenGlobalSettingsHub();

        fileMenu.DropDownItems.Add(settingsMenu);
        var databaseMenu = new ToolStripMenuItem("SQL Server Utility...");
        databaseMenu.Click += (_, _) => OpenSqlDatabaseUtility();
        fileMenu.DropDownItems.Add(databaseMenu);
        // Legacy application-specific UI is reachable only from validated source evidence.
        // No independent File menu entry can bypass project detection.
        menu.Items.Add(fileMenu);
        var projectMenu = new ToolStripMenuItem("&Project");
        var recentMenu = new ToolStripMenuItem("Recent Projects");
        recentMenu.DropDownOpening += (_, _) => PopulateRecentProjects(recentMenu);
        projectMenu.DropDownItems.Add(recentMenu);
        projectMenu.DropDownItems.Add(new ToolStripMenuItem("Manage Projects...", null, async (_, _) => await ManageProjectsAsync()));
        projectMenu.DropDownItems.Add(new ToolStripMenuItem("Export Profile Copy...", null, (_, _) => ExportProfileCopy()));
        projectMenu.DropDownItems.Add(new ToolStripMenuItem("Project Settings...", null, (_, _) => OpenProjectSettings()));
        projectMenu.DropDownItems.Add(new ToolStripMenuItem("Project IIS Target Settings...", null, (_, _) => OpenProjectIisTargetSettings()));
        var compileOnlyWorkspace = new ToolStripMenuItem("Compile Only Workspace…");
        compileOnlyWorkspace.Click += (_, _) => OpenCompileOnly();
        projectMenu.DropDownItems.Add(compileOnlyWorkspace);
        AddStandardFolderPublishMenu(projectMenu);
        var autoPolicy = new ToolStripMenuItem("Auto Deploy enabled") { CheckOnClick = false };
        autoPolicy.Click += (_, _) => { if (CanNavigateInteractively()) { _autoDeployAllowed = !_autoDeployAllowed; UpdateNavigationState(); } };
        projectMenu.DropDownOpening += (_, _) => { autoPolicy.Checked = _autoDeployAllowed; autoPolicy.Enabled = CanNavigateInteractively(); };
        projectMenu.DropDownItems.Add(autoPolicy);
        menu.Items.Add(projectMenu);
        var actionsMenu = new ToolStripMenuItem("&Actions");
        var cleanupMenu = new ToolStripMenuItem("Clean Previous Versions");
        cleanupMenu.Click += async (_, _) => { if (CanNavigateInteractively()) await CleanupPreviousVersionsAsync(); };
        actionsMenu.DropDownItems.Add(cleanupMenu);
        var iisMaintenanceMenu = new ToolStripMenuItem("IIS server maintenance...");
        iisMaintenanceMenu.Click += (_, _) => OpenIisUtility(serverMaintenance: true);
        actionsMenu.DropDownItems.Add(iisMaintenanceMenu);
        var deploymentCleanupMenu = new ToolStripMenuItem("Deployment Cleanup...");
        deploymentCleanupMenu.Click += async (_, _) => { if (CanNavigateInteractively()) await ShowDeploymentCleanupAsync(); };
        actionsMenu.DropDownItems.Add(deploymentCleanupMenu);
        menu.Items.Add(actionsMenu);
        var utilitiesMenu = new ToolStripMenuItem("&Utilities");
        utilitiesMenu.DropDownItems.Add(new ToolStripMenuItem("IIS Utility...", null, (_, _) => OpenIisUtility()));
        utilitiesMenu.DropDownItems.Add(new ToolStripMenuItem("Website Portal...", null, (_, _) => OpenWebsitePortal()));
        utilitiesMenu.DropDownItems.Add(new ToolStripMenuItem("Project IIS Target Settings...", null, (_, _) => OpenProjectIisTargetSettings()));
        utilitiesMenu.DropDownItems.Add(new ToolStripMenuItem("Prerequisite Utility...", null, (_, _) => OpenPrerequisiteUtility()));
        utilitiesMenu.DropDownItems.Add(new ToolStripMenuItem("SQL Database Utility...", null, (_, _) => OpenSqlDatabaseUtility()));
        utilitiesMenu.DropDownItems.Add(new ToolStripMenuItem("Log Utility...", null, (_, _) => OpenIndependentLogUtility()));
        utilitiesMenu.DropDownItems.Add(new ToolStripMenuItem("Advanced database setup...", null, (_, _) => OpenAdvancedDatabaseStage()));
        menu.Items.Add(utilitiesMenu);
        actionsMenu.DropDownItems.Add(new ToolStripSeparator());
        var lockSourceMenu = new ToolStripMenuItem("Lock Source") { CheckOnClick = false };
        lockSourceMenu.Click += (_, _) =>
        {
            if (!CanNavigateInteractively()) return;
            _sourceLocked = !_sourceLocked;
            if (_lockSourceAction is { IsDisposed: false } control) control.Checked = _sourceLocked;
            lockSourceMenu.Checked = _sourceLocked;
        };
        actionsMenu.DropDownItems.Add(lockSourceMenu);
        actionsMenu.DropDownOpening += (_, _) => lockSourceMenu.Checked = _sourceLocked;
        var exportSourceMenu = new ToolStripMenuItem("Export Clean Source ZIP");
        exportSourceMenu.Click += (_, _) => ExportSourceFromMenu();
        actionsMenu.DropDownItems.Add(exportSourceMenu);
        var diagnosticsMenu = new ToolStripMenuItem("Diagnostics Center");
        diagnosticsMenu.Click += (_, _) => OpenDiagnostics();
        actionsMenu.DropDownItems.Add(diagnosticsMenu);
        var resetDiagnosticsMenu = new ToolStripMenuItem("Clear All Logs && Diagnostics...");
        resetDiagnosticsMenu.Click += async (_, _) => await ResetDiagnosticHistoryAsync();
        actionsMenu.DropDownItems.Add(resetDiagnosticsMenu);
        actionsMenu.DropDownOpening += (_, _) => resetDiagnosticsMenu.Enabled = CanNavigateInteractively();
        actionsMenu.DropDownItems.Add(new ToolStripSeparator());
        var emailNotificationsMenu = new ToolStripMenuItem("Email Notifications...");
        emailNotificationsMenu.Click += (_, _) =>
        {
            if (!CanNavigateInteractively())
            {
                MessageBox.Show(this, "Stop the current operation before editing Email Notifications.");
                return;
            }
            try
            {
                using var dialog = new EmailNotificationSettingsForm();
                dialog.ShowDialog(this);
            }
            catch (Exception)
            {
                MessageBox.Show(this, "Email notification settings could not be opened. Check the Windows user credential store.", "Email Notifications", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        actionsMenu.DropDownItems.Add(emailNotificationsMenu);
        var dependenciesMenu = new ToolStripMenuItem("&Dependencies");
        dependenciesMenu.DropDownItems.Add(new ToolStripMenuItem("Status...", null, (_, _) => OpenDependencyCenter()));
        dependenciesMenu.DropDownItems.Add(new ToolStripSeparator());
        dependenciesMenu.DropDownItems.Add(new ToolStripMenuItem("Sync Missing Online Once...", null, (_, _) => OpenDependencyCenter(1)));
        dependenciesMenu.DropDownItems.Add(new ToolStripMenuItem("Test Offline Build...", null, (_, _) => OpenDependencyCenter(2)));
        menu.Items.Add(dependenciesMenu);
        AddReviewBackupMenu(menu);
        var logMenu = new ToolStripMenuItem("&Log");
        logMenu.DropDownItems.Add(new ToolStripMenuItem("Live Log", null, (_, _) => OpenIndependentLogUtility()) { ShortcutKeys = Keys.Control | Keys.L });
        logMenu.DropDownItems.Add(new ToolStripSeparator());
        var logModes = Enum.GetValues<LogViewMode>().Select(mode =>
        {
            var item = new ToolStripMenuItem(mode.ToString()) { CheckOnClick = false };
            item.Click += (_, _) => { _logViewMode = mode; RenderVisibleLog(); };
            return (Mode: mode, Item: item);
        }).ToArray();
        foreach (var (_, item) in logModes) logMenu.DropDownItems.Add(item);
        logMenu.DropDownOpening += (_, _) =>
        {
            foreach (var (mode, item) in logModes) item.Checked = mode == _logViewMode;
        };
        AddPerformanceBaselineMenu(logMenu);
        menu.Items.Add(logMenu);
        var viewMenu = new ToolStripMenuItem("&View");
        viewMenu.DropDownItems.Add(new ToolStripMenuItem("Deployment Status & Evidence...", null, (_, _) => OpenDashboardEvidence()));
        var openSiteMenu = new ToolStripMenuItem("Open deployed site", null, (_, _) => OpenCurrentDeployedSite());
        var openFolderMenu = new ToolStripMenuItem("Open hosted folder", null, (_, _) => OpenCurrentHostedFolder());
        viewMenu.DropDownItems.Add(openSiteMenu);
        viewMenu.DropDownItems.Add(openFolderMenu);
        viewMenu.DropDownOpening += (_, _) => openSiteMenu.Enabled = openFolderMenu.Enabled = CanOpenReviewTarget();
        viewMenu.DropDownItems.Add(new ToolStripMenuItem("Diagnostics Center", null, (_, _) => OpenDiagnostics()) { ShortcutKeys = Keys.Control | Keys.Shift | Keys.D });
        viewMenu.DropDownItems.Add(new ToolStripMenuItem("Deployment History", null, (_, _) => OpenHistory()) { ShortcutKeys = Keys.Control | Keys.Shift | Keys.H });
        viewMenu.DropDownItems.Add(new ToolStripMenuItem("Notifications", null, (_, _) => OpenNotifications()) { ShortcutKeys = Keys.Control | Keys.Shift | Keys.N });
        menu.Items.Add(viewMenu);
        MainMenuStrip = menu;
        Controls.Add(menu);
        GwdUi.StyleTree(shell);
        GwdUi.StyleTree(menu);
        GwdUi.ButtonStyle(_next, primary: true);
        UpdateDeploymentIndicator();


        _back.Click += (_, _) => { if (CanNavigateInteractively() && _pageIndex > 0) { if (PrerequisiteUtilityOpen) ReturnFromPrerequisiteUtility(); else if (IisUtilityOpen) ReturnFromIisUtility(); else ShowPage(AdjacentStage(_pageIndex, -1)); } };
        _next.Click += async (_, _) => await NextAsync();
        _autoDeploy.Click += async (_, _) =>
        {
            if (_autoDeployRunning)
            {
                // Once automatic navigation enters DeployAsync, cancellation
                // belongs to the actual deployment token and confirmation.
                if (_operationRunning && _pageIndex == _steps.Length - 1)
                {
                    RequestDeploymentCancellation();
                    return;
                }
                _autoDeployCts?.Cancel();
                _autoDeploy.Text = "Cancelling Deploy...";
                _autoDeploy.Enabled = false;
                _activity.Text = "Cancelling automatic deployment...";
                AppendLog("[AUTO] Cancellation requested by user.");
                return;
            }
            await AutoDeployAsync();
        };
    }

    private async Task UpdateRuntimeMetricsAsync()
    {
        if (_runtimeMetricsClosing || IsDisposed || Disposing || _runtimeMetricsPending is not null) return;
        var pending = Task.Run(_runtimeMetrics.Sample);
        _runtimeMetricsPending = pending;
        try
        {
            var sample = await pending;
            if (_runtimeMetricsClosing || IsDisposed || Disposing) return;
            if (!ReferenceEquals(sample, _runtimeMetrics.GetLatestSample()))
            {
                _resourceUsage.Text = "CPU/RAM sampling unavailable";
                _resourceUsage.ForeColor = Color.DimGray;
                return;
            }
            _resourceUsage.Text = sample.ToDisplayText();
            _resourceUsage.ForeColor = sample.WorkingSetBytes > 768L * 1024 * 1024 ? Color.Firebrick : (sample.WorkingSetBytes > 384L * 1024 * 1024 ? Color.DarkOrange : Color.DimGray);
        }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Runtime metrics worker"); }
        finally { if (ReferenceEquals(_runtimeMetricsPending, pending)) _runtimeMetricsPending = null; }
    }

    private void StopRuntimeMetrics()
    {
        if (_runtimeMetricsClosing) return;
        _runtimeMetricsClosing = true;
        _runtimeMetricsTimer.Stop();
        _runtimeMetricsTimer.Dispose();
        var pending = _runtimeMetricsPending;
        if (pending is null || pending.IsCompleted) _runtimeMetrics.Dispose();
        else _ = pending.ContinueWith(_ => _runtimeMetrics.Dispose(), TaskScheduler.Default);
    }

    private async Task CleanupPreviousVersionsAsync()
    {
        if (_operationRunning || _autoDeployRunning)
        {
            MessageBox.Show(this, "ابتدا عملیات استقرار جاری را متوقف کنید.", "پاکسازی", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Only direct children of the configured IIS hosting root are eligible.
        var root = string.IsNullOrWhiteSpace(_profile.HostingRoot) ? @"C:\inetpub" : _profile.HostingRoot;
        try
        {
            root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(root)).TrimEnd(Path.DirectorySeparatorChar);
            if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("مسیر اصلی یک لینک یا Reparse Point است.");
            var candidates = Directory.EnumerateDirectories(root, "wwwroot.gwd-previous-*", SearchOption.TopDirectoryOnly)
                .Where(p => Path.GetFileName(p).StartsWith("wwwroot.gwd-previous-", StringComparison.OrdinalIgnoreCase))
                .Where(p => (File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0)
                .ToArray();
            if (candidates.Length == 0)
            {
                MessageBox.Show(this, "هیچ نسخه قدیمی قابل پاکسازی پیدا نشد.", "پاکسازی");
                return;
            }

            // Refuse to delete a folder currently configured as this IIS site's physical path.
            var active = await _deployment.GetSitePhysicalPathAsync(_profile, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(active))
            {
                var activePath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(active)).TrimEnd(Path.DirectorySeparatorChar);
                candidates = candidates.Where(p => !string.Equals(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar), activePath, StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            if (candidates.Length == 0) throw new IOException("تمام مسیرهای پیدا شده در حال استفاده هستند.");

            var answer = MessageBox.Show(this,
                $"تعداد {candidates.Length} پوشه نسخه قدیمی در مسیر {root} حذف خواهند شد.\nاین عملیات قابل بازگشت نیست. ادامه می‌دهید؟",
                "تأیید پاکسازی", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;

            int deleted = 0;
            var failures = new List<string>();
            foreach (var folder in candidates)
            {
                try
                {
                    // Recheck immediately before deletion; never traverse a linked directory.
                    if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse Point");
                    if (Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
                        .Any(p => (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0))
                        throw new IOException("پوشه حاوی لینک است و حذف نشد.");
                    Directory.Delete(folder, recursive: true);
                    deleted++;
                    AppendLog("[CLEANUP] Deleted: " + folder);
                }
                catch (Exception ex)
                {
                    failures.Add(Path.GetFileName(folder) + ": " + ex.Message);
                    AppendLog("[CLEANUP] Failed: " + folder + " — " + ex.Message);
                }
            }
            MessageBox.Show(this, $"پاکسازی پایان یافت. حذف‌شده: {deleted}، ناموفق: {failures.Count}" +
                (failures.Count > 0 ? "\\n" + string.Join("\\n", failures.Take(5)) : ""),
                "نتیجه پاکسازی", MessageBoxButtons.OK, failures.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "پاکسازی انجام نشد: " + ex.Message, "خطا", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ResetWizard(bool clearLog)
    {
        if (!CanNavigateInteractively())
        {
            MessageBox.Show(this, "Cancel the running deployment before starting over.", "Start over", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var modeText = clearLog ? "clear the visible log and begin a new log session" : "keep the current log and continue the same log session";
        var answer = MessageBox.Show(this,
            $"Start over from the beginning and {modeText}? Current wizard selections and scan/test results will be cleared. Saved application defaults will be kept.",
            "Start over", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes) return;

        AppendLog(clearLog ? "[START-OVER] Start Over selected — Clear Log." : "[START-OVER] Start Over selected — Keep Log.");

        _deploymentCts?.Cancel();
        _deploymentCts?.Dispose();
        _deploymentCts = null;
        _autoDeployCts?.Cancel();
        _autoDeployCts?.Dispose();
        _autoDeployCts = null;
        _deployment.ResetPerformanceSnapshot();
        _deployment.CancelSourceInventoryPrefetch();
        InvalidateNavigationSourceReadiness();
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _environmentPrefetchAttempt = null;
        DisposeContentControls();

        // Keep the selected project so Start Over returns to Project Source ready for confirmation/change.
        _profile.ReadyPublishFolder = string.Empty;
        _explicitCompileEntry = null;
        _profile.BuildMode = "Fast Local Test";
        _standardBuildStrategy=TechnologyBuildStrategy.DotNetPublish;
        _sourceLocked = false;
        _profile.DependencyResolutionMode = _dependencyModes.ForBuild(_profile.BuildMode);
        _profile.OfflineBuild = string.Equals(_profile.DependencyResolutionMode, "Offline Only", StringComparison.OrdinalIgnoreCase);
        _profile.SqlInstance = string.Empty;
        _autoSelectedSqlInstance = false;
        _profile.HostingBundleInstallerPath = string.Empty;
        _profile.DotNetSdkInstallerPath = string.Empty;
        _profile.NodeInstallerPath = string.Empty;
        _profile.SqlInstallerPath = string.Empty;

        _offlineDependenciesReady = false;
        _offlineDependenciesDetail = "Not checked";
        _scanCompleted = false;
        _iisAutoVerified = _runtimesAutoVerified = _deploymentLocationAutoVerified = false;
        
        
        _iisState = new(false, "Not scanned");
        _hostingState = new(false, "Not scanned");
        _sdkState = new(false, "Not scanned");
        _nodeState = new(false, "Not scanned");
        _sqlInstances = new();
        _lastErrorReportPath = null;
        _lastSuccessfulPublishPath = null;
        // Start Over must not erase an unresolved prior deployment warning.
        _deploymentStatus = !_projectOutcomeIsCurrent
            ? "Not started"
            : _persistentState.LastResult switch
        {
            "InProgress" => InterruptedDeploymentStatus,
            "RecoveryFailed" => "PREVIOUS DEPLOYMENT — RECOVERY FAILED",
            "Failed" when _persistentState.LastAttemptRejectedBeforeMutation => "PREVIOUS DEPLOYMENT REJECTED — NO IIS OR HOSTED FILE MUTATION",
            "Cancelled" when _persistentState.LastAttemptRejectedBeforeMutation => "PREVIOUS DEPLOYMENT CANCELLED — NO IIS OR HOSTED FILE MUTATION",
            "Failed" => "PREVIOUS DEPLOYMENT UNSUCCESSFUL",
            "Cancelled" => "PREVIOUS DEPLOYMENT CANCELLED",
            "Successful" => "PREVIOUS DEPLOYMENT SUCCESSFUL — Runtime: " + (_persistentState.LastRuntimeVerification == "VERIFIED" ? "LEGACY_VERIFIED (scope unknown)" : _persistentState.LastRuntimeVerification),
            _ => "Not started"
        };
        _deploymentElapsedText = "Elapsed: 00:00:00";
        _activity.Text = "Ready";
        _progress.Value = 0;

        _uiLogLines.Clear();
        _uiLogChars = 0;
        // Start Over clears only the on-screen backlog. Every line was already
        // committed to its session log before being queued for display.
        lock (_pendingUiLogSync)
        {
            _pendingUiLogLines.Clear();
            _droppedUiLogLines = 0;
        }
        _log.Clear();
        if (clearLog)
        {
            _logService.StartNewSession();
            AppendLog("New deployment log session started after Start Over — Clear Log. Previous session log was retained on disk.");
        }
        else
        {
            AppendLog("Wizard state and in-memory log buffer reset. Existing deployment log retained on disk and the current disk session continued.");
        }

        _lastLoggedPageIndex = -1;
        _historicalRecoveryNoticeLogged = false;
        _healthMonitor.Start();
        ShowPage(0);
        // Allow normal GC scheduling; Start Over need not trigger a full-generation collection.
    }

    private void UpdateStepIndicator()
    {
        for (var i = 0; i < _stepLabels.Count; i++)
        {
            var button = _stepLabels[i];
            button.Visible = StageApplicable(i);
            if (!StageApplicable(i)) continue;
            var current = i == _pageIndex;
            var localOnly = _profile.BuildMode == "Fast Local Test";
            var checkedState = (i == 0 && _navigationSourceReady && _navigationSourceKey == NavigationSourceKey()) ||
                (i == 2 && FreshEnvironment) || (i == 3 && FreshEnvironment && FreshIisTarget && !localOnly) ||
                (i == 4 && FreshEnvironment && _runtimesAutoVerified && (IndependentSqlWorkflow || localOnly || !DatabaseContract.NeedsSql(_profile) || _sqlAdminConnectionVerified || _sqlInstances.Count > 0)) ||
                (i == 5 && (FullDeploySqlStage ? FullDeploySqlReady : DatabaseContract.NeedsSql(_profile) && FreshSql && !localOnly)) || (i == 6 && FreshLocation && !localOnly);
            var notRequired = localOnly && (i is 3 or 6);
            var checking = _backgroundVerifyCts is not null && (i is >= 2 and <= 6) && !checkedState && !notRequired;
            var state = checkedState ? "Checked" : notRequired ? "Not required" : checking ? "Checking" : current ? "Current" : StagePosition(i) < StagePosition(_pageIndex) ? "Earlier" : "Pending";
            var stageCaption = DirectCompileOnly && i == 7 ? "Compile Result" : _steps[i];
            var caption = $"{(checkedState ? "✓ " : current ? "▶ " : notRequired ? "– " : checking ? "… " : "")}{VisibleStageNumber(i):00}  {stageCaption}";
            // Never label an earlier step as passed solely because of position.
            if (button.Text != caption) button.Text = caption;
            button.AccessibleDescription = state + "; checks are not deployment authorization.";
            _healthTip.SetToolTip(button, stageCaption + " — " + state);
            if (!GwdUi.HighContrast)
            {
                button.FlatAppearance.BorderColor = current ? GwdUi.Accent : GwdUi.Border;
                button.BackColor = current ? GwdUi.AccentSoft : GwdUi.Surface;
                button.ForeColor = current ? GwdUi.Accent : checkedState ? GwdUi.Success : GwdUi.Ink;
            }
        }
    }

    private (bool Prepared, string Folder) NavigationSourceKey()
    {
        var prepared = string.Equals(_profile.BuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase);
        return (prepared, (prepared ? _profile.ReadyPublishFolder : _profile.SourceFolder).Trim());
    }

    private long _navigationSourceCheckedAt;
    private Func<bool>? _sourcePresenterFresh;

    private void CancelNavigationSourceProbe()
    {
        var request = _navigationProbeCts;
        _navigationProbeCts = null;
        request?.Cancel(); // The worker owns disposal, even when superseded.
    }

    private void InvalidateNavigationSourceReadiness()
    {
        CancelNavigationSourceProbe();
        _navigationSourceKey = null;
        _navigationSourceReady = false;
        _navigationSourceCheckedAt = 0;
    }

    private void RememberNavigationSourceReadiness(bool prepared, string folder, bool ready)
    {
        var key = (Prepared: prepared, Folder: folder.Trim());
        if (key != NavigationSourceKey()) return;
        CancelNavigationSourceProbe();
        _navigationSourceKey = key;
        _navigationSourceReady = ready;
        _navigationSourceCheckedAt = Environment.TickCount64;
        if (!ready) _deployment.CancelSourceInventoryPrefetch();
    }

    private bool EnsureNavigationSourceReadiness()
    {
        var key = NavigationSourceKey();
        if (_pageIndex == 0 && _sourcePresenterFresh?.Invoke() != true) return false;
        if (_navigationSourceKey == key &&
            (_pageIndex == 0 || _navigationProbeCts is not null ||
             Environment.TickCount64 - _navigationSourceCheckedAt < 15000))
            return _navigationSourceReady;
        InvalidateNavigationSourceReadiness();
        // The active Source presenter owns its watcher and preview; a second
        // navigation probe cannot accidentally certify one of its stale scans.
        if (_pageIndex == 0) return false;
        if (string.IsNullOrWhiteSpace(key.Folder))
        {
            _navigationSourceKey = key;
            return false;
        }
        // During construction there is not necessarily a UI message pump yet.
        // Shown starts the probe if the source page has not already supplied a result.
        if (!IsHandleCreated || IsDisposed || Disposing) return false;
        _navigationSourceKey = key;
        var request = new CancellationTokenSource();
        _navigationProbeCts = request;
        _ = ProbeNavigationSourceAsync(key, request);
        return false;
    }

    private async Task ProbeNavigationSourceAsync((bool Prepared, string Folder) key, CancellationTokenSource request)
    {
        var ready = false;
        try
        {
            await Task.Delay(200, request.Token);
            var mode=_profile.BuildMode;
            var preferred=_profile.ApiProjectPath;
            var result = await InspectSourcePreviewAsync(key.Prepared, key.Folder, request.Token,preferred,mode);
            if(mode!=_profile.BuildMode||preferred!=_profile.ApiProjectPath)return;
            // A newly recognized contract outside Source is never a generic
            // readiness result. The operator must revisit the source presenter.
            ready = result.Ready;
            if (ready && !request.IsCancellationRequested && ReferenceEquals(_navigationProbeCts, request) &&
                !IsDisposed && !Disposing && NavigationSourceKey() == key && !_operationRunning && !_autoDeployRunning)
            {
                ApplyWorkflowTechnology(result);
                if(!key.Prepared)_profile.ApiProjectPath=result.ProjectFile??"";
                if(result.FrameworkMajor>0)_profile.TargetFrameworkMajor=result.FrameworkMajor;
                _profile.RequiresNode = !key.Prepared && result.RequiresNode;
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Navigation source readiness"); }
        finally
        {
            // Compare both request identity and input key. A result from an old
            // source/mode cannot enable controls for a new selection.
            var current = ReferenceEquals(_navigationProbeCts, request);
            var cancelled = request.IsCancellationRequested;
            if (current) _navigationProbeCts = null;
            request.Dispose();
            if (current && !cancelled && !IsDisposed && !Disposing &&
                _navigationSourceKey == key && NavigationSourceKey() == key)
            {
                _navigationSourceReady = ready;
                _navigationSourceCheckedAt = Environment.TickCount64;
                if (!ready) _deployment.CancelSourceInventoryPrefetch();
                UpdateNavigationState();
            }
        }
    }

    private void UpdateNavigationState()
    {
        _liveIisInventory?.SetPaused(_operationRunning || _autoDeployRunning || _utilityMutationRunning || _dependencySyncRunning);
        if (!_standaloneCompileOpen) _healthMonitor.SubmitProfile(_profile, sqlAdvisoryOnly: IndependentSqlWorkflow);
        if (IsDisposed || Disposing || _visualResourcesStopped) return;
        RefreshProjectBindingCaption();
        if (IndependentSqlWorkflow && !SimpleIisCopyMode && !DirectCompileOnly) RenderSqlAdvisoryHeader();
        _back.Enabled = _pageIndex > 0;
        // Review of a direct compile never starts a second source inventory.
        var navigationSourceReady = !IndependentUtilityOpen && (DirectCompileOnly && ExplicitCompileEntry is not null || ((DirectCompileOnly || SimpleIisCopyMode) && _pageIndex == 7
            ? (_profile.BuildMode == "Prepared IIS Publish" ? !string.IsNullOrWhiteSpace(_profile.ReadyPublishFolder) :
                !string.IsNullOrWhiteSpace(DirectCompileOnly ? _profile.SourceFolder : _profile.ApiProjectPath)) : EnsureNavigationSourceReadiness()));
        var localOnly = string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase);
        bool canNext = _pageIndex switch
        {
            0 => (navigationSourceReady || (DirectCompileOnly && ExplicitCompileEntry is not null)) && (DirectCompileOnly || (StandardModeAllowed && !string.IsNullOrWhiteSpace(_profile.ApplicationName))),
            1 => CanLeaveTargetPage(),
            2 => FreshEnvironment || _environmentScanTask is { IsCompleted: false },
            3 => localOnly || SimpleIisCopyMode || _iisState.Installed,
            4 => InstallersPageReady(),
            5 => FullDeploySqlStage ? FullDeploySqlReady : TechnologyDatabaseAllowed && _profile.DatabaseMode != DatabaseContract.Unknown && (localOnly || IsRemoteTarget || _profile.DatabaseMode == DatabaseContract.None || _profile.DatabaseMode is (DatabaseContract.Local or DatabaseContract.External) || (DatabaseContract.NeedsSql(_profile) && !string.IsNullOrWhiteSpace(_profile.SqlInstance) && _sqlAdminConnectionVerified && !string.IsNullOrWhiteSpace(_profile.DatabaseName) && _databaseConnectionVerified)),
            6 => localOnly || !string.IsNullOrWhiteSpace(_profile.HostingRoot),
            7 => true,
            _ => false
        };
        if (_operationRunning && _pageIndex == _steps.Length - 1)
        {
            var cancelling = _deploymentCts?.IsCancellationRequested == true;
            _next.Enabled = !cancelling && !_deploymentCancelConfirmationOpen;
            _next.Text = cancelling ? "Cancelling..." : localOnly ? "Cancel Compile" : "Cancel Deploy";
        }
        else
        {
            _next.Enabled = canNext && CanNavigateInteractively();
            if (_pageIndex == 0) _next.Text = DirectCompileOnly ? "Compile" : "Next >";
        }
        _back.Enabled = _pageIndex > 0 && CanNavigateInteractively();
        if (_autoDeployRunning)
            _autoDeploy.Enabled = _autoDeployCts?.IsCancellationRequested != true &&
                _deploymentCts?.IsCancellationRequested != true && !_deploymentCancelConfirmationOpen;
        else
        {
            _autoDeploy.Enabled = !DirectCompileOnly && !IndependentUtilityOpen && CanNavigateInteractively() && CanAutoDeployStart() && _autoDeployAllowed;
            _autoDeploy.Text = _autoDeployAllowed ? "Auto Deploy" : "Auto Deploy: OFF";
        }
        _autoDeploy.Visible = !DirectCompileOnly && !IndependentUtilityOpen && !(_pageIndex == 5 && _databaseStageRequested);
        if (IndependentUtilityOpen)
        {
            _next.Enabled = CanNavigateInteractively();
            _next.Text = "Return to workflow";
        }
        if (_pageIndex == 5 && _databaseStageRequested)
        {
            _next.Enabled = CanNavigateInteractively();
            _next.Text = "Return to Source";
        }
        if (_pageIndex == _steps.Length - 1 && !_operationRunning && !_autoDeployRunning)
        {
            _next.Enabled = CanNavigateInteractively();
            _next.Text = DirectCompileOnly ? "Compile" : ProjectProfileSaved
                ? (SimpleIisCopyMode ? (_profile.BuildMode == "Prepared IIS Publish" ? "Copy" : "Publish / Copy") : localOnly ? "Compile" : "Deploy")
                : "Save Project Profile";
        }
        var canNavigate = CanNavigateInteractively();
        // The active operation owns the mutable profile. Freeze page inputs,
        // while keeping the shell's cancellation and log commands available.
        _content.Enabled = canNavigate;
        for (var index = 0; index < _stepLabels.Count; index++)
            _stepLabels[index].Enabled = canNavigate && !IndependentUtilityOpen && StageApplicable(index);
        UpdateStepIndicator();
        _stepIndicator.Text = "GWD " + ProductInfo.DisplayVersion + " | " + WorkflowPositionCaption;
        if (_lockSourceAction is { IsDisposed: false } sourceLock) sourceLock.Enabled = canNavigate;
        RefreshDependencySummary();
        UpdateDashboard();
        StartBackgroundVerificationIfReady();
    }

    private bool CanLeaveTargetPage()
    {
        if (string.Equals(_profile.TargetMode, "Remote IIS Server", StringComparison.OrdinalIgnoreCase))
        {
            if (!IPAddress.TryParse(_profile.TargetHost?.Trim(), out var remoteIp) || remoteIp.AddressFamily != AddressFamily.InterNetwork) return false;
            if (string.IsNullOrWhiteSpace(_profile.RemoteUserName) || string.IsNullOrWhiteSpace(_profile.RemotePassword)) return false;
            if (_profile.RemoteWinRmPort is < 1 or > 65535) return false;
        }
        else if (!_environment.IsLocalTarget(_profile.TargetHost))
        {
            return false;
        }

        if (string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase) &&
            _appData.GetSettings().StableWorkspaceSync && string.IsNullOrWhiteSpace(_profile.WorkspaceRoot)) return false;
        return EnsureNavigationSourceReadiness();
    }

    private bool CanAutoDeployStart() => StandardModeAllowed &&
        (SimpleIisCopyMode ? ProjectProfileSaved && (_pageIndex == 7 || EnsureNavigationSourceReadiness()) :
            TechnologyDatabaseAllowed && (_profile.BuildMode == "Fast Local Test" || _profile.DatabaseMode != DatabaseContract.Unknown) && EnsureNavigationSourceReadiness());

    private static string NormalizeDependencyMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return "Hybrid";
        if (string.Equals(mode, "Neutral", StringComparison.OrdinalIgnoreCase)) return "Neutral";
        if (string.Equals(mode, "Offline Only", StringComparison.OrdinalIgnoreCase)) return "Offline Only";
        if (string.Equals(mode, "Hybrid", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "Local First", StringComparison.OrdinalIgnoreCase)) return "Hybrid";
        if (string.Equals(mode, "Online", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "Online / Normal", StringComparison.OrdinalIgnoreCase)) return "Online";
        return "Offline Only";
    }

    private static bool IsCredentialFailure(string? detail)
    {
        var value = detail ?? string.Empty;
        return value.Contains("Access is denied", StringComparison.OrdinalIgnoreCase)
            || value.Contains("user name or password is incorrect", StringComparison.OrdinalIgnoreCase)
            || value.Contains("Logon failure", StringComparison.OrdinalIgnoreCase)
            || value.Contains("0x8007052e", StringComparison.OrdinalIgnoreCase);
    }

    private static string InferApplicationName(string selectedFolder, string apiProject, bool multipleApplications)
    {
        var canonical = DeploymentService.ResolveCanonicalSourceRoot(selectedFolder, apiProject);
        var solution = multipleApplications ? null : Directory.EnumerateFiles(canonical, "*.sln", SearchOption.TopDirectoryOnly).FirstOrDefault();
        var raw = solution is not null ? Path.GetFileNameWithoutExtension(solution) : Path.GetFileNameWithoutExtension(apiProject);
        raw = Regex.Replace(raw, @"(?i)(\.Api|[-_. ]?v?\d+(?:\.\d+)+|[-_. ]?source)$", string.Empty);
        raw = Regex.Replace(raw, "(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", " ");
        raw = Regex.Replace(raw.Replace('_', ' ').Replace('-', ' '), @"\s+", " ").Trim();
        return string.IsNullOrWhiteSpace(raw) ? new DirectoryInfo(canonical).Name : raw;
    }

    private void ApplyInteractiveCursors(Control root)
    {
        foreach (Control control in root.Controls)
        {
            if (control is Button or LinkLabel) control.Cursor = control.Enabled ? Cursors.Hand : Cursors.Default;
            if (control.HasChildren) ApplyInteractiveCursors(control);
        }
    }

    private bool InstallersPageReady()
    {
        var needsSdk = _profile.BuildMode != "Prepared IIS Publish" && !BrowserWorkflow;
        var needsNode = _profile.BuildMode != "Prepared IIS Publish" && _profile.RequiresNode;
        var localOnly = string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase);
        var runtimeOk = (localOnly || _hostingState.Installed)
            && (!needsSdk || _sdkState.Installed)
            && (!needsNode || _nodeState.Installed);
        var sqlReady = IndependentSqlWorkflow || localOnly || !DatabaseContract.NeedsSql(_profile) || _sqlAdminConnectionVerified || _sqlInstances.Count > 0 || File.Exists(_profile.SqlInstallerPath);
        return runtimeOk && sqlReady;
    }

    private async Task AutoDeployAsync()
    {
        if (!CanNavigateInteractively() || !_autoDeployAllowed || IndependentUtilityOpen) return;
        if (DirectCompileOnly) { await RunDirectCompileOnlyAsync(); return; }
        if (BuildDependencyModes.IsSimpleIisMode(_profile.BuildMode)) { await RunSelectedStandardIisModeAsync(); return; }
        // Auto Deploy joins the existing read-only worker instead of cancelling it.
        _autoDeployCts?.Dispose();
        _autoDeployCts = new CancellationTokenSource();
        var ct = _autoDeployCts.Token;
        _autoDeployRunning = true;
        _showFullSqlAfterAuto = false;
        _sqlResetAttempted = false;
        UpdateNavigationState();
        _next.Enabled = false;
        _back.Enabled = false;
        var originalText = _autoDeploy.Text;
        _autoDeploy.Text = "Cancel Deploy";
        _autoDeploy.Enabled = true;
        _activity.Text = "Automatic deployment running...";
        AppendLog("[AUTO] Automatic deployment started. Each wizard stage will be validated in order; automation stops on the first stage that needs attention.");

        try
        {
            foreach (var step in StageOrder.Skip(Math.Max(0, StagePosition(_pageIndex))))
            {
                ct.ThrowIfCancellationRequested();
                if (!StageApplicable(step)) continue;
                // Join the same read-only SQL task started by Source. Do not
                // render a healthy SQL page just because its check was pending.
                if (step == 5 && FullDeploySqlStage && !FullDeploySqlReady &&
                    !await RequireFullDeploySqlStageAsync(ct))
                {
                    // Render the SQL page once, after Auto releases navigation.
                    // Rendering now and rebuilding in finally destroys the first view.
                    _showFullSqlAfterAuto = true;
                    return;
                }
                if (step is >= 2 and <= 6 && CanSkipVerifiedStage(step))
                {
                    AppendLog("[AUTO][REUSE] " + _steps[step] + " — current evidence reused.");
                    if (step == 6 && _profile.BuildMode != "Fast Local Test") ValidateDeploymentLocationPage();
                    continue;
                }
                ShowPage(step);
                _autoDeploy.Text = $"Cancel Deploy ({VisibleStageNumber(step)}/{VisibleStageCount})";
                AppendLog($"[AUTO] Checking step {VisibleStageNumber(step)}/{VisibleStageCount}: {_steps[step]}");
                await Task.Delay(120, ct);

                switch (step)
                {
                    case 0:
                        await ValidateSourceForNavigationAsync(ct);
                        StartBackgroundVerificationIfReady(allowNavigation: true);
                        break;

                    case 1:
                        ValidateTargetIdentity();
                        break;

                    case 2:
                        StartBackgroundVerificationIfReady(allowNavigation: true);
                        await ScanEnvironmentAsync(ct);
                        ct.ThrowIfCancellationRequested();
                        if (!_scanCompleted) throw new InvalidOperationException("Environment scan did not complete.");
                        break;

                    case 3:
                        if (string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase))
                        {
                            AppendLog("[AUTO][LOCAL] IIS check skipped; Fast Local Test does not touch IIS.");
                            break;
                        }
                        await ScanEnvironmentAsync(ct);
                        if (!_iisState.Installed)
                            throw new InvalidOperationException("IIS is not installed. Automatic deployment stopped on the IIS step. Install/enable IIS here, then run Auto Deploy again.");
                        await ValidateIisSitePageAsync(ct);
                        // Authoritative IIS preflight still runs under the actual deployment lease.
                        break;

                    case 4:
                        await ScanEnvironmentAsync(ct);
                        var needsSdk = _profile.BuildMode != "Prepared IIS Publish" && !BrowserWorkflow;
                        var needsNode = _profile.BuildMode != "Prepared IIS Publish" && _profile.RequiresNode;
                        var localOnly = string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase);
                        if ((!localOnly && !_hostingState.Installed) || (needsSdk && !_sdkState.Installed) || (needsNode && !_nodeState.Installed))
                            throw new InvalidOperationException("One or more required runtimes/build prerequisites are missing. Automatic deployment stopped on Installers & Runtimes. Prepare/install the missing prerequisite, then run Auto Deploy again.");
                        if (!IndependentSqlWorkflow && !localOnly && DatabaseContract.NeedsSql(_profile) && !_sqlAdminConnectionVerified && _sqlInstances.Count == 0 && !File.Exists(_profile.SqlInstallerPath))
                            throw new InvalidOperationException("SQL Server is not installed and no SQL Server installer is prepared. Automatic deployment stopped on Installers & Runtimes.");
                        break;

                    case 5:
                        if (FullDeploySqlStage)
                        {
                            if (!await RequireFullDeploySqlStageAsync(ct)) return;
                            break;
                        }
                        if(!TechnologyDatabaseAllowed)throw new InvalidOperationException("Browser hosting requires No Database; classic SQL requires an existing local Windows-authenticated database.");
                        DatabaseContract.RequireSelection(_profile);
                        if(ClassicWorkflow || _profile.DatabaseMode==DatabaseContract.External || _profile.DatabaseProvider=="Access"){if(!await EnsureDatabasePlacementAsync(ct))return;break;}
                        if (_profile.DatabaseMode == DatabaseContract.None || IsRemoteTarget || string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase)) break;
                        if (_profile.DatabaseMode == DatabaseContract.Local)
                        {
                            ct.ThrowIfCancellationRequested();
                            DatabaseContract.RequireLocalFile(_profile);
                            AppendLog("[DATABASE] Local database placement checked; application schema/runtime acceptance remains separate.");
                            break;
                        }
                        await JoinBackgroundVerificationAsync(ct);
                        var hadSelectedSqlInstance = !string.IsNullOrWhiteSpace(_profile.SqlInstance);
                        if (!hadSelectedSqlInstance && _sqlInstances.Count == 1)
                        {
                            _profile.SqlInstance = _sqlInstances[0].ServerName;
                            _autoSelectedSqlInstance = true;
                            // Discovery may select a candidate for read-only connectivity,
                            // but never authorizes password mutation during this attempt.
                            _sqlResetAttempted = true;
                        }
                        if (string.IsNullOrWhiteSpace(_profile.SqlInstance)) throw new InvalidOperationException("No SQL Server instance is selected.");
                        if (string.IsNullOrWhiteSpace(_profile.DatabaseName)) throw new InvalidOperationException("Database name is required.");
                        if (!FreshSql) await VerifySqlWithTimedRecoveryAsync(ct, allowReset: hadSelectedSqlInstance && !_autoSelectedSqlInstance);
                        else AppendLog("[AUTO][REUSE] Administrative SQL connection recently verified.");
                        ct.ThrowIfCancellationRequested();
                        if(!await EnsureDatabasePlacementAsync(ct))return;
                        break;

                    case 6:
                        if (string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase)) { AppendLog("[AUTO][LOCAL] Deployment location step skipped."); break; }
                        ValidateDeploymentLocationPage();
                        _verifiedLocation = CurrentLocationKey();
                        _deploymentLocationAutoVerified = true;
                        _locationCheckedAt = Environment.TickCount64;
                        break;

                    case 7:
                        // Direct navigation to Review is not validation evidence.
                        await ValidateTargetPage(ct);
                        ct.ThrowIfCancellationRequested();
                        if (!string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase)) await ValidateIisSitePageAsync(ct);
                        if (!IndependentSqlWorkflow && !await EnsureDatabasePlacementAsync(ct)) return;
                        if (!ProjectProfileSaved)
                        {
                            await SaveSelectedProjectAsync(choosePath: false);
                            AppendLog("[PROFILE] Review required after save. Press Deploy explicitly.");
                            return;
                        }
                        AppendLog("[AUTO] Starting deployment after target validation; engine safety checks remain authoritative.");
                        await DeployAsync();
                        return;
                }

                AppendLog($"[AUTO] PASS — {_steps[step]}");
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog($"[AUTO] CANCELLED by user at step {VisibleStageNumber(_pageIndex)}/{VisibleStageCount}: {_steps[Math.Clamp(_pageIndex, 0, _steps.Length - 1)]}");
            _activity.Text = "Automatic deployment cancelled. You can go Back/Next or start Auto Deploy again.";
        }
        catch (Exception ex)
        {
            var offlineMissing = string.Equals(_profile.DependencyResolutionMode, "Offline Only", StringComparison.OrdinalIgnoreCase)
                && IsLikelyOfflineDependencyFailure(ex);
            if (offlineMissing)
            {
                _offlineDependenciesReady = false;
                _offlineDependenciesDetail = GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message);
                AppendLog("[AUTO][OFFLINE] Missing/incomplete local dependency repository detected by the real build. Returning to Deployment Settings.");
                ShowPage(0);
                MessageBox.Show(
                    this,
                    "A dependency required by the real build is missing from the Offline Repository.\r\n\r\n" +
                    "Open Dependencies > Sync Missing Online Once while Internet is available, then run Auto Deploy again.\r\n\r\n" +
                    GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message),
                    "Offline Repository needs attention",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
            else
            {
                AppendLog($"[AUTO] STOPPED at step {VisibleStageNumber(_pageIndex)}/{VisibleStageCount} — {_steps[Math.Clamp(_pageIndex, 0, _steps.Length - 1)]}: {GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message)}");
                MessageBox.Show(
                    this,
                    "Automatic deployment stopped at this step because it needs attention.\r\n\r\n" + GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message) + "\r\n\r\nYou can go Back, fix the current step, or press Auto Deploy again.",
                    "Auto Deploy stopped",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        finally
        {
            _autoDeployRunning = false;
            _autoDeploy.Text = originalText;
            _autoDeployCts?.Dispose();
            _autoDeployCts = null;
            // A failed SQL gate requested during Auto is displayed only now.
            // If Auto was explicitly started on an existing SQL page, refresh
            // that view once so it shows the latest result.
            var showSql = _showFullSqlAfterAuto || _pageIndex == 5 && FullDeploySqlStage;
            _showFullSqlAfterAuto = false;
            if (showSql && !IsDisposed && !Disposing)
            {
                if (_pageIndex == 5) RebuildCurrentPage();
                else ShowPage(5);
            }
            else UpdateNavigationState();
        }
    }

    private static bool IsLikelyOfflineDependencyFailure(Exception ex)
    {
        var text = ex.ToString();
        string[] markers =
        [
            "ENOTCACHED",
            "only-if-cached",
            "not cached",
            "not found in source",
            "Unable to find package",
            "NU1101",
            "NU1102",
            "offline cache",
            "Missing dependency"
        ];
        return markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private async Task NextAsync()
    {
        if (_operationRunning)
        {
            if (_pageIndex == _steps.Length - 1) RequestDeploymentCancellation();
            return;
        }
        if (!CanNavigateInteractively()) return;
        if (PrerequisiteUtilityOpen) { ReturnFromPrerequisiteUtility(); return; }
        if (IisUtilityOpen) { ReturnFromIisUtility(); return; }
        if (_pageIndex == 5 && _databaseStageRequested) { ShowPage(0); return; }
        if (DirectCompileOnly && _pageIndex is (0 or 7))
        {
            await RunDirectCompileOnlyAsync();
            return;
        }
        if (BuildDependencyModes.IsSimpleIisMode(_profile.BuildMode) && _pageIndex is (0 or 3 or 7))
        {
            if (!StandardModeAllowed)
            {
                NotifyUi(UiNoticeKind.Warning, "This mode requires a local modern .NET Single Folder target. Use Full for other technologies.");
                return;
            }
            if (_pageIndex == 0)
            {
                if (StandardModeAllowed && EnsureNavigationSourceReadiness()) ShowPage(3);
                return;
            }
            if (_pageIndex == 3) { ShowPage(7); return; }
            if (!ProjectProfileSaved) { await SaveSelectedProjectAsync(choosePath: false); return; }
            await RunSelectedStandardIisModeAsync();
            return;
        }
        _navigationInProgress = true;
        UpdateNavigationState();
        try
        {
            switch (_pageIndex)
            {
                case 0:
                    await ValidateSourceForNavigationAsync();
                    StartBackgroundVerificationIfReady(allowNavigation: true);
                    break;
                case 1:
                    ValidateTargetIdentity();
                    break;
                case 2:
                    await ScanEnvironmentAsync();
                    if (!_scanCompleted) throw new InvalidOperationException("Run the environment scan before continuing.");
                    break;
                case 3:
                    if (string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase)) break;
                    await ScanEnvironmentAsync();
                    if (!_iisState.Installed) throw new InvalidOperationException("IIS must be installed before continuing.");
                    await ValidateIisSitePageAsync();
                    break;
                case 4:
                    await ScanEnvironmentAsync();
                    var needsSdk = _profile.BuildMode != "Prepared IIS Publish" && !BrowserWorkflow;
                    var needsNode = _profile.BuildMode != "Prepared IIS Publish" && _profile.RequiresNode;
                    var localOnly = string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase);
                    if ((!localOnly && !_hostingState.Installed) || (needsSdk && !_sdkState.Installed) || (needsNode && !_nodeState.Installed))
                        throw new InvalidOperationException("Install all prerequisites required by the selected build mode before continuing.");
                    if (!IndependentSqlWorkflow && !localOnly && DatabaseContract.NeedsSql(_profile) && !_sqlAdminConnectionVerified && _sqlInstances.Count == 0 && !File.Exists(_profile.SqlInstallerPath))
                        throw new InvalidOperationException("No SQL Server engine is installed. Download or choose a SQL Server Express installer before continuing.");
                    break;
                case 5:
                    if (FullDeploySqlStage)
                    {
                        if (!await RequireFullDeploySqlStageAsync()) return;
                        break;
                    }
                    if(!TechnologyDatabaseAllowed)throw new InvalidOperationException("Browser hosting requires No Database; classic SQL requires an existing local Windows-authenticated database.");
                    DatabaseContract.RequireSelection(_profile);
                    if(ClassicWorkflow || _profile.DatabaseMode==DatabaseContract.External || _profile.DatabaseProvider=="Access"){if(!await EnsureDatabasePlacementAsync())return;break;}
                    if (_profile.DatabaseMode == DatabaseContract.None || IsRemoteTarget || string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase)) break;
                    if (_profile.DatabaseMode == DatabaseContract.Local)
                    {
                        DatabaseContract.RequireLocalFile(_profile);
                        AppendLog("[DATABASE] Local database placement checked; no file created or modified.");
                        break;
                    }
                    if (string.IsNullOrWhiteSpace(_profile.SqlInstance)) throw new InvalidOperationException("Select or install a SQL Server instance.");
                    if (string.IsNullOrWhiteSpace(_profile.DatabaseName)) throw new InvalidOperationException("Database name is required.");
                    if (!_sqlAdminConnectionVerified || !_databaseConnectionVerified) throw new InvalidOperationException("Verify SQL Server and database connectivity before continuing.");
                    _sqlResetAttempted = false;
                    if (!FreshSql) await VerifySqlWithTimedRecoveryAsync(allowReset: !_autoSelectedSqlInstance);
                    else AppendLog("[AUTO-VERIFY][REUSE] Administrative SQL connection recently verified.");
                    if(!await EnsureDatabasePlacementAsync())return;
                    break;
                case 6:
                    if (string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase)) break;
                    ValidateDeploymentLocationPage();
                    break;
                case 7:
                    await ValidateTargetPage();
                    if (!string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase)) await ValidateIisSitePageAsync();
                    if (!IndependentSqlWorkflow && !await EnsureDatabasePlacementAsync()) return;
                    if (!ProjectProfileSaved)
                    {
                        await SaveSelectedProjectAsync(choosePath: false);
                        return; // Save never triggers deployment.
                    }
                    await DeployAsync();
                    return;
            }
            var nextPage = AdjacentStage(_pageIndex, 1);
            // Join, rather than duplicate, the SQL task when Next arrives
            // before the Source page's background check has completed.
            if (nextPage == 5 && FullDeploySqlStage && !FullDeploySqlReady)
                await RequireFullDeploySqlStageAsync();
            while (nextPage is >= 2 and <= 6 && nextPage != 3 && CanSkipVerifiedStage(nextPage))
            {
                AppendLog("[AUTO-VERIFY][REUSE] " + _steps[nextPage] + " — current evidence reused.");
                if (nextPage == 6 && _profile.BuildMode != "Fast Local Test") ValidateDeploymentLocationPage();
                nextPage = AdjacentStage(nextPage, 1);
            }
            ShowPage(nextPage);
        }
        catch (Exception ex)
        {
            if (_pageIndex is 0 or 1) InvalidateNavigationSourceReadiness();
            MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Cannot continue", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            AppendLog("ERROR: " + GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message));
        }
        finally
        {
            _navigationInProgress = false;
            if (!IsDisposed && !Disposing) UpdateNavigationState();
        }
    }

    private void BuildWelcomePage()
    {
        _pageTitle.Text = "Welcome";
        _pageDescription.Text = "Prepare a Windows machine, validate prerequisites, build an ASP.NET Core web source, and deploy it to IIS in a controlled step-by-step workflow.";
        var body = VerticalPanel();
        body.Controls.Add(InfoBox("What this wizard does", "• Detects the selected ASP.NET Core web project and its target .NET version\r\n• Checks and enables IIS\r\n• Reuses cached/local installers or downloads missing prerequisites\r\n• Detects or installs SQL Server Express\r\n• Creates/prepares the database\r\n• Supports automatic build, Visual Studio-prepared source, or an already-published folder\r\n• Publishes/deploys and configures IIS\r\n• Runs a health check before reporting success"));
        body.Controls.Add(InfoBox("Safe workflow", "Each prerequisite is validated before the Next button is enabled. Reusable installers and offline dependency packages are stored in the selected Deployment Repository, separate from the application source, so they can be reused across deployments."));
        _content.Controls.Add(body);
    }

    private void ValidateTargetIdentity()
    {
        if (IsRemoteTarget)
        {
            if (!IPAddress.TryParse(_profile.TargetHost, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                string.IsNullOrWhiteSpace(_profile.RemoteUserName) || string.IsNullOrWhiteSpace(_profile.RemotePassword) ||
                _profile.RemoteWinRmPort is < 1 or > 65535)
                throw new InvalidOperationException("Remote IIS target requires a valid IPv4 address, credentials and WinRM port.");
        }
        else if (!_environment.IsLocalTarget(_profile.TargetHost))
            throw new InvalidOperationException("Local deployment must target this computer.");
    }

    private async Task ValidateSourceForNavigationAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Reuse accepted preview for navigation only; final Review/Deploy
        // still invokes authoritative source and target validation.
        if (_navigationSourceReady && _navigationSourceKey == NavigationSourceKey() &&
            (_pageIndex != 0 || _sourcePresenterFresh?.Invoke() == true) &&
            StandardModeAllowed &&
            (_profile.BuildMode == "Prepared IIS Publish" || !UsesModernDotNet || !string.IsNullOrWhiteSpace(_profile.ApiProjectPath)))
        {
            ValidateSourceIdentity();
            if (!IsRemoteTarget && _profile.BuildMode != "Fast Local Test") ValidateTargetIdentity();
            AppendLog("[AUTO-VERIFY][REUSE] Current source preview accepted for navigation.");
            return;
        }
        await ValidateTargetPageCore(ct, validateTarget: !IsRemoteTarget, requireDatabase: false);
    }

    private void ValidateProjectIdentity()
    {
        ValidateSourceIdentity();
        DatabaseContract.RequireSelection(_profile);
    }

    private void ValidateSourceIdentity()
    {
        if (string.IsNullOrWhiteSpace(_profile.ApplicationName)) throw new InvalidOperationException("Application name is required.");
        if (_profile.BuildMode == "Fast Local Test") return;
        if (string.IsNullOrWhiteSpace(_profile.SiteName)) throw new InvalidOperationException("IIS site name is required.");
        if (string.IsNullOrWhiteSpace(_profile.AppPoolName)) throw new InvalidOperationException("Application pool name is required.");
        // Project identity belongs to the project profile, never global defaults.
    }

    private Task ValidateTargetPage(CancellationToken ct = default, bool validateTarget = true) =>
        ValidateTargetPageCore(ct, validateTarget, requireDatabase: true);

    private async Task ValidateTargetPageCore(CancellationToken ct, bool validateTarget, bool requireDatabase)
    {
        var mode = _profile.BuildMode;
        if (!BuildDependencyModes.IsSelectableMode(mode)) throw new InvalidOperationException("Choose a supported build mode on Project Source.");
        if (requireDatabase && mode != "Fast Local Test") ValidateProjectIdentity(); else ValidateSourceIdentity();
        if (validateTarget && mode != "Fast Local Test") ValidateTargetIdentity();
        var source = _profile.SourceFolder;
        var publish = _profile.ReadyPublishFolder;
        var validated = await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (mode == "Prepared IIS Publish")
            {
                var prepared = DeploymentService.ValidatePreparedPublish(publish);
                if (!prepared.Ok) throw new InvalidOperationException(prepared.Detail);
                return (Project: (string?)null, Major: prepared.FrameworkMajor, Node: false,Strategy:TechnologyBuildStrategy.DotNetPublish);
            }
            if (!Directory.Exists(source)) throw new InvalidOperationException("Source folder does not exist.");
            var discovery=GenericSourceDiscovery.Inspect(source,_profile.ApiProjectPath,ct);
            if(discovery.Ready&&discovery.StartupProject is not null)
                return (Project: discovery.StartupProject, Major: discovery.FrameworkMajor, Node: discovery.RequiresNode,Strategy:TechnologyBuildStrategy.DotNetPublish);
            var plan=DeploymentService.GetTechnologyPackagePlan(discovery);
            if(!plan.SupportsStandardWorkflow(mode))throw new InvalidOperationException(plan.Detail+" Selected mode is not qualified for this technology.");
            if(requireDatabase&&plan.IsBrowser&&mode!="Fast Local Test"&&_profile.DatabaseMode!=DatabaseContract.None)
                throw new InvalidOperationException("Browser-only IIS hosting requires No Database.");
            if(requireDatabase&&plan.IsClassic&&mode!="Fast Local Test"&&DatabaseContract.NeedsSql(_profile)&&
                (!_profile.UseWindowsAuthentication||SqlServerService.LocalSaRecoveryInstance(_profile.SqlInstance) is null))
                throw new InvalidOperationException("Classic SQL requires a preexisting local SQL Server database and Windows Authentication.");
            return (Project: discovery.StartupProject, Major: discovery.FrameworkMajor, Node: plan.RequiresNode,Strategy:plan.Strategy);
        }, ct);
        ct.ThrowIfCancellationRequested();
        if (mode != _profile.BuildMode || source != _profile.SourceFolder || publish != _profile.ReadyPublishFolder)
            throw new OperationCanceledException("Source changed during validation.");
        if(mode!="Prepared IIS Publish")_profile.ApiProjectPath=validated.Project??"";
        if(validated.Major>0)_profile.TargetFrameworkMajor=validated.Major;
        _profile.RequiresNode = validated.Node;
        _standardBuildStrategy=validated.Strategy;
    }

    private void InvalidateEnvironmentEvidence()
    {
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _environmentPrefetchAttempt = null;
        _scanCompleted = false;
        _iisAutoVerified = _runtimesAutoVerified = _deploymentLocationAutoVerified = false;
        _verifiedLocation = null;
        UpdateStepIndicator();
    }

    // Editing an IIS binding or hosting folder invalidates target evidence,
    // not the SDK/Node/runtime inventory for the same machine and source.
    private void InvalidateIisSelectionEvidence()
    {
        CancelBackgroundVerification();
        _iisAutoVerified = _deploymentLocationAutoVerified = false;
        _verifiedIisTarget = null;
        _verifiedLocation = null;
        _iisTargetCheckedAt = _locationCheckedAt = 0;
        UpdateStepIndicator();
    }

    private void CancelEnvironmentScan()
    {
        var request = _environmentScanCts;
        _environmentScanCts = null;
        _environmentScanTask = null;
        _environmentScanKey = null;
        request?.Cancel(); // Worker owns disposal.
    }

    private void CancelBackgroundVerification()
    {
        var request = _backgroundVerifyCts;
        _backgroundVerifyCts = null;
        _backgroundVerifyTask = null;
        _backgroundSqlTask = null;
        _activeLaterCheck = null;
        _environmentPrefetchAttempt = null;
        request?.Cancel(); // Worker owns disposal.
    }

    private bool CanSkipVerifiedStage(int stage)
    {
        if (IsRemoteTarget) return false;
        var localOnly = _profile.BuildMode == "Fast Local Test";
        return stage switch
        {
            2 => FreshEnvironment,
            3 => localOnly || (FreshEnvironment && FreshIisTarget),
            4 => FreshEnvironment && _runtimesAutoVerified && (IndependentSqlWorkflow || localOnly || !DatabaseContract.NeedsSql(_profile) || _sqlAdminConnectionVerified || _sqlInstances.Count > 0),
            // Full's exact application and placement check may be reused; legacy connectivity alone cannot.
            5 => FullDeploySqlReady,
            6 => localOnly || FreshLocation,
            _ => false
        };
    }

    private void StartBackgroundVerificationIfReady(bool allowNavigation = false)
    {
        // The IIS page owns its explicit inventory/port queries. Do not start
        // another full background target check for each field edit.
        if (DirectCompileOnly || BuildDependencyModes.IsSimpleIisMode(_profile.BuildMode))
        {
            if (_backgroundVerifyCts is not null) CancelBackgroundVerification();
            if (_environmentScanCts is not null) CancelEnvironmentScan();
            return;
        }
        if (IndependentUtilityOpen || _pageIndex == 3) return;
        if (SkipRoutinePrerequisites)
        {
            // No cached-installer search, SDK/Node process or environment gate
            // on repeat deployment. Actual build and leased IIS checks still run.
            if (_backgroundVerifyCts is not null) CancelBackgroundVerification();
            if (_environmentScanCts is not null) CancelEnvironmentScan();
            return;
        }
        if (!IsHandleCreated || IsDisposed || Disposing || _operationRunning || _dependencySyncRunning || _pageActionRunning ||
            (!allowNavigation && !CanNavigateInteractively()) ||
            !_navigationSourceReady || _navigationSourceKey != NavigationSourceKey() ||
            (_pageIndex == 0 && _sourcePresenterFresh?.Invoke() != true) ||
            _profile.TargetMode == "Remote IIS Server") return;
        // Start after accepted source preview, before the independent environment
        // prefetch de-duplication. No source/target writes or build commands.
        if (UsesModernDotNet && _appData.GetSettings().StableWorkspaceSync &&
            (_profile.BuildMode == "Fast IIS Update" || _profile.BuildMode == "Fast Local Test" || _profile.BuildMode == "Full IIS Deploy"))
            _deployment.StartSourceInventoryPrefetch(_profile.SourceFolder, _profile.ApiProjectPath);
        else _deployment.CancelSourceInventoryPrefetch();
        var key = CurrentLaterKey();
        if (_backgroundVerifyCts is not null)
        {
            if (_activeLaterCheck == key) return;
            CancelBackgroundVerification();
        }
        if (_environmentPrefetchAttempt == key &&
            Environment.TickCount64 - _laterChecksCompletedAt < 120000) return;
        _environmentPrefetchAttempt = key;
        _activeLaterCheck = key;
        _verifiedLocation = null;
        _deploymentLocationAutoVerified = false;
        var request = new CancellationTokenSource();
        _backgroundVerifyCts = request;
        UpdateDashboard();
        _backgroundVerifyTask = RunBackgroundAutoVerificationAsync(request);
    }

    private async Task JoinBackgroundVerificationAsync(CancellationToken ct)
    {
        StartBackgroundVerificationIfReady(allowNavigation: true);
        // Do not wait for unrelated path/installer workers at the SQL step.
        if (_backgroundSqlTask is null && _backgroundVerifyTask is not null) await Task.Yield();
        if (_backgroundSqlTask is { } task) await task.WaitAsync(ct);
    }

    private async Task RunBackgroundAutoVerificationAsync(CancellationTokenSource request)
    {
        var ct = request.Token;
        var owner = _profile;
        var captured = CurrentLaterKey();
        var capturedIis = CurrentIisKey();
        bool Current() => !ct.IsCancellationRequested && !IsDisposed && !Disposing && ReferenceEquals(_backgroundVerifyCts, request) &&
            ReferenceEquals(owner, _profile) && !_operationRunning && !_dependencySyncRunning && !_pageActionRunning;
        try
        {
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
            AppendLog("[AUTO-VERIFY] Independent read-only checks started; Next and Auto Deploy share the same results.");
            var snapshot = owner.SnapshotForHealth();
            var environmentTask = ScanEnvironmentAsync(ct);
            var locationTask = ProbeLocationAsync(snapshot);
            var iisTask = ProbeIisTargetAsync(snapshot, environmentTask);
            var installerTask = ProbeInstallersAsync(snapshot);
            var sqlTask = ProbeSqlWhenReadyAsync(environmentTask);
            _backgroundSqlTask = sqlTask;
            await Task.WhenAll(environmentTask, sqlTask, locationTask, installerTask, iisTask);
            if (!Current()) return;
            _laterChecksCompletedAt = Environment.TickCount64;
            AppendLog("[AUTO-VERIFY] Background checks completed. Only unchecked/failed settings require attention.");
            UpdateStepIndicator();
            UpdateNavigationState();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppendLog("[AUTO-VERIFY] Background verification stopped: " + SecretRedactor.Redact(ex.Message)); }
        finally
        {
            if (ReferenceEquals(_backgroundVerifyCts, request))
            {
                _backgroundVerifyCts = null;
                _backgroundVerifyTask = null;
                _backgroundSqlTask = null;
                _activeLaterCheck = null;
            }
            request.Dispose();
            if (!IsDisposed && !Disposing) { UpdateStepIndicator(); UpdateDashboard(); }
        }

        async Task ProbeSqlWhenReadyAsync(Task inventory)
        {
            if (IndependentSqlWorkflow || owner.BuildMode == "Fast Local Test" || !DatabaseContract.NeedsSql(owner)) return;
            if (string.IsNullOrWhiteSpace(owner.SqlInstance))
            {
                try { await inventory; }
                catch (Exception ex) { if (Current() && ex is not OperationCanceledException) AppendLog("[AUTO-VERIFY] SQL inventory unavailable: " + SecretRedactor.Redact(ex.Message)); return; }
                if (!Current() || StagePosition(_pageIndex) >= StagePosition(5) || _sqlInstances.Count != 1 || !string.IsNullOrWhiteSpace(owner.SqlInstance)) return;
                owner.SqlInstance = _sqlInstances[0].ServerName;
                _autoSelectedSqlInstance = true;
                _activeLaterCheck = CurrentLaterKey();
                _environmentPrefetchAttempt = _activeLaterCheck;
            }
            await ProbeSqlAsync();
        }

        async Task ProbeSqlAsync()
        {
            if (!Current() || IndependentSqlWorkflow || owner.BuildMode == "Fast Local Test" || !DatabaseContract.NeedsSql(owner) || string.IsNullOrWhiteSpace(owner.SqlInstance) ||
                string.IsNullOrWhiteSpace(owner.DatabaseName) || FreshSql) return;
            var probe = owner.SnapshotForHealth();
            var fingerprint = _sql.Connections.Fingerprint(owner);
            var previousEvidence = _sql.Connections.State(owner);
            try
            {
                await Task.Run(() => _sql.TestConnectionWithSafeFallbackAsync(probe, ct), ct);
                if (Current() && _sql.Connections.TryAdoptSuccessfulVerification(owner, probe, fingerprint, previousEvidence))
                {
                    _healthMonitor.ReportSqlSuccess("Background SQL administrative connection verified", owner);
                    AppendLog("[AUTO-VERIFY] SQL administrative authentication verified; no database was modified.");
                    UpdateStepIndicator();
                    UpdateNavigationState();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { if (Current()) AppendLog("[AUTO-VERIFY] SQL needs attention: " + SecretRedactor.Redact(ex.Message)); }
        }

        async Task ProbeIisTargetAsync(DeploymentProfile probe, Task inventory)
        {
            if (ReuseSavedIisTarget || probe.BuildMode == "Fast Local Test" || probe.TargetMode != "Local Server") return;
            try
            {
                await inventory;
                if (!Current() || capturedIis != CurrentIisKey() || !_iisState.Installed) return;
                await Task.Run(() => ValidateIisNavigationSnapshotAsync(probe, capturedIis.Environment.Strategy, false, ct), ct);
                if (!Current() || capturedIis != CurrentIisKey()) return;
                _verifiedIisTarget = capturedIis;
                _iisTargetCheckedAt = Environment.TickCount64;
                _iisAutoVerified = true;
                AppendLog("[AUTO-VERIFY] Existing IIS site, root pool, physical path and HTTP binding verified.");
                UpdateStepIndicator();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (Current() && capturedIis == CurrentIisKey())
                {
                    _iisAutoVerified = false;
                    _verifiedIisTarget = null;
                    AppendLog("[AUTO-VERIFY] IIS target needs attention: " + SecretRedactor.Redact(ex.Message));
                    UpdateStepIndicator();
                }
            }
        }

        async Task ProbeLocationAsync(DeploymentProfile probe)
        {
            if (ReuseSavedIisTarget || probe.BuildMode == "Fast Local Test") return;
            try
            {
                await Task.Run(() => DeploymentService.ValidateLocationReadOnly(probe), ct);
                if (!Current() || captured.Location != CurrentLocationKey()) return;
                _verifiedLocation = captured.Location;
                _deploymentLocationAutoVerified = true;
                _locationCheckedAt = Environment.TickCount64;
                AppendLog("[AUTO-VERIFY] Deployment location paths validated; IIS ownership will still be checked before activation.");
                UpdateStepIndicator();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { if (Current()) AppendLog("[AUTO-VERIFY] Location needs attention: " + SecretRedactor.Redact(ex.Message)); }
        }

        async Task ProbeInstallersAsync(DeploymentProfile probe)
        {
            try
            {
                var paths = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    string Locate(string current, InstallerDescriptor package) => File.Exists(current) ? current :
                        _prereq.FindCached(probe.InstallerCacheFolder, package) ?? "";
                    var modern=captured.Environment.Strategy==TechnologyBuildStrategy.DotNetPublish;
                    return (Hosting: modern?Locate(probe.HostingBundleInstallerPath, _prereq.HostingBundle(probe.TargetFrameworkMajor)):probe.HostingBundleInstallerPath,
                        Sdk: modern?Locate(probe.DotNetSdkInstallerPath, _prereq.DotNetSdk(probe.TargetFrameworkMajor)):probe.DotNetSdkInstallerPath,
                        Node: Locate(probe.NodeInstallerPath, _prereq.Node()),
                        Sql: modern && probe.TargetMode == "Local Server" && DatabaseContract.NeedsSql(probe)
                            ? probe.SqlInstallerPath : Locate(probe.SqlInstallerPath, _prereq.Sql(probe.SqlExpressVersion)));
                }, ct);
                if (!Current() || captured.InstallerRoot != owner.InstallerCacheFolder ||
                    captured.SqlVersion != owner.SqlExpressVersion || captured.Environment != CurrentEnvironmentKey()) return;
                if (owner.HostingBundleInstallerPath == probe.HostingBundleInstallerPath) owner.HostingBundleInstallerPath = paths.Hosting;
                if (owner.DotNetSdkInstallerPath == probe.DotNetSdkInstallerPath) owner.DotNetSdkInstallerPath = paths.Sdk;
                if (owner.NodeInstallerPath == probe.NodeInstallerPath) owner.NodeInstallerPath = paths.Node;
                if (owner.SqlInstallerPath == probe.SqlInstallerPath) owner.SqlInstallerPath = paths.Sql;
                AppendLog("[AUTO-VERIFY] Cached installer paths inspected (no downloads).");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { if (Current()) AppendLog("[AUTO-VERIFY] Installer lookup needs attention: " + SecretRedactor.Redact(ex.Message)); }
        }
    }

    private void BuildScanPage()
    {
        _pageTitle.Text = "Environment scan";
        _pageDescription.Text = "Inspect the machine before changing anything. The results are shown as separate, readable status panels.";
        var scan = new EnvironmentScanView(GetScanCards());
        _scanView = scan;
        _content.Controls.Add(scan);
        scan.Activate(button => BusyAsync(button, ScanEnvironmentAsyncWithoutToken));

        // Merely visiting this page joins the wizard-owned prefetch. No busy
        // overlay and no duplicate scan; the manual refresh button remains.
        if (IsHandleCreated && !_autoDeployRunning)
            BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(scan, _scanView) && !scan.IsDisposed && _pageIndex == 2 && CanNavigateInteractively())
                    StartBackgroundVerificationIfReady();
            }));
    }

    private ScanCardState[] GetScanCards() =>
    [
        new("Windows", _environment.GetWindowsDescription(), true),
        new("IIS Web Server", _iisState.Detail, _iisState.Installed),
        new(BrowserWorkflow?"IIS Static Content / Default Document":ClassicWorkflow?"ASP.NET Framework / CLR v4 IIS":$"ASP.NET Core Hosting Bundle (.NET {_profile.TargetFrameworkMajor})", _hostingState.Detail, _hostingState.Installed),
        new(BrowserWorkflow?"Compiler (not required)":ClassicWorkflow?"Classic ASP.NET build tools":$".NET {_profile.TargetFrameworkMajor} SDK", _sdkState.Detail, _sdkState.Installed),
        new("Node.js / npm", _nodeState.Detail, _nodeState.Installed),
        new("Database", IndependentSqlWorkflow ? "Independent SQL Database Utility — not an environment prerequisite" : !DatabaseContract.NeedsSql(_profile) ? _profile.DatabaseMode+" — SQL Server not required" : _sqlInstances.Count > 0 ? string.Join("\r\n", _sqlInstances) :
            _scanCompleted ? "No SQL Server Database Engine instance detected." : "Not scanned", IndependentSqlWorkflow || !DatabaseContract.NeedsSql(_profile) || _sqlInstances.Count > 0)
    ];

    private async Task ScanEnvironmentAsyncWithoutToken()
    {
        // Explicit Refresh starts a new check only when there is no active
        // matching operation. Entry to the page never starts a duplicate.
        if (_environmentScanTask is not { IsCompleted: false } || _environmentScanKey != CurrentEnvironmentKey())
        {
            _environment.InvalidateToolchainReadiness();
            InvalidateEnvironmentEvidence();
            await ValidateTargetPage();
        }
        await ScanEnvironmentAsync();
    }

    private async Task ScanEnvironmentAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var key = CurrentEnvironmentKey();
        if (_environmentScanKey == key && _environmentScanTask is { IsCompleted: false } existing)
        {
            await existing.WaitAsync(ct);
            return;
        }
        if (_environmentScanKey == key && _scanCompleted &&
            Environment.TickCount64 - _environmentCheckedAt < 120000) return;

        CancelEnvironmentScan();
        _scanCompleted = false;
        _iisAutoVerified = _runtimesAutoVerified = _deploymentLocationAutoVerified = false;
        _verifiedLocation = null;
        UpdateStepIndicator();
        var request = new CancellationTokenSource();
        _environmentScanCts = request;
        _environmentScanKey = key;
        var scan = ScanEnvironmentCoreAsync(key, request);
        _environmentScanTask = scan;
        // A cancelled caller can detach without leaving a fault unobserved.
        _ = scan.ContinueWith(faulted => { _ = faulted.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await scan.WaitAsync(ct);
    }

    private async Task ScanEnvironmentCoreAsync(EnvironmentCheckKey key, CancellationTokenSource request)
    {
        var ct = request.Token;
        var acquired = false;
        try
        {
            await Task.Yield();
            // At most one environment inventory generation runs at once even
            // if the selected source changes rapidly.
            await _environmentScanSlots.WaitAsync(ct);
            acquired = true;
            var major = key.Major;
            var readyPublish = key.Mode == "Prepared IIS Publish";
            var requiresNode = key.Node;
            // Independent, read-only checks run concurrently off the UI thread.
            var localBuildOnly = key.Mode == "Fast Local Test";
            var iisTask = localBuildOnly ? Task.FromResult(new PrerequisiteState(true, "Not required — local build only."))
                : Task.Run(() => _environment.CheckIisAsync(), ct);
            var browser=key.Strategy is TechnologyBuildStrategy.StaticCopy or TechnologyBuildStrategy.NpmBrowserBuild;
            var classic=key.Strategy is TechnologyBuildStrategy.ClassicMsBuild or TechnologyBuildStrategy.ClassicWebSiteCompiler;
            var hostingTask = localBuildOnly ? Task.FromResult(new PrerequisiteState(true, "Not required — local build only."))
                : browser ? Task.Run(()=>_deployment.CheckBrowserIisFeaturesAsync(ct),ct)
                : classic ? Task.Run(()=>_deployment.CheckClassicRuntimeFeaturesAsync(ct),ct)
                : Task.Run(() => _environment.CheckHostingBundleAsync(major, ct), ct);
            var sdkTask = readyPublish||browser ? Task.FromResult(new PrerequisiteState(true, browser?"Not required — browser-only build.":"Not required — prepared publish.")) :
                classic?Task.Run(()=>_deployment.CheckClassicBuildToolchainAsync(key.Strategy,key.Source,ct),ct):Task.Run(() => _environment.CheckDotNetSdkAsync(major), ct);
            var nodeTask = readyPublish ? Task.FromResult(new PrerequisiteState(true, "Not required — prepared publish.")) :
                key.Strategy==TechnologyBuildStrategy.NpmBrowserBuild?Task.Run(()=>_deployment.CheckBrowserNodeToolchainAsync(key.Source,ct),ct):Task.Run(() => _environment.CheckNodeAsync(requiresNode), ct);
            var sqlTask = !localBuildOnly && key.DatabaseMode == DatabaseContract.SqlServer &&
                (key.Strategy != TechnologyBuildStrategy.DotNetPublish || key.TargetMode != "Local Server")
                ? Task.Run(() => _sql.DetectInstancesAsync(ct), ct) : Task.FromResult(new List<SqlInstanceInfo>());
            await Task.WhenAll(iisTask, hostingTask, sdkTask, nodeTask, sqlTask);
            var iisState = await iisTask;
            var hostingState = await hostingTask;
            var sdkState = await sdkTask;
            var nodeState = await nodeTask;
            var sqlInstances = await sqlTask;
            ct.ThrowIfCancellationRequested();
            if (IsDisposed || Disposing || !ReferenceEquals(_environmentScanCts, request) ||
                key != CurrentEnvironmentKey())
                throw new OperationCanceledException("Environment selection changed during scan.");

            _iisState = iisState; _hostingState = hostingState; _sdkState = sdkState; _nodeState = nodeState; _sqlInstances = sqlInstances;
            // Installation is a prerequisite, never proof of the selected site's identity.
            _iisAutoVerified = false;
            _verifiedIisTarget = null;
            var needsSdk = !readyPublish&&!browser;
            var needsNode = !readyPublish&&requiresNode;
            _runtimesAutoVerified = key.TargetMode != "Remote IIS Server" && _hostingState.Installed &&
                (!needsSdk || _sdkState.Installed) && (!needsNode || _nodeState.Installed);
            _environmentCheckedAt = Environment.TickCount64;
            _scanCompleted = true;
            // Do not create or enumerate installer directories on the UI thread.
            // Installer paths are resolved by the installer page when requested.
            UpdateStepIndicator();
            if (_pageIndex == 2) _scanView?.RefreshCards(GetScanCards());
            UpdateNavigationState();
        }
        finally
        {
            if (acquired) _environmentScanSlots.Release();
            if (ReferenceEquals(_environmentScanCts, request)) _environmentScanCts = null;
            request.Dispose();
        }
    }

    private static string NormalizeAutoHostingRoot(string hostingRoot, string applicationName)
    {
        if (string.IsNullOrWhiteSpace(hostingRoot) || IisHostingPathPolicy.IsSharedContainer(hostingRoot))
            return IisHostingPathPolicy.Suggest(applicationName);

        // A nonempty dedicated root may be explicitly selected.
        return hostingRoot;
    }

    private static string UpdateAutoHostingRootForApplicationName(string hostingRoot, string previousApplicationName, string newApplicationName)
    {
        if (string.IsNullOrWhiteSpace(hostingRoot) ||
            IisHostingPathPolicy.IsSharedContainer(hostingRoot) ||
            string.Equals(Path.TrimEndingDirectorySeparator(hostingRoot), IisHostingPathPolicy.Suggest(previousApplicationName), StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(newApplicationName) ? string.Empty : IisHostingPathPolicy.Suggest(newApplicationName);

        // Preserve a manually chosen dedicated directory.
        return hostingRoot;
    }

    // Only explicit New selection or a verified global Clean invokes this.
    // It changes the current unsaved selection, not live IIS or a saved profile.
    private void SelectNewDedicatedIisTarget()
    {
        _profile.IisSiteSelection = "New";
        _profile.UseDefaultIisWebsite = false;
        _profile.DeploymentLayout = "Single Folder";
        var app = _profile.ApplicationName.Trim();
        _profile.HostingRoot = app.Length == 0 ? "" : IisHostingPathPolicy.Suggest(app);
        var identity = new string(app.Where(c => char.IsAsciiLetterOrDigit(c)).Take(80).ToArray());
        if (identity.Length == 0 && app.Length != 0) identity = "WebApplication";
        if (IisHostingPathPolicy.NeedsNewIdentity(_profile.SiteName)) _profile.SiteName = identity;
        if (IisHostingPathPolicy.NeedsNewIdentity(_profile.AppPoolName)) _profile.AppPoolName = identity.Length == 0 ? "" : identity + "Pool";
    }

    private void ValidateDeploymentLocationPage()
    {
        _appData.GetSettings().ApplyOperationPolicy(_profile);
        if (string.IsNullOrWhiteSpace(_profile.HostingRoot)) throw new InvalidOperationException("Choose a hosted site folder before continuing.");
        if (!Path.IsPathRooted(_profile.HostingRoot)) throw new InvalidOperationException("The hosted site folder must be an absolute Windows path.");
        DeploymentService.RequireFullIisHostingPath(_profile);
        // Hosting selection is saved only with the project profile. For other
        // modes, do not silently rewrite an explicitly selected physical path.
    }

    private void BuildIisSitePage()
    {
        _pageTitle.Text = "IIS site";
        _pageDescription.Text = _profile.UseDefaultIisWebsite
            ? "Default IIS website mode uses port 80. If another IIS site owns the port, deployment is blocked until its binding is explicitly reconfigured."
            : "Choose the HTTP port. Host Header and Health Check are available under Advanced IIS settings.";
        var form = FormGrid();
        var site = new TextBox { Text = _profile.SiteName, Dock = DockStyle.Fill, ReadOnly = true };
        var pool = new TextBox { Text = _profile.AppPoolName, Dock = DockStyle.Fill, ReadOnly = true };
        var port = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = _profile.UseDefaultIisWebsite ? 80 : Math.Clamp(_profile.HttpPort, 1, 65535), Width = 160, Enabled = !_profile.UseDefaultIisWebsite };
        var hostHeader = new TextBox { Text = _profile.HostHeader, Dock = DockStyle.Fill, Enabled = !_profile.UseDefaultIisWebsite };
        var health = new TextBox { Text = _profile.HealthPath, Dock = DockStyle.Fill };
        var portState = new Label { AutoSize = true };
        var advancedToggle = new CheckBox { Text = "Show Advanced IIS settings", AutoSize = true };
        var advancedPanel = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Top, ColumnCount = 1, Visible = false, Padding = new Padding(0, 6, 0, 0) };
        advancedPanel.Controls.Add(new Label { Text = "Host header (optional)", AutoSize = true, ForeColor = Color.DimGray });
        advancedPanel.Controls.Add(hostHeader);
        advancedPanel.Controls.Add(new Label { Text = "Health-check path", AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(0, 8, 0, 0) });
        advancedPanel.Controls.Add(health);
        advancedToggle.CheckedChanged += (_, _) => advancedPanel.Visible = advancedToggle.Checked;

        AddRow(form, "Hosted site folder", new TextBox { Text = _profile.HostingRoot, Dock = DockStyle.Fill, ReadOnly = true });
        AddRow(form, "IIS site name", site);
        AddRow(form, "Application pool", pool);
        AddRow(form, _profile.UseDefaultIisWebsite ? "HTTP port (default)" : "HTTP port", Wrap(port, portState));
        AddRow(form, "Advanced IIS", VerticalWrap(advancedToggle, advancedPanel));
        _content.Controls.Add(form);
        void Update()
        {
            _profile.SiteName = site.Text.Trim(); _profile.AppPoolName = pool.Text.Trim();
            _profile.HttpPort = _profile.UseDefaultIisWebsite ? 80 : (int)port.Value;
            _profile.HostHeader = _profile.UseDefaultIisWebsite ? string.Empty : hostHeader.Text.Trim();
            _profile.HealthPath = health.Text.Trim();
            var usable = _environment.IsPortUsableForSite(_profile.HttpPort, _profile.SiteName, out var portDetail);
            portState.Text = portDetail;
            portState.ForeColor = usable ? (_profile.UseDefaultIisWebsite ? Color.DarkOrange : Color.ForestGreen) : Color.Firebrick;
            UpdateNavigationState();
        }
        port.ValueChanged += (_, _) => Update(); hostHeader.TextChanged += (_, _) => Update(); health.TextChanged += (_, _) => Update();
        Update();
    }

    private async Task ValidateIisSitePageAsync(CancellationToken ct=default)
    {
        // The initial page inventory can reconcile a saved profile; do not leave
        // the page while that task (or its replacement refresh) is still running.
        while (_pageIndex == 3 && _iisPageInventoryTask is { } inventory)
        {
            await inventory.WaitAsync(ct);
            if (ReferenceEquals(inventory, _iisPageInventoryTask)) break;
        }
        try { DeploymentService.RequireFullIisHostingPath(_profile); }
        catch (IOException)
        {
            if (_pageIndex == 7 && !IsRemoteTarget) ShowPage(3);
            throw;
        }
        if (!ReuseSavedIisTarget && _profile.UseDefaultIisWebsite) { _profile.HttpPort = 80; _profile.HostHeader = string.Empty; }
        ct.ThrowIfCancellationRequested();
        // Review may reuse a fresh exact navigation result. The actual engine
        // still checks the live target under its lease before build/activation.
        if (_pageIndex == 7 && FreshIisTarget)
        {
            AppendLog("[IIS][REUSE] Current navigation target verified; deployment preflight remains authoritative.");
            return;
        }
        var owner = _profile;
        var profile = owner.SnapshotForHealth();
        var key = CurrentIisKey();
        _iisAutoVerified = false;
        _verifiedIisTarget = null;
        UpdateStepIndicator();
        try
        {
            var allowInitialPlan = !RequiresExistingIisTarget;
            var existing = await Task.Run(() => ValidateIisNavigationSnapshotAsync(profile, key.Environment.Strategy, allowInitialPlan, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(owner, _profile) || key != CurrentIisKey())
                throw new IOException("IIS target changed during validation. Check the selected site again.");
            // A planned first installation is not a verified existing site.
            if (existing)
            {
                _verifiedIisTarget = key;
                _iisTargetCheckedAt = Environment.TickCount64;
                _iisAutoVerified = true;
            }
        }
        catch (IOException)
        {
            // If Review was reached directly, return to the settings that need correction.
            if (_pageIndex == 7 && !IsRemoteTarget) ShowPage(3);
            throw;
        }
        finally { UpdateStepIndicator(); }
    }

    private async Task<bool> ValidateIisNavigationSnapshotAsync(DeploymentProfile profile,
        TechnologyBuildStrategy strategy, bool allowInitialPlan, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(profile.SiteName)) throw new IOException("IIS site name is required.");
        if (string.IsNullOrWhiteSpace(profile.AppPoolName)) throw new IOException("Application pool name is required.");
        if (profile.TargetMode != "Local Server") throw new IOException("Remote IIS target verification is not supported.");
        DeploymentService.RequireFullIisHostingPath(profile);
        IisEndpoint.Validate(profile);
        var present = await _deployment.GetSitePhysicalPathAsync(profile, ct);
        var browser = strategy is TechnologyBuildStrategy.StaticCopy or TechnologyBuildStrategy.NpmBrowserBuild;
        var classic = strategy is TechnologyBuildStrategy.ClassicMsBuild or TechnologyBuildStrategy.ClassicWebSiteCompiler;
        if (classic) DeploymentService.ValidateClassicHealthPath(profile.HealthPath);
        if (present is null)
        {
            if (!allowInitialPlan || profile.BuildMode != "Full IIS Deploy")
                throw new IOException("IIS site is not present. Open Project / Project IIS Target Settings to select an existing site or explicitly plan a new target for Full IIS Deploy.");
            _ = await _deployment.PlanInitialIisTargetAsync(profile, ct, allowCachedReservations: true);
            return false;
        }
        if (profile.IisSiteSelection == "New") throw new IOException("New site name is already in use.");
        var port = await new IisPortSafety(_runner).InspectAsync(profile, ct, allowCachedReservations: true);
        if (port.BlocksDeployment) throw new IOException(port.Detail);
        await _deployment.ValidateExistingIisTargetReadOnlyAsync(profile, present, ct);
        if (browser) await _deployment.RequireBrowserPoolAsync(profile, ct);
        else if (classic) await _deployment.RequireClassicPoolAsync(profile, ct);
        return true;
    }

    private async Task ShowDeploymentCleanupAsync()
    {
        if (_operationRunning) return;
        using var dialog = new GwdForm { Text = "Deployment Cleanup — review before deletion", Width = 1050, Height = 540, StartPosition = FormStartPosition.CenterParent };
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false };
        list.Columns.Add("Type", 170);
        list.Columns.Add("Path", 540);
        list.Columns.Add("Modified (local)", 160);
        list.Columns.Add("Size (GiB)", 90);
        list.Columns.Add("Status", 100);
        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 52 };
        var refresh = new Button { Text = "Refresh", AutoSize = true };
        var remove = new Button { Text = "Delete selected...", AutoSize = true, Enabled = false };
        var close = new Button { Text = "Close", AutoSize = true };
        toolbar.Controls.Add(refresh); toolbar.Controls.Add(remove); toolbar.Controls.Add(close);
        dialog.Controls.Add(list); dialog.Controls.Add(toolbar);
        close.Click += (_, _) => dialog.Close();
        async Task RefreshAsync()
        {
            refresh.Enabled = false; remove.Enabled = false; list.Items.Clear();
            try
            {
                var candidates = await _deployment.DiscoverDeploymentCleanupAsync(_profile);
                if(candidates.Count==0)
                    list.Items.Add(new ListViewItem(new[]{"No Previous Deployment Found","","","","Not Applicable"}));
                foreach (var candidate in candidates)
                {
                    var item = new ListViewItem(new[] { candidate.Kind, candidate.Path, candidate.ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), (candidate.Bytes / 1073741824d).ToString("F2"), candidate.Kind.Contains("unverified", StringComparison.OrdinalIgnoreCase) ? "UNVERIFIED — LOCKED" : candidate.IsActive ? "ACTIVE — LOCKED" : "Verified / review" }) { Tag = candidate };
                    list.Items.Add(item);
                }
                AppendLog($"[CLEANUP] Inventory completed: {candidates.Count} candidates; no files deleted.");
            }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "Cleanup scan blocked", MessageBoxButtons.OK, MessageBoxIcon.Warning); AppendLog("[CLEANUP] Scan failed: " + ex.Message); }
            finally { refresh.Enabled = true; }
        }
        list.SelectedIndexChanged += (_, _) => remove.Enabled = list.SelectedItems.Count == 1 && list.SelectedItems[0].Tag is DeploymentService.CleanupCandidate c && !c.IsActive;
        refresh.Click += async (_, _) => await RefreshAsync();
        remove.Click += async (_, _) =>
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not DeploymentService.CleanupCandidate selected || selected.IsActive) return;
            var answer = MessageBox.Show(dialog, $"Permanently delete this directory and its contents?\n\n{selected.Path}\n\n{selected.Bytes / 1073741824d:F2} GiB\n\nThis cannot be undone.", "Confirm permanent deletion", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;
            remove.Enabled = false;
            try { await _deployment.DeleteDeploymentCleanupCandidateAsync(_profile, selected.Path); AppendLog("[CLEANUP] Deleted with explicit operator approval: " + selected.Path); }
            catch (Exception ex) { AppendLog("[CLEANUP] Deletion failed: " + ex.Message); MessageBox.Show(dialog, ex.Message, "Deletion blocked", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            await RefreshAsync();
        };
        dialog.Shown += async (_, _) => await RefreshAsync();
        dialog.ShowDialog(this);
    }

    private void RequestDeploymentCancellation()
    {
        var request = _deploymentCts;
        if (!_operationRunning || request is null || request.IsCancellationRequested || _deploymentCancelConfirmationOpen) return;
        _deploymentCancelConfirmationOpen = true;
        try
        {
            var answer = MessageBox.Show(this,
                _standardFolderPublishRunning ? "Cancel the current Publish / Copy? Already copied files are not rolled back; temporary output will be removed." :
                DirectCompileOnly ? "Cancel the current compilation? The compiler process will be stopped. No deployment or recovery will run." :
                "Cancel the current deployment? Running build processes will be stopped and Deployment Manager will clean staging/failed files and restore the previous hosted site where possible.",
                DirectCompileOnly ? "Cancel compile" : "Cancel deployment", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            // WinForms modal loops pump async continuations. The original
            // deployment may already have finished while the prompt was open.
            if (answer != DialogResult.Yes || !_operationRunning || !ReferenceEquals(request, _deploymentCts)) return;
            if (request.IsCancellationRequested || IsDisposed || Disposing) return;
            request.Cancel();
            AppendLog(_standardFolderPublishRunning ? "[CANCEL] Operator requested Publish / Copy cancellation." :
                DirectCompileOnly ? "[CANCEL] Operator requested compile cancellation." : "[CANCEL] Operator requested deployment cancellation. Stopping active process tree and preparing cleanup...");
        }
        finally
        {
            _deploymentCancelConfirmationOpen = false;
            if (!IsDisposed && !Disposing) UpdateNavigationState();
        }
    }

    private void SetDeploymentWork(string stage)
    {
        _deploymentUiWork = new DeploymentWorkProgress(stage, System.Diagnostics.Stopwatch.GetTimestamp());
        OperationPerformanceBaseline.Current?.MarkPhase(stage);
        RenderDeploymentWork();
    }

    private void RenderDeploymentWork()
    {
        if (IsDisposed || Disposing) return;
        // The build trace reports its currently executing measurement and, for
        // known workspace work, the real count. Other stages remain indeterminate.
        var candidates = new[] { _deploymentUiWork, _deployment.CurrentIisWork, _deployment.LastPerformanceSnapshot?.CurrentWork };
        var work = candidates.Where(x => x is not null).OrderByDescending(x => x!.StartedTimestamp).FirstOrDefault();
        if (work is null) return;
        var stamp = Interlocked.Read(ref _lastDeploymentLogStamp);
        var quiet = stamp == 0 ? 0 : System.Diagnostics.Stopwatch.GetElapsedTime(stamp).TotalSeconds;
        var count = work.Total is > 0 ? $" · {work.Completed:N0}/{work.Total.Value:N0} ({work.Percent}%)"
            : work.Completed > 0 ? $" · {work.Completed:N0} items" : "";
        _reviewView?.ShowWorkProgress($"{work.Stage}{count} · Stage {work.Elapsed:hh\\:mm\\:ss} · Last log {quiet:0}s ago");
        if (work.Percent is int percent)
        {
            if (_progress.Style != ProgressBarStyle.Continuous) _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = percent;
            _progress.AccessibleName = "Current stage item completion (not total deployment completion)";
        }
        else
        {
            if (_progress.Style != ProgressBarStyle.Marquee) _progress.Style = ProgressBarStyle.Marquee;
            _progress.AccessibleName = "Deployment stage running; total work is unknown";
        }
    }

    private readonly System.Windows.Forms.Timer _cleanupSchedule = new() { Interval = 15 * 60 * 1000 };
    private Task? _cleanupWorker;
    private CancellationTokenSource? _v345CleanupCancellation;
    private bool _cleanupStartQueued;
    private async void QueueCleanupAfterSuccess()
    {
        if (_cleanupStartQueued || IsDisposed || Disposing) return;
        _cleanupStartQueued = true;
        try
        {
            await Task.Yield();
            while (!IsDisposed && !Disposing && !_operationRunning &&
                (_pageActionRunning || _navigationInProgress || _autoDeployRunning || _utilityMutationRunning || _cleanupWorker is { IsCompleted: false }))
                await Task.Delay(100);
            StartV345Cleanup();
        }
        finally { _cleanupStartQueued = false; }
    }

    private void RefreshSoftwareOperationPolicy()
    {
        var settings = _appData.GetSettings();
        if (settings.IsReadOnlyFallback) return; // Display only; operation entry points reject unreadable settings.
        settings.ApplyOperationPolicy(_profile);
    }

    private void StartV345Cleanup()
    {
        if (IsDisposed || Disposing || _operationRunning || _pageActionRunning || _autoDeployRunning ||
            _utilityMutationRunning || _utilityShutdownPending || _cleanupWorker is { IsCompleted: false }) return;
        var settings = _appData.GetSettings();
        if (settings.IsReadOnlyFallback || !settings.BuildCleanup.BackgroundCleanupAfterSuccess) return;
        _v345CleanupCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _v345CleanupCancellation = cancellation;
        var root = _appData.Root;
        _cleanupWorker = Task.Run(async () =>
        {
            try
            {
                await PostSuccessArtifactCleanup.RunAsync(root, message =>
                {
                    if (!IsDisposed && !Disposing && IsHandleCreated)
                        BeginInvoke(new Action(() => { if (!IsDisposed && !Disposing) AppendLog(message); }));
                }, cancellation.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                try { InternalDiagnostics.Record(ex, "V345 background cleanup"); } catch { }
            }
        });
    }

    private async Task DeployAsync()
    {
        if (DirectCompileOnly)
            throw new InvalidOperationException("Compile Only must use its independent source operation.");
        if (BuildDependencyModes.IsSimpleIisMode(_profile.BuildMode))
            throw new InvalidOperationException("The selected standard copy mode must use its independent operation. For other technologies choose Full.");
        using var baseline = BeginSelectedPerformanceBaseline("GUI " + _profile.BuildMode);
        baseline?.MarkPhase("Deployment selection / preflight");
        RequireSavedProjectProfile();
        _appData.GetSettings().ApplyOperationPolicy(_profile);
        if(!StandardModeAllowed||!TechnologyDatabaseAllowed)throw new InvalidOperationException("Selected technology, build mode or database settings are incompatible. Classic SQL requires existing local Windows Authentication.");
        if (!_autoDeployRunning) _sqlResetAttempted = false;
        _profile.SqlFullDeployConnectionString = null;
        RequireCurrentSqliteInstallConsent(_profile);
        var isFastLocalTest = string.Equals(_profile.BuildMode, "Fast Local Test", StringComparison.OrdinalIgnoreCase);
        var reuseIisTarget = ReuseSavedIisTarget;
        var requireExistingIisTarget = RequiresExistingIisTarget;
        try { DeploymentService.RequireFullIisHostingPath(_profile); }
        catch (IOException) { ShowPage(3); throw; }
        // Optional protections being OFF are an accepted project choice, not a reason to interrupt Deploy.
        // Validate storage before recording an attempted deployment or entering recovery handling.
        var storageProfile = _profile.SnapshotForHealth();
        await Task.Run(() => ProjectStorage.Validate(storageProfile));
        if (!isFastLocalTest && _profile.UseDefaultIisWebsite)
        {
            if (MessageBox.Show(this,
                @"Default website: C:\inetpub\wwwroot, port 80. Confirm that the folder is dedicated to this application. Other site bindings are not taken over automatically. Persistent database/data are not deleted.",
                "Confirm default IIS target", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        }
        if(!isFastLocalTest&&ClassicWorkflow&&_profile.DatabaseMode!=DatabaseContract.None)
        {
            if(MessageBox.Show(this,
                "Classic deployment uses the selected EXISTING database. GWD verifies placement/identity and binds web.config, but does not restore data or reverse application-written schema changes. Confirm you have an independently verified database backup and that the application will not perform an unreviewed migration.",
                "Confirm existing database protection",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        }
        DeploymentService.InitialIisTargetPlan? initialTarget=null;
        if(!isFastLocalTest&&!requireExistingIisTarget&&_profile.TargetMode=="Local Server"&&_profile.BuildMode=="Full IIS Deploy")
        {
            var snapshot=_profile.SnapshotForHealth();
            if(await Task.Run(()=>_deployment.GetSitePhysicalPathAsync(snapshot)) is null)
            {
                initialTarget=await Task.Run(()=>_deployment.PlanInitialIisTargetAsync(snapshot,allowCachedReservations:true));
                // The explicit Full Deploy action authorizes this selected
                // dedicated target. The read-only plan proves it is free;
                // authorization is revalidated under the exclusive lease and
                // creation is still delayed until verified Build output.
                AppendLog("[IIS] Selected site is absent; first-install plan: " + initialTarget.Site +
                    " / " + initialTarget.Pool + " / " + initialTarget.Root + ". No existing IIS object will be adopted.");
                if (!Directory.Exists(initialTarget.Root))
                    AppendLog("[IIS] Previous hosted folder does not exist; no previous application payload to replace.");
            }
        }
        // A recent exact SQL receipt is reused only for unchanged inputs;
        // a real failed or stale verification still prevents Build/IIS mutation.
        // Materializing a source-derived credential for this operation must
        // not turn it into a permanent operator override after the attempt.
        var sourceDerivedSqlCredential = FullDeploySqlStage && !_profile.SqlCredentialConfigured;
        if (FullDeploySqlStage && !await VerifySourceSqlBeforeBuildAsync(_autoDeployCts?.Token ?? CancellationToken.None))
        {
            if (_autoDeployRunning) _showFullSqlAfterAuto = true;
            else ShowPage(5);
            return;
        }
        CancelBackgroundVerification();
        _v345CleanupCancellation?.Cancel();
        using var request = new CancellationTokenSource();
        var ct = request.Token;
        IDisposable? cleanupOperationLease = null;
        var deploymentStopwatch = System.Diagnostics.Stopwatch.StartNew();
        using var elapsedTimer = new System.Windows.Forms.Timer { Interval = 500 };
        var codeQuality = new CodeQualitySession();
        DeploymentHistoryRecord? historyAttempt = null;
        string? stagedPublish = null;
        string? publish = null;
        string? previousSitePath = null;
        IDisposable? iisAttempt = null;
        IDisposable? publishCleanup = null;
        var engineEntered = false;
        var priorRecoveryReview = _persistentState.RequiresRecoveryReview;
        string? v345SuccessMessage = null;
        string? v345SuccessTitle = null;
        var runtimeStatus = isFastLocalTest ? "NOT_APPLICABLE" : "NOT_VERIFIED";
        _deploymentCts = request;
        _operationRunning = true;
        try
        {
            UpdateNavigationState();
            AcknowledgeTrayAlert();
            _deploymentElapsedText = "Elapsed: 00:00:00";
            _reviewView?.ShowElapsed(_deploymentElapsedText);
            _deployment.ResetPerformanceSnapshot();
            Interlocked.Exchange(ref _lastDeploymentLogStamp, System.Diagnostics.Stopwatch.GetTimestamp());
            SetDeploymentWork("Preparing deployment");
            cleanupOperationLease = await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(_appData.Root, ct);
            elapsedTimer.Tick += (_, _) =>
            {
                _deploymentElapsedText = $"Elapsed: {deploymentStopwatch.Elapsed:hh\\:mm\\:ss}";
                _reviewView?.ShowElapsed(_deploymentElapsedText);
                RenderDeploymentWork();
            };
            elapsedTimer.Start();
            _deploymentStatus = "DEPLOYMENT IN PROGRESS";
            _projectOutcomeIsCurrent = true;
            _persistentState.CurrentProjectHasRecordedResult = true;
            _persistentState.LastResult = "InProgress";
            _persistentState.LastAttemptRejectedBeforeMutation = false;
            _persistentState.PriorRecoveryReviewRequired = priorRecoveryReview;
            _persistentState.LastRuntimeVerification = runtimeStatus;
            UpdateDeploymentIndicator();
            SetDeploymentWork("Saving deployment state and profile");
            await Task.Run(() => _appData.SaveState(_persistentState), ct);
            ct.ThrowIfCancellationRequested();
            AppendLog("[PREPARE] Rechecking saved project profile; no duplicate snapshot is created.");
            RequireSavedProjectProfile();
            ct.ThrowIfCancellationRequested();
            SetDeploymentWork("Recording deployment history");
            AppendLog("[PREPARE] Recording deployment history...");
            try
            {
                // History may inspect source metadata and synchronously append to disk.
                historyAttempt = await Task.Run(() => _history.BeginAttempt(_profile, _logService.LogFile));
                AppendLog($"[HISTORY] Deployment attempt recorded. Project ID: {historyAttempt.ProjectId}; Attempt ID: {historyAttempt.AttemptId}; Version: {(string.IsNullOrWhiteSpace(historyAttempt.ApplicationVersion) ? "unknown" : historyAttempt.ApplicationVersion)}");
            }
            catch (Exception historyEx)
            {
                AppendLog("[HISTORY] Warning: could not start persistent deployment-history record: " + historyEx.Message);
            }
            ct.ThrowIfCancellationRequested();
            SetDeploymentWork("Initializing diagnostics");
            AppendLog("[PREPARE] Initializing Code Quality collector (metadata only; verified source inventory will be reused)...");
            codeQuality.Start(_appData, _profile, historyAttempt?.ProjectId ?? "unknown", historyAttempt?.AttemptId ?? Guid.NewGuid().ToString("N"));
            _runner.CodeQuality = codeQuality;
            AppendLog("[PREPARE] Diagnostics initialized; proceeding to deployment preflight.");
            ct.ThrowIfCancellationRequested();
            engineEntered = true;
            var isRemote = _profile.TargetMode == "Remote IIS Server" && !isFastLocalTest;
            if (isRemote) throw new InvalidOperationException("Remote IIS deployment is blocked until equivalent target-side IIS safety checks and locking are verified. No remote changes were made.");
            if (!isFastLocalTest)
            {
                SetDeploymentWork("Acquiring IIS target lease");
                AppendLog("[PREFLIGHT] Acquiring exclusive IIS target lease...");
                ct.ThrowIfCancellationRequested();
                iisAttempt = await Task.Run(() => _deployment.BeginIisAttempt(_profile, historyAttempt?.AttemptId, allowFullRedeployRecovery: true));
                if(initialTarget is not null)
                    await Task.Run(()=>_deployment.AuthorizeInitialIisProvisionAsync(_profile,initialTarget,ct));
                await Task.Run(() => _deployment.ValidateIisPreflightAsync(_profile, ct, requireExistingTarget: requireExistingIisTarget,
                    allowCachedReservations: initialTarget is not null));
                if (_deployment.IsFullRedeployRecovery)
                {
                    UpdateDashboard();
                    AppendLog("[RECOVERY] Explicit retry mode: " + _profile.BuildMode + "; selected protection settings remain unchanged.");
                }
            }
            if (!isRemote && !isFastLocalTest)
            {
                previousSitePath = await Task.Run(() => _deployment.GetSitePhysicalPathAsync(_profile, ct));
                await Task.Run(() => _deployment.ValidatePreviousPayloadBackupPolicy(_profile, previousSitePath), ct);
            }
            AppendLog($"Starting deployment. Target mode: {_profile.TargetMode}; Build mode: {BuildDependencyModes.DisplayMode(_profile.BuildMode)}; Dependency mode: {_profile.DependencyResolutionMode}; Offline build: {_profile.OfflineBuild}");
            if (!IndependentSqlWorkflow && !isFastLocalTest && !isRemote && DatabaseContract.NeedsSql(_profile))
            {
                SetDeploymentWork("SQL connectivity");
                AppendLog("[PREFLIGHT] Verifying SQL administrative connectivity...");
                if(ClassicWorkflow)await Task.Run(()=>_deployment.RequireClassicDatabaseAsync(_profile,ct),ct);
                else await VerifySqlWithTimedRecoveryAsync(ct, allowReset: !_autoSelectedSqlInstance);
            }
            ct.ThrowIfCancellationRequested();
            SetDeploymentWork("Source preparation / build plan");
            AppendLog("[BUILD] Entering source preparation and build-plan selection...");
            _deployment.IisStage("BUILD", "RUNNING");
            // Service methods mix synchronous filesystem work and asynchronous commands.
            // Start them on the pool to avoid capturing the WinForms context.
            // Await each stage; deployment mutations and rollback stay serialized.
            publishCleanup = _deployment.BeginTemporaryPublishCleanup(_profile);
            stagedPublish = await Task.Run(() => _deployment.PublishAsync(_profile, ct));
            _deployment.IisStage("BUILD", "PASS");
            if (!isFastLocalTest) AppendLog("[PUBLISH] Output produced successfully. IIS file activation is a separate stage.");
            if (isFastLocalTest)
            {
                publish = stagedPublish;
                AppendLog("[LOCAL] Compile validation passed. IIS, database preparation, remote transfer, health request, and hosted files were not touched.");
            }
            else
            {
                // Publish is independent of database availability. The existing
                // deploy engine still needs the selected database and permissions
                // before changing hosted files; creation belongs to the utility.
                if (IndependentSqlWorkflow)
                {
                    SetDeploymentWork("Existing database activation check");
                    var databaseExists = await Task.Run(() => _sql.VerifyExistingDatabaseForActivationAsync(_profile, ct), ct);
                    if (!databaseExists) throw new IOException("Selected SQL database is missing. Create it explicitly in project database settings or with SQL Server Utility; build output was produced, no hosted files were changed.");
                }
                SetDeploymentWork("Activation / staging validation");
                AppendLog("Activating selected hosted site folder...");
                publish = await Task.Run(() => _deployment.ActivateStagingAsync(_profile, stagedPublish, ct,
                    approveExistingOverlay: files => (bool)Invoke(new Func<bool>(() =>
                    {
                        var preview = string.Join("\r\n", files.Take(12));
                        if (files.Count > 12) preview += $"\r\n... and {files.Count - 12} more";
                        return MessageBox.Show(this,
                            $"The existing dedicated IIS application matches the published startup entry.\r\n\r\nSite: {_profile.SiteName}\r\nFolder: {_profile.HostingRoot}\r\n\r\n{files.Count} existing file(s) have the same relative path as the new publish but lack prior GWD ownership evidence.\r\n{preview}\r\n\r\nReplace these conflicting files with this publish? Unknown files outside the publish and protected persistent data will not be deleted. Backup and rollback remain as selected in Settings.",
                            "Confirm existing application update", MessageBoxButtons.YesNo,
                            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
                    }))));
                stagedPublish = null;
                SetDeploymentWork(reuseIisTarget ? "Verifying existing IIS target" : "Configuring IIS");
                AppendLog(reuseIisTarget ? "Retaining the existing IIS site, pool and physical path..." : "Configuring IIS site and application pool...");
                _deployment.IisStage("CONFIGURE", "RUNNING");
                var currentPath = await _deployment.GetSitePhysicalPathAsync(_profile, ct);
                if (reuseIisTarget && (string.IsNullOrWhiteSpace(currentPath) ||
                    !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentPath)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(publish)), StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Saved IIS path changed. No path rewrite is permitted for repeat deployment. Review Project IIS Target Settings.");
                if (!reuseIisTarget && currentPath is not null && !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(currentPath)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(publish)), StringComparison.OrdinalIgnoreCase) &&
                    MessageBox.Show(this, $"Change the physical path of {_profile.SiteName}?\r\n{currentPath} → {publish}", "Confirm IIS path change", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    throw new OperationCanceledException("IIS physical path change declined.");
                // No path change authorization for a repeat Single Folder deployment.
                await Task.Run(() => _deployment.ConfigureIisAsync(_profile, publish, ct, reuseIisTarget ? null : currentPath, reuseIisTarget ? null : publish));
                _deployment.IisStage("CONFIGURE", "PASS");
                SetDeploymentWork("Database preparation");
                await Task.Run(() => _deployment.PrepareDatabaseForActivationAsync(_profile, publish, ct, requireExistingSqlDatabase: IndependentSqlWorkflow));
                SetDeploymentWork("Starting IIS");
                _deployment.IisStage("START", "RUNNING");
                await Task.Run(() => _deployment.RestartAppAsync(_profile, ct));
                _deployment.IisStage("START", "PASS");
                SetDeploymentWork("Deployment completion / runtime policy");
                var health = await Task.Run(() => _deployment.CompleteDeploymentRuntimeAsync(_profile, publish, ct), ct);
                runtimeStatus = _deployment.RuntimeVerificationSummary;
            }

            if (!isFastLocalTest)
            {
                SetDeploymentWork("Commit completed deployment");
                _deployment.IisStage("COMMIT", "RUNNING");
            }
            if (!isFastLocalTest)
            {
                _deployment.IisStage("COMMIT", "PASS");
                // Publish the success marker while the IIS recovery journal and rollback
                // ownership are still active. A marker-write failure must not disable rollback.
                await Task.Run(() => _deployment.MarkDeploymentSuccessful(publish));
                await Task.Run(() => _deployment.ResolveIisAttempt());
                // Persistent successful-build state must not advance before the
                // attempt and deployment completion markers have both succeeded.
                try { await Task.Run(() => _deployment.FinalizeSuccessfulDeployment(_profile, publish)); } catch (Exception cleanupEx) { AppendLog("[CLEANUP] Post-success cleanup warning: " + cleanupEx.Message); }
                try { await Task.Run(() => _deployment.CleanupCommittedAttempt(_profile)); } catch (Exception cleanupEx) { AppendLog("[CLEANUP] Current-attempt cleanup warning: " + cleanupEx.Message); }
                if (initialTarget is not null) _profile.IisSiteSelection = "Existing";
                _lastSuccessfulPublishPath = publish;
            }
            _deploymentStatus = isFastLocalTest ? "COMPILE ONLY PASSED — HOSTED IIS UNCHANGED" : "DEPLOYMENT SUCCESSFUL — Runtime: " + runtimeStatus;
            _persistentState.LastResult = "Successful";
            _persistentState.LastAttemptRejectedBeforeMutation = false;
            _persistentState.PriorRecoveryReviewRequired = false;
            _persistentState.LastRuntimeVerification = runtimeStatus;
            UpdateDeploymentIndicator();
            if (!isFastLocalTest) ShowTrayDeploymentResult(true);
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 100;
            _reviewView?.ShowWorkProgress(isFastLocalTest ? "Build completed" : "Deployment completed; runtime: " + runtimeStatus);
            var host = IisEndpoint.DisplayHost(_profile);
            var successUrl = _profile.HttpPort == 80 ? $"http://{host}" : $"http://{host}:{_profile.HttpPort}";
            AppendLog(isFastLocalTest ? "FAST LOCAL TEST SUCCESSFUL — no deployment was performed." : $"DEPLOYMENT SUCCESSFUL: {successUrl}; Runtime: {runtimeStatus}");
            // Do not count time spent reading/dismissing the success dialog as deployment runtime.
            deploymentStopwatch.Stop();
            _deployment.RecordOperationToSuccess(deploymentStopwatch.Elapsed);
            baseline?.Complete("SUCCESS");
            elapsedTimer.Stop();
            v345SuccessMessage = isFastLocalTest ? "Compile Only successful.\r\n\r\nRequired incremental builds completed; IIS and hosted files were not changed." : $"Deployment successful.\r\nRuntime: {runtimeStatus}\r\n\r\n{successUrl}";
            v345SuccessTitle = isFastLocalTest ? "Compile Only successful" : "Deployment successful";
            // Capture the immutable message inputs now; notification I/O is not
            // on the successful operation's critical path.
            _ = NotifyDeploymentOutcomeAsync(isFastLocalTest, historyAttempt?.ApplicationVersion, historyAttempt?.AttemptId, deploymentStopwatch.Elapsed, isFastLocalTest ? null : successUrl);

        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            var rejected = iisAttempt is not null &&
                await Task.Run(() => _deployment.TryFinalizeRejectedIisPreflight());
            _persistentState.LastAttemptRejectedBeforeMutation = rejected;
            _persistentState.PriorRecoveryReviewRequired = priorRecoveryReview;
            _deploymentStatus = rejected ? "DEPLOYMENT CANCELLED — NO IIS OR HOSTED FILE MUTATION" : "DEPLOYMENT CANCELLED";
            _persistentState.LastResult = "Cancelled";
            UpdateDeploymentIndicator();
            if (!engineEntered)
            {
                AppendLog("[CANCEL] Deployment cancelled during preparation; the deployment engine was not started.");
                baseline?.Complete("CANCELLED");
                return;
            }
            if (rejected)
            {
                AppendLog("[CANCEL] Read-only IIS preflight cancelled. No rollback required for this attempt.");
                baseline?.Complete("CANCELLED_BEFORE_MUTATION");
                MessageBox.Show(this, "Deployment cancelled before changing IIS or hosted files. No rollback is required for this attempt." +
                    (priorRecoveryReview ? "\r\nA prior recovery warning is retained." : ""),
                    "Deployment cancelled", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var rollbackRequested = _deployment.AutomaticRollbackForCurrentAttempt;
            SetDeploymentWork(rollbackRequested ? "Cancellation / rollback" : "Cancellation / target safety");
            AppendLog(rollbackRequested ? "[CANCEL] Cancellation acknowledged; selected rollback policy applies." : "[CANCEL] Automatic Rollback is OFF; only necessary target-safety handling will run.");
            var cleanupOk = true;
            try
            {
                if (!isFastLocalTest && _profile.TargetMode != "Remote IIS Server")
                {
                    await Task.Run(() => _deployment.CleanupFailedDeploymentAsync(_profile, publish, previousSitePath, CancellationToken.None));
                }

                AppendLog("[CANCEL] Failure handling completed. The attempt journal records the file and IIS state.");
            }
            catch (Exception cleanupEx)
            {
                cleanupOk = false;
                _deploymentStatus = "DEPLOYMENT CANCELLED — RECOVERY FAILED";
                _persistentState.LastResult = "RecoveryFailed";
                UpdateDeploymentIndicator();
                AppendLog("[CANCEL] Cleanup/recovery FAILED: " + cleanupEx);
                ShowTrayDeploymentResult(false);
            }
            deploymentStopwatch.Stop();
            baseline?.Complete(cleanupOk ? "CANCELLED" : "RECOVERY_FAILED");
            elapsedTimer.Stop();
            await NotifyDeploymentOutcomeAsync(isFastLocalTest, historyAttempt?.ApplicationVersion, historyAttempt?.AttemptId, deploymentStopwatch.Elapsed, null);
            MessageBox.Show(this,
                cleanupOk ? (rollbackRequested ? "Deployment cancelled. Failure handling completed; inspect the log for the actual restoration result." : "Deployment cancelled. Automatic rollback was OFF; inspect the log for IIS state and any retained incomplete-transfer evidence. No previous application payload was restored automatically.") : "Deployment cancelled and cleanup/recovery FAILED. Previous deployment state is uncertain. Review the log before retrying.",
                "Deployment cancelled", MessageBoxButtons.OK, cleanupOk ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            var rejected = iisAttempt is not null &&
                await Task.Run(() => _deployment.TryFinalizeRejectedIisPreflight());
            _persistentState.LastAttemptRejectedBeforeMutation = rejected;
            _persistentState.PriorRecoveryReviewRequired = priorRecoveryReview;
            _deploymentStatus = rejected ? "DEPLOYMENT REJECTED — NO IIS OR HOSTED FILE MUTATION" : "DEPLOYMENT UNSUCCESSFUL";
            _persistentState.LastResult = "Failed";
            UpdateDeploymentIndicator();
            var rollbackRequested = _deployment.AutomaticRollbackForCurrentAttempt;
            SetDeploymentWork(rejected ? "No hosted mutation — build or target rejection" : rollbackRequested ? "Failure diagnostics / rollback" : "Failure diagnostics / target safety");
            AppendLog("DEPLOYMENT UNSUCCESSFUL: " + ex);
            if (!engineEntered)
            {
                baseline?.Complete("FAILED_BEFORE_ENGINE");
                MessageBox.Show(this, "Deployment preparation failed; the deployment engine was not started.\r\n\r\n" +
                    SecretRedactor.Redact(ex.Message), "Deployment preparation failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            // A proven read-only rejection cannot require live IIS event-log diagnostics.
            try { if (!rejected && iisAttempt is not null) await Task.Run(() => _deployment.CollectIisFailureDiagnosticsAsync(_profile)); }
            catch (Exception diagnosticEx) { AppendLog("[DIAGNOSTICS] Collection failed; primary deployment error preserved: " + diagnosticEx); }
            var recoveryFailed = false;
            try
            {
                if (!rejected && !isFastLocalTest && _profile.TargetMode != "Remote IIS Server") await Task.Run(() => _deployment.CleanupFailedDeploymentAsync(_profile, publish, previousSitePath, CancellationToken.None));

            }
            catch (Exception cleanupEx)
            {
                recoveryFailed = true;
                _deploymentStatus = "DEPLOYMENT FAILED — RECOVERY FAILED";
                _persistentState.LastResult = "RecoveryFailed";
                UpdateDeploymentIndicator();
                AppendLog("[CLEANUP] Recovery FAILED: " + cleanupEx);
            }
            ShowTrayDeploymentResult(false);
            _lastErrorReportPath = null;
            string diagnosticLocation;
            try
            {
                _lastErrorReportPath = CreateErrorReport(ex);
                diagnosticLocation = "Diagnostic report saved to:\r\n" + _lastErrorReportPath;
            }
            catch (Exception reportError)
            {
                // A secondary diagnostics failure must NEVER replace the
                // original deployment/rollback exception on screen or propagate
                // into Auto Deploy as though it were the primary failure.
                InternalDiagnostics.Record(reportError, "Create deployment failure report");
                try { AppendLog("[DIAGNOSTICS] Error report unavailable (original deploy error preserved): " + reportError.Message); }
                catch (Exception secondaryLogError)
                {
                    InternalDiagnostics.Record(secondaryLogError, "Log diagnostic report failure");
                }
                diagnosticLocation = "Diagnostic report unavailable; original deployment error shown above.\r\n" +
                    "Active log: " + _logService.LogFile;
            }
            deploymentStopwatch.Stop();
            baseline?.Complete(recoveryFailed ? "RECOVERY_FAILED" : rejected ? "REJECTED_BEFORE_MUTATION" : "FAILED");
            elapsedTimer.Stop();
            await NotifyDeploymentOutcomeAsync(isFastLocalTest, historyAttempt?.ApplicationVersion, historyAttempt?.AttemptId, deploymentStopwatch.Elapsed, null);
            MessageBox.Show(
                this,
                (rejected ? "Deployment failed before changing IIS or hosted files. No rollback is required for this attempt.\r\n" +
                    (priorRecoveryReview ? "A prior recovery warning is retained.\r\n" : "") + "\r\n" :
                    recoveryFailed ? "Deployment failed AND recovery failed. Previous deployment state is uncertain.\r\n\r\n" :
                    rollbackRequested ? "Deployment unsuccessful. Inspect the log for the actual rollback result.\r\n\r\n" :
                    "Deployment unsuccessful. Automatic rollback was OFF; no previous application payload was restored automatically. Inspect the retained target-safety evidence.\r\n\r\n") +
                GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message) + "\r\n\r\n" +
                diagnosticLocation,
                "Deployment unsuccessful",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            try
            {
                if (publishCleanup is not null)
                {
                    try { await Task.Run(() => publishCleanup.Dispose()); }
                    catch (Exception cleanupEx) { AppendLog("[CLEANUP] OUTPUT_CLEANUP_BLOCKED: " + cleanupEx.Message); }
                }
                try
                {
                    await Task.Run(() => iisAttempt?.Dispose());
                    if (iisAttempt is not null) _deployment.RecordFinalIisStageTimings();
                }
                catch (Exception journalEx) { AppendLog("[IIS] Could not finalize attempt journal/timing: " + journalEx.Message); }
                var qualityResult = _persistentState.LastResult == "Successful" ? "Successful" : _persistentState.LastResult == "Cancelled" ? "Cancelled" : "Failed";
                await Task.Run(() => codeQuality.Finish(qualityResult));
                _runner.CodeQuality = null;
                deploymentStopwatch.Stop();
                if (historyAttempt is not null)
                {
                    try
                    {
                        var historyResult = _persistentState.LastResult == "Successful" ? "Successful" : (_persistentState.LastResult == "Cancelled" ? "Cancelled" : (_persistentState.LastResult == "RecoveryFailed" ? "RecoveryFailed" : "Failed"));
                        await Task.Run(() => _history.CompleteAttempt(historyAttempt, _profile, historyResult, deploymentStopwatch.Elapsed, publish ?? _profile.HostingRoot, _deployment.LastPerformanceSnapshot));
                        AppendLog($"[HISTORY] Deployment attempt finalized: {historyResult}; elapsed {deploymentStopwatch.Elapsed:hh\\:mm\\:ss}.");
                    }
                    catch (Exception historyEx)
                    {
                        AppendLog("[HISTORY] Warning: could not finalize persistent deployment-history record: " + historyEx.Message);
                    }
                }
                elapsedTimer.Stop();
                _deploymentElapsedText = $"Elapsed: {deploymentStopwatch.Elapsed:hh\\:mm\\:ss}";
                _reviewView?.ShowElapsed(_deploymentElapsedText, ReviewElapsedColor());
                AppendLog($"Deployment elapsed time: {deploymentStopwatch.Elapsed:hh\\:mm\\:ss}");
                _persistentState.UpdatedAt = DateTime.Now;
                try { await Task.Run(() => _appData.SaveState(_persistentState)); }
                catch (Exception stateError)
                {
                    InternalDiagnostics.Record(stateError, "Persist final deployment state");
                    NotifyUi(UiNoticeKind.Warning, "Deployment result could not be written to the local state file. See the log and attempt history.");
                }
            }
            finally
            {
                try
                {
                    _profile.SqlFullDeployConnectionString = null;
                    if (sourceDerivedSqlCredential)
                    {
                        _profile.SqlPassword = "";
                        _profile.SqlCredentialConfigured = false;
                    }
                    _deploymentCts = null;
                    _operationRunning = false;
                    _deploymentUiWork = null;
                    if (!IsDisposed && !Disposing)
                    {
                        try
                        {
                            _progress.Style = ProgressBarStyle.Continuous;
                            _progress.Value = _persistentState.LastResult == "Successful" ? 100 : 0;
                            _progress.AccessibleName = "Last deployment outcome; not a running estimate";
                            UpdateDeploymentIndicator();
                            if (_pageIndex == _steps.Length - 1)
                            {
                                _next.Text = _persistentState.LastResult switch
                                {
                                    "Failed" or "RecoveryFailed" => "Retry Deploy",
                                    "Successful" => "Deploy Again",
                                    _ => "Deploy"
                                };
                                // BuildReviewPage uses the operation flag when setting
                                // local Enabled values, not just the parent panel.
                                BuildReviewPageRefresh();
                            }
                        }
                        finally { UpdateNavigationState(); }
                    }
                }
                finally { cleanupOperationLease?.Dispose(); }
            }
        }
        if (v345SuccessMessage is not null && !IsDisposed && !Disposing)
        {
            // Persist only the successful first-install transition after all
            // deployment leases are released. A profile save failure cannot
            // undo a successful deployment or trigger recovery.
            if (initialTarget is not null && !await SaveSelectedProjectAsync(choosePath: false))
                AppendLog("[PROFILE] First installation succeeded; save the Existing IIS selection explicitly before the next deployment.");
            // The outcome is durable and all operation leases have been released.
            // A modeless success window leaves the main UI and hosted runtime usable.
            var dialog = new GwdForm { Text = v345SuccessTitle!, StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                ShowInTaskbar = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(18),
                FlowDirection = FlowDirection.TopDown, WrapContents = false };
            var message = new Label { Text = v345SuccessMessage, AutoSize = true, MaximumSize = new Size(600, 0) };
            var close = new Button { Text = "OK", AutoSize = true };
            close.Click += (_, _) => dialog.Close();
            panel.Controls.Add(message); panel.Controls.Add(close); dialog.Controls.Add(panel);
            dialog.AcceptButton = close;
            dialog.Shown += (_, _) => QueueCleanupAfterSuccess();
            dialog.Show(this);
        }
    }


    private async Task NotifyDeploymentOutcomeAsync(bool fastLocalTest, string? version, string? attemptId, TimeSpan elapsed, string? url)
    {
        // A notification is best effort. It must never trigger deployment rollback
        // or replace the real deployment result, including recovery failures.
        try
        {
            var result = _persistentState.LastResult;
            var settings = EmailNotificationService.Load();
            if (!settings.ShouldNotify(result)) return;
            var operation = fastLocalTest ? "Compile Only (no IIS deployment)" : "Deployment";
            var project = EmailNotificationService.SingleLine(_profile.ApplicationName);
            var release = EmailNotificationService.SingleLine(version ?? "Unknown");
            var subject = $"[GWD] {project} {release} - {operation}: {result}";
            var body = $"Project: {project}\r\nVersion: {release}\r\nOperation: {operation}\r\nResult: {result}\r\nAttempt: {EmailNotificationService.SingleLine(attemptId ?? "Unknown")}\r\nFinished: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}\r\nElapsed: {elapsed:c}\r\n";
            // Do not email raw logs, exception messages, credentials, or database details.
            if (!string.IsNullOrWhiteSpace(url)) body += $"Site: {EmailNotificationService.SingleLine(url)}\r\nRuntime: {EmailNotificationService.SingleLine(_persistentState.LastRuntimeVerification)}\r\n";
            if (result == "RecoveryFailed") body += "Recovery failed. Previous deployment state is uncertain. Review GWD on the deployment computer.\r\n";
            else if (result != "Successful") body += "Review GWD locally for failure/cancellation and recovery details.\r\n";
            await EmailNotificationService.SendAsync(settings, subject, body);
            AppendLog("[EMAIL] Deployment result notification accepted by SMTP server.");
        }
        catch (Exception ex)
        {
            // Only allow-listed categories or numeric SMTP status codes enter diagnostics.
            // Never log raw replies, exception messages or credential material.
            try
            {
                var category = EmailNotificationService.FailureCategory(ex);
                AppendLog("[EMAIL] Result notification failed (" + category + "). " +
                    EmailNotificationService.FailureAdvice(category) + " Deployment result is unchanged.");
            }
            catch { /* Never fail deployment due to notification or notification logging. */ }
        }
    }

    private sealed record BrowserChoice(string Name, string? ExecutablePath)
    {
        public override string ToString() => Name;
    }

    private static List<BrowserChoice> DetectBrowsers()
    {
        var result = new List<BrowserChoice> { new("System Default", null) };
        var candidates = new[]
        {
            ("Google Chrome", new[] { @"C:\Program Files\Google\Chrome\Application\chrome.exe", @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe" }),
            ("Mozilla Firefox", new[] { @"C:\Program Files\Mozilla Firefox\firefox.exe", @"C:\Program Files (x86)\Mozilla Firefox\firefox.exe" }),
            ("Brave", new[] { @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe", @"C:\Program Files (x86)\BraveSoftware\Brave-Browser\Application\brave.exe" }),
            ("Microsoft Edge", new[] { @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", @"C:\Program Files\Microsoft\Edge\Application\msedge.exe" })
        };
        foreach (var (name, paths) in candidates)
        {
            var path = paths.FirstOrDefault(File.Exists);
            if (path is not null) result.Add(new BrowserChoice(name, path));
        }
        return result;
    }

    private static void OpenSiteWithBrowser(string url, BrowserChoice browser)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(browser.ExecutablePath) || !File.Exists(browser.ExecutablePath))
            {
                OpenTarget(url);
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = browser.ExecutablePath,
                Arguments = "\"" + url + "\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not open the selected browser. Falling back to the system default.\r\n\r\n" + GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message), "Browser launch failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            OpenTarget(url);
        }
    }

    private static void OpenTarget(string target)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not open:\r\n" + target + "\r\n\r\n" + GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message), "Open failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private string CreateErrorReport(Exception ex)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Generic Web Deployment Manager " + ProductInfo.DisplayVersion + " — Diagnostic Error Report");
        sb.AppendLine($"Time: {DateTime.Now:O}");
        sb.AppendLine($"Stage: {_steps[Math.Clamp(_pageIndex, 0, _steps.Length - 1)]}");
        sb.AppendLine($"Build mode: {BuildDependencyModes.DisplayMode(_profile.BuildMode)}");
        sb.AppendLine($"Target: {_profile.TargetHost}");
        sb.AppendLine($"Source: {_profile.SourceFolder}");
        sb.AppendLine($"API project: {_profile.ApiProjectPath}");
        sb.AppendLine($"SQL instance: {_profile.SqlInstance}");
        sb.AppendLine($"Database: {_profile.DatabaseName}");
        sb.AppendLine($"SQL authentication: {_sql.Connections.State(_profile).Detail}");
        sb.AppendLine($"IIS site: {_profile.SiteName}");
        sb.AppendLine($"App pool: {_profile.AppPoolName}");
        sb.AppendLine($"Port: {_profile.HttpPort}");
        sb.AppendLine($"Hosted site folder: {_profile.HostingRoot}");
        sb.AppendLine($"Deployment layout: {_profile.DeploymentLayout}");
        sb.AppendLine($"Persistent data root: {_profile.DeploymentRoot}");
        sb.AppendLine($"Installer cache: {_profile.InstallerCacheFolder}");
        sb.AppendLine($"Full log: {_logService.LogFile}");
        sb.AppendLine();
        sb.AppendLine("Exception:");
        sb.AppendLine(ex.ToString());
        sb.AppendLine();
        sb.AppendLine("NOTE: Passwords are intentionally not included in this report.");
        sb.AppendLine();
        sb.AppendLine("Recent deployment log (tail):");
        try
        {
            foreach (var line in ReadRecentLogLines(_logService.LogFile, 250)) sb.AppendLine(line);
        }
        catch (IOException logReadError)
        {
            InternalDiagnostics.Record(logReadError, "Read active deployment log for failure report");
            sb.AppendLine("[Log tail could not be read; original deployment exception is preserved above.]");
        }
        catch (UnauthorizedAccessException logReadError)
        {
            InternalDiagnostics.Record(logReadError, "Access active deployment log for failure report");
            sb.AppendLine("[Log tail access denied; original deployment exception is preserved above.]");
        }
        return _appData.SaveErrorReport(sb.ToString());
    }

    private static IReadOnlyList<string> ReadRecentLogLines(string path, int maxLines)
        => DeploymentLogTailReader.ReadLastLines(path, maxLines);


    private void BuildReviewPageRefresh()
    {
        if (_pageIndex != _steps.Length - 1) return;
        _content.SuspendLayout();
        try
        {
            // Detach the persistent log, then dispose the previous view and its handlers.
            DisposeContentControls();
            BuildReviewPage();
            _renderedPageIndex = _pageIndex;
            GwdUi.StyleTree(_content);
            ApplyInteractiveCursors(_content);
        }
        finally { _content.ResumeLayout(true); }
    }

    private async Task BusyAsync(Control control, Func<Task> action)
    {
        if (!CanNavigateInteractively() || control.IsDisposed) return;
        _pageActionRunning = true;
        control.Enabled = false;
        UseWaitCursor = true;
        UpdateNavigationState();
        try { await action(); }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex);
            if (!IsDisposed && !Disposing)
            {
                NotifyUi(UiNoticeKind.Error, SecretRedactor.Redact(ex.Message));
                MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Operation failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            // A page operation must not reset the deployment-owned flag.
            _pageActionRunning = false;
            if (!control.IsDisposed && !control.Disposing) control.Enabled = true;
            if (!IsDisposed && !Disposing) { UseWaitCursor = false; UpdateNavigationState(); }
        }
    }

    private static FlowLayoutPanel VerticalPanel() => new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };

    private string BrowseStartFolder(string? preferred, BrowseContext context = BrowseContext.General)
    {
        var resolved = AppDataService.ResolveExistingFolder(preferred);
        if (!string.IsNullOrWhiteSpace(resolved)) return resolved;
        return _appData.GetLastBrowseFolder(context);
    }

    private void RememberBrowseSelection(string path, BrowseContext context = BrowseContext.General) =>
        PostSettingsSave("browse:" + context, () => _appData.SaveLastBrowseFolder(path, context, throwOnFailure: true));

    private static GroupBox InfoBox(string title, string text)
    {
        var box = new GroupBox { Text = title, Width = 850, Height = 165, Padding = new Padding(14) };
        box.Controls.Add(new Label { Text = text, Dock = DockStyle.Fill, AutoSize = false });
        return box;
    }

    private static string GenerateStrongPassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string symbols = "!@#$%&*+-_";
        const string all = upper + lower + digits + symbols;
        static char Pick(string set) => set[RandomNumberGenerator.GetInt32(set.Length)];
        var chars = new List<char> { Pick(upper), Pick(lower), Pick(digits), Pick(symbols) };
        while (chars.Count < 20) chars.Add(Pick(all));
        for (var i = chars.Count - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars.ToArray());
    }

    private DateTime _lastLogStateSaveUtc = DateTime.MinValue;
    private void AppendLog(string message)
    {
        // Write to disk on the producer thread, before any WinForms scheduling.
        // An overloaded message pump must not delay or drop deployment evidence.
        _logService.Write(message, (at, clean) =>
        {
            Interlocked.Exchange(ref _lastDeploymentLogStamp, System.Diagnostics.Stopwatch.GetTimestamp());
            if (!_acceptUiLogLines) return;
            lock (_pendingUiLogSync)
            {
                if (!_acceptUiLogLines) return;
                if (_pendingUiLogLines.Count >= MaxPendingUiLogLines)
                {
                    _pendingUiLogLines.Dequeue();
                    _droppedUiLogLines++;
                }
                // Clip only the display copy; the complete line is already persisted.
                var display = clean.Length > MaxUiLineChars
                    ? clean[..MaxUiLineChars] + " [... UI preview clipped; full line on disk ...]" : clean;
                _pendingUiLogLines.Enqueue((at, display));
            }
        });
    }

    private void FlushPendingUiLogLines()
    {
        // This method runs only on the WinForms UI thread (timer / log-mode change).
        if (IsDisposed || Disposing || _log.IsDisposed) return;
        var pending = new List<(DateTime At, string Line)>(MaxUiLogLinesPerFlush);
        int dropped;
        lock (_pendingUiLogSync)
        {
            dropped = _droppedUiLogLines;
            _droppedUiLogLines = 0;
            var chars = 0;
            while (pending.Count < MaxUiLogLinesPerFlush && _pendingUiLogLines.Count > 0 &&
                   (pending.Count == 0 || chars + _pendingUiLogLines.Peek().Line.Length <= MaxUiBatchChars))
            {
                var item = _pendingUiLogLines.Dequeue();
                pending.Add(item);
                chars += item.Line.Length;
            }
        }
        if (pending.Count == 0 && dropped == 0) return;

        var batch = new StringBuilder();
        string? latestActivity = null;
        void AddToUi(DateTime at, string text)
        {
            var display = NormalizeLogForDisplay(text);
            _uiLogLines.Add((at, display));
            _uiLogChars += display.Length;
            if (!ShouldShowLogLine(display)) return;
            batch.Append('[').Append(at.ToString("HH:mm:ss")).Append("] ").Append(display).Append("\r\n");
            if (!string.IsNullOrWhiteSpace(display))
                latestActivity = display.Replace('\r', ' ').Replace('\n', ' ');
        }
        if (dropped > 0)
            AddToUi(DateTime.Now,
                $"[DEPLOYMENT LOG] {dropped} older UI-only lines skipped under load; complete session log remains on disk.");
        foreach (var (at, line) in pending) AddToUi(at, line);
        var remove = 0;
        while (remove < _uiLogLines.Count && (_uiLogLines.Count - remove > 5_000 || _uiLogChars > MaxUiHistoryChars))
        {
            _uiLogChars -= _uiLogLines[remove].Line.Length;
            remove++;
        }
        if (remove > 0) _uiLogLines.RemoveRange(0, remove);
        if (batch.Length > 0)
            _log.AppendText(batch.ToString());
        if (_log.TextLength > 300_000)
        {
            _log.Select(0, _log.TextLength - 150_000);
            _log.SelectedText = "[... older lines hidden here; full log remains on disk ...]\r\n";
        }
        if (latestActivity is not null)
        {
            _activity.Text = latestActivity;
            _activity.AutoEllipsis = true;
            _reviewView?.ShowActivity(latestActivity);
        }
        // Persist the wizard's latest state no more than once every 5 seconds.
        if (!_operationRunning && (DateTime.UtcNow - _lastLogStateSaveUtc).TotalSeconds >= 5)
        {
            _lastLogStateSaveUtc = DateTime.UtcNow;
            _persistentState.LastStage = _steps[Math.Clamp(_pageIndex, 0, _steps.Length - 1)];
            _persistentState.LastSourceFolder = _profile.SourceFolder;
            _persistentState.LastSiteName = _profile.SiteName;
            _persistentState.UpdatedAt = DateTime.Now;
            try { _appData.SaveState(_persistentState); }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Persist state from UI log timer"); }
        }
    }

    private void RenderVisibleLog()
    {
        if (InvokeRequired) { BeginInvoke(RenderVisibleLog); return; }
        FlushPendingUiLogLines();
        var lines = new Stack<string>();
        var chars = 0;
        for (var i = _uiLogLines.Count - 1; i >= 0; i--)
        {
            var item = _uiLogLines[i];
            if (!ShouldShowLogLine(item.Line)) continue;
            var line = $"[{item.At:HH:mm:ss}] {item.Line}\r\n";
            if (chars + line.Length > 300_000) break;
            lines.Push(line);
            chars += line.Length;
        }
        _log.Text = string.Concat(lines);
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    private enum LogViewMode { Minimal, Normal, Verbose }

    private static string NormalizeLogForDisplay(string line)
    {
        if (!line.StartsWith("ERR: ", StringComparison.OrdinalIgnoreCase)) return line;
        var body = line[5..];
        if (IsBenignNpmDiagnostic(body)) return body;
        return line;
    }

    private bool ShouldShowLogLine(string line)
    {
        if (_logViewMode == LogViewMode.Verbose) return true;

        var low = line.ToLowerInvariant();
        var benignVerbose = low.StartsWith("npm timing ") || low.StartsWith("npm verbose ") ||
                            low.Contains("http fetch get 200") || low.Contains("reify failed optional dependency") ||
                            low.StartsWith("working directory:") || low.Contains("completed in ");
        if (_logViewMode == LogViewMode.Normal) return !benignVerbose;

        // Minimal: stages, real failures, success, health, exit codes and elapsed/heartbeat only.
        return low.Contains("[stage-") || low.Contains("deployment") || low.Contains("frontend") || low.Contains("backend") ||
               low.Contains("health check") || low.Contains("error ") || low.StartsWith("err:") ||
               low.Contains("failed") || low.Contains("successful") || low.Contains("exit code") ||
               low.StartsWith("running:") || low.Contains("elapsed") || low.Contains("configuring iis") ||
               low.Contains("preparing database");
    }

    private static bool IsBenignNpmDiagnostic(string body)
    {
        var low = body.ToLowerInvariant();
        return low.StartsWith("npm timing ") || low.StartsWith("npm verbose ") || low.StartsWith("npm info ") ||
               low.Contains("npm http fetch get 200") || low.Contains("reify failed optional dependency");
    }

    private static Icon CreateTrayStatusIcon(Color color, bool success)
    {
        using var bitmap = new Bitmap(32, 32);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var background = new SolidBrush(color);
            using var pen = new Pen(Color.White, 3.8f) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
            graphics.FillEllipse(background, 1, 1, 30, 30);
            if (success)
                graphics.DrawLines(pen, new[] { new Point(8, 16), new Point(14, 22), new Point(25, 10) });
            else
            {
                graphics.DrawLine(pen, 10, 10, 22, 22);
                graphics.DrawLine(pen, 22, 10, 10, 22);
            }
        }
        var handle = bitmap.GetHicon();
        try
        {
            using var temporary = Icon.FromHandle(handle);
            return (Icon)temporary.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);

    private void AcknowledgeTrayAlert()
    {
        _trayAlertActive = false;
        _trayBlinkTimer.Stop();
        _trayBlinkVisible = true;
        _trayIcon.Icon = Icon ?? SystemIcons.Application;
        _trayIcon.Text = "GWD — Ready";
    }

    private void ShowTrayDeploymentResult(bool success)
    {
        if (IsDisposed || Disposing) return;
        _trayAlertActive = true;
        _trayBlinkVisible = true;
        _trayIcon.Icon = success ? _traySuccessIcon : _trayFailureIcon;
        _trayIcon.Text = success ? "GWD — Deployment successful" : "GWD — Deployment failed";
        _trayBlinkTimer.Start();
        _trayIcon.ShowBalloonTip(5000, success ? "Deployment completed" : "Deployment failed",
            success ? "Deployment completed successfully. Click the tray icon to acknowledge." : "Deployment failed. Open GWD to review the error.",
            success ? ToolTipIcon.Info : ToolTipIcon.Error);
    }

    private void WizardForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_utilityShutdownPending || _diagnosticResetRunning || _pageActionRunning || _utilityMutationRunning || HasActiveUtilityWork)
        {
            e.Cancel = true;
            if (HasActiveUtilityWork || _utilityMutationRunning)
                NotifyUi(UiNoticeKind.Warning, "A Utility operation is still active. Finish or cancel it in its own window before exiting.");
            return;
        }
        // Do not admit a utility mutation during nested confirmation dialogs.
        _utilityShutdownPending = true;
        try
        {
            var warning = !CanNavigateInteractively()
                ? "A deployment/install operation is currently running. Closing now may interrupt it.\r\n\r\nDo you want to exit?"
                : "Do you want to close Deployment Manager?";
            if (MessageBox.Show(this, warning, "Confirm exit", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            { e.Cancel = true; return; }
            if (ProjectHasUnsavedChanges && MessageBox.Show(this, "The project has unsaved changes. Close without saving this project profile?", "Unsaved project", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            { e.Cancel = true; return; }
            if (!DrainSettingsSaves(closing: true)) { e.Cancel = true; return; }
            if (_settingsWriter.FailureCount > 0 && MessageBox.Show(this,
                "Some settings could not be saved. Check Diagnostics. Close without those changes?",
                "Settings not fully saved", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            { _settingsWriter.ResumeAccepting(); e.Cancel = true; return; }
            RecordClosingState();
            ReleaseOwnedResources();
        }
        finally
        {
            if (!_ownedResourcesReleased) _utilityShutdownPending = false;
        }
    }

    private void ReleaseOwnedResources()
    {
        if (_ownedResourcesReleased) return;
        _ownedResourcesReleased = true;
        CloseIndependentUtilities();
        _liveIisInventory?.Dispose();
        _acceptUiLogLines = false;
        CancelIisPageReads();
        _deployment.CancelSourceInventoryPrefetch();
        CancelNavigationSourceProbe();
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _uiLogFlushTimer.Stop();
        _uiLogFlushTimer.Dispose();
        _trayBlinkTimer.Stop();
        _trayBlinkTimer.Dispose();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _traySuccessIcon.Dispose();
        _trayFailureIcon.Dispose();
        StopRuntimeMetrics();
        _healthMonitor.Updated -= OnHealthUpdated;
        _healthMonitor.Dispose();
        StopVisualResources();
        _healthTip.Dispose();
        _settingsSaveTimer.Dispose();
        if (!_log.IsDisposed) _log.Dispose();
        try { _logService.CloseSession(); }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Close active log session"); }
    }

    private void RecordClosingState()
    {
        _persistentState.LastStage = _steps[Math.Clamp(_pageIndex,0,_steps.Length-1)];
        _persistentState.LastSourceFolder = _profile.SourceFolder;
        _persistentState.LastSiteName = _profile.SiteName;
        _persistentState.UpdatedAt = DateTime.Now;
        try { _appData.SaveState(_persistentState); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            InternalDiagnostics.Record(new IOException("Last wizard state could not be persisted (" + ex.GetType().Name + ")."), "Close wizard");
        }
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string((string.IsNullOrWhiteSpace(value) ? "Project" : value).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Replace(" ", "-");
    }

    private void ExportCleanSourceWithProgress(string sourceRoot, string zipPath, IReadOnlyCollection<string> exclusions)
    {
        // Existing exclusive export workflow; compression runs off the UI thread.
        var excluded = exclusions.ToArray();
        Exception? failure = null;
        var running = true;
        using var progress = new GwdForm
        {
            Text = "Export clean source", Width = 480, Height = 132,
            FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MaximizeBox = false, MinimizeBox = false, ControlBox = false, ShowInTaskbar = false
        };
        var message = new Label { Text = "Creating source archive...", Dock = DockStyle.Top, Height = 42, TextAlign = ContentAlignment.MiddleCenter };
        var bar = new ProgressBar { Dock = DockStyle.Bottom, Height = 20, Style = ProgressBarStyle.Marquee };
        progress.Controls.Add(message);
        progress.Controls.Add(bar);
        progress.FormClosing += (_, e) => { if (running) e.Cancel = true; };
        progress.Shown += async (_, _) =>
        {
            try { await Task.Run(() => ExportCleanSourceZip(sourceRoot, zipPath, excluded)); }
            catch (Exception ex) { failure = ex; }
            finally { running = false; progress.Close(); }
        };
        progress.ShowDialog(this);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static void ExportCleanSourceZip(string sourceRoot, string zipPath, IReadOnlyCollection<string> exclusions)
    {
        var root = Path.GetFullPath(sourceRoot);
        var destination = Path.GetFullPath(zipPath);
        if (DeploymentPathSafety.Contains(root.TrimEnd('\\', '/'), destination))
            throw new IOException("The export ZIP must be outside the source folder.");
        // Reject a linked source root or linked ancestor before reading any source files.
        var ancestor = root;
        while (!string.IsNullOrEmpty(ancestor))
        {
            if ((File.GetAttributes(ancestor) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The source path contains a filesystem link: " + ancestor);
            ancestor = Path.GetDirectoryName(ancestor);
        }

        var excluded = new HashSet<string>(exclusions.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim().Trim('\\', '/')), StringComparer.OrdinalIgnoreCase);
        // Validate included paths during compression; never replace an existing archive until compression finishes.
        void Visit(string directory, Action<string, string>? addFile)
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(directory))
            {
                var relative = Path.GetRelativePath(root, item);
                if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(excluded.Contains))
                    continue;
                var attributes = File.GetAttributes(item);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The source contains a filesystem link: " + relative);
                if ((attributes & FileAttributes.Directory) != 0) Visit(item, addFile);
                else addFile?.Invoke(item, relative);
            }
        }

        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var archive = ZipFile.Open(temporary, ZipArchiveMode.Create))
                Visit(root, (file, relative) => archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal));
            // Same-directory promotion only after a complete archive has closed.
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Clean source temporary ZIP cleanup"); }
        }
    }

    private sealed record DeploymentProfileSnapshot(
        string ApplicationName, string SourceFolder, string ApiProjectPath, string BuildMode, string DependencyResolutionMode,
        string ReadyPublishFolder, string DeploymentRepositoryFolder, string WorkspaceRoot, string DeploymentRoot, string BackupRoot,
        string HostingRoot, string DeploymentLayout, bool CleanupPreviousDeployments, bool UseDefaultIisWebsite,
        string SiteName, string AppPoolName, int HttpPort, string HostHeader, string HealthPath,
        string SqlInstance, string DatabaseName, bool UseWindowsAuthentication, string SqlUserName, bool SourceLocked,
        string[]? PreserveProductionDirectories = null, string? DataProtectionKeyRingPath = null, bool DataProtectionRequiresUserProfile = false)
    {
        public static DeploymentProfileSnapshot From(DeploymentProfile p, bool locked) => new(p.ApplicationName,p.SourceFolder,p.ApiProjectPath,p.BuildMode,p.DependencyResolutionMode,p.ReadyPublishFolder,p.DeploymentRepositoryFolder,p.WorkspaceRoot,p.DeploymentRoot,p.BackupRoot,p.HostingRoot,p.DeploymentLayout,p.CleanupPreviousDeployments,p.UseDefaultIisWebsite,p.SiteName,p.AppPoolName,p.HttpPort,p.HostHeader,p.HealthPath,p.SqlInstance,p.DatabaseName,p.UseWindowsAuthentication,p.SqlUserName,locked,p.PreserveProductionDirectories,p.DataProtectionKeyRingPath,p.DataProtectionRequiresUserProfile);
        public void ApplyTo(DeploymentProfile p) { p.ApplicationName=ApplicationName;p.SourceFolder=SourceFolder;p.ApiProjectPath=ApiProjectPath;p.BuildMode=BuildMode;p.DependencyResolutionMode=DependencyResolutionMode;p.OfflineBuild=DependencyResolutionMode.Equals("Offline Only",StringComparison.OrdinalIgnoreCase);p.ReadyPublishFolder=ReadyPublishFolder;p.DeploymentRepositoryFolder=DeploymentRepositoryFolder;p.WorkspaceRoot=WorkspaceRoot;p.DeploymentRoot=DeploymentRoot;p.BackupRoot=BackupRoot;p.HostingRoot=HostingRoot;p.DeploymentLayout=DeploymentLayout;p.CleanupPreviousDeployments=CleanupPreviousDeployments;p.UseDefaultIisWebsite=UseDefaultIisWebsite;p.SiteName=SiteName;p.AppPoolName=AppPoolName;p.HttpPort=HttpPort;p.HostHeader=HostHeader;p.HealthPath=HealthPath;p.SqlInstance=SqlInstance;p.DatabaseName=DatabaseName;p.UseWindowsAuthentication=UseWindowsAuthentication;p.SqlUserName=SqlUserName;p.PreserveProductionDirectories=PreserveProductionDirectories?.ToArray() ?? [];p.DataProtectionKeyRingPath=DataProtectionKeyRingPath ?? string.Empty;p.DataProtectionRequiresUserProfile=DataProtectionRequiresUserProfile; }
    }

    private sealed class CleanExportOptionsForm : GwdForm
    {
        private readonly CheckedListBox _list = new() { Dock = DockStyle.Fill, CheckOnClick = true };
        public IReadOnlyCollection<string> Exclusions => _list.Items.Cast<string>().Except(_list.CheckedItems.Cast<string>(), StringComparer.OrdinalIgnoreCase).ToArray();
        public CleanExportOptionsForm()
        {
            Text="Clean Source Export"; Width=460; Height=390; StartPosition=FormStartPosition.CenterParent; Font=GwdUi.BodyCompact;
            var note=new Label{Text="Check folders you want INCLUDED in the ZIP. Unchecked folders are excluded.",Dock=DockStyle.Top,Height=42,Padding=new Padding(10)};
            foreach(var x in new[]{".git",".worktrees","IIS-Publish","bin","obj","node_modules"}) _list.Items.Add(x,false);
            var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=48,FlowDirection=FlowDirection.RightToLeft,Padding=new Padding(8)};
            var ok=new Button{Text="Export",DialogResult=DialogResult.OK,Width=100}; var cancel=new Button{Text="Cancel",DialogResult=DialogResult.Cancel,Width=100}; buttons.Controls.Add(ok);buttons.Controls.Add(cancel);
            Controls.Add(_list);Controls.Add(note);Controls.Add(buttons);AcceptButton=ok;CancelButton=cancel;
        }
    }

}

