using GenericWeb.DeploymentManager.Services;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool DirectCompileOnly => _profile.BuildMode == "Fast Local Test";
    private (string Source, string Path)? _explicitCompileEntry;
    private string? ExplicitCompileEntry => _explicitCompileEntry is { } entry &&
        string.Equals(entry.Source, _profile.SourceFolder, StringComparison.OrdinalIgnoreCase) ? entry.Path : null;
    private string? _directCompileResultKey;
    private string _directCompileResult = "Ready to compile";
    private Color _directCompileResultColor = Color.DimGray;
    // A prior result is display-only, never an input or a reason to suppress
    // a compiler invocation; clearing a preview invalidates its status.
    private string DirectCompileKey => string.Join("\n", _profile.SourceFolder,
        ExplicitCompileEntry ?? _profile.ApiProjectPath, _profile.LocalBuildConfiguration,
        NormalizeDependencyMode(_profile.DependencyResolutionMode), _profile.BuildMode);
    private string DirectCompileStatus => _directCompileResultKey == DirectCompileKey
        ? _directCompileResult : "Ready to compile";

    private void SetDirectCompileStatus(string text, Color color)
    {
        _directCompileResultKey = DirectCompileKey;
        _directCompileResult = text;
        _directCompileResultColor = color;
        _reviewView?.ShowStatus(text, color);
    }

    private bool RequireRegularBuildWindow()
    {
        if (!WindowsOperationPrivilege.IsElevated()) return true;
        NotifyUi(UiNoticeKind.Warning, WindowsOperationPrivilege.StandardBuildRequired);
        return false;
    }

    private bool _standaloneCompileOpen;

    private void OpenCompileOnly()
    {
        if (!CanNavigateInteractively() || IndependentUtilityOpen || !RequireRegularBuildWindow()) return;
        var selected = _profile.SnapshotForHealth();
        if (ExplicitCompileEntry is { } entry) selected.ApiProjectPath = entry;
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _deployment.CancelSourceInventoryPrefetch();
        _v345CleanupCancellation?.Cancel();
        _operationRunning = _standaloneCompileOpen = true;
        try
        {
            selected.BuildMode = "Fast Local Test";
            _healthMonitor.SubmitProfile(selected, sqlAdvisoryOnly: false);
            using var dialog = new UI.Pages.CompileOnlyForm(selected, _deployment, _runner);
            dialog.ShowDialog(this);
        }
        finally
        {
            _operationRunning = _standaloneCompileOpen = false;
            if (!IsDisposed && !Disposing) UpdateNavigationState();
        }
    }

    private void TryAppendCompileOutcomeLog(string message)
    {
        // A terminal diagnostic must not replace the status or original compile error.
        try { AppendLog(message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
    }

    private async Task RunDirectCompileOnlyAsync()
    {
        if (!CanNavigateInteractively() || !DirectCompileOnly || !RequireRegularBuildWindow()) return;
        using var baseline = BeginSelectedPerformanceBaseline("GUI Compile Only");
        baseline?.MarkPhase("Compile selection / preparation");
        // The source presenter has already identified the selected project.
        // On Review the service still validates its current path and existence.
        if (_pageIndex == 0 && ExplicitCompileEntry is null && !EnsureNavigationSourceReadiness()) return;
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _deployment.CancelSourceInventoryPrefetch();
        _v345CleanupCancellation?.Cancel();
        var selected = _profile.SnapshotForHealth();
        if (ExplicitCompileEntry is { } entry) selected.ApiProjectPath = entry;
        using var request = new CancellationTokenSource();
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        using var timer = new System.Windows.Forms.Timer { Interval = 500 };
        _deploymentCts = request;
        _operationRunning = true;
        try
        {
            ShowPage(7);
            _deployment.ResetPerformanceSnapshot();
            _deploymentElapsedText = "Elapsed: 00:00:00";
            _activity.Text = "Checking the selected source and build tool...";
            Interlocked.Exchange(ref _lastDeploymentLogStamp, System.Diagnostics.Stopwatch.GetTimestamp());
            SetDeploymentWork("Native compile / validation");
            SetDirectCompileStatus("COMPILE IN PROGRESS", Color.RoyalBlue);
            UpdateNavigationState();
            timer.Tick += (_, _) =>
            {
                _deploymentElapsedText = $"Elapsed: {stopwatch.Elapsed:hh\\:mm\\:ss}";
                _reviewView?.ShowElapsed(_deploymentElapsedText);
                RenderDeploymentWork();
            };
            timer.Start();
            var result = await Task.Run(() => _deployment.CompileOnlyAsync(selected,
                new StandardDotNetOptions(NormalizeDependencyMode(selected.DependencyResolutionMode),
                    selected.LocalBuildConfiguration), request.Token));
            baseline?.Complete(result.ValidationOnly ? "VALIDATION_ONLY" : "SUCCESS");
            SetDirectCompileStatus(result.ValidationOnly ? "VALIDATION PASSED — no compiler invoked" : "COMPILE PASSED — no deployment performed", Color.ForestGreen);
            _activity.Text = result.ValidationOnly ? "Static validation completed" : "Compile completed";
            _reviewView?.ShowWorkProgress(_activity.Text);
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 100;
        }
        catch (CompileRecoveryRequiredException ex)
        {
            baseline?.Complete("RECOVERY_REQUIRED");
            SetDirectCompileStatus("RECOVERY_REQUIRED — check build processes and outputs", Color.DarkOrange);
            TryAppendCompileOutcomeLog("[COMPILE] RECOVERY_REQUIRED: " + SecretRedactor.Redact(ex.Message));
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            baseline?.Complete("CANCELLED");
            SetDirectCompileStatus("COMPILE CANCELLED", Color.DarkOrange);
            _reviewView?.ShowWorkProgress("Compile cancelled");
            TryAppendCompileOutcomeLog("[COMPILE] Cancelled; no deployment or recovery operation was performed.");
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
        }
        catch (Exception ex)
        {
            baseline?.Complete("FAILED");
            var detail = SecretRedactor.Redact(ex.Message);
            SetDirectCompileStatus("COMPILE FAILED — see Log", Color.Firebrick);
            _reviewView?.ShowWorkProgress("Compile failed");
            TryAppendCompileOutcomeLog("[COMPILE] FAILED: " + detail);
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
            if (!IsDisposed && !Disposing) NotifyUi(UiNoticeKind.Error, detail);
        }
        finally
        {
            timer.Stop();
            stopwatch.Stop();
            _deploymentElapsedText = $"Elapsed: {stopwatch.Elapsed:hh\\:mm\\:ss}";
            _deploymentCts = null;
            _operationRunning = false;
            _deploymentUiWork = null;
            if (!IsDisposed && !Disposing)
            {
                _reviewView?.ShowElapsed(_deploymentElapsedText, _directCompileResultColor);
                _progress.AccessibleName = "Compile result; not a deployment result";
                UpdateNavigationState();
            }
            TryAppendCompileOutcomeLog("[COMPILE] Elapsed: " + stopwatch.Elapsed.ToString("c"));
        }
    }
}
