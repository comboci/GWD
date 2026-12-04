namespace GenericWeb.DeploymentManager.UI.Pages;

internal sealed record ReviewStageState(string BuildMode, string Summary, string Status,
    bool Backup, bool KeepPrevious, bool OperationRunning,
    string Activity, string Elapsed, Color ElapsedColor, double SplitRatio,
    int ApplicationBackupRetentionDays = 7, bool AutomaticallyCleanExpiredApplicationBackups = true);

internal sealed record ReviewStageActions(Action<double> TrackSplitRatio);

internal sealed class ReviewStageView : UserControl
{
    private readonly Control _sharedLog;
    private readonly Label _activity;
    private readonly Label _elapsed;
    private readonly Label _workProgress;
    private readonly Label _statusBanner;
    private ReviewStageActions? _actions;
    private readonly Color _defaultElapsedColor;

    internal ReviewStageView(ReviewStageState state, Control sharedLog)
    {
        _sharedLog = sharedLog;
        _defaultElapsedColor = GwdUi.HighContrast ? SystemColors.ControlText : Color.RoyalBlue;
        Dock = DockStyle.Fill;
        TabStop = false;
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var top = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, Padding = new Padding(0, 0, 0, 8) };
        top.Controls.Add(new Label { Text = "Deployment mode:", AutoSize = true, Padding = new Padding(0, 8, 8, 0), Font = GwdUi.Section });
        top.Controls.Add(new Label
        {
            Text = GenericWeb.DeploymentManager.Models.BuildDependencyModes.DisplayMode(state.BuildMode),
            AutoSize = true, Padding = new Padding(0, 8, 8, 0), Font = GwdUi.Section
        });
        top.Controls.Add(new Label
        {
            Text = BuildModeHelp(state.BuildMode), AutoSize = true, MaximumSize = new Size(720, 0),
            Padding = new Padding(12, 8, 0, 0)
        });

        if (state.BuildMode is not ("Fast Local Test" or "Direct IIS Publish" or "Prepared IIS Publish" or "Fast IIS Update")) top.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(900, 0), ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : Color.DimGray,
            Text = $"Software Settings — Application backup: {(state.Backup ? "ON" : "OFF")}; Keep Previous: {(state.KeepPrevious ? "ON" : "OFF")}; " +
                $"Backup retention: {state.ApplicationBackupRetentionDays} days; Expired backup cleanup: {(state.AutomaticallyCleanExpiredApplicationBackups ? "ON" : "OFF")}.",
            Padding = new Padding(8, 6, 4, 0)
        });
        root.Controls.Add(top, 0, 0);

        var recoveryWarning = state.Status.Contains("UNSUCCESSFUL", StringComparison.OrdinalIgnoreCase)
            || state.Status.Contains("RECOVERY FAILED", StringComparison.OrdinalIgnoreCase)
            || state.Status.Contains("INTERRUPTED", StringComparison.OrdinalIgnoreCase);
        _statusBanner = new Label { Name = "DeploymentStatusBanner", Text = state.Status, AutoSize = true, Padding = new Padding(8), Font = GwdUi.Section,
            ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : recoveryWarning ? Color.Firebrick :
                state.Status.Contains("SUCCESSFUL", StringComparison.OrdinalIgnoreCase) ? Color.ForestGreen : Color.DimGray };
        root.Controls.Add(_statusBanner, 0, 1);

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, FixedPanel = FixedPanel.None };
        var initialized = false;
        void InitializeSplit()
        {
            if (initialized || IsDisposed || Disposing || split.IsDisposed || split.Disposing || !split.IsHandleCreated ||
                split.Height <= split.Panel1MinSize + split.Panel2MinSize + split.SplitterWidth) return;
            var height = split.Height - split.SplitterWidth;
            split.SplitterDistance = Math.Clamp((int)(height * state.SplitRatio), split.Panel1MinSize, height - split.Panel2MinSize);
            initialized = true;
        }
        split.Resize += (_, _) => InitializeSplit();
        split.HandleCreated += (_, _) => InitializeSplit();
        split.SplitterMoved += (_, _) =>
        {
            if (initialized && split.Height > split.SplitterWidth)
                _actions?.TrackSplitRatio(Math.Clamp(split.SplitterDistance / (double)(split.Height - split.SplitterWidth), 0.1, 0.9));
        };

        var summary = new TextBox { Text = state.Summary, Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Both, WordWrap = false };
        split.Panel1.Controls.Add(summary);
        split.Panel2.Controls.Add(sharedLog);
        root.Controls.Add(split, 0, 2);
        _activity = new Label { Text = state.Activity, Dock = DockStyle.Fill, AutoEllipsis = true, Height = 32,
            Padding = new Padding(4, 6, 4, 0), Font = GwdUi.Small };
        root.Controls.Add(_activity, 0, 3);

        var commands = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight, WrapContents = true, Padding = new Padding(0, 8, 0, 0) };
        _elapsed = new Label { Text = state.Elapsed, AutoSize = true, Padding = new Padding(16, 6, 22, 0),
            ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : state.ElapsedColor, Font = GwdUi.Section };
        commands.Controls.Add(_elapsed);
        _workProgress = new Label { Name = "DeploymentWorkProgress", AutoSize = true, MaximumSize = new Size(720, 0),
            Padding = new Padding(12, 6, 8, 0), Text = state.OperationRunning ? "Preparing..." : "",
            ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : Color.DimGray };
        commands.Controls.Add(_workProgress);
        root.Controls.Add(commands, 0, 4);
        Controls.Add(root);
    }

    internal void Activate(ReviewStageActions actions)
    {
        if (!IsDisposed && !Disposing) _actions = actions;
    }

    internal void Deactivate() => _actions = null;

    internal void ShowActivity(string value)
    {
        if (!IsDisposed && !Disposing) _activity.Text = value;
    }

    internal void ShowStatus(string value, Color color)
    {
        if (IsDisposed || Disposing || _statusBanner.IsDisposed) return;
        _statusBanner.Text = value;
        _statusBanner.ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : color;
    }

    internal void ShowWorkProgress(string value)
    {
        if (!IsDisposed && !Disposing && !_workProgress.IsDisposed && _workProgress.Text != value)
            _workProgress.Text = value;
    }

    internal void ShowElapsed(string value, Color? color = null)
    {
        if (IsDisposed || Disposing) return;
        _elapsed.Text = value;
        _elapsed.ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : color ?? _defaultElapsedColor;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Deactivate();
            if (!_sharedLog.IsDisposed && _sharedLog.Parent is { } parent && Contains(_sharedLog))
                parent.Controls.Remove(_sharedLog);
        }
        base.Dispose(disposing);
    }

    private static string BuildModeHelp(string mode) => mode switch
    {
        "Direct IIS Publish" => "Standard Publish, copy / overwrite, discard temporary output. No automatic IIS or SQL management.",
        "Prepared IIS Publish" => "Copy the selected ready output, without Build or Publish.",
        "Fast IIS Update" => "Standard temporary publish and copy; differential transfer pending for modern .NET. Other technologies use Full.",
        "Full IIS Deploy" => "Complete Release publish and IIS deployment. Optional health and rollback behavior follows the selected protection settings.",
        "Fast Local Test" => "Incremental local compile only. No dotnet publish, IIS activation, hosted-file changes, or rollback preparation.",
        _ => "Build mode selected on the Project Source page is preserved."
    };
}
