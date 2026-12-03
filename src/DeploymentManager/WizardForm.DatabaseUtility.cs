using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    // Modern local SQL deployment is the first workflow migrated. Other
    // providers and classic deployment retain their established setup contract.
    private bool IndependentSqlWorkflow => UsesModernDotNet && !IsRemoteTarget && DatabaseContract.NeedsSql(_profile);

    private sealed record SqlAdvisoryKey(DeploymentProfile Owner, bool Prepared, string Folder, string Project, string Connection, string Fingerprint, string Mode, string Target);
    private SqlAdvisoryKey CurrentSqlAdvisoryKey()
    {
        var source = NavigationSourceKey();
        return new(_profile, source.Prepared, source.Folder, _profile.ApiProjectPath,
            _profile.ConnectionStringName, _sql.Connections.Fingerprint(_profile), _profile.DatabaseMode, _profile.TargetMode);
    }

    private SqlAdvisoryKey? _sqlAdvisoryKey;
    private SqlDatabaseAdvisoryResult? _sqlAdvisoryResult;
    private CancellationTokenSource? _sqlAdvisoryRequest;
    private Task<SqlDatabaseAdvisoryResult?>? _sqlAdvisoryTask;

    private void InvalidateSqlAdvisory()
    {
        _sqlAdvisoryRequest?.Cancel();
        _sqlAdvisoryRequest = null;
        _sqlAdvisoryTask = null;
        _sqlAdvisoryKey = null;
        _sqlAdvisoryResult = null;
        if (!IsDisposed && !Disposing && IndependentSqlWorkflow) RenderSqlAdvisoryHeader();
    }

    private static string SqlAdvisoryCaption(SqlDatabaseAdvisoryResult? result) => result?.State switch
    {
        SqlDatabaseAdvisoryState.Reachable => "Database reachable",
        SqlDatabaseAdvisoryState.Absent => "Database missing",
        SqlDatabaseAdvisoryState.ServerReachableDatabaseUnverified => "Server reachable; database unverified",
        SqlDatabaseAdvisoryState.ConnectionFailed => "Connection failed",
        SqlDatabaseAdvisoryState.NotConfigured => "Connection settings required",
        _ => "Not checked"
    };

    private static Color SqlAdvisoryColor(SqlDatabaseAdvisoryResult? result) => result?.State switch
    {
        SqlDatabaseAdvisoryState.Reachable => Color.ForestGreen,
        SqlDatabaseAdvisoryState.ConnectionFailed => Color.Firebrick,
        SqlDatabaseAdvisoryState.Absent or SqlDatabaseAdvisoryState.ServerReachableDatabaseUnverified or SqlDatabaseAdvisoryState.NotConfigured => Color.DarkOrange,
        _ => Color.DimGray
    };

    private void RenderSqlAdvisoryHeader()
    {
        var current = _sqlAdvisoryKey == CurrentSqlAdvisoryKey();
        var result = current ? _sqlAdvisoryResult : null;
        _sqlHealth.Text = "SQL: " + (current && _sqlAdvisoryRequest is not null ? "checking..." : SqlAdvisoryCaption(result));
        _sqlHealth.ForeColor = SqlAdvisoryColor(result);
        _healthTip.SetToolTip(_sqlHealth, (result?.Detail ?? "Independent, read-only database check.") +
            " Not a compile prerequisite. Use Utilities / SQL Database Utility.");
    }

    private Task<SqlDatabaseAdvisoryResult?> RequestSqlAdvisoryAsync(bool force = false)
    {
        if (!DatabaseContract.NeedsSql(_profile)) return Task.FromResult<SqlDatabaseAdvisoryResult?>(null);
        var key = CurrentSqlAdvisoryKey();
        if (!force && _sqlAdvisoryKey == key && _sqlAdvisoryTask is not null)
            return _sqlAdvisoryTask;
        InvalidateSqlAdvisory();
        var request = new CancellationTokenSource();
        _sqlAdvisoryKey = key;
        _sqlAdvisoryRequest = request;
        var snapshot = _profile.SnapshotForHealth();
        if (IndependentSqlWorkflow) RenderSqlAdvisoryHeader();
        _sqlAdvisoryTask = RunAsync();
        return _sqlAdvisoryTask;

        async Task<SqlDatabaseAdvisoryResult?> RunAsync()
        {
            try
            {
                var result = await Task.Run(() => SqlDatabaseAdvisoryProbe.CheckAsync(snapshot, request.Token), request.Token);
                if (request.IsCancellationRequested || IsDisposed || Disposing ||
                    !ReferenceEquals(_sqlAdvisoryRequest, request) || key != CurrentSqlAdvisoryKey()) return null;
                _sqlAdvisoryResult = result;
                _sqlAdvisoryRequest = null;
                if (IndependentSqlWorkflow) RenderSqlAdvisoryHeader();
                AppendLog("[SQL UTILITY] " + SqlAdvisoryCaption(result) + "; advisory only.");
                return result;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception ex)
            {
                InternalDiagnostics.Record(ex, "SQL utility advisory status");
                return null;
            }
            finally
            {
                if (ReferenceEquals(_sqlAdvisoryRequest, request)) _sqlAdvisoryRequest = null;
                request.Dispose();
            }
        }
    }

    private void OpenSqlDatabaseUtility()
    {
        if (!CanNavigateInteractively() || !EnsureNavigationSourceReadiness()) return;
        CancelBackgroundVerification();
        _pageActionRunning = true;
        var owner = _profile;
        using var form = new Form { Text = "SQL Database Utility", StartPosition = FormStartPosition.CenterParent, Width = 690, Height = 410 };
        GwdUi.ConfigureForm(form);
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(16) };
        var detail = new Label { AutoSize = true, MaximumSize = new Size(620, 0) };
        var status = new Label { AutoSize = true, MaximumSize = new Size(620, 0), Text = "Not checked" };
        var edit = new Button { Text = "Connection settings...", AutoSize = true };
        var test = new Button { Text = "Test selected database", AutoSize = true };
        var create = new Button { Text = "Create missing database...", AutoSize = true };
        var move = new Button { Text = "Move existing database files...", AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };
        bool busy = false;
        void Render()
        {
            detail.Text = DatabaseContract.NeedsSql(owner)
                ? "Server: " + owner.SqlInstance + "\r\nDatabase: " + owner.DatabaseName + "\r\nConnection key: " + owner.ConnectionStringName
                : "Database selection: " + owner.DatabaseMode;
            test.Enabled = create.Enabled = move.Enabled = !busy && DatabaseContract.NeedsSql(owner);
            edit.Enabled = close.Enabled = !busy;
        }
        async Task RunUtilityAsync(Func<Task> work)
        {
            if (busy) return;
            busy = true;
            Render();
            try { await work(); }
            catch (Exception ex) { if (!form.IsDisposed) MessageBox.Show(form, SecretRedactor.Redact(ex.Message), "SQL Database Utility", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { busy = false; if (!form.IsDisposed) Render(); }
        }
        async Task CheckAsync(bool force)
        {
            status.Text = "Checking selected database...";
            status.ForeColor = Color.DimGray;
            var result = await RequestSqlAdvisoryAsync(force);
            if (form.IsDisposed || result is null) return;
            status.Text = SqlAdvisoryCaption(result) + "\r\n" + result.Detail;
            status.ForeColor = SqlAdvisoryColor(result);
        }
        edit.Click += async (_, _) => await RunUtilityAsync(async () =>
        {
            if (!EditDatabaseConfiguration(owner, form)) return;
            _sql.Connections.Invalidate(owner, "Database utility connection changed");
            InvalidateSqlAdvisory();
            InvalidateEnvironmentEvidence();
            Render();
            if (DatabaseContract.NeedsSql(owner)) await CheckAsync(true);
            else { status.Text = "SQL Server not selected."; status.ForeColor = Color.DimGray; }
        });
        test.Click += async (_, _) => await RunUtilityAsync(() => CheckAsync(true));
        create.Click += async (_, _) => await RunUtilityAsync(async () =>
        {
            var selected = owner.SnapshotForHealth();
            DatabaseContract.RequireSelection(selected);
            var choice = MessageBox.Show(form, "Use SQL Server default database storage?\r\nYes: default. No: select a dedicated directory. Cancel: no action.",
                "Choose database storage", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (choice == DialogResult.Cancel) return;
            var directory = "";
            if (choice == DialogResult.No)
            {
                using var picker = new FolderBrowserDialog { Description = "Select existing dedicated database directory", ShowNewFolderButton = false };
                if (picker.ShowDialog(form) != DialogResult.OK) return;
                directory = picker.SelectedPath;
            }
            SqlServerService.ConfirmCreationSelection(selected, choice == DialogResult.Yes ? "SQL Server default" : "Custom directory", directory);
            if (MessageBox.Show(form, $"Create an empty database '{selected.DatabaseName}' on '{selected.SqlInstance}'?\r\nStorage: {selected.DatabaseCreationPolicy} {directory}\r\nExisting database files, application schema and IIS permissions will not be changed.",
                "Confirm explicit SQL creation", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            await Task.Run(() => _sql.CreateDatabaseFromUtilityAsync(selected));
            await CheckAsync(true);
        });
        move.Click += (_, _) =>
        {
            if (busy) return;
            using var relocation = new DatabaseRelocationForm(owner, _sql);
            relocation.ShowDialog(form);
            InvalidateSqlAdvisory();
            _ = RunUtilityAsync(() => CheckAsync(true));
        };
        form.FormClosing += (_, e) => { if (busy) e.Cancel = true; };
        panel.Controls.Add(new Label { Text = "Independent database tools. Compilation never waits for a database connection.", AutoSize = true, MaximumSize = new Size(620, 0) });
        panel.Controls.AddRange([detail, status, edit, test, create, move, close]);
        form.Controls.Add(panel);
        Render();
        form.Shown += async (_, _) => { if (DatabaseContract.NeedsSql(owner)) await RunUtilityAsync(() => CheckAsync(false)); };
        try { form.ShowDialog(this); }
        finally
        {
            _pageActionRunning = false;
            if (!IsDisposed && !Disposing) { if (_pageIndex == 0) RebuildCurrentPage(); else UpdateNavigationState(); }
        }
    }

    private void OpenAdvancedDatabaseStage()
    {
        if (_profile.BuildMode == "Fast Local Test" || !CanNavigateInteractively() || !EnsureNavigationSourceReadiness()) return;
        _databaseStageRequested = true;
        ShowPage(5);
    }
}
