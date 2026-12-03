using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    // Interim, explicit source-page action. The Direct IIS mode and transfer
    // wiring belong to later stages; do not enter Review/Deploy or save a profile.
    private bool _standardFolderPublishRunning;

    private bool CanPublishStandardFolder() => CanNavigateInteractively() && !IndependentUtilityOpen &&
        _pageIndex == 0 && DirectDotNetCompile &&
        !string.IsNullOrWhiteSpace(_profile.ApiProjectPath) && _sourcePresenterFresh?.Invoke() == true;

    private void AddStandardFolderPublishMenu(ToolStripMenuItem projectMenu)
    {
        var folder = new ToolStripMenuItem("Publish Folder (Native SDK)");
        var selectedPolicy = new ToolStripMenuItem("Publish Folder (selected dependency policy)");
        var cancel = new ToolStripMenuItem("Cancel Folder Publish");
        folder.Click += async (_, _) => await RunStandardFolderPublishAsync("Neutral");
        selectedPolicy.Click += async (_, _) => await RunStandardFolderPublishAsync(NormalizeDependencyMode(_profile.DependencyResolutionMode));
        cancel.Click += (_, _) =>
        {
            if (_standardFolderPublishRunning && _deploymentCts is { IsCancellationRequested: false } request)
                request.Cancel();
        };
        projectMenu.DropDownItems.Add(folder);
        projectMenu.DropDownItems.Add(selectedPolicy);
        projectMenu.DropDownItems.Add(cancel);
        projectMenu.DropDownOpening += (_, _) =>
        {
            folder.Enabled = selectedPolicy.Enabled = CanPublishStandardFolder();
            cancel.Enabled = _standardFolderPublishRunning && _deploymentCts?.IsCancellationRequested == false;
        };
    }

    private async Task RunStandardFolderPublishAsync(string dependencyMode)
    {
        if (!CanPublishStandardFolder()) return;
        using var baseline = BeginSelectedPerformanceBaseline("GUI Publish Folder");
        baseline?.MarkPhase("Publish selection / preparation");
        var selected = _profile.SnapshotForHealth();
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _deployment.CancelSourceInventoryPrefetch();
        _v345CleanupCancellation?.Cancel();
        using var request = new CancellationTokenSource();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _deploymentCts = request;
        _operationRunning = _standardFolderPublishRunning = true;
        try
        {
            _deployment.ResetPerformanceSnapshot();
            _activity.Text = "Publishing selected .NET project to an independent folder...";
            SetDeploymentWork("Standard folder publish");
            _progress.Style = ProgressBarStyle.Marquee;
            UpdateNavigationState();
            var result = await Task.Run(() => _deployment.PublishStandardDotNetAsync(selected,
                new StandardDotNetOptions(dependencyMode), request.Token));
            baseline?.Complete("SUCCESS");
            _activity.Text = "Folder Publish completed (no deployment)";
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 100;
            AppendLog("[PUBLISH] Folder ready: " + result.PublishPath);
            if (result.Artifact is { } artifact)
                AppendLog($"[PUBLISH] Retained generation {artifact.GenerationId}; {artifact.FileCount} files; proof={artifact.ProofKind}.");
            if (!IsDisposed && !Disposing)
                MessageBox.Show(this, "Publish succeeded. No IIS or SQL operation was performed.\r\n\r\n" +
                    result.PublishPath + (result.Artifact is { } completed
                        ? $"\r\n\r\nGeneration: {completed.GenerationId}\r\nFiles: {completed.FileCount}\r\nProof: {completed.ProofKind}"
                        : ""), "Publish Folder", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            baseline?.Complete("CANCELLED");
            _activity.Text = "Folder Publish cancelled";
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
            AppendLog("[PUBLISH] Cancelled; no deployment performed.");
        }
        catch (Exception ex)
        {
            baseline?.Complete("FAILED");
            _activity.Text = "Folder Publish failed";
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
            var detail = SecretRedactor.Redact(ex.Message);
            AppendLog("[PUBLISH] FAILED: " + detail);
            if (!IsDisposed && !Disposing) NotifyUi(UiNoticeKind.Error, detail);
        }
        finally
        {
            watch.Stop();
            _deploymentCts = null;
            _standardFolderPublishRunning = _operationRunning = false;
            _deploymentUiWork = null;
            AppendLog("[PUBLISH] Elapsed including UI: " + watch.Elapsed.ToString("c"));
            if (!IsDisposed && !Disposing) UpdateNavigationState();
        }
    }
}
