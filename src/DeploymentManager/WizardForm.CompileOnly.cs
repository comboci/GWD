using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool DirectDotNetCompile => _profile.BuildMode == "Fast Local Test" && UsesModernDotNet;
    private (string Source, string Project, string Configuration)? _directCompileResultKey;
    private string _directCompileResult = "Ready to compile";
    private Color _directCompileResultColor = Color.DimGray;
    private (string Source, string Project, string Configuration) DirectCompileKey => (_profile.SourceFolder, _profile.ApiProjectPath, _profile.LocalBuildConfiguration);
    private string DirectCompileStatus => _directCompileResultKey == DirectCompileKey
        ? _directCompileResult : "Ready to compile";

    private void SetDirectCompileStatus(string text, Color color)
    {
        _directCompileResultKey = DirectCompileKey;
        _directCompileResult = text;
        _directCompileResultColor = color;
        _reviewView?.ShowStatus(text, color);
    }

    private async Task RunDirectDotNetCompileAsync()
    {
        if (!CanNavigateInteractively() || !DirectDotNetCompile) return;
        using var baseline = BeginSelectedPerformanceBaseline("GUI Compile Only");
        baseline?.MarkPhase("Compile selection / preparation");
        // The source presenter has already identified the selected project.
        // On Review the service still validates its current path and existence.
        if (_pageIndex == 0 && !EnsureNavigationSourceReadiness()) return;
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _deployment.CancelSourceInventoryPrefetch();
        _v345CleanupCancellation?.Cancel();
        var selected = _profile.SnapshotForHealth();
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
            _activity.Text = "Compiling selected .NET project...";
            Interlocked.Exchange(ref _lastDeploymentLogStamp, System.Diagnostics.Stopwatch.GetTimestamp());
            SetDeploymentWork("dotnet build");
            SetDirectCompileStatus("COMPILE IN PROGRESS", Color.RoyalBlue);
            UpdateNavigationState();
            timer.Tick += (_, _) =>
            {
                _deploymentElapsedText = $"Elapsed: {stopwatch.Elapsed:hh\\:mm\\:ss}";
                _reviewView?.ShowElapsed(_deploymentElapsedText);
                RenderDeploymentWork();
            };
            timer.Start();
            await Task.Run(() => _deployment.CompileSelectedDotNetOnlyAsync(selected, request.Token));
            baseline?.Complete("SUCCESS");
            SetDirectCompileStatus("COMPILE PASSED — no deployment performed", Color.ForestGreen);
            _activity.Text = "Compile completed";
            _reviewView?.ShowWorkProgress("Compile completed");
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 100;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            baseline?.Complete("CANCELLED");
            SetDirectCompileStatus("COMPILE CANCELLED", Color.DarkOrange);
            _reviewView?.ShowWorkProgress("Compile cancelled");
            AppendLog("[COMPILE] Cancelled; no deployment or recovery operation was performed.");
            _progress.Style = ProgressBarStyle.Continuous;
            _progress.Value = 0;
        }
        catch (Exception ex)
        {
            baseline?.Complete("FAILED");
            var detail = SecretRedactor.Redact(ex.Message);
            SetDirectCompileStatus("COMPILE FAILED — see Log", Color.Firebrick);
            _reviewView?.ShowWorkProgress("Compile failed");
            AppendLog("[COMPILE] FAILED: " + detail);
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
            AppendLog("[COMPILE] Elapsed: " + stopwatch.Elapsed.ToString("c"));
        }
    }
}
