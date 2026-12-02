using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool _sqlResetAttempted;

    // Explicit Test/Next/Auto Deploy/Deploy only. Background health and
    // speculative source/SQL scans must remain strictly read-only.
    private async Task<string> VerifySqlWithTimedRecoveryAsync(CancellationToken ct = default, bool allowReset = true)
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
                "); verifying exact instance, Mixed Mode and Windows sysadmin access before offering timed reset.");
            await Task.Run(() => _sql.ValidateTimedSaResetAsync(instance, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (fingerprint != _sql.Connections.Fingerprint(_profile))
                throw new OperationCanceledException("SQL configuration changed; no password was changed.");
            if (_operationRunning) SetDeploymentWork("SQL password recovery confirmation (10 seconds)");
            using var dialog = new SqlPasswordResetForm(instance, _profile.DatabaseName, GenerateStrongPassword,
                _profile.SqlPassword, ct);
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
            AppendLog(dialog.AcceptedByTimeout
                ? "[SQL][RESET] 10-second countdown elapsed; applying the selected generated/edited candidate."
                : "[SQL][RESET] Reset now confirmed by the operator.");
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
