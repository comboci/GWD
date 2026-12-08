using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed partial class IndependentSqlUtilityForm
{
    private readonly ContextMenuStrip _serverMenu = new() { AccessibleName = "SQL server commands" };
    private readonly ContextMenuStrip _databaseMenu = new() { AccessibleName = "Selected database commands" };

    private void BuildExplorerMenus()
    {
        ToolStripMenuItem ActionItem(string title, Func<Task> work)
        {
            var item = new ToolStripMenuItem(title);
            item.Click += async (_, _) => await LifecycleClickAsync(work);
            return item;
        }

        var serverRefresh = ActionItem("Refresh", ConnectAsync);
        _serverMenu.Items.AddRange([_createDatabase, _attachDatabase, _restore, _verifyBackup,
            new ToolStripSeparator(), serverRefresh]);
        _serverMenu.Opening += (_, e) => e.Cancel = Busy || _session is null;
        var newQuery = new ToolStripMenuItem("New Query");
        newQuery.Click += (_, _) => OpenNewQuery();
        var folder = ActionItem("Open Physical File Folder...", OpenDatabaseFileFolderAsync);
        var properties = ActionItem("Properties...", ShowDatabasePropertiesAsync);
        var refresh = ActionItem("Refresh", async () => await InspectAsync(showPhysicalFiles: false));
        var rename = ActionItem("Rename...", RenameDatabaseAsync);
        var log = new ToolStripMenuItem("Transaction Log");
        var usage = ActionItem("Log usage...", ShowTransactionLogAsync);
        var clear = ActionItem("Clear Log...", ClearTransactionLogAsync);
        var shrink = ActionItem("Shrink Log...", ShrinkTransactionLogAsync);
        var logBackup = ActionItem("Log Backup...", BackupTransactionLogAsync);
        log.DropDownItems.AddRange([usage, clear, shrink, logBackup]);
        _databaseMenu.Items.AddRange([newQuery, new ToolStripSeparator(), _backup, _restoreExisting,
            log, folder, _moveDatabase, new ToolStripSeparator(), _detachDatabase, rename, _dropDatabase,
            new ToolStripSeparator(), refresh, properties]);
        _databaseMenu.Opening += (_, e) =>
        {
            e.Cancel = Busy || _session is null || _catalogSelection is null;
            if (e.Cancel) return;
            var db = ActiveDatabase;
            newQuery.Enabled = refresh.Enabled = db is not null;
            folder.Enabled = db is not null && IsVerifiedLocal();
            properties.Enabled = true;
            usage.Enabled = db is { Id: > 4, State: "ONLINE" };
            clear.Enabled = shrink.Enabled = rename.Enabled = _detachDatabase.Enabled;
            logBackup.Enabled = clear.Enabled && db?.Recovery is ("FULL" or "BULK_LOGGED");
            log.Enabled = usage.Enabled;
        };

        _tree.MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Right)
                _tree.SelectedNode = _tree.GetNodeAt(e.Location);
        };
        _databases.ContextMenuStrip = _databaseMenu;
        _databases.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var hit = _databases.HitTest(e.X, e.Y);
            var target = hit.RowIndex >= 0 ? _databases.Rows[hit.RowIndex].Tag as SqlUtilityDatabase : null;
            SelectDatabase(target?.Name);
        };
        Disposed += (_, _) => { _serverMenu.Dispose(); _databaseMenu.Dispose(); };
    }

    private void OpenNewQuery()
    {
        if (Busy || ActiveDatabase is not { } db) return;
        if (_editor.TextLength > 0 && _editor.Text.ReplaceLineEndings("\n") != InitialQuery.ReplaceLineEndings("\n") && MessageBox.Show(this,
            $"Replace the current editor text with a blank query for {db.Name}?",
            "New Query", MessageBoxButtons.OKCancel, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.OK) return;
        _editor.Clear();
        _workspace.SelectedTab = _queryPage;
        _editor.Focus();
    }

    private async Task RenameDatabaseAsync()
    {
        var spec = _session;
        var server = _inventory?.Server;
        if (!MayMutate || !IsVerifiedLocal() || spec is null || server is null ||
            ActiveDatabase is not { Id: > 4, State: "ONLINE", ReadOnly: false } selected) return;
        var name = AskLifecycleName("Rename database", selected.Name);
        if (name is null || name == selected.Name) return;
        await RunLifecycleAsync("Rename database", name, async ct =>
        {
            var plan = await Task.Run(() => SqlUtilityEngine.PreviewLifecycleAsync(spec, server, selected, ct), ct);
            if (!ReviewLifecycle("Rename database", $"Instance: {server.Name}\r\nCurrent name: {selected.Name}\r\nNew name: {name}\r\n\r\nApplications using the old name must update their connection settings.", selected.Name)) return null;
            return await Task.Run(() => SqlUtilityEngine.RenameDatabaseAsync(spec, server, plan, name, ct), ct);
        });
    }
}
