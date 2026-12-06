using System.Data;
using System.Diagnostics;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed class IndependentSqlUtilityForm : UtilityWorkspaceForm
{
    private readonly CommandRunner _runner;
    private readonly SqlServerService _sql;
    private readonly UtilityMutation _mutate;
    private readonly ComboBox _instance = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDown, Margin = new Padding(4, 8, 4, 4) };
    private readonly ComboBox _auth = new() { Width = 155, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(4, 8, 4, 4) };
    private readonly TextBox _user = new() { Width = 100, PlaceholderText = "Login", Margin = new Padding(4, 8, 4, 4) };
    private readonly TextBox _password = new() { Width = 135, UseSystemPasswordChar = true, PlaceholderText = "Password", Margin = new Padding(4, 8, 4, 4) };
    private readonly CheckBox _trust = new() { Text = "Trust server certificate", AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
    private readonly Button _discover = UtilityWindowUi.Action("Discover", "search");
    private readonly Button _connect = UtilityWindowUi.Action("Connect / Refresh", "refresh", primary: true);
    private readonly ComboBox _database = new() { Width = 220, DropDownStyle = ComboBoxStyle.DropDownList, Margin = new Padding(4, 8, 4, 4) };
    private readonly Button _inspect = UtilityWindowUi.Action("Inspect database", "database");
    private readonly Button _browse = UtilityWindowUi.Action("Open file folder", "folder");
    private readonly Button _preview = UtilityWindowUi.Action("Prepare SELECT", "script");
    private readonly Button _run = UtilityWindowUi.Action("Run script / selection", "run", primary: true);
    private readonly Button _openScript = UtilityWindowUi.Action("Open .sql", "folder");
    private readonly Button _saveScript = UtilityWindowUi.Action("Save .sql", "save");
    private readonly TreeView _tree = new() { Dock = DockStyle.Fill, HideSelection = false, ShowNodeToolTips = true };
    private readonly DataGridView _databases = UtilityWindowUi.Grid("Database", "State", "Recovery", "Read only", "Access", "Size MiB");
    private readonly DataGridView _files = UtilityWindowUi.Grid("Logical name", "Type", "Physical file path", "Size MiB");
    private readonly RichTextBox _editor = new() { Dock = DockStyle.Fill, Font = GwdUi.MonoReading, AcceptsTab = true, WordWrap = false, DetectUrls = false };
    private readonly TextBox _messages = new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, WordWrap = false, ScrollBars = ScrollBars.Both, Font = GwdUi.MonoReading };
    private readonly TabControl _results = new() { Dock = DockStyle.Fill };
    private readonly TabControl _workspace = new() { Dock = DockStyle.Fill };
    private readonly Label _serverSummary = new() { AutoSize = true, Padding = new Padding(8, 8, 0, 0) };
    private readonly Label _queryTarget = new() { AutoSize = true, Padding = new Padding(8, 8, 0, 0) };
    private readonly TabPage _queryPage;
    private SqlUtilityConnectionSpec? _session;
    private SqlUtilityInventory? _inventory;
    private string? _inspectedDatabase;
    private bool _updatingSelection;
    private sealed record ObjectTarget(string Database, SqlUtilityObject Object);

    internal IndependentSqlUtilityForm(CommandRunner runner, Func<bool> canMutate, UtilityMutation mutate)
        : base("SQL Server Utility", "Independent SQL session • Object Explorer • Database files • Query workspace", "database", canMutate)
    {
        _runner = runner; _sql = new SqlServerService(runner, new PrerequisiteService(runner)); _mutate = mutate;
        _auth.Items.AddRange(["Windows Authentication", "SQL Authentication"]); _auth.SelectedIndex = 0;
        var top = UtilityWindowUi.Stack(3); top.AutoSize = true;
        top.RowStyles.Add(new RowStyle(SizeType.AutoSize)); top.RowStyles.Add(new RowStyle(SizeType.AutoSize)); top.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        var connectionTools = UtilityWindowUi.Toolbar();
        connectionTools.Controls.AddRange([UtilityWindowUi.Caption("Instance"), _instance, _discover, _auth, _user, _password, _trust, _connect, CancelWork]);
        var databaseTools = UtilityWindowUi.Toolbar();
        databaseTools.Controls.AddRange([UtilityWindowUi.Caption("Database"), _database, _inspect, _browse, _serverSummary]);
        top.Controls.Add(connectionTools, 0, 0); top.Controls.Add(databaseTools, 0, 1); top.Controls.Add(Mode, 0, 2);
        LayoutRoot.Controls.Add(top, 0, 1);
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
        UtilityWindowUi.Tab(_workspace, "Databases", _databases);
        UtilityWindowUi.Tab(_workspace, "Physical files", _files);
        var query = UtilityWindowUi.Stack(3);
        query.RowStyles.Add(new RowStyle(SizeType.AutoSize)); query.RowStyles.Add(new RowStyle(SizeType.Percent, 47)); query.RowStyles.Add(new RowStyle(SizeType.Percent, 53));
        var queryTools = UtilityWindowUi.Toolbar(); queryTools.Controls.AddRange([_run, _openScript, _saveScript, _queryTarget]);
        query.Controls.Add(queryTools, 0, 0); query.Controls.Add(_editor, 0, 1); query.Controls.Add(_results, 0, 2);
        _queryPage = UtilityWindowUi.Tab(_workspace, "SQL editor", query);
        UtilityWindowUi.Tab(_results, "Messages", _messages);
        LayoutRoot.Controls.Add(split, 0, 2);
        _editor.Text = "-- Choose an instance and database explicitly.\r\nSELECT DB_NAME() AS CurrentDatabase, @@SERVERNAME AS ServerName;\r\n";
        foreach (var control in new Control[] { _instance, _user, _password }) control.TextChanged += (_, _) => InvalidateConnection();
        _auth.SelectedIndexChanged += (_, _) => { InvalidateConnection(); RefreshState(); };
        _trust.CheckedChanged += (_, _) => InvalidateConnection();
        _discover.Click += async (_, _) => await DiscoverAsync();
        _connect.Click += async (_, _) => await ConnectAsync();
        _database.SelectedIndexChanged += (_, _) =>
        {
            if (_updatingSelection) return;
            _inspectedDatabase = null; _files.Rows.Clear(); _queryTarget.Text = "Target: " + (_database.SelectedItem as string ?? "none");
            RefreshState();
        };
        _inspect.Click += async (_, _) => await InspectAsync();
        _tree.BeforeExpand += async (_, e) =>
        {
            if (e.Node.Tag is SqlUtilityDatabase db && e.Node.Nodes.Count == 1 && e.Node.Nodes[0].Tag is null && e.Node.Nodes[0].Text == "Expand to inspect")
            {
                e.Cancel = true;
                if (!Busy && db.Accessible) { SelectDatabase(db.Name); await InspectAsync(e.Node); }
            }
        };
        _tree.AfterSelect += (_, e) =>
        {
            if (e.Node.Tag is SqlUtilityDatabase db && db.Accessible) SelectDatabase(db.Name);
            else if (e.Node.Tag is ObjectTarget target) SelectDatabase(target.Database);
            RefreshState();
        };
        _databases.CellDoubleClick += async (_, e) =>
        {
            if (e.RowIndex >= 0 && _databases.Rows[e.RowIndex].Tag is SqlUtilityDatabase db && db.Accessible)
            { SelectDatabase(db.Name); await InspectAsync(); }
        };
        _files.SelectionChanged += (_, _) => RefreshState();
        _browse.Click += (_, _) => BrowseSelectedFile();
        _preview.Click += (_, _) => PrepareSelect();
        _run.Click += async (_, _) => await RunScriptAsync();
        _editor.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.F5 || (e.Control && e.KeyCode == Keys.Enter))
            { e.Handled = true; e.SuppressKeyPress = true; if (_run.Enabled) await RunScriptAsync(); }
        };
        _openScript.Click += async (_, _) => await OpenScriptAsync();
        _saveScript.Click += async (_, _) => await SaveScriptAsync();
        GwdUi.StyleTree(this);
        Shown += async (_, _) => await DiscoverAsync();
    }

    private bool HasTarget => _session is not null && _inventory is not null && _database.SelectedItem is string;
    protected override void RefreshCommands()
    {
        var integrated = _auth.SelectedIndex == 0;
        _instance.Enabled = _auth.Enabled = _trust.Enabled = _discover.Enabled = _connect.Enabled = !Busy;
        _user.Enabled = _password.Enabled = !Busy && !integrated;
        _database.Enabled = _tree.Enabled = _databases.Enabled = !Busy;
        _inspect.Enabled = !Busy && HasTarget;
        _browse.Enabled = !Busy && _inspectedDatabase == _database.SelectedItem as string &&
            _files.SelectedRows.Count == 1 && _inventory is not null && IsVerifiedLocal();
        _preview.Enabled = !Busy && _tree.SelectedNode?.Tag is ObjectTarget objectTarget && objectTarget.Object.Kind is ("Tables" or "Views");
        _run.Enabled = MayMutate && HasTarget;
        _editor.ReadOnly = Busy; _openScript.Enabled = _saveScript.Enabled = !Busy;
    }

    private void InvalidateConnection()
    {
        if (_updatingSelection) return;
        _session = null; _inventory = null; _inspectedDatabase = null;
        _database.Items.Clear(); _tree.Nodes.Clear(); _databases.Rows.Clear(); _files.Rows.Clear();
        _serverSummary.Text = "Not connected"; _queryTarget.Text = "Target: none";
        RefreshState();
    }

    private async Task DiscoverAsync()
    {
        await WorkAsync(async ct =>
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
            if (!string.Equals(typed, _instance.Text, StringComparison.Ordinal)) InvalidateConnection();
            SetStatus($"{list.Count} local SQL instances detected. Select or type an instance, then Connect.");
        });
    }

    private async Task ConnectAsync()
    {
        if (Busy) return;
        var spec = new SqlUtilityConnectionSpec(_instance.Text, _auth.SelectedIndex == 0, _user.Text, _password.Text, _trust.Checked);
        InvalidateConnection();
        await WorkAsync(async ct =>
        {
            SetStatus("Connecting to the selected instance using only the selected authentication.", GwdUi.Feedback.Loading);
            var inventory = await Task.Run(() => SqlUtilityEngine.InventoryAsync(spec, ct), ct);
            ct.ThrowIfCancellationRequested(); if (ClosingOrDisposed) return;
            _session = spec; _inventory = inventory;
            _serverSummary.Text = inventory.Server.Name + " | " + inventory.Server.Version + " | " + inventory.Server.Edition;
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
            }
            finally { _updatingSelection = false; }
            _workspace.SelectedIndex = 0;
            SetStatus($"{inventory.Databases.Length} visible databases. Choose one explicitly; system and inaccessible databases are listed, not inferred absent.", GwdUi.Feedback.Success);
        });
    }

    private void SelectDatabase(string name)
    {
        if (_database.Items.Contains(name) && !Equals(_database.SelectedItem, name)) _database.SelectedItem = name;
    }

    private TreeNode? FindDatabaseNode(string name)
        => _tree.Nodes.Cast<TreeNode>().SelectMany(x => x.Nodes.Cast<TreeNode>()).SelectMany(x => x.Nodes.Cast<TreeNode>())
            .FirstOrDefault(n => n.Tag is SqlUtilityDatabase db && db.Name == name);

    private async Task InspectAsync(TreeNode? selectedNode = null)
    {
        if (!HasTarget || Busy) return;
        var spec = _session!; var server = _inventory!.Server; var database = (string)_database.SelectedItem!;
        await WorkAsync(async ct =>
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
            _workspace.SelectedIndex = 1;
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

    private void PrepareSelect()
    {
        if (_tree.SelectedNode?.Tag is not ObjectTarget target || target.Object.Kind is not ("Tables" or "Views")) return;
        SelectDatabase(target.Database);
        var obj = target.Object;
        _editor.AppendText("\r\nSELECT TOP (100) * FROM " + SqlUtilityEngine.QuoteIdentifier(obj.Schema) + "." + SqlUtilityEngine.QuoteIdentifier(obj.Name) + ";\r\n");
        _workspace.SelectedTab = _queryPage;
    }

    private async Task RunScriptAsync()
    {
        if (!MayMutate || !HasTarget) return;
        var spec = _session!; var server = _inventory!.Server; var database = (string)_database.SelectedItem!;
        var script = _editor.SelectionLength > 0 ? _editor.SelectedText : _editor.Text;
        string[] batches;
        try { batches = SqlUtilityScriptBatches.Parse(script); }
        catch (Exception ex) { SetStatus(ex.Message, GwdUi.Feedback.Warning); return; }
        if (MessageBox.Show(this, $"Execute {batches.Length} SQL batch(es)?\r\nServer: {server.Name}\r\nInitial database: {database}\r\n\r\n" +
            "This is unrestricted T-SQL under the selected login. USE, three-part names and stored procedures can affect other databases. " +
            "Earlier statements may commit even if a later statement fails. The script will not be retried automatically.",
            "Confirm SQL execution", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        await WorkAsync(async ct =>
        {
            SetStatus("Executing explicitly confirmed SQL script.", GwdUi.Feedback.Loading);
            _runner.Report($"SQL utility script requested; batches={batches.Length}; script text and results not logged.");
            SqlUtilityScriptResult? result = null;
            await _mutate(async token => { result = await Task.Run(() => SqlUtilityEngine.ExecuteAsync(spec, server, database, batches, token), token); }, ct, false);
            if (result is null || ClosingOrDisposed) return;
            for (var i = _results.TabPages.Count - 1; i >= 1; i--) { var page = _results.TabPages[i]; _results.TabPages.RemoveAt(i); page.Dispose(); }
            _messages.Text = result.Messages;
            foreach (var table in result.Results)
            {
                var grid = UtilityWindowUi.Grid(); grid.AutoGenerateColumns = true; grid.DataSource = table;
                UtilityWindowUi.Tab(_results, table.TableName, grid); GwdUi.StyleTree(grid);
            }
            _results.SelectedIndex = result.Completed && result.Results.Length > 0 ? 1 : 0;
            _runner.Report("SQL utility script outcome: " + (result.Completed ? "completed" : result.Cancelled ? "cancelled" : "failed") + "; inspect utility messages.");
            _files.Rows.Clear(); _inspectedDatabase = null;
            foreach (var dbNode in _tree.Nodes.Cast<TreeNode>().SelectMany(x => x.Nodes.Cast<TreeNode>()).SelectMany(x => x.Nodes.Cast<TreeNode>()))
                if (dbNode.Tag is SqlUtilityDatabase db && db.Accessible)
                { dbNode.Collapse(); dbNode.Nodes.Clear(); dbNode.Nodes.Add(new TreeNode("Expand to inspect")); }
            SetStatus(result.Completed ? "SQL execution completed. Refresh database inventory after any changes." : "SQL execution did not complete; review Messages and committed effects.",
                result.Completed ? GwdUi.Feedback.Success : GwdUi.Feedback.Warning);
        });
    }

    private async Task OpenScriptAsync()
    {
        using var picker = new OpenFileDialog { Filter = "SQL script (*.sql)|*.sql|Text files (*.txt)|*.txt", CheckFileExists = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        var path = picker.FileName;
        await WorkAsync(async ct =>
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
        await WorkAsync(async ct => { await File.WriteAllTextAsync(picker.FileName, content, ct); SetStatus("SQL script saved to the selected file."); });
    }
}
