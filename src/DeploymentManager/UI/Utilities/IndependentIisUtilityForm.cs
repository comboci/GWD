using System.Net.NetworkInformation;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed class IndependentIisUtilityForm : UtilityWorkspaceForm
{
    private readonly CommandRunner _runner;
    private readonly EnvironmentService _environment;
    private readonly IisGlobalCleanup _cleanup;
    private readonly UtilityMutation _mutate;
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
        var toolbar = UtilityWindowUi.Toolbar();
        toolbar.Controls.AddRange([_scan, _clean, CancelWork, _summary]);
        var top = UtilityWindowUi.Stack(2);
        top.AutoSize = true;
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize)); top.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        top.Controls.Add(toolbar, 0, 0); top.Controls.Add(Mode, 0, 1);
        LayoutRoot.Controls.Add(top, 0, 1);
        UtilityWindowUi.Tab(_tabs, "Websites", _sites);
        UtilityWindowUi.Tab(_tabs, "Bindings", _bindings);
        UtilityWindowUi.Tab(_tabs, "Application pools", _pools);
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
    }

    private async Task ScanAsync()
    {
        await WorkAsync(async ct =>
        {
            _inventoryValid = false;
            _summary.Text = "Scanning…";
            _sites.Rows.Clear(); _bindings.Rows.Clear(); _pools.Rows.Clear(); _ports.Rows.Clear();
            SetStatus("Reading IIS inventory and local TCP listeners.", GwdUi.Feedback.Loading);
            var inventory = await Task.Run(async () =>
            {
                var state = await _environment.CheckIisAsync();
                if (!state.Installed) throw new IOException(state.Detail);
                var sites = await _environment.ListIisSitesAsync(ct);
                var pools = await _environment.ListIisAppPoolsAsync(ct);
                var bindings = IisPortSafety.ParseBindings(sites);
                var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                return (sites, pools, bindings, listeners);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (ClosingOrDisposed) return;
            foreach (var site in inventory.sites) _sites.Rows.Add(site.Name, site.State, site.Bindings, site.PhysicalPath, site.AppPool);
            foreach (var pool in inventory.pools) _pools.Rows.Add(pool.Name, pool.State);
            foreach (var binding in inventory.bindings) _bindings.Rows.Add(binding.Site, binding.State, binding.Protocol, binding.Ip, binding.Port, binding.Host);
            foreach (var listener in inventory.listeners.OrderBy(x => x.Port).ThenBy(x => x.Address.ToString()))
            {
                var related = inventory.bindings.Where(x => x.Port == listener.Port).Select(x => x.Site).Distinct().ToArray();
                _ports.Rows.Add(listener.Address.ToString(), listener.Port, related.Length == 0 ? "No recorded HTTP(S) binding" : string.Join(", ", related));
            }
            _inventoryValid = true;
            _summary.Text = $"{inventory.sites.Count} sites  •  {inventory.bindings.Length} HTTP(S) bindings  •  {inventory.pools.Count} pools";
            SetStatus("Inventory read. A binding is not proof of TCP process ownership.", GwdUi.Feedback.Success);
        });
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
            await _mutate(async token =>
            {
                var backup = await Task.Run(() => _cleanup.ExecuteAsync(inventory, physical, progress, token), token);
                _runner.Report("[CLEAN IIS] Verified. Configuration backup: " + (backup ?? "not needed"));
            }, ct, true);
            _inventoryValid = false;
            SetStatus("Clean IIS verified; refresh inventory.", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (complete && !ClosingOrDisposed) await ScanAsync();
    }
}
