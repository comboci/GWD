using GenericWeb.DeploymentManager.Services;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.UI.Pages;
using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private BuildDependencyModes _dependencyModes = new();

    private void SelectBuildMode(string selected)
    {
        if (string.Equals(_profile.BuildMode, selected, StringComparison.Ordinal)) return;
        _deployment.CancelSourceInventoryPrefetch();
        _profile.BuildMode = selected;
        ApplyCurrentDependencyMode(_dependencyModes.ForBuild(selected));
    }

    private void ApplyCurrentDependencyMode(string selected)
    {
        _profile.DependencyResolutionMode = NormalizeDependencyMode(selected);
        _profile.OfflineBuild = _profile.DependencyResolutionMode == "Offline Only";
    }

    // One-operation/profile override. Global defaults are edited in the
    // separate Build Mode Policies dialog, never by loading a project.
    private void RememberExplicitDependencyMode(string selected) => ApplyCurrentDependencyMode(selected);

    private async Task OpenBuildDependencyPoliciesAsync()
    {
        if (!CanNavigateInteractively() || !DrainSettingsSaves()) return;
        using var form = new GwdForm { Text = "Dependency policies by build mode", Width = 700, Height = 410,
            MinimumSize = new Size(540, 340), StartPosition = FormStartPosition.CenterParent };
        GwdUi.ConfigureForm(form);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(16) };
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var grid = FormGrid();
        ComboBox Pick(string caption, string value)
        {
            var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
            choice.Items.AddRange(BuildDependencyModes.Choices.Cast<object>().ToArray());
            choice.SelectedItem = value;
            AddRow(grid, caption, choice);
            return choice;
        }
        var local = Pick("Compile Only", _dependencyModes.FastLocalTest);
        var direct = Pick("Direct IIS Publish", _dependencyModes.DirectIisPublish);
        var fast = Pick("Fast IIS Update", _dependencyModes.FastIisUpdate);
        var full = Pick("Full IIS Deploy", _dependencyModes.FullIisDeploy);
        AddRow(grid, "Prepared IIS Publish", new Label { Text = "Not applicable — no restore/build", AutoSize = true });
        AddRow(grid, "Behavior", new Label { AutoSize = true, MaximumSize = new Size(460, 0),
            Text = "Offline Only: no Internet restore. Hybrid: cache first, Internet if needed. Online: standard restore. Neutral: project/toolchain settings, no forced GWD cache or feed. Ordinary Direct uses Neutral by default. No saved Publish payload." });
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        scroll.Controls.Add(grid);
        var actions = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
        var save = new Button { Text = "Save policies", AutoSize = true, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var defaults = new Button { Text = "Restore defaults", AutoSize = true };
        defaults.Click += (_, _) => { var factory = new BuildDependencyModes(); local.SelectedItem = factory.FastLocalTest; direct.SelectedItem = factory.DirectIisPublish; fast.SelectedItem = factory.FastIisUpdate; full.SelectedItem = factory.FullIisDeploy; };
        actions.Controls.AddRange(new Control[] { save, cancel, defaults });
        layout.Controls.Add(scroll, 0, 0);
        layout.Controls.Add(actions, 0, 1);
        form.Controls.Add(layout);
        form.AcceptButton = save; form.CancelButton = cancel;
        GwdUi.StyleTree(form);
        if (form.ShowDialog(this) != DialogResult.OK || !CanNavigateInteractively()) return;
        var selected = new BuildDependencyModes(local.Text, fast.Text, full.Text, _dependencyModes.VisualStudioPrepared, direct.Text).Normalized();
        _pageActionRunning = true;
        try
        {
            UpdateNavigationState();
            await Task.Run(() => _appData.SaveBuildDependencyModes(selected));
            _dependencyModes = selected;
            // Global defaults affect new projects/build-mode selections, not the current override.
            InvalidateDependencyReadiness("Build dependency policy changed; readiness must be rechecked.");
            AppendLog("[DEPENDENCIES] Per-build-mode policies saved.");
        }
        catch (Exception ex) { MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Dependency policy not saved", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        finally
        {
            _pageActionRunning = false;
            if (!IsDisposed && !Disposing)
            {
                if (_pageIndex == _steps.Length - 1) BuildReviewPageRefresh();
                UpdateNavigationState();
            }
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
        return mode=="Neutral"?"Neutral — project/toolchain restore policy":mode == "Online" ? "Online — Internet restore allowed" : mode + " — offline readiness not verified";
    }

    private void RefreshDependencySummary()
    {
        if (IsDisposed || Disposing) return;
        var view = _content.Controls.OfType<DeploymentSourceView>().FirstOrDefault();
        if (view is not { IsDisposed: false, Disposing: false }) return;
        var summary = DependencySummaryText();
        if (view.DependencySummary.Text != summary) view.DependencySummary.Text = summary;
        view.DependencyPolicy.Enabled=DependencySourceBuild;
        var selected=NormalizeDependencyMode(_profile.DependencyResolutionMode);
        if(view.DependencyPolicy.SelectedItem as string!=selected)view.DependencyPolicy.SelectedItem=selected;
    }

    private void OpenManagerSettings(Form owner)
    {
        if (!CanNavigateInteractively() || !DrainSettingsSaves()) return;
        using var dialog = new SettingsForm(_appData);
        if (dialog.ShowDialog(owner) != DialogResult.OK) return;
        // Storage paths remain project-specific; the operation policy is global.
        _v345CleanupCancellation?.Cancel();
        RefreshSoftwareOperationPolicy();
        InvalidateDependencyReadiness("Software build settings changed.");
        InvalidateEnvironmentEvidence();
        if (_pageIndex == _steps.Length - 1) BuildReviewPageRefresh();
        UpdateNavigationState();
        AppendLog("Settings updated. Release output: " + _appData.GetManagerReleaseRoot());
        NotifyUi(UiNoticeKind.Info, "Settings saved.");
    }

    // One dependency owner shared by the menu and the compact source-page link.
    // Opening the dialog is read-only and never triggers a dependency or source scan.
    private void OpenDependencyCenter(int requestedAction = 0)
    {
        if (!CanNavigateInteractively()) return;
        using var window = new GwdForm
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
        mode.Items.AddRange(BuildDependencyModes.Choices.Cast<object>().ToArray());
        mode.SelectedItem = NormalizeDependencyMode(_profile.DependencyResolutionMode);
        var source = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Text = _profile.SourceFolder };
        var repository = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Text = _profile.DeploymentRepositoryFolder };
        var workspace = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, Text = _profile.WorkspaceRoot };
        var sync = new Button { Text = "Sync Missing Online Once", AutoSize = true };
        var test = new Button { Text = "Test Offline Build", AutoSize = true };
        var status = new TextBox { ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, Height = 110, Dock = DockStyle.Fill };
        var progress = new ProgressBar { Dock = DockStyle.Fill, Height = 20, Style = ProgressBarStyle.Marquee, Visible = false };
        var close = new Button { Text = "Close", AutoSize = true, MinimumSize = new Size(110, 36) };
        var initialMode = _profile.DependencyResolutionMode;
        CancellationTokenSource? active = null;
        AddRow(grid, "Selected source", source);
        AddRow(grid, "Build mode", new Label { Text = BuildDependencyModes.DisplayMode(_profile.BuildMode), AutoSize = true });
        AddRow(grid, "Dependency mode", mode);
        AddRow(grid, "Mode policy", new Label { AutoSize = true, MaximumSize = new Size(640, 0),
            Text = "Read-only project policy. Edit the override on Project Source and defaults in File > Settings. Offline Only never falls back to the Internet." });
        AddRow(grid, "Shared Dependency Repository", repository);
        AddRow(grid, "Stable Build Workspace", workspace);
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
            mode.Enabled = false; // The project override is edited only on Project Source.
            sync.Enabled = !running && DependencySourceBuild && _profile.DependencyResolutionMode is ("Offline Only" or "Hybrid") && !string.IsNullOrWhiteSpace(_profile.SourceFolder);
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
                        _profile.DependencyResolutionMode is ("Online" or "Neutral") ? "Offline readiness is not required." : _offlineDependenciesDetail);
            }
        }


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
                    var discovery=GenericSourceDiscovery.Inspect(folder,_profile.ApiProjectPath,ct);
                    if(!discovery.Ready||discovery.StartupProject is null)
                        throw new InvalidOperationException("Standalone technology packages use the selected dependency policy during package preparation. The legacy Core dependency-sync command is not qualified for this source.");
                    return (Project: discovery.StartupProject, Major: discovery.FrameworkMajor, Node: discovery.RequiresNode);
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
