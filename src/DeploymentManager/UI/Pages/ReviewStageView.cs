namespace GenericWeb.DeploymentManager.UI.Pages;

internal sealed record ReviewStageState(string BuildMode, string Summary, string Status,
    bool Backup, bool KeepPrevious, int KeepCount, bool OperationRunning,
    bool CanOpenTarget, string Activity, string Elapsed, Color ElapsedColor, string LogMode, double SplitRatio,
    int ApplicationBackupRetentionDays = 7, bool AutomaticallyCleanExpiredApplicationBackups = true);

internal sealed record ReviewStageActions(Func<int, string> ChangeBuildMode,
    Action<bool?, bool?, int?> ChangeProtection, Action<string> ChangeLogMode,
    Action<double> TrackSplitRatio, Action OpenSite, Action OpenFolder,
    Action<int?, bool?>? ChangeApplicationBackupRetention = null);

internal sealed class ReviewStageView : UserControl
{
    private readonly Control _sharedLog;
    private readonly Label _activity;
    private readonly Label _elapsed;
    private readonly Label _workProgress;
    private readonly Label _statusBanner;
    private ReviewStageActions? _actions;
    private readonly Color _defaultElapsedColor;
    internal Button ApplicationBackup { get; }
    internal Button ApplicationRestore { get; }
    internal Button BackupNow { get; }
    internal Button OpenRecoveryPoints { get; }
    internal Button RestoreDrill { get; }
    internal Button SqliteOnlineBackup { get; }
    internal Button SqliteOnlineRestore { get; }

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
        var sourceMode = state.BuildMode is "Fast Local Test" or "Fast IIS Update" or "Full IIS Deploy";
        var mode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260, Enabled = sourceMode && !state.OperationRunning };
        if (sourceMode)
        {
            mode.Items.AddRange(new object[] { "Compile Only (Default)", "Fast IIS Update", "Full IIS Deploy" });
            mode.SelectedIndex = state.BuildMode == "Full IIS Deploy" ? 2 : state.BuildMode == "Fast IIS Update" ? 1 : 0;
        }
        else
        {
            mode.Items.Add(GenericWeb.DeploymentManager.Models.BuildDependencyModes.DisplayMode(state.BuildMode));
            mode.SelectedIndex = 0;
        }
        var modeHelp = new Label { AutoSize = true, MaximumSize = new Size(720, 0), Padding = new Padding(12, 8, 0, 0),
            Text = sourceMode ? BuildModeHelp(mode.SelectedIndex) : "Prepared mode selected on the Source page is preserved; Review does not rewrite it." };
        top.Controls.Add(mode);
        top.Controls.Add(modeHelp);

        var protection = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Padding = new Padding(8, 2, 8, 2) };
        var backup = new CheckBox { Text = "Backup application before deploy", AutoSize = true, Checked = state.Backup, Enabled = !state.OperationRunning };
        var keep = new Label { Text = "Keep Previous Deployment: " + (state.KeepPrevious ? "ON" : "OFF"), AutoSize = true, Padding = new Padding(0, 4, 0, 0) };
        var count = new NumericUpDown { Minimum = 1, Maximum = 20, Value = Math.Clamp(state.KeepCount, 1, 20), Width = 55, Enabled = state.KeepPrevious && !state.OperationRunning };
        protection.Controls.Add(backup);
        protection.Controls.Add(keep);
        protection.Controls.Add(new Label { Text = "Keep count:", AutoSize = true, Padding = new Padding(8, 4, 0, 0) });
        protection.Controls.Add(count);
        protection.Controls.Add(new Label { Text = "File rollback does not restore database data. Recovery points are retained separately; restore drill creates a new copy.", AutoSize = true, MaximumSize = new Size(550, 0),
            ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : Color.DarkOrange });
        top.Controls.Add(protection);
        var retention = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Padding = new Padding(8, 2, 8, 2) };
        var retentionDays = new NumericUpDown { Minimum = 7, Maximum = 3650,
            Value = Math.Clamp(state.ApplicationBackupRetentionDays, 7, 3650), Width = 75, Enabled = !state.OperationRunning };
        var cleanExpiredBackups = new CheckBox { Text = "Automatically clean expired application backups", AutoSize = true,
            Checked = state.AutomaticallyCleanExpiredApplicationBackups, Enabled = !state.OperationRunning };
        retention.Controls.Add(new Label { Text = "Application backup retention (days):", AutoSize = true, Padding = new Padding(0, 4, 4, 0) });
        retention.Controls.Add(retentionDays);
        retention.Controls.Add(cleanExpiredBackups);
        retention.Controls.Add(new Label { Text = "Cleanup runs after success. Database backups, recovery points and backups without verified ownership are retained.",
            AutoSize = true, MaximumSize = new Size(650, 0), ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : Color.DimGray });
        top.Controls.Add(retention);
        var recoveryActions=new FlowLayoutPanel {AutoSize=true,WrapContents=true,Padding=new Padding(8,0,8,2)};
        ApplicationBackup = new Button { Text = "Back up application files", AutoSize = true, Enabled = !state.OperationRunning };
        ApplicationRestore = new Button { Text = "Restore application files", AutoSize = true, Enabled = !state.OperationRunning };
        BackupNow=new Button{Name="BackupNow",Text="Create recovery point now",AutoSize=true,Enabled=!state.OperationRunning};
        OpenRecoveryPoints=new Button{Name="OpenRecoveryPoints",Text="Open recovery points",AutoSize=true,Enabled=!state.OperationRunning};
        RestoreDrill=new Button{Name="RestoreDrill",Text="Restore to new test copy",AutoSize=true,Enabled=!state.OperationRunning};
        SqliteOnlineBackup=new Button{Name="SqliteOnlineBackup",Text="SQLite online backup (DB only)",AutoSize=true,Enabled=!state.OperationRunning,Visible=false};
        SqliteOnlineRestore=new Button{Name="SqliteOnlineRestore",Text="SQLite DB-only restore drill",AutoSize=true,Enabled=!state.OperationRunning,Visible=false};
        recoveryActions.Controls.AddRange(new Control[]{ApplicationBackup, ApplicationRestore, BackupNow,OpenRecoveryPoints,RestoreDrill,SqliteOnlineBackup,SqliteOnlineRestore});
        top.Controls.Add(recoveryActions);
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

        var footer = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, RowCount = 1, Padding = new Padding(0, 8, 0, 0) };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var logActions = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0) };
        var commands = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, Margin = new Padding(12, 0, 0, 0) };
        var logHeader = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        var modeFilter = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110, Enabled = !state.OperationRunning };
        modeFilter.Items.AddRange(new object[] { "Minimal", "Normal", "Verbose" });
        modeFilter.SelectedItem = state.LogMode;
        logHeader.Controls.Add(new Label { Text = "Log:", AutoSize = true, Padding = new Padding(0, 8, 6, 0) });
        logHeader.Controls.Add(modeFilter);
        logActions.Controls.Add(logHeader);
        var site = new LinkLabel { Text = "Open deployed site", AutoSize = true, Padding = new Padding(16, 6, 24, 6), Enabled = state.CanOpenTarget };
        var folder = new LinkLabel { Text = "Open hosted folder", AutoSize = true, Padding = new Padding(0, 6, 0, 6), Enabled = state.CanOpenTarget };
        logActions.Controls.Add(site);
        logActions.Controls.Add(folder);
        _elapsed = new Label { Text = state.Elapsed, AutoSize = true, Padding = new Padding(16, 6, 22, 0),
            ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : state.ElapsedColor, Font = GwdUi.Section };
        commands.Controls.Add(_elapsed);
        _workProgress = new Label { Name = "DeploymentWorkProgress", AutoSize = true, MaximumSize = new Size(720, 0),
            Padding = new Padding(12, 6, 8, 0), Text = state.OperationRunning ? "Preparing..." : "",
            ForeColor = GwdUi.HighContrast ? SystemColors.ControlText : Color.DimGray };
        commands.Controls.Add(_workProgress);
        footer.Controls.Add(logActions, 0, 0);
        footer.Controls.Add(commands, 1, 0);
        root.Controls.Add(footer, 0, 4);
        Controls.Add(root);

        mode.SelectedIndexChanged += (_, _) =>
        {
            if (!sourceMode || _actions is not { } actions) return;
            summary.Text = actions.ChangeBuildMode(mode.SelectedIndex);
            modeHelp.Text = BuildModeHelp(mode.SelectedIndex);
        };
        backup.CheckedChanged += (_, _) => _actions?.ChangeProtection(backup.Checked, null, null);
        count.ValueChanged += (_, _) => _actions?.ChangeProtection(null, null, (int)count.Value);
        retentionDays.ValueChanged += (_, _) => _actions?.ChangeApplicationBackupRetention?.Invoke((int)retentionDays.Value, null);
        cleanExpiredBackups.CheckedChanged += (_, _) => _actions?.ChangeApplicationBackupRetention?.Invoke(null, cleanExpiredBackups.Checked);
        modeFilter.SelectedIndexChanged += (_, _) =>
        {
            if (modeFilter.SelectedItem is string selected) _actions?.ChangeLogMode(selected);
        };
        site.LinkClicked += (_, _) => _actions?.OpenSite();
        folder.LinkClicked += (_, _) => _actions?.OpenFolder();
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

    private static string BuildModeHelp(int index) => index switch
    {
        1 => "Verified Fast IIS Update: reuse requires Offline Only, local Single Folder, backup and rollback retention, and a valid previous artifact. Otherwise a fresh Full IIS publish runs automatically. IIS and recovery checks always apply.",
        2 => "Complete Release publish and IIS deployment. Optional health and rollback behavior follows the selected protection settings.",
        _ => "Incremental local compile only. No dotnet publish, IIS activation, hosted-file changes, or rollback preparation."
    };
}
