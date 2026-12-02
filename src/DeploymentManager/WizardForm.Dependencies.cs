using GenericWeb.DeploymentManager.Services;
using GenericWeb.DeploymentManager.UI.Pages;
using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private string _generalDependencyMode = "Hybrid";

    private void SelectBuildMode(string selected)
    {
        if (string.Equals(_profile.BuildMode, selected, StringComparison.Ordinal)) return;
        _profile.BuildMode = selected;
        // Switching build modes selects its default, not a global preference write.
        // An explicit choice in Dependencies still overrides this selection.
        _profile.DependencyResolutionMode = selected == "Fast IIS Update" ? "Offline Only" : _generalDependencyMode;
        _profile.OfflineBuild = _profile.DependencyResolutionMode == "Offline Only";
    }

    private void RememberExplicitDependencyMode(string selected)
    {
        _profile.DependencyResolutionMode = selected;
        _profile.OfflineBuild = selected == "Offline Only";
        // A Fast session's offline/online override must not change the ordinary default.
        if (_profile.BuildMode != "Fast IIS Update")
        {
            _generalDependencyMode = selected;
            SaveDependencyMode(selected);
        }
    }

    private bool DependencySourceBuild => !string.Equals(_profile.BuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase);

    private void InvalidateDependencyReadiness(string detail)
    {
        _offlineDependenciesReady = false;
        _offlineDependenciesDetail = detail;
        RefreshDependencySummary();
    }

    private string DependencySummaryText()
    {
        if (!DependencySourceBuild) return "Not required — prepared publish";
        var mode = NormalizeDependencyMode(_profile.DependencyResolutionMode);
        if (_dependencySyncRunning) return mode + " — operation running";
        if (_offlineDependenciesReady) return mode + " — offline repository ready";
        return mode == "Online" ? "Online — Internet restore allowed" : mode + " — offline readiness not verified";
    }

    private void RefreshDependencySummary()
    {
        if (IsDisposed || Disposing) return;
        var view = _content.Controls.OfType<DeploymentSourceView>().FirstOrDefault();
        if (view is not { IsDisposed: false, Disposing: false }) return;
        var summary = DependencySummaryText();
        if (view.DependencySummary.Text != summary) view.DependencySummary.Text = summary;
    }

    private void OpenManagerSettings(Form owner)
    {
        if (!CanNavigateInteractively() || !DrainSettingsSaves()) return;
        using var dialog = new SettingsForm(_appData);
        if (dialog.ShowDialog(owner) != DialogResult.OK) return;
        var before = (_profile.DeploymentRepositoryFolder, _profile.WorkspaceRoot);
        _profile.DeploymentRepositoryFolder = _appData.GetDeploymentRepositoryFolder();
        _profile.WorkspaceRoot = _appData.GetWorkspaceRoot();
        if (before != (_profile.DeploymentRepositoryFolder, _profile.WorkspaceRoot))
        {
            _profile.InstallerCacheFolder = Path.Combine(_profile.DeploymentRepositoryFolder, "Installers");
            InvalidateDependencyReadiness("Repository or workspace changed; readiness must be checked again.");
            if (_pageIndex == 4) RebuildCurrentPage();
            else if (_pageIndex == _steps.Length - 1) BuildReviewPageRefresh();
        }
        AppendLog("Settings updated. Release output: " + _appData.GetManagerReleaseRoot());
        NotifyUi(UiNoticeKind.Info, "Settings saved.");
        RefreshDependencySummary();
    }

    // One dependency owner shared by the menu and the compact source-page link.
    // Opening the dialog is read-only and never triggers a dependency or source scan.
    private void OpenDependencyCenter(int requestedAction = 0)
    {
        if (!CanNavigateInteractively()) return;
        using var window = new Form
        {
            Text = "Dependencies — " + ProductInfo.DisplayVersion, Width = 900, Height = 530,
            MinimumSize = new Size(480, 340), StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = true
        };
        GwdUi.ConfigureForm(window);
        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(12) };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var grid = FormGrid();
        var mode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
        mode.Items.AddRange(new object[] { "Offline Only", "Hybrid", "Online" });
        mode.SelectedItem = NormalizeDependencyMode(_profile.DependencyResolutionMode);
        var source = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Text = _profile.SourceFolder };
        var repository = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Text = _profile.DeploymentRepositoryFolder };
        var workspace = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Text = _profile.WorkspaceRoot };
        var paths = new Button { Text = "Edit repository / workspace...", AutoSize = true };
        var sync = new Button { Text = "Sync Missing Online Once", AutoSize = true };
        var test = new Button { Text = "Test Offline Build", AutoSize = true };
        var status = new TextBox { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Height = 110, Dock = DockStyle.Fill };
        var progress = new ProgressBar { Dock = DockStyle.Fill, Height = 20, Style = ProgressBarStyle.Marquee, Visible = false };
        var close = new Button { Text = "Close", AutoSize = true, MinimumSize = new Size(110, 36) };
        var initialMode = _profile.DependencyResolutionMode;
        CancellationTokenSource? active = null;
        AddRow(grid, "Selected source", source);
        AddRow(grid, "Build mode", new Label { Text = _profile.BuildMode, AutoSize = true });
        AddRow(grid, "Dependency mode", mode);
        AddRow(grid, "Mode policy", new Label { AutoSize = true, MaximumSize = new Size(640, 0),
            Text = _profile.BuildMode == "Fast IIS Update"
                ? "Fast IIS Update defaults to Offline Only. Manual selection overrides it for this build mode; no automatic Internet fallback."
                : "Normal default: Hybrid (local repository/cache first). Explicit normal choices are remembered." });
        AddRow(grid, "Shared Dependency Repository", repository);
        AddRow(grid, "Stable Build Workspace", workspace);
        AddRow(grid, "Persistent paths", paths);
        AddRow(grid, "Dependency actions", Wrap(sync, test));
        AddRow(grid, "Dependency status", status);
        AddRow(grid, "Dependency sync", progress);
        scroll.Controls.Add(grid);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(close);
        shell.Controls.Add(scroll, 0, 0);
        shell.Controls.Add(buttons, 0, 1);
        window.Controls.Add(shell);
        GwdUi.StyleTree(window);

        void RefreshControls()
        {
            if (window.IsDisposed || window.Disposing) return;
            var running = active is not null;
            mode.Enabled = DependencySourceBuild && !running;
            paths.Enabled = !running;
            sync.Enabled = !running && DependencySourceBuild && _profile.DependencyResolutionMode != "Online" && !string.IsNullOrWhiteSpace(_profile.SourceFolder);
            test.Enabled = !running && DependencySourceBuild && _profile.DependencyResolutionMode == "Offline Only" && !string.IsNullOrWhiteSpace(_profile.SourceFolder);
            repository.Text = _profile.DeploymentRepositoryFolder;
            workspace.Text = _profile.WorkspaceRoot;
            progress.Visible = running;
            close.Text = running ? "Cancel operation" : "Close";
            close.Enabled = active?.IsCancellationRequested != true;
            if (!running)
            {
                status.Text = DependencySummaryText() + Environment.NewLine +
                    (_offlineDependenciesReady ? _offlineDependenciesDetail :
                        !DependencySourceBuild ? "Package restore and sync are bypassed." :
                        _profile.DependencyResolutionMode == "Online" ? "Offline readiness is not required." : _offlineDependenciesDetail);
            }
        }

        mode.SelectedIndexChanged += (_, _) =>
        {
            if (active is not null || !DependencySourceBuild) return;
            var selected = NormalizeDependencyMode(mode.SelectedItem?.ToString());
            if (selected == _profile.DependencyResolutionMode) return;
            RememberExplicitDependencyMode(selected);
            InvalidateDependencyReadiness("Dependency mode changed; readiness must be checked again.");
            RefreshControls();
            RefreshDependencySummary();
        };
        paths.Click += (_, _) => { OpenManagerSettings(window); RefreshControls(); };

        async Task RunDependencyAsync(bool synchronize)
        {
            if (!CanNavigateInteractively() || active is not null || !DependencySourceBuild ||
                (synchronize ? !sync.Enabled : !test.Enabled)) return;
            CancelBackgroundVerification();
            using var request = new CancellationTokenSource();
            active = request;
            var ct = request.Token;
            _dependencySyncRunning = true;
            _offlineDependenciesReady = false;
            _offlineDependenciesDetail = "Operation running.";
            UpdateNavigationState();
            RefreshControls();
            status.Text = synchronize ? "Checking and downloading missing NuGet/npm dependencies..." : "Testing restore with online package sources disabled...";
            _activity.Text = status.Text;
            var tag = synchronize ? "[ONLINE-ONCE]" : "[OFFLINE-TEST]";
            try
            {
                var folder = _profile.SourceFolder;
                if (string.IsNullOrWhiteSpace(_profile.DeploymentRepositoryFolder))
                    throw new InvalidOperationException("Select a persistent Shared Dependency Repository first.");
                // No filesystem discovery, package restore or recursive cache
                // size polling runs on the WinForms message pump.
                var found = await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!Directory.Exists(folder)) throw new InvalidOperationException("Select a valid source folder first.");
                    var project = _environment.DetectApiProject(folder) ?? throw new InvalidOperationException("No ASP.NET Core Web .csproj was found under the selected source folder.");
                    return (Project: project, Major: _environment.DetectTargetFrameworkMajor(project),
                        Node: _environment.DetectNodeRequirement(folder, project));
                }, ct);
                ct.ThrowIfCancellationRequested();
                _profile.ApiProjectPath = found.Project;
                _profile.TargetFrameworkMajor = found.Major;
                _profile.RequiresNode = found.Node;
                AppendLog(tag + " Operator requested dependency operation.");
                var result = synchronize
                    ? await Task.Run(() => _deployment.PrepareOfflinePackageAsync(_profile, ct), ct)
                    : await Task.Run(() => _deployment.ValidateOfflinePackageAsync(_profile, ct), ct);
                ct.ThrowIfCancellationRequested();
                _offlineDependenciesReady = result.Ok;
                _offlineDependenciesDetail = SecretRedactor.Redact(result.Detail);
                AppendLog(tag + (result.Ok ? " COMPLETE — repository ready." : " INCOMPLETE — ") + _offlineDependenciesDetail);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _offlineDependenciesReady = false;
                _offlineDependenciesDetail = "Cancelled; readiness must be checked again.";
                AppendLog(tag + " Cancelled.");
            }
            catch (Exception ex)
            {
                _offlineDependenciesReady = false;
                _offlineDependenciesDetail = SecretRedactor.Redact(ex.Message);
                AppendLog(tag + " FAILED: " + _offlineDependenciesDetail);
                InternalDiagnostics.Record(ex, "Dependency center operation");
            }
            finally
            {
                active = null;
                _dependencySyncRunning = false;
                if (!IsDisposed && !Disposing)
                {
                    _activity.Text = _offlineDependenciesReady ? "Offline repository ready." : _offlineDependenciesDetail;
                    UpdateNavigationState();
                    RefreshControls();
                }
            }
        }
        sync.Click += async (_, _) => await RunDependencyAsync(true);
        test.Click += async (_, _) => await RunDependencyAsync(false);
        close.Click += (_, _) =>
        {
            if (active is null) window.Close();
            else { active.Cancel(); close.Enabled = false; status.Text = "Cancelling..."; }
        };
        window.FormClosing += (_, e) =>
        {
            if (active is null) return;
            e.Cancel = true;
            active.Cancel();
            close.Enabled = false;
            status.Text = "Cancelling...";
        };
        RefreshControls();
        window.Shown += (_, _) =>
        {
            if (requestedAction == 1 && sync.Enabled) sync.Focus();
            else if (requestedAction == 2 && test.Enabled) test.Focus();
        };
        window.ShowDialog(this);
        if (_pageIndex == _steps.Length - 1 && initialMode != _profile.DependencyResolutionMode)
            BuildReviewPageRefresh();
        RefreshDependencySummary();
        FlushDeferredSettingsSaves();
    }
}
