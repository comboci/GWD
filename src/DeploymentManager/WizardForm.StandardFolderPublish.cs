using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool _standardFolderPublishRunning;

    private bool CanPublishStandardFolder() => CanNavigateInteractively() && !IndependentUtilityOpen &&
        _pageIndex == 0 && UsesModernDotNet && _profile.BuildMode != "Prepared IIS Publish" &&
        !string.IsNullOrWhiteSpace(_profile.ApiProjectPath) && _sourcePresenterFresh?.Invoke() == true && _navigationSourceReady;

    private bool CanUseStandardCopy() => CanNavigateInteractively() && !IndependentUtilityOpen &&
        _profile.TargetMode == "Local Server" && _profile.DeploymentLayout == "Single Folder" &&
        ProjectProfileSaved && _profile.IisSiteSelection is ("Existing" or "By name");

    private void AddStandardFolderPublishMenu(ToolStripMenuItem projectMenu)
    {
        var folder = new ToolStripMenuItem("Publish Folder (Native SDK)");
        var selectedPolicy = new ToolStripMenuItem("Publish Folder (selected dependency policy)");
        var direct = new ToolStripMenuItem("Direct IIS Publish");
        var prepared = new ToolStripMenuItem("Prepared IIS Publish (copy only)");
        var cancel = new ToolStripMenuItem("Cancel Publish / Copy");
        folder.Click += async (_, _) => await RunStandardFolderPublishAsync("Neutral", "folder");
        selectedPolicy.Click += async (_, _) => await RunStandardFolderPublishAsync(NormalizeDependencyMode(_profile.DependencyResolutionMode), "folder");
        direct.Click += async (_, _) => await RunStandardFolderPublishAsync("Neutral", "direct");
        prepared.Click += async (_, _) => await RunStandardFolderPublishAsync("Neutral", "prepared");
        cancel.Click += (_, _) =>
        {
            if (_standardFolderPublishRunning && _deploymentCts is { IsCancellationRequested: false } request)
                request.Cancel();
        };
        projectMenu.DropDownItems.Add(folder);
        projectMenu.DropDownItems.Add(selectedPolicy);
        projectMenu.DropDownItems.Add(direct);
        projectMenu.DropDownItems.Add(prepared);
        projectMenu.DropDownItems.Add(cancel);
        projectMenu.DropDownOpening += (_, _) =>
        {
            folder.Enabled = selectedPolicy.Enabled = CanPublishStandardFolder();
            direct.Enabled = CanPublishStandardFolder() && CanUseStandardCopy();
            prepared.Enabled = CanUseStandardCopy() && _profile.BuildMode == "Prepared IIS Publish" &&
                !string.IsNullOrWhiteSpace(_profile.ReadyPublishFolder);
            cancel.Enabled = _standardFolderPublishRunning && _deploymentCts?.IsCancellationRequested == false;
        };
    }

    private async Task RunStandardFolderPublishAsync(string dependencyMode, string action)
    {
        if (action == "prepared" ? !CanUseStandardCopy() || _profile.BuildMode != "Prepared IIS Publish" :
            !CanPublishStandardFolder() || (action == "direct" && !CanUseStandardCopy())) return;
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
            if (MessageBox.Show(this, "Copy / overwrite application files in the saved IIS folder?\r\n\r\n" +
                _profile.HostingRoot + "\r\n\r\nProtected data and unknown files are preserved. No IIS restart or SQL operation. Temporary publish output will be deleted even on failure.",
                "Direct file transfer", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        }

        using var baseline = BeginSelectedPerformanceBaseline("GUI " + action);
        var selected = _profile.SnapshotForHealth();
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _deployment.CancelSourceInventoryPrefetch();
        _v345CleanupCancellation?.Cancel();
        using var request = new CancellationTokenSource();
        _deploymentCts = request;
        _operationRunning = _standardFolderPublishRunning = true;
        try
        {
            _deployment.ResetPerformanceSnapshot();
            _activity.Text = action == "prepared" ? "Copying prepared output..." : "Publishing selected .NET project...";
            SetDeploymentWork(action == "prepared" ? "Prepared file copy" : "Standard publish");
            _progress.Style = ProgressBarStyle.Marquee;
            UpdateNavigationState();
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
                var result = await Task.Run(() => action == "direct"
                    ? _deployment.DirectIisPublishAsync(selected, new StandardDotNetOptions(dependencyMode), request.Token)
                    : _deployment.PreparedIisCopyAsync(selected, selected.ReadyPublishFolder, request.Token));
                baseline?.Complete(result.Success ? "SUCCESS" : result.TransferStatus + "/" + result.CleanupStatus);
                _activity.Text = "Publish: " + result.PublishStatus + " / Copy: " + result.TransferStatus + " / Cleanup: " + result.CleanupStatus;
                _progress.Style = ProgressBarStyle.Continuous;
                _progress.Value = result.Success ? 100 : 0;
                var message = _activity.Text + "\r\nCopied: " + result.CopiedFiles + "\r\nPreserved: " + result.PreservedFiles +
                    "\r\nRuntime: NOT_VERIFIED" + (result.Error is null ? "" : "\r\n\r\n" + result.Error);
                AppendLog("[COPY] " + message);
                if (!IsDisposed && !Disposing)
                    MessageBox.Show(this, message, "File transfer", MessageBoxButtons.OK, result.Success ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            baseline?.Complete("CANCELLED");
            _activity.Text = "Publish / Copy cancelled";
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
        }
        catch (Exception ex)
        {
            baseline?.Complete("FAILED");
            _activity.Text = "Publish / Copy failed";
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
            var detail = SecretRedactor.Redact(ex.Message);
            AppendLog("[PUBLISH] FAILED: " + detail);
            if (!IsDisposed && !Disposing) NotifyUi(UiNoticeKind.Error, detail);
        }
        finally
        {
            _deploymentCts = null;
            _standardFolderPublishRunning = _operationRunning = false;
            _deploymentUiWork = null;
            if (!IsDisposed && !Disposing) UpdateNavigationState();
        }
    }
}
