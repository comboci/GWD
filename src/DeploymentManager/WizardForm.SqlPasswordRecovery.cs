using GenericWeb.DeploymentManager.Services;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool _sqlResetAttempted;

    // Full deployment uses the selected target, with transport options from the
    // source declaration. Recovery never changes a password on network errors.
    private async Task VerifySourceSqlBeforeBuildAsync(CancellationToken ct)
    {
        _profile.SqlFullDeployConnectionString = null;
        _sql.Connections.Invalidate(_profile, "Fresh application connection preflight");
        InvalidateSqlAdvisory();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            SqlConnectionStringBuilder? declared = null;
            string? failure = null;
            try
            {
                declared = SqlDatabaseAdvisoryProbe.BuildConnection(_profile,
                    DatabaseContract.SelectedConnection(_profile), forProbe: false);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
            {
                failure = ex is ArgumentException ? "Invalid SQL connection declaration." : SecretRedactor.Redact(ex.Message);
            }
            if (declared is not null)
            {
                // Keep source credentials only for the matching selected identity.
                _profile.SqlPassword = declared.IntegratedSecurity ? "" : declared.Password;
                _profile.SqlCredentialConfigured = !declared.IntegratedSecurity && !string.IsNullOrEmpty(declared.Password);
                _sql.Connections.Invalidate(_profile, "Testing effective deployment SQL connection");
                async Task OpenApplicationAsync()
                {
                    var probe = new SqlConnectionStringBuilder(declared.ConnectionString)
                    {
                        Pooling = false, ConnectTimeout = 8, ConnectRetryCount = 0, PersistSecurityInfo = false
                    };
                    await using var connection = new SqlConnection(probe.ConnectionString);
                    await connection.OpenAsync(ct);
                }
                AppendLog("[PREFLIGHT] Testing the selected application SQL connection before Build.");
                try
                {
                    await OpenApplicationAsync();
                }
                catch (SqlException ex) when (!_sqlResetAttempted && !declared.IntegratedSecurity &&
                    declared.UserID.Equals("sa", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrEmpty(declared.FailoverPartner) &&
                    SqlServerService.LocalSaRecoveryInstance(declared.DataSource) is not null &&
                    SqlConnectionStrategy.IsPasswordRejection(ex.Number, ex.State))
                {
                    // The existing path verifies the local instance and Windows
                    // sysadmin access and requires explicit reset confirmation.
                    await VerifySqlWithTimedRecoveryAsync(ct, allowReset: true, preferConfiguredPassword: true);
                    declared.Password = _profile.SqlPassword;
                    try { await OpenApplicationAsync(); }
                    catch (SqlException retry) { failure = DescribeSqlPreflightFailure(retry); }
                }
                catch (SqlException ex) { failure = DescribeSqlPreflightFailure(ex); }
                if (failure is null)
                {
                    try
                    {
                        // Pin the successfully opened application connection before
                        // the placement check, so the SQL service cannot reconstruct
                        // different transport settings or try an alternate endpoint.
                        _profile.SqlFullDeployConnectionString = declared.ConnectionString;
                        var placement = await Task.Run(() => _sql.InspectDatabasePlacementAsync(_profile, ct), ct);
                        if (!placement.Exists)
                            failure = "Selected database is missing. Create it explicitly in SQL Database Utility before deployment.";
                    }
                    catch (Exception ex) when (ex is SqlException or SqlConnectionVerificationException or IOException)
                    {
                        failure = ex is SqlException sql ? DescribeSqlPreflightFailure(sql) : SecretRedactor.Redact(ex.Message);
                    }
                }
                if (failure is null)
                {
                    ct.ThrowIfCancellationRequested();
                    AppendLog("[PREFLIGHT] Application SQL connection and database placement verified using the same selected connection. Build permitted.");
                    return;
                }
            }
            // Failed candidates must never survive into the next retry or be
            // used to rewrite the published application's connection.
            _profile.SqlFullDeployConnectionString = null;
            ct.ThrowIfCancellationRequested();
            AppendLog("[PREFLIGHT][SQL] " + failure);
            SetDeploymentWork("Correct SQL connection before Build");
            // Modern SQL workflow deliberately skips environment SQL inventory.
            // Discover locally only when the operator actually needs correction.
            _sqlInstances = await _sql.DetectInstancesAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (!EditFullDeploySqlConnection(failure ?? "SQL connection is not configured.", ct))
            {
                _deploymentCts?.Cancel();
                throw new OperationCanceledException("SQL preflight cancelled; Build not started.", ct);
            }
            _sql.Connections.Invalidate(_profile, "Operator corrected SQL connection");
            InvalidateSqlAdvisory();
            SetDeploymentWork("Re-testing application SQL connection");
        }
    }

    private static string DescribeSqlPreflightFailure(SqlException ex)
    {
        var detail = SecretRedactor.Redact(ex.Message);
        return "SQL error " + ex.Number + ": " + detail +
            (ex.Number is 0 or -2 or 2 or 26 or 40 or 53 or 10060 or 10061
                ? "\r\nCheck the selected SQL instance name, running SQL Server service and connectivity. This is not proof of an invalid password."
                : ex.Number is 4060 or 911 or 916
                    ? "\r\nCheck database existence and access for the selected login."
                    : "");
    }

    private bool EditFullDeploySqlConnection(string failure, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var form = new Form { Text = "SQL connection required before Build", StartPosition = FormStartPosition.CenterParent,
            Width = 730, Height = 480, MinimizeBox = false, MaximizeBox = false };
        GwdUi.ConfigureForm(form);
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, ColumnCount = 2, Padding = new Padding(16) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 145));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(string label, Control control)
        {
            var i = grid.RowCount++;
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.Controls.Add(new Label { Text = label, AutoSize = true }, 0, i);
            grid.Controls.Add(control, 1, i);
        }
        Row("Connection failure", new Label { Text = failure, AutoSize = true, MaximumSize = new Size(520, 0), ForeColor = Color.Firebrick });
        Row("Connection key", new Label { Text = _profile.ConnectionStringName, AutoSize = true });
        var instance = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown, Text = _profile.SqlInstance };
        instance.Items.AddRange(_sqlInstances.Select(x => (object)x.ServerName).ToArray());
        Row("SQL instance", instance);
        var database = new TextBox { Dock = DockStyle.Fill, Text = _profile.DatabaseName };
        Row("Database", database);
        var auth = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList };
        auth.Items.AddRange(["Windows Authentication", "SQL Authentication"]);
        auth.SelectedIndex = _profile.UseWindowsAuthentication ? 0 : 1;
        Row("Authentication", auth);
        var user = new TextBox { Dock = DockStyle.Fill, Text = _profile.SqlUserName };
        var password = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, Text = _profile.SqlCredentialConfigured ? _profile.SqlPassword : "" };
        Row("SQL login", user);
        Row("SQL password", password);
        Row("", new Label { AutoSize = true, MaximumSize = new Size(520, 0),
            Text = "Apply & Retry updates the selected project target, then verifies the actual database again. Credentials stay in this session and the verified published configuration; no password is saved in the project profile. No Build starts until verification passes." });
        void UpdateAuth()
        {
            user.Enabled = password.Enabled = auth.SelectedIndex == 1;
            if (user.Enabled && string.IsNullOrWhiteSpace(user.Text)) user.Text = "sa";
        }
        // Never carry a password silently to a different identity or target.
        instance.TextChanged += (_, _) => password.Clear();
        database.TextChanged += (_, _) => password.Clear();
        user.TextChanged += (_, _) => password.Clear();
        auth.SelectedIndexChanged += (_, _) => { password.Clear(); UpdateAuth(); };
        UpdateAuth();
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        var cancel = new Button { Text = "Cancel Deploy", DialogResult = DialogResult.Cancel, AutoSize = true };
        var retry = new Button { Text = "Apply & Retry", AutoSize = true };
        buttons.Controls.AddRange([cancel, retry]);
        form.Controls.Add(grid);
        form.Controls.Add(buttons);
        form.CancelButton = cancel;
        form.AcceptButton = retry;
        retry.Click += (_, _) =>
        {
            if (ct.IsCancellationRequested) { form.DialogResult = DialogResult.Cancel; return; }
            var staged = _profile.SnapshotForHealth();
            staged.SqlInstance = instance.Text.Trim();
            staged.DatabaseName = database.Text.Trim();
            staged.UseWindowsAuthentication = auth.SelectedIndex == 0;
            staged.SqlUserName = staged.UseWindowsAuthentication ? "" : user.Text.Trim();
            staged.SqlPassword = staged.UseWindowsAuthentication ? "" : password.Text;
            staged.SqlCredentialConfigured = !staged.UseWindowsAuthentication && password.TextLength > 0;
            try
            {
                DatabaseContract.RequireSelection(staged);
                if (string.IsNullOrWhiteSpace(staged.SqlInstance) ||
                    (!staged.UseWindowsAuthentication && (string.IsNullOrWhiteSpace(staged.SqlUserName) || !staged.SqlCredentialConfigured)))
                    throw new InvalidOperationException("Enter the SQL instance and the selected login/password.");
                // A target edit does not grant authorization to create or relocate any database.
                staged.DatabaseCreationPolicy = staged.DatabaseCreationDirectory = staged.DatabaseCreationName = staged.DatabaseCreationInstance = "";
                DatabaseContract.CopySelection(staged, _profile);
                form.DialogResult = DialogResult.OK;
            }
            catch (Exception ex) { MessageBox.Show(form, SecretRedactor.Redact(ex.Message), "SQL settings incomplete", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        return form.ShowDialog(this) == DialogResult.OK;
    }

    // Explicit Test/Next/Auto Deploy/Deploy only. Background health and
    // speculative source/SQL scans must remain strictly read-only.
    private async Task<string> VerifySqlWithTimedRecoveryAsync(CancellationToken ct = default, bool allowReset = true, bool preferConfiguredPassword = false)
    {
        try
        {
            return await Task.Run(() => _sql.TestConnectionWithSafeFallbackAsync(_profile, ct), ct);
        }
        catch (SqlConnectionVerificationException error) when (allowReset && !_sqlResetAttempted &&
            error.SaPasswordResetEligible && _profile.TargetMode == "Local Server" &&
            !_profile.UseWindowsAuthentication &&
            _profile.SqlUserName.Trim().Equals("sa", StringComparison.OrdinalIgnoreCase) &&
            SqlServerService.LocalSaRecoveryInstance(_profile.SqlInstance) is not null)
        {
            ct.ThrowIfCancellationRequested();
            _sqlResetAttempted = true;
            CancelBackgroundVerification();
            var instance = _profile.SqlInstance;
            var fingerprint = _sql.Connections.Fingerprint(_profile);
            if (_operationRunning) SetDeploymentWork("Verifying SQL password recovery eligibility");
            AppendLog("[SQL][RESET] Selected local SA login rejected (SQL " + error.ProviderNumber +
                "); verifying exact instance, Mixed Mode and Windows sysadmin access before offering manual reset.");
            await Task.Run(() => _sql.ValidateTimedSaResetAsync(instance, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (fingerprint != _sql.Connections.Fingerprint(_profile))
                throw new OperationCanceledException("SQL configuration changed; no password was changed.");
            if (_operationRunning) SetDeploymentWork("SQL password recovery confirmation");
            using var dialog = new SqlPasswordResetForm(instance, _profile.DatabaseName, GenerateStrongPassword,
                _profile.SqlPassword, ct, preferConfiguredPassword);
            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                AppendLog("[SQL][RESET] Operator declined/cancelled password reset; no credential changed.");
                if (_operationRunning) _deploymentCts?.Cancel();
                else if (_autoDeployRunning) _autoDeployCts?.Cancel();
                throw new OperationCanceledException("SQL password reset cancelled.", ct);
            }
            ct.ThrowIfCancellationRequested();
            if (fingerprint != _sql.Connections.Fingerprint(_profile))
                throw new OperationCanceledException("SQL configuration changed; no password was changed.");

            var password = dialog.SelectedPassword;
            SecretRedactor.Register(password);
            AppendLog("[SQL][RESET] Reset now confirmed by the operator.");
            if (_operationRunning) SetDeploymentWork("Resetting selected local SQL password");
            AppendLog("[SQL][RESET] Applying selected replacement password to the verified local SA login (password redacted).");
            try
            {
                await Task.Run(() => _sql.ResetVerifiedLocalSaPasswordAsync(instance, password, ct), ct);
            }
            catch (SqlPasswordResetUncertainException)
            {
                // SQL may have executed the statement before a transport
                // failure. Retain the candidate, but never claim verification.
                _profile.SqlPassword = password;
                _profile.SqlCredentialConfigured = false;
                _sql.Connections.Invalidate(_profile, "SA password change not confirmed");
                AppendLog("[SQL][RESET] Password mutation uncertain; candidate retained unverified. Automatic retry blocked.");
                throw;
            }
            // Password mutation was confirmed. Retain it even if cancelled
            // or if the subsequent fresh authentication cannot be verified.
            _profile.SqlPassword = password;
            _profile.SqlCredentialConfigured = true;
            _sql.Connections.Invalidate(_profile, "SA password reset; fresh authentication required");
            AppendLog("[SQL][RESET] Password reset completed; testing the new credential before continuing.");
            if (_operationRunning) SetDeploymentWork("Re-testing SQL after password reset");
            ct.ThrowIfCancellationRequested();
            try
            {
                await Task.Run(() => _sql.VerifyFreshLocalSaPasswordAsync(instance, password, ct), ct);
                var result = await Task.Run(() => _sql.TestConnectionWithSafeFallbackAsync(_profile, ct), ct);
                _healthMonitor.ReportSqlSuccess(result, _profile);
                AppendLog("[SQL][RESET] Fresh SQL Authentication verified. Continuing the same operation.");
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _sql.Connections.Invalidate(_profile, "SQL verification after reset failed");
                throw new InvalidOperationException("The selected SA password was changed, but new login verification failed. Automatic deployment stopped; password retained for this session. " + SecretRedactor.Redact(ex.Message));
            }
        }
    }
}
