using System.Text.Json;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    // Deliberately session-only and off by default. No added probes or raw Binlog.
    private bool _capturePerformanceBaseline;
    private OperationPerformanceReport? _lastPerformanceBaseline;

    private OperationPerformanceBaseline? BeginSelectedPerformanceBaseline(string operation)
        => !_capturePerformanceBaseline ? null : OperationPerformanceBaseline.Begin(operation, report =>
        {
            _lastPerformanceBaseline = report;
            AppendLog($"[PERF BASELINE] {report.Outcome}; operation={report.WallMilliseconds / 1000:F3}s; observed runner wall={report.ObservedRunnerWallMilliseconds / 1000:F3}s; dotnet build={report.DotNetBuildProcesses}; publish={report.DotNetPublishProcesses}. Log > Copy last performance baseline.");
        });

    private void AddPerformanceBaselineMenu(ToolStripMenuItem logMenu)
    {
        logMenu.DropDownItems.Add(new ToolStripSeparator());
        var capture = new ToolStripMenuItem("Capture performance baseline (session only)") { CheckOnClick = false };
        capture.Click += (_, _) =>
        {
            if (!CanNavigateInteractively()) return;
            _capturePerformanceBaseline = !_capturePerformanceBaseline;
            capture.Checked = _capturePerformanceBaseline;
        };
        var copy = new ToolStripMenuItem("Copy last performance baseline");
        copy.Click += (_, _) =>
        {
            if (_lastPerformanceBaseline is not { } report) return;
            try
            {
                Clipboard.SetText(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Performance report", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        logMenu.DropDownItems.Add(capture);
        logMenu.DropDownItems.Add(copy);
        logMenu.DropDownOpening += (_, _) =>
        {
            capture.Checked = _capturePerformanceBaseline;
            capture.Enabled = CanNavigateInteractively();
            copy.Enabled = _lastPerformanceBaseline is not null;
        };
    }
}
