using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed partial class IndependentSqlUtilityForm
{
    private readonly DataGridView _sqlServices = UtilityWindowUi.Grid("Instance", "Service", "Kind", "State", "PID", "Startup", "Edition", "Version");
    private readonly ToolStripButton _scanServices = new("Scan services", UtilityWindowUi.Image("refresh")) { AccessibleName = "Scan services", DisplayStyle = ToolStripItemDisplayStyle.ImageAndText };
    private readonly ToolStripButton _useInstance = new("Use instance", UtilityWindowUi.Image("server")) { AccessibleName = "Use selected instance", DisplayStyle = ToolStripItemDisplayStyle.ImageAndText };
    private readonly ToolStripMenuItem _startService = new("Start");
    private readonly ToolStripMenuItem _stopService = new("Stop");
    private readonly ToolStripMenuItem _restartService = new("Restart");
    private readonly ToolStripMenuItem _resetSa = new("Reset sa password...");
    private readonly ToolStripMenuItem _mixedMode = new("Enable Mixed Mode...");
    private readonly ToolStripMenuItem _downloadExpress = new("Download Express...");
    private readonly ToolStripMenuItem _installExpress = new("Install new Express...");
    private readonly Label _serviceSummary = new() { AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false, Padding = new Padding(6), Text = "Scan local Windows services. SQL authentication not required." };
    private static readonly string[] ExpressVersions = ["SQL Server 2019 Express", "SQL Server 2022 Express"];

    private void BuildInstanceAdministrationTab()
    {
        var panel = UtilityWindowUi.Stack(3);
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var toolbar = SqlCommandBar("Instance and service commands", _scanServices, _useInstance, new ToolStripSeparator(),
            SqlCommandMenu("Service controls", _startService, _stopService, _restartService),
            SqlCommandMenu("Authentication", _mixedMode, _resetSa),
            SqlCommandMenu("SQL Express setup", _downloadExpress, _installExpress));
        _sqlServices.AccessibleName = "Local SQL services";
        panel.Controls.Add(toolbar, 0, 0); panel.Controls.Add(_serviceSummary, 0, 1); panel.Controls.Add(_sqlServices, 0, 2);
        UtilityWindowUi.Tab(_workspace, "Instances & services", panel);
        _sqlServices.SelectionChanged += (_, _) => { if (!ClosingOrDisposed) RefreshState(); };
        _scanServices.Click += async (_, _) => await LifecycleClickAsync(() => ScanInstanceServicesAsync());
        _useInstance.Click += (_, _) =>
        {
            if (Busy || SelectedService()?.Instance is not { } registration) return;
            _instance.Text = registration.Endpoint;
            _workspace.SelectedIndex = 0;
            SetStatus("Instance selected. Connect explicitly with the selected authentication.");
        };
        _startService.Click += async (_, _) => await LifecycleClickAsync(() => ChangeSqlServiceAsync("start"));
        _stopService.Click += async (_, _) => await LifecycleClickAsync(() => ChangeSqlServiceAsync("stop"));
        _restartService.Click += async (_, _) => await LifecycleClickAsync(() => ChangeSqlServiceAsync("restart"));
        _resetSa.Click += async (_, _) => await LifecycleClickAsync(ResetSaFromUtilityAsync);
        _mixedMode.Click += async (_, _) => await LifecycleClickAsync(EnableMixedModeFromUtilityAsync);
        _downloadExpress.Click += async (_, _) => await LifecycleClickAsync(DownloadExpressFromUtilityAsync);
        _installExpress.Click += async (_, _) => await LifecycleClickAsync(InstallExpressFromUtilityAsync);
    }

    private SqlUtilityInstanceService.ServiceRow? SelectedService() =>
        _sqlServices.SelectedRows.Count == 1 ? _sqlServices.SelectedRows[0].Tag as SqlUtilityInstanceService.ServiceRow : null;

    private void RefreshInstanceCommands()
    {
        var selected = SelectedService();
        _scanServices.Enabled = !Busy;
        _sqlServices.Enabled = !Busy;
        _useInstance.Enabled = !Busy && selected?.Instance is not null;
        _startService.Enabled = MayMutate && selected is { State: "Stopped", StartMode: not 4 };
        _stopService.Enabled = MayMutate && selected is { State: "Running" };
        _restartService.Enabled = MayMutate && selected is { State: "Running", StartMode: not 4 };
        _mixedMode.Enabled = _resetSa.Enabled = MayMutate && selected is { Kind: "Database Engine", State: "Running", Instance: not null };
        _downloadExpress.Enabled = _installExpress.Enabled = MayMutate;
    }

    private async Task ScanInstanceServicesAsync(bool reportStatus = true)
    {
        await WorkAsync("Reading SQL service states", async ct =>
        {
            _sqlServices.Rows.Clear();
            _serviceSummary.Text = "Reading local instance registration and SCM states...";
            var rows = await Task.Run(() => SqlUtilityInstanceService.Scan(ct), ct);
            if (ClosingOrDisposed) return;
            foreach (var row in rows)
            {
                var index = _sqlServices.Rows.Add(row.Instance?.Endpoint ?? "(shared)", row.Service, row.Kind, row.State,
                    row.ProcessId == 0 ? "" : row.ProcessId.ToString(), row.Startup, row.Instance?.Edition ?? "", row.Instance?.Version ?? "");
                _sqlServices.Rows[index].Tag = row;
            }
            _sqlServices.ClearSelection();
            _serviceSummary.Text = $"{rows.Length} SQL service registrations. Select a row explicitly. Running SCM state is not proof of SQL authentication.";
            if (reportStatus) SetStatus("Local SQL service inventory refreshed.", GwdUi.Feedback.Success);
        });
    }

    private bool ConfirmInstanceAction(string title, string detail) =>
        MessageBox.Show(this, detail, title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private async Task ChangeSqlServiceAsync(string action)
    {
        var row = SelectedService();
        if (!MayMutate || row is null) return;
        if (!ConfirmInstanceAction("Confirm SQL service " + action,
            $"Local computer: {Environment.MachineName}\r\nService: {row.Service}\r\nInstance: {row.Instance?.Endpoint ?? "(shared)"}\r\n" +
            $"Current state: {row.State}\r\nAction: {action}\r\n\r\n" +
            "Stopping/restarting may interrupt applications and SQL sessions. Only this selected service is controlled; " +
            "dependent services are not forcibly stopped and startup type is unchanged.")) return;
        var ok = await WorkAsync("Changing SQL service state", async ct =>
        {
            var service = new SqlUtilityInstanceService(_runner);
            SqlUtilityInstanceService.ServiceRow? result = null;
            await _mutate(async token =>
            {
                result = await Task.Run(() => service.ChangeAsync(row, action, token), token);
            }, ct, false);
            if (result is not null) SetStatus(result.Service + ": " + result.State + " (SCM verified).", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (ClosingOrDisposed) return;
        // A stopped/restarted service invalidates all existing SQL session observations.
        InvalidateConnection(); _sqlServices.Rows.Clear();
        if (ok) await ScanInstanceServicesAsync();
        else _serviceSummary.Text = "Service result uncertain. Scan before another operation.";
    }

    private string? AskAdminPassword(string title, string description)
    {
        using var dialog = new GwdForm { Text = title, Width = 620, Height = 300, StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var panel = UtilityWindowUi.Stack(6); panel.Padding = new Padding(12);
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        for (var i = 1; i < 6; i++) panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var note = new Label { Dock = DockStyle.Fill, Text = description, Padding = new Padding(2) };
        var first = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, MaxLength = 128 };
        var second = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, MaxLength = 128 };
        var toolbar = UtilityWindowUi.Toolbar();
        var okay = UtilityWindowUi.Action("Confirm password", "edit", primary: true); okay.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        toolbar.Controls.AddRange([okay, cancel]);
        panel.Controls.Add(note, 0, 0); panel.Controls.Add(UtilityWindowUi.Caption("New password (12–128 characters)"), 0, 1);
        panel.Controls.Add(first, 0, 2); panel.Controls.Add(UtilityWindowUi.Caption("Repeat password"), 0, 3);
        panel.Controls.Add(second, 0, 4); panel.Controls.Add(toolbar, 0, 5);
        void Validate() => okay.Enabled = first.Text == second.Text && first.Text.Length >= 12 &&
            !string.IsNullOrWhiteSpace(first.Text) && !first.Text.Any(char.IsControl);
        first.TextChanged += (_, _) => Validate(); second.TextChanged += (_, _) => Validate(); Validate();
        dialog.Controls.Add(panel); dialog.AcceptButton = cancel; dialog.CancelButton = cancel; GwdUi.StyleTree(dialog);
        if (dialog.ShowDialog(this) != DialogResult.OK) return null;
        var value = first.Text;
        SqlUtilityInstanceService.ValidatePassword(value);
        first.Clear(); second.Clear();
        return value;
    }

    private async Task EnableMixedModeFromUtilityAsync()
    {
        var row = SelectedService();
        if (!MayMutate || row is not { Kind: "Database Engine", State: "Running", Instance: { } registration }) return;
        var trust = _trust.Checked;
        if (!ConfirmInstanceAction("Confirm SQL authentication configuration",
            $"Local instance: {registration.Endpoint}\r\n\r\nEnable SQL Server and Windows Authentication (Mixed Mode) using a verified Windows sysadmin connection? " +
            "This can allow existing enabled SQL logins to authenticate after a separately confirmed restart. " +
            "The built-in sa enablement, passwords and network protocols will not be changed. " +
            (trust ? "The currently selected Trust server certificate option applies to this local SQL connection." :
                "SQL connection requires trusted server certificate."))) return;
        var ok = await WorkAsync("Enabling Mixed Mode", async ct =>
        {
            string? detail = null;
            await _mutate(async token =>
            {
                detail = await Task.Run(() => SqlUtilityInstanceService.RequestMixedModeAsync(row, trust, token), token);
            }, ct, false);
            if (detail is null || ClosingOrDisposed) return;
            _runner.Report("[SQL UTILITY] " + registration.Endpoint + ": " + detail);
            SetStatus(detail, detail.Contains("pending", StringComparison.OrdinalIgnoreCase) || detail.Contains("NOT active", StringComparison.OrdinalIgnoreCase)
                ? GwdUi.Feedback.Warning : GwdUi.Feedback.Success);
            MessageBox.Show(this, detail, "SQL authentication mode", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }, cancellable: false);
        if (ClosingOrDisposed) return;
        InvalidateConnection();
        if (!ok) _serviceSummary.Text = "Authentication configuration uncertain; inspect SQL and registry before another change.";
    }

    private async Task ResetSaFromUtilityAsync()
    {
        var row = SelectedService();
        if (!MayMutate || row is not { Kind: "Database Engine", State: "Running", Instance: { } registration }) return;
        var password = AskAdminPassword("Reset built-in sa password",
            "Local instance: " + registration.Endpoint +
            ". Requires Windows sysadmin access and an enabled built-in sa in Mixed Mode. " +
            "No service restart, registry repair, login enablement or emergency recovery is attempted.");
        if (password is null) return;
        if (!ConfirmInstanceAction("Confirm sa password change", "Reset built-in sa on " + registration.Endpoint +
            " only? Existing applications using sa may lose access until their credentials are updated. The project connection settings will not be edited.")) return;
        SecretRedactor.Register(password);
        var ok = await WorkAsync("Resetting sa password", async ct =>
        {
            await _mutate(async token => await Task.Run(async () =>
            {
                SqlUtilityInstanceService.RequireCurrent(row, token);
                await _sql.ValidateTimedSaResetAsync(registration.Endpoint, token);
                await _sql.ResetVerifiedLocalSaPasswordAsync(registration.Endpoint, password, token);
                try { await _sql.VerifyFreshLocalSaPasswordAsync(registration.Endpoint, password, CancellationToken.None); }
                catch { throw new IOException("Password mutation was sent but fresh sa authentication did not verify. Do not retry blindly; inspect the exact instance."); }
            }, token), ct, false);
            _runner.Report("[SQL UTILITY] Built-in sa reset and fresh identity verified on " + registration.Endpoint);
            SetStatus("sa password reset; fresh local SQL authentication verified.", GwdUi.Feedback.Success);
        }, cancellable: false);
        if (ClosingOrDisposed) return;
        _password.Clear(); InvalidateConnection();
        if (ok) MessageBox.Show(this, "sa password changed and verified on " + registration.Endpoint +
            ". Project credentials are unchanged.", "SQL password reset", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private string? AskExpressVersion()
    {
        using var dialog = new GwdForm { Text = "SQL Server Express version", Width = 500, Height = 170, StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var versions = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        versions.Items.AddRange(ExpressVersions.Cast<object>().ToArray()); versions.SelectedIndex = 1;
        var bar = UtilityWindowUi.Toolbar(); bar.Dock = DockStyle.Bottom;
        var okay = UtilityWindowUi.Action("Continue", "run", primary: true); okay.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        bar.Controls.AddRange([okay, cancel]); dialog.Controls.Add(bar); dialog.Controls.Add(versions);
        dialog.AcceptButton = okay; dialog.CancelButton = cancel; GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK ? versions.SelectedItem as string : null;
    }

    private async Task DownloadExpressFromUtilityAsync()
    {
        if (!MayMutate) return;
        var version = AskExpressVersion(); if (version is null) return;
        using var picker = new FolderBrowserDialog { Description = "Download the Microsoft Express media downloader into a new subdirectory." };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var directory = picker.SelectedPath;
        var progress = new Progress<int>(value => SetStatus("Downloading Express: " + value + "%", GwdUi.Feedback.Loading));
        await WorkAsync("Downloading SQL Express", async ct =>
        {
            string? path = null;
            await _mutate(async token =>
            {
                path = await Task.Run(() => new SqlUtilityInstanceService(_runner).DownloadExpressAsync(version, directory, progress, token), token);
            }, ct, false);
            if (path is null || ClosingOrDisposed) return;
            SetStatus("Microsoft-signed downloader saved; not executed.", GwdUi.Feedback.Success);
            MessageBox.Show(this, path + "\r\n\r\nUse the Microsoft downloader to obtain complete Express media, then select its setup.exe in Install new Express.",
                "Verified Express download", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
    }

    private async Task InstallExpressFromUtilityAsync()
    {
        if (!MayMutate) return;
        var version = AskExpressVersion(); if (version is null) return;
        var name = AskLifecycleName("New SQL instance name", "SQLEXPRESS", "Enter an unused local SQL Server instance name."); if (name is null) return;
        SqlUtilityInstanceService.ValidateInstanceName(name);
        using var picker = new OpenFileDialog { Title = "Select setup.exe from complete official Express installation media",
            Filter = "SQL setup executable (setup.exe)|setup.exe", CheckFileExists = true, Multiselect = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var setup = picker.FileName;
        if (!ConfirmInstanceAction("Confirm new SQL Express installation",
            $"{version}\r\nInstance: {name}\r\nMedia: {setup}\r\n\r\n" +
            "Confirm this is complete official Express media and you accept the Microsoft SQL Server license terms. " +
            "Install a new Database Engine with Windows authentication, current Windows account as administrator and network protocols disabled. " +
            "Existing instances are not upgraded, repaired or rebuilt.")) return;
        SqlUtilityInstanceService.InstallReceipt? receipt = null;
        var ok = await WorkAsync("Installing SQL Express", async ct =>
        {
            await _mutate(async token =>
            {
                receipt = await Task.Run(() => new SqlUtilityInstanceService(_runner).InstallExpressAsync(setup, name, version, token), token);
            }, ct, false);
            if (receipt is null || ClosingOrDisposed) return;
            SetStatus(receipt.Detail, receipt.Ready ? GwdUi.Feedback.Success : GwdUi.Feedback.Warning);
            MessageBox.Show(this, receipt.Detail, "SQL Setup outcome", MessageBoxButtons.OK,
                receipt.Ready ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }, cancellable: false);
        if (ClosingOrDisposed) return;
        InvalidateConnection(); _sqlServices.Rows.Clear();
        if (ok && receipt is not null)
        {
            _instance.Text = receipt.Endpoint;
            await DiscoverAsync(); await ScanInstanceServicesAsync();
        }
        else _serviceSummary.Text = "Setup result uncertain. Review installation logs and scan services.";
    }
}
