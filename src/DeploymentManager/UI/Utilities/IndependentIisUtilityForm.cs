using System.Globalization;
using System.Net.NetworkInformation;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed class IndependentIisUtilityForm : UtilityWorkspaceForm
{
    private readonly CommandRunner _runner;
    private readonly EnvironmentService _environment;
    private readonly IisGlobalCleanup _cleanup;
    private readonly IisUtilityManagementEngine _management;
    private IisUtilityManagementEngine.Snapshot? _snapshot;
    private readonly UtilityMutation _mutate;
    private readonly List<(Button Button, Func<bool> Eligible)> _actions = new();
    private readonly DataGridView _backups = UtilityWindowUi.Grid("Configuration backup", "Created", "ApplicationHost SHA-256", "Restore scope / status");
    private readonly DataGridView _certificates = UtilityWindowUi.Grid("Store", "Subject", "Expires", "Thumbprint");
    private IisUtilityManagementEngine.CertificateChoice[] _certificateChoices = [];
    private readonly Button _inspectBackup = UtilityWindowUi.Action("Preview restore", "search");
    private readonly Button _createBackup = UtilityWindowUi.Action("Create verified backup", "save");
    private readonly Button _refreshBackups = UtilityWindowUi.Action("Refresh backups", "refresh");
    private readonly Button _restoreBackup = UtilityWindowUi.Action("Restore selected...", "refresh", danger: true);
    private bool _backupInventoryLoaded;
    private readonly Button _siteBindings = UtilityWindowUi.Action("Website bindings...", "binding");
    private readonly Button _scan = UtilityWindowUi.Action("Scan / Refresh", "refresh", primary: true);
    private readonly TabPage _maintenanceTab;
    private readonly Button _clean = UtilityWindowUi.Action("Clean IIS...", "trash", danger: true);
    private readonly Button _inspectPort = UtilityWindowUi.Action("Inspect port", "search");
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = 80, Width = 90, Margin = new Padding(4, 8, 4, 4) };
    private readonly DataGridView _sites = UtilityWindowUi.Grid("Website", "State", "Bindings", "Physical path", "Application pool");
    private readonly DataGridView _bindings = UtilityWindowUi.Grid("Website", "State", "Protocol", "IP", "Port", "Host header");
    private readonly DataGridView _pools = UtilityWindowUi.Grid("Application pool", "State", "Managed runtime");
    private readonly DataGridView _ports = UtilityWindowUi.Grid("IP address", "TCP port", "IIS bindings on port");
    private readonly TextBox _detail = new() { ReadOnly = true, Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical,
        WordWrap = true, Font = GwdUi.MonoReading, AccessibleName = "Port inspection details" };
    private readonly Label _summary = new() { AutoSize = true, Padding = new Padding(8, 8, 0, 0) };
    private readonly TextBox _siteActionHint = ActionHint("Website command availability");
    private readonly TextBox _poolActionHint = ActionHint("Application pool command availability");
    private IisRuntimeActionPolicy.Availability _siteActions, _poolActions;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TextBox _operationSummary = new() { Anchor = AnchorStyles.Left | AnchorStyles.Right, ReadOnly = true,
        AccessibleName = "Last IIS operation", Text = "No management operation recorded in this window." };
    private readonly Button _operationDetails = UtilityWindowUi.Action("Details...", "search");
    private IisOperationReceipt? _lastOperation;
    private bool _inventoryValid;
    private bool _inventoryNeedsScan;
    private long _portInspectionRevision;
    private string? _portStatus;
    private IisLiveInventory? _liveInventory;
    private IisLiveInventory.Observation? _renderedLive;
    private IDisposable? _fastLiveConsumer;
    private System.Windows.Forms.Timer? _liveTimer;
    private int _reviewDepth;
    internal event Func<IisUtilityManagementEngine.Change, Task>? VerifiedHttpBindingEdited;
    private Func<string>? _projectCaption;
    private Func<IisProfileBinding?>? _activeSavedBinding;
    private readonly Label _projectContext = new() { Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false,
        Visible = false, AccessibleName = "Active project context, not a website selection" };

    internal void AttachProjectBindingContext(Func<string> caption, Func<IisProfileBinding?> savedBinding)
    {
        _projectCaption = caption;
        _activeSavedBinding = savedBinding;
        _projectContext.Visible = true;
        RefreshProjectContext();
    }

    private void RefreshProjectContext()
    {
        if (_projectCaption is null || ClosingOrDisposed) return;
        var value = "Active wizard (independent utility): " + _projectCaption();
        if (_projectContext.Text != value) _projectContext.Text = value;
    }

    internal void AttachLiveInventory(IisLiveInventory inventory)
    {
        if (_liveInventory is not null) return;
        _liveInventory = inventory;
        _fastLiveConsumer = inventory.FastConsumer();
        _liveTimer = new System.Windows.Forms.Timer { Interval = 500 };
        _liveTimer.Tick += (_, _) => ApplyLatestLive();
        Shown += (_, _) => _liveTimer.Start();
        Disposed += (_, _) => { _liveTimer.Stop(); _liveTimer.Dispose(); _fastLiveConsumer?.Dispose(); };
    }

    private void ApplyLatestLive()
    {
        if (_liveInventory is null || Busy || ClosingOrDisposed || _reviewDepth != 0 ||
            !Enabled || Application.OpenForms.Cast<Form>().Any(f => f != this && f.Visible && f.Modal)) return;
        var state = _liveInventory.Current;
        if (state.Observation is not { Fresh: true } latest)
        {
            if (_inventoryValid) InvalidateInventory();
            _summary.Text = state.Error is null ? "Waiting for a fresh IIS observation..." : "Live IIS unavailable — " + state.Error;
            return;
        }
        if (_inventoryValid && _renderedLive is { } prior && latest.SameDisplay(prior))
        {
            _renderedLive = latest;
            _summary.Text = LiveSummary(latest);
            return;
        }
        try { RenderLiveCore(latest); }
        catch (Exception ex)
        {
            InvalidateInventory();
            _summary.Text = "Live inventory could not be displayed — " + SecretRedactor.Redact(ex.Message);
        }
    }

    private static string LiveSummary(IisLiveInventory.Observation live) =>
        $"{live.Sites.Count} sites • {live.Configuration.HttpBindings.Length} HTTP(S) bindings • {live.Pools.Count} pools • Checked {live.CheckedAt:HH:mm:ss}" +
        (live.PortError is null ? "" : " • Port evidence unavailable");

    private void RenderLiveCore(IisLiveInventory.Observation live)
    {
        var sites = SelectedSites().ToHashSet();
        var pools = SelectedPools().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bindings = SelectedBindings().ToHashSet();
        _inventoryValid = false;
        _sites.SuspendLayout(); _pools.SuspendLayout(); _bindings.SuspendLayout(); _ports.SuspendLayout();
        try
        {
            _sites.Rows.Clear(); _pools.Rows.Clear(); _bindings.Rows.Clear(); _ports.Rows.Clear();
            var ids = live.Configuration.Inventory.Sites.ToDictionary(s => s.Name, s => s.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var site in live.Sites)
            {
                var row = _sites.Rows.Add(site.Name, site.State, site.Bindings, site.PhysicalPath, site.AppPool);
                _sites.Rows[row].Tag = new IisUtilityManagementEngine.SiteTarget(site.Name, ids[site.Name]);
            }
            foreach (var pool in live.Pools)
            {
                var row = _pools.Rows.Add(pool.Name, pool.State, IisPoolRuntimeOptions.Display(live.Configuration.PoolRuntimes.GetValueOrDefault(pool.Name)));
                _pools.Rows[row].Tag = pool.Name;
            }
            var states = live.Sites.ToDictionary(s => s.Name, s => s.State, StringComparer.OrdinalIgnoreCase);
            foreach (var target in live.Configuration.HttpBindings)
            {
                var endpoint = ReadBinding(target, states[target.Site]);
                var row = _bindings.Rows.Add(endpoint.Site, endpoint.State, endpoint.Protocol, endpoint.Ip, endpoint.Port, endpoint.Host);
                _bindings.Rows[row].Tag = target;
            }
            var parsed = IisPortSafety.ParseBindings(live.Sites);
            foreach (var listener in live.Listeners.OrderBy(x => x.Port).ThenBy(x => x.Address.ToString()))
            {
                var related = parsed.Where(x => x.Port == listener.Port).Select(x => x.Site).Distinct().ToArray();
                _ports.Rows.Add(listener.Address.ToString(), listener.Port, related.Length == 0 ? "No recorded HTTP(S) binding" : string.Join(", ", related));
            }
            if (!live.ListenersKnown) _ports.Rows.Add("Unavailable", "", "TCP listener inventory unavailable; do not infer free ports.");
            RestoreSelection(_sites, tag => tag is IisUtilityManagementEngine.SiteTarget site && sites.Contains(site));
            RestoreSelection(_pools, tag => tag is string pool && pools.Contains(pool));
            RestoreSelection(_bindings, tag => tag is IisUtilityManagementEngine.BindingTarget binding && bindings.Contains(binding));
            _snapshot = live.Configuration;
            _renderedLive = live;
            _inventoryValid = true;
            _inventoryNeedsScan = false;
            InvalidatePortInspection();
            _summary.Text = LiveSummary(live);
            RefreshState();
        }
        finally { _sites.ResumeLayout(); _pools.ResumeLayout(); _bindings.ResumeLayout(); _ports.ResumeLayout(); }

        static void RestoreSelection(DataGridView grid, Func<object?, bool> selected)
        {
            grid.CurrentCell = null;
            grid.ClearSelection();
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (!selected(row.Tag)) continue;
                grid.CurrentCell ??= row.Cells[0];
                row.Selected = true;
            }
        }
    }

    private async Task RunReviewAsync(Func<Task> action)
    {
        _reviewDepth++;
        try { await action(); }
        finally { _reviewDepth--; }
    }

    private string SuggestedHttpPort()
        => _liveInventory?.Current.Observation is { Fresh: true } live && live.SuggestPort() is int port
            ? port.ToString(CultureInfo.InvariantCulture) : "";

    internal IndependentIisUtilityForm(CommandRunner runner, string appRoot, Func<bool> canMutate, UtilityMutation mutate)
        : base("IIS Utility", "Local server • " + Environment.MachineName + " • Websites, bindings, pools and TCP listeners", "server", canMutate)
    {
        _runner = runner; _environment = new EnvironmentService(runner);
        _cleanup = new IisGlobalCleanup(runner, appRoot); _mutate = mutate;
        _management = new IisUtilityManagementEngine(runner, appRoot);
        var toolbar = UtilityWindowUi.Toolbar();
        var recoveryDetails = UtilityWindowUi.Action("Recovery details...", "search");
        toolbar.Controls.AddRange([_scan, CancelWork, recoveryDetails, _summary]);
        recoveryDetails.Click += async (_, _) => await RunReviewAsync(ShowRecoveryDetailsAsync);
        var top = UtilityWindowUi.Stack(3);
        top.AutoSize = true;
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize)); top.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _projectContext.AutoSize = true;
        _projectContext.Padding = new Padding(8, 2, 8, 4);
        top.ClientSizeChanged += (_, _) => _projectContext.MaximumSize = new Size(Math.Max(180, top.ClientSize.Width - 16), 0);
        top.Controls.Add(toolbar, 0, 0); top.Controls.Add(Mode, 0, 1);
        top.Controls.Add(_projectContext, 0, 2);
        LayoutRoot.Controls.Add(top, 0, 1);
        AddManagementTab("Websites", _sites,
            _siteBindings,
            Command("New website + pool", "add", NewSiteAsync, () => true),
            Command("Start", "run", () => SiteActionAsync("start-site"), () => _siteActions.Start),
            Command("Stop", "stop", () => SiteActionAsync("stop-site"), () => _siteActions.Stop),
            Command("Restart", "refresh", () => SiteActionAsync("restart-site"), () => _siteActions.Stop),
            Command("Physical path...", "folder", EditRootAsync, () => _siteActions.Edit),
            Command("Delete selected", "trash", DeleteSitesAsync, () => _siteActions.Delete, true));
        AddManagementTab("Bindings", _bindings,
            Command("Add HTTP...", "add", () => EditBindingAsync(null), () => _snapshot?.Inventory.Sites.Length > 0),
            Command("Edit HTTP...", "edit", () => EditBindingAsync(SelectedBindings().Single()), () => SelectedBindings() is [{ Protocol: "http" }]),
            Command("Add HTTPS...", "add", () => ManageTlsAsync(false), () => _snapshot?.Inventory.Sites.Length > 0 && _certificateChoices.Length > 0),
            Command("Replace HTTPS certificate...", "edit", () => ManageTlsAsync(true), () => SelectedBindings().Length == 1 && SelectedBindings()[0].Protocol == "https" && _certificateChoices.Length > 0),
            Command("Delete selected", "trash", () => DeleteBindingsAsync(false), () => _bindings.SelectedRows.Count > 0, true));
        AddManagementTab("Application pools", _pools,
            Command("New pool", "add", () => PoolSettingsAsync(false), () => true),
            Command("Edit runtime", "edit", () => PoolSettingsAsync(true), () => _poolActions.Edit),
            Command("Start", "run", () => PoolActionAsync("start-pool"), () => _poolActions.Start),
            Command("Stop", "stop", () => PoolActionAsync("stop-pool"), () => _poolActions.Stop),
            Command("Recycle", "refresh", () => PoolActionAsync("recycle-pool"), () => _poolActions.Stop),
            Command("Delete selected", "trash", DeletePoolsAsync, () => _poolActions.Delete, true));
        AddManagementTab("Configuration backups", _backups, _refreshBackups, _createBackup, _inspectBackup, _restoreBackup);
        _refreshBackups.Click += async (_, _) => await RefreshBackupsAsync();
        _createBackup.Click += async (_, _) => await RunReviewAsync(CreateConfigurationBackupAsync);
        _inspectBackup.Click += async (_, _) => await RunReviewAsync(PreviewSelectedBackupAsync);
        _restoreBackup.Click += async (_, _) => await RunReviewAsync(RestoreSelectedAsync);
        _siteBindings.Click += async (_, _) => await RunReviewAsync(OpenSiteBindingsAsync);
        UtilityWindowUi.Tab(_tabs, "Server certificates", _certificates);
        var portPanel = UtilityWindowUi.Stack(3);
        portPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        portPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 65));
        portPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        var portTools = UtilityWindowUi.Toolbar();
        portTools.Controls.AddRange([UtilityWindowUi.Caption("HTTP port"), _port, _inspectPort]);
        portPanel.Controls.Add(portTools, 0, 0); portPanel.Controls.Add(_ports, 0, 1); portPanel.Controls.Add(_detail, 0, 2);
        UtilityWindowUi.Tab(_tabs, "Port scanner", portPanel);
        _maintenanceTab = BuildMaintenanceTab();
        var workspace = UtilityWindowUi.Stack(2);
        workspace.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var receiptBar = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3,
            RowCount = 1, Padding = new Padding(6, 0, 6, 0), Margin = Padding.Empty };
        receiptBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        receiptBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        receiptBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        receiptBar.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        receiptBar.Controls.Add(UtilityWindowUi.Caption("Last operation"), 0, 0);
        receiptBar.Controls.Add(_operationSummary, 1, 0);
        receiptBar.Controls.Add(_operationDetails, 2, 0);
        _operationDetails.Enabled = false;
        _operationDetails.AccessibleName = "Show details of the last IIS operation";
        _operationDetails.Click += (_, _) =>
        {
            if (_lastOperation is { } last) ReviewText("Last IIS operation", last.FullText, false);
        };
        workspace.Controls.Add(receiptBar, 0, 0);
        workspace.Controls.Add(_tabs, 0, 1);
        LayoutRoot.Controls.Add(workspace, 0, 2);
        _scan.Click += async (_, _) => await ScanAsync();
        _clean.Click += async (_, _) => await RunReviewAsync(CleanAsync);
        _inspectPort.Click += async (_, _) => await InspectPortAsync();
        _port.TextChanged += (_, _) => InvalidatePortInspection();
        _port.ValueChanged += (_, _) => InvalidatePortInspection();
        _ports.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex < 0 || _ports.Rows[e.RowIndex].Cells[1].Value is not int port || port is < 1 or > 65535) return;
            _port.Value = port;
            _port.Text = port.ToString(CultureInfo.CurrentCulture);
            InvalidatePortInspection();
        };
        InvalidatePortInspection();
        RefreshWorkspaceMode();
        GwdUi.StyleTree(this);
        Shown += async (_, _) =>
        {
            await ScanCoreAsync(force: false);
            if (!ClosingOrDisposed && !_backupInventoryLoaded) await RefreshBackupsAsync();
        };
    }

    protected override UtilityReadiness Readiness => _inventoryValid && _snapshot is not null
        ? UtilityReadiness.IisLoaded : _inventoryNeedsScan ? UtilityReadiness.IisNeedsScan : UtilityReadiness.IisNotScanned;

    protected override void RefreshCommands()
    {
        RefreshProjectContext();
        _siteActions = SelectionActions(_sites);
        _poolActions = SelectionActions(_pools);
        if (_siteActionHint.Text != _siteActions.Hint) _siteActionHint.Text = _siteActions.Hint;
        if (_poolActionHint.Text != _poolActions.Hint) _poolActionHint.Text = _poolActions.Hint;
        _siteBindings.Enabled = !Busy && _inventoryValid && _snapshot is not null && OneSite();
        _scan.Enabled = !Busy; _inspectPort.Enabled = !Busy && _inventoryValid && TryGetPortInput(out _);
        _clean.Enabled = MayMutate && _inventoryValid;
        // Backup catalog and configuration-only actions do not depend on
        // live TCP/URLACL observations or running website states.
        _refreshBackups.Enabled = !Busy;
        _createBackup.Enabled = MayMutate;
        _inspectBackup.Enabled = !Busy && SelectedBackup() is not null;
        _restoreBackup.Enabled = MayMutate && SelectedBackup() is not null;
        foreach (var action in _actions) action.Button.Enabled = MayMutate && _inventoryValid && _snapshot is not null && action.Eligible();
    }

    private void InvalidateInventory()
    {
        _inventoryValid = false;
        _inventoryNeedsScan = true;
        _snapshot = null;
        RefreshWorkspaceMode();
        _summary.Text = "Inventory needs a refresh.";
        InvalidatePortInspection();
    }

    private Task ScanAsync() => ScanCoreAsync(force: true);

    private async Task ScanCoreAsync(bool force)
    {
        var previousSites = SelectedSites().ToHashSet();
        if (Busy || ClosingOrDisposed) return;
        var complete = await WorkAsync("Scanning IIS", async ct =>
        {
            InvalidateInventory();
            _certificateChoices = [];
            _certificates.Rows.Clear();
            _summary.Text = "Scanning…";
            _sites.Rows.Clear(); _bindings.Rows.Clear(); _pools.Rows.Clear(); _ports.Rows.Clear();
            SetStatus("Reading IIS inventory and local TCP listeners.", GwdUi.Feedback.Loading);
            var inventory = await Task.Run(async () =>
            {
                var live = _liveInventory is null ? null : await _liveInventory.ReadAsync(ct, force);
                if (live is null)
                {
                    var state = await _environment.CheckIisAsync();
                    if (!state.Installed) throw new IOException(state.Detail);
                }
                var snapshot = live?.Configuration ?? await _management.CaptureAsync(ct);
                var sites = live?.Sites ?? await _environment.ListIisSitesAsync(ct);
                var pools = live?.Pools ?? await _environment.ListIisAppPoolsAsync(ct);
                var states = sites.ToDictionary(s => s.Name, s => s.State, StringComparer.OrdinalIgnoreCase);
                var bindings = snapshot.HttpBindings.Select(target =>
                    (Target: target, Endpoint: ReadBinding(target, states[target.Site]))).ToArray();
                var listeners = live?.Listeners ?? IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                IisUtilityManagementEngine.RequireCurrent(snapshot);
                var warnings = new List<string>();
                if (live?.PortError is string portError) warnings.Add("Port evidence unavailable: " + portError);
                IisUtilityManagementEngine.Backup[]? backups = null;
                IisUtilityManagementEngine.CertificateChoice[] certificates = [];
                try { backups = IisUtilityManagementEngine.ListBackups(); }
                catch (Exception ex) { warnings.Add("Backups: " + SecretRedactor.Redact(ex.Message)); }
                try { certificates = IisUtilityManagementEngine.ListCertificates(); }
                catch (Exception ex) { warnings.Add("Certificates: " + SecretRedactor.Redact(ex.Message)); }
                IisUtilityManagementEngine.RequireCurrent(snapshot);
                return (sites, pools, bindings, listeners, snapshot, backups, certificates, warnings, live);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (ClosingOrDisposed) return;
            var ids = inventory.snapshot.Inventory.Sites.ToDictionary(s => s.Name, s => s.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var site in inventory.sites)
            {
                var row = _sites.Rows.Add(site.Name, site.State, site.Bindings, site.PhysicalPath, site.AppPool);
                _sites.Rows[row].Tag = new IisUtilityManagementEngine.SiteTarget(site.Name, ids[site.Name]);
            }
            _sites.CurrentCell = null;
            _sites.ClearSelection();
            foreach (DataGridViewRow row in _sites.Rows)
            {
                if (row.Tag is not IisUtilityManagementEngine.SiteTarget site || !previousSites.Contains(site)) continue;
                _sites.CurrentCell ??= row.Cells[0];
                row.Selected = true;
            }
            foreach (var pool in inventory.pools)
            {
                var runtime = inventory.snapshot.PoolRuntimes.GetValueOrDefault(pool.Name);
                var row = _pools.Rows.Add(pool.Name, pool.State, IisPoolRuntimeOptions.Display(runtime));
                _pools.Rows[row].Tag = pool.Name;
            }
            _pools.CurrentCell = null;
            _pools.ClearSelection();
            foreach (var (target, binding) in inventory.bindings)
            {
                var row = _bindings.Rows.Add(binding.Site, binding.State, binding.Protocol, binding.Ip, binding.Port, binding.Host);
                _bindings.Rows[row].Tag = target;
            }
            if (inventory.backups is { } backupRows) RenderBackupRows(backupRows);
            else MarkBackupCatalogUnavailable();
            _certificateChoices = inventory.certificates;
            foreach (var certificate in _certificateChoices)
                _certificates.Rows.Add(certificate.Store, certificate.Subject, certificate.Expires.ToString("yyyy-MM-dd"), certificate.Thumbprint);
            _snapshot = inventory.snapshot;
            _renderedLive = inventory.live;
            foreach (var listener in inventory.listeners.OrderBy(x => x.Port).ThenBy(x => x.Address.ToString()))
            {
                var related = inventory.bindings.Where(x => x.Endpoint.Port == listener.Port).Select(x => x.Target.Site).Distinct().ToArray();
                _ports.Rows.Add(listener.Address.ToString(), listener.Port, related.Length == 0 ? "No recorded HTTP(S) binding" : string.Join(", ", related));
            }
            if (inventory.live is { ListenersKnown: false })
                _ports.Rows.Add("Unavailable", "", "TCP listener inventory unavailable; do not infer free ports.");
            _inventoryValid = true;
            _inventoryNeedsScan = false;
            InvalidatePortInspection();
            _summary.Text = $"{inventory.sites.Count} sites  •  {inventory.bindings.Length} HTTP(S) bindings  •  {inventory.pools.Count} pools";
            SetStatus(inventory.warnings.Count == 0 ? "Inventory read. A binding is not proof of TCP process ownership." :
                "IIS inventory read; " + string.Join(" | ", inventory.warnings),
                inventory.warnings.Count == 0 ? GwdUi.Feedback.Success : GwdUi.Feedback.Warning);
        });
        if (!complete && !ClosingOrDisposed) _summary.Text = "Inventory unavailable. Scan again.";
    }


    private Button Command(string title, string icon, Func<Task> command, Func<bool> eligible, bool danger = false)
    {
        var button = UtilityWindowUi.Action(title, icon, danger: danger);
        _actions.Add((button, eligible));
        button.Click += async (_, _) =>
        {
            RefreshState();
            if (!MayMutate || !_inventoryValid || _snapshot is null || !eligible()) return;
            try { await RunReviewAsync(command); }
            catch (Exception ex) { SetStatus(SecretRedactor.Redact(ex.Message), GwdUi.Feedback.Error); }
        };
        return button;
    }

    private static TextBox ActionHint(string name) => new()
    {
        AccessibleName = name, ReadOnly = true, Multiline = true, WordWrap = true, TabStop = true,
        Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, ScrollBars = ScrollBars.Vertical,
        Margin = new Padding(10, 2, 8, 2), BackColor = SystemColors.Window
    };

    private void AddManagementTab(string name, DataGridView grid, params Button[] buttons)
    {
        var hint = grid == _sites ? _siteActionHint : grid == _pools ? _poolActionHint : null;
        var panel = UtilityWindowUi.Stack(hint is null ? 2 : 3);
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        if (hint is not null)
        {
            panel.RowStyles.Add(new RowStyle(SizeType.Absolute, hint.Font.Height * 2 + 6));
            panel.Controls.Add(hint, 0, 1);
        }
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var tools = UtilityWindowUi.Toolbar();
        tools.Controls.AddRange(buttons);
        panel.Controls.Add(tools, 0, 0);
        panel.Controls.Add(grid, 0, hint is null ? 1 : 2);
        UtilityWindowUi.Tab(_tabs, name, panel);
        grid.SelectionChanged += (_, _) => { if (!ClosingOrDisposed) RefreshState(); };
    }

    internal void ShowServerMaintenance() => _tabs.SelectedTab = _maintenanceTab;

    private TabPage BuildMaintenanceTab()
    {
        var panel = UtilityWindowUi.Stack(6);
        panel.Padding = new Padding(12);
        panel.AutoScroll = true;
        for (var i = 0; i < 5; i++) panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var scope = new Label { Text = "Local server: " + Environment.MachineName, UseMnemonic = false,
            AutoSize = true, Font = GwdUi.Section, Margin = new Padding(4, 4, 4, 12) };
        panel.Controls.Add(scope, 0, 0);
        var deleteAll = Command("Delete all HTTP(S)", "trash", () => DeleteBindingsAsync(true),
            () => _snapshot?.HttpBindings.Length > 0, danger: true);
        AddAction(1, deleteAll, "Removes HTTP and HTTPS bindings across all websites on this server.");
        AddAction(3, _clean, "Removes all websites and application pools and permanently deletes eligible contents of inetpub.");
        return UtilityWindowUi.Tab(_tabs, "Server maintenance", panel);

        void AddAction(int row, Button button, string description)
        {
            var note = new Label { Text = description, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(4, 4, 4, 3) };
            button.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            button.Margin = new Padding(4, 0, 4, 16);
            panel.Controls.Add(note, 0, row);
            panel.Controls.Add(button, 0, row + 1);
        }
    }

    private IisUtilityManagementEngine.SiteTarget[] SelectedSites()
        => _sites.SelectedRows.Cast<DataGridViewRow>().Select(x => x.Tag).OfType<IisUtilityManagementEngine.SiteTarget>().ToArray();
    private string[] SelectedPools()
        => _pools.SelectedRows.Cast<DataGridViewRow>().Select(x => x.Tag).OfType<string>().ToArray();
    private IisUtilityManagementEngine.BindingTarget[] SelectedBindings()
        => _bindings.SelectedRows.Cast<DataGridViewRow>().Select(x => x.Tag).OfType<IisUtilityManagementEngine.BindingTarget>().ToArray();
    private bool OneSite() => SelectedSites().Length == 1;
    private IisRuntimeActionPolicy.Availability SelectionActions(DataGridView grid)
    {
        if (!_inventoryValid || _snapshot is null) return new("Scan to load current IIS state.");
        var pools = grid == _pools;
        var rows = grid.SelectedRows;
        if (rows.Count == 0) return new(pools ? "Select an application pool." : "Select a website.");
        var allDeletable = true;
        foreach (DataGridViewRow row in rows)
        {
            var state = row.Cells[1].Value as string;
            var actions = row.Tag switch
            {
                IisUtilityManagementEngine.SiteTarget site when !pools => _snapshot.RuntimeActions.Site(site.Name, site.Id, state),
                string pool when pools => _snapshot.RuntimeActions.Pool(pool, state, _snapshot.PoolRuntimes.GetValueOrDefault(pool) is not null),
                _ => new IisRuntimeActionPolicy.Availability("Selection unavailable. Scan again.")
            };
            if (rows.Count == 1) return actions;
            allDeletable &= actions.Delete;
        }
        return IisRuntimeActionPolicy.Multiple(pools, rows.Count, allDeletable);
    }

    private static IisPortSafety.Binding ReadBinding(IisUtilityManagementEngine.BindingTarget target, string state = "")
        => IisPortSafety.ParseBinding(target.Site, state, target.Protocol + "/" + target.Information)
            ?? throw new IOException("Expected an HTTP or HTTPS binding on " + target.Site + ".");

    private async Task OpenSiteBindingsAsync()
    {
        var snapshot = _snapshot;
        if (Busy || !_inventoryValid || snapshot is null || SelectedSites() is not [var site]) return;
        try
        {
            using var dialog = CreateSiteBindingsDialog(site);
            if (dialog.ShowDialog(this) == DialogResult.OK && ReferenceEquals(snapshot, _snapshot) &&
                dialog.Tag is IisUtilityManagementEngine.BindingTarget selected)
                await EditBindingAsync(selected);
        }
        catch (Exception ex) { SetStatus(SecretRedactor.Redact(ex.Message), GwdUi.Feedback.Error); }
    }

    private Form CreateSiteBindingsDialog(IisUtilityManagementEngine.SiteTarget site)
    {
        var dialog = new GwdForm { Text = "Website bindings — " + site.Name, Width = 740, Height = 420,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false };
        GwdUi.ConfigureForm(dialog);
        var layout = UtilityWindowUi.Stack(3);
        layout.Padding = new Padding(10);
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var rows = UtilityWindowUi.Grid("Protocol", "IP address", "Port", "Host header");
        rows.Name = "WebsiteBindingRows";
        rows.AccessibleName = site.Name + " bindings";
        rows.MultiSelect = false;
        rows.Columns[3].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        foreach (var target in _snapshot!.HttpBindings)
        {
            if (target.SiteId != site.Id || !target.Site.Equals(site.Name, StringComparison.OrdinalIgnoreCase)) continue;
            var endpoint = ReadBinding(target);
            var index = rows.Rows.Add(endpoint.Protocol, endpoint.Ip, endpoint.Port, endpoint.Host);
            rows.Rows[index].Tag = target;
        }
        var help = new Label { Dock = DockStyle.Fill, AutoSize = true, UseMnemonic = false, Padding = new Padding(2, 4, 2, 8) };
        help.Text = rows.Rows.Count == 0 ? "This website has no HTTP or HTTPS bindings." :
            "Select an HTTP binding to edit its port or address. HTTPS certificate actions are available on the Bindings tab.";
        if (_activeSavedBinding?.Invoke() is { } saved && IisProfileBinding.Equal(saved.Site, site.Name))
            help.Text += "\r\nActive project " + saved.Application + " — saved binding: " + saved.Endpoint +
                ". Select the actual binding explicitly before editing.";
        var commands = UtilityWindowUi.Toolbar();
        var edit = UtilityWindowUi.Action("Edit HTTP binding...", "edit", primary: true);
        edit.Name = "EditWebsiteHttpBinding";
        var close = UtilityWindowUi.Action("Close", "stop"); close.DialogResult = DialogResult.Cancel;
        commands.Controls.AddRange([edit, close]);
        layout.Controls.Add(help, 0, 0); layout.Controls.Add(rows, 0, 1); layout.Controls.Add(commands, 0, 2);
        dialog.Controls.Add(layout); dialog.CancelButton = close;
        IisUtilityManagementEngine.BindingTarget? SelectedHttp() =>
            rows.SelectedRows.Count == 1 && rows.SelectedRows[0].Tag is IisUtilityManagementEngine.BindingTarget { Protocol: "http" } target ? target : null;
        void UpdateEdit() => edit.Enabled = MayMutate && _inventoryValid && SelectedHttp() is not null;
        rows.SelectionChanged += (_, _) => UpdateEdit();
        dialog.Activated += (_, _) => UpdateEdit();
        edit.Click += (_, _) =>
        {
            UpdateEdit();
            if (!edit.Enabled) return;
            dialog.Tag = SelectedHttp();
            dialog.DialogResult = DialogResult.OK;
        };
        void ClearSelection()
        {
            rows.CurrentCell = null;
            rows.ClearSelection();
            UpdateEdit();
        }
        ClearSelection();
        dialog.ActiveControl = close;
        dialog.Shown += (_, _) => ClearSelection();
        GwdUi.StyleTree(dialog);
        return dialog;
    }

    private async Task ExecuteAsync(IisUtilityManagementEngine.Change change, string preview, string? confirmationAction = null)
    {
        var snapshot = _snapshot;
        if (!MayMutate || !_inventoryValid || snapshot is null) return;
        var approved = confirmationAction is null
            ? MessageBox.Show(this, preview + "\r\n\r\nConfiguration only; application files and databases are not deleted or moved. Confirm?",
                "Review IIS management action", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes
            : ReviewText(confirmationAction, preview, true, confirmationAction);
        if (!approved) return;
        var completed = await WorkAsync("Applying IIS change", async ct =>
        {
            SetStatus("Verifying approved configuration and performing confirmed operation...", GwdUi.Feedback.Loading);
            await RecordConfirmedAsync(IisOperationReceipt.Describe(change, confirmationAction is not null), preview,
                token => Task.Run(() => _management.ExecuteAsync(snapshot, change, token), token), ct);
            SetStatus("Management operation verified. Refreshing IIS inventory.", GwdUi.Feedback.Success);
        }, cancellable: false);
        // An uncertain or failed operation also invalidates the displayed snapshot.
        // Leave the error visible until the operator explicitly scans again.
        if (completed && !ClosingOrDisposed)
        {
            _liveInventory?.RequestRefresh();
            // The profile synchronization callback is invoked only after the
            // native edit's exact endpoint and site ID have been verified.
            if (change.Action == "edit-binding" && VerifiedHttpBindingEdited is { } updateProfile)
            {
                try { await updateProfile(change); }
                catch (Exception ex)
                {
                    _runner.Report("[PROFILE][IIS] Verified live edit; profile synchronization unavailable: " +
                        SecretRedactor.Redact(ex.Message));
                }
            }
            if (!ClosingOrDisposed) await ScanAsync();
        }
    }

    private async Task RecordConfirmedAsync(string scope, string reviewed, Func<CancellationToken, Task<string?>> operation,
        CancellationToken ct, bool cleanup = false)
    {
        InvalidateInventory();
        await IisOperationReceipt.RecordAsync(scope, reviewed, async () =>
        {
            string? backup = null;
            var returned = false;
            await _mutate(async token =>
            {
                backup = await operation(token);
                returned = true;
            }, ct, operationOwnsLease: cleanup);
            if (!returned) throw new IOException("The confirmed operation did not return verification.");
            return backup;
        }, cleanup, ct, PublishOperation);
    }

    private void PublishOperation(IisOperationReceipt receipt)
    {
        _lastOperation = receipt;
        if (!ClosingOrDisposed)
        {
            _operationSummary.Text = receipt.Summary;
            _operationSummary.Select(0, 0);
            _operationDetails.Enabled = true;
        }
        // The verified operation and its visible receipt must survive an unavailable log sink.
        try { _runner.Report("[IIS UTILITY] " + receipt.FullText); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            InternalDiagnostics.Record(ex, "IIS utility receipt log");
        }
    }

    private Task SiteActionAsync(string action)
    {
        var site = SelectedSites().Single();
        return ExecuteAsync(new(action, Site: site.Name, SiteId: site.Id), action + ": " + site.Name);
    }
    private Task PoolActionAsync(string action)
    {
        var pool = SelectedPools().Single();
        return ExecuteAsync(new(action, Pool: pool), action + ": " + pool + ". All applications using this pool may be affected.");
    }
    private Task DeleteSitesAsync()
    {
        var sites = SelectedSites();
        return ExecuteAsync(new("delete-sites", Sites: sites), "Delete selected stopped websites and their bindings (retain files and pools):\r\n" +
            string.Join("\r\n", sites.Select(s => s.Name)));
    }
    private Task DeletePoolsAsync()
    {
        var pools = SelectedPools();
        return ExecuteAsync(new("delete-pools", Pools: pools), "Delete selected stopped, unreferenced pools:\r\n" + string.Join("\r\n", pools));
    }
    private Task DeleteBindingsAsync(bool all)
    {
        var bindings = all ? _snapshot?.HttpBindings ?? [] : SelectedBindings();
        if (bindings.Length == 0) return Task.CompletedTask;
        var scope = all ? $"ALL {bindings.Length} HTTP(S) bindings on {Environment.MachineName}" : $"{bindings.Length} selected HTTP(S) binding(s)";
        return ExecuteAsync(new("delete-bindings", Bindings: bindings),
            $"Delete {scope}? Websites and application files are retained.\r\n\r\n" +
            string.Join("\r\n", bindings.Select(b => b.Site + " — " + b.Protocol + "/" + b.Information)) +
            "\r\n\r\nSites using these bindings may become unreachable. Certificate-store entries are retained.",
            all ? "Delete all HTTP(S) bindings" : null);
    }

    // Simple reusable native property dialog, intentionally independent of
    // deployment profile. The returned values are only used after review.
    private string[]? EditFields(string title, string description, params (string Name, string Value, string[]? Choices)[] fields)
        => EditFields(title, description, null, fields);

    private string[]? EditFields(string title, string description, Action<string[]>? validate, params (string Name, string Value, string[]? Choices)[] fields)
    {
        using var dialog = new GwdForm { Text = title, Width = 760, Height = Math.Min(650, 200 + fields.Length * 52),
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        GwdUi.ConfigureForm(dialog);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true, Padding = new Padding(12) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var label = new Label { Text = description, AutoSize = true, UseMnemonic = false, MaximumSize = new Size(650, 0), Margin = new Padding(4, 8, 4, 12) };
        panel.Controls.Add(label, 0, 0); panel.SetColumnSpan(label, 2);
        var controls = new List<Control>();
        for (var i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            Control input;
            if (field.Choices is { } choices)
            {
                var combo = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
                combo.Items.AddRange(choices.Cast<object>().ToArray()); combo.SelectedItem = field.Value;
                if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
                input = combo;
            }
            else input = new TextBox { Dock = DockStyle.Top, Text = field.Value };
            controls.Add(input);
            panel.Controls.Add(UtilityWindowUi.Caption(field.Name), 0, i + 1);
            panel.Controls.Add(input, 1, i + 1);
        }
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8), FlowDirection = FlowDirection.RightToLeft };
        var next = UtilityWindowUi.Action("Review", "edit", primary: true);
        var error = new Label { AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false, Padding = new Padding(4) };
        if (validate is not null) { panel.Controls.Add(error, 0, fields.Length + 1); panel.SetColumnSpan(error, 2); }
        string[]? reviewed = null;
        next.Click += (_, _) =>
        {
            var values = controls.Select(c => c is ComboBox ? c.Text : c.Text.Trim()).ToArray();
            try { validate?.Invoke(values); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
            {
                GwdUi.ShowFeedback(error, GwdUi.Feedback.Error, ex.Message);
                return;
            }
            reviewed = values;
            dialog.DialogResult = DialogResult.OK;
        };
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        buttons.Controls.AddRange([next, cancel]);
        dialog.Controls.Add(panel); dialog.Controls.Add(buttons); dialog.AcceptButton = next; dialog.CancelButton = cancel;
        GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK ? reviewed : null;
    }

    private static (string Ip, int Port) Endpoint(string ip, string port)
    {
        if (!int.TryParse(port, out var value) || value is < 1 or > 65535) throw new IOException("Enter a port from 1 through 65535.");
        var normalized = IisEndpoint.BindingIp(new DeploymentProfile { IisBindingIp = ip });
        return (normalized, value);
    }
    private async Task NewSiteAsync()
    {
        var values = EditFields("Create dedicated website and pool", "Creates an empty stopped website and new pool; no deployment or automatic activation.",
            input => { _ = Endpoint(input[3], input[4]); },
            ("Site name", "NewSite", null), ("Pool name", "NewSitePool", null),
            ("Physical directory", IisHostingPathPolicy.Suggest("NewSite"), null), ("IP address", "*", null),
            ("HTTP port", SuggestedHttpPort(), null), ("Host header", "", null), ("Managed runtime", IisPoolRuntimeOptions.Supported[0], IisPoolRuntimeOptions.Supported));
        if (values is null) return;
        var endpoint = Endpoint(values[3], values[4]);
        var change = new IisUtilityManagementEngine.Change("new-site", Site: values[0], Pool: values[1],
            Root: values[2], Ip: endpoint.Ip, Port: endpoint.Port, Host: values[5], Runtime: IisPoolRuntimeOptions.ProposedValue(values[6]));
        await ExecuteAsync(change, $"Create stopped website '{change.Site}' and pool '{change.Pool}'?\r\nPhysical path: {change.Root}\r\nHTTP {change.Ip}:{change.Port}:{change.Host}\r\nRuntime: {values[6]}");
    }

    private async Task PoolSettingsAsync(bool edit)
    {
        if (edit)
        {
            var snapshot = _snapshot;
            if (SelectedPools() is not [var pool] || snapshot?.PoolRuntimes.GetValueOrDefault(pool) is not { } current) return;
            var before = IisPoolRuntimeOptions.Display(current);
            var proposed = EditFields("Edit application pool runtime", $"Pool: {pool}\r\nCurrent managed runtime: {before}",
                ("Proposed runtime", before, IisPoolRuntimeOptions.ForExisting(current)));
            if (proposed is null || !ReferenceEquals(snapshot, _snapshot)) return;
            if (proposed[0] == before)
            {
                var detail = $"The proposed runtime matches the observed {before} setting for '{pool}'.";
                PublishOperation(IisOperationReceipt.Create("Change runtime for " + pool, "No change", detail));
                SetStatus(detail);
                return;
            }
            var change = new IisUtilityManagementEngine.Change("edit-pool", Pool: pool,
                Runtime: IisPoolRuntimeOptions.ProposedValue(proposed[0]), ExpectedRuntime: current);
            await ExecuteAsync(change, $"Pool: {pool}\r\nCurrent managed runtime: {before}\r\nProposed managed runtime: {proposed[0]}");
            return;
        }
        var values = EditFields("Create application pool", "Creates a stopped dedicated ApplicationPoolIdentity pool.",
            ("Pool name", "NewPool", null), ("Managed runtime", IisPoolRuntimeOptions.Supported[0], IisPoolRuntimeOptions.Supported));
        if (values is null) return;
        await ExecuteAsync(new("new-pool", Pool: values[0], Runtime: IisPoolRuntimeOptions.ProposedValue(values[1])),
            $"Pool: {values[0]}\r\nRuntime: {values[1]}");
    }
    private async Task EditRootAsync()
    {
        var site = SelectedSites().Single();
        var row = _sites.SelectedRows[0];
        var current = Convert.ToString(row.Cells[3].Value) ?? "";
        using var picker = new FolderBrowserDialog { Description = "Choose an existing dedicated physical directory; no content is moved.", SelectedPath = Environment.ExpandEnvironmentVariables(current), ShowNewFolderButton = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        await ExecuteAsync(new("edit-root", Site: site.Name, SiteId: site.Id, Root: picker.SelectedPath),
            $"Change stopped website '{site.Name}' physical root:\r\n{current}\r\n→ {picker.SelectedPath}\r\nNo files are moved.");
    }
    private async Task EditBindingAsync(IisUtilityManagementEngine.BindingTarget? old)
    {
        var snapshot = _snapshot;
        if (!MayMutate || !_inventoryValid || snapshot is null || snapshot.Inventory.Sites.Length == 0) return;
        if (old is not null && (old.Protocol != "http" || !snapshot.HttpBindings.Contains(old))) return;
        var current = old is null ? null : ReadBinding(old);
        var chosen = old?.Site ?? (SelectedSites() is [var selected] ? selected.Name : "");
        string[] choices = old is null ? ["", .. snapshot.Inventory.Sites.Select(s => s.Name)] : [old.Site];
        var values = EditFields(old is null ? "Add HTTP binding" : "Edit HTTP binding", "Choose the website and HTTP endpoint to review.",
            input =>
            {
                if (input[0].Length == 0) throw new ArgumentException("Select a website.");
                _ = Endpoint(input[1], input[2]);
            },
            ("Website", chosen, choices), ("IP address", current?.Ip ?? "*", null),
            ("HTTP port", current?.Port.ToString() ?? SuggestedHttpPort(), null), ("Host header", current?.Host ?? "", null));
        if (values is null || !ReferenceEquals(snapshot, _snapshot)) return;
        var site = snapshot.Inventory.Sites.Single(x => x.Name == values[0] && (old is null || x.Id == old.SiteId));
        var endpoint = Endpoint(values[1], values[2]);
        var change = new IisUtilityManagementEngine.Change(old is null ? "add-binding" : "edit-binding",
            Site: site.Name, SiteId: site.Id, Ip: endpoint.Ip, Port: endpoint.Port, Host: values[3],
            Bindings: old is null ? null : new[] { old });
        await ExecuteAsync(change, $"Website: {site.Name}\r\n" + (old is null ? "" : "Old: " + old.Information + "\r\n") +
            $"New HTTP binding: {change.Ip}:{change.Port}:{change.Host}");
    }

    private void MarkBackupCatalogUnavailable()
    {
        _backupInventoryLoaded = false;
        _backups.Rows.Clear();
        RefreshState();
    }

    private void RenderBackupRows(IisUtilityManagementEngine.Backup[] backups)
    {
        var previous = SelectedBackup();
        _backups.SuspendLayout();
        try
        {
            _backupInventoryLoaded = false;
            _backups.Rows.Clear();
            foreach (var backup in backups)
            {
                var index = _backups.Rows.Add(backup.Name, backup.Created, backup.Fingerprint, backup.ScopeStatus);
                _backups.Rows[index].Tag = backup;
            }
            _backups.CurrentCell = null;
            _backups.ClearSelection();
            if (previous is not null)
            {
                foreach (DataGridViewRow row in _backups.Rows)
                {
                    if (row.Tag is not IisUtilityManagementEngine.Backup backup || !backup.CanPreview ||
                        backup.Name != previous.Name || backup.Fingerprint != previous.Fingerprint) continue;
                    _backups.CurrentCell = row.Cells[0];
                    row.Selected = true;
                    break;
                }
            }
            _backupInventoryLoaded = true;
        }
        finally { _backups.ResumeLayout(); RefreshState(); }
    }

    private async Task RefreshBackupsAsync()
    {
        if (Busy || ClosingOrDisposed) return;
        var complete = await WorkAsync("Reading native IIS backup catalog", async ct =>
        {
            var backups = await Task.Run(IisUtilityManagementEngine.ListBackups, ct);
            ct.ThrowIfCancellationRequested();
            if (ClosingOrDisposed) return;
            RenderBackupRows(backups);
            var usable = backups.Count(b => b.CanPreview);
            SetStatus($"IIS backup catalog: {backups.Length} entries, {usable} eligible for restore preview. A preview is not restore authorization.",
                usable == backups.Length ? GwdUi.Feedback.Info : GwdUi.Feedback.Warning);
        });
        if (!complete && !ClosingOrDisposed) MarkBackupCatalogUnavailable();
    }

    private async Task CreateConfigurationBackupAsync()
    {
        if (!MayMutate || ClosingOrDisposed) return;
        const string review = "Create a native local IIS configuration backup. ApplicationHost and supported included files are byte-verified. Restore eligibility is reviewed separately. No website payload, certificates or database is copied.";
        if (MessageBox.Show(this, review + "\r\n\r\nContinue?", "Confirm IIS configuration backup",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var complete = await WorkAsync("Creating IIS configuration backup", async ct =>
        {
            await RecordConfirmedAsync("Back up IIS configuration on " + Environment.MachineName, review, token =>
                Task.Run(async () =>
                {
                    // Capture under the operation lease instead of relying on
                    // a possibly failed or stale port/runtime inventory.
                    var snapshot = await _management.CaptureAsync(token);
                    return await _management.ExecuteAsync(snapshot, new("backup"), token);
                }, token), ct);
            SetStatus("IIS configuration backup verified. See Details and the backup catalog.", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (ClosingOrDisposed) return;
        _liveInventory?.RequestRefresh();
        // Keep the new backup discoverable even if the server is stopped or
        // unrelated TCP / URLACL inspection is unavailable.
        await RefreshBackupsAsync();
        if (complete && _liveInventory is null && !ClosingOrDisposed) await ScanAsync();
    }

    private IisUtilityManagementEngine.Backup? SelectedBackup()
        => _backupInventoryLoaded && _backups.SelectedRows.Count == 1 &&
            _backups.SelectedRows[0].Tag is IisUtilityManagementEngine.Backup { CanPreview: true } backup ? backup : null;

    private bool ReviewText(string title, string description, bool confirm, string confirmCaption = "Review and continue")
    {
        using var dialog = new GwdForm { Text = title, Width = 900, Height = 680, StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var text = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = false,
            ScrollBars = ScrollBars.Both, Font = GwdUi.MonoReading, Text = description };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        var cancel = UtilityWindowUi.Action(confirm ? "Cancel" : "Close", "stop"); cancel.DialogResult = DialogResult.Cancel;
        buttons.Controls.Add(cancel);
        if (confirm)
        {
            var proceed = UtilityWindowUi.Action(confirmCaption, "edit", danger: true); proceed.DialogResult = DialogResult.OK;
            buttons.Controls.Add(proceed);
        }
        dialog.Controls.Add(text); dialog.Controls.Add(buttons); dialog.CancelButton = cancel; dialog.AcceptButton = cancel;
        GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK;
    }

    private async Task ShowRecoveryDetailsAsync()
    {
        string? detail = null;
        var complete = await WorkAsync("Reading recovery evidence", async ct =>
        {
            detail = await Task.Run(_management.PendingRecoveryDetails, ct);
        });
        if (complete && !ClosingOrDisposed)
            ReviewText("IIS recovery — read-only evidence", detail ?? "No unresolved target-lock markers were found. This is not application health or deployment proof.", false);
    }

    private async Task PreviewSelectedBackupAsync()
    {
        var backup = SelectedBackup();
        if (Busy || backup is null) return;
        IisUtilityManagementEngine.RestorePreview? preview = null;
        var complete = await WorkAsync("Previewing IIS restore", async ct =>
        {
            preview = await Task.Run(async () =>
            {
                var snapshot = await _management.CaptureAsync(ct);
                return _management.PreviewRestore(snapshot, backup);
            }, ct);
        });
        if (complete && preview is not null && !ClosingOrDisposed)
            ReviewText("IIS configuration restore — read-only preview", preview.Description, false);
    }

    private async Task RestoreSelectedAsync()
    {
        var backup = SelectedBackup();
        if (!MayMutate || backup is null) return;
        IisUtilityManagementEngine.Snapshot? snapshot = null;
        IisUtilityManagementEngine.RestorePreview? preview = null;
        var prepared = await WorkAsync("Preparing IIS restore", async ct =>
        {
            var reviewed = await Task.Run(async () =>
            {
                var current = await _management.CaptureAsync(ct);
                return (Snapshot: current, Preview: _management.PreviewRestore(current, backup));
            }, ct);
            snapshot = reviewed.Snapshot;
            preview = reviewed.Preview;
        });
        if (!prepared || snapshot is null || preview is null || ClosingOrDisposed) return;
        string? blocked = null;
        var checkedRecovery = await WorkAsync("Checking restore recovery gate", async ct =>
        {
            blocked = await Task.Run(_management.PendingRecoveryDetails, ct);
        });
        if (!checkedRecovery || ClosingOrDisposed) return;
        if (blocked is not null)
        {
            ReviewText("Restore blocked — recovery evidence", blocked + "\r\n\r\nThe backup is retained; no restore was attempted.\r\n\r\n" + preview.Description, false);
            return;
        }
        if (!ReviewText("IIS restore — review current and target configuration", preview.Description, true)) return;
        if (MessageBox.Show(this, "FINAL CONFIRMATION: replace server-wide IIS configuration using " + backup.Name +
            "?\r\nIIS will be temporarily stopped. A verified safety backup is required. Application files and SQL databases are not restored.",
            "Confirm configuration restore", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var approved = snapshot;
        var approvedPreview = preview;
        var complete = await WorkAsync("Restoring IIS configuration", async ct =>
        {
            SetStatus("Verifying backup and restoring IIS configuration...", GwdUi.Feedback.Loading);
            await RecordConfirmedAsync($"Restore IIS configuration on {Environment.MachineName} from {backup.Name}", approvedPreview.Description,
                async token => await Task.Run(() => _management.RestoreAsync(approved, backup, approvedPreview, token), token), ct);
            SetStatus("Configuration restored and verified.", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (ClosingOrDisposed) return;
        _liveInventory?.RequestRefresh();
        // A failed or partial restore can still have created a safety backup.
        // Refresh its catalog without implying that restoration succeeded.
        await RefreshBackupsAsync();
        if (complete && !ClosingOrDisposed) await ScanAsync();
    }

    private async Task ManageTlsAsync(bool replace)
    {
        var snapshot = _snapshot;
        if (!MayMutate || snapshot is null || _certificateChoices.Length == 0) return;
        var names = snapshot.Inventory.Sites.Select(s => s.Name).ToArray();
        if (names.Length == 0) return;
        var old = replace ? SelectedBindings().Single() : null;
        var row = replace ? _bindings.SelectedRows[0] : null;
        var chosen = old?.Site ?? SelectedSites().FirstOrDefault()?.Name ?? names[0];
        var ip = row?.Cells[3].Value?.ToString() ?? "*";
        var port = row?.Cells[4].Value?.ToString() ?? "443";
        var oldHost = row?.Cells[5].Value?.ToString() ?? "";
        var modes = new[] { "Dedicated IP:port", "SNI hostname:port" };
        var certificateLabels = _certificateChoices.Select(x => x.ToString()).ToArray();
        var values = EditFields(replace ? "Replace HTTPS certificate" : "Add HTTPS binding",
            "Local certificate with private key required. Exclusive port only; no shared SSL endpoint, CCS or advanced SSL flags. " +
            "Replacement preserves endpoint and store. Certificate trust/live TLS is not proven.",
            input => { _ = Endpoint(input[1], input[2]); },
            ("Website", chosen, replace ? new[] { chosen } : names),
            ("IP address", ip, replace ? new[] { ip } : null),
            ("HTTPS port", port, replace ? new[] { port } : null),
            ("DNS host (SNI)", oldHost, replace ? new[] { oldHost } : null),
            ("TLS mode", oldHost.Length > 0 ? modes[1] : modes[0], replace ? new[] { oldHost.Length > 0 ? modes[1] : modes[0] } : modes),
            ("Certificate", certificateLabels[0], certificateLabels));
        if (values is null) return;
        var site = snapshot.Inventory.Sites.Single(s => s.Name == values[0]);
        var endpoint = Endpoint(values[1], values[2]);
        var certificate = _certificateChoices.Single(x => x.ToString() == values[5]);
        IisUtilityManagementEngine.TlsPlan? plan = null;
        var ready = await WorkAsync("Preparing HTTPS change", async ct =>
        {
            plan = await Task.Run(() => _management.PreviewTlsAsync(snapshot,
                new IisUtilityManagementEngine.SiteTarget(site.Name, site.Id), endpoint.Ip, endpoint.Port, values[3],
                values[4] == modes[1] ? 1 : 0, certificate, old, ct), ct);
        });
        if (!ready || plan is null || ClosingOrDisposed) return;
        if (MessageBox.Show(this, $"Site: {plan.Site}\r\nHTTPS: {plan.Information}\r\n" +
            (plan.Replace ? "Previous thumbprint: " + plan.PriorThumbprint + "\r\n" : "") +
            $"Certificate: {certificate}\r\n\r\nChange IIS and HTTP.sys SSL mapping? Configuration backup does not include private keys or SSL mappings.",
            "Confirm HTTPS configuration", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var complete = await WorkAsync("Applying HTTPS change", async ct =>
        {
            var operation = plan.Replace ? "Replace HTTPS certificate" : "Add HTTPS binding";
            var scope = $"{operation} for {plan.Site} (ID {plan.SiteId}) • {plan.Information}";
            var detail = $"Approved certificate: {plan.Certificate.Store} / {plan.Certificate.Thumbprint}" +
                (plan.Replace ? $"\r\nPrevious certificate: {plan.PriorStore} / {plan.PriorThumbprint}" : "") +
                "\r\nVerification covers the IIS binding and HTTP.sys mapping. Certificate trust and live TLS are outside this check.";
            await RecordConfirmedAsync(scope, detail,
                async token => await Task.Run(() => _management.ExecuteTlsAsync(snapshot, plan, token), token), ct);
            SetStatus("HTTPS mapping verified; live TLS/chain validation not performed.", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (complete && !ClosingOrDisposed) await ScanAsync();
    }

    // NumericUpDown.Value can still refer to the previous port while editing.
    private bool TryGetPortInput(out int port) =>
        int.TryParse(_port.Text, NumberStyles.None, CultureInfo.CurrentCulture, out port) && port is >= 1 and <= 65535;

    private void InvalidatePortInspection()
    {
        ++_portInspectionRevision;
        if (ClosingOrDisposed) return;
        var validPort = TryGetPortInput(out var port);
        _inspectPort.Enabled = !Busy && _inventoryValid && validPort;
        _detail.Text = !_inventoryValid ? "Scan IIS to inspect a port." : validPort
            ? $"HTTP port {port} has not been inspected. Select Inspect port."
            : "Enter a port from 1 through 65535.";
        if (_portStatus is not null && Status.Text == _portStatus)
            SetStatus(_inventoryValid ? "Choose Inspect port to check the current input." : "Refresh the IIS inventory to inspect a port.");
        _portStatus = null;
    }

    private bool IsCurrentPortInspection(long revision, int port) =>
        !ClosingOrDisposed && _inventoryValid && _portInspectionRevision == revision &&
        TryGetPortInput(out var current) && current == port;

    private void ShowPortInspection(string summary, string detail, GwdUi.Feedback feedback)
    {
        _detail.Text = summary + "\r\n" + detail;
        _portStatus = summary;
        SetStatus(summary, feedback);
    }

    private void ShowCancelledPortInspection(int port)
    {
        ++_portInspectionRevision;
        ShowPortInspection($"HTTP port {port} inspection cancelled.", "Select Inspect port to try again.", GwdUi.Feedback.Info);
    }

    private bool PublishPortInspection(long revision, int port, DateTimeOffset checkedAt, IisPortSafety.Result result, CancellationToken ct)
    {
        if (!IsCurrentPortInspection(revision, port)) return false;
        if (ct.IsCancellationRequested)
        {
            ShowCancelledPortInspection(port);
            return false;
        }
        var outcome = result.Conflict ? "Conflict" : result.BlocksDeployment ? "Evidence unavailable" :
            result.Potential ? "Review findings" : "No definite conflict";
        ShowPortInspection($"HTTP port {port} | {checkedAt:yyyy-MM-dd HH:mm:ss zzz} | {outcome}", result.Detail,
            result.BlocksDeployment || result.Potential ? GwdUi.Feedback.Warning : GwdUi.Feedback.Success);
        return true;
    }

    private async Task InspectPortAsync()
    {
        if (Busy || !_inventoryValid || !TryGetPortInput(out var port)) return;
        var revision = ++_portInspectionRevision;
        await WorkAsync("Inspecting HTTP port", async ct =>
        {
            ShowPortInspection($"Inspecting HTTP port {port}…", "Checking bindings, TCP listeners and HTTP.sys reservations.", GwdUi.Feedback.Loading);
            var probe = new DeploymentProfile { TargetMode = "Local Server", HttpPort = port, SiteName = "", HostHeader = "", IisBindingIp = "*" };
            try
            {
                var result = await Task.Run(() => new IisPortSafety(_runner).InspectAsync(probe, ct), ct);
                PublishPortInspection(revision, port, DateTimeOffset.Now, result, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (IsCurrentPortInspection(revision, port))
                    ShowCancelledPortInspection(port);
            }
            catch (Exception ex)
            {
                if (IsCurrentPortInspection(revision, port))
                {
                    ++_portInspectionRevision;
                    ShowPortInspection($"HTTP port {port} inspection failed.", SecretRedactor.Redact(ex.Message), GwdUi.Feedback.Error);
                }
            }
        });
    }

    private async Task CleanAsync()
    {
        if (!MayMutate || !_inventoryValid || _snapshot is null) return;
        var cleaned = false;
        var complete = await WorkAsync("Reviewing IIS cleanup", async ct =>
        {
            var inventory = await Task.Run(() => _cleanup.InspectAsync(ct), ct);
            var physical = await Task.Run(IisInetpubCleanup.Inspect, ct);
            if (ClosingOrDisposed) return;
            if (MessageBox.Show(this, $"LOCAL TEST SERVER: {Environment.MachineName}\r\nRemove ALL {inventory.Sites.Length} websites and {inventory.Pools.Length} pools?\r\n" +
                $"Permanently remove eligible contents of {physical.Root}.\r\n{physical.Breakdown}\r\n" +
                "Database files, protected recovery evidence and paths outside inetpub are not authorized for deletion.",
                "Clean IIS — review", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (MessageBox.Show(this, "Final confirmation: physical files cannot be recovered from the IIS configuration backup. Proceed with the verified cleanup?",
                "Clean IIS — confirm", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            SetWorkPhase("Cleaning IIS");
            var progress = new Progress<(int Percent, string Detail)>(x => SetStatus($"{x.Percent}% — {x.Detail}"));
            // The cleanup service obtains and verifies its existing global,
            // target and volume leases. The Wizard gate must not double-lock.
            // Invalidate before invoking a destructive operation, not just on
            // success: a failed Clean may already have changed server state.
            var scope = $"Clean IIS on {Environment.MachineName} • {physical.Root}";
            var reviewed = $"Server-wide cleanup. Approved inventory: {inventory.Sites.Length} websites, {inventory.Pools.Length} application pools." +
                $"\r\nPhysical scope: {physical.Root}\r\n{physical.Breakdown}";
            await RecordConfirmedAsync(scope, reviewed, async token =>
            {
                var backup = await Task.Run(() => _cleanup.ExecuteAsync(inventory, physical, progress, token), token);
                _runner.Report("[CLEAN IIS] Verified. Configuration backup: " + (backup ?? "not needed"));
                return backup;
            }, ct, cleanup: true);
            cleaned = true;
            SetStatus("Clean IIS verified; refresh inventory.", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (complete && cleaned && !ClosingOrDisposed) await ScanAsync();
    }
}
