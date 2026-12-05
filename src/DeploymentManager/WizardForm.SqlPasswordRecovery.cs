using GenericWeb.DeploymentManager.Services;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool _sqlResetAttempted;

    // Full IIS Deploy must establish the declared application connection before
    // spending time on compilation. The independent utility stays read-only.
    private async Task VerifySourceSqlBeforeBuildAsync(CancellationToken ct)
    {
        var declared = new SqlConnectionStringBuilder(DatabaseContract.SelectedConnection(_profile));
        if (!string.Equals(declared.DataSource, _profile.SqlInstance, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(declared.InitialCatalog, _profile.DatabaseName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The source connection does not match the selected SQL instance and database. Review Database / Connection Settings before deploying.");
        if (!string.IsNullOrEmpty(declared.AttachDBFilename) || declared.UserInstance ||
            declared.Authentication != SqlAuthenticationMethod.NotSpecified)
            throw new InvalidOperationException("The declared SQL connection requires a provider-specific check.");
        DatabaseContract.ImportTarget(_profile, declared.ConnectionString);
        DatabaseContract.RequireSelection(_profile);
        _sql.Connections.Invalidate(_profile, "Fresh application connection preflight");
        InvalidateSqlAdvisory();
        SecretRedactor.Register(declared.Password);
        async Task OpenApplicationAsync()
        {
            var probe = new SqlConnectionStringBuilder(declared.ConnectionString)
            {
                Pooling = false, ConnectTimeout = 8, ConnectRetryCount = 0, PersistSecurityInfo = false
            };
            await using var connection = new SqlConnection(probe.ConnectionString);
            await connection.OpenAsync(ct);
        }
        AppendLog("[PREFLIGHT] Testing the declared application SQL connection before Build.");
        try
        {
            await OpenApplicationAsync();
        }
        catch (SqlException ex) when (!declared.IntegratedSecurity &&
            declared.UserID.Equals("sa", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrEmpty(declared.FailoverPartner) &&
            SqlServerService.LocalSaRecoveryInstance(declared.DataSource) is not null &&
            SqlConnectionStrategy.IsPasswordRejection(ex.Number, ex.State))
        {
            // The existing recovery path independently verifies Windows sysadmin
            // access and the exact local instance, and requires operator consent.
            await VerifySqlWithTimedRecoveryAsync(ct, allowReset: true, preferConfiguredPassword: true);
            declared.Password = _profile.SqlPassword;
            await OpenApplicationAsync();
        }
        catch (SqlException ex)
        {
            throw new InvalidOperationException("Application SQL connection failed before Build (SQL error " + ex.Number + ").");
        }
        ct.ThrowIfCancellationRequested();
        _profile.SqlFullDeployConnectionString = declared.ConnectionString;
        AppendLog("[PREFLIGHT] Application SQL connection verified. Starting Build.");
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
