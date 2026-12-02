namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private sealed record WizardStage(string Caption, Action<WizardForm> Render);

    // One ordered registry for the visible stage names and their presenters.
    // Manual and automatic validation keep the same stable index contract.
    private static readonly WizardStage[] Stages =
    {
        new("Project Source", static wizard => wizard.BuildProjectSourcePage()),
        new("Remote Server", static wizard => wizard.BuildTargetPage()),
        new("Environment Scan", static wizard => wizard.BuildScanPage()),
        new("IIS", static wizard => wizard.BuildIisPage()),
        new("Installers & Runtimes", static wizard => wizard.BuildInstallersPage()),
        new("SQL Server & Database", static wizard => wizard.BuildSqlPage()),
        new("Deployment Location", static wizard => wizard.BuildDeploymentLocationPage()),
        new("Review & Deploy", static wizard => wizard.BuildReviewPage()),
    };

    private readonly string[] _steps = Stages.Select(stage => stage.Caption).ToArray();

    private bool CanNavigateInteractively() =>
        !IsDisposed && !Disposing && !_operationRunning && !_autoDeployRunning &&
        !_dependencySyncRunning && !_navigationInProgress && !_pageActionRunning;

    private bool IsRemoteTarget => string.Equals(_profile.TargetMode, "Remote IIS Server", StringComparison.OrdinalIgnoreCase);
    private bool StageApplicable(int index) => (index != 1 || IsRemoteTarget) &&
        (index != 5 || _profile.DatabaseMode == Services.DatabaseContract.Unknown || Services.DatabaseContract.NeedsSql(_profile) || _profile.DatabaseMode == Services.DatabaseContract.Local);
    private int VisibleStageCount => _steps.Length - (IsRemoteTarget ? 0 : 1) - (StageApplicable(5) ? 0 : 1);
    private int VisibleStageNumber(int index) => Enumerable.Range(0,index+1).Count(StageApplicable);
    private int AdjacentStage(int index, int direction)
    {
        do { index += direction; } while (index >= 0 && index < _steps.Length && !StageApplicable(index));
        return Math.Clamp(index, 0, _steps.Length - 1);
    }

    // Keep the original one-argument entry point for existing smoke tests.
    private void ShowPage(int index) => NavigateToPage(index, forceRebuild: false);

    private void RebuildCurrentPage() => NavigateToPage(_pageIndex, forceRebuild: true);

    private void NavigateToPage(int index, bool forceRebuild)
    {
        if (IsDisposed || Disposing) return;
        var requested = Math.Clamp(index, 0, _steps.Length - 1);
        if (CurrentProjectContract is not null && requested != 0) return;
        if (!StageApplicable(requested)) requested = AdjacentStage(requested, 1);
        if (!forceRebuild && _renderedPageIndex == requested && _pageIndex == requested &&
            _content.Controls.Count > 0)
        {
            // Re-selecting the active step is not a request to reset its controls.
            UpdateStepIndicator();
            UpdateNavigationState();
            return;
        }

        _content.SuspendLayout();
        try
        {
            // Flush the outgoing view while its controls and page identity still exist.
            DisposeContentControls();
            _pageIndex = requested;
            if (_lastLoggedPageIndex != _pageIndex)
            {
                if (_lastLoggedPageIndex >= 0)
                    AppendLog($"[STAGE-END] {_steps[_lastLoggedPageIndex]}");
                AppendLog("[STAGE-SEPARATOR] ━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━");
                AppendLog($"[STAGE-START] Step {VisibleStageNumber(_pageIndex)}/{VisibleStageCount} — {_steps[_pageIndex]}");
                _lastLoggedPageIndex = _pageIndex;
            }
            _activity.Visible = _pageIndex != _steps.Length - 1;
            UpdateDeploymentIndicator();
            UpdateStepIndicator();
            _stepIndicator.Text = $"Step {VisibleStageNumber(_pageIndex)} of {VisibleStageCount}";
            _back.Enabled = _pageIndex > 0;
            _next.Text = _pageIndex == _steps.Length - 1 ? ((CurrentProjectResult == "Failed" || CurrentProjectResult == "RecoveryFailed") ? "Retry Deploy" : (CurrentProjectResult == "Successful" ? "Deploy Again" : "Deploy")) : "Next >";
            _progress.Value = (int)Math.Round(((VisibleStageNumber(_pageIndex) - 1) / (double)(VisibleStageCount - 1)) * 100);

            Stages[_pageIndex].Render(this);
            _renderedPageIndex = _pageIndex;
            GwdUi.StyleTree(_content);
            ApplyInteractiveCursors(_content);
        }
        finally { _content.ResumeLayout(true); }
        UpdateNavigationState();
        if (_pageIndex == _steps.Length - 1 && !_autoDeployRunning && !ProjectProfileSaved && IsHandleCreated)
            BeginInvoke(new Action(async () => await OfferReviewSaveAsync()));
    }

    private void DisposeContentControls()
    {
        _renderedPageIndex = -1;
        _scanView?.Deactivate();
        _scanView = null;
        _reviewView?.Deactivate();
        _reviewView = null;
        _locationView?.Deactivate();
        _locationView = null;
        // A page switch does not cancel wizard-owned environment discovery.
        // The source presenter cancels only its own preview/watcher on disposal.
        // Source/target controls may own the latest unsaved edit. Their queued
        // actions must execute while controls are still alive.
        FlushDeferredSettingsSaves();
        _lockSourceAction = null;
        if (_content.Controls.Count == 0) return;

        // The live log textbox is reused across wizard pages and is hosted inside
        // the review page's split container. Detach it before disposing the page
        // tree; otherwise disposing the split panel also disposes _log and the
        // next deployment attempts to access a disposed TextBox.
        if (!_log.IsDisposed && _log.Parent is not null)
            _log.Parent.Controls.Remove(_log);

        var controls = _content.Controls.Cast<Control>().ToArray();
        _content.Controls.Clear();
        foreach (var control in controls) control.Dispose();
    }
}
