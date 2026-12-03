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
    private void BuildProjectSourcePage()
    {
        _pageTitle.Text = "Select project source";
        _pageDescription.Text = "Choose the incoming source and build mode. Source preflight runs automatically. Persistent repository, workspace and offline actions are in the Dependencies menu." ;
        var view = new UI.Pages.DeploymentSourceView(_profile.SourceFolder, _sourceLocked, _profile.ApplicationName,
            _profile.SiteName, _profile.DatabaseName, _profile.BuildMode, NormalizeDependencyMode(_profile.DependencyResolutionMode),
            _profile.ReadyPublishFolder, _profile.DeploymentRepositoryFolder, _profile.WorkspaceRoot, _profile.TargetMode, _profile.AppPoolName, _profile.DatabaseMode);
        view.AddBuildCleanupSettings(_profile, () =>
        {
            if (!_appData.GetSettings().StableWorkspaceSync) _deployment.CancelSourceInventoryPrefetch();
            UpdateNavigationState();
        }, async () =>
        {
            try
            {
                var report = await Task.Run(() => PostSuccessArtifactCleanup.ReadStatus(_appData.Root));
                if (IsDisposed || Disposing) return;
                using var dialog = new Form { Text = "Background Cleanup status", Width = 850, Height = 560,
                    StartPosition = FormStartPosition.CenterParent };
                var content = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                    ScrollBars = ScrollBars.Both, WordWrap = false, Text = report };
                dialog.Controls.Add(content);
                dialog.ShowDialog(this);
            }
            catch (Exception ex) { if (!IsDisposed && !Disposing) MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Cleanup status unavailable"); }
        });
        var source = view.Source;
        var browse = view.Browse;
        var lockSource = view.LockSource;
        var detectedRoot = view.DetectedRoot;
        var startupProject = view.StartupProject;
        bool applyingStartupChoices = false;
        void SetStartupChoices(SourceDiscoveryResult? discovery)
        {
            applyingStartupChoices=true;
            try
            {
                startupProject.Items.Clear();
                if(discovery is not null)startupProject.Items.AddRange(discovery.WebProjects.Cast<object>().ToArray());
                if(discovery?.StartupProject is { } selected)startupProject.SelectedItem=selected;
                else startupProject.SelectedIndex=-1;
                startupProject.Enabled=startupProject.Items.Count>1;
            }
            finally{applyingStartupChoices=false;}
        }
        var app = view.App;
        var site = view.SiteInput;
        var pool = view.ApplicationPool;
        var database = view.Database;
        void ShowDatabaseStatus(string detail = "")
        {
            view.DatabaseStatus.Text = DatabaseTypeChoice() + (detail.Length == 0 ? "" : " — " + detail);
            database.ReadOnly = true;
            // No-database projects skip the page normally; explicit review can reopen it.
            view.DatabaseSettings.Visible = CurrentProjectContract is null && _profile.DatabaseMode == DatabaseContract.None;
            view.DatabaseSettings.Enabled = view.DatabaseSettings.Visible;
        }
        view.DatabaseSettings.Click += (_, _) => OpenDatabaseStage();
        ShowDatabaseStatus();
        var buildMode = view.BuildMode;
        var targetMode = view.TargetMode;
        var modeMeaning = view.ModeMeaning;
        var preparedPublish = view.PreparedPublish;
        var browsePreparedPublish = view.BrowsePreparedPublish;
        var preparedValidation = view.PreparedValidation;
        var sourceTestResult = view.SourceTestResult;
        var recheckSource = view.RecheckSource;
        _lockSourceAction = lockSource;
        _content.Controls.Add(view);
        view.OpenDependencies.Click += (_, _) => OpenDependencyCenter();
        view.DependencyPolicy.SelectedIndexChanged+=(_,_)=>{
            if(view.DependencyPolicy.SelectedItem is not string selected || selected==NormalizeDependencyMode(_profile.DependencyResolutionMode) ||
                !CanNavigateInteractively() || !DependencySourceBuild)return;
            _deployment.CancelSourceInventoryPrefetch();
            RememberExplicitDependencyMode(selected);
            InvalidateDependencyReadiness("Dependency policy changed on Project Source.");
            UpdateNavigationState();
        };

        CancellationTokenSource? sourcePreflightCts = null;
        long sourcePreflightGeneration = 0;
        long changeStamp = 0, observedStamp = 0, scheduledStamp = 0;
        long lastSignalAt = 0, nextPollAt = 0;
        long acceptedStamp = -1;
        Func<bool> presenterFresh = () => Interlocked.Read(ref changeStamp) == acceptedStamp;
        _sourcePresenterFresh = presenterFresh;
        int watcherGeneration = 0, watcherFault = 0;
        FileSystemWatcher? watcher = null, parentWatcher = null;
        string watchedPath = "";
        bool watcherPrepared = false;
        var watchTimer = new System.Windows.Forms.Timer { Interval = 350 };

        void StopSourcePreflight()
        {
            sourcePreflightGeneration++;
            sourcePreflightCts?.Cancel();
        }

        void DisposeWatcher()
        {
            Interlocked.Increment(ref watcherGeneration);
            var oldWatcher = watcher;
            var oldParent = parentWatcher;
            watcher = parentWatcher = null;
            // Detach immediately; disposing native filesystem handles can block on I/O.
            _ = Task.Run(() => DisposeWatcherPair(oldWatcher, oldParent));
        }

        void Signal(bool fault = false)
        {
            if (fault) Interlocked.Exchange(ref watcherFault, 1);
            Interlocked.Exchange(ref lastSignalAt, Environment.TickCount64);
            Interlocked.Increment(ref changeStamp);
        }

        static void DisposeWatcherPair(FileSystemWatcher? child, FileSystemWatcher? parent)
        {
            try { child?.Dispose(); } catch (Exception ex) { InternalDiagnostics.Record(ex, "Dispose source watcher"); }
            try { parent?.Dispose(); } catch (Exception ex) { InternalDiagnostics.Record(ex, "Dispose parent watcher"); }
        }

        async Task<bool> InstallWatcherAsync(string folder, bool prepared, CancellationToken ct)
        {
            if (watcher is not null) return false;
            var ticket = Volatile.Read(ref watcherGeneration);
            var pair = await Task.Run(() =>
            {
                if (ct.IsCancellationRequested || IsDegradedPreviewPath(folder)) return (Child: (FileSystemWatcher?)null, Parent: (FileSystemWatcher?)null);
                FileSystemWatcher? child = null, newParentWatcher = null;
                void OnChange(object sender, FileSystemEventArgs e)
                {
                    if (ticket != Volatile.Read(ref watcherGeneration)) return;
                    if (prepared || !ShouldIgnorePreviewChange(folder, e.FullPath) ||
                        e is RenamedEventArgs renamed && !ShouldIgnorePreviewChange(folder, renamed.OldFullPath))
                        Signal();
                }
                void OnRootChange(object sender, FileSystemEventArgs e)
                {
                    if (ticket != Volatile.Read(ref watcherGeneration)) return;
                    var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
                    if (string.Equals(e.Name, leaf, StringComparison.OrdinalIgnoreCase) ||
                        e is RenamedEventArgs renamed && string.Equals(renamed.OldName, leaf, StringComparison.OrdinalIgnoreCase))
                        Signal(fault: true);
                }
                void OnError(object sender, ErrorEventArgs e)
                {
                    if (ticket == Volatile.Read(ref watcherGeneration)) Signal(fault: true);
                }
                try
                {
                    child = new FileSystemWatcher(folder)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size
                    };
                    child.Changed += OnChange;
                    child.Created += OnChange;
                    child.Deleted += OnChange;
                    child.Renamed += OnChange;
                    child.Error += OnError;
                    var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder));
                    if (parent is not null && Directory.Exists(parent))
                    {
                        newParentWatcher = new FileSystemWatcher(parent)
                        {
                            IncludeSubdirectories = false,
                            NotifyFilter = NotifyFilters.DirectoryName
                        };
                        newParentWatcher.Created += OnRootChange;
                        newParentWatcher.Deleted += OnRootChange;
                        newParentWatcher.Renamed += OnRootChange;
                        newParentWatcher.Error += OnError;
                        newParentWatcher.EnableRaisingEvents = true;
                    }
                    child.EnableRaisingEvents = true;
                    return (Child: child, Parent: newParentWatcher);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException or PlatformNotSupportedException)
                {
                    DisposeWatcherPair(child, newParentWatcher);
                    InternalDiagnostics.Record(ex, "Watch current source preview; degraded polling");
                    return (Child: (FileSystemWatcher?)null, Parent: (FileSystemWatcher?)null);
                }
            });
            if (ct.IsCancellationRequested || ticket != Volatile.Read(ref watcherGeneration) ||
                IsDisposed || Disposing || view.IsDisposed || view.Disposing || watcher is not null)
            {
                _ = Task.Run(() => DisposeWatcherPair(pair.Child, pair.Parent));
                return false;
            }
            watcher = pair.Child;
            parentWatcher = pair.Parent;
            return watcher is not null;
        }

        void OnPreviewActivated(object? sender, EventArgs args)
        {
            if (watcher is null && watchedPath.Length > 0) Signal();
        }
        Activated += OnPreviewActivated;
        watchTimer.Tick += (_, _) =>
        {
            if (view.IsDisposed || view.Disposing || IsDisposed || Disposing || _pageIndex != 0) return;
            var now = Environment.TickCount64;
            if (Interlocked.Exchange(ref watcherFault, 0) != 0)
            {
                DisposeWatcher();
                nextPollAt = now + 10000;
            }
            // Changes received while Busy remain dirty. Poll only for degraded
            // roots, and do not pile up network requests while a scan is active.
            if (watcher is null && watchedPath.Length > 0 && sourcePreflightCts is null && now >= nextPollAt)
            {
                nextPollAt = now + 15000;
                Signal();
            }
            var stamp = Interlocked.Read(ref changeStamp);
            if (stamp != observedStamp)
            {
                observedStamp = stamp;
                var key = NavigationSourceKey();
                RememberNavigationSourceReadiness(key.Prepared, key.Folder, false);
                InvalidateEnvironmentEvidence();
                UpdateNavigationState();
            }
            if (stamp != scheduledStamp && sourcePreflightCts is null && CanNavigateInteractively() &&
                now - Interlocked.Read(ref lastSignalAt) >= 300)
                RunSourcePreflight();
        };
        watchTimer.Start();
        view.Disposed += (_, _) =>
        {
            Activated -= OnPreviewActivated;
            watchTimer.Stop();
            watchTimer.Dispose();
            if (_sourcePresenterFresh == presenterFresh) _sourcePresenterFresh = null;
            StopSourcePreflight();
            DisposeWatcher();
            // The accepted source and environment results belong to the wizard,
            // not to the lifetime of this page. Only invalidate unaccepted evidence.
            if (acceptedStamp != Interlocked.Read(ref changeStamp)) InvalidateNavigationSourceReadiness();
        };

        TechnologyPackagePlan? acceptedPackagePlan = null;
        void RunSourcePreflight(bool preserveIdentity = true, bool followWithEnvironment = true)
        {
            StopSourcePreflight();
            acceptedStamp = -1;
            var mode = _profile.BuildMode;
            var selectedSource = _profile.SourceFolder = source.Text.Trim();
            var selectedPrepared = _profile.ReadyPublishFolder = preparedPublish.Text.Trim();
            var prepared = string.Equals(mode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase);
            var preferredProject=prepared||!preserveIdentity?null:_profile.ApiProjectPath;
            if(prepared||!preserveIdentity)SetStartupChoices(null);
            var input = prepared ? selectedPrepared : selectedSource;
            ClearProjectContract(pending: input.Length > 0);
            targetMode.Enabled=true;
            acceptedPackagePlan = null;
            _standardBuildStrategy=TechnologyBuildStrategy.DotNetPublish;
            view.PrepareVerifiedPackage.Enabled = false;
            var expected = (App: app.Text, Site: site.Text, Pool: pool.Text, Db: database.Text);
            preparedPublish.Enabled = browsePreparedPublish.Enabled = prepared;
            view.SetPreparedMode(prepared);
            if (!string.Equals(watchedPath, input, StringComparison.OrdinalIgnoreCase) || watcherPrepared != prepared)
            {
                DisposeWatcher();
                Interlocked.Exchange(ref watcherFault, 0);
                watchedPath = input;
                watcherPrepared = prepared;
            }
            nextPollAt = Environment.TickCount64 + 15000;
            var scannedStamp = Interlocked.Read(ref changeStamp);
            scheduledStamp = observedStamp = scannedStamp;
            RememberNavigationSourceReadiness(prepared, input, false);
            preparedValidation.Text = prepared ? "Checking prepared publish..." : "Not applicable for source-build mode.";
            preparedValidation.ForeColor = Color.DimGray;
            detectedRoot.Text = prepared ? "Source project not required in Prepared IIS Publish mode." : "Checking the selected source...";
            detectedRoot.ForeColor = Color.DimGray;
            // Disable readiness until the newest background result is accepted,
            // even for a recheck of the same path.
            UpdateNavigationState();
            if (input.Length == 0)
            {
                sourceTestResult.Text = "Waiting for a source or prepared publish folder...";
                sourceTestResult.ForeColor = Color.DimGray;
                return;
            }
            var request = new CancellationTokenSource();
            sourcePreflightCts = request;
            var generation = sourcePreflightGeneration;
            sourceTestResult.Text = "Running source preflight checks...";
            sourceTestResult.ForeColor = Color.RoyalBlue;
            _ = RunSourceTestsAsync();

            bool Current() => !request.IsCancellationRequested && generation == sourcePreflightGeneration &&
                scannedStamp == Interlocked.Read(ref changeStamp) &&
                !IsDisposed && !Disposing && !view.IsDisposed && !view.Disposing && _pageIndex == 0 &&
                string.Equals(mode, _profile.BuildMode, StringComparison.Ordinal) &&
                string.Equals(input, (prepared ? preparedPublish.Text : source.Text).Trim(), StringComparison.Ordinal);

            async Task RunSourceTestsAsync()
            {
                try
                {
                    await Task.Delay(200, request.Token);
                    // Attach the watcher before the first full preview; no second
                    // recursive scan just to establish initial watch coverage.
                    if (watcher is null)
                    {
                        await InstallWatcherAsync(input, prepared, request.Token);
                        if (!Current()) return;
                    }
                    var result = await InspectSourcePreviewAsync(prepared, input, request.Token, preferredProject,mode);
                    if (!Current()) return;
                    AcceptProjectContract(result.Contract, prepared, input);
                    SetStartupChoices(result.Discovery);
                    ApplyWorkflowTechnology(result);
                    if (result.Contract is { } contract)
                    {
                        if (!contract.Blocked)
                        {
                            var status = ProjectDeploymentRouter.ApplySourceDefaults(contract, _profile, input);
                            app.Text = _profile.ApplicationName;
                            site.Text = _profile.SiteName;
                            pool.Text = _profile.AppPoolName;
                            database.Text = _profile.DatabaseName;
                            targetMode.SelectedItem = _profile.TargetMode;
                            targetMode.Enabled=false;
                            app.ReadOnly = site.ReadOnly = pool.ReadOnly = true;
                            ShowDatabaseStatus(status);
                        }
                        view.PrepareVerifiedPackage.Enabled = !contract.Blocked && !prepared && contract.ProjectFile is not null;
                        detectedRoot.Text = contract.Root;
                        detectedRoot.ForeColor = contract.Blocked ? Color.Firebrick : Color.ForestGreen;
                        sourceTestResult.Text = string.Join(Environment.NewLine, result.Lines);
                        sourceTestResult.ForeColor = contract.Blocked ? Color.Firebrick : Color.ForestGreen;
                        preparedValidation.Text = contract.Detail;
                        acceptedStamp = scannedStamp;
                        RememberNavigationSourceReadiness(prepared, input, !contract.Blocked);
                        UpdateNavigationState();
                        if(!contract.Blocked&&followWithEnvironment&&Current())StartContractEnvironmentVerification();
                        AppendLog("[SOURCE][CONTRACT] " + contract.Detail);
                        return;
                    }
                    if (prepared)
                    {
                        preparedValidation.Text = result.Detail;
                        preparedValidation.ForeColor = result.Ready ? Color.ForestGreen : Color.Firebrick;
                        _profile.RequiresNode = false;
                        if(result.FrameworkMajor>0)_profile.TargetFrameworkMajor=result.FrameworkMajor;
                    }
                    else
                    {
                        _profile.ApiProjectPath = result.ProjectFile ?? string.Empty;
                        if (result.FrameworkMajor > 0) _profile.TargetFrameworkMajor = result.FrameworkMajor;
                        _profile.RequiresNode = result.RequiresNode;
                        var technology = result.Discovery?.Technology;
                        detectedRoot.Text = technology is null ? result.Detail :
                            technology.Name + (result.SourceRoot is null ? "" : "\r\n" + result.SourceRoot) +
                            (result.ProjectFile is null ? "\r\n" + result.Detail : "\r\nWeb project: " + result.ProjectFile);
                        detectedRoot.ForeColor = result.Ready ? Color.ForestGreen : Color.Firebrick;
                    }
                    app.ReadOnly = false;site.ReadOnly = pool.ReadOnly = true; // edit IIS identity only in IIS stage
                    if(result.Database is { } evidence)
                    {
                        DatabaseContract.AdoptDetection(_profile,evidence,input,preserveIdentity);
                        database.Text = _profile.DatabaseName;
                        ShowDatabaseStatus(evidence.Detail);
                    }
                    if (result.SuggestedIdentity is { Length: > 0 } inferred)
                    {
                        var simple = new string(inferred.Where(char.IsLetterOrDigit).ToArray());
                        // A new source/version is not permission to change a saved
                        // application or IIS identity. Suggest names only for blank fields.
                        if (app.Text == expected.App && string.IsNullOrWhiteSpace(app.Text)) app.Text = inferred;
                        if (site.Text == expected.Site && string.IsNullOrWhiteSpace(site.Text)) site.Text = simple;
                        // Pool has its own identity and never tracks subsequent Site edits.
                        if (pool.Text == expected.Pool && string.IsNullOrWhiteSpace(pool.Text)) pool.Text = simple + "Pool";
                        // A database name must come from an actual connection/manifest or user selection, not the app name.
                    }
                    sourceTestResult.Text = string.Join(Environment.NewLine, result.Lines);
                    sourceTestResult.ForeColor = result.Failures == 0 ? Color.ForestGreen : Color.Firebrick;
                    acceptedStamp = scannedStamp;
                    RememberNavigationSourceReadiness(prepared, input, result.Ready);
                    if(!prepared)acceptedPackagePlan=result.PackagePlan;
                    view.PrepareVerifiedPackage.Enabled=acceptedPackagePlan?.CanPrepare==true;
                    UpdateNavigationState();
                    if (!prepared) AppendLog($"Source preflight completed: {Math.Max(0, result.Lines.Length - result.Failures)} passed, {result.Failures} failed.");
                    if (followWithEnvironment && result.Ready && Current())
                        StartBackgroundVerificationIfReady();
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    InternalDiagnostics.Record(ex, "Source preflight background task");
                    if (!Current()) return;
                    // A failed inspection cannot permit generic deployment.
                    AcceptProjectContract(new("unknown", input, null, null, null, "Source contract inspection failed; re-check the selected folder.", true), prepared, input);
                    sourceTestResult.Text = "FAIL — " + SecretRedactor.Redact(ex.Message);
                    sourceTestResult.ForeColor = Color.Firebrick;
                    RememberNavigationSourceReadiness(prepared, input, false);
                    UpdateNavigationState();
                }
                finally
                {
                    if (ReferenceEquals(sourcePreflightCts, request)) sourcePreflightCts = null;
                    request.Dispose();
                }
            }
        }

        startupProject.SelectedIndexChanged += (_,_)=>
        {
            if(applyingStartupChoices||startupProject.SelectedItem is not string selected||!CanNavigateInteractively())return;
            _profile.ApiProjectPath=selected;
            // A different startup application must get its own database detection.
            _profile.DatabaseMode=DatabaseContract.Unknown;
            _profile.DatabaseSelectionSource="";
            _profile.SqlPassword=""; _profile.SqlCredentialConfigured=false;
            InvalidateNavigationSourceReadiness();InvalidateEnvironmentEvidence();
            RunSourcePreflight();
        };
        lockSource.CheckedChanged += (_, _) =>
        {
            // The path is always browse-only; locking also prevents folder changes.
            _sourceLocked = lockSource.Checked;
            browse.Enabled = !lockSource.Checked;
            lockSource.Text = lockSource.Checked ? "Source locked" : "Lock source";
        };
        browse.Click += async (_, _) =>
        {
            if (!CanNavigateInteractively()) return;
            var startingFolder = await ResolveBrowseStartAsync(source.Text, BrowseContext.Source);
            if (view.IsDisposed || view.Disposing || !CanNavigateInteractively()) return;
            using var dialog = new FolderBrowserDialog { Description = "Select the new project release/source folder", SelectedPath = startingFolder };
            if (dialog.ShowDialog(this) == DialogResult.OK && !view.IsDisposed && !view.Disposing)
            {
                if (source.Text == dialog.SelectedPath)
                {
                    InvalidateEnvironmentEvidence();
                    RunSourcePreflight();
                }
                else source.Text = dialog.SelectedPath;
                RememberBrowseSelection(dialog.SelectedPath, BrowseContext.Source);
            }
        };
        browsePreparedPublish.Click += async (_, _) =>
        {
            if (!CanNavigateInteractively()) return;
            var startingFolder = await ResolveBrowseStartAsync(preparedPublish.Text, BrowseContext.Publish);
            if (view.IsDisposed || view.Disposing || !CanNavigateInteractively()) return;
            using var dialog = new FolderBrowserDialog { Description = "Select the final prepared ASP.NET Core IIS publish folder", SelectedPath = startingFolder };
            if (dialog.ShowDialog(this) == DialogResult.OK && !view.IsDisposed && !view.Disposing)
            {
                if (preparedPublish.Text == dialog.SelectedPath)
                {
                    InvalidateEnvironmentEvidence();
                    CommitAndValidatePreparedPublish();
                }
                else preparedPublish.Text = dialog.SelectedPath;
                RememberBrowseSelection(dialog.SelectedPath, BrowseContext.Publish);
            }
        };
        void CommitAndValidatePreparedPublish()
        {
            var selected = preparedPublish.Text.Trim();
            try { selected = string.IsNullOrWhiteSpace(selected) ? string.Empty : Path.GetFullPath(selected); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { }
            if (preparedPublish.Text != selected) { preparedPublish.Text = selected; return; }
            if (!string.Equals(_profile.ReadyPublishFolder, selected, StringComparison.Ordinal))
                InvalidateEnvironmentEvidence();
            _profile.ReadyPublishFolder = selected;
            if (string.Equals(_profile.BuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase))
                RunSourcePreflight();
        }
        preparedPublish.TextChanged += (_, _) => CommitAndValidatePreparedPublish();
        source.TextChanged += (_, _) =>
        {
            _offlineDependenciesReady = false;
            _offlineDependenciesDetail = "Source changed; dependency readiness must be rechecked if required.";
            _profile.ApiProjectPath = string.Empty;
            _profile.SqlPassword = ""; _profile.SqlCredentialConfigured = false;
            _autoSelectedSqlInstance = false;
            InvalidateEnvironmentEvidence();
            RunSourcePreflight(preserveIdentity: false, followWithEnvironment: true);
        };
        app.TextChanged += (_, _) =>
        {
            var previous = _profile.ApplicationName;
            _profile.ApplicationName = app.Text.Trim();
            if (!string.IsNullOrWhiteSpace(_profile.ApplicationName))
                _profile.HostingRoot = UpdateAutoHostingRootForApplicationName(_profile.HostingRoot, previous, _profile.ApplicationName);
            UpdateNavigationState();
        };
        site.TextChanged += (_, _) => { _profile.SiteName = site.Text.Trim(); UpdateNavigationState(); };
        pool.TextChanged += (_, _) => { _profile.AppPoolName = pool.Text.Trim(); UpdateNavigationState(); };
        // Database name is only a detected, read-only summary on this page.
        void RefreshModeMeaning() => modeMeaning.Text = _profile.BuildMode switch
        {
            "Fast Local Test" => "Compile/test only. The IIS website is NOT updated, so the browser can still show the previously hosted version.",
            "Fast IIS Update" => "Uses a verified successful staging artifact for unchanged inputs; frontend-only builds require an explicit independent frontend contract. Otherwise performs a fresh full publish. IIS, health and rollback checks remain mandatory.",
            "Full IIS Deploy" => "Complete publish, IIS/database preparation, health check and rollback protection.",
            "Prepared IIS Publish" => "Direct deploy of an already-built IIS publish. npm, frontend build, dotnet restore/build/publish and dependency sync are bypassed.",
            _ => "Uses the selected prepared-source/publish workflow."
        };
        targetMode.SelectedIndexChanged += (_, _) =>
        {
            var selected = targetMode.SelectedItem?.ToString() ?? "Local Server";
            if (_profile.TargetMode == selected) return;
            _deployment.CancelSourceInventoryPrefetch();
            _profile.TargetMode = selected;
            _profile.TargetHost = selected == "Local Server" ? Environment.MachineName : string.Empty;
            _profile.RemoteUserName = "";
            _profile.RemotePassword = "";
            InvalidateEnvironmentEvidence();
            _sql.Connections.Invalidate(_profile, "Deployment target changed");
            UpdateNavigationState();
        };
        buildMode.SelectedIndexChanged += (_, _) => { SelectBuildMode(buildMode.SelectedItem?.ToString() ?? "Fast Local Test"); InvalidateEnvironmentEvidence(); RefreshModeMeaning(); InvalidateDependencyReadiness("Build mode changed; dependency readiness must be rechecked if required."); if (_profile.BuildMode == "Prepared IIS Publish") CommitAndValidatePreparedPublish(); else RunSourcePreflight(); };
        // Package preparation belongs to Project Source. Only trusted, fresh source
        // evidence enables it. A verified package is not a successful deployment.
        view.PrepareVerifiedPackage.Click += async (_, _) =>
        {
            if (!CanNavigateInteractively() || !presenterFresh() || _profile.BuildMode == "Prepared IIS Publish") return;
            var contract=CurrentProjectContract;
            if(contract is not null&&contract is not { Blocked:false, ProjectFile:not null })return;
            if(contract is null&&acceptedPackagePlan?.CanPrepare!=true)return;
            if (MessageBox.Show(this,
                "Build a verified package from the trusted selected source using the current dependency policy? Build scripts execute with your account permissions. No GWD IIS or database deployment will be performed.",
                "Confirm source build", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            var key = NavigationSourceKey();
            var owner = _profile;
            if(contract is null)
            {
                var snapshot=owner.SnapshotForHealth();
                await BusyAsync(view.PrepareVerifiedPackage,async () =>
                {
                    var package=await Task.Run(()=>_deployment.PrepareTechnologyPackageAsync(snapshot));
                    if(IsDisposed||Disposing)return;
                    AppendLog("[SOURCE][PACKAGE] Verified technology package (not deployed): "+package);
                    if(view.IsDisposed||view.Disposing||!ReferenceEquals(owner,_profile)||key!=NavigationSourceKey()||!presenterFresh())return;
                    sourceTestResult.Text="Package prepared (NOT DEPLOYED): "+package+"\r\nIIS activation for this package-only path requires the next engine integration.";
                    sourceTestResult.ForeColor=Color.ForestGreen;
                });
                if(!view.IsDisposed&&!view.Disposing)view.PrepareVerifiedPackage.Enabled=presenterFresh()&&acceptedPackagePlan?.CanPrepare==true;
                return;
            }
            var request = ProjectDeploymentRouter.CapturePackagePreparation(contract, owner);
            var packageSucceeded = false;
            _v345CleanupCancellation?.Cancel();
            await BusyAsync(view.PrepareVerifiedPackage, async () =>
            {
                var progress = new Progress<string>(line => { if (!IsDisposed && !Disposing) AppendLog(line); });
                var package = await Task.Run(() => ProjectDeploymentRouter.PreparePackageAsync(contract, request, progress));
                if (IsDisposed || Disposing) return;
                AppendLog("[SOURCE][PACKAGE] Verified package (not deployed): " + package);
                if (view.IsDisposed || view.Disposing || !ReferenceEquals(owner, _profile) ||
                    key != NavigationSourceKey() || CurrentProjectContract != contract || !presenterFresh())
                {
                    AppendLog("[SOURCE][PACKAGE] Source selection changed; package was not adopted into the profile.");
                    return;
                }
                preparedPublish.Text = package;
                sourceTestResult.Text = "SUCCESS — Verified package ready (not deployed): " + package;
                sourceTestResult.ForeColor = Color.ForestGreen;
                packageSucceeded = true;
            });
            if (packageSucceeded) StartV345Cleanup();
            if (!view.IsDisposed && !view.Disposing)
                view.PrepareVerifiedPackage.Enabled = presenterFresh() &&
                    CurrentProjectContract is { Blocked: false, ProjectFile: not null } &&
                    _profile.BuildMode != "Prepared IIS Publish";
        };
        recheckSource.Click += (_, _) =>
        {
            if (!CanNavigateInteractively()) return;
            InvalidateNavigationSourceReadiness();
            InvalidateEnvironmentEvidence();
            RunSourcePreflight();
        };
        RefreshModeMeaning();
        RefreshDependencySummary();
        // Start only with a WinForms message pump; later page visits already have a handle.
        if (IsHandleCreated) RunSourcePreflight();
        else
        {
            void RunInitialSourceTests(object? sender, EventArgs args)
            {
                Shown -= RunInitialSourceTests;
                if (!view.IsDisposed && _pageIndex == 0) RunSourcePreflight();
            }
            Shown += RunInitialSourceTests;
            view.Disposed += (_, _) => Shown -= RunInitialSourceTests;
        }
    }

    private void BuildTargetPage()
    {
        _pageTitle.Text = "Remote server settings";
        _pageDescription.Text = "Configure only the selected remote server. Project identity and source metadata are on Project Source.";
        var savedCredential = _appData.GetRemoteCredential(out var savedCredentialGeneration);
        Guid? generation = savedCredential.Remember &&
            string.Equals(savedCredential.UserName, _profile.RemoteUserName, StringComparison.Ordinal) &&
            string.Equals(savedCredential.Password, _profile.RemotePassword, StringComparison.Ordinal) &&
            (!string.Equals(_profile.TargetMode, "Remote IIS Server", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(savedCredential.Host, _profile.TargetHost, StringComparison.Ordinal))
            ? savedCredentialGeneration : null;
        var view = new UI.Pages.DeploymentTargetView(_profile.TargetHost, _profile.RemoteUserName, _profile.RemotePassword,
            _profile.RemoteWinRmPort, _profile.RemoteUseSsl, generation.HasValue);
        var host = view.Host;
        var remoteUser = view.RemoteUser;
        var remotePassword = view.RemotePassword;
        var remotePort = view.RemotePort;
        var remoteSsl = view.RemoteSsl;
        var rememberRemote = view.RememberRemote;
        var testRemote = view.TestRemote;
        var remoteState = view.RemoteState;
        _content.Controls.Add(view);

        bool IsValidIpv4(string value) => IPAddress.TryParse(value?.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && string.Equals(ip.ToString(), value?.Trim(), StringComparison.Ordinal);
        bool ValidateRemoteInputs(bool showMessage)
        {
            if (!IsRemoteTarget) return true;
            var ipText = host.Text.Trim(); string? error = null; Control? focus = null;
            if (string.IsNullOrWhiteSpace(ipText) || !IsValidIpv4(ipText)) { error = "Enter a valid IPv4 address for the remote IIS server (example: 192.168.1.50)."; focus = host; }
            else if (string.IsNullOrWhiteSpace(remoteUser.Text)) { error = "Remote User is required before testing or continuing."; focus = remoteUser; }
            else if (string.IsNullOrWhiteSpace(remotePassword.Text)) { error = "Remote Password is required before testing or continuing."; focus = remotePassword; }
            if (error is null) return true;
            remoteState.Text = "Remote target validation failed — " + error; remoteState.ForeColor = Color.Firebrick;
            if (showMessage) MessageBox.Show(this, error, "Remote target validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            focus?.Focus(); return false;
        }
        void QueueRememberedRemoteCredential()
        {
            // Host is not a credential when the Local Server mode is selected.
            // Do not overwrite a stored remote host with the cleared local UI.
            if (rememberRemote.Checked && generation is Guid currentGeneration &&
                IsRemoteTarget)
            {
                var values = (Host: host.Text.Trim(), User: remoteUser.Text.Trim(), Password: remotePassword.Text);
                QueueDeferredSettingsSave("remote-credential", () =>
                {
                    // A different instance or an explicit opt-out can retire this generation.
                    _appData.SaveRememberedRemoteCredential(currentGeneration, values.Host, values.User, values.Password);
                });
            }
        }
        remoteUser.TextChanged += (_, _) => { _profile.RemoteUserName = remoteUser.Text.Trim(); QueueRememberedRemoteCredential(); UpdateNavigationState(); };
        remotePassword.TextChanged += (_, _) => { _profile.RemotePassword = remotePassword.Text; QueueRememberedRemoteCredential(); UpdateNavigationState(); };
        remotePort.ValueChanged += (_, _) => _profile.RemoteWinRmPort = (int)remotePort.Value;
        remoteSsl.CheckedChanged += (_, _) => _profile.RemoteUseSsl = remoteSsl.Checked;
        var changingRememberState = false;
        rememberRemote.CheckedChanged += (_, _) =>
        {
            if (changingRememberState) return;
            CancelDeferredSettingsSave("remote-credential");
            var remember = rememberRemote.Checked;
            try
            {
                // Immediate barrier under the same persistent writer. Already
                // enqueued older edits cannot write back after this returns.
                var saved = _appData.SetRemoteCredentialPreference(host.Text.Trim(), remoteUser.Text.Trim(), remotePassword.Text, remember);
                generation = remember ? saved : null;
            }
            catch (Exception ex)
            {
                changingRememberState = true;
                try { rememberRemote.Checked = !remember; }
                finally { changingRememberState = false; }
                InternalDiagnostics.Record(new IOException("Remote preference write failed (" + ex.GetType().Name + ")."), "Save Settings");
                NotifyUi(UiNoticeKind.Warning, "The remote credential preference was not saved.");
            }
        };
        remoteUser.Leave += (_, _) => FlushDeferredSettingsSaves();
        remotePassword.Leave += (_, _) => FlushDeferredSettingsSaves();
        host.Leave += (_, _) => FlushDeferredSettingsSaves();
        testRemote.Click += async (_, _) =>
        {
            if (!CanNavigateInteractively() || !ValidateRemoteInputs(showMessage: true)) return;
            await BusyAsync(testRemote, async () =>
            {
            try
            {
                testRemote.Enabled = false; remoteState.Text = "Checking remote server...";
                var rr = await _remote.CheckReadinessAsync(_profile);
                if (!rr.Connected && IsCredentialFailure(rr.Detail)) throw new InvalidOperationException("Remote username or password is incorrect.");
                remoteState.Text = rr.Detail; remoteState.ForeColor = rr.Connected && rr.IsAdministrator ? Color.ForestGreen : Color.Firebrick;
                if (rr.Connected && rr.IsAdministrator && (!rr.IisInstalled || !rr.HostingBundleInstalled))
                {
                    remoteState.Text += " Preparing missing prerequisites..."; await _remote.BootstrapAsync(_profile);
                    var rr2 = await _remote.CheckReadinessAsync(_profile); remoteState.Text = rr2.Detail;
                    remoteState.ForeColor = rr2.Connected && rr2.IsAdministrator && rr2.IisInstalled && rr2.HostingBundleInstalled ? Color.ForestGreen : Color.DarkOrange;
                }
            }
            catch (Exception ex) { remoteState.Text = "Remote NOT READY — " + GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(ex.Message); remoteState.ForeColor = Color.Firebrick; InternalDiagnostics.Record(ex, "Remote readiness test"); }
            finally { if (!testRemote.IsDisposed) testRemote.Enabled = IsRemoteTarget; }
            });
        };
        host.TextChanged += (_, _) =>
        {
            if (!string.Equals(_profile.TargetHost, host.Text.Trim(), StringComparison.Ordinal)) InvalidateEnvironmentEvidence();
            _profile.TargetHost = host.Text.Trim();
            if (IsRemoteTarget)
            {
                var valid = IsValidIpv4(host.Text); remoteState.Text = valid ? "IPv4 format valid. Remote readiness not tested." : "Enter IPv4 only, for example 192.168.1.50.";
                remoteState.ForeColor = valid ? Color.DimGray : Color.Firebrick;
            }
            QueueRememberedRemoteCredential();
            UpdateNavigationState();
        };
        UpdateNavigationState();
    }

}
