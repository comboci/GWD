using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed class SettingsForm : GwdForm
{
    private readonly AppDataService _appData;
    private readonly DeploymentManagerSettings _settings;
    private readonly (string Release, string Repository, string Workspace) _initial;
    private readonly TextBox _releaseRoot = new() { Dock = DockStyle.Fill };
    private readonly TextBox _repository = new() { Dock = DockStyle.Fill };
    private readonly TextBox _workspace = new() { Dock = DockStyle.Fill };
    private readonly CheckBox _stableWorkspaceSync = new() { Text = "Stable Workspace Sync (includes workspace SHA256 verification)", AutoSize = true };
    private readonly CheckBox _extendedSourceVerification = new() { Text = "Extended Source Verification", AutoSize = true };
    private readonly CheckBox _automaticRecoveryBackup = new() { Text = "Automatic Recovery Backup (application and database)", AutoSize = true };
    private readonly CheckBox _advancedHealthCheck = new() { Text = "Advanced Health Check (HTTP and live release probes after ordinary deploy)", AutoSize = true };
    private readonly CheckBox _remoteVersionCheck = new() { Text = "Remote Version Check (selected application's current version)", AutoSize = true };
    private readonly CheckBox _sourceSnapshot = new() { Text = "Source Snapshot (isolated copy before build)", AutoSize = true };
    private readonly CheckBox _fullSha256Verification = new() { Text = "Full SHA256 Verification", AutoSize = true };
    private readonly CheckBox _extendedReleaseVerification = new() { Text = "Extended Release Verification", AutoSize = true };
    private readonly CheckBox _keepPreviousDeployment = new() { Text = "Keep Previous Deployment", AutoSize = true };
    private readonly CheckBox _automaticRollback = new() { Text = "Automatic Rollback", AutoSize = true };
    private readonly ComboBox _compileConfiguration = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    private readonly CheckBox _applicationBackup = new() { Text = "Back up application before deploy", AutoSize = true };
    private readonly NumericUpDown _keepCount = new() { Minimum = 1, Maximum = 20, Width = 80 };
    private readonly CheckBox _backgroundCleanup = new() { Text = "Background Cleanup After Success", AutoSize = true };
    private readonly CheckBox _cleanLocalArtifacts = new() { Text = "Automatically Clean Old Test Artifacts", AutoSize = true };
    private readonly ComboBox _testRetention = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
    private readonly CheckBox _cleanApplicationBackups = new() { Text = "Automatically clean expired application backups", AutoSize = true };
    private readonly NumericUpDown _backupRetention = new() { Minimum = 7, Maximum = 3650, Width = 80 };
    private readonly CheckBox _cleanPrevious = new() { Text = "Clean eligible older versioned deployment artifacts", AutoSize = true };

    public SettingsForm(AppDataService appData)
    {
        GwdUi.ConfigureForm(this);
        _appData = appData;
        Text = $"Deployment Manager Settings — {ProductInfo.DisplayVersion}";
        Width = 900;
        Height = 570;
        MinimumSize = new Size(560, 330);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;

        var status = appData.GetSettingsAccessStatus();
        _settings = appData.GetSettings();
        _releaseRoot.Text = string.IsNullOrWhiteSpace(_settings.ManagerReleaseRoot) ? appData.GetManagerReleaseRoot() : _settings.ManagerReleaseRoot;
        _repository.Text = appData.GetDeploymentRepositoryFolder();
        _workspace.Text = appData.GetWorkspaceRoot();
        _initial = (_releaseRoot.Text, _repository.Text, _workspace.Text);
        _stableWorkspaceSync.Checked = _settings.StableWorkspaceSync;
        _extendedSourceVerification.Checked = _settings.ExtendedSourceVerification;
        _automaticRecoveryBackup.Checked = _settings.AutomaticRecoveryBackup;
        _advancedHealthCheck.Checked = _settings.AdvancedHealthCheck;
        _remoteVersionCheck.Checked = _settings.RemoteVersionCheck;
        _sourceSnapshot.Checked = _settings.SourceSnapshot;
        _fullSha256Verification.Checked = _settings.FullSha256Verification;
        _extendedReleaseVerification.Checked = _settings.ExtendedReleaseVerification;
        _keepPreviousDeployment.Checked = _settings.KeepPreviousDeployment;
        _automaticRollback.Checked = _settings.EffectiveAutomaticRollback;
        var policy = _settings.BuildCleanup;
        _compileConfiguration.Items.AddRange(new object[] { "Release", "Debug" });
        _compileConfiguration.SelectedItem = policy.LocalBuildConfiguration;
        _applicationBackup.Checked = policy.CreateBackupBeforeDeployment;
        _keepCount.Value = policy.PreviousDeploymentRetentionCount;
        _backgroundCleanup.Checked = policy.BackgroundCleanupAfterSuccess;
        _cleanLocalArtifacts.Checked = policy.AutomaticallyCleanOldTestArtifacts;
        _testRetention.Items.AddRange(new object[] { 2, 3, 7 });
        _testRetention.SelectedItem = policy.TestArtifactRetentionDays;
        _cleanApplicationBackups.Checked = policy.AutomaticallyCleanExpiredApplicationBackups;
        _backupRetention.Value = policy.ApplicationBackupRetentionDays;
        _cleanPrevious.Checked = policy.CleanupPreviousDeployments;
        void RefreshPolicyControls()
        {
            _keepCount.Enabled = _keepPreviousDeployment.Checked;
            _automaticRollback.Enabled = _keepPreviousDeployment.Checked;
            if (!_keepPreviousDeployment.Checked) _automaticRollback.Checked = false;
            _cleanLocalArtifacts.Enabled = _cleanApplicationBackups.Enabled = _cleanPrevious.Enabled = _backgroundCleanup.Checked;
            _testRetention.Enabled = _backgroundCleanup.Checked && _cleanLocalArtifacts.Checked;
            _backupRetention.Enabled = _backgroundCleanup.Checked && _cleanApplicationBackups.Checked;
        }
        _backgroundCleanup.CheckedChanged += (_, _) => RefreshPolicyControls();
        _cleanLocalArtifacts.CheckedChanged += (_, _) => RefreshPolicyControls();
        _cleanApplicationBackups.CheckedChanged += (_, _) => RefreshPolicyControls();
        _keepPreviousDeployment.CheckedChanged += (_, _) => RefreshPolicyControls();
        RefreshPolicyControls();
        _sourceSnapshot.CheckedChanged += (_, _) => { if (_sourceSnapshot.Checked) _stableWorkspaceSync.Checked = false; };
        _stableWorkspaceSync.CheckedChanged += (_, _) => { if (_stableWorkspaceSync.Checked) _sourceSnapshot.Checked = false; };

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(18), ColumnCount = 1, RowCount = 3 };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(new Label
        {
            Text = "Paths below are persisted in settings.json. Build scripts read the Manager release/output folder, so no G:\\... path is hard-coded.",
            AutoSize = true,
            MaximumSize = new Size(820, 0),
            ForeColor = Color.DimGray
        }, 0, 0);

        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(0, 14, 0, 0) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        AddPathRow(grid, "Manager release/output folder", _releaseRoot, BrowseContext.ReleaseOutput);
        AddPathRow(grid, "Shared dependency / deployment repository", _repository, BrowseContext.Repository);
        AddPathRow(grid, "Stable build workspace", _workspace, BrowseContext.Workspace);
        AddFullRow(grid, new Label { Text = "Advanced Build & Deploy Protection", AutoSize = true, Padding = new Padding(0, 8, 0, 4) });
        AddFullRow(grid, _remoteVersionCheck);
        AddFullRow(grid, _stableWorkspaceSync);
        AddFullRow(grid, _extendedSourceVerification);
        AddFullRow(grid, _sourceSnapshot);
        AddFullRow(grid, _fullSha256Verification);
        AddFullRow(grid, _extendedReleaseVerification);
        AddFullRow(grid, _advancedHealthCheck);
        AddFullRow(grid, new Label { Text = "Advanced Health Check OFF reports runtime NOT_VERIFIED. Path safety, operation ownership, command success and protection of persistent data always apply. Automatic Rollback requires Keep Previous Deployment.", AutoSize = true, MaximumSize = new Size(770, 0), ForeColor = Color.DimGray });
        var tabs = new TabControl { Dock = DockStyle.Fill };
        void AddTab(string title, Control content)
        {
            var tab = new TabPage(title) { AutoScroll = true, Padding = new Padding(10) };
            tab.Controls.Add(content);
            tabs.TabPages.Add(tab);
        }
        TableLayoutPanel NewPolicyGrid()
        {
            var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(8) };
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            return table;
        }
        void PolicyRow(TableLayoutPanel table, string caption, Control input)
        {
            var row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(new Label { Text = caption, AutoSize = true, Padding = new Padding(0, 7, 4, 0) }, 0, row);
            table.Controls.Add(input, 1, row);
        }
        void Heading(TableLayoutPanel table, string title) =>
            AddFullRow(table, new Label { Text = title, Font = GwdUi.Section, AutoSize = true, Padding = new Padding(0, 10, 0, 4) });
        AddTab("Paths & Protection", grid);
        var build = NewPolicyGrid();
        Heading(build, "Compile Only");
        PolicyRow(build, "Local Build Configuration", _compileConfiguration);
        AddFullRow(build, new Label { Text = "Release is the default. Debug is optional. IIS publish continues to use Release.", AutoSize = true, MaximumSize = new Size(700, 0) });
        AddTab("Build", build);
        var backup = NewPolicyGrid();
        Heading(backup, "Backup");
        var minimal = new Button { Text = "Turn off all optional protection and cleanup", AutoSize = true };
        minimal.Click += (_, _) =>
        {
            // Apply only to the dialog until Save. Never delete backups, reset
            // recovery evidence or rewrite any project profile here.
            foreach (var option in new[] { _remoteVersionCheck, _stableWorkspaceSync, _extendedSourceVerification,
                _sourceSnapshot, _fullSha256Verification, _extendedReleaseVerification, _advancedHealthCheck,
                _applicationBackup, _automaticRecoveryBackup, _automaticRollback, _keepPreviousDeployment,
                _backgroundCleanup, _cleanLocalArtifacts, _cleanApplicationBackups, _cleanPrevious })
                option.Checked = false;
            RefreshPolicyControls();
        };
        AddFullRow(backup, minimal);
        AddFullRow(backup, new Label { Text = "Optional protections and automatic cleanup are OFF by default for new settings. Save applies these choices; manual backup and recovery tools remain available. Existing unresolved attempts and persistent data stay protected.", AutoSize = true, MaximumSize = new Size(720, 0), ForeColor = Color.DimGray });
        AddFullRow(backup, _applicationBackup);
        AddFullRow(backup, _automaticRecoveryBackup);
        AddFullRow(backup, _keepPreviousDeployment);
        PolicyRow(backup, "Previous deployment keep count", _keepCount);
        AddFullRow(backup, _automaticRollback);
        Heading(backup, "Cleanup");
        AddFullRow(backup, _backgroundCleanup);
        AddFullRow(backup, _cleanLocalArtifacts);
        PolicyRow(backup, "Test artifact retention (days)", _testRetention);
        AddFullRow(backup, _cleanApplicationBackups);
        PolicyRow(backup, "Application backup retention (days)", _backupRetention);
        AddFullRow(backup, _cleanPrevious);
        AddFullRow(backup, new Label { Text = "These policies apply to all projects. Only owned, eligible artifacts may be removed. Database backups, recovery points and unknown data are retained.", AutoSize = true, MaximumSize = new Size(700, 0) });
        var cleanupStatus = new Button { Text = "Cleanup status...", AutoSize = true };
        cleanupStatus.Click += async (_, _) =>
        {
            try
            {
                var report = await Task.Run(() => PostSuccessArtifactCleanup.ReadStatus(_appData.Root));
                if (IsDisposed || Disposing) return;
                using var dialog = new GwdForm { Text = "Background Cleanup status", Width = 850, Height = 560, StartPosition = FormStartPosition.CenterParent };
                dialog.Controls.Add(new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Text = report });
                dialog.ShowDialog(this);
            }
            catch (Exception ex) { if (!IsDisposed && !Disposing) MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Cleanup status unavailable"); }
        };
        AddFullRow(backup, cleanupStatus);
        AddTab("Backup & Cleanup", backup);
        root.Controls.Add(tabs, 0, 1);
        tabs.Enabled = status.Warning is null && !_settings.IsReadOnlyFallback;

        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var save = new Button { Text = "Save", Width = 110, Height = 36 };
        var cancel = new Button { Text = "Cancel", Width = 110, Height = 36 };
        save.Enabled = tabs.Enabled;
        save.Click += (_, _) => SaveAndClose();
        if (!tabs.Enabled)
        {
            var recovery = new Button { Text = "Preserve and reset…", AutoSize = true, Enabled = status.CanReset };
            recovery.Click += (_, _) => RecoverSettings();
            buttons.Controls.Add(recovery);
            tabs.Visible = false;
            root.Controls.Add(new Label
            {
                Text = status.Warning ?? "Settings changed while opening. Close and reopen to reload.",
                AutoSize = true,
                MaximumSize = new Size(760, 0)
            }, 0, 1);
        }
        cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        CancelButton = cancel; // Esc closes this modal.
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        root.Controls.Add(buttons, 0, 2);
        Controls.Add(root);
        GwdUi.StyleTree(this);
        GwdUi.ButtonStyle(save, primary: true);
    }

    private static void AddFullRow(TableLayoutPanel grid, Control control)
    {
        var row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(control, 0, row);
        grid.SetColumnSpan(control, 3);
    }

    private void AddPathRow(TableLayoutPanel grid, string label, TextBox text, BrowseContext context)
    {
        var row = grid.RowCount++;
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(new Label { Text = label, AutoSize = true, Padding = new Padding(0, 8, 8, 0) }, 0, row);
        text.Margin = new Padding(3, 4, 3, 8);
        grid.Controls.Add(text, 1, row);
        var browse = new Button { Text = "Browse...", AutoSize = true, Margin = new Padding(6, 3, 3, 8) };
        browse.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = label,
                SelectedPath = AppDataService.ResolveExistingFolder(text.Text) is { Length: > 0 } p ? p : _appData.GetLastBrowseFolder(context)
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            text.Text = dialog.SelectedPath;
            // Only a successful Save persists changes from this dialog.
        };
        grid.Controls.Add(browse, 2, row);
    }

    private void SaveAndClose()
    {
        try
        {
            string? Changed(string current, string initial) =>
                !string.IsNullOrWhiteSpace(current) && !string.Equals(current.Trim(), initial, StringComparison.Ordinal)
                    ? Path.GetFullPath(current.Trim()) : null;
            var release = Changed(_releaseRoot.Text, _initial.Release);
            var repository = Changed(_repository.Text, _initial.Repository);
            var workspace = Changed(_workspace.Text, _initial.Workspace);
            if (repository is not null || workspace is not null)
                DeploymentPathSafety.RequireSeparate(repository ?? _initial.Repository, workspace ?? _initial.Workspace);
            bool? sync = _stableWorkspaceSync.Checked != _settings.StableWorkspaceSync ? _stableWorkspaceSync.Checked : null;
            bool? extended = _extendedSourceVerification.Checked != _settings.ExtendedSourceVerification ? _extendedSourceVerification.Checked : null;
            bool? recovery = _automaticRecoveryBackup.Checked != _settings.AutomaticRecoveryBackup ? _automaticRecoveryBackup.Checked : null;
            bool? health = _advancedHealthCheck.Checked != _settings.AdvancedHealthCheck ? _advancedHealthCheck.Checked : null;
            bool? remote = _remoteVersionCheck.Checked != _settings.RemoteVersionCheck ? _remoteVersionCheck.Checked : null;
            bool? snapshot = _sourceSnapshot.Checked != _settings.SourceSnapshot ? _sourceSnapshot.Checked : null;
            bool? sha = _fullSha256Verification.Checked != _settings.FullSha256Verification ? _fullSha256Verification.Checked : null;
            bool? releaseVerification = _extendedReleaseVerification.Checked != _settings.ExtendedReleaseVerification ? _extendedReleaseVerification.Checked : null;
            bool? keep = _keepPreviousDeployment.Checked != _settings.KeepPreviousDeployment ? _keepPreviousDeployment.Checked : null;
            bool? rollback = _automaticRollback.Checked != _settings.AutomaticRollback ? _automaticRollback.Checked : null;
            var policy = new BuildCleanupPolicy(
                (string)_compileConfiguration.SelectedItem!, _cleanLocalArtifacts.Checked,
                (int)_testRetention.SelectedItem!, _backgroundCleanup.Checked, _applicationBackup.Checked,
                (int)_backupRetention.Value, _cleanApplicationBackups.Checked, (int)_keepCount.Value, _cleanPrevious.Checked);
            policy.Validate();
            if (release is not null || repository is not null || workspace is not null || sync is not null || extended is not null || recovery is not null || health is not null || remote is not null || snapshot is not null || sha is not null || releaseVerification is not null || keep is not null || rollback is not null || policy != _settings.BuildCleanup)
                _appData.SaveManagerPaths(_settings.Revision, release, repository, workspace, sync, extended, recovery, health,
                    remote, snapshot, sha, releaseVerification, keep, rollback, policy);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            InternalDiagnostics.Record(ex, "Settings form save");
            MessageBox.Show(this, ex.Message, "Could not save settings", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void RecoverSettings()
    {
        if (MessageBox.Show(this,
            "Create a new settings.json and preserve the existing malformed file unchanged in a separate backup? Remembered remote credentials will not be imported. Registry settings are not changed.",
            "Confirm settings recovery", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        try
        {
            var backup = _appData.PreserveAndResetCorruptSettings();
            MessageBox.Show(this, "Original preserved as " + Path.GetFileName(backup) + ". Reopen Settings to configure the new file.",
                "Recovery complete", MessageBoxButtons.OK, MessageBoxIcon.Information);
            DialogResult = DialogResult.Cancel;
            Close();
        }
        catch (Exception ex)
        {
            InternalDiagnostics.Record(new IOException("Settings recovery failed (" + ex.GetType().Name + ")."), "Settings recovery");
            MessageBox.Show(this, "Recovery did not complete. Do not remove the old file. Reopen Settings to check its current status.",
                "Recovery not completed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
