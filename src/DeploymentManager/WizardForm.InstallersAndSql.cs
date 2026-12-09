using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO.Compression;
using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private void BuildInstallersPage()
    {
        _pageTitle.Text = PrerequisiteUtilityOpen ? "Prerequisite Utility" : "Installers and runtimes";
        _pageDescription.Text = "Reuse local/cached installers whenever possible. If a download fails, open the official download page, download the file manually, then choose it here.";

        if (PrerequisiteUtilityOpen)
            _pageDescription.Text = "Check, download or install local SDK, Node/npm and hosting runtime on demand. No build or deployment starts here.";
        // Cache paths are located by the read-only background worker or an explicit selection.
        var sqlInstalled = _sqlInstances.Count > 0;
        var view = new UI.Pages.InstallerStageView(_profile.InstallerCacheFolder, CompatibleSqlVersions().Cast<object>().ToArray(),
            _profile.SqlExpressVersion, sqlInstalled, sqlInstalled ? InstalledSqlSummary() : string.Empty, showSqlPackage: !IndependentSqlWorkflow);
        var cacheText = view.CacheText;
        var browseCache = view.BrowseCache;
        var openCache = view.OpenCache;
        var sqlVersion = view.SqlVersion;
        var downloadAll = view.DownloadAll;
        var list = view.List;
        _content.Controls.Add(view);

        void RebuildCards()
        {
            if (list.IsDisposed) return;
            var oldScroll = list.AutoScrollPosition;
            list.SuspendLayout();
            try
            {
            var previous = list.Controls.Cast<Control>().ToArray();
            list.Controls.Clear();
            foreach (var card in previous) card.Dispose();
            var hostingPackage = _prereq.HostingBundle(_profile.TargetFrameworkMajor);
            var sdkPackage = _prereq.DotNetSdk(_profile.TargetFrameworkMajor);
            var nodePackage = _prereq.Node();
            var sqlPackage = _prereq.Sql(_profile.SqlExpressVersion);

            if(UsesModernDotNet)
            {
            list.Controls.Add(InstallerCard(hostingPackage, () => _profile.HostingBundleInstallerPath, x => _profile.HostingBundleInstallerPath = x,
                _hostingState, required: _profile.BuildMode != "Fast Local Test", installAction: async path =>
                {
                    if (!(await _environment.CheckIisAsync()).Installed) throw new InvalidOperationException("IIS must be installed first.");
                    await _prereq.InstallHostingBundleAsync(path);
                }));

            list.Controls.Add(InstallerCard(sdkPackage, () => _profile.DotNetSdkInstallerPath, x => _profile.DotNetSdkInstallerPath = x,
                _sdkState, required: _profile.BuildMode != "Prepared IIS Publish", installAction: async path =>
                {
                    await _prereq.InstallDotNetSdkAsync(path);
                }));

            }
            else
            {
                list.Controls.Add(new Label { AutoSize=true,MaximumSize=new Size(780,0),
                    Text=BrowserWorkflow?"Browser-only hosting: no .NET SDK or Hosting Bundle required. "+_hostingState.Detail:
                    "Classic ASP.NET runtime: "+_hostingState.Detail+" Build tools: "+_sdkState.Detail+" Install required Visual Studio Web Build Tools / Framework targeting pack manually if missing. Enable ASP.NET IIS features on the IIS page." });
            }

            if(UsesModernDotNet||_profile.RequiresNode)
            list.Controls.Add(InstallerCard(nodePackage, () => _profile.NodeInstallerPath, x => _profile.NodeInstallerPath = x,
                _nodeState, required: _profile.BuildMode != "Prepared IIS Publish" && _profile.RequiresNode, installAction: async path =>
                {
                    await _prereq.InstallNodeAsync(path);
                }));

            var sqlState = _sqlAdminConnectionVerified
                ? new PrerequisiteState(true, "Selected SQL endpoint is verified. No local SQL installer is required.")
                : _sqlInstances.Count > 0
                ? new PrerequisiteState(true, "Already Installed — " + InstalledSqlSummary() + ". No replacement SQL Server package is required.")
                : new PrerequisiteState(File.Exists(_profile.SqlInstallerPath), File.Exists(_profile.SqlInstallerPath) ? "Installer ready for the next step." : "SQL Server is missing; choose or download an installer.");
            if(DatabaseContract.NeedsSql(_profile) && !IndependentSqlWorkflow)
                list.Controls.Add(InstallerCard(sqlPackage, () => _profile.SqlInstallerPath, x => _profile.SqlInstallerPath = x,
                    sqlState, required: !_sqlAdminConnectionVerified && _sqlInstances.Count == 0, installAction: null, disableInstallerActionsWhenInstalled: true));
            }
            finally
            {
                list.ResumeLayout(true);
                list.AutoScrollPosition = new Point(-oldScroll.X, -oldScroll.Y);
            }
            UpdateNavigationState();
        }

        cacheText.TextChanged += (_, _) => { _profile.InstallerCacheFolder = cacheText.Text.Trim(); AutoLocateCachedInstallers(); RebuildCards(); };
        browseCache.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "Choose a reusable installer cache folder", SelectedPath = BrowseStartFolder(cacheText.Text, BrowseContext.Repository) };
            if (dialog.ShowDialog(this) == DialogResult.OK) { cacheText.Text = dialog.SelectedPath; RememberBrowseSelection(dialog.SelectedPath, BrowseContext.Repository); }
        };
        openCache.Click += (_, _) =>
        {
            Directory.CreateDirectory(_profile.InstallerCacheFolder);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_profile.InstallerCacheFolder) { UseShellExecute = true });
        };
        sqlVersion.SelectedIndexChanged += (_, _) =>
        {
            _profile.SqlExpressVersion = sqlVersion.SelectedItem?.ToString() ?? "SQL Server 2019 Express";
            _profile.SqlInstallerPath = _prereq.FindCached(_profile.InstallerCacheFolder, _prereq.Sql(_profile.SqlExpressVersion)) ?? string.Empty;
            RebuildCards();
        };
        view.RefreshTools.Click += async (_, _) => await BusyAsync(view.RefreshTools, async () =>
        {
            await RefreshRuntimeStatesAsync();
            RebuildCards();
        });
        downloadAll.Click += async (_, _) => await BusyAsync(downloadAll, async () =>
        {
            if (PrerequisiteUtilityOpen) await RefreshPrerequisiteUtilityAsync(force: false);
            else await RefreshRuntimeStatesAsync();
            var packages = new List<(InstallerDescriptor pkg, Func<string> get, Action<string> set, bool needed)> {
                (_prereq.HostingBundle(_profile.TargetFrameworkMajor), () => _profile.HostingBundleInstallerPath, x => _profile.HostingBundleInstallerPath=x, UsesModernDotNet&&_profile.BuildMode!="Fast Local Test"&&!_hostingState.Installed),
                (_prereq.DotNetSdk(_profile.TargetFrameworkMajor), () => _profile.DotNetSdkInstallerPath, x => _profile.DotNetSdkInstallerPath=x, UsesModernDotNet&&_profile.BuildMode != "Prepared IIS Publish" && !_sdkState.Installed),
                (_prereq.Node(), () => _profile.NodeInstallerPath, x => _profile.NodeInstallerPath=x, _profile.BuildMode != "Prepared IIS Publish" && _profile.RequiresNode && !_nodeState.Installed),
                (_prereq.Sql(_profile.SqlExpressVersion), () => _profile.SqlInstallerPath, x => _profile.SqlInstallerPath=x, !IndependentSqlWorkflow && DatabaseContract.NeedsSql(_profile) && !_sqlAdminConnectionVerified && _sqlInstances.Count==0)
            };
            foreach (var item in packages.Where(x => x.needed && !File.Exists(x.get())))
            {
                try { item.set(await DownloadPackageAsync(item.pkg)); }
                catch (Exception ex) { InternalDiagnostics.Record(ex, "Installer automatic download/browser fallback"); /* DownloadPackageAsync already offers browser fallback. */ }
            }
            RebuildCards();
        });

        RebuildCards();
        if (PrerequisiteUtilityOpen)
        {
            BeginInvoke(new Action(async () =>
            {
                if (view.IsDisposed || !PrerequisiteUtilityOpen || !CanNavigateInteractively()) return;
                await BusyAsync(view.RefreshTools, async () =>
                {
                    await RefreshPrerequisiteUtilityAsync(force: false);
                    RebuildCards();
                });
            }));
        }
        else if (_backgroundVerifyTask is null && CanNavigateInteractively() && !_autoDeployRunning)
            {
                var session = _projectSession;
                BeginInvoke(new Action(() => { if (IsCurrentProjectSession(session)) StartBackgroundVerificationIfReady(); }));
            }
    }

    private GroupBox InstallerCard(InstallerDescriptor package, Func<string> getPath, Action<string> setPath, PrerequisiteState state, bool required, Func<string, Task>? installAction, bool disableInstallerActionsWhenInstalled = false)
    {
        var box = new GroupBox { Text = required ? package.DisplayName + " — Required" : package.DisplayName + " — Optional", Width = 870, Height = 142, Padding = new Padding(12) };
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var status = new Label { Text = state.Detail, AutoSize = true, ForeColor = state.Installed ? Color.ForestGreen : (required ? Color.Firebrick : Color.DimGray), MaximumSize = new Size(820, 0) };
        var path = new TextBox { Text = getPath(), Dock = DockStyle.Fill, ReadOnly = true };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        var local = new Button { Text = "Use local file...", AutoSize = true };
        var download = new Button { Text = "Download", AutoSize = true };
        var official = new Button { Text = "Open official page", AutoSize = true };
        buttons.Controls.Add(local); buttons.Controls.Add(download); buttons.Controls.Add(official);
        if (disableInstallerActionsWhenInstalled && state.Installed)
            local.Enabled = download.Enabled = false;
        Button? install = null;
        if (installAction is not null)
        {
            install = new Button { Text = "Install", AutoSize = true, Enabled = File.Exists(getPath()) && !state.Installed };
            buttons.Controls.Add(install);
        }
        layout.Controls.Add(status, 0, 0); layout.Controls.Add(path, 0, 1); layout.Controls.Add(buttons, 0, 2);
        box.Controls.Add(layout);

        void UpdatePath(string value)
        {
            setPath(value);
            path.Text = value;
            if (install is not null) install.Enabled = File.Exists(value) && !state.Installed;
            UpdateNavigationState();
        }

        local.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog { Title = $"Select {package.DisplayName} installer", Filter = "Installer files (*.exe;*.msi)|*.exe;*.msi|All files (*.*)|*.*", InitialDirectory = BrowseStartFolder(getPath(), BrowseContext.Installer) };
            if (dialog.ShowDialog(this) == DialogResult.OK) { UpdatePath(dialog.FileName); RememberBrowseSelection(dialog.FileName, BrowseContext.Installer); }
        };
        download.Click += async (_, _) => await BusyAsync(download, async () => UpdatePath(await DownloadPackageAsync(package)));
        official.Click += (_, _) => _prereq.OpenOfficialPage(package.OfficialPageUrl);
        if (install is not null)
        {
            install.Click += async (_, _) => await BusyAsync(install, async () =>
            {
                // Discard readiness even if the installer fails after partially changing tools.
                _environment.InvalidateToolchainReadiness();
                await installAction!(getPath());
                MessageBox.Show(this, $"{package.DisplayName} installation completed. The wizard will re-check it.", "Installer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                await RefreshRuntimeStatesAsync();
                if (_pageIndex == 4) RebuildCurrentPage();
            });
        }
        GwdUi.StyleTree(box);
        return box;
    }

    private async Task<string> DownloadPackageAsync(InstallerDescriptor package)
    {
        try
        {
            Directory.CreateDirectory(_profile.InstallerCacheFolder);
            AppendLog($"Downloading {package.DisplayName} to {_profile.InstallerCacheFolder} ...");
            var progress = new Progress<int>(p => _progress.Value = Math.Clamp(p, 0, 100));
            var path = await _prereq.DownloadAsync(package, _profile.InstallerCacheFolder, progress);
            AppendLog($"Downloaded: {path}");
            return path;
        }
        catch (Exception ex)
        {
            AppendLog($"DOWNLOAD FAILED: {package.DisplayName}: {GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message)}");
            var answer = MessageBox.Show(this,
                $"The automatic download failed.\r\n\r\n{GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message)}\r\n\r\nOpen the official download page in your browser? After downloading, use 'Use local file...' to select the installer.",
                "Download failed", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (answer == DialogResult.Yes) _prereq.OpenOfficialPage(package.OfficialPageUrl);
            throw;
        }
        finally { _progress.Value = (int)Math.Round(((VisibleStageNumber(_pageIndex) - 1) / (double)(VisibleStageCount - 1)) * 100); }
    }

    private void AutoLocateCachedInstallers()
    {
        Directory.CreateDirectory(_profile.InstallerCacheFolder);
        if(UsesModernDotNet)
        {
            _profile.HostingBundleInstallerPath = ExistingOrCached(_profile.HostingBundleInstallerPath, _prereq.HostingBundle(_profile.TargetFrameworkMajor));
            _profile.DotNetSdkInstallerPath = ExistingOrCached(_profile.DotNetSdkInstallerPath, _prereq.DotNetSdk(_profile.TargetFrameworkMajor));
        }
        _profile.NodeInstallerPath = ExistingOrCached(_profile.NodeInstallerPath, _prereq.Node());
        if (!IndependentSqlWorkflow)
            _profile.SqlInstallerPath = ExistingOrCached(_profile.SqlInstallerPath, _prereq.Sql(_profile.SqlExpressVersion));
    }

    private string ExistingOrCached(string current, InstallerDescriptor package)
    {
        if (File.Exists(current)) return current;
        return _prereq.FindCached(_profile.InstallerCacheFolder, package) ?? string.Empty;
    }

    private async Task RefreshRuntimeStatesAsync()
    {
        if (PrerequisiteUtilityOpen)
        {
            await RefreshPrerequisiteUtilityAsync(force: true);
            return;
        }
        _environment.InvalidateToolchainReadiness();
        InvalidateEnvironmentEvidence();
        await ScanEnvironmentAsync();
    }

    private string InstalledSqlSummary()
    {
        return string.Join(", ", _sqlInstances.Select(x =>
        {
            var majorText = (x.ProductVersion ?? string.Empty).Split('.').FirstOrDefault();
            var product = int.TryParse(majorText, out var major) ? major switch
            {
                11 => "SQL Server 2012",
                12 => "SQL Server 2014",
                13 => "SQL Server 2016",
                14 => "SQL Server 2017",
                15 => "SQL Server 2019",
                16 => "SQL Server 2022",
                17 => "SQL Server 2025",
                _ => "SQL Server"
            } : "SQL Server";
            return $"{product} ({x.ServerName}, {x.ProductVersion})";
        }));
    }

    private bool _autoSelectedSqlInstance;

    private void BuildSqlPage()
    {
        var session = _projectSession;
        var sessionSql = _sql;
        if (_profile.DatabaseMode is DatabaseContract.Unknown or DatabaseContract.None or DatabaseContract.External)
        {
            BuildUnresolvedDatabasePage();
            return;
        }
        if (_profile.DatabaseMode == DatabaseContract.Local)
        {
            BuildLocalDatabasePage();
            return;
        }
        _pageTitle.Text = "SQL Server & Database";
        _pageDescription.Text = "Configure and verify SQL Server and the application database in one place. Healthy connections are verified automatically; repair and recovery tools remain available under troubleshooting.";
        
        // Display the actual selected source credential masked, without copying
        // it to a different target or writing it into the saved profile.
        string SourcePasswordSuggestion()
        {
            if (!FullDeploySqlStage || _profile.SqlCredentialConfigured) return _profile.SqlPassword;
            try
            {
                var declared = SqlDatabaseAdvisoryProbe.BuildConnection(_profile,
                    DatabaseContract.SelectedConnection(_profile), forProbe: false);
                return declared.IntegratedSecurity ? "" : declared.Password;
            }
            catch (Exception)
            { return ""; } // incomplete declaration stays editable; no cross-target credential copy
        }
        var initialPassword = SourcePasswordSuggestion();
        var recentSql = FullDeploySqlStage ? FullDeploySqlReady : _healthMonitor.HasRecentSuccessfulSql(TimeSpan.FromMinutes(10));
        var view = new UI.Pages.SqlConfigurationView(_sqlInstances.Cast<object>().ToArray(),
            _sqlInstances.FindIndex(x => string.Equals(x.ServerName, _profile.SqlInstance, StringComparison.OrdinalIgnoreCase)),
            _profile.SqlInstallerPath, _profile.UseWindowsAuthentication, _profile.SqlUserName, initialPassword,
            recentSql, recentSql ? (FullDeploySqlStage ? "Exact application connection verified" : _healthMonitor.Latest?.SqlDetail ?? "Not verified") : "Not verified",
            _profile.DatabaseName, FullDeploySqlStage ? FullDeploySqlReady : _databaseConnectionVerified);
        var body = view.Body;
        AddDatabaseTypeSelector(body);
        var existingRadio = view.ExistingRadio;
        var existing = view.Existing;
        var installRadio = view.InstallRadio;
        var installer = view.Installer;
        var browse = view.Browse;
        var instanceName = view.InstanceName;
        var install = view.Install;
        var rescan = view.Rescan;
        var diagnostics = view.Diagnostics;
        var refreshDiagnostics = view.RefreshDiagnostics;
        var repairConnectivity = view.RepairConnectivity;
        var windowsAuth = view.WindowsAuth;
        var sqlAuth = view.SqlAuth;
        var user = view.User;
        var password = view.Password;
        bool applyingPasswordSuggestion = false;
        var generate = view.Generate;
        var copy = view.Copy;
        var showPassword = view.ShowPassword;
        var resetSa = view.ResetSa;
        var emergency = view.Emergency;
        var test = view.Test;
        var verified = view.Verified;
        var databaseName = view.DatabaseName;
        var verifyDatabase = view.VerifyDatabase;
        var databaseState = view.DatabaseState;
        var catalogs=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=320};
        var listCatalogs=new Button{AutoSize=true,Text="List existing databases"};
        body.Controls.Add(Wrap(listCatalogs,catalogs));
        listCatalogs.Click+=async(_,_)=>await BusyAsync(listCatalogs,async()=>{
            var fingerprint=_sql.Connections.Fingerprint(_profile);
            var names=await _sql.ListUserDatabasesAsync(_profile.SnapshotForHealth());
            if(catalogs.IsDisposed || fingerprint!=_sql.Connections.Fingerprint(_profile))return;
            catalogs.Items.Clear();catalogs.Items.AddRange(names.Cast<object>().ToArray());
            if(names.Count>0)catalogs.DroppedDown=true;
        });
        catalogs.SelectionChangeCommitted+=(_,_)=>{
            if(catalogs.SelectedItem is not string name)return;
            _profile.DatabaseCreationPolicy=_profile.DatabaseCreationDirectory=_profile.DatabaseCreationName=_profile.DatabaseCreationInstance="";
            databaseName.Text=name;
        };
        var (invalidatePlacement, inspectPlacement) = AddSqlPlacementControls(body, view.DatabaseBox, databaseState);
        async Task RefreshFullSqlAsync(bool force)
        {
            verified.Text = databaseState.Text = "Checking selected application database...";
            verified.ForeColor = databaseState.ForeColor = Color.DarkOrange;
            var result = await RequestSqlAdvisoryAsync(force);
            if (body.IsDisposed || _pageIndex != 5) return;
            verified.Text = databaseState.Text = result is null ? "Not verified — retry Test" : SqlAdvisoryCaption(result) + ": " + result.Detail;
            verified.ForeColor = databaseState.ForeColor = SqlAdvisoryColor(result);
            UpdateStepIndicator();
            UpdateNavigationState();
        }
        var key = new TextBox { Name = "DatabaseConnectionKey", Text = _profile.ConnectionStringName, Width = 350 };
        var server = new TextBox { Name = "DatabaseServer", Text = _profile.SqlInstance, Width = 500 };
        bool applyingServer = false;
        void ShowServer(string endpoint)
        {
            applyingServer = true;
            try { server.Text = endpoint; }
            finally { applyingServer = false; }
        }
        var keyRow = Wrap(new Label { Text = "Connection string name", AutoSize = true }, key);
        var serverRow = Wrap(new Label { Text = "SQL server / instance", AutoSize = true }, server);
        body.Controls.Add(keyRow); body.Controls.SetChildIndex(keyRow, 1);
        body.Controls.Add(serverRow); body.Controls.SetChildIndex(serverRow, 2);
        // A remote SQL endpoint can be entered even when local inventory is empty.
        if (IsRemoteTarget || !string.IsNullOrWhiteSpace(server.Text))
        {
            existing.SelectedIndex = _sqlInstances.FindIndex(x => string.Equals(x.ServerName, server.Text, StringComparison.OrdinalIgnoreCase));
            existingRadio.Checked = true; installRadio.Checked = false;
        }
        var sqlVersion = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        sqlVersion.Items.AddRange(CompatibleSqlVersions().Cast<object>().ToArray());
        sqlVersion.SelectedItem = _profile.SqlExpressVersion;
        var download = new Button { Text = "Download SQL installer", AutoSize = true, Enabled = !IsRemoteTarget };
        body.Controls.Add(Wrap(sqlVersion, download));
        sqlVersion.SelectionChangeCommitted += (_, _) =>
        {
            _profile.SqlExpressVersion = sqlVersion.Text;
            _profile.SqlInstallerPath = installer.Text = _prereq.FindCached(_profile.InstallerCacheFolder, _prereq.Sql(_profile.SqlExpressVersion)) ?? "";
            UpdateNavigationState();
        };
        download.Click += async (_, _) => await BusyAsync(download, async () =>
        {
            if (IsRemoteTarget) return;
            _profile.SqlInstallerPath = installer.Text = await DownloadPackageAsync(_prereq.Sql(_profile.SqlExpressVersion));
        });
        key.TextChanged += (_, _) => { _profile.ConnectionStringName = key.Text.Trim(); if (FullDeploySqlStage) { ClearFullSqlPassword(); InvalidateSqlVerification(); } else UpdateNavigationState(); };
        databaseName.TextChanged += (_, _) => { _profile.DatabaseName = databaseName.Text.Trim(); invalidatePlacement(); databaseState.Text = "Not verified"; databaseState.ForeColor = Color.Firebrick; if (FullDeploySqlStage) { ClearFullSqlPassword(); InvalidateSqlVerification(); } else UpdateNavigationState(); };
        verifyDatabase.Click += async (_, _) => await BusyAsync(verifyDatabase, async () =>
        {
            if (FullDeploySqlStage) { await RefreshFullSqlAsync(force: true); return; }
            _sqlResetAttempted = false;
            try { await VerifySqlWithTimedRecoveryAsync(allowReset: !ClassicWorkflow && !_autoSelectedSqlInstance); }
            finally { if (!password.IsDisposed) password.Text = _profile.SqlPassword; }
            await inspectPlacement();
            UpdateStepIndicator(); UpdateNavigationState();
        });
        _content.Controls.Add(view);



        void ClearFullSqlPassword()
        {
            _profile.SqlPassword = "";
            _profile.SqlCredentialConfigured = false;
            // Re-evaluate only the effective source declaration for the new
            // selection. Displaying a suggestion does not make it an override.
            applyingPasswordSuggestion = true;
            try { password.Text = SourcePasswordSuggestion(); }
            finally { applyingPasswordSuggestion = false; }
        }
        void InvalidateSqlVerification()
        {
            invalidatePlacement();
            if (FullDeploySqlStage)
            {
                _profile.SqlFullDeployConnectionString = null;
                if (_sqlAdvisoryKey != CurrentSqlAdvisoryKey()) InvalidateSqlAdvisory();
                verified.Text = databaseState.Text = FullDeploySqlReady ? "Exact application connection verified" : "Not verified — use Test";
                verified.ForeColor = databaseState.ForeColor = FullDeploySqlReady ? Color.ForestGreen : Color.Firebrick;
                UpdateNavigationState();
                return;
            }
            var current = _sql.Connections.State(_profile);
            verified.Text = current.Detail;
            verified.ForeColor = current.Verified ? Color.ForestGreen : Color.Firebrick;
            UpdateNavigationState();
        }

        void SyncAuth()
        {
            var changed = _profile.UseWindowsAuthentication != windowsAuth.Checked;
            _profile.UseWindowsAuthentication = windowsAuth.Checked;
            if (changed && FullDeploySqlStage && !_profile.SqlCredentialConfigured)
            {
                applyingPasswordSuggestion = true;
                try { password.Text = SourcePasswordSuggestion(); }
                finally { applyingPasswordSuggestion = false; }
            }
            user.Enabled = password.Enabled = showPassword.Enabled = generate.Enabled = copy.Enabled = true;
            resetSa.Enabled = emergency.Enabled = !IsRemoteTarget && existingRadio.Checked && existing.SelectedItem is SqlInstanceInfo && SqlServerService.LocalSaRecoveryInstance(_profile.SqlInstance) is not null;
        }

        void SyncSelection()
        {
            existing.Enabled = server.Enabled = existingRadio.Checked;
            installRadio.Enabled = !IsRemoteTarget;
            installer.Enabled = browse.Enabled = instanceName.Enabled = install.Enabled = !IsRemoteTarget && installRadio.Checked;
            if (existingRadio.Checked && existing.SelectedItem is SqlInstanceInfo info)
            {
                var changed = !string.Equals(_profile.SqlInstance, info.ServerName, StringComparison.OrdinalIgnoreCase);
                _profile.SqlInstance = info.ServerName;
                if (changed) { _autoSelectedSqlInstance = true; ClearFullSqlPassword(); }
                ShowServer(info.ServerName);
            }
            if (installRadio.Checked && string.IsNullOrWhiteSpace(server.Text)) _profile.SqlInstance = string.Empty;
            var local = !IsRemoteTarget && existingRadio.Checked && existing.SelectedItem is SqlInstanceInfo && SqlServerService.LocalSaRecoveryInstance(_profile.SqlInstance) is not null;
            resetSa.Enabled = emergency.Enabled = repairConnectivity.Enabled = local;
            refreshDiagnostics.Enabled = existingRadio.Checked && !string.IsNullOrWhiteSpace(_profile.SqlInstance);
        }

        var sqlDiagnosticGeneration = 0;
        async Task RefreshDiagnosticsAsync()
        {
            var generation = ++sqlDiagnosticGeneration;
            var fingerprint = _sql.Connections.Fingerprint(_profile);
            if (string.IsNullOrWhiteSpace(_profile.SqlInstance))
            {
                diagnostics.Text = "Select an existing SQL Server instance first.";
                return;
            }
            diagnostics.Text = "Checking SQL Server...";
            try
            {
                var state = await _sql.DiagnoseAsync(_profile);
                if (!diagnostics.IsDisposed && generation == sqlDiagnosticGeneration &&
                    fingerprint == _sql.Connections.Fingerprint(_profile))
                    diagnostics.Text = state.ToDisplayText();
            }
            catch (OperationCanceledException) when (fingerprint != _sql.Connections.Fingerprint(_profile))
            {
                if (!diagnostics.IsDisposed && generation == sqlDiagnosticGeneration)
                    diagnostics.Text = "SQL configuration changed. Refresh diagnostics for the current configuration.";
            }
        }

        existingRadio.CheckedChanged += (_, _) => { SyncSelection(); InvalidateSqlVerification(); };
        installRadio.CheckedChanged += (_, _) => { if (installRadio.Checked) { existing.SelectedIndex = -1; ShowServer(""); _profile.SqlInstance = ""; _profile.SqlPassword = ""; password.Text = ""; _profile.SqlCredentialConfigured = false; } SyncSelection(); InvalidateSqlVerification(); };
        server.TextChanged += (_, _) =>
        {
            if (applyingServer) return;
            var endpoint = server.Text.Trim();
            var changed = !string.Equals(_profile.SqlInstance, endpoint, StringComparison.OrdinalIgnoreCase);
            _profile.SqlInstance = endpoint;
            if (changed) ClearFullSqlPassword();
            if (existing.SelectedItem is SqlInstanceInfo selected && !string.Equals(selected.ServerName, _profile.SqlInstance, StringComparison.OrdinalIgnoreCase)) existing.SelectedIndex = -1;
            _autoSelectedSqlInstance = false;
            InvalidateSqlVerification(); SyncAuth();
            repairConnectivity.Enabled = resetSa.Enabled;
            refreshDiagnostics.Enabled = existingRadio.Checked && !string.IsNullOrWhiteSpace(_profile.SqlInstance);
        };
        existing.SelectedIndexChanged += (_, _) =>
        {
            if (existing.SelectedItem is SqlInstanceInfo info)
            {
                var changed = !string.Equals(_profile.SqlInstance, info.ServerName, StringComparison.OrdinalIgnoreCase);
                _profile.SqlInstance = info.ServerName;
                if (changed) { _autoSelectedSqlInstance = true; ClearFullSqlPassword(); }
                ShowServer(info.ServerName);
            }
            InvalidateSqlVerification();
        };
        existing.SelectionChangeCommitted += (_, _) => { _autoSelectedSqlInstance = false; };
        windowsAuth.CheckedChanged += (_, _) => { SyncAuth(); InvalidateSqlVerification(); };
        sqlAuth.CheckedChanged += (_, _) => { SyncAuth(); InvalidateSqlVerification(); };
        user.TextChanged += (_, _) => { _profile.SqlUserName = user.Text.Trim(); if (FullDeploySqlStage) ClearFullSqlPassword(); InvalidateSqlVerification(); };
        password.TextChanged += (_, _) =>
        {
            if (applyingPasswordSuggestion) return;
            _profile.SqlPassword = password.Text;
            // An explicit edit (including clearing the field) must not be
            // silently replaced by the source password on the next check.
            if (FullDeploySqlStage) _profile.SqlCredentialConfigured = true;
            InvalidateSqlVerification();
        };
        showPassword.CheckedChanged += (_, _) => password.UseSystemPasswordChar = !showPassword.Checked;

        generate.Click += (_, _) =>
        {
            var generated = GenerateStrongPassword();
            password.Text = generated;
            _profile.SqlPassword = generated;
            // Full uses an explicit session candidate for its exact read-only
            // probe/reset path. Other workflows retain their unapplied-password
            // rule for legacy authentication fallback.
            _profile.SqlCredentialConfigured = FullDeploySqlStage;
            InvalidateSqlVerification();
            Clipboard.SetText(generated);
            MessageBox.Show(this, "A strong password was generated and copied to the clipboard.", "SQL password", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        copy.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(password.Text)) Clipboard.SetText(password.Text);
        };

        browse.Click += (_, _) =>
        {
            using var dialog = new OpenFileDialog
            {
                Title = "Select SQL Server Express bootstrapper or full setup.exe",
                Filter = "Executable (*.exe)|*.exe|All files (*.*)|*.*",
                InitialDirectory = BrowseStartFolder(installer.Text, BrowseContext.Installer)
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _profile.SqlInstallerPath = installer.Text = dialog.FileName;
                RememberBrowseSelection(dialog.FileName, BrowseContext.Installer);
                UpdateNavigationState();
            }
        };

        rescan.Click += async (_, _) => await BusyAsync(rescan, async () =>
        {
            var selected = _profile.SqlInstance;
            _sqlInstances = await _sql.DetectInstancesAsync();
            existing.Items.Clear();
            foreach (var item in _sqlInstances) existing.Items.Add(item);
            var match = _sqlInstances.FindIndex(x => string.Equals(x.ServerName, selected, StringComparison.OrdinalIgnoreCase));
            if (existing.Items.Count > 0)
            {
                existing.SelectedIndex = match >= 0 ? match : string.IsNullOrWhiteSpace(selected) && existing.Items.Count == 1 ? 0 : -1;
                existingRadio.Checked = true;
                if (existing.SelectedIndex < 0) { _profile.SqlInstance = selected; ShowServer(selected); }
            }
            SyncSelection();
            if (!string.IsNullOrWhiteSpace(_profile.SqlInstance))
                await RefreshDiagnosticsAsync();
        });

        refreshDiagnostics.Click += async (_, _) => await BusyAsync(refreshDiagnostics, RefreshDiagnosticsAsync);

        repairConnectivity.Click += async (_, _) => await BusyAsync(repairConnectivity, async () =>
        {
            if (string.IsNullOrWhiteSpace(_profile.SqlInstance))
                throw new InvalidOperationException("Select an existing SQL Server instance first.");
            if (IsRemoteTarget || existing.SelectedItem is not SqlInstanceInfo selected ||
                !string.Equals(selected.ServerName, _profile.SqlInstance, StringComparison.OrdinalIgnoreCase) ||
                SqlServerService.LocalSaRecoveryInstance(_profile.SqlInstance) is null)
                throw new InvalidOperationException("Local repair requires an explicitly selected local SQL instance.");
            AppendLog("Repairing selected local SQL service/TCP/Browser configuration...");
            await _sql.RepairLocalConnectivityAsync(_profile.SqlInstance, profile: _profile);
            await RefreshDiagnosticsAsync();
            InvalidateSqlVerification();
        });

        install.Click += async (_, _) => await BusyAsync(install, async () =>
        {
            if (IsRemoteTarget) throw new InvalidOperationException("Local SQL installation is not available for a remote IIS target.");
            if (!File.Exists(_profile.SqlInstallerPath))
                throw new InvalidOperationException("Choose or download a SQL Server installer first.");
            if (string.IsNullOrWhiteSpace(instanceName.Text))
                throw new InvalidOperationException("Instance name is required.");

            await _sql.InstallExpressFromFileAsync(_profile.SqlInstallerPath, instanceName.Text.Trim());
            _sqlInstances = await _sql.DetectInstancesAsync();
            existing.Items.Clear();
            foreach (var item in _sqlInstances) existing.Items.Add(item);
            var match = _sqlInstances.FirstOrDefault(x => x.ServerName.EndsWith("\\" + instanceName.Text.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                var item = existing.Items.Cast<object>().FirstOrDefault(x => x is SqlInstanceInfo i && i.ServerName == match.ServerName);
                if (item is not null) existing.SelectedItem = item;
                existingRadio.Checked = true;
                _profile.SqlInstance = match.ServerName;
            }
            else
            {
                // A failed exact match must not silently select a different database server.
                existing.SelectedIndex = -1;
                existingRadio.Checked = true;
                ShowServer("");
                _profile.SqlInstance = "";
                MessageBox.Show(this, "The requested SQL instance was not detected after installation. Re-scan and select the intended instance.", "SQL Server", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            SyncSelection();
        });

        resetSa.Click += async (_, _) => await BusyAsync(resetSa, async () =>
        {
            if (string.IsNullOrWhiteSpace(_profile.SqlInstance))
                throw new InvalidOperationException("Select an existing SQL Server instance first.");
            if (IsRemoteTarget || existing.SelectedItem is not SqlInstanceInfo selected ||
                !string.Equals(selected.ServerName, _profile.SqlInstance, StringComparison.OrdinalIgnoreCase) ||
                SqlServerService.LocalSaRecoveryInstance(_profile.SqlInstance) is null)
                throw new InvalidOperationException("SA reset requires an explicitly selected local SQL instance.");
            if (FullDeploySqlStage && MessageBox.Show(this,
                "Reset the selected local SQL Server sa password? Other applications using the current password may stop connecting. Continue?",
                "Confirm SQL password reset", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            var requestedPassword = password.Text;
            if (string.IsNullOrEmpty(requestedPassword))
                throw new InvalidOperationException("Enter the source or desired SA password, or click Generate first.");
            _profile.SqlUserName = "sa";
            user.Text = "sa";
            password.Text = requestedPassword;
            _profile.SqlPassword = requestedPassword;
            _profile.SqlCredentialConfigured = true;
            InvalidateSqlVerification();
            AppendLog("Testing Windows SQL sysadmin access, then configuring/enabling SQL login 'sa' (password is never written to the log)...");
            await _sql.ConfigureOrResetSaAsync(_profile.SqlInstance, _profile.SqlPassword);
            _profile.SqlCredentialConfigured = true;
            _profile.UseWindowsAuthentication = false;
            windowsAuth.Checked = false;
            sqlAuth.Checked = true;
            
            if (FullDeploySqlStage) { await RefreshFullSqlAsync(force: true); return; }
            await _sql.TestConnectionWithSafeFallbackAsync(_profile);
            _healthMonitor.ReportSqlSuccess(_sql.Connections.State(_profile).Detail, _profile);
            verified.Text = "Verified — sa login works";
            verified.ForeColor = Color.ForestGreen;
            await inspectPlacement();
            await RefreshDiagnosticsAsync();
            UpdateNavigationState();
        });

        emergency.Click += async (_, _) => await BusyAsync(emergency, async () =>
        {
            if (string.IsNullOrWhiteSpace(_profile.SqlInstance))
                throw new InvalidOperationException("Select an existing SQL Server instance first.");

            if (IsRemoteTarget || existing.SelectedItem is not SqlInstanceInfo selected ||
                !string.Equals(selected.ServerName, _profile.SqlInstance, StringComparison.OrdinalIgnoreCase) ||
                SqlServerService.LocalSaRecoveryInstance(_profile.SqlInstance) is null)
                throw new InvalidOperationException("Emergency recovery requires an explicitly selected local SQL instance.");
            var answer = MessageBox.Show(
                this,
                "Emergency recovery will temporarily stop the selected local SQL Server service, start it in restricted single-user mode, grant the current Windows account SQL sysadmin, reset/enable sa, and restart SQL normally.\r\n\r\nClose SSMS, Visual Studio database tools, and other SQL clients first. Continue?",
                "Emergency SQL recovery",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;

            var requestedPassword = password.Text;
            _profile.SqlUserName = "sa";
            user.Text = "sa";
            password.Text = requestedPassword;
            _profile.SqlPassword = requestedPassword;
            await _sql.EmergencyRecoverSqlAccessAsync(_profile.SqlInstance, _profile.SqlPassword);
            _profile.SqlCredentialConfigured = true;
            _profile.UseWindowsAuthentication = false;
            windowsAuth.Checked = false;
            sqlAuth.Checked = true;
            
            if (FullDeploySqlStage) { await RefreshFullSqlAsync(force: true); return; }
            await _sql.TestConnectionWithSafeFallbackAsync(_profile);
            _healthMonitor.ReportSqlSuccess("Emergency recovery completed; sa verified", _profile);
            verified.Text = "Verified — emergency recovery completed; sa works";
            verified.ForeColor = Color.ForestGreen;
            await inspectPlacement();
            await RefreshDiagnosticsAsync();
            UpdateNavigationState();
        });

        test.Click += async (_, _) => await BusyAsync(test, async () =>
        {
            if (string.IsNullOrWhiteSpace(_profile.SqlInstance))
                throw new InvalidOperationException("Select a SQL Server instance first.");
            // Full page edits are already synchronized. Do not convert an
            // unchanged source suggestion into a new credential fingerprint.
            if (FullDeploySqlStage) { await RefreshFullSqlAsync(force: true); return; }
            _profile.UseWindowsAuthentication = windowsAuth.Checked;
            _profile.SqlUserName = user.Text.Trim();
            _profile.SqlPassword = password.Text;
            _sqlResetAttempted = false;
            try { await VerifySqlWithTimedRecoveryAsync(allowReset: !ClassicWorkflow && !_autoSelectedSqlInstance); }
            finally { if (!password.IsDisposed) password.Text = _profile.SqlPassword; }
            
            _healthMonitor.ReportSqlSuccess(_sql.Connections.State(_profile).Detail, _profile);
            verified.Text = _sql.Connections.State(_profile).Detail;
            verified.ForeColor = Color.ForestGreen;
            await inspectPlacement();
            await RefreshDiagnosticsAsync();
            UpdateNavigationState();
        });

        SyncSelection();
        SyncAuth();

        if (!IsHandleCreated || _profile.BuildMode == "Fast Local Test") return;
        if (IsRemoteTarget)
        {
            // Remote SQL uses the explicitly selected endpoint, never local discovery.
            if (_sqlAdminConnectionVerified)
                BeginInvoke(async () => { if (IsCurrentProjectSession(session) && !body.IsDisposed && _pageIndex == 5 && CanNavigateInteractively()) await BusyAsync(test, inspectPlacement); });
            return;
        }
        BeginInvoke(async () =>
        {
            bool Current() => IsCurrentProjectSession(session) && !body.IsDisposed && !body.Disposing &&
                _pageIndex == 5 && CanNavigateInteractively();
            if (!Current()) return;
            try
            {
                await JoinBackgroundVerificationAsync(session.Token);
                if (!Current()) return;
                if (FullDeploySqlStage)
                {
                    var instances = await sessionSql.DetectInstancesAsync(session.Token);
                    if (!Current()) return;
                    _sqlInstances = instances;
                }
                else await ScanEnvironmentAsync(session.Token); // join current inventory
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { AppendProjectSessionLog(session, "[SQL] Inventory unavailable: " + SecretRedactor.Redact(ex.Message)); return; }
            if (!Current()) return;
            // The early page may be built before the source preflight inventory finishes.
            var selectedServer = _profile.SqlInstance;
            if (_sqlInstances.Count > 0)
            {
                existing.Items.Clear();
                existing.Items.AddRange(_sqlInstances.Cast<object>().ToArray());
                existing.SelectedIndex = _sqlInstances.FindIndex(x => string.Equals(x.ServerName, selectedServer, StringComparison.OrdinalIgnoreCase));
                if (existing.SelectedIndex < 0 && string.IsNullOrWhiteSpace(selectedServer) && existing.Items.Count == 1)
                    existing.SelectedIndex = 0;
                if (existing.SelectedIndex >= 0 || !string.IsNullOrWhiteSpace(selectedServer)) existingRadio.Checked = true;
                SyncSelection();
            }
            if (FullDeploySqlStage)
            {
                await BusyAsync(test, () => RefreshFullSqlAsync(force: false));
                return;
            }
            if (string.IsNullOrWhiteSpace(_profile.SqlInstance)) return;
            if (_sqlAdminConnectionVerified)
            {
                verified.Text = _sql.Connections.State(_profile).Detail;
                verified.ForeColor = Color.ForestGreen;
                await BusyAsync(test, inspectPlacement);
                UpdateNavigationState();
                return;
            }
            await BusyAsync(test, async () =>
            {
            try
            {
                verified.Text = "Testing automatically...";
                verified.ForeColor = Color.DarkOrange;
                _profile.UseWindowsAuthentication = windowsAuth.Checked;
                _profile.SqlUserName = user.Text.Trim();
                _profile.SqlPassword = password.Text;
                await _sql.TestConnectionWithSafeFallbackAsync(_profile);
                if (body.IsDisposed || _pageIndex != 5) return;
                await inspectPlacement();
                if (body.IsDisposed || _pageIndex != 5) return;
                UpdateStepIndicator();
                _healthMonitor.ReportSqlSuccess(_sql.Connections.State(_profile).Detail, _profile);
                verified.Text = _sql.Connections.State(_profile).Detail;
                verified.ForeColor = Color.ForestGreen;
                await RefreshDiagnosticsAsync();
            }
            catch (Exception ex)
            {
                
                if (body.IsDisposed || _pageIndex != 5) return;
                verified.Text = "Automatic test failed — use Test / recovery";
                verified.ForeColor = Color.Firebrick;
                AppendLog("[SQL] Automatic administrative connection test failed: " + GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message));
            }
            UpdateNavigationState();
            });
        });
    }

    private IEnumerable<string> CompatibleSqlVersions()
    {
        var windows = _environment.GetWindowsDescription();
        // Current supported shortlist for this tool. SQL Server 2019/2022 cover Windows 10/11 and Windows Server 2016-2025 in our intended environments.
        if (windows.Contains("Server 2016", StringComparison.OrdinalIgnoreCase)) return new[] { "SQL Server 2019 Express", "SQL Server 2022 Express" };
        return new[] { "SQL Server 2019 Express", "SQL Server 2022 Express" };
    }

    private void BuildDatabasePage()
    {
        var session = _projectSession;
        var sessionSql = _sql;
        var owner = _profile;
        _pageTitle.Text = "Database";
        _pageDescription.Text = "Verify the application database selected on the first page. This step verifies SQL Server administrative access; if the database does not yet exist, Deploy will create it automatically and wait until it is ONLINE.";
        
        var form = FormGrid();
        var server = new TextBox { Text = _profile.SqlInstance, Dock = DockStyle.Fill, ReadOnly = true };
        var database = new TextBox { Text = _profile.DatabaseName, Dock = DockStyle.Fill, ReadOnly = true };
        var auth = new TextBox { Text = _sql.Connections.State(_profile).Detail, Dock = DockStyle.Fill, ReadOnly = true };
        var test = new Button { Text = "Re-test SQL connection", AutoSize = true };
        var state = new Label { Text = "Not verified for this database step", AutoSize = true, ForeColor = Color.Firebrick, Padding = new Padding(8, 7, 0, 0) };
        AddRow(form, "SQL instance", server);
        AddRow(form, "Database name", database);
        AddRow(form, "Authentication", auth);
        AddRow(form, "", Wrap(test, state));
        _content.Controls.Add(form);

        database.TextChanged += (_, _) =>
        {
            _profile.DatabaseName = database.Text.Trim();
            
            state.Text = "Not verified for this database step";
            state.ForeColor = Color.Firebrick;
            UpdateNavigationState();
        };
        test.Click += async (_, _) => await BusyAsync(test, async () =>
        {
            await _sql.TestConnectionWithSafeFallbackAsync(_profile);
            
            state.Text = "SQL Server verified — database will be created automatically if missing";
            state.ForeColor = Color.ForestGreen;
            UpdateNavigationState();
        });

        BeginInvoke(async () =>
        {
            bool Current() => IsCurrentProjectSession(session) && ReferenceEquals(owner, _profile) &&
                !state.IsDisposed && _pageIndex == 6;
            if (!Current() || !CanNavigateInteractively() || string.IsNullOrWhiteSpace(owner.SqlInstance) ||
                string.IsNullOrWhiteSpace(owner.DatabaseName)) return;
            await BusyAsync(test, async () =>
            {
                try
                {
                    state.Text = "Testing automatically...";
                    state.ForeColor = Color.DarkOrange;
                    await sessionSql.TestConnectionWithSafeFallbackAsync(owner, session.Token);
                    if (!Current()) return;
                    state.Text = "SQL Server verified — database will be created automatically if missing";
                    state.ForeColor = Color.ForestGreen;
                }
                catch (Exception ex)
                {
                    if (!Current()) return;
                    state.Text = "Automatic test failed — use Re-test SQL connection";
                    state.ForeColor = Color.Firebrick;
                    AppendProjectSessionLog(session, "[DATABASE] Automatic SQL connection test failed: " + SecretRedactor.Redact(ex.Message));
                }
                if (Current()) UpdateNavigationState();
            });
        });
    }

}
