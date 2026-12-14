using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool _standardFolderPublishRunning;

    private bool CanPublishStandardFolder() => CanNavigateInteractively() && !IndependentUtilityOpen &&
        _pageIndex == 0 && UsesModernDotNet && _profile.BuildMode != "Prepared IIS Publish" &&
        !string.IsNullOrWhiteSpace(_profile.ApiProjectPath) && _sourcePresenterFresh?.Invoke() == true && _navigationSourceReady;

    private bool CanUseStandardCopy() => CanNavigateInteractively() && !IndependentUtilityOpen && SimpleIisCopyMode &&
        StandardModeAllowed && ProjectProfileSaved && _profile.IisSiteSelection is ("Existing" or "By name");

    private async Task RunSelectedStandardIisModeAsync()
    {
        if (!CanUseStandardCopy())
        {
            NotifyUi(UiNoticeKind.Warning, "Save an existing local IIS target first. Use IIS Utility for setup.");
            return;
        }
        if (_pageIndex == 0 && !EnsureNavigationSourceReadiness()) return;
        if (_pageIndex != 7) ShowPage(7);
        await RunStandardFolderPublishAsync(NormalizeDependencyMode(_profile.DependencyResolutionMode),
            _profile.BuildMode switch
            {
                "Prepared IIS Publish" => "prepared",
                "Fast IIS Update" => "fast",
                _ => "direct"
            });
    }

    private void AddStandardFolderPublishMenu(ToolStripMenuItem projectMenu)
    {
        var folder = new ToolStripMenuItem("Publish Folder (Native SDK)");
        var selectedPolicy = new ToolStripMenuItem("Publish Folder (selected dependency policy)");
        var cancel = new ToolStripMenuItem("Cancel Publish / Copy");
        folder.Click += async (_, _) => await RunStandardFolderPublishAsync("Neutral", "folder");
        selectedPolicy.Click += async (_, _) => await RunStandardFolderPublishAsync(NormalizeDependencyMode(_profile.DependencyResolutionMode), "folder");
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

    private async Task RunStandardFolderPublishAsync(string dependencyMode, string action)
    {
        if (action == "folder" && !RequireRegularBuildWindow()) return;
        if (action == "folder" ? !CanPublishStandardFolder() :
            !CanUseStandardCopy() || _pageIndex != 7) return;
        string? destination = null;
        if (action == "folder")
        {
            using var dialog = new FolderBrowserDialog { Description = "Select the parent for a new Publish Folder. No internal GWD archive is created." };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            destination = Path.Combine(dialog.SelectedPath, Path.GetFileNameWithoutExtension(_profile.ApiProjectPath) + "-publish");
        }
        else
        {
            try { RequireSavedProjectProfile(); }
            catch (Exception ex) { NotifyUi(UiNoticeKind.Error, SecretRedactor.Redact(ex.Message)); return; }
            if (MessageBox.Show(this, (action == "fast" ? "Check for verified unchanged or independently mapped static/frontend inputs first; otherwise publish and copy only new or changed files to the saved IIS folder?" :
                "Copy / overwrite application files in the saved IIS folder?") + "\r\n\r\n" +
                _profile.HostingRoot + "\r\n\r\nProtected data and unknown files are preserved. No IIS restart or SQL operation. Temporary publish output will be deleted even on failure.",
                "Direct file transfer", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        }

        using var baseline = BeginSelectedPerformanceBaseline("GUI " + action);
        var selected = _profile.SnapshotForHealth();
        InvalidateSqlAdvisory();
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _deployment.CancelSourceInventoryPrefetch();
        _v345CleanupCancellation?.Cancel();
        using var request = new CancellationTokenSource();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var timer = new System.Windows.Forms.Timer { Interval = 500 };
        _deploymentCts = request;
        _operationRunning = _standardFolderPublishRunning = true;
        try
        {
            _deployment.ResetPerformanceSnapshot();
            _activity.Text = action == "prepared" ? "Copying prepared output..." :
                action == "fast" ? "Checking Fast input and target evidence..." : "Publishing selected .NET project...";
            _reviewView?.ShowStatus(_activity.Text, Color.RoyalBlue);
            SetDeploymentWork(action == "prepared" ? "Prepared file copy" :
                action == "fast" ? "Fast pre-publish decision / transfer" : "Standard publish");
            _progress.Style = ProgressBarStyle.Marquee;
            UpdateNavigationState();
            timer.Tick += (_, _) =>
            {
                _deploymentElapsedText = $"Elapsed: {watch.Elapsed:hh\\:mm\\:ss}";
                _reviewView?.ShowElapsed(_deploymentElapsedText);
                RenderDeploymentWork();
            };
            timer.Start();
            if (action == "folder")
            {
                var result = await Task.Run(() => _deployment.PublishStandardDotNetAsync(selected, destination!,
                    new StandardDotNetOptions(dependencyMode), request.Token));
                baseline?.Complete("SUCCESS");
                _activity.Text = "Folder Publish completed (no deployment)";
                _progress.Style = ProgressBarStyle.Continuous;
                _progress.Value = 100;
                AppendLog("[PUBLISH] Explicit output: " + result.PublishPath);
                if (!IsDisposed && !Disposing)
                    MessageBox.Show(this, result.PublishPath, "Publish Folder completed", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                var result = await Task.Run(() => action != "prepared"
                    ? _deployment.DirectIisPublishAsync(selected, new StandardDotNetOptions(dependencyMode), request.Token, changedOnly: action == "fast")
                    : _deployment.PreparedIisCopyAsync(selected, selected.ReadyPublishFolder, request.Token));
                baseline?.Complete(result.Success ? "SUCCESS" : result.TransferStatus + "/" + result.CleanupStatus);
                _activity.Text = "Publish: " + result.PublishStatus + " / Copy: " + result.TransferStatus + " / Cleanup: " + result.CleanupStatus;
                _progress.Style = ProgressBarStyle.Continuous;
                _progress.Value = result.Success ? 100 : 0;
                var message = _activity.Text + (result.FastPlan is null ? "" : "\r\nFast plan: " + result.FastPlan) +
                    "\r\nCopied: " + result.CopiedFiles + "\r\nUnchanged: " + result.UnchangedFiles + "\r\nRetired (owned frontend): " + result.RetiredFiles + "\r\nPreserved: " + result.PreservedFiles +
                    "\r\nRuntime: NOT_VERIFIED" + (result.Error is null ? "" : "\r\n\r\n" + result.Error);
                AppendLog("[COPY] " + message);
                _reviewView?.ShowStatus(_activity.Text + " — Runtime NOT_VERIFIED",
                    result.Success ? Color.ForestGreen : Color.Firebrick);
                if (!IsDisposed && !Disposing)
                    MessageBox.Show(this, message, "File transfer", MessageBoxButtons.OK, result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            baseline?.Complete("CANCELLED");
            _activity.Text = "Publish / Copy cancelled";
            _reviewView?.ShowStatus(_activity.Text, Color.DarkOrange);
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
        }
        catch (Exception ex)
        {
            var recovery = ex is PublishRecoveryRequiredException;
            baseline?.Complete(recovery ? "RECOVERY_REQUIRED" : "FAILED");
            _activity.Text = recovery ? "Folder Publish requires recovery review" : "Publish / Copy failed";
            _reviewView?.ShowStatus(_activity.Text, Color.Firebrick);
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
            var detail = SecretRedactor.Redact(ex.Message);
            AppendLog("[PUBLISH] " + (recovery ? "RECOVERY_REQUIRED: " : "FAILED: ") + detail);
            if (!IsDisposed && !Disposing) NotifyUi(UiNoticeKind.Error, detail);
        }
        finally
        {
            timer.Stop();
            watch.Stop();
            _deploymentElapsedText = $"Elapsed: {watch.Elapsed:hh\\:mm\\:ss}";
            _reviewView?.ShowElapsed(_deploymentElapsedText);
            _deploymentCts = null;
            _standardFolderPublishRunning = _operationRunning = false;
            _deploymentUiWork = null;
            if (!IsDisposed && !Disposing) UpdateNavigationState();
        }
    }
}
