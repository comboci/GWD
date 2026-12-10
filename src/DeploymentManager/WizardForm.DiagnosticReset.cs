using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool _diagnosticResetRunning;

    private async Task ResetDiagnosticHistoryAsync()
    {
        if (!CanNavigateInteractively() || _diagnosticResetRunning) return;
        var answer = MessageBox.Show(this,
            "Permanently clear GWD's saved and live logs, error/crash reports, internal diagnostics, code-quality evidence, deployment history and indexes, notifications and performance history?\r\n\r\n" +
            "Close other GWD/CLI instances first. This cannot be undone. Settings, project profiles, databases, hosted files, dependencies, backups, recovery journals and externally exported reports are not deleted. New activity may generate fresh logs.",
            "Clear all logs and diagnostics", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes || !CanNavigateInteractively()) return;

        _diagnosticResetRunning = true;
        _pageActionRunning = true;
        const string clearingActivity = "Clearing diagnostic history...";
        string? previousActivity = null;
        var rotated = false;
        DiagnosticResetResult? result = null;
        string? failure = null;
        try
        {
            UpdateNavigationState();
            _uiLogFlushTimer.Stop();
            _runtimeMetricsTimer.Stop();
            if (_liveLogWindow is { IsDisposed: false }) _liveLogWindow.Close();
            if (_noticeWindow is { IsDisposed: false }) _noticeWindow.Close();
            if (_dashboardWindow is { IsDisposed: false }) _dashboardWindow.Close();

            var profile = _profile.SnapshotForHealth();
            previousActivity = _activity.Text;
            _activity.Text = clearingActivity;
            result = await Task.Run(() =>
            {
                DiagnosticResetService.RequireNoOtherManagerProcesses();
                try
                {
                    return DiagnosticResetService.Reset(_appData, _history, _logService, profile, () =>
                    {
                        // Called under the log writer's lock. Only discard
                        // lines from the old session; subsequent lines remain.
                        lock (_pendingUiLogSync)
                        {
                            _pendingUiLogLines.Clear();
                            _droppedUiLogLines = 0;
                            rotated = true;
                        }
                    });
                }
                finally
                {
                    if (rotated) _runtimeMetrics.ClearHistory();
                }
            });
        }
        catch (Exception ex) { failure = SecretRedactor.Redact(ex.Message); }
        finally
        {
            if (!IsDisposed && !Disposing && rotated)
            {
                _uiLogLines.Clear();
                _uiLogChars = 0;
                _log.Clear();
                _deployment.ResetPerformanceSnapshot();
                _deploymentElapsedText = "Elapsed: 00:00:00";
                _reviewView?.ShowElapsed(_deploymentElapsedText);
                _lastErrorReportPath = null;
                _lastNotifiedStatus = _deploymentStatus;
                _notices.Clear();
                _pendingNotices.Clear();
                _unshownNotices = 0;
                _noticeSequence = 0;
                DismissNotice();
                AcknowledgeTrayAlert();
                _activity.Text = "Ready";
                _reviewView?.ShowActivity("Ready");
                _resourceUsage.Text = "Waiting for new resource sample...";
            }
            else if (!IsDisposed && !Disposing && previousActivity is not null && _activity.Text == clearingActivity)
            {
                // Preflight failed before rotation. Restore the owned label without
                // clearing evidence or overwriting a newer status from another callback.
                _activity.Text = previousActivity;
            }
            _diagnosticResetRunning = false;
            _pageActionRunning = false;
            if (!IsDisposed && !Disposing)
            {
                _uiLogFlushTimer.Start();
                _runtimeMetricsTimer.Start();
                UpdateNavigationState();
            }
        }
        if (IsDisposed || Disposing) return;
        if (failure is not null)
        {
            MessageBox.Show(this, "Diagnostic reset could not complete:\r\n" + failure,
                "Diagnostic reset incomplete", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (result is null) return;
        var summary = $"Removed {result.RemovedFiles:N0} diagnostic files ({RuntimeMetricSample.FormatBytes(result.RemovedBytes)}).";
        if (!result.Complete)
            summary += "\r\n\r\nSome files could not be removed (" + result.Failures.Count +
                "). Close open readers and retry:\r\n" + string.Join("\r\n", result.Failures.Take(8));
        else summary += "\r\nA fresh log session is active. Deployment state and recovery evidence were retained.";
        MessageBox.Show(this, summary, result.Complete ? "Diagnostic history cleared" : "Diagnostic reset partial",
            MessageBoxButtons.OK, result.Complete ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }
}
