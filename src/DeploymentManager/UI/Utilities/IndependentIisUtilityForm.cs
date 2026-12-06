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
    private readonly DataGridView _backups = UtilityWindowUi.Grid("Configuration backup", "Created", "ApplicationHost SHA-256");
    private readonly DataGridView _certificates = UtilityWindowUi.Grid("Store", "Subject", "Expires", "Thumbprint");
    private IisUtilityManagementEngine.CertificateChoice[] _certificateChoices = [];
    private readonly Button _inspectBackup = UtilityWindowUi.Action("Preview restore", "search");
    private readonly Button _scan = UtilityWindowUi.Action("Scan / Refresh", "refresh", primary: true);
    private readonly Button _clean = UtilityWindowUi.Action("Clean IIS...", "trash", danger: true);
    private readonly Button _inspectPort = UtilityWindowUi.Action("Inspect port", "search");
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = 80, Width = 90, Margin = new Padding(4, 8, 4, 4) };
    private readonly DataGridView _sites = UtilityWindowUi.Grid("Website", "State", "Bindings", "Physical path", "Application pool");
    private readonly DataGridView _bindings = UtilityWindowUi.Grid("Website", "State", "Protocol", "IP", "Port", "Host header");
    private readonly DataGridView _pools = UtilityWindowUi.Grid("Application pool", "State");
    private readonly DataGridView _ports = UtilityWindowUi.Grid("IP address", "TCP port", "IIS bindings on port");
    private readonly TextBox _detail = new() { ReadOnly = true, Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, WordWrap = false, Font = GwdUi.MonoReading };
    private readonly Label _summary = new() { AutoSize = true, Padding = new Padding(8, 8, 0, 0) };
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private bool _inventoryValid;

    internal IndependentIisUtilityForm(CommandRunner runner, string appRoot, Func<bool> canMutate, UtilityMutation mutate)
        : base("IIS Utility", "Local server • " + Environment.MachineName + " • Websites, bindings, pools and TCP listeners", "server", canMutate)
    {
        _runner = runner; _environment = new EnvironmentService(runner);
        _cleanup = new IisGlobalCleanup(runner, appRoot); _mutate = mutate;
        _management = new IisUtilityManagementEngine(runner, appRoot);
        var toolbar = UtilityWindowUi.Toolbar();
        toolbar.Controls.AddRange([_scan, _clean, CancelWork, _summary]);
        var top = UtilityWindowUi.Stack(2);
        top.AutoSize = true;
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize)); top.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        top.Controls.Add(toolbar, 0, 0); top.Controls.Add(Mode, 0, 1);
        LayoutRoot.Controls.Add(top, 0, 1);
        AddManagementTab("Websites", _sites,
            Command("New website + pool", "add", NewSiteAsync, () => true),
            Command("Start", "run", () => SiteActionAsync("start-site"), OneSite),
            Command("Stop", "stop", () => SiteActionAsync("stop-site"), OneSite),
            Command("Restart", "refresh", () => SiteActionAsync("restart-site"), OneSite),
            Command("Physical path...", "folder", EditRootAsync, OneSite),
            Command("Delete selected", "trash", DeleteSitesAsync, () => _sites.SelectedRows.Count > 0, true));
        AddManagementTab("Bindings", _bindings,
            Command("Add HTTP...", "add", () => EditBindingAsync(false), () => _snapshot?.Inventory.Sites.Length > 0),
            Command("Edit HTTP...", "edit", () => EditBindingAsync(true), () => SelectedBindings().Length == 1 && SelectedBindings()[0].Protocol == "http"),
            Command("Add HTTPS...", "add", () => ManageTlsAsync(false), () => _snapshot?.Inventory.Sites.Length > 0 && _certificateChoices.Length > 0),
            Command("Replace HTTPS certificate...", "edit", () => ManageTlsAsync(true), () => SelectedBindings().Length == 1 && SelectedBindings()[0].Protocol == "https" && _certificateChoices.Length > 0),
            Command("Delete selected", "trash", () => DeleteBindingsAsync(false), () => _bindings.SelectedRows.Count > 0, true),
            Command("Delete all HTTP(S)", "trash", () => DeleteBindingsAsync(true), () => _bindings.Rows.Count > 0, true));
        AddManagementTab("Application pools", _pools,
            Command("New pool", "add", () => PoolSettingsAsync(false), () => true),
            Command("Edit runtime", "edit", () => PoolSettingsAsync(true), OnePool),
            Command("Start", "run", () => PoolActionAsync("start-pool"), OnePool),
            Command("Stop", "stop", () => PoolActionAsync("stop-pool"), OnePool),
            Command("Recycle", "refresh", () => PoolActionAsync("recycle-pool"), OnePool),
            Command("Delete selected", "trash", DeletePoolsAsync, () => _pools.SelectedRows.Count > 0, true));
        AddManagementTab("Configuration backups", _backups,
            Command("Create verified backup", "save", () => ExecuteAsync(new("backup"), "Create a configuration-only IIS backup?"), () => true),
            _inspectBackup,
            Command("Restore selected...", "refresh", RestoreSelectedAsync, () => SelectedBackup() is not null, true));
        _inspectBackup.Click += async (_, _) => await PreviewSelectedBackupAsync();
        UtilityWindowUi.Tab(_tabs, "Server certificates", _certificates);
        var portPanel = UtilityWindowUi.Stack(3);
        portPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        portPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 65));
        portPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
        var portTools = UtilityWindowUi.Toolbar();
        portTools.Controls.AddRange([UtilityWindowUi.Caption("HTTP port"), _port, _inspectPort]);
        portPanel.Controls.Add(portTools, 0, 0); portPanel.Controls.Add(_ports, 0, 1); portPanel.Controls.Add(_detail, 0, 2);
        UtilityWindowUi.Tab(_tabs, "Port scanner", portPanel);
        LayoutRoot.Controls.Add(_tabs, 0, 2);
        _scan.Click += async (_, _) => await ScanAsync();
        _clean.Click += async (_, _) => await CleanAsync();
        _inspectPort.Click += async (_, _) => await InspectPortAsync();
        _ports.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0 && int.TryParse(Convert.ToString(_ports.Rows[e.RowIndex].Cells[1].Value), out var p) && p is >= 1 and <= 65535) _port.Value = p; };
        GwdUi.StyleTree(this);
        Shown += async (_, _) => await ScanAsync();
    }

    protected override void RefreshCommands()
    {
        _scan.Enabled = !Busy; _inspectPort.Enabled = !Busy && _inventoryValid;
        _clean.Enabled = MayMutate && _inventoryValid;
        _inspectBackup.Enabled = !Busy && _inventoryValid && SelectedBackup() is not null;
        foreach (var action in _actions) action.Button.Enabled = MayMutate && _inventoryValid && _snapshot is not null && action.Eligible();
    }

    private async Task ScanAsync()
    {
        await WorkAsync(async ct =>
        {
            _inventoryValid = false;
            _snapshot = null;
            _certificateChoices = [];
            _certificates.Rows.Clear();
            _summary.Text = "Scanning…";
            _sites.Rows.Clear(); _bindings.Rows.Clear(); _pools.Rows.Clear(); _ports.Rows.Clear(); _backups.Rows.Clear();
            SetStatus("Reading IIS inventory and local TCP listeners.", GwdUi.Feedback.Loading);
            var inventory = await Task.Run(async () =>
            {
                var state = await _environment.CheckIisAsync();
                if (!state.Installed) throw new IOException(state.Detail);
                var snapshot = await _management.CaptureAsync(ct);
                var sites = await _environment.ListIisSitesAsync(ct);
                var pools = await _environment.ListIisAppPoolsAsync(ct);
                var bindings = IisPortSafety.ParseBindings(sites);
                var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                IisUtilityManagementEngine.RequireCurrent(snapshot);
                var warnings = new List<string>();
                IisUtilityManagementEngine.Backup[] backups = [];
                IisUtilityManagementEngine.CertificateChoice[] certificates = [];
                try { backups = IisUtilityManagementEngine.ListBackups(); }
                catch (Exception ex) { warnings.Add("Backups: " + SecretRedactor.Redact(ex.Message)); }
                try { certificates = IisUtilityManagementEngine.ListCertificates(); }
                catch (Exception ex) { warnings.Add("Certificates: " + SecretRedactor.Redact(ex.Message)); }
                IisUtilityManagementEngine.RequireCurrent(snapshot);
                return (sites, pools, bindings, listeners, snapshot, backups, certificates, warnings);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (ClosingOrDisposed) return;
            var ids = inventory.snapshot.Inventory.Sites.ToDictionary(s => s.Name, s => s.Id, StringComparer.OrdinalIgnoreCase);
            foreach (var site in inventory.sites)
            {
                var row = _sites.Rows.Add(site.Name, site.State, site.Bindings, site.PhysicalPath, site.AppPool);
                _sites.Rows[row].Tag = new IisUtilityManagementEngine.SiteTarget(site.Name, ids[site.Name]);
            }
            foreach (var pool in inventory.pools)
            {
                var row = _pools.Rows.Add(pool.Name, pool.State);
                _pools.Rows[row].Tag = pool.Name;
            }
            foreach (var binding in inventory.bindings)
            {
                var row = _bindings.Rows.Add(binding.Site, binding.State, binding.Protocol, binding.Ip, binding.Port, binding.Host);
                _bindings.Rows[row].Tag = new IisUtilityManagementEngine.BindingTarget(binding.Site, ids[binding.Site],
                    binding.Protocol, binding.Ip + ":" + binding.Port + ":" + binding.Host);
            }
            foreach (var backup in inventory.backups)
            {
                var row = _backups.Rows.Add(backup.Name, backup.Created, backup.Fingerprint);
                _backups.Rows[row].Tag = backup;
            }
            _certificateChoices = inventory.certificates;
            foreach (var certificate in _certificateChoices)
                _certificates.Rows.Add(certificate.Store, certificate.Subject, certificate.Expires.ToString("yyyy-MM-dd"), certificate.Thumbprint);
            _snapshot = inventory.snapshot;
            foreach (var listener in inventory.listeners.OrderBy(x => x.Port).ThenBy(x => x.Address.ToString()))
            {
                var related = inventory.bindings.Where(x => x.Port == listener.Port).Select(x => x.Site).Distinct().ToArray();
                _ports.Rows.Add(listener.Address.ToString(), listener.Port, related.Length == 0 ? "No recorded HTTP(S) binding" : string.Join(", ", related));
            }
            _inventoryValid = true;
            _summary.Text = $"{inventory.sites.Count} sites  •  {inventory.bindings.Length} HTTP(S) bindings  •  {inventory.pools.Count} pools";
            SetStatus(inventory.warnings.Count == 0 ? "Inventory read. A binding is not proof of TCP process ownership." :
                "IIS inventory read; " + string.Join(" | ", inventory.warnings),
                inventory.warnings.Count == 0 ? GwdUi.Feedback.Success : GwdUi.Feedback.Warning);
        });
    }


    private Button Command(string title, string icon, Func<Task> command, Func<bool> eligible, bool danger = false)
    {
        var button = UtilityWindowUi.Action(title, icon, danger: danger);
        _actions.Add((button, eligible));
        button.Click += async (_, _) =>
        {
            if (!MayMutate || !_inventoryValid || _snapshot is null || !eligible()) return;
            try { await command(); }
            catch (Exception ex) { SetStatus(SecretRedactor.Redact(ex.Message), GwdUi.Feedback.Error); }
        };
        return button;
    }

    private void AddManagementTab(string name, DataGridView grid, params Button[] buttons)
    {
        var panel = UtilityWindowUi.Stack(2);
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var tools = UtilityWindowUi.Toolbar();
        tools.Controls.AddRange(buttons);
        panel.Controls.Add(tools, 0, 0);
        panel.Controls.Add(grid, 0, 1);
        UtilityWindowUi.Tab(_tabs, name, panel);
        grid.SelectionChanged += (_, _) => { if (!ClosingOrDisposed) RefreshState(); };
    }

    private IisUtilityManagementEngine.SiteTarget[] SelectedSites()
        => _sites.SelectedRows.Cast<DataGridViewRow>().Select(x => x.Tag).OfType<IisUtilityManagementEngine.SiteTarget>().ToArray();
    private string[] SelectedPools()
        => _pools.SelectedRows.Cast<DataGridViewRow>().Select(x => x.Tag).OfType<string>().ToArray();
    private IisUtilityManagementEngine.BindingTarget[] SelectedBindings()
        => _bindings.SelectedRows.Cast<DataGridViewRow>().Select(x => x.Tag).OfType<IisUtilityManagementEngine.BindingTarget>().ToArray();
    private bool OneSite() => SelectedSites().Length == 1;
    private bool OnePool() => SelectedPools().Length == 1;

    private async Task ExecuteAsync(IisUtilityManagementEngine.Change change, string preview)
    {
        var snapshot = _snapshot;
        if (!MayMutate || !_inventoryValid || snapshot is null) return;
        if (MessageBox.Show(this, preview + "\r\n\r\nConfiguration only; application files and databases are not deleted or moved. Confirm?",
            "Review IIS management action", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var completed = await WorkAsync(async ct =>
        {
            _inventoryValid = false;
            _snapshot = null;
            SetStatus("Verifying approved configuration and performing confirmed operation...", GwdUi.Feedback.Loading);
            await _mutate(token => Task.Run(() => _management.ExecuteAsync(snapshot, change, token), token), ct, false);
            SetStatus("Management operation verified. Refreshing IIS inventory.", GwdUi.Feedback.Success);
        }, cancellable: false);
        // An uncertain or failed operation also invalidates the displayed snapshot.
        // Leave the error visible until the operator explicitly scans again.
        if (completed && !ClosingOrDisposed) await ScanAsync();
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
        var bindings = all ? _bindings.Rows.Cast<DataGridViewRow>().Select(row => row.Tag)
            .OfType<IisUtilityManagementEngine.BindingTarget>().ToArray() : SelectedBindings();
        return ExecuteAsync(new("delete-bindings", Bindings: bindings),
            $"Delete {bindings.Length} selected HTTP(S) binding(s), leaving sites and payloads intact.\r\n" +
            string.Join("\r\n", bindings.Select(b => b.Site + " — " + b.Protocol + "/" + b.Information)) +
            "\r\nHTTPS certificate-store entries are not explicitly deleted. Sites may become unreachable.");
    }

    // Simple reusable native property dialog, intentionally independent of
    // deployment profile. The returned values are only used after review.
    private string[]? EditFields(string title, string description, params (string Name, string Value, string[]? Choices)[] fields)
    {
        using var dialog = new Form { Text = title, Width = 760, Height = Math.Min(650, 200 + fields.Length * 52),
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        GwdUi.ConfigureForm(dialog);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true, Padding = new Padding(12) };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155));
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var label = new Label { Text = description, AutoSize = true, MaximumSize = new Size(650, 0), Margin = new Padding(4, 8, 4, 12) };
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
        var next = UtilityWindowUi.Action("Review", "edit", primary: true); next.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        buttons.Controls.AddRange([next, cancel]);
        dialog.Controls.Add(panel); dialog.Controls.Add(buttons); dialog.AcceptButton = next; dialog.CancelButton = cancel;
        GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK ? controls.Select(c => c.Text.Trim()).ToArray() : null;
    }

    private static (string Ip, int Port) Endpoint(string ip, string port)
    {
        if (!int.TryParse(port, out var value) || value is < 1 or > 65535) throw new IOException("Enter an HTTP port from 1 through 65535.");
        var normalized = IisEndpoint.BindingIp(new DeploymentProfile { IisBindingIp = ip });
        return (normalized, value);
    }
    private static readonly string[] Runtimes = ["No Managed Code", "CLR v4.0"];
    private static string Runtime(string value) => value == Runtimes[1] ? "v4.0" : "";

    private async Task NewSiteAsync()
    {
        var values = EditFields("Create dedicated website and pool", "Creates an empty stopped website and new pool; no deployment or automatic activation.",
            ("Site name", "NewSite", null), ("Pool name", "NewSitePool", null),
            ("Physical directory", IisHostingPathPolicy.Suggest("NewSite"), null), ("IP address", "*", null),
            ("HTTP port", "8080", null), ("Host header", "", null), ("Managed runtime", Runtimes[0], Runtimes));
        if (values is null) return;
        var endpoint = Endpoint(values[3], values[4]);
        var change = new IisUtilityManagementEngine.Change("new-site", Site: values[0], Pool: values[1],
            Root: values[2], Ip: endpoint.Ip, Port: endpoint.Port, Host: values[5], Runtime: Runtime(values[6]));
        await ExecuteAsync(change, $"Create stopped website '{change.Site}' and pool '{change.Pool}'?\r\nPhysical path: {change.Root}\r\nHTTP {change.Ip}:{change.Port}:{change.Host}\r\nRuntime: {values[6]}");
    }

    private async Task PoolSettingsAsync(bool edit)
    {
        var pool = edit ? SelectedPools().Single() : "NewPool";
        var values = edit
            ? EditFields("Edit stopped unused pool", "Runtime-only edit; referenced pools cannot be changed.", ("Managed runtime", Runtimes[0], Runtimes))
            : EditFields("Create application pool", "Creates a stopped dedicated ApplicationPoolIdentity pool.", ("Pool name", pool, null), ("Managed runtime", Runtimes[0], Runtimes));
        if (values is null) return;
        var name = edit ? pool : values[0]; var runtime = values[^1];
        await ExecuteAsync(new(edit ? "edit-pool" : "new-pool", Pool: name, Runtime: Runtime(runtime)), $"Pool: {name}\r\nRuntime: {runtime}");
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
    private async Task EditBindingAsync(bool edit)
    {
        var inventory = _snapshot?.Inventory;
        if (inventory is null || inventory.Sites.Length == 0) return;
        var old = edit ? SelectedBindings().Single() : null;
        var names = inventory.Sites.Select(s => s.Name).ToArray();
        var chosen = old?.Site ?? SelectedSites().FirstOrDefault()?.Name ?? names[0];
        var row = edit ? _bindings.SelectedRows[0] : null;
        var values = EditFields(edit ? "Edit HTTP binding" : "Add HTTP binding", "Changes only the selected HTTP binding. For HTTPS use the dedicated certificate actions.",
            ("Website", chosen, edit ? new[] { chosen } : names), ("IP address", Convert.ToString(row?.Cells[3].Value) ?? "*", null),
            ("HTTP port", Convert.ToString(row?.Cells[4].Value) ?? "8080", null), ("Host header", Convert.ToString(row?.Cells[5].Value) ?? "", null));
        if (values is null) return;
        var site = inventory.Sites.Single(x => x.Name == values[0]);
        var endpoint = Endpoint(values[1], values[2]);
        var change = new IisUtilityManagementEngine.Change(edit ? "edit-binding" : "add-binding",
            Site: site.Name, SiteId: site.Id, Ip: endpoint.Ip, Port: endpoint.Port, Host: values[3],
            Bindings: old is null ? null : new[] { old });
        await ExecuteAsync(change, $"Website: {site.Name}\r\n" + (old is null ? "" : "Old: " + old.Information + "\r\n") +
            $"New HTTP binding: {change.Ip}:{change.Port}:{change.Host}");
    }

    private IisUtilityManagementEngine.Backup? SelectedBackup()
        => _backups.SelectedRows.Count == 1 ? _backups.SelectedRows[0].Tag as IisUtilityManagementEngine.Backup : null;

    private bool ReviewText(string title, string description, bool confirm)
    {
        using var dialog = new Form { Text = title, Width = 900, Height = 680, StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var text = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = false,
            ScrollBars = ScrollBars.Both, Font = GwdUi.MonoReading, Text = description };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        var cancel = UtilityWindowUi.Action(confirm ? "Cancel" : "Close", "stop"); cancel.DialogResult = DialogResult.Cancel;
        buttons.Controls.Add(cancel);
        if (confirm)
        {
            var proceed = UtilityWindowUi.Action("Review and continue", "refresh", danger: true); proceed.DialogResult = DialogResult.OK;
            buttons.Controls.Add(proceed);
        }
        dialog.Controls.Add(text); dialog.Controls.Add(buttons); dialog.CancelButton = cancel; dialog.AcceptButton = cancel;
        GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK;
    }

    private async Task PreviewSelectedBackupAsync()
    {
        var snapshot = _snapshot; var backup = SelectedBackup();
        if (Busy || snapshot is null || backup is null) return;
        IisUtilityManagementEngine.RestorePreview? preview = null;
        var complete = await WorkAsync(async ct => { preview = await Task.Run(() => _management.PreviewRestore(snapshot, backup), ct); });
        if (complete && preview is not null && !ClosingOrDisposed)
            ReviewText("IIS configuration restore — read-only preview", preview.Description, false);
    }

    private async Task RestoreSelectedAsync()
    {
        var snapshot = _snapshot; var backup = SelectedBackup();
        if (!MayMutate || snapshot is null || backup is null) return;
        IisUtilityManagementEngine.RestorePreview? preview = null;
        var prepared = await WorkAsync(async ct => { preview = await Task.Run(() => _management.PreviewRestore(snapshot, backup), ct); });
        if (!prepared || preview is null || ClosingOrDisposed ||
            !ReviewText("IIS restore — review current and target configuration", preview.Description, true)) return;
        if (MessageBox.Show(this, "FINAL CONFIRMATION: replace server-wide IIS configuration using " + backup.Name +
            "?\r\nIIS will be temporarily stopped. A verified safety backup is required. Application files and SQL databases are not restored.",
            "Confirm configuration restore", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var complete = await WorkAsync(async ct =>
        {
            _inventoryValid = false; _snapshot = null;
            SetStatus("Verifying backup and restoring IIS configuration...", GwdUi.Feedback.Loading);
            await _mutate(token => Task.Run(() => _management.RestoreAsync(snapshot, backup, preview, token), token), ct, false);
            SetStatus("Configuration restored and verified.", GwdUi.Feedback.Success);
        }, cancellable: false);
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
        var oldHost = Convert.ToString(row?.Cells[5].Value) ?? "";
        var modes = new[] { "Dedicated IP:port", "SNI hostname:port" };
        var certificateLabels = _certificateChoices.Select(x => x.ToString()).ToArray();
        var values = EditFields(replace ? "Replace HTTPS certificate" : "Add HTTPS binding",
            "Local certificate with private key required. Exclusive port only; no shared SSL endpoint, CCS or advanced SSL flags. " +
            "Replacement preserves endpoint and store. Certificate trust/live TLS is not proven.",
            ("Website", chosen, replace ? new[] { chosen } : names),
            ("IP address", Convert.ToString(row?.Cells[3].Value) ?? "*", replace ? new[] { Convert.ToString(row?.Cells[3].Value) ?? "*" } : null),
            ("HTTPS port", Convert.ToString(row?.Cells[4].Value) ?? "443", replace ? new[] { Convert.ToString(row?.Cells[4].Value) ?? "443" } : null),
            ("DNS host (SNI)", oldHost, replace ? new[] { oldHost } : null),
            ("TLS mode", oldHost.Length > 0 ? modes[1] : modes[0], replace ? new[] { oldHost.Length > 0 ? modes[1] : modes[0] } : modes),
            ("Certificate", certificateLabels[0], certificateLabels));
        if (values is null) return;
        var site = snapshot.Inventory.Sites.Single(s => s.Name == values[0]);
        var endpoint = Endpoint(values[1], values[2]);
        var certificate = _certificateChoices.Single(x => x.ToString() == values[5]);
        IisUtilityManagementEngine.TlsPlan? plan = null;
        var ready = await WorkAsync(async ct =>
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
        var complete = await WorkAsync(async ct =>
        {
            _inventoryValid = false; _snapshot = null;
            await _mutate(token => Task.Run(() => _management.ExecuteTlsAsync(snapshot, plan, token), token), ct, false);
            SetStatus("HTTPS mapping verified; live TLS/chain validation not performed.", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (complete && !ClosingOrDisposed) await ScanAsync();
    }

    private async Task InspectPortAsync()
    {
        var port = (int)_port.Value;
        await WorkAsync(async ct =>
        {
            SetStatus("Checking selected port and HTTP.sys reservations.", GwdUi.Feedback.Loading);
            var probe = new DeploymentProfile { TargetMode = "Local Server", HttpPort = port, SiteName = "", HostHeader = "", IisBindingIp = "*" };
            var result = await Task.Run(() => new IisPortSafety(_runner).InspectAsync(probe, ct), ct);
            if (ClosingOrDisposed) return;
            _detail.Text = result.Detail;
            SetStatus(result.BlocksDeployment ? "Conflict or unavailable evidence — inspect details." : "Port inspection complete.", result.BlocksDeployment ? GwdUi.Feedback.Warning : GwdUi.Feedback.Success);
        });
    }

    private async Task CleanAsync()
    {
        if (!MayMutate) return;
        var complete = await WorkAsync(async ct =>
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
            var progress = new Progress<(int Percent, string Detail)>(x => SetStatus($"{x.Percent}% — {x.Detail}"));
            // The cleanup service obtains and verifies its existing global,
            // target and volume leases. The Wizard gate must not double-lock.
            // Invalidate before invoking a destructive operation, not just on
            // success: a failed Clean may already have changed server state.
            _inventoryValid = false;
            _snapshot = null;
            await _mutate(async token =>
            {
                var backup = await Task.Run(() => _cleanup.ExecuteAsync(inventory, physical, progress, token), token);
                _runner.Report("[CLEAN IIS] Verified. Configuration backup: " + (backup ?? "not needed"));
            }, ct, true);
            SetStatus("Clean IIS verified; refresh inventory.", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (complete && !ClosingOrDisposed) await ScanAsync();
    }
}
