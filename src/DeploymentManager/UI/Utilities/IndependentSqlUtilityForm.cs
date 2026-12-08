using System.Data;
using System.Diagnostics;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed partial class IndependentSqlUtilityForm : UtilityWorkspaceForm
{
    private readonly CommandRunner _runner;
    private readonly SqlServerService _sql;
    private readonly UtilityMutation _mutate;
    private readonly Label _instanceCaption = UtilityWindowUi.Caption("Instance");
    private readonly Button _connectionSettings = UtilityWindowUi.Action("Connection settings", "edit");
    private readonly Button _useProjectSettings = UtilityWindowUi.Action("Use project settings", "edit");
    internal event EventHandler? ProjectSettingsRequested;
    private bool _readingInitialInventory;
    private bool _editingConnection;
    private bool _keepConnection;
    private string? _projectConnectionTemplate;
    private readonly ComboBox _instance = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDown, Margin = new Padding(4, 8, 4, 4) };
    private readonly ComboBox _auth = new() { Width = 194, AccessibleName = "Authentication", DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(4, 8, 4, 4) };
    private readonly TextBox _user = new() { Width = 120, AccessibleName = "SQL login", PlaceholderText = "Login", Margin = new Padding(4, 8, 4, 4) };
    private readonly TextBox _password = new() { Width = 135, AccessibleName = "SQL password", UseSystemPasswordChar = true, PlaceholderText = "Password", Margin = new Padding(4, 8, 4, 4) };
    private readonly CheckBox _trust = new() { Text = "Trust server certificate", AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
    private readonly Button _discover = UtilityWindowUi.Action("Discover", "search");
    private readonly Button _connect = UtilityWindowUi.Action("Connect / Refresh", "refresh", primary: true);
    private readonly ComboBox _database = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(4, 8, 4, 4) };
    private readonly Button _inspect = UtilityWindowUi.Action("Inspect database", "database");
    private readonly Button _backup = UtilityWindowUi.Action("Full backup / ZIP...", "save");
    private readonly ToolStripMenuItem _verifyBackup = new("Verify backup...");
    private readonly ToolStripMenuItem _restore = new("Restore as new database...");
    private readonly Button _browse = UtilityWindowUi.Action("Open file folder", "folder");
    private readonly Button _preview = UtilityWindowUi.Action("Prepare SELECT", "script");
    private readonly Button _run = UtilityWindowUi.Action("Run entire script", "run", primary: true);
    private readonly Button _openScript = UtilityWindowUi.Action("Open .sql", "folder");
    private readonly Button _saveScript = UtilityWindowUi.Action("Save .sql", "save");
    private readonly TreeView _tree = new() { Dock = DockStyle.Fill, HideSelection = false, ShowNodeToolTips = true };
    private readonly DataGridView _databases = UtilityWindowUi.Grid("Database", "State", "Recovery", "Read only", "Access", "Size MiB");
    private readonly DataGridView _files = UtilityWindowUi.Grid("Logical name", "Type", "Physical file path", "Size MiB");
    private readonly RichTextBox _editor = new() { Dock = DockStyle.Fill, Font = GwdUi.MonoReading, AcceptsTab = true, HideSelection = false, WordWrap = false, DetectUrls = false };
    private readonly TextBox _messages = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, WordWrap = false, ScrollBars = ScrollBars.Both, Font = GwdUi.MonoReading };
    private readonly TabControl _results = new() { Dock = DockStyle.Fill };
    private readonly Label _resultContext = new() { AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false,
        Text = "Query output will appear here after execution.", Padding = new Padding(4, 4, 4, 2) };
    private readonly TabControl _workspace = new() { Dock = DockStyle.Fill };
    private readonly Label _serverSummary = new() { Text = "Not connected", UseMnemonic = false, AutoSize = true, Padding = new Padding(8, 8, 0, 0) };
    private readonly Label _queryTarget = new() { UseMnemonic = false, AutoSize = true, Padding = new Padding(8, 8, 0, 0) };
    private readonly TabPage _queryPage;
    private SqlUtilityConnectionSpec? _session;
    private SqlUtilityInventory? _inventory;
    private string? _inspectedDatabase;
    private SqlUtilityDatabase? _catalogSelection;
    private bool _updatingSelection;
    private bool _navigatingCatalogGrid;
    private bool _projectDefaultsActive;
    private string? _initialProjectDatabase;
    private sealed record ObjectTarget(string Database, SqlUtilityObject Object);

    internal IndependentSqlUtilityForm(CommandRunner runner, Func<bool> canMutate, UtilityMutation mutate,
        SqlUtilityProjectDefaults? defaults = null)
        : base("SQL Server Utility", "Independent SQL session • Object Explorer • Database files • Query workspace", "database", canMutate)
    {
        _runner = runner; _sql = new SqlServerService(runner, new PrerequisiteService(runner)); _mutate = mutate;
        _auth.Items.AddRange(["Windows Authentication", "SQL Authentication"]); _auth.SelectedIndex = 0;
        var top = UtilityWindowUi.Stack(3);
        top.AutoSize = false;
        top.RowStyles.Add(new RowStyle(SizeType.Absolute, 48)); top.RowStyles.Add(new RowStyle(SizeType.Absolute, 48)); top.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        var connectionTools = UtilityWindowUi.Toolbar();
        connectionTools.Controls.AddRange([_serverSummary, _connectionSettings, _instanceCaption, _instance, _discover, _auth, _user, _password, _trust, _connect, CancelWork]);
        var databaseTools = UtilityWindowUi.Toolbar();
        databaseTools.Controls.AddRange([UtilityWindowUi.Caption("Active database"), _database, _inspect, _backup, _useProjectSettings]);
        top.Controls.Add(connectionTools, 0, 0); top.Controls.Add(databaseTools, 0, 1); top.Controls.Add(Mode, 0, 2);
        LayoutRoot.RowStyles[1].SizeType = SizeType.Absolute;
        LayoutRoot.RowStyles[1].Height = 124;
        LayoutRoot.Controls.Add(top, 0, 1);
        // Do not let a nested AutoSize/Dock.Fill panel claim the workspace's percent row.
        connectionTools.AutoSizeMode = databaseTools.AutoSizeMode = AutoSizeMode.GrowAndShrink;
        bool fittingHeader = false;
        void FitHeader()
        {
            if (fittingHeader || IsDisposed || LayoutRoot.ClientSize.Width <= 0) return;
            fittingHeader = true;
            try
            {
                var width = Math.Max(100, LayoutRoot.ClientSize.Width - LayoutRoot.Padding.Horizontal - top.Margin.Horizontal);
                var h0 = Math.Max(44, connectionTools.GetPreferredSize(new Size(width, 0)).Height);
                var h1 = Math.Max(44, databaseTools.GetPreferredSize(new Size(width, 0)).Height);
                var h2 = Math.Max(28, Mode.Font.Height + Mode.Padding.Vertical + 4);
                if (top.RowStyles[0].Height != h0) top.RowStyles[0].Height = h0;
                if (top.RowStyles[1].Height != h1) top.RowStyles[1].Height = h1;
                if (top.RowStyles[2].Height != h2) top.RowStyles[2].Height = h2;
                if (LayoutRoot.RowStyles[1].Height != h0 + h1 + h2) LayoutRoot.RowStyles[1].Height = h0 + h1 + h2;
            }
            finally { fittingHeader = false; }
        }
        LayoutRoot.SizeChanged += (_, _) => FitHeader();
        connectionTools.Layout += (_, _) => FitHeader();
        databaseTools.Layout += (_, _) => FitHeader();
        Shown += (_, _) => FitHeader();
        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical, Size = new Size(1100, 600), SplitterDistance = 270, Panel1MinSize = 180, Panel2MinSize = 320 };
        var explorer = UtilityWindowUi.Stack(2);
        explorer.RowStyles.Add(new RowStyle(SizeType.AutoSize)); explorer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var explorerBar = UtilityWindowUi.Toolbar(); explorerBar.Controls.Add(UtilityWindowUi.Caption("OBJECT EXPLORER")); explorerBar.Controls.Add(_preview);
        explorer.Controls.Add(explorerBar, 0, 0); explorer.Controls.Add(_tree, 0, 1);
        split.Panel1.Controls.Add(explorer);
        split.Panel2.Controls.Add(_workspace);
        var images = new ImageList { ImageSize = new Size(20, 20), ColorDepth = ColorDepth.Depth32Bit };
        foreach (var icon in new[] { "server", "database", "folder", "script" }) images.Images.Add(icon, UtilityWindowUi.Image(icon));
        _tree.ImageList = images; Disposed += (_, _) => images.Dispose();
        var databasePanel = UtilityWindowUi.Stack(2);
        databasePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        databasePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var management = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Dock = DockStyle.Fill, TabStop = true, AccessibleName = "Database commands" };
        var recovery = new ToolStripDropDownButton("Verify or restore backup");
        recovery.DropDownItems.AddRange([_verifyBackup, _restore, new ToolStripSeparator(), _restoreExisting]);
        var administration = new ToolStripDropDownButton("Manage databases");
        administration.DropDownItems.AddRange([_createDatabase, _attachDatabase, new ToolStripSeparator(), _moveDatabase, _detachDatabase, _dropDatabase]);
        management.Items.AddRange([recovery, administration]);
        databasePanel.Controls.Add(management, 0, 0);
        databasePanel.Controls.Add(_databases, 0, 1);
        UtilityWindowUi.Tab(_workspace, "Databases", databasePanel);
        var filePanel = UtilityWindowUi.Stack(2);
        filePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        filePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var fileTools = UtilityWindowUi.Toolbar();
        fileTools.Controls.Add(_browse);
        filePanel.Controls.Add(fileTools, 0, 0);
        filePanel.Controls.Add(_files, 0, 1);
        UtilityWindowUi.Tab(_workspace, "Physical files", filePanel);
        BuildInstanceAdministrationTab();
        BuildSecurityAdministrationTab();
        var query = UtilityWindowUi.Stack(4);
        query.RowStyles.Add(new RowStyle(SizeType.AutoSize)); query.RowStyles.Add(new RowStyle(SizeType.Percent, 47));
        query.RowStyles.Add(new RowStyle(SizeType.AutoSize)); query.RowStyles.Add(new RowStyle(SizeType.Percent, 53));
        var queryTools = UtilityWindowUi.Toolbar(); queryTools.Controls.AddRange([_run, _openScript, _saveScript, _queryTarget]);
        query.Controls.Add(queryTools, 0, 0); query.Controls.Add(_editor, 0, 1);
        query.Controls.Add(_resultContext, 0, 2); query.Controls.Add(_results, 0, 3);
        _queryPage = UtilityWindowUi.Tab(_workspace, "SQL editor", query);
        UtilityWindowUi.Tab(_results, "Messages", _messages);
        LayoutRoot.Controls.Add(split, 0, 2);
        _editor.Text = "-- Choose an instance and database explicitly.\r\nSELECT DB_NAME() AS CurrentDatabase, @@SERVERNAME AS ServerName;\r\n";
        _useProjectSettings.Click += (_, _) => ProjectSettingsRequested?.Invoke(this, EventArgs.Empty);
        _instance.TextChanged += (_, _) => ConnectionIdentityChanged(serverChanged: true);
        _user.TextChanged += (_, _) => ConnectionIdentityChanged();
        _password.TextChanged += (_, _) => ConnectionEdited();
        _auth.SelectedIndexChanged += (_, _) => ConnectionIdentityChanged();
        _trust.CheckedChanged += (_, _) => ConnectionEdited();
        _discover.Click += async (_, _) => await DiscoverAsync();
        _connect.Click += async (_, _) => await ConnectAsync();
        _connectionSettings.Click += (_, _) =>
        {
            _editingConnection = !_editingConnection;
            RefreshState();
            if (_editingConnection) _instance.Focus();
        };
        _database.SelectedIndexChanged += (_, _) => SelectDatabase(_database.SelectedItem as string);
        _inspect.Click += async (_, _) => await InspectAsync();
        _databases.MultiSelect = false;
        _databases.CellClick += (_, e) =>
        {
            if (e.RowIndex >= 0 && _databases.Rows[e.RowIndex].Tag is SqlUtilityDatabase db)
                SelectDatabase(db.Name);
        };
        // A focused grid may create a current cell on its own. Only navigation
        // input or a row click can make that row the operator's database.
        _databases.Enter += (_, _) =>
        {
            if (_catalogSelection is null && _databases.IsHandleCreated)
                _databases.BeginInvoke(new Action(() =>
                {
                    if (!ClosingOrDisposed && _catalogSelection is null) _databases.ClearSelection();
                }));
        };
        _databases.PreviewKeyDown += (_, e) =>
            _navigatingCatalogGrid = IsGridNavigationKey(e.KeyCode) && !(e.Control && e.KeyCode == Keys.Tab);
        _databases.CurrentCellChanged += (_, _) =>
        {
            if (_navigatingCatalogGrid) SelectCurrentCatalogRow();
        };
        _databases.KeyUp += (_, e) =>
        {
            var explicitNavigation = _navigatingCatalogGrid && IsGridNavigationKey(e.KeyCode);
            _navigatingCatalogGrid = false;
            if (explicitNavigation) SelectCurrentCatalogRow();
        };
        _databases.Leave += (_, _) => _navigatingCatalogGrid = false;
        _databases.Sorted += (_, _) => SelectDatabase(_catalogSelection?.Name, _tree.SelectedNode);
        _backup.Click += async (_, _) => await BackupSelectedAsync();
        _verifyBackup.Click += async (_, _) => await VerifyBackupFileAsync();
        _restore.Click += async (_, _) => await RestoreBackupAsync();
        WireLifecycleCommands();
        _tree.BeforeExpand += async (_, e) =>
        {
            if (e.Node is not { } node) return;
            if (node.Tag is SqlUtilityDatabase db && node.Nodes.Count == 1 && node.Nodes[0].Tag is null && node.Nodes[0].Text == "Expand to inspect")
            {
                e.Cancel = true;
                if (!Busy && db.Accessible) { SelectDatabase(db.Name); await InspectAsync(node, showPhysicalFiles: false); }
            }
        };
        _tree.AfterSelect += (_, e) => SelectDatabase(DatabaseForNode(e.Node)?.Name, e.Node);
        _databases.CellDoubleClick += async (_, e) =>
        {
            if (e.RowIndex >= 0 && _databases.Rows[e.RowIndex].Tag is SqlUtilityDatabase db && db.Accessible)
            { SelectDatabase(db.Name); await InspectAsync(); }
        };
        _files.SelectionChanged += (_, _) => RefreshState();
        _browse.Click += (_, _) => BrowseSelectedFile();
        _preview.Click += (_, _) => PrepareSelect();
        _run.Click += async (_, _) => await RunScriptAsync();
        _editor.SelectionChanged += (_, _) => UpdateRunButton();
        _editor.TextChanged += (_, _) => UpdateRunButton();
        _editor.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.F5 || (e.Control && e.KeyCode == Keys.Enter))
            { e.Handled = true; e.SuppressKeyPress = true; if (_run.Enabled) await RunScriptAsync(); }
        };
        _openScript.Click += async (_, _) => await OpenScriptAsync();
        _saveScript.Click += async (_, _) => await SaveScriptAsync();
        OfferProjectDefaults(defaults);
        RefreshState();
        GwdUi.StyleTree(this);
        Shown += async (_, _) =>
        {
            _readingInitialInventory = true;
            try
            {
                await DiscoverAsync();
                if (!ClosingOrDisposed) await ScanInstanceServicesAsync(reportStatus: false);
            }
            finally { _readingInitialInventory = false; }
        };
    }

    internal void OfferProjectDefaults(SqlUtilityProjectDefaults? defaults, bool requested = false)
    {
        // Initial registry/SCM scans do not open SQL and preserve the current input.
        if ((Busy && !_readingInitialInventory) || (!requested && (_keepConnection || _session is not null))) return;
        if (defaults is null && (requested || !_projectDefaultsActive))
        {
            if (requested) SetStatus("The selected project has no supported SQL Server connection.");
            return;
        }
        InvalidateConnection();
        _updatingSelection = true;
        try
        {
            _instance.Text = defaults?.Server ?? "";
            _auth.SelectedIndex = defaults?.Integrated == false ? 1 : 0;
            _user.Text = defaults?.User ?? "";
            _password.Text = defaults?.Password ?? "";
            _trust.Checked = defaults?.TrustCertificate ?? false;
        }
        finally { _updatingSelection = false; }
        _keepConnection = false;
        _projectDefaultsActive = defaults is not null;
        _projectConnectionTemplate = defaults?.ConnectionString;
        _initialProjectDatabase = defaults?.Database;
        _editingConnection = false;
        _queryTarget.Text = defaults is null ? "Target: none" : "Project database: " + defaults.Database + " (connect to verify)";
        Text = "GWD | SQL Server Utility" + (defaults is null ? "" : " — defaults: " + SecretRedactor.Redact(defaults.Project));
        SetStatus(defaults is null ? "Select an instance and authentication to connect." :
            $"Project settings: {defaults.Server} / {defaults.Database}. {ConnectionPrompt()}");
        RefreshState();
    }

    private string ConnectionPrompt() => string.IsNullOrWhiteSpace(_instance.Text) ? "Enter an instance to connect." :
        _auth.SelectedIndex != 0 && (string.IsNullOrWhiteSpace(_user.Text) || _password.TextLength == 0) ?
            "Enter the SQL login and password to connect." : "Select Connect to verify these settings.";

    // DataGridView automatically selects its first row when given focus. Only
    // an explicit catalog selection can become a target for an operation.
    private SqlUtilityDatabase? ActiveDatabase =>
        _session is not null && _catalogSelection is { Accessible: true } db && Equals(_database.SelectedItem, db.Name) ? db : null;
    protected override UtilityReadiness Readiness => _session is not null && _inventory is not null
        ? UtilityReadiness.SqlVerified : UtilityReadiness.SqlDisconnected;
    protected override void RefreshCommands()
    {
        var integrated = _auth.SelectedIndex == 0;
        var connected = _session is not null;
        var showSettings = !connected || _editingConnection;
        _connectionSettings.Visible = connected;
        _connectionSettings.Enabled = !Busy;
        _connectionSettings.Text = _connectionSettings.AccessibleName = _editingConnection ? "Hide connection settings" : "Connection settings";
        _connect.Text = _connect.AccessibleName = connected ? "Refresh" : "Connect";
        _instanceCaption.Visible = _instance.Visible = _auth.Visible = _discover.Visible = _trust.Visible = showSettings;
        _instance.Enabled = _auth.Enabled = _trust.Enabled = _discover.Enabled = _useProjectSettings.Enabled = !Busy;
        _connect.Enabled = !Busy && !string.IsNullOrWhiteSpace(_instance.Text) &&
            (integrated || (!string.IsNullOrWhiteSpace(_user.Text) && _password.TextLength > 0));
        _user.Visible = _password.Visible = showSettings && !integrated;
        _user.Enabled = _password.Enabled = !Busy && !integrated;
        _database.Enabled = _tree.Enabled = _databases.Enabled = !Busy && connected;
        _inspect.Enabled = !Busy && ActiveDatabase is not null;
        _browse.Enabled = !Busy && _inspectedDatabase is not null && _inspectedDatabase == ActiveDatabase?.Name &&
            _files.SelectedRows.Count == 1 && _inventory is not null && IsVerifiedLocal();
        _preview.Enabled = !Busy && SelectedQueryObject() is not null;
        UpdateRunButton();
        var selected = ActiveDatabase;
        _backup.Enabled = MayMutate && _session is not null && IsVerifiedLocal() && selected is { Id: > 4, State: "ONLINE", Accessible: true };
        _verifyBackup.Enabled = _restore.Enabled = MayMutate && _session is not null && IsVerifiedLocal();
        RefreshLifecycleCommands();
        RefreshInstanceCommands();
        RefreshSecurityCommands();
        _editor.ReadOnly = Busy; _openScript.Enabled = _saveScript.Enabled = !Busy;
    }

    private void ConnectionIdentityChanged(bool serverChanged = false)
    {
        if (_updatingSelection) return;
        _updatingSelection = true;
        try
        {
            // A password belongs to its server, login and authentication method.
            _password.Clear();
            if (serverChanged) _trust.Checked = false;
            _projectConnectionTemplate = null;
        }
        finally { _updatingSelection = false; }
        _projectDefaultsActive = false;
        _initialProjectDatabase = null;
        Text = "GWD | SQL Server Utility";
        ConnectionEdited();
    }

    private void ConnectionEdited()
    {
        if (_updatingSelection) return;
        _keepConnection = true;
        InvalidateConnection();
        SetStatus(ConnectionPrompt());
    }

    private void InvalidateConnection()
    {
        if (_updatingSelection) return;
        _session = null; _inventory = null; _inspectedDatabase = null;
        _catalogSelection = null;
        InvalidateSecurityInventory();
        _updatingSelection = true;
        try
        {
            _database.Items.Clear(); _tree.Nodes.Clear(); _databases.Rows.Clear(); _files.Rows.Clear();
        }
        finally { _updatingSelection = false; }
        _serverSummary.Text = "Not connected"; _queryTarget.Text = "Target: none";
        RefreshState();
    }

    private async Task DiscoverAsync()
    {
        await WorkAsync("Finding SQL instances", async ct =>
        {
            var list = await _sql.DetectInstancesAsync(ct);
            if (ClosingOrDisposed) return;
            var typed = _instance.Text;
            _updatingSelection = true;
            try
            {
                _instance.Items.Clear();
                _instance.Items.AddRange(list.Select(x => (object)x.ServerName).ToArray());
                _instance.Text = typed.Length > 0 ? typed : list.Count == 1 ? list[0].ServerName : "";
            }
            finally { _updatingSelection = false; }
            // A sole local discovery suggestion is not an operator edit. A
            // subsequently selected project may still prefill this idle window.
            SetStatus(_initialProjectDatabase is { } catalog
                ? $"Project settings: {_instance.Text} / {catalog}. {ConnectionPrompt()}"
                : $"{list.Count} local SQL instances detected. {ConnectionPrompt()}");
        });
    }

    private async Task ConnectAsync()
    {
        if (Busy) return;
        _keepConnection = true;
        var previousServer = _inventory?.Server;
        var previousDatabase = ActiveDatabase;
        var spec = new SqlUtilityConnectionSpec(_instance.Text, _auth.SelectedIndex == 0, _user.Text, _password.Text, _trust.Checked)
            { DeclaredConnection = _projectDefaultsActive ? _projectConnectionTemplate : null };
        InvalidateConnection();
        await WorkAsync(previousServer is null ? "Connecting to SQL" : "Refreshing SQL catalog", async ct =>
        {
            SetStatus("Connecting to the selected instance using only the selected authentication.", GwdUi.Feedback.Loading);
            SqlUtilityInventory inventory;
            try
            {
                inventory = await Task.Run(() => previousServer is null
                    ? SqlUtilityEngine.InventoryAsync(spec, ct)
                    : SqlUtilityEngine.InventoryVerifiedAsync(spec, previousServer, ct), ct);
            }
            catch (Microsoft.Data.SqlClient.SqlException ex)
            {
                var detail = $"SQL utility catalog on {spec.Server}: {SqlDatabaseAdvisoryProbe.DescribeFailure(ex)}";
                _runner.Report(detail);
                throw new InvalidOperationException(detail, ex);
            }
            ct.ThrowIfCancellationRequested(); if (ClosingOrDisposed) return;
            _editingConnection = false;
            PublishCatalog(spec, inventory, previousDatabase);
            if (previousServer is not null)
            {
                var lostTarget = previousDatabase is not null && ActiveDatabase is null;
                SetStatus(lostTarget ? "Catalog refreshed. The previous database is no longer available with the same identity. Select a database."
                    : "Catalog refreshed.", lostTarget ? GwdUi.Feedback.Warning : GwdUi.Feedback.Success);
                return;
            }
            _workspace.SelectedIndex = 0;
            // One-shot preference, only after the user's explicit Connect and
            // a fresh server inventory. Never substitute a different catalog.
            var preferred = _initialProjectDatabase;
            _initialProjectDatabase = null;
            if (preferred is not null)
            {
                var match = inventory.Databases.FirstOrDefault(db =>
                    string.Equals(db.Name, preferred, StringComparison.Ordinal) && db.Accessible && db.State == "ONLINE");
                if (match is not null)
                {
                    SelectDatabase(match.Name);
                    SetStatus("Connected; selected project database verified in the inventory.", GwdUi.Feedback.Success);
                }
                else SetStatus("Connected; project database is not verified accessible and ONLINE. Select a database explicitly.", GwdUi.Feedback.Warning);
            }
            else SetStatus($"{inventory.Databases.Length} visible databases. Choose one explicitly; system and inaccessible databases are listed, not inferred absent.", GwdUi.Feedback.Success);
        });
    }

    // Catalog refresh must never keep stale identities after arbitrary SQL.
    // Re-select only a previously explicit target with the same database ID
    // and creation time, not the first row or a newly recreated name.
    private void PublishCatalog(SqlUtilityConnectionSpec spec, SqlUtilityInventory inventory, SqlUtilityDatabase? previous)
    {
        _inspectedDatabase = null; _files.Rows.Clear();
        InvalidateSecurityInventory();
        _session = spec; _inventory = inventory;
        _serverSummary.Text = $"Connected: {inventory.Server.Name}  •  {_auth.Text}  •  {inventory.Server.Edition} {inventory.Server.Version}";
        var root = new TreeNode(inventory.Server.Name) { ImageKey = "server", SelectedImageKey = "server" };
        var databases = new TreeNode("Databases (" + inventory.Databases.Length + ")") { ImageKey = "folder", SelectedImageKey = "folder" };
        root.Nodes.Add(databases);
        _updatingSelection = true;
        try
        {
            _database.Items.Clear(); _databases.Rows.Clear(); _tree.Nodes.Clear();
            foreach (var db in inventory.Databases)
            {
                var row = _databases.Rows.Add(db.Name, db.State, db.Recovery, db.ReadOnly ? "Yes" : "No", db.Accessible ? "Yes" : "No", db.Megabytes.ToString("N1"));
                _databases.Rows[row].Tag = db;
                var node = new TreeNode(db.Name + (db.Accessible ? "" : " [" + db.State + "]"))
                { Tag = db, ImageKey = "database", SelectedImageKey = "database" };
                if (db.Accessible) { node.Nodes.Add(new TreeNode("Expand to inspect")); _database.Items.Add(db.Name); }
                databases.Nodes.Add(node);
            }
            _tree.Nodes.Add(root); root.Expand(); databases.Expand();
            _database.SelectedIndex = -1;
            _databases.CurrentCell = null;
            _databases.ClearSelection();
            _tree.SelectedNode = null;
            _catalogSelection = null;
        }
        finally { _updatingSelection = false; }
        _queryTarget.Text = "Target: none";
        if (previous is not null && inventory.Databases.Any(x => x.Name == previous.Name &&
            x.Id == previous.Id && x.Created == previous.Created && x.Accessible && x.State == "ONLINE"))
            SelectDatabase(previous.Name);
    }

    private static bool IsGridNavigationKey(Keys key) => key is Keys.Up or Keys.Down or Keys.Left or Keys.Right
        or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End or Keys.Tab or Keys.Enter or Keys.Space;

    private void SelectCurrentCatalogRow()
    {
        if (_databases.CurrentRow is { Tag: SqlUtilityDatabase db } row && (db != _catalogSelection || !row.Selected))
            SelectDatabase(db.Name);
    }

    private static SqlUtilityDatabase? DatabaseForNode(TreeNode? node)
    {
        for (; node is not null; node = node.Parent)
            if (node.Tag is SqlUtilityDatabase db) return db;
        return null;
    }

    private void SelectDatabase(string? name, TreeNode? treeSelection = null)
    {
        if (_updatingSelection) return;
        var selected = name is null ? null : _inventory?.Databases.FirstOrDefault(db => db.Name == name);
        if (_catalogSelection != selected)
        {
            _inspectedDatabase = null;
            _files.Rows.Clear();
            InvalidateSecurityInventory();
        }
        _catalogSelection = selected;
        _updatingSelection = true;
        try
        {
            _database.SelectedItem = selected is { Accessible: true } ? selected.Name : null;
            var row = selected is null ? null : _databases.Rows.Cast<DataGridViewRow>()
                .FirstOrDefault(item => item.Tag is SqlUtilityDatabase db && db.Name == selected.Name);
            if (row is null)
            {
                _databases.CurrentCell = null;
                _databases.ClearSelection();
            }
            else
            {
                if (_databases.CurrentRow != row)
                    _databases.CurrentCell = row.Cells[_databases.CurrentCell?.ColumnIndex ?? 0];
                if (!row.Selected) row.Selected = true;
            }
            if (treeSelection is null && selected is not null)
                treeSelection = DatabaseForNode(_tree.SelectedNode)?.Name == selected.Name
                    ? _tree.SelectedNode : FindDatabaseNode(selected.Name);
            if (_tree.SelectedNode != treeSelection) _tree.SelectedNode = treeSelection;
            _queryTarget.Text = selected switch
            {
                { Accessible: true } => "Target: " + selected.Name,
                not null => "Target: none (" + selected.Name + " is unavailable)",
                _ => "Target: none"
            };
        }
        finally { _updatingSelection = false; }
        RefreshState();
    }

    private TreeNode? FindDatabaseNode(string name)
        => _tree.Nodes.Cast<TreeNode>().SelectMany(x => x.Nodes.Cast<TreeNode>()).SelectMany(x => x.Nodes.Cast<TreeNode>())
            .FirstOrDefault(n => n.Tag is SqlUtilityDatabase db && db.Name == name);

    private async Task InspectAsync(TreeNode? selectedNode = null, bool showPhysicalFiles = true)
    {
        if (Busy || ActiveDatabase is not { } selected) return;
        var spec = _session!; var server = _inventory!.Server; var database = selected.Name;
        await WorkAsync("Inspecting database", async ct =>
        {
            SetStatus("Reading catalog, object tree and physical files for " + database + ".", GwdUi.Feedback.Loading);
            var details = await Task.Run(() => SqlUtilityEngine.DetailsAsync(spec, server, database, ct), ct);
            ct.ThrowIfCancellationRequested(); if (ClosingOrDisposed) return;
            _inspectedDatabase = database; _files.Rows.Clear();
            foreach (var file in details.Files)
            {
                var row = _files.Rows.Add(file.LogicalName, file.Kind, file.Path, file.Megabytes.ToString("N1"));
                _files.Rows[row].Tag = file;
            }
            var node = selectedNode ?? FindDatabaseNode(database);
            if (node is not null)
            {
                // Keep the database selected while replacing its object nodes.
                _tree.SelectedNode = node;
                node.Nodes.Clear();
                foreach (var kind in new[] { "Tables", "Views", "Stored procedures", "Functions", "Synonyms" })
                {
                    var group = new TreeNode(kind) { ImageKey = "folder", SelectedImageKey = "folder" };
                    foreach (var item in details.Objects.Where(x => x.Kind == kind))
                        group.Nodes.Add(new TreeNode(item.Schema + "." + item.Name)
                        { Tag = new ObjectTarget(database, item), ImageKey = "script", SelectedImageKey = "script" });
                    group.Text += " (" + group.Nodes.Count + ")"; node.Nodes.Add(group);
                }
                var users = new TreeNode("Users / roles (" + details.Principals.Length + ")") { ImageKey = "folder", SelectedImageKey = "folder" };
                foreach (var principal in details.Principals) users.Nodes.Add(principal);
                node.Nodes.Add(users); node.Expand();
            }
            if (showPhysicalFiles) _workspace.SelectedIndex = 1;
            SetStatus($"{details.Files.Length} files; {details.Objects.Length} objects; {details.Principals.Length} principals." +
                (details.Truncated ? " Metadata preview truncated." : ""), details.Truncated ? GwdUi.Feedback.Warning : GwdUi.Feedback.Success);
        });
    }

    private bool IsVerifiedLocal() => _inventory is not null &&
        string.Equals(_inventory.Server.Machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase) &&
        SqlServerService.LocalSaRecoveryInstance(_instance.Text) is not null;

    private void BrowseSelectedFile()
    {
        if (!_browse.Enabled || !IsVerifiedLocal() || _files.SelectedRows.Count != 1 || _files.SelectedRows[0].Tag is not SqlUtilityFile file) return;
        try
        {
            var path = Path.GetDirectoryName(file.Path);
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                throw new IOException("SQL physical folder is unavailable on this computer.");
            var volume = Path.GetPathRoot(path);
            if (volume is null || volume.Length != 3 || new DriveInfo(volume).DriveType != DriveType.Fixed || !Directory.Exists(path))
                throw new IOException("Only an existing local fixed-volume SQL folder can be opened here.");
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add(path); Process.Start(psi);
        }
        catch (Exception ex) { SetStatus(SecretRedactor.Redact(ex.Message), GwdUi.Feedback.Error); }
    }

    private ObjectTarget? SelectedQueryObject()
        => _tree.SelectedNode?.Tag is ObjectTarget target && ActiveDatabase?.Name == target.Database
            && target.Object.Kind is ("Tables" or "Views") ? target : null;

    private void PrepareSelect()
    {
        if (Busy || SelectedQueryObject() is not { } target) return;
        var obj = target.Object;
        var statement = "SELECT TOP (100) * FROM " + SqlUtilityEngine.QuoteIdentifier(obj.Schema) + "." + SqlUtilityEngine.QuoteIdentifier(obj.Name) + ";";
        if (_editor.TextLength > 0) _editor.AppendText(Environment.NewLine);
        var start = _editor.TextLength;
        _editor.AppendText(statement);
        _workspace.SelectedTab = _queryPage;
        _editor.Focus();
        _editor.Select(start, statement.Length);
        _editor.ScrollToCaret();
    }

    private void UpdateRunButton()
    {
        var caption = _editor.SelectionLength > 0 ? "Run selection" : "Run entire script";
        if (_run.Text != caption) _run.Text = _run.AccessibleName = caption;
        _run.Enabled = MayMutate && ActiveDatabase is not null && _editor.TextLength > 0;
    }

    private void ShowQueryOutput(string server, string initialDatabase, DateTime started, bool selectionOnly, SqlUtilityScriptResult result)
    {
        for (var i = _results.TabPages.Count - 1; i >= 1; i--)
        {
            var page = _results.TabPages[i];
            _results.TabPages.RemoveAt(i);
            page.Dispose();
        }
        _messages.Text = result.Messages;
        foreach (var table in result.Results)
        {
            var grid = UtilityWindowUi.Grid();
            grid.AutoGenerateColumns = true;
            grid.DataSource = table;
            UtilityWindowUi.Tab(_results, table.TableName, grid);
            GwdUi.StyleTree(grid);
        }
        _results.SelectedIndex = result.Completed && result.Results.Length > 0 ? 1 : 0;
        var outcome = result.Completed ? "Completed" : result.Cancelled ? "Cancelled" : "Failed";
        var scope = selectionOnly ? "Selection" : "Entire script";
        _resultContext.Text = $"Last query output  •  {outcome}  •  {scope}  •  Started (local): {started:yyyy-MM-dd HH:mm:ss}\r\nServer: {server}    Initial database: {initialDatabase}";
    }

    private async Task RunScriptAsync()
    {
        if (!MayMutate || ActiveDatabase is not { } selectedBefore) return;
        var spec = _session!; var server = _inventory!.Server; var database = selectedBefore.Name;
        var selectionOnly = _editor.SelectionLength > 0;
        var script = selectionOnly ? _editor.SelectedText : _editor.Text;
        string[] batches;
        try { batches = SqlUtilityScriptBatches.Parse(script); }
        catch (Exception ex) { SetStatus(ex.Message, GwdUi.Feedback.Warning); return; }
        var scope = selectionOnly ? "selected text" : "entire script";
        if (MessageBox.Show(this, $"Execute the {scope} ({batches.Length} SQL batches)?\r\nServer: {server.Name}\r\nInitial database: {database}\r\n\r\n" +
            "This is unrestricted T-SQL under the selected login. USE, three-part names and stored procedures can affect other databases. " +
            "Earlier statements may commit even if a later statement fails. The script will not be retried automatically.",
            "Confirm SQL execution", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        await WorkAsync("Executing SQL script", async ct =>
        {
            var started = DateTime.Now;
            SetStatus("Executing explicitly confirmed SQL script.", GwdUi.Feedback.Loading);
            _runner.Report($"SQL utility script requested; batches={batches.Length}; script text and results not logged.");
            SqlUtilityScriptResult? result = null;
            // Fail closed on every attempted arbitrary batch. SQL may have
            // committed catalog/principal changes even on cancellation/error.
            InvalidateConnection();
            _sqlServices.Rows.Clear();
            _serviceSummary.Text = "Service inventory is stale after SQL script. Scan services to refresh.";
            SqlUtilityInventory? refreshed = null;
            string? refreshWarning = null;
            await _mutate(async token =>
            {
                result = await Task.Run(() => SqlUtilityEngine.ExecuteAsync(spec, server, database, batches, token), token);
                if (token.IsCancellationRequested || ClosingOrDisposed) return;
                try
                {
                    refreshed = await Task.Run(() => SqlUtilityEngine.InventoryVerifiedAsync(spec, server, token), token);
                }
                catch (Exception ex) { refreshWarning = SecretRedactor.Redact(ex.Message); }
            }, ct, false);
            if (result is null || ClosingOrDisposed) return;
            ShowQueryOutput(server.Name, database, started, selectionOnly, result);
            if (refreshed is not null) PublishCatalog(spec, refreshed, selectedBefore);
            _runner.Report("SQL utility script outcome: " + (result.Completed ? "completed" : result.Cancelled ? "cancelled" : "failed") + "; inspect utility messages.");
            if (refreshed is null)
                SetStatus("SQL execution ended; catalog not verified. Reconnect before any further SQL operation." +
                    (refreshWarning is null ? "" : " " + refreshWarning), GwdUi.Feedback.Warning);
            else
                SetStatus(result.Completed ? (ActiveDatabase is not null
                    ? "SQL execution completed; fresh catalog verified." : "SQL execution completed; select a current database.")
                    : "SQL execution did not complete; refreshed catalog is available. Review Messages and committed effects.",
                    result.Completed ? GwdUi.Feedback.Success : GwdUi.Feedback.Warning);
        });
    }


    private IProgress<string> BackupProgress() => new Progress<string>(message =>
    {
        if (!ClosingOrDisposed) SetStatus(message, GwdUi.Feedback.Loading);
    });

    private async Task BackupSelectedAsync()
    {
        var spec = _session; var server = _inventory?.Server; var database = ActiveDatabase;
        if (!MayMutate || spec is null || server is null || !IsVerifiedLocal() || database is not { Id: > 4, State: "ONLINE" }) return;
        using var save = new SaveFileDialog
        {
            Title = "New SQL full backup artifact", Filter = "Verified ZIP (*.zip)|*.zip|Native SQL backup (*.bak)|*.bak",
            AddExtension = true, DefaultExt = "zip", OverwritePrompt = false,
            FileName = "SQL-Full-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
        };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        var path = save.FileName;
        if (MessageBox.Show(this, $"Instance: {server.Name}\r\nDatabase: {database.Name}\r\nOutput: {path}\r\n\r\n" +
            "Create one COPY_ONLY full backup with SQL checksums, verify it, and optionally package it as ZIP with SHA-256 manifest? " +
            "No existing output is overwritten. SQL Server must be able to access the selected local directory.",
            "Confirm SQL backup", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var progress = BackupProgress();
        await WorkAsync("Backing up database", async ct =>
        {
            SqlUtilityEngine.BackupReceipt? receipt = null;
            _runner.Report("[SQL UTILITY] Explicit full backup requested for " + server.Name + " / " + database.Name);
            await _mutate(async token =>
            {
                receipt = await Task.Run(() => SqlUtilityEngine.BackupAsync(spec, server, database, path, progress, token), token);
            }, ct, false);
            if (receipt is null || ClosingOrDisposed) return;
            _runner.Report("[SQL UTILITY] Verified backup: " + receipt.Path + "; SHA-256=" + receipt.Sha256);
            var detail = $"Verified artifact: {receipt.Path}\r\nDatabase: {receipt.Database}\r\nBackup set: {receipt.BackupSetId}\r\n" +
                $"Size: {receipt.Bytes / 1048576d:N1} MiB\r\nSHA-256: {receipt.Sha256}" +
                (receipt.CleanupWarning is null ? "" : "\r\n" + receipt.CleanupWarning);
            SetStatus(receipt.CleanupWarning is null ? "SQL backup verified." : "SQL backup verified; temporary cleanup needs attention.",
                receipt.CleanupWarning is null ? GwdUi.Feedback.Success : GwdUi.Feedback.Warning);
            MessageBox.Show(this, detail, "Verified SQL backup", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
    }

    private string? PickBackupFile()
    {
        using var picker = new OpenFileDialog { Filter = "SQL backup (*.bak;*.zip)|*.bak;*.zip", CheckFileExists = true, Multiselect = false };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : null;
    }

    private string? PickSqlDirectory(string purpose)
    {
        using var picker = new FolderBrowserDialog
        { Description = purpose + " — use an existing local folder accessible to SQL Server.", ShowNewFolderButton = false };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.SelectedPath : null;
    }

    private async Task VerifyBackupFileAsync()
    {
        var spec = _session; var server = _inventory?.Server;
        if (!MayMutate || spec is null || server is null || !IsVerifiedLocal()) return;
        var file = PickBackupFile();
        if (file is null) return;
        var directory = Path.GetExtension(file).Equals(".zip", StringComparison.OrdinalIgnoreCase)
            ? PickSqlDirectory("Temporary ZIP extraction directory") : Path.GetDirectoryName(file);
        if (directory is null) return;
        var progress = BackupProgress();
        await WorkAsync("Verifying SQL backup", async ct =>
        {
            SqlUtilityEngine.MediaVerification? result = null;
            await _mutate(async token =>
            {
                result = await Task.Run(() => SqlUtilityEngine.VerifyBackupAsync(spec, server, file, directory, progress, token), token);
            }, ct, false);
            if (result is null || ClosingOrDisposed) return;
            SetStatus(result.CleanupWarning is null ? "SQL RESTORE VERIFYONLY with CHECKSUM succeeded." :
                "Backup verified; temporary cleanup needs attention.", result.CleanupWarning is null ? GwdUi.Feedback.Success : GwdUi.Feedback.Warning);
            if (result.CleanupWarning is not null) _runner.Report("[SQL UTILITY] " + result.CleanupWarning);
            MessageBox.Show(this, $"Database: {result.Database}\r\nSource server: {result.SourceServer}\r\nBackup set: {result.BackupSetId}\r\n" +
                $"Finished: {result.Finished:yyyy-MM-dd HH:mm:ss}\r\nFiles: {result.FileCount}\r\nSHA-256: {result.Sha256}\r\n\r\n" +
                "Media verification succeeded. This does not prove a successful real restore or logical DBCC CHECKDB." +
                (result.CleanupWarning is null ? "" : "\r\n" + result.CleanupWarning),
                "Verified backup media", MessageBoxButtons.OK, MessageBoxIcon.Information);
        });
    }

    private string? AskNewDatabaseName()
    {
        using var dialog = new Form { Text = "Restore as new database", Width = 540, Height = 190,
            StartPosition = FormStartPosition.CenterParent, MinimizeBox = false, MaximizeBox = false };
        GwdUi.ConfigureForm(dialog);
        var box = new TextBox { Dock = DockStyle.Top, Text = "Restored_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") };
        var note = new Label { Dock = DockStyle.Top, Height = 50, Text = "New, unused database name. Existing databases and files will not be overwritten.", Padding = new Padding(6) };
        var bar = UtilityWindowUi.Toolbar(); bar.Dock = DockStyle.Bottom;
        var okay = UtilityWindowUi.Action("Continue", "run", primary: true); okay.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        bar.Controls.AddRange([okay, cancel]); dialog.Controls.Add(bar); dialog.Controls.Add(box); dialog.Controls.Add(note);
        dialog.AcceptButton = okay; dialog.CancelButton = cancel; GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK ? box.Text.Trim() : null;
    }

    private bool ConfirmRestorePreview(string server, SqlUtilityEngine.PreparedRestore plan)
    {
        using var dialog = new Form { Text = "Review SQL restore", Width = 900, Height = 660, StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(dialog);
        var text = new TextBox { ReadOnly = true, Multiline = true, WordWrap = false, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill,
            Text = "Target SQL instance: " + server + "\r\n\r\n" + plan.Description, Font = GwdUi.MonoReading };
        var bar = UtilityWindowUi.Toolbar(); bar.Dock = DockStyle.Bottom;
        var okay = UtilityWindowUi.Action("Restore new database", "refresh", danger: true); okay.DialogResult = DialogResult.OK;
        var cancel = UtilityWindowUi.Action("Cancel", "stop"); cancel.DialogResult = DialogResult.Cancel;
        bar.Controls.AddRange([okay, cancel]); dialog.Controls.Add(text); dialog.Controls.Add(bar);
        dialog.AcceptButton = cancel; dialog.CancelButton = cancel; GwdUi.StyleTree(dialog);
        return dialog.ShowDialog(this) == DialogResult.OK;
    }

    private async Task RestoreBackupAsync()
    {
        var spec = _session; var server = _inventory?.Server;
        if (!MayMutate || spec is null || server is null || !IsVerifiedLocal()) return;
        var file = PickBackupFile(); if (file is null) return;
        var database = AskNewDatabaseName(); if (database is null) return;
        var directory = PickSqlDirectory("Destination directory for new data/log files"); if (directory is null) return;
        var progress = BackupProgress();
        bool restored = false;
        string? cleanupWarning = null;
        var completed = await WorkAsync("Reviewing SQL restore", async ct =>
        {
            // Hold the common mutation gate and verified source-file handle
            // across the actual preview, explicit approval and native restore.
            await _mutate(async token =>
            {
                using var plan = await Task.Run(() => SqlUtilityEngine.PrepareRestoreAsync(spec, server, file, database, directory, progress, token), token);
                try
                {
                    if (ClosingOrDisposed || !ConfirmRestorePreview(server.Name, plan)) return;
                    SetWorkPhase("Restoring SQL database");
                    _runner.Report("[SQL UTILITY] Confirmed restore as new: " + server.Name + " / " + database);
                    await Task.Run(() => SqlUtilityEngine.RestoreNewAsync(spec, server, plan, progress, token), token);
                    restored = true;
                }
                finally
                {
                    plan.Dispose();
                    cleanupWarning = plan.Input.CleanupWarning;
                    if (cleanupWarning is not null) _runner.Report("[SQL UTILITY] " + cleanupWarning);
                }
            }, ct, false);
            if (restored)
            {
                _runner.Report("[SQL UTILITY] Restored new database and physical file inventory verified: " + database);
                SetStatus(cleanupWarning is null ? "Restore verified: database ONLINE and approved file paths match." :
                    "Restore verified; temporary cleanup needs attention.", cleanupWarning is null ? GwdUi.Feedback.Success : GwdUi.Feedback.Warning);
                if (!ClosingOrDisposed) MessageBox.Show(this, "Database restored and verified ONLINE:\r\n" + database +
                    (cleanupWarning is null ? "" : "\r\n" + cleanupWarning),
                    "SQL restore", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (!ClosingOrDisposed)
                SetStatus(cleanupWarning is null ? "Restore cancelled before native SQL restore." : cleanupWarning,
                    cleanupWarning is null ? GwdUi.Feedback.Info : GwdUi.Feedback.Warning);
        }, cancellable: false);
        if (completed && restored && !ClosingOrDisposed)
        {
            await ConnectAsync();
            SelectDatabase(database);
        }
        else if (!completed && !ClosingOrDisposed) InvalidateConnection();
    }

    private async Task OpenScriptAsync()
    {
        using var picker = new OpenFileDialog { Filter = "SQL script (*.sql)|*.sql|Text files (*.txt)|*.txt", CheckFileExists = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var path = picker.FileName;
        await WorkAsync("Opening SQL script", async ct =>
        {
            if (new FileInfo(path).Length > 4_000_000) throw new IOException("SQL script file exceeds the editor limit.");
            var text = await File.ReadAllTextAsync(path, ct);
            if (text.Length > SqlUtilityScriptBatches.MaximumCharacters) throw new IOException("SQL script exceeds the editor limit.");
            if (!ClosingOrDisposed) _editor.Text = text;
        });
    }

    private async Task SaveScriptAsync()
    {
        using var picker = new SaveFileDialog { Filter = "SQL script (*.sql)|*.sql", DefaultExt = "sql", AddExtension = true, OverwritePrompt = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var content = _editor.Text;
        await WorkAsync("Saving SQL script", async ct => { await File.WriteAllTextAsync(picker.FileName, content, ct); SetStatus("SQL script saved to the selected file."); });
    }
}
