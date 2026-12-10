using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed class BuildPerformanceForm : GwdForm
{
    public BuildPerformanceForm(BuildPerformanceTrace trace)
    {
        Text = $"Build Performance — {ProductInfo.DisplayVersion}";
        Width = 1050;
        Height = 720;
        MinimumSize = new Size(820, 560);
        StartPosition = FormStartPosition.CenterParent;
        GwdUi.ConfigureForm(this);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };
        Font = GwdUi.BodyCompact;

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, Padding = new Padding(14) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new Label
        {
            AutoSize = true,
            Font = GwdUi.DialogHeading,
            Text = $"Build Performance  |  {trace.BuildMode}  |  Total {BuildPerformanceTrace.FormatElapsed(trace.TotalElapsed)}\r\n" +
                   $"Dependency Mode: {trace.DependencyMode}   Started: {trace.StartedAt:yyyy-MM-dd HH:mm:ss}\r\n" +
                   $"Build tool runner total (not C# time): {trace.BuildCommandMilliseconds / 1000:F3}s | Publish: {trace.DotNetPublishMilliseconds / 1000:F3}s | Build: {trace.DotNetBuildMilliseconds / 1000:F3}s\r\n" +
                   $"To SUCCESS: {BuildPerformanceTrace.FormatObservedSeconds(trace.OperationToSuccessMilliseconds)} | Outside build: {BuildPerformanceTrace.FormatObservedSeconds(trace.OutsideBuildMilliseconds)}\r\n" +
                   "Background Cleanup is timed separately; see cleanup receipts and logs."
        };
        root.Controls.Add(header, 0, 0);

        var grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            RowHeadersVisible = false
        };
        grid.Columns.Add("Stage", "Stage");
        grid.Columns.Add("Time", "Time");
        grid.Columns.Add("Percent", "% of Build");
        grid.Columns.Add("Status", "Status");
        grid.Columns.Add("Detail", "Detail");
        grid.Columns[0].FillWeight = 170;
        grid.Columns[1].FillWeight = 75;
        grid.Columns[2].FillWeight = 60;
        grid.Columns[3].FillWeight = 60;
        grid.Columns[4].FillWeight = 260;

        var totalMs = Math.Max(1, trace.TotalElapsed.TotalMilliseconds);
        foreach (var stage in trace.Stages.OrderByDescending(x => x.Elapsed))
        {
            var pct = stage.Skipped ? 0 : stage.Elapsed.TotalMilliseconds / totalMs * 100.0;
            grid.Rows.Add(stage.Name, BuildPerformanceTrace.FormatElapsed(stage.Elapsed), stage.Skipped ? "-" : $"{pct:0.0}%", stage.Status, stage.Detail);
        }
        root.Controls.Add(grid, 0, 1);

        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
        var close = new Button { Text = "Close", Width = 110, Height = 36 };
        close.Click += (_, _) => Close();
        var copy = new Button { Text = "Copy Report", Width = 125, Height = 36 };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(trace.ToPlainText());
                MessageBox.Show(this, "Performance report copied. You can paste it directly into ChatGPT.", "Copied", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message), "Copy failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        buttons.Controls.Add(close);
        buttons.Controls.Add(copy);
        root.Controls.Add(buttons, 0, 2);
        Controls.Add(root);
        GwdUi.StyleTree(this);
    }
}
