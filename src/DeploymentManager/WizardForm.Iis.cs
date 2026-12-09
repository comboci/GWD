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

    private CancellationTokenSource? _iisPageReadLifetime;

    private void CancelIisPageReads() => _iisPageReadLifetime?.Cancel();

    private void BuildIisPage()
    {
        var session = _projectSession;
        var sessionRunner = _runner;
        var sessionEnvironment = _environment;
        _pageTitle.Text = IisUtilityOpen ? "Project IIS Target Settings" : "IIS Web Server";
        _pageDescription.Text = BrowserWorkflow
            ?"Browser hosting uses No Managed Code / Integrated. Full IIS Deploy can prepare a new dedicated target after verified build and confirmation; existing pools are never converted."
            :ClassicWorkflow?"Classic ASP.NET uses CLR v4.0 / Integrated / x64 / ApplicationPoolIdentity. Set an application-owned dynamic Health Path (e.g. /Default.aspx or /health). Use existing database and external persistent storage only. Prepare an empty target here if needed; Full IIS Deploy also supports confirmed first installation."
            :"Detect/enable IIS and manage dedicated sites. Full IIS Deploy can create a new dedicated target after verified build and explicit confirmation; existing sites and pools remain unchanged.";
        if (IisUtilityOpen)
            _pageDescription.Text = "Manage local IIS explicitly. Select a discovered target to adopt its actual settings in the profile, or confirm Apply to change live IIS. Save Profile records project settings; returning never deploys.";
        if (!IsRemoteTarget && _profile.IisSiteSelection == "New" &&
            (_profile.UseDefaultIisWebsite || IisHostingPathPolicy.IsSharedContainer(_profile.HostingRoot)))
            SelectNewDedicatedIisTarget();
        if (!IsRemoteTarget && !_profile.UseDefaultIisWebsite && _selectedProjectPath is null &&
            _profile.IisSiteSelection != "Existing" && _liveIisInventory?.Current.Observation is { Fresh: true } first &&
            !first.Sites.Any(s => s.Name.Equals(_profile.SiteName, StringComparison.OrdinalIgnoreCase)) &&
            first.SuggestPort(_profile.HttpPort) is int suggested)
            _profile.HttpPort = suggested;
        var view = new IisManagementView(_iisState.Installed, _iisState.Detail, _profile.UseDefaultIisWebsite,
            _profile.HttpPort, _profile.HostHeader, _profile.HealthPath, _profile.HostingRoot, _profile.SiteName, _profile.AppPoolName);
        CancelIisPageReads();
        var readLifetime = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        _iisPageReadLifetime = readLifetime;
        view.Disposed += (_, _) =>
        {
            readLifetime.Cancel();
            if (ReferenceEquals(_iisPageReadLifetime, readLifetime)) _iisPageReadLifetime = null;
            readLifetime.Dispose();
        };
        var manualTarget = _loadedProjectProfile ? "Enter existing site name" : "Enter site name / create if missing";
        const string newTarget = "Create a new dedicated site (application folder)";
        const string existingTarget = "Existing site in profile";
        view.TargetIp.Text = IisProfileBinding.From(_profile).Ip;
        view.Authentication.SelectedItem = _profile.IisAuthenticationMode;
        view.SiteChoices.Items.Add(manualTarget);
        view.SiteChoices.Items.Add(newTarget);
        if (_profile.IisSiteSelection == "Existing") view.SiteChoices.Items.Add(existingTarget);
        view.SiteChoices.SelectedItem = _profile.IisSiteSelection switch { "New" => newTarget, "Existing" => existingTarget, _ => manualTarget };
        view.SiteChoices.Enabled = !IsRemoteTarget;
        view.ApplySettings.Visible = false;
        view.UseObservedTarget.Visible = !IsRemoteTarget;
        view.UseObservedTarget.Enabled = false;
        view.SaveObservedBinding.Visible = !IsRemoteTarget && _selectedProjectPath is not null;
        var install = view.Install;
        var refresh = view.RefreshButton;
        var advanced = view.Advanced;
        var recoveryReview = view.RecoveryReview;
        view.CleanIis.Enabled = !IsRemoteTarget && _iisState.Installed;
        view.CleanIis.Click += async (_, _) => await ShowCleanIisInventoryAsync();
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
        view.UseHttp80.Enabled = !IsRemoteTarget && targetPort.Enabled;
        targetPort.EnabledChanged += (_, _) => view.UseHttp80.Enabled = !IsRemoteTarget && targetPort.Enabled;
        // Only edit the pending profile field. Applying a live binding still
        // requires the existing fresh inventory, port check and confirmation.
        view.UseHttp80.Click += async (_, _) =>
        {
            if (!CanNavigateInteractively() || IsRemoteTarget || !targetPort.Enabled) return;
            var owner = _profile;
            var candidate = owner.SnapshotForHealth();
            var previousPort = candidate.HttpPort;
            candidate.HttpPort = 80;
            view.UseHttp80.Enabled = false;
            try
            {
                var result = await new IisPortSafety(sessionRunner).InspectAsync(candidate, readLifetime.Token);
                if (!IsCurrentProjectSession(session) || view.IsDisposed || !ReferenceEquals(owner, _profile) || owner.HttpPort != previousPort ||
                    owner.SiteName != candidate.SiteName || owner.HostHeader != candidate.HostHeader ||
                    owner.IisBindingIp != candidate.IisBindingIp || owner.TargetMode != candidate.TargetMode) return;
                if (result.BlocksDeployment || (result.Potential && !result.ReservationOnly &&
                    candidate.IisSiteSelection != "Existing"))
                {
                    MessageBox.Show(this, result.Detail, "HTTP 80 unavailable", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                targetPort.Value = 80;
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!view.IsDisposed) MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "HTTP 80 check failed", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
            finally { if (!view.IsDisposed) view.UseHttp80.Enabled = !IsRemoteTarget && targetPort.Enabled; }
        };
        var targetHost = view.TargetHost;
        var targetHealth = view.TargetHealth;
        var status = view.Status;
        // Initialize captured state before registering handlers that call local functions.
        CancellationTokenSource? portRequest=null;
        IisPortSafety.Result? portEvidence=null;
        Task? portTask = null;
        (string TargetMode, string TargetHost, string Site, string Pool, int Port, string Host, string Ip)? portKey = null;
        bool blink=false;
        bool renderedTargetFresh = false;
        IisLiveInventory.Observation? portObservation = null;
        CancellationTokenSource? inventoryRequest = null;
        bool applyingSiteChoice = false;
        bool targetEdited = false;
        bool initialInventoryPending = !IisUtilityOpen;
        IisLiveInventory.Observation? bindingObservation = null;

        void RenderBindingContext()
        {
            if (view.IsDisposed || view.Disposing) return;
            var current = IisProfileBinding.From(_profile);
            var saved = _savedIisBinding;
            var latest = _liveIisInventory?.Current.Observation;
            if (latest is { Fresh: true }) bindingObservation = latest;
            else if (bindingObservation is not { Fresh: true } || _liveIisInventory is not null) bindingObservation = null;
            var lines = new List<string>
            {
                "Saved in JSON: " + (saved is null ? "(not saved)" : saved.Site + " / " + saved.Endpoint),
                "Selected: " + current.Site + " / " + current.Endpoint
            };
            var warning = false;
            if (IsRemoteTarget) lines.Add("Live IIS: remote inventory is not available here.");
            else if (bindingObservation is not { Fresh: true } observed)
                lines.Add("Live IIS: waiting for verified local inventory.");
            else
            {
                var sites = observed.Sites.Where(s => IisProfileBinding.Equal(s.Name, current.Site)).ToArray();
                if (sites.Length != 1)
                {
                    lines.Add(sites.Length == 0 ? "Live IIS: the selected website was not found." : "Live IIS: ambiguous website identity.");
                    warning = saved is not null && saved.SiteSelection != "New";
                }
                else
                {
                    try
                    {
                        var endpoints = IisProfileBinding.HttpBindings(sites[0]);
                        var description = endpoints.Length == 0 ? "(no HTTP bindings)" :
                            string.Join(" | ", endpoints.Take(4).Select(IisProfileBinding.DescribeEndpoint)) +
                            (endpoints.Length > 4 ? $" | +{endpoints.Length - 4} more" : "");
                        lines.Add("Live IIS: " + description);
                        var identityMatches = current.MatchesSite(sites[0]);
                        if (!identityMatches)
                        {
                            lines.Add("Website name matches, but pool or physical path differs. Review identity before adoption.");
                            warning = true;
                        }
                        else if (saved is not null && saved.SameTarget(current) && !endpoints.Any(saved.MatchesEndpoint))
                        {
                            lines.Add("Saved binding differs from IIS. Save the verified live binding explicitly; the JSON is not rewritten automatically.");
                            warning = true;
                        }
                        else if (!endpoints.Any(current.MatchesEndpoint))
                        {
                            lines.Add("Selected binding is not currently present in IIS.");
                            warning = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        lines.Add("Live binding inventory unavailable: " + SecretRedactor.Redact(ex.Message));
                        warning = true;
                    }
                }
            }
            var detail = string.Join("\r\n", lines);
            if (view.BindingContext.Text != detail) view.BindingContext.Text = detail;
            view.BindingContext.ForeColor = warning ? GwdUi.Warning : GwdUi.Ink;
            try
            {
                view.SaveObservedBinding.Enabled = CanNavigateInteractively() &&
                    inventoryRequest is null && ObservedBindingForSave(bindingObservation) is not null;
            }
            catch (Exception) { view.SaveObservedBinding.Enabled = false; }
        }

        view.SaveObservedBinding.Click += async (_, _) =>
        {
            if (!CanNavigateInteractively() || inventoryRequest is not null) return;
            RenderBindingContext();
            var candidate = ObservedBindingForSave(bindingObservation);
            if (candidate is null) return;
            var identities = bindingObservation?.Configuration.Inventory.Sites.Where(s =>
                IisProfileBinding.Equal(s.Name, candidate.Site)).ToArray();
            if (identities is not { Length: 1 }) return;
            await SaveObservedIisBindingAsync(candidate, identities[0].Id);
            if (!view.IsDisposed) RenderBindingContext();
        };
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
            if (advanced.Checked) await LoadSites(refreshPort: false);
        });
        recoveryReview.Click += async (_, _) =>
        {
            if (_operationRunning || _autoDeployRunning || _dependencySyncRunning) return;
            using var dialog = new GwdForm { Text = "Review previous deployment", Width = 680, Height = 260, StartPosition = FormStartPosition.CenterParent };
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
        void RenderPort()
        {
            if(view.IsDisposed||status.IsDisposed||portEvidence is null)return;
            renderedTargetFresh = FreshIisTarget;
            UpdateStatusCard(status,"IIS / HTTP port "+_profile.HttpPort,portEvidence.Detail,!portEvidence.BlocksDeployment && renderedTargetFresh);
            if(status.Controls["StatusText"] is Label label)
            {
                label.Text=portEvidence.BlocksDeployment?(portEvidence.Conflict?"PORT CONFLICT":"PORT CHECK BLOCKED"):portEvidence.Potential?"PORT WARNING":FreshIisTarget?"● Target verified":"PORT CHECKED — target not verified";
                label.ForeColor=portEvidence.BlocksDeployment?(blink?Color.Firebrick:Color.DarkRed):portEvidence.Potential||!FreshIisTarget?Color.DarkOrange:Color.ForestGreen;
            }
        }

        // Page evidence is advisory. Reuse identical requests while editing;
        // never poll netsh/AppCmd just because an ordinary URLACL warning remains.
        (string TargetMode, string TargetHost, string Site, string Pool, int Port, string Host, string Ip) CurrentPortKey() =>
            (_profile.TargetMode, _profile.TargetHost, _profile.SiteName, _profile.AppPoolName,
                _profile.HttpPort, _profile.HostHeader, _profile.IisBindingIp);

        Task CheckPortAsync(bool refresh = false)
        {
            if (_ownedResourcesReleased || readLifetime.IsCancellationRequested || view.IsDisposed || view.Disposing) return Task.CompletedTask;
            UpdateStepIndicator();
            var key = CurrentPortKey();
            if (!refresh && portKey == key)
            {
                if (portTask is { IsCompleted: false }) return portTask;
                if (portEvidence is not null) { RenderPort(); return Task.CompletedTask; }
            }
            portRequest?.Cancel();
            var request = CancellationTokenSource.CreateLinkedTokenSource(readLifetime.Token);
            portRequest = request;
            portKey = key;
            portEvidence = null;
            var profile = _profile.SnapshotForHealth();
            UpdateStatusCard(status, "IIS / HTTP port " + profile.HttpPort, "Checking selected binding...", false);
            portTask = CheckPortCoreAsync(profile, request, refresh);
            return portTask;
        }

        async Task CheckPortCoreAsync(DeploymentProfile profile, CancellationTokenSource request, bool refresh)
        {
            bool Current() => IsCurrentProjectSession(session) && ReferenceEquals(request, portRequest) && !request.IsCancellationRequested &&
                !_ownedResourcesReleased && !view.IsDisposed && !view.Disposing && _pageIndex == 3 && portKey == CurrentPortKey();
            try
            {
                // Debounce keystrokes in host/IP/name fields; only the latest
                // complete selection needs a new external read.
                await Task.Delay(250, request.Token);
                var live = _liveIisInventory is not null && profile.TargetMode == "Local Server"
                    ? await _liveIisInventory.ReadAsync(request.Token, force: refresh) : null;
                var evidence = live is not null ? live.Evaluate(profile)
                    : await Task.Run(() => new IisPortSafety(sessionRunner).InspectAsync(profile, request.Token, allowCachedReservations: !refresh), request.Token);
                if (!Current()) return;
                portObservation = live;
                if (live is { Fresh: true }) bindingObservation = live;
                RenderBindingContext();
                portEvidence = evidence;
                RenderPort();
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (Current())
                {
                    portEvidence = new(true, false, true, "Port inventory unavailable: " + SecretRedactor.Redact(ex.Message));
                    RenderPort();
                }
            }
            finally
            {
                if (ReferenceEquals(request, portRequest)) portRequest = null;
                request.Dispose();
            }
        }
        // Refresh advisory port evidence from the shared monitor without
        // starting a second scanner or overwriting edited input fields.
        portTimer.Tick += (_, _) =>
        {
            blink = !blink;
            RenderBindingContext();
            if (_liveIisInventory is not null && !IsRemoteTarget && portRequest is null && portKey == CurrentPortKey())
            {
                var latest = _liveIisInventory.Current.Observation;
                if (latest is { Fresh: true } && !ReferenceEquals(latest, portObservation))
                {
                    portObservation = latest;
                    try { portEvidence = latest.Evaluate(_profile.SnapshotForHealth()); }
                    catch (Exception ex) { portEvidence = new(true, false, true, "Port evidence unavailable: " + SecretRedactor.Redact(ex.Message)); }
                    RenderPort();
                    return;
                }
                if (latest is not { Fresh: true } && (portObservation is not null || portEvidence is { BlocksDeployment: false }))
                {
                    portObservation = null;
                    portEvidence = new(true, false, true, "Waiting for a fresh IIS / port observation.");
                    RenderPort();
                    return;
                }
            }
            if (portEvidence is not null && (portEvidence.BlocksDeployment || renderedTargetFresh != FreshIisTarget)) RenderPort();
        };
        view.Disposed += (_, _) => { portRequest?.Cancel(); portTimer.Stop(); portTimer.Dispose(); };
        async Task EditIisIdentityAsync()
        {
            if (applyingSiteChoice) return;
            targetEdited = true;
            var site=view.TargetSite.Text.Trim();var pool=view.TargetPool.Text.Trim();
            if(site==_profile.SiteName&&pool==_profile.AppPoolName)return;
            _profile.SiteName=site;_profile.AppPoolName=pool;
            InvalidateIisSelectionEvidence();UpdateNavigationState();await CheckPortAsync();
        }
        view.TargetSite.TextChanged+=async(_,_)=>await EditIisIdentityAsync();
        view.TargetPool.TextChanged+=async(_,_)=>await EditIisIdentityAsync();
        targetPort.ValueChanged += async (_, _) => { if (applyingSiteChoice) return; targetEdited = true; _profile.HttpPort = _profile.UseDefaultIisWebsite ? 80 : (int)targetPort.Value; InvalidateIisSelectionEvidence(); UpdateNavigationState(); await CheckPortAsync(); };
        targetHost.TextChanged += async (_, _) => { if (applyingSiteChoice) return; targetEdited = true; _profile.HostHeader = _profile.UseDefaultIisWebsite ? string.Empty : targetHost.Text.Trim(); InvalidateIisSelectionEvidence(); UpdateNavigationState(); await CheckPortAsync(); };
        view.TargetRoot.TextChanged += (_, _) => { if (applyingSiteChoice) return; targetEdited = true; _profile.HostingRoot = view.TargetRoot.Text.Trim(); InvalidateIisSelectionEvidence(); UpdateNavigationState(); };
        view.TargetIp.TextChanged += async (_, _) => { if (applyingSiteChoice) return; targetEdited = true; _profile.IisBindingIp = view.TargetIp.Text.Trim(); InvalidateIisSelectionEvidence(); UpdateNavigationState(); await CheckPortAsync(); };
        view.Authentication.SelectedIndexChanged += (_, _) => { if (applyingSiteChoice) return; targetEdited = true; _profile.IisAuthenticationMode = (string)view.Authentication.SelectedItem!; InvalidateIisSelectionEvidence(); UpdateNavigationState(); };

        // SelectionChangeCommitted is not raised when an inventory refresh selects a
        // ComboBox item. Use the same atomic profile/UI update for both paths.
        void ApplySiteChoice(IisSiteChoice choice, bool explicitSelection)
        {
            var root = Environment.ExpandEnvironmentVariables(choice.Site.PhysicalPath);
            var port = choice.Binding.Port > 0 ? choice.Binding.Port : _profile.HttpPort;
            var host = choice.Binding.Port > 0 ? choice.Binding.Host : _profile.HostHeader;
            var ip = choice.Binding.Port > 0 ? choice.Binding.Ip : "*";
            var auth = explicitSelection && !IisProfileBinding.From(_profile).MatchesSite(choice.Site)
                ? "Preserve" : _profile.IisAuthenticationMode;
            var changed = _profile.IisSiteSelection != "Existing" || _profile.UseDefaultIisWebsite ||
                _profile.SiteName != choice.Site.Name || _profile.AppPoolName != choice.Site.AppPool ||
                _profile.HostingRoot != root || _profile.HttpPort != port ||
                _profile.HostHeader != host || _profile.IisBindingIp != ip || _profile.IisAuthenticationMode != auth;

            applyingSiteChoice = true;
            try
            {
                _profile.IisSiteSelection = "Existing";
                _profile.UseDefaultIisWebsite = false;
                _profile.SiteName = choice.Site.Name;
                _profile.AppPoolName = choice.Site.AppPool;
                _profile.HostingRoot = root;
                _profile.HttpPort = port;
                _profile.HostHeader = host;
                _profile.IisBindingIp = ip;
                _profile.IisAuthenticationMode = auth;

                targetPort.Enabled = targetHost.Enabled = view.TargetIp.Enabled = true;
                view.TargetRoot.ReadOnly = false;
                view.TargetSite.Text = choice.Site.Name;
                view.TargetPool.Text = choice.Site.AppPool;
                view.TargetRoot.Text = root;
                targetHost.Text = host;
                targetPort.Value = Math.Clamp(port, 1, 65535);
                view.TargetIp.Text = ip;
                view.Authentication.SelectedItem = auth;
                view.ApplySettings.Visible = !IsRemoteTarget;
            }
            finally { applyingSiteChoice = false; }

            if (changed) InvalidateIisSelectionEvidence();
            UpdateNavigationState();
            RenderBindingContext();
            _ = CheckPortAsync();
        }

        view.SiteChoices.SelectionChangeCommitted += (_, _) =>
        {
            targetEdited = true;
            view.UseObservedTarget.Enabled = view.SiteChoices.SelectedItem is IisSiteChoice selected && selected.Binding.Port > 0;
            if (view.SiteChoices.SelectedItem is not IisSiteChoice choice)
            {
                _profile.IisSiteSelection = Equals(view.SiteChoices.SelectedItem, existingTarget) ? "Existing" : Equals(view.SiteChoices.SelectedItem, newTarget) ? "New" : "By name";
                if (_profile.IisSiteSelection == "New")
                {
                    SelectNewDedicatedIisTarget();
                    applyingSiteChoice = true;
                    try
                    {
                        view.TargetRoot.Text = _profile.HostingRoot;
                        view.TargetSite.Text = _profile.SiteName;
                        view.TargetPool.Text = _profile.AppPoolName;
                        if (_liveIisInventory?.Current.Observation is { Fresh: true } live && live.SuggestPort(_profile.HttpPort) is int free)
                        { _profile.HttpPort = free; targetPort.Value = free; }
                        targetPort.Enabled = targetHost.Enabled = view.TargetIp.Enabled = true;
                        view.TargetRoot.ReadOnly = false;
                    }
                    finally { applyingSiteChoice = false; }
                }
                InvalidateIisSelectionEvidence();
                UpdateNavigationState();
                view.ApplySettings.Visible = false;
                RenderBindingContext();
                _ = CheckPortAsync();
                return;
            }
            ApplySiteChoice(choice, explicitSelection: true);
        };
        view.UseObservedTarget.Click += (_, _) =>
        {
            if (!CanNavigateInteractively() || inventoryRequest is not null ||
                view.SiteChoices.SelectedItem is not IisSiteChoice choice || choice.Binding.Port == 0) return;
            targetEdited = true;
            ApplySiteChoice(choice, explicitSelection: true);
            AppendLog("[IIS UTILITY] Observed site, binding, pool and path selected in profile; live IIS unchanged. Save Profile to retain them.");
        };
        view.ApplySettings.Click += async (_, _) =>
        {
            IisPortSafety.Binding? verifiedBinding = null;
            var owner = _profile;
            await BusyAsync(view.ApplySettings, async () =>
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
                verifiedBinding = new(target.SiteName, "", "http", IisEndpoint.BindingIp(target), target.HttpPort, target.HostHeader);
                InvalidateIisSelectionEvidence();
                _liveIisInventory?.RequestRefresh();
                await LoadSites();
            });
            // The profile save is an independent explicit confirmation, not
            // part of the live mutation. Root/pool/other edits remain pending.
            if (verifiedBinding is not null && !view.IsDisposed && ReferenceEquals(owner, _profile))
                await SaveObservedIisBindingAsync(verifiedBinding);
        };
        portTimer.Start();
        RenderBindingContext();
        targetHealth.TextChanged += (_, _) => { _profile.HealthPath = targetHealth.Text.Trim(); InvalidateIisSelectionEvidence(); UpdateNavigationState(); };
        _content.Controls.Add(view);
        _=CheckPortAsync();

        async Task RefreshIisStatus()
        {
            var result = await sessionEnvironment.CheckIisAsync();
            if (!IsCurrentProjectSession(session) || view.IsDisposed || view.Disposing || status.IsDisposed || _pageIndex != 3) return;
            _iisState = result;
            InvalidateIisSelectionEvidence();
            portRequest?.Cancel();
            portEvidence = null;
            portKey = null;
            UpdateStatusCard(status, "IIS status", _iisState.Detail, _iisState.Installed);
            if (_iisState.Installed) await CheckPortAsync(refresh: true);
            install.Enabled = !_iisState.Installed; advanced.Enabled = _iisState.Installed;
            view.CleanIis.Enabled = !IsRemoteTarget && _iisState.Installed;
            if (!_iisState.Installed) { advanced.Checked = false; management.Visible = false; }
            UpdateNavigationState();
        }

        grid.Disposed += (_, _) => inventoryRequest?.Cancel();

        Task LoadSites(bool refreshPort = true)
        {
            if (refreshPort) InvalidateIisSelectionEvidence();
            var task = LoadSitesCore(refreshPort);
            _iisPageInventoryTask = task;
            return task;
        }

        async Task LoadSitesCore(bool refreshPort)
        {
            if (_ownedResourcesReleased || readLifetime.IsCancellationRequested || !_iisState.Installed || grid.IsDisposed || poolGrid.IsDisposed) return;
            inventoryRequest?.Cancel();
            var request = CancellationTokenSource.CreateLinkedTokenSource(readLifetime.Token);
            inventoryRequest = request;
            var requestedProfile = _profile;
            var requestedTarget = (_profile.IisSiteSelection, _profile.UseDefaultIisWebsite, _profile.SiteName,
                _profile.AppPoolName, _profile.HostingRoot, _profile.HttpPort, _profile.HostHeader,
                _profile.IisBindingIp, _profile.IisAuthenticationMode, _profile.TargetMode, _profile.TargetHost);
            refreshSites.Enabled = false;
            lastIisCheck.Text = "Refreshing IIS inventory...";
            bool Current() => IsCurrentProjectSession(session) && ReferenceEquals(requestedProfile, _profile) && !_ownedResourcesReleased && ReferenceEquals(inventoryRequest, request) && !request.IsCancellationRequested &&
                !grid.IsDisposed && !grid.Disposing && grid.Parent is not null && grid.Columns.Count == 6 &&
                !poolGrid.IsDisposed && !poolGrid.Disposing && poolGrid.Parent is not null && poolGrid.Columns.Count == 2;
            try
            {
                var live = _liveIisInventory is not null && !IsRemoteTarget
                    ? await _liveIisInventory.ReadAsync(request.Token, force: refreshPort) : null;
                var inventory = live is not null ? (sites: live.Sites, pools: live.Pools) : await Task.Run(async () =>
                {
                    var sites = await sessionEnvironment.ListIisSitesAsync(request.Token);
                    var pools = await sessionEnvironment.ListIisAppPoolsAsync(request.Token);
                    return (sites, pools);
                }, request.Token);
                if (!Current()) return;
                if (live is { Fresh: true }) bindingObservation = live;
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
                    view.UseObservedTarget.Enabled = false;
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
                            var currentBinding = IisProfileBinding.From(_profile);
                            if (_profile.IisSiteSelection != "New" && currentBinding.MatchesSite(x) &&
                                currentBinding.MatchesEndpoint(binding))
                            {
                                view.SiteChoices.SelectedItem = choice;
                                view.ApplySettings.Visible = !IsRemoteTarget;
                            }
                        }
                    }
                    // Select the saved/pending endpoint when it is present.
                    // A single replacement may be shown for review, but never
                    // silently overwrite a loaded profile or its pending fields.
                    if (initialInventoryPending && !IsRemoteTarget && !targetEdited && ReferenceEquals(_profile, requestedProfile) &&
                        requestedTarget == (_profile.IisSiteSelection, _profile.UseDefaultIisWebsite, _profile.SiteName,
                            _profile.AppPoolName, _profile.HostingRoot, _profile.HttpPort, _profile.HostHeader,
                            _profile.IisBindingIp, _profile.IisAuthenticationMode, _profile.TargetMode, _profile.TargetHost) &&
                        !_profile.UseDefaultIisWebsite && _profile.IisSiteSelection is ("Existing" or "By name"))
                    {
                        var currentBinding = IisProfileBinding.From(_profile);
                        var matches = view.SiteChoices.Items.OfType<IisSiteChoice>()
                            .Where(x => x.Binding.Port > 0 && currentBinding.MatchesSite(x.Site))
                            .ToArray();
                        var exact = matches.Where(x => currentBinding.MatchesEndpoint(x.Binding)).ToArray();
                        var resolved = exact.Length == 1 ? exact[0] : matches.Length == 1 ? matches[0] : null;
                        if (resolved is not null && inventory.pools.Any(x =>
                            IisProfileBinding.Equal(x.Name, resolved.Site.AppPool)))
                        {
                            view.SiteChoices.SelectedItem = resolved;
                            view.ApplySettings.Visible = !IsRemoteTarget;
                            // Only a genuinely new unsaved session may adopt an
                            // exact, already matching identity without confirmation.
                            if (_selectedProjectPath is null && !_loadedProjectProfile && exact.Length == 1)
                                ApplySiteChoice(resolved, explicitSelection: false);
                        }
                    }
                    if (initialInventoryPending && !targetEdited && !IsRemoteTarget && !_profile.UseDefaultIisWebsite &&
                        _selectedProjectPath is null &&
                        _profile.IisSiteSelection != "Existing" && live is { Fresh: true } &&
                        !inventory.sites.Any(s => s.Name.Equals(_profile.SiteName, StringComparison.OrdinalIgnoreCase)))
                    {
                        if (live.SuggestPort(_profile.HttpPort) is int available && available != _profile.HttpPort)
                        {
                            applyingSiteChoice = true;
                            try { _profile.HttpPort = available; targetPort.Value = available; }
                            finally { applyingSiteChoice = false; }
                            InvalidateIisSelectionEvidence();
                            _ = CheckPortAsync();
                        }
                    }
                    initialInventoryPending = false;
                    view.UseObservedTarget.Enabled = view.SiteChoices.SelectedItem is IisSiteChoice selected && selected.Binding.Port > 0;
                    poolGrid.Rows.Clear();
                    foreach (var ap in inventory.pools)
                    {
                        var i = poolGrid.Rows.Add(ap.Name, ap.State);
                        poolGrid.Rows[i].Tag = ap;
                    }
                    lastIisCheck.Text = "Last checked: " + DateTime.Now.ToString("HH:mm:ss");
                }
                finally { grid.ResumeLayout(); poolGrid.ResumeLayout(); }
                if (refreshPort && Current()) await CheckPortAsync(refresh: true);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception ex)
            {
                if (!Current()) return;
                grid.Rows.Clear();
                poolGrid.Rows.Clear();
                lastIisCheck.Text = "IIS refresh failed — see Log";
                AppendLog("[IIS] Could not enumerate sites: " + SecretRedactor.Redact(ex.Message));
                // A background read failure is not a modal action. Keep the
                // authoritative port/deployment gates fail-closed; do not interrupt exit.
            }
            finally
            {
                if (ReferenceEquals(inventoryRequest, request))
                {
                    inventoryRequest = null;
                    if (!_ownedResourcesReleased && !refreshSites.IsDisposed) refreshSites.Enabled = true;
                    if (!view.IsDisposed) RenderBindingContext();
                }
                request.Dispose();
            }
        }

        List<IisSiteInfo> PickedSites() => inventoryRequest is not null ? new List<IisSiteInfo>() : grid.Rows.Cast<DataGridViewRow>()
            .Where(r => Convert.ToBoolean(r.Cells["Pick"].Value ?? false) && r.Tag is IisSiteInfo)
            .Select(r => (IisSiteInfo)r.Tag!).ToList();

        install.Click += async (_, _) => await BusyAsync(install, async () => { AppendLog("Enabling IIS features with DISM..."); await _environment.InstallIisAsync(); await RefreshIisStatus(); });
        refresh.Click += async (_, _) => { await RefreshIisStatus(); if (advanced.Checked) await LoadSites(refreshPort: false); };
        advanced.Checked = _iisState.Installed;
        advanced.CheckedChanged += async (_, _) => { if (_iisState.Installed && advanced.Checked) { management.Visible = true; await LoadSites(); } else management.Visible = false; };
        view.Disposed += (_, _) => { if (ReferenceEquals(session, _projectSession)) _iisPageInventoryTask = null; };
        // Start and retain the task synchronously so Next/Auto Deploy can join it.
        if (_iisState.Installed) _ = LoadSites(refreshPort: false);
        else if (!IsRemoteTarget)
            // Newly loaded profiles need not have inventoried IIS.
            // Opening the utility is explicit permission to read that inventory.
            BeginInvoke(new Action(async () =>
            {
                if (!IsCurrentProjectSession(session) || view.IsDisposed || _pageIndex != 3 || !CanNavigateInteractively()) return;
                await BusyAsync(refresh, async () =>
                {
                    await RefreshIisStatus();
                    if (!view.IsDisposed && _iisState.Installed) advanced.Checked = true;
                });
            }));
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
