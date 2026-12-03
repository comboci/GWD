using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using GenericWeb.DeploymentManager.UI.Pages;
using static GenericWeb.DeploymentManager.UI.Controls.StatusCardUi;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private sealed record IisSiteChoice(IisSiteInfo Site, IisPortSafety.Binding Binding)
    {
        public override string ToString() => Binding.Port == 0 ? $"{Site.Name} — add HTTP binding" : $"{Site.Name} — HTTP {Binding.Ip}:{Binding.Port}:{Binding.Host}";
    }

    private void BuildIisPage()
    {
        _pageTitle.Text = "IIS Web Server";
        _pageDescription.Text = BrowserWorkflow
            ?"Browser hosting uses No Managed Code / Integrated. Full IIS Deploy can prepare a new dedicated target after verified build and confirmation; existing pools are never converted."
            :ClassicWorkflow?"Classic ASP.NET uses CLR v4.0 / Integrated / x64 / ApplicationPoolIdentity. Set an application-owned dynamic Health Path (e.g. /Default.aspx or /health). Use existing database and external persistent storage only. Prepare an empty target here if needed; Full IIS Deploy also supports confirmed first installation."
            :"Detect/enable IIS and manage dedicated sites. Full IIS Deploy can create a new dedicated target after verified build and explicit confirmation; existing sites and pools remain unchanged.";
        var view = new IisManagementView(_iisState.Installed, _iisState.Detail, _profile.UseDefaultIisWebsite,
            _profile.HttpPort, _profile.HostHeader, _profile.HealthPath, _profile.HostingRoot, _profile.SiteName, _profile.AppPoolName);
        const string manualTarget = "Enter site name / create if missing";
        const string newTarget = "Create a new dedicated site";
        const string existingTarget = "Existing site in profile";
        view.TargetIp.Text = _profile.IisBindingIp;
        view.Authentication.SelectedItem = _profile.IisAuthenticationMode;
        view.SiteChoices.Items.Add(manualTarget);
        view.SiteChoices.Items.Add(newTarget);
        if (_profile.IisSiteSelection == "Existing") view.SiteChoices.Items.Add(existingTarget);
        view.SiteChoices.SelectedItem = _profile.IisSiteSelection switch { "New" => newTarget, "Existing" => existingTarget, _ => manualTarget };
        view.SiteChoices.Enabled = !IsRemoteTarget;
        view.ApplySettings.Visible = false;
        var install = view.Install;
        var refresh = view.RefreshButton;
        var advanced = view.Advanced;
        var recoveryReview = view.RecoveryReview;
        var management = view.Management;
        var refreshSites = view.RefreshSites;
        var startSites = view.StartSites;
        var stopSites = view.StopSites;
        var removeSites = view.RemoveSites;
        var lastIisCheck = view.LastIisCheck;
        var grid = view.Grid;
        var startPool = view.StartPool;
        var stopPool = view.StopPool;
        var recyclePool = view.RecyclePool;
        var deletePool = view.DeletePool;
        var poolGrid = view.PoolGrid;
        var targetPort = view.TargetPort;
        var targetHost = view.TargetHost;
        var targetHealth = view.TargetHealth;
        var status = view.Status;
        // Initialize captured state before registering handlers that call local functions.
        CancellationTokenSource? portRequest=null;
        IisPortSafety.Result? portEvidence=null;
        bool blink=false;
        CancellationTokenSource? inventoryRequest = null;
        view.EnableClassicFeatures.Visible=view.PrepareClassicTarget.Visible=ClassicWorkflow;
        view.EnableClassicFeatures.Enabled=view.PrepareClassicTarget.Enabled=ClassicWorkflow&&!IsRemoteTarget;
        view.EnableClassicFeatures.Click+=async(_,_)=>await BusyAsync(view.EnableClassicFeatures,async()=>
        {
            if(IsRemoteTarget||!ClassicWorkflow)throw new InvalidOperationException("Classic feature setup requires local detected classic ASP.NET.");
            if(MessageBox.Show(this,"Enable ASP.NET v4 IIS Windows features on this computer? This changes Windows components; no application or database will be deployed.","Confirm classic IIS features",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            await Task.Run(()=>_deployment.EnableClassicIisFeaturesAsync());
            await RefreshIisStatus();
        });
        view.PrepareClassicTarget.Click+=async(_,_)=>await BusyAsync(view.PrepareClassicTarget,async()=>
        {
            if(IsRemoteTarget||!ClassicWorkflow)throw new InvalidOperationException("Empty classic target preparation requires a local classic project.");
            var snapshot=_profile.SnapshotForHealth();
            snapshot.BuildMode="Full IIS Deploy";
            var target=await Task.Run(()=>_deployment.PlanInitialIisTargetAsync(snapshot,prepareClassicOnly:true));
            if(MessageBox.Show(this,$"Create an empty stopped CLR v4 website '{target.Site}' and app pool '{target.Pool}' at {target.Root}, HTTP {target.Ip}:{target.Port}:{target.Host}, authentication {target.Authentication}? No application is deployed or autostart enabled. Existing IIS objects are not changed.","Confirm empty classic IIS target",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            await Task.Run(()=>_deployment.PrepareClassicEmptyTargetAsync(snapshot,target));
            _profile.IisSiteSelection = "Existing";
            AppendLog("[IIS] Classic empty target prepared (NOT DEPLOYED).");
            await RefreshIisStatus();
            if(advanced.Checked)await LoadSites();
        });
        recoveryReview.Click += async (_, _) =>
        {
            if (_operationRunning || _autoDeployRunning || _dependencySyncRunning) return;
            using var dialog = new Form { Text = "Review previous deployment", Width = 680, Height = 260, StartPosition = FormStartPosition.CenterParent };
            GwdUi.ConfigureForm(dialog);
            var layout = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoScroll = true, Padding = new Padding(12) };
            var explanation = new Label { AutoSize = true, MaximumSize = new Size(620, 0), Text = "Enter the prior resolved attempt ID from the diagnostic report. Independently verify the database and backup before confirming. IIS, HTTP, API and frontend identity will be checked again. Unresolved journals remain blocked." };
            var owner = new TextBox { Width = 580 };
            var verified = new CheckBox { AutoSize = true, Text = "I verified the database and backup/recovery evidence." };
            var confirm = new Button { Text = "Verify and archive markers", AutoSize = true, DialogResult = DialogResult.OK };
            layout.Controls.AddRange(new Control[] { explanation, owner, verified, confirm });
            dialog.Controls.Add(layout);
            layout.ClientSizeChanged += (_, _) =>
            {
                var width = Math.Max(140, layout.ClientSize.Width - layout.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 8);
                explanation.MaximumSize = verified.MaximumSize = new Size(width, 0);
                owner.Width = Math.Min(UI.Controls.ResponsiveLayout.Pixels(dialog, 580), width);
            };
            if (dialog.ShowDialog(this) != DialogResult.OK || !verified.Checked || string.IsNullOrWhiteSpace(owner.Text)) return;
            _operationRunning = true;
            recoveryReview.Enabled = false;
            UpdateNavigationState();
            try
            {
                await _deployment.ReviewResolvedDeploymentAsync(_profile, owner.Text.Trim());
                AppendLog("[RECOVERY] Verified prior resolved deployment; markers archived. Retry Auto Deploy.");
                MessageBox.Show(this, "Recovery markers archived. Retry Auto Deploy.", "Recovery review", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex) { AppendLog("[RECOVERY] " + ex.Message); MessageBox.Show(this, ex.Message, "Recovery review blocked", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { _operationRunning = false; recoveryReview.Enabled = true; UpdateNavigationState(); }
        };
        var portTimer = new System.Windows.Forms.Timer { Interval=900 };
        var portPoll = new System.Windows.Forms.Timer { Interval=6000 };
        void RenderPort()
        {
            if(view.IsDisposed||status.IsDisposed||portEvidence is null)return;
            UpdateStatusCard(status,"IIS / HTTP port "+_profile.HttpPort,portEvidence.Detail,!portEvidence.BlocksDeployment);
            if(status.Controls["StatusText"] is Label label)
            {
                label.Text=portEvidence.BlocksDeployment?(portEvidence.Conflict?"PORT CONFLICT":"PORT CHECK BLOCKED"):portEvidence.Potential?"PORT WARNING":"● Ready";
                label.ForeColor=portEvidence.BlocksDeployment?(blink?Color.Firebrick:Color.DarkRed):portEvidence.Potential?Color.DarkOrange:Color.ForestGreen;
            }
        }
        async Task CheckPortAsync()
        {
            portRequest?.Cancel();
            var request=new CancellationTokenSource();portRequest=request;
            var profile=_profile.SnapshotForHealth();
            try
            {
                var evidence=await Task.Run(()=>new IisPortSafety(_runner).InspectAsync(profile,request.Token),request.Token);
                if(!ReferenceEquals(request,portRequest)||request.IsCancellationRequested||view.IsDisposed||_pageIndex!=3||
                    profile.IisBindingIp!=_profile.IisBindingIp||profile.HttpPort!=_profile.HttpPort||profile.HostHeader!=_profile.HostHeader||profile.SiteName!=_profile.SiteName||profile.AppPoolName!=_profile.AppPoolName)return;
                portEvidence=evidence;RenderPort();
            }
            catch(OperationCanceledException)when(request.IsCancellationRequested){}
            catch(Exception ex)
            {
                if(ReferenceEquals(request,portRequest)&&!view.IsDisposed){portEvidence=new(true,false,true,"Port inventory unavailable: "+SecretRedactor.Redact(ex.Message));RenderPort();}
            }
            finally{if(ReferenceEquals(request,portRequest))portRequest=null;request.Dispose();}
        }
        portTimer.Tick+=(_,_)=>{blink=!blink;if(portEvidence?.BlocksDeployment==true)RenderPort();};
        portPoll.Tick+=async(_,_)=>{if(portRequest is null&&!view.IsDisposed&&_pageIndex==3&&(portEvidence is null||portEvidence.BlocksDeployment||portEvidence.Potential))await CheckPortAsync();};
        view.Disposed+=(_,_)=>{portRequest?.Cancel();portTimer.Stop();portTimer.Dispose();portPoll.Stop();portPoll.Dispose();};
        async Task EditIisIdentityAsync()
        {
            var site=view.TargetSite.Text.Trim();var pool=view.TargetPool.Text.Trim();
            if(site==_profile.SiteName&&pool==_profile.AppPoolName)return;
            _profile.SiteName=site;_profile.AppPoolName=pool;
            InvalidateEnvironmentEvidence();UpdateNavigationState();await CheckPortAsync();
        }
        view.TargetSite.TextChanged+=async(_,_)=>await EditIisIdentityAsync();
        view.TargetPool.TextChanged+=async(_,_)=>await EditIisIdentityAsync();
        targetPort.ValueChanged += async (_, _) => { _profile.HttpPort = _profile.UseDefaultIisWebsite ? 80 : (int)targetPort.Value; UpdateNavigationState();await CheckPortAsync(); };
        targetHost.TextChanged += async (_, _) => { _profile.HostHeader = _profile.UseDefaultIisWebsite ? string.Empty : targetHost.Text.Trim();await CheckPortAsync(); };
        view.TargetRoot.TextChanged += (_, _) => { _profile.HostingRoot = view.TargetRoot.Text.Trim(); UpdateNavigationState(); };
        view.TargetIp.TextChanged += async (_, _) => { _profile.IisBindingIp = view.TargetIp.Text.Trim(); await CheckPortAsync(); };
        view.Authentication.SelectedIndexChanged += (_, _) => { _profile.IisAuthenticationMode = (string)view.Authentication.SelectedItem!; _healthMonitor.SubmitProfile(_profile); };
        view.SiteChoices.SelectionChangeCommitted += (_, _) =>
        {
            if (view.SiteChoices.SelectedItem is not IisSiteChoice choice)
            {
                _profile.IisSiteSelection = Equals(view.SiteChoices.SelectedItem, existingTarget) ? "Existing" : Equals(view.SiteChoices.SelectedItem, newTarget) ? "New" : "By name";
                if (_profile.IisSiteSelection == "New")
                {
                    _profile.UseDefaultIisWebsite = false;
                    targetPort.Enabled = targetHost.Enabled = view.TargetIp.Enabled = true;
                    view.TargetRoot.ReadOnly = false;
                }
                UpdateNavigationState();
                view.ApplySettings.Visible = false;
                return;
            }
            _profile.IisSiteSelection = "Existing";
            _profile.UseDefaultIisWebsite = false;
            targetPort.Enabled = targetHost.Enabled = view.TargetIp.Enabled = true;
            view.TargetRoot.ReadOnly = false;
            view.TargetSite.Text = choice.Site.Name;
            view.TargetPool.Text = choice.Site.AppPool;
            view.TargetRoot.Text = Environment.ExpandEnvironmentVariables(choice.Site.PhysicalPath);
            if (choice.Binding.Port > 0)
            {
                targetHost.Text = choice.Binding.Host;
                targetPort.Value = choice.Binding.Port;
                view.TargetIp.Text = choice.Binding.Ip;
            }
            else view.TargetIp.Text = "*";
            view.Authentication.SelectedItem = "Preserve";
            view.ApplySettings.Visible = true;
            UpdateNavigationState();
        };
        view.ApplySettings.Click += async (_, _) => await BusyAsync(view.ApplySettings, async () =>
        {
            if (IsRemoteTarget || inventoryRequest is not null || view.SiteChoices.SelectedItem is not IisSiteChoice choice) return;
            var target = _profile.SnapshotForHealth();
            var previousBinding = choice.Binding.Port == 0 ? "(none)" : $"{choice.Binding.Ip}:{choice.Binding.Port}:{choice.Binding.Host}";
            var summary = $"Site: {choice.Site.Name}\r\nPhysical path: {choice.Site.PhysicalPath} → {target.HostingRoot}" +
                $"\r\nHTTP binding: {previousBinding} → {IisEndpoint.BindingIp(target)}:{target.HttpPort}:{target.HostHeader}" +
                $"\r\nApp pool: {choice.Site.AppPool} → {target.AppPoolName}\r\nAuthentication: {target.IisAuthenticationMode}";
            if (MessageBox.Show(this, summary, "Confirm live IIS configuration", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            await _deployment.ApplyExistingIisSettingsAsync(target, choice.Site, choice.Binding);
            InvalidateEnvironmentEvidence();
            await LoadSites();
            await CheckPortAsync();
        });
        portTimer.Start();portPoll.Start();
        targetHealth.TextChanged += (_, _) => { _profile.HealthPath = targetHealth.Text.Trim(); _healthMonitor.SubmitProfile(_profile); };
        _content.Controls.Add(view);
        _=CheckPortAsync();

        async Task RefreshIisStatus()
        {
            var result = await _environment.CheckIisAsync();
            if (view.IsDisposed || view.Disposing || status.IsDisposed || _pageIndex != 3) return;
            _iisState = result;
            UpdateStatusCard(status, "IIS status", _iisState.Detail, _iisState.Installed);
            if(_iisState.Installed)await CheckPortAsync();
            install.Enabled = !_iisState.Installed; advanced.Enabled = _iisState.Installed;
            if (!_iisState.Installed) { advanced.Checked = false; management.Visible = false; }
            UpdateNavigationState();
        }

        grid.Disposed += (_, _) => inventoryRequest?.Cancel();

        async Task LoadSites()
        {
            if (!_iisState.Installed || grid.IsDisposed || poolGrid.IsDisposed) return;
            inventoryRequest?.Cancel();
            var request = new CancellationTokenSource();
            inventoryRequest = request;
            refreshSites.Enabled = false;
            lastIisCheck.Text = "Refreshing IIS inventory...";
            bool Current() => ReferenceEquals(inventoryRequest, request) && !request.IsCancellationRequested &&
                !grid.IsDisposed && !grid.Disposing && grid.Parent is not null && grid.Columns.Count == 6 &&
                !poolGrid.IsDisposed && !poolGrid.Disposing && poolGrid.Parent is not null && poolGrid.Columns.Count == 2;
            try
            {
                var inventory = await Task.Run(async () =>
                {
                    var sites = await _environment.ListIisSitesAsync(request.Token);
                    var pools = await _environment.ListIisAppPoolsAsync(request.Token);
                    return (sites, pools);
                }, request.Token);
                if (!Current()) return;
                grid.SuspendLayout();
                poolGrid.SuspendLayout();
                try
                {
                    view.SiteChoices.Items.Clear();
                    view.SiteChoices.Items.Add(manualTarget);
                    view.SiteChoices.Items.Add(newTarget);
                    if (_profile.IisSiteSelection == "Existing") view.SiteChoices.Items.Add(existingTarget);
                    view.SiteChoices.SelectedItem = _profile.IisSiteSelection switch { "New" => newTarget, "Existing" => existingTarget, _ => manualTarget };
                    view.ApplySettings.Visible = false;
                    grid.Rows.Clear();
                    foreach (var x in inventory.sites)
                    {
                        var i = grid.Rows.Add(false, x.Name, x.State, x.Bindings, x.PhysicalPath, x.AppPool);
                        grid.Rows[i].Tag = x;
                        var bindings = IisPortSafety.ParseBindings(new[] { x }).Where(b => b.Protocol == "http").ToArray();
                        if (bindings.Length == 0)
                            bindings = new[] { new IisPortSafety.Binding(x.Name, x.State, "http", "*", 0, "") };
                        foreach (var binding in bindings)
                        {
                            var choice = new IisSiteChoice(x, binding);
                            view.SiteChoices.Items.Add(choice);
                            if (_profile.IisSiteSelection == "Existing" && x.Name.Equals(_profile.SiteName, StringComparison.OrdinalIgnoreCase) &&
                                (bindings.Length == 1 || (binding.Port == _profile.HttpPort && binding.Ip == _profile.IisBindingIp &&
                                    binding.Host.Equals(_profile.HostHeader, StringComparison.OrdinalIgnoreCase))))
                            {
                                view.SiteChoices.SelectedItem = choice;
                                view.ApplySettings.Visible = !IsRemoteTarget;
                            }
                        }
                    }
                    poolGrid.Rows.Clear();
                    foreach (var ap in inventory.pools)
                    {
                        var i = poolGrid.Rows.Add(ap.Name, ap.State);
                        poolGrid.Rows[i].Tag = ap;
                    }
                    lastIisCheck.Text = "Last checked: " + DateTime.Now.ToString("HH:mm:ss");
                }
                finally { grid.ResumeLayout(); poolGrid.ResumeLayout(); }
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!Current()) return;
                grid.Rows.Clear();
                poolGrid.Rows.Clear();
                lastIisCheck.Text = "IIS refresh failed";
                AppendLog("[IIS] Could not enumerate sites: " + SecretRedactor.Redact(ex.Message));
                MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "IIS site list", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (ReferenceEquals(inventoryRequest, request))
                {
                    inventoryRequest = null;
                    if (!refreshSites.IsDisposed) refreshSites.Enabled = true;
                }
                request.Dispose();
            }
        }

        List<IisSiteInfo> PickedSites() => inventoryRequest is not null ? new List<IisSiteInfo>() : grid.Rows.Cast<DataGridViewRow>()
            .Where(r => Convert.ToBoolean(r.Cells["Pick"].Value ?? false) && r.Tag is IisSiteInfo)
            .Select(r => (IisSiteInfo)r.Tag!).ToList();

        install.Click += async (_, _) => await BusyAsync(install, async () => { AppendLog("Enabling IIS features with DISM..."); await _environment.InstallIisAsync(); await RefreshIisStatus(); });
        refresh.Click += async (_, _) => { await RefreshIisStatus(); if (advanced.Checked) await LoadSites(); };
        advanced.Checked = _iisState.Installed;
        advanced.CheckedChanged += async (_, _) => { if (_iisState.Installed && advanced.Checked) { management.Visible = true; await LoadSites(); } else management.Visible = false; };
        if (_iisState.Installed) BeginInvoke(new Action(async () => { if (!grid.IsDisposed && grid.Parent is not null) await LoadSites(); }));
        refreshSites.Click += async (_, _) => await LoadSites();
        IisAppPoolInfo? SelectedPool() => inventoryRequest is not null ? null : poolGrid.CurrentRow?.Tag as IisAppPoolInfo;
        startPool.Click += async (_, _) => { var x=SelectedPool(); if(x is null)return; await BusyAsync(startPool, async () => { await _environment.StartIisAppPoolAsync(x.Name); await LoadSites(); }); };
        stopPool.Click += async (_, _) => { var x=SelectedPool(); if(x is null)return; await BusyAsync(stopPool, async () => { await _environment.StopIisAppPoolAsync(x.Name); await LoadSites(); }); };
        recyclePool.Click += async (_, _) => { var x=SelectedPool(); if(x is null)return; await BusyAsync(recyclePool, async () => { await _environment.RecycleIisAppPoolAsync(x.Name); await LoadSites(); }); };
        deletePool.Click += async (_, _) => await BusyAsync(deletePool, async () =>
        {
            var selected = SelectedPool();
            if (selected is null) return;
            if (MessageBox.Show(this, $"Delete unused application pool '{selected.Name}'?", "Delete App Pool",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            await _environment.DeleteIisAppPoolAsync(selected.Name);
            await LoadSites();
        });
        startSites.Click += async (_, _) => await BusyAsync(startSites, async () =>
        {
            foreach (var x in PickedSites()) await _environment.StartIisSiteAsync(x.Name);
            await LoadSites();
        });
        stopSites.Click += async (_, _) => await BusyAsync(stopSites, async () =>
        {
            foreach (var x in PickedSites()) await _environment.StopIisSiteAsync(x.Name);
            await LoadSites();
        });
        removeSites.Click += async (_, _) => await BusyAsync(removeSites, async () =>
        {
            var picked = PickedSites();
            if (picked.Count == 0) { MessageBox.Show(this, "Tick at least one IIS site first.", "IIS cleanup", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var list = string.Join("\r\n", picked.Select(x => $"• {x.Name} — {x.Bindings}\r\n  {x.PhysicalPath}"));
            var answer = MessageBox.Show(this,
                "The selected IIS site configuration, its unused dedicated App Pool, AND its physical site folder/files will be removed. Databases are not deleted.\r\n\r\n" + list + "\r\n\r\nContinue?",
                "Remove IIS site + cleanup files", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes) return;
            if (picked.Any(x => !string.IsNullOrWhiteSpace(x.PhysicalPath) && string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(x.PhysicalPath.Trim('"'))).TrimEnd('\\'), @"C:\inetpub\wwwroot", StringComparison.OrdinalIgnoreCase)))
            {
                var second = MessageBox.Show(this, "C:\\inetpub\\wwwroot is included. This will delete the files currently in the IIS default web root. Confirm cleanup?", "Confirm wwwroot cleanup", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (second != DialogResult.Yes) return;
            }
            foreach (var x in picked) await _environment.RemoveIisSiteAndFilesAsync(x, deletePhysicalFiles: true);
            AppendLog($"[IIS CLEANUP] Removed {picked.Count} selected site(s) and cleaned their physical files.");
            await LoadSites();
        });
    }
}
