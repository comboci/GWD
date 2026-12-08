using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed partial class IndependentSqlUtilityForm
{
    private SqlUtilityEngine.SecuritySnapshot? _securityInventory;
    private readonly DataGridView _securityLogins = UtilityWindowUi.Grid("Login", "Type", "Disabled", "Default database", "Server roles", "Password policy");
    private readonly DataGridView _securityUsers = UtilityWindowUi.Grid("Database principal", "Type", "Authentication", "Mapped login", "Direct database roles");
    private readonly Button _scanSecurity = UtilityWindowUi.Action("Refresh security", "refresh", primary: true);
    private readonly ToolStripMenuItem _newLogin = new("New SQL login...");
    private readonly ToolStripMenuItem _newScopedLogin = new("New login + user...");
    private readonly ToolStripMenuItem _mapUser = new("Map login to database...");
    private readonly ToolStripMenuItem _resetLogin = new("Reset login password...");
    private readonly ToolStripMenuItem _grantRole = new("Grant role...");
    private readonly ToolStripMenuItem _revokeRole = new("Revoke role...");
    private readonly Label _securitySummary = new() { Dock = DockStyle.Fill, AutoSize = true, UseMnemonic = false, Padding = new Padding(6), Text = "Connect, optionally choose a user database, then refresh security." };
    private TabPage? _securityPage;

    private void BuildSecurityAdministrationTab()
    {
        var panel = UtilityWindowUi.Stack(2);
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var header = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1 };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.Controls.Add(_scanSecurity, 0, 0);
        header.Controls.Add(_securitySummary, 1, 0);
        panel.Controls.Add(header, 0, 0);
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            Size = new Size(850, 530), SplitterDistance = 250, Panel1MinSize = 100, Panel2MinSize = 100 };
        var logins = UtilityWindowUi.Stack(2);
        logins.RowStyles.Add(new RowStyle(SizeType.AutoSize)); logins.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var loginTools = SqlCommandBar("Server login commands", new ToolStripLabel("Server logins") { Font = GwdUi.Section },
            SqlCommandMenu("Accounts", _newLogin, new ToolStripSeparator(), _resetLogin),
            SqlCommandMenu("Database access", _newScopedLogin, _mapUser));
        _securityLogins.AccessibleName = "Server logins";
        logins.Controls.Add(loginTools, 0, 0); logins.Controls.Add(_securityLogins, 0, 1);
        var users = UtilityWindowUi.Stack(2);
        users.RowStyles.Add(new RowStyle(SizeType.AutoSize)); users.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var userTools = SqlCommandBar("Database user commands", new ToolStripLabel("Database users") { Font = GwdUi.Section },
            SqlCommandMenu("Direct roles", _grantRole, _revokeRole));
        _securityUsers.AccessibleName = "Users of the selected database";
        users.Controls.Add(userTools, 0, 0); users.Controls.Add(_securityUsers, 0, 1);
        split.Panel1.Controls.Add(logins); split.Panel2.Controls.Add(users);
        panel.Controls.Add(split, 0, 1);
        _securityPage = UtilityWindowUi.Tab(_workspace, "Security / Users", panel);
        _securityLogins.SelectionChanged += (_, _) => { if (!ClosingOrDisposed) RefreshState(); };
        _securityUsers.SelectionChanged += (_, _) => { if (!ClosingOrDisposed) RefreshState(); };
        _scanSecurity.Click += async (_, _) => await LifecycleClickAsync(RefreshSecurityAsync);
        _newLogin.Click += async (_, _) => await LifecycleClickAsync(() => CreateSecurityLoginAsync(false));
        _newScopedLogin.Click += async (_, _) => await LifecycleClickAsync(() => CreateSecurityLoginAsync(true));
        _mapUser.Click += async (_, _) => await LifecycleClickAsync(MapSecurityUserAsync);
        _resetLogin.Click += async (_, _) => await LifecycleClickAsync(ResetSecurityLoginAsync);
        _grantRole.Click += async (_, _) => await LifecycleClickAsync(() => ChangeSecurityRoleAsync(true));
        _revokeRole.Click += async (_, _) => await LifecycleClickAsync(() => ChangeSecurityRoleAsync(false));
    }

    private SqlUtilityEngine.SecurityLogin? SelectedLogin() =>
        _securityLogins.SelectedRows.Count == 1 ? _securityLogins.SelectedRows[0].Tag as SqlUtilityEngine.SecurityLogin : null;
    private SqlUtilityEngine.SecurityUser? SelectedUser() =>
        _securityUsers.SelectedRows.Count == 1 ? _securityUsers.SelectedRows[0].Tag as SqlUtilityEngine.SecurityUser : null;

    private bool SecurityLocalAdmin => MayMutate && _session is not null && IsVerifiedLocal() && _securityInventory is { Admin: true };
    private bool SecurityDatabaseReady => _securityInventory is { Stamp: not null, Database: { Id: > 4, ReadOnly: false } database } &&
        database.Name == ActiveDatabase?.Name;

    private void RefreshSecurityCommands()
    {
        _scanSecurity.Enabled = !Busy && _session is not null && _inventory is not null;
        _securityLogins.Enabled = _securityUsers.Enabled = !Busy;
        var login = SelectedLogin();
        var user = SelectedUser();
        var mixed = _securityInventory is { MixedMode: true };
        var mapped = user is { MappedSqlUser: true } && _securityInventory?.Logins.Any(x => x.Sid == user.Sid && x.Ordinary) == true;
        _newLogin.Enabled = SecurityLocalAdmin && mixed;
        _newScopedLogin.Enabled = SecurityLocalAdmin && mixed && SecurityDatabaseReady;
        _mapUser.Enabled = SecurityLocalAdmin && SecurityDatabaseReady && login is { Ordinary: true };
        _resetLogin.Enabled = SecurityLocalAdmin && mixed && login is { Ordinary: true };
        _grantRole.Enabled = _revokeRole.Enabled = SecurityLocalAdmin && SecurityDatabaseReady && mapped;
    }

    private void InvalidateSecurityInventory()
    {
        _securityInventory = null;
        _securityLogins.Rows.Clear(); _securityUsers.Rows.Clear();
        _securitySummary.Text = "Security inventory is stale. Refresh for the explicitly selected instance/database.";
    }

    private static string ShowRoles(string roles) => roles.Length == 0 ? "(none explicitly assigned)" : roles.Replace('\u001F', ',').Replace(",", ", ");

    private async Task RefreshSecurityAsync()
    {
        var spec = _session; var server = _inventory?.Server;
        if (Busy || spec is null || server is null) return;
        var database = ActiveDatabase;
        InvalidateSecurityInventory();
        await WorkAsync("Reading SQL security", async ct =>
        {
            var snapshot = await Task.Run(() => SqlUtilityEngine.ReadSecurityAsync(spec, server, database, ct), ct);
            if (ClosingOrDisposed) return;
            _securityInventory = snapshot;
            foreach (var login in snapshot.Logins)
            {
                var i = _securityLogins.Rows.Add(login.Name, login.Type, login.Disabled ? "Yes" : "No", login.DefaultDatabase,
                    ShowRoles(login.Roles), login.Type == "SQL_LOGIN" ? (login.PasswordPolicy ? "On" : "Off") : "—");
                _securityLogins.Rows[i].Tag = login;
            }
            foreach (var user in snapshot.Users)
            {
                var mapped = snapshot.Logins.FirstOrDefault(x => x.Sid.Length > 0 && x.Sid == user.Sid)?.Name ?? "—";
                var i = _securityUsers.Rows.Add(user.Name, user.Type, user.Authentication, mapped, ShowRoles(user.Roles));
                _securityUsers.Rows[i].Tag = user;
            }
            _securityLogins.ClearSelection(); _securityUsers.ClearSelection();
            _securitySummary.Text = $"Instance: {snapshot.Server.Name} | Database: {snapshot.Database?.Name ?? "(none)"}\r\n" +
                (snapshot.Admin ? "sysadmin metadata" : "Permission-filtered metadata; no administration") +
                (snapshot.MixedMode ? " | Mixed Mode" : " | Windows authentication only");
            SetStatus($"Security refreshed: {snapshot.Logins.Length} visible server principals, {snapshot.Users.Length} database principals. " +
                "Roles shown are direct memberships, not effective permissions.", GwdUi.Feedback.Success);
        });
    }

    private (string Name, string Preset)? AskSecurityIdentity(string title, string initial, bool roles)
    {
        using var dialog = new GwdForm { Text = title, Width = 580, Height = roles ? 260 : 200, StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var panel = UtilityWindowUi.Stack(roles ? 5 : 3); panel.Padding = new Padding(12);
        for (var i = 0; i < (roles ? 5 : 3); i++) panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var name = new TextBox { Dock = DockStyle.Top, Text = initial, MaxLength = 80 };
        var preset = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        preset.Items.AddRange(SqlUtilitySecurityPolicy.RolePresets.Cast<object>().ToArray()); preset.SelectedIndex = 0;
        panel.Controls.Add(UtilityWindowUi.Caption("New literal principal name"), 0, 0); panel.Controls.Add(name, 0, 1);
        if (roles) { panel.Controls.Add(UtilityWindowUi.Caption("Explicit database access preset"), 0, 2); panel.Controls.Add(preset, 0, 3); }
        var bar = UtilityWindowUi.Toolbar();
        var okay = UtilityWindowUi.Action("Continue", "run", primary: true); okay.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        bar.Controls.AddRange([okay, cancel]); panel.Controls.Add(bar, 0, roles ? 4 : 2);
        dialog.Controls.Add(panel); dialog.AcceptButton = okay; dialog.CancelButton = cancel; GwdUi.StyleTree(dialog);
        if (dialog.ShowDialog(this) != DialogResult.OK) return null;
        SqlUtilitySecurityPolicy.RequireNewPrincipalName(name.Text.Trim());
        return (name.Text.Trim(), roles ? (string)preset.SelectedItem! : "Connect only");
    }

    private string? AskDatabaseRole(bool grant)
    {
        using var dialog = new GwdForm { Text = grant ? "Grant explicit database role" : "Revoke explicit database role",
            Width = 500, Height = 170, StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var options = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList };
        options.Items.AddRange(["db_datareader", "db_datawriter"]); options.SelectedIndex = 0;
        var bar = UtilityWindowUi.Toolbar(); bar.Dock = DockStyle.Bottom;
        var okay = UtilityWindowUi.Action("Review", "edit", primary: true); okay.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        bar.Controls.AddRange([okay, cancel]); dialog.Controls.Add(bar); dialog.Controls.Add(options);
        dialog.AcceptButton = cancel; dialog.CancelButton = cancel; GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK ? options.SelectedItem as string : null;
    }

    private async Task RunSecurityChangeAsync(string operation, Func<CancellationToken, Task<SqlUtilityEngine.SecurityReceipt>> action)
    {
        if (!SecurityLocalAdmin) return;
        var ok = await WorkAsync("Applying SQL security change", async ct =>
        {
            SqlUtilityEngine.SecurityReceipt? result = null;
            await _mutate(async token =>
            {
                result = await Task.Run(() => action(token), token);
            }, ct, false);
            if (result is null || ClosingOrDisposed) return;
            _runner.Report("[SQL UTILITY] " + operation + ": " + result.Detail);
            SetStatus(result.Detail, GwdUi.Feedback.Success);
            MessageBox.Show(this, result.Detail, operation, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }, cancellable: false);
        if (ClosingOrDisposed) return;
        InvalidateSecurityInventory();
        if (ok) { await RefreshSecurityAsync(); if (_securityPage is not null) _workspace.SelectedTab = _securityPage; }
        else SetStatus("Security operation did not verify. Refresh and inspect actual principals before retrying.", GwdUi.Feedback.Warning);
    }

    private async Task CreateSecurityLoginAsync(bool mapDatabase)
    {
        var spec = _session; var snapshot = _securityInventory;
        if (!SecurityLocalAdmin || spec is null || snapshot is null || !snapshot.MixedMode || (mapDatabase && !SecurityDatabaseReady)) return;
        var identity = AskSecurityIdentity(mapDatabase ? "Create SQL login and mapped user" : "Create SQL login",
            "AppUser", mapDatabase);
        if (identity is null) return;
        var (name, preset) = identity.Value;
        var password = AskAdminPassword("New SQL login password",
            "Password policy ON. Expiration OFF for application accounts. The password is not stored in a project or log.");
        if (password is null) return;
        if (!ConfirmInstanceAction("Confirm new SQL principal",
            $"Instance: {snapshot.Server.Name}\r\nNew login: {name}\r\n" +
            (mapDatabase ? $"Database: {snapshot.Database!.Name}\r\nMapped user: {name}\r\nExplicit access: {preset}\r\n" : "No user database mapping.\r\n") +
            "\r\nNo server roles or administrator grants. After commit a fresh login checks access to all currently online user databases. " +
            "If fresh identity or the requested access cannot be verified, the utility will attempt to disable only the exact newly created login and retain its mapping for review. " +
            "System database/public permissions and future security changes are outside that proof.")) return;
        await RunSecurityChangeAsync("Create SQL login", ct => SqlUtilityEngine.CreateSecurityLoginAsync(spec, snapshot, name, password, mapDatabase, preset, ct));
    }

    private async Task MapSecurityUserAsync()
    {
        var spec = _session; var snapshot = _securityInventory; var login = SelectedLogin();
        if (!SecurityLocalAdmin || !SecurityDatabaseReady || spec is null || snapshot is null || login is not { Ordinary: true }) return;
        var identity = AskSecurityIdentity("Map selected login to database", login.Name, true); if (identity is null) return;
        var (user, preset) = identity.Value;
        if (!ConfirmInstanceAction("Confirm new database user",
            $"Instance: {snapshot.Server.Name}\r\nLogin: {login.Name}\r\nDatabase: {snapshot.Database!.Name}\r\nNew user: {user}\r\n" +
            $"Explicit access: {preset}\r\n\r\nOnly this new database mapping and selected roles are granted. Existing login privileges in other catalogs are unchanged.")) return;
        await RunSecurityChangeAsync("Map SQL user", ct => SqlUtilityEngine.MapSecurityUserAsync(spec, snapshot, login, user, preset, ct));
    }

    private async Task ChangeSecurityRoleAsync(bool grant)
    {
        var spec = _session; var snapshot = _securityInventory; var user = SelectedUser();
        if (!SecurityLocalAdmin || !SecurityDatabaseReady || spec is null || snapshot is null || user is not { MappedSqlUser: true }) return;
        var role = AskDatabaseRole(grant); if (role is null) return;
        if (!ConfirmInstanceAction("Confirm direct database role change",
            $"Instance: {snapshot.Server.Name}\r\nDatabase: {snapshot.Database!.Name}\r\nUser: {user.Name}\r\n" +
            $"Action: {(grant ? "Grant" : "Revoke")} {role}\r\n\r\nOther memberships, direct grants, inherited permissions and logins are unchanged.")) return;
        await RunSecurityChangeAsync("Change database role", ct => SqlUtilityEngine.ChangeDatabaseRoleAsync(spec, snapshot, user, role, grant, ct));
    }

    private async Task ResetSecurityLoginAsync()
    {
        var spec = _session; var snapshot = _securityInventory; var login = SelectedLogin();
        if (!SecurityLocalAdmin || spec is null || snapshot is null || !snapshot.MixedMode || login is not { Ordinary: true }) return;
        var password = AskAdminPassword("Reset selected SQL login", "Instance: " + snapshot.Server.Name + "\r\nLogin: " + login.Name +
            "\r\nExisting applications using this login may need new credentials. No project setting is changed.");
        if (password is null) return;
        if (!ConfirmInstanceAction("Confirm SQL login password reset", $"Reset {login.Name} on {snapshot.Server.Name} only? Verify fresh login after the change.")) return;
        await RunSecurityChangeAsync("Reset SQL login password", ct => SqlUtilityEngine.ResetSecurityLoginAsync(spec, snapshot, login, password, ct));
    }
}
