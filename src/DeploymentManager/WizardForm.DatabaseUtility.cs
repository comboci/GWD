using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    // Modern local SQL deployment is the first workflow migrated. Other
    // providers and classic deployment retain their established setup contract.
    private bool IndependentSqlWorkflow => UsesModernDotNet && !IsRemoteTarget && DatabaseContract.NeedsSql(_profile);

    // Restore the normal database stage for Full only; other modes keep the independent utility.
    private bool FullDeploySqlStage => IndependentSqlWorkflow && _profile.BuildMode == "Full IIS Deploy";
    private long _sqlAdvisoryCheckedAt;
    private bool FullDeploySqlReady => FullDeploySqlStage && _sqlAdvisoryKey == CurrentSqlAdvisoryKey() &&
        _sqlAdvisoryResult?.State == SqlDatabaseAdvisoryState.Reachable && _sqlAdvisoryExact is not null &&
        Environment.TickCount64 - _sqlAdvisoryCheckedAt < 120000;

    private sealed record SqlAdvisoryKey(DeploymentProfile Owner, bool Prepared, string Folder, string Project, string Connection, string Fingerprint, string Mode, string Target, string BuildMode);
    private SqlAdvisoryKey CurrentSqlAdvisoryKey()
    {
        var source = NavigationSourceKey();
        return new(_profile, source.Prepared, source.Folder, _profile.ApiProjectPath,
            _profile.ConnectionStringName, _sql.Connections.Fingerprint(_profile), _profile.DatabaseMode, _profile.TargetMode, _profile.BuildMode);
    }

    private SqlAdvisoryKey? _sqlAdvisoryKey;
    private SqlDatabaseAdvisoryResult? _sqlAdvisoryResult;
    // Session-only exact application connection bound to the successful advisory.
    private string? _sqlAdvisoryExact;
    private CancellationTokenSource? _sqlAdvisoryRequest;
    private Task<SqlDatabaseAdvisoryResult?>? _sqlAdvisoryTask;

    private void InvalidateSqlAdvisory()
    {
        _sqlAdvisoryRequest?.Cancel();
        _sqlAdvisoryRequest = null;
        _sqlAdvisoryTask = null;
        _sqlAdvisoryKey = null;
        _sqlAdvisoryResult = null;
        _sqlAdvisoryExact = null;
        _sqlAdvisoryCheckedAt = 0;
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
        // An optional test belongs to the project settings, even if it fails.
        // Compile and file-copy modes have no SQL prerequisite.
        if (DirectCompileOnly || SimpleIisCopyMode)
        {
            _sqlHealth.Text = "SQL: not required";
            _sqlHealth.ForeColor = Color.DimGray;
            _healthTip.SetToolTip(_sqlHealth, "See Project database settings for the optional connection test.");
            return;
        }
        var current = _sqlAdvisoryKey == CurrentSqlAdvisoryKey();
        var result = current ? _sqlAdvisoryResult : null;
        _sqlHealth.Text = "SQL: " + (current && _sqlAdvisoryRequest is not null ? "checking..." : SqlAdvisoryCaption(result));
        _sqlHealth.ForeColor = SqlAdvisoryColor(result);
        _healthTip.SetToolTip(_sqlHealth, (result?.Detail ?? "Independent, read-only database check.") +
            (FullDeploySqlStage ? " Full IIS Deploy requires verified SQL before Build. Use the Database / Connection Settings stage." :
            " Not a compile prerequisite. Use Utilities / SQL Database Utility."));
    }

    private Task<SqlDatabaseAdvisoryResult?> RequestSqlAdvisoryAsync(bool force = false)
    {
        if (_projectResetting || _ownedResourcesReleased || !DatabaseContract.NeedsSql(_profile)) return Task.FromResult<SqlDatabaseAdvisoryResult?>(null);
        var key = CurrentSqlAdvisoryKey();
        var age = Environment.TickCount64 - _sqlAdvisoryCheckedAt;
        var reuseLast = _sqlAdvisoryResult?.State == SqlDatabaseAdvisoryState.Reachable
            ? age < 120000
            : DirectCompileOnly && _sqlAdvisoryResult is not null && age < 30000;
        // A second Test/Next must join an in-flight check of the same selection.
        if (_sqlAdvisoryKey == key && _sqlAdvisoryTask is not null &&
            (_sqlAdvisoryRequest is not null || (!force && reuseLast)))
            return _sqlAdvisoryTask;
        InvalidateSqlAdvisory();
        var session = _projectSession;
        var request = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        _sqlAdvisoryKey = key;
        _sqlAdvisoryRequest = request;
        var snapshot = _profile.SnapshotForHealth();
        var full = FullDeploySqlStage;
        if (IndependentSqlWorkflow) RenderSqlAdvisoryHeader();
        _sqlAdvisoryTask = RunAsync();
        return _sqlAdvisoryTask;

        async Task<SqlDatabaseAdvisoryResult?> RunAsync()
        {
            try
            {
                var checkedFull = full
                    ? await Task.Run(() => CheckFullDeploySqlAsync(snapshot, request.Token), request.Token)
                    : (Result: await Task.Run(() => SqlDatabaseAdvisoryProbe.CheckAsync(snapshot, request.Token), request.Token), Exact: (string?)null);
                var result = checkedFull.Result;
                if (!IsCurrentProjectSession(session) || request.IsCancellationRequested || IsDisposed || Disposing ||
                    !ReferenceEquals(_sqlAdvisoryRequest, request) || key != CurrentSqlAdvisoryKey()) return null;
                _sqlAdvisoryResult = result;
                _sqlAdvisoryExact = checkedFull.Exact;
                _sqlAdvisoryCheckedAt = Environment.TickCount64;
                _sqlAdvisoryRequest = null;
                if (IndependentSqlWorkflow) RenderSqlAdvisoryHeader();
                AppendLog((full ? "[SQL STAGE] " : "[SQL UTILITY] ") + SqlAdvisoryCaption(result) + (full ? "; read-only verification." : "; advisory only."));
                if (full) { UpdateStepIndicator(); UpdateNavigationState(); }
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

    // Both the Source background check and final deployment gate use this exact,
    // read-only contract. The snapshot owns temporary credentials and SQL evidence.
    private async Task<(SqlDatabaseAdvisoryResult Result, string? Exact)> CheckFullDeploySqlAsync(DeploymentProfile snapshot, CancellationToken ct)
    {
        var sessionSql = _sql;
        ct.ThrowIfCancellationRequested();
        SqlConnectionStringBuilder declared;
        try
        {
            declared = SqlDatabaseAdvisoryProbe.BuildConnection(snapshot, DatabaseContract.SelectedConnection(snapshot), forProbe: false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            return (new(SqlDatabaseAdvisoryState.NotConfigured, ex is ArgumentException ? "Invalid SQL connection declaration." : SecretRedactor.Redact(ex.Message)), null);
        }
        try
        {
            var probe = new SqlConnectionStringBuilder(declared.ConnectionString)
            { Pooling = false, ConnectTimeout = 8, ConnectRetryCount = 0, PersistSecurityInfo = false };
            await using (var connection = new SqlConnection(probe.ConnectionString))
                await connection.OpenAsync(ct);
            snapshot.SqlPassword = declared.IntegratedSecurity ? "" : declared.Password;
            snapshot.SqlCredentialConfigured = !declared.IntegratedSecurity && !string.IsNullOrEmpty(declared.Password);
            snapshot.SqlFullDeployConnectionString = declared.ConnectionString;
            var placement = await sessionSql.InspectDatabasePlacementAsync(snapshot, ct);
            if (!placement.Exists)
                return (new(SqlDatabaseAdvisoryState.Absent, "Selected database is missing. Open project database settings or SQL Server Utility to create it explicitly."), null);
            ct.ThrowIfCancellationRequested();
            return (new(SqlDatabaseAdvisoryState.Reachable, "Selected database and placement verified using the exact application connection."), declared.ConnectionString);
        }
        catch (OperationCanceledException) { throw; }
        catch (SqlException ex)
        {
            if (ex.Number is 4060 or 911 or 916)
            {
                var advisory = await SqlDatabaseAdvisoryProbe.CheckAsync(snapshot, ct);
                if (advisory.State != SqlDatabaseAdvisoryState.Reachable) return (advisory, null);
            }
            return (new(SqlDatabaseAdvisoryState.ConnectionFailed, SqlDatabaseAdvisoryProbe.DescribeFailure(ex)), null);
        }
        catch (Exception ex)
        {
            return (new(SqlDatabaseAdvisoryState.ConnectionFailed, SecretRedactor.Redact(ex.Message)), null);
        }
    }

    private async Task<bool> RequireFullDeploySqlStageAsync(CancellationToken ct = default)
    {
        if (FullDeploySqlReady) return true;
        await RequestSqlAdvisoryAsync().WaitAsync(ct);
        return FullDeploySqlReady;
    }

    private void OpenProjectSqlSettings()
    {
        if (!CanNavigateInteractively() || !EnsureNavigationSourceReadiness()) return;
        CancelBackgroundVerification();
        _pageActionRunning = true;
        var owner = _profile;
        using var form = new GwdForm { Text = "Project database settings", StartPosition = FormStartPosition.CenterParent, Width = 690, Height = 410 };
        GwdUi.ConfigureForm(form);
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(16) };
        var detail = new Label { AutoSize = true, MaximumSize = new Size(620, 0), UseMnemonic = false };
        var status = new Label { AutoSize = true, MaximumSize = new Size(620, 0), UseMnemonic = false };
        var edit = new Button { Text = "Connection settings...", AutoSize = true };
        var test = new Button { Text = "Test selected database", AutoSize = true };
        var create = new Button { Text = "Create missing database...", AutoSize = true };
        var move = new Button { Text = "Move existing database files...", AutoSize = true };
        var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.OK };
        bool busy = false;
        void Render()
        {
            detail.Text = DatabaseContract.NeedsSql(owner)
                ? "Server: " + owner.SqlInstance + "\r\nDatabase: " + owner.DatabaseName + "\r\nConnection key: " + owner.ConnectionStringName +
                    "\r\nAuthentication: " + (owner.UseWindowsAuthentication ? "Windows Authentication" : "SQL Authentication — " + owner.SqlUserName)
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
            catch (Exception ex) { if (!form.IsDisposed) MessageBox.Show(form, SecretRedactor.Redact(ex.Message), "Project database settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { busy = false; if (!form.IsDisposed) Render(); }
        }
        void ShowStatus(SqlDatabaseAdvisoryResult? result)
        {
            status.Text = result is null
                ? (DatabaseContract.NeedsSql(owner) ? "Not checked. Select Test selected database to check this connection." : "SQL Server is not selected.")
                : "Last test: " + SqlAdvisoryCaption(result) + "\r\n" + result.Detail;
            status.ForeColor = SqlAdvisoryColor(result);
        }
        async Task CheckAsync()
        {
            status.Text = "Checking selected database...";
            status.ForeColor = Color.DimGray;
            var result = await RequestSqlAdvisoryAsync(force: true);
            if (form.IsDisposed) return;
            if (result is null) { status.Text = "Check cancelled or selection changed; test the current connection."; return; }
            ShowStatus(result);
        }
        edit.Click += (_, _) =>
        {
            if (!EditDatabaseConfiguration(owner, form)) return;
            _sql.Connections.Invalidate(owner, "Database utility connection changed");
            InvalidateSqlAdvisory();
            InvalidateEnvironmentEvidence();
            Render();
            ShowStatus(null);
        };
        test.Click += async (_, _) => await RunUtilityAsync(CheckAsync);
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
            await CheckAsync();
        });
        move.Click += (_, _) =>
        {
            if (busy) return;
            using var relocation = new DatabaseRelocationForm(owner, _sql);
            relocation.ShowDialog(form);
            InvalidateSqlAdvisory();
            _ = RunUtilityAsync(CheckAsync);
        };
        form.FormClosing += (_, e) => { if (busy) e.Cancel = true; };
        panel.Controls.Add(new Label { Text = "Independent database tools. Compilation never waits for a database connection.", AutoSize = true, MaximumSize = new Size(620, 0) });
        panel.Controls.AddRange([detail, status, edit, test, create, move, close]);
        form.Controls.Add(panel);
        Render();
        ShowStatus(_sqlAdvisoryKey == CurrentSqlAdvisoryKey() ? _sqlAdvisoryResult : null);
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
