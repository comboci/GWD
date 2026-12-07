using GenericWeb.DeploymentManager.Services;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool _sqlResetAttempted;

    // Reuse a recent, exact successful SQL stage only when the current source
    // declaration and current profile still produce that identical connection.
    // Missing/stale evidence is refreshed once; actual SQL failure still blocks.
    private async Task<bool> VerifySourceSqlBeforeBuildAsync(CancellationToken ct)
    {
        _profile.SqlFullDeployConnectionString = null;
        var owner = _profile;
        var key = CurrentSqlAdvisoryKey();
        string CurrentExact() => SqlDatabaseAdvisoryProbe.BuildConnection(owner,
            DatabaseContract.SelectedConnection(owner), forProbe: false).ConnectionString;
        try
        {
            var current = CurrentExact();
            var reuse = FullDeploySqlReady && string.Equals(_sqlAdvisoryExact, current, StringComparison.Ordinal);
            if (!reuse)
            {
                // A stale or changed declaration cannot authorize Build. Join
                // the same in-flight check, otherwise start a fresh read-only check.
                await RequestSqlAdvisoryAsync(force: true).WaitAsync(ct);
                ct.ThrowIfCancellationRequested();
                if (!ReferenceEquals(owner, _profile) || key != CurrentSqlAdvisoryKey()) return false;
                current = CurrentExact();
            }
            if (!FullDeploySqlReady || !string.Equals(_sqlAdvisoryExact, current, StringComparison.Ordinal))
            {
                AppendLog("[SQL STAGE] " + (_sqlAdvisoryResult?.Detail ?? "Exact SQL verification unavailable") +
                    " — Build not started; review current SQL settings.");
                return false;
            }
            var declared = new SqlConnectionStringBuilder(current);
            owner.SqlPassword = declared.IntegratedSecurity ? "" : declared.Password;
            owner.SqlCredentialConfigured = !declared.IntegratedSecurity && !string.IsNullOrEmpty(declared.Password);
            owner.SqlFullDeployConnectionString = current;
            // Keep the result bound to the now-materialized session credential.
            _sqlAdvisoryKey = CurrentSqlAdvisoryKey();
            _sql.Connections.Invalidate(owner, "Exact application connection and placement verified");
            AppendLog(reuse ? "[PREFLIGHT][REUSE] Recent exact application SQL verification reused; Build permitted."
                            : "[PREFLIGHT] Application SQL connection and placement verified; Build permitted.");
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException)
        {
            InvalidateSqlAdvisory();
            AppendLog("[SQL STAGE] Current connection could not be established; Build not started. " +
                (ex is ArgumentException ? "Invalid SQL connection declaration." : SecretRedactor.Redact(ex.Message)));
            return false;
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
