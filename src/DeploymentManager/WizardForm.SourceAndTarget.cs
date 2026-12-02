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
            _profile.ReadyPublishFolder, _profile.DeploymentRepositoryFolder, _profile.WorkspaceRoot);
        var source = view.Source;
        var browse = view.Browse;
        var lockSource = view.LockSource;
        var saveProfile = view.SaveProfile;
        var loadProfile = view.LoadProfile;
        var exportSource = view.ExportSource;
        var detectedRoot = view.DetectedRoot;
        var app = view.App;
        var site = view.SiteInput;
        var database = view.Database;
        var buildMode = view.BuildMode;
        var modeMeaning = view.ModeMeaning;
        var preparedPublish = view.PreparedPublish;
        var browsePreparedPublish = view.BrowsePreparedPublish;
        var preparedValidation = view.PreparedValidation;
        var sourceTestResult = view.SourceTestResult;
        var recheckSource = view.RecheckSource;
        _saveProfileAction = saveProfile;
        _loadProfileAction = loadProfile;
        _lockSourceAction = lockSource;
        _exportSourceAction = exportSource;
        _content.Controls.Add(view);
        view.OpenDependencies.Click += (_, _) => OpenDependencyCenter();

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

        void RunSourcePreflight(bool preserveIdentity = true, bool followWithEnvironment = true)
        {
            StopSourcePreflight();
            acceptedStamp = -1;
            var mode = _profile.BuildMode;
            var selectedSource = _profile.SourceFolder = source.Text.Trim();
            var selectedPrepared = _profile.ReadyPublishFolder = preparedPublish.Text.Trim();
            var prepared = string.Equals(mode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase);
            var input = prepared ? selectedPrepared : selectedSource;
            var expected = (App: app.Text, Site: site.Text, Db: database.Text);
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
                    var result = await InspectSourcePreviewAsync(prepared, input, request.Token);
                    if (!Current()) return;
                    if (prepared)
                    {
                        preparedValidation.Text = result.Detail;
                        preparedValidation.ForeColor = result.Ready ? Color.ForestGreen : Color.Firebrick;
                        _profile.RequiresNode = false;
                    }
                    else
                    {
                        _profile.ApiProjectPath = result.ProjectFile ?? string.Empty;
                        if (result.ProjectFile is not null) _profile.TargetFrameworkMajor = result.FrameworkMajor;
                        _profile.RequiresNode = result.RequiresNode;
                        detectedRoot.Text = result.ProjectFile is null ? result.Detail : result.SourceRoot + "\r\nWeb project: " + result.ProjectFile;
                        detectedRoot.ForeColor = result.Ready ? Color.ForestGreen : Color.Firebrick;
                    }
                    if (result.SuggestedIdentity is { Length: > 0 } inferred)
                    {
                        var simple = new string(inferred.Where(char.IsLetterOrDigit).ToArray());
                        if (app.Text == expected.App && (string.IsNullOrWhiteSpace(app.Text) || (!preserveIdentity && !prepared))) app.Text = inferred;
                        if (site.Text == expected.Site && (string.IsNullOrWhiteSpace(site.Text) || (!preserveIdentity && !prepared))) site.Text = simple;
                        if (database.Text == expected.Db && (string.IsNullOrWhiteSpace(database.Text) || (!preserveIdentity && !prepared))) database.Text = simple;
                    }
                    sourceTestResult.Text = string.Join(Environment.NewLine, result.Lines);
                    sourceTestResult.ForeColor = result.Failures == 0 ? Color.ForestGreen : Color.Firebrick;
                    acceptedStamp = scannedStamp;
                    RememberNavigationSourceReadiness(prepared, input, result.Ready);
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

        lockSource.CheckedChanged += (_, _) =>
        {
            // The path is always browse-only; locking also prevents folder changes.
            _sourceLocked = lockSource.Checked;
            browse.Enabled = !lockSource.Checked;
            lockSource.Text = lockSource.Checked ? "Source locked" : "Lock source";
        };
        saveProfile.Click += (_, _) =>
        {
            if (!CanNavigateInteractively()) return;
            Directory.CreateDirectory(ProfilesFolder);
            using var dialog = new SaveFileDialog { Title = "Save deployment profile", Filter = "Deployment profile (*.json)|*.json", InitialDirectory = ProfilesFolder, FileName = string.IsNullOrWhiteSpace(_profile.ApplicationName) ? "deployment-profile.json" : _profile.ApplicationName.Replace(" ", "-") + ".json" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            var dto = DeploymentProfileSnapshot.From(_profile, lockSource.Checked);
            File.WriteAllText(dialog.FileName, JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
            AppendLog("[PROFILE] Saved: " + dialog.FileName + " (secrets excluded)");
            NotifyUi(UiNoticeKind.Success, "Profile saved (credentials excluded).");
        };
        loadProfile.Click += (_, _) =>
        {
            if (!CanNavigateInteractively()) return;
            Directory.CreateDirectory(ProfilesFolder);
            using var dialog = new OpenFileDialog { Title = "Load deployment profile", Filter = "Deployment profile (*.json)|*.json", InitialDirectory = ProfilesFolder };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                var dto = JsonSerializer.Deserialize<DeploymentProfileSnapshot>(File.ReadAllText(dialog.FileName)) ?? throw new InvalidDataException("Profile is empty.");
                // Validate required serialized fields before mutating the live profile.
                if (dto.ApplicationName is null || dto.SiteName is null || dto.DatabaseName is null ||
                    dto.SourceFolder is null || dto.ReadyPublishFolder is null || dto.BuildMode is null ||
                    dto.DependencyResolutionMode is null || dto.DeploymentRepositoryFolder is null || dto.WorkspaceRoot is null)
                    throw new InvalidDataException("Profile is missing required fields.");
                FlushDeferredSettingsSaves();
                var sqlIdentityChanged = !string.Equals(_profile.SqlInstance, dto.SqlInstance, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(_profile.SqlUserName, dto.SqlUserName, StringComparison.OrdinalIgnoreCase) ||
                    _profile.UseWindowsAuthentication != dto.UseWindowsAuthentication;
                dto.ApplyTo(_profile);
                _profile.DependencyResolutionMode = NormalizeDependencyMode(_profile.DependencyResolutionMode);
                _profile.OfflineBuild = _profile.DependencyResolutionMode == "Offline Only";
                SaveDependencyMode(_profile.DependencyResolutionMode);
                if (sqlIdentityChanged)
                {
                    _profile.SqlPassword = string.Empty;
                    _profile.SqlCredentialConfigured = false;
                }
                _sourceLocked = dto.SourceLocked;
                _profile.InstallerCacheFolder = Path.Combine(_profile.DeploymentRepositoryFolder, "Installers");
                if (!string.IsNullOrWhiteSpace(_profile.DeploymentRepositoryFolder))
                    SaveFolderSetting("repository", _profile.DeploymentRepositoryFolder, _appData.SaveDeploymentRepositoryFolder, defer: false);
                if (!string.IsNullOrWhiteSpace(_profile.WorkspaceRoot))
                    SaveFolderSetting("workspace", _profile.WorkspaceRoot, _appData.SaveWorkspaceRoot, defer: false);
                _offlineDependenciesReady = false;
                InvalidateEnvironmentEvidence();
                InvalidateNavigationSourceReadiness();
                // Reconstruct once from the complete snapshot. Intermediate
                // TextChanged events must not overwrite imported identity.
                RebuildCurrentPage();
                AppendLog("[PROFILE] Loaded: " + dialog.FileName + " (secrets remain session-only)");
                NotifyUi(UiNoticeKind.Info, "Profile loaded.");
            }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Load deployment profile"); MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Profile", MessageBoxButtons.OK, MessageBoxIcon.Error); }
        };
        exportSource.Click += (_, _) =>
        {
            if (!CanNavigateInteractively()) return;
            var src = source.Text.Trim(); if (!Directory.Exists(src)) { MessageBox.Show(this, "Select a valid source folder first.", "Clean Source Export", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            using var options = new CleanExportOptionsForm(); if (options.ShowDialog(this) != DialogResult.OK) return;
            using var dialog = new SaveFileDialog { Title = "Export clean source ZIP", Filter = "ZIP archive (*.zip)|*.zip", FileName = $"{SanitizeFileName(_profile.ApplicationName)}-Last-Sources.zip" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try { ExportCleanSourceWithProgress(src, dialog.FileName, options.Exclusions); MessageBox.Show(this, "Clean source ZIP created successfully.\r\n" + dialog.FileName, "Clean Source Export", MessageBoxButtons.OK, MessageBoxIcon.Information); AppendLog("[EXPORT] Clean source ZIP: " + dialog.FileName); }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Clean source export"); MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Clean Source Export", MessageBoxButtons.OK, MessageBoxIcon.Error); }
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
            InvalidateEnvironmentEvidence();
            RunSourcePreflight(preserveIdentity: false, followWithEnvironment: true);
        };
        app.TextChanged += (_, _) => { _profile.ApplicationName = app.Text.Trim(); UpdateNavigationState(); };
        site.TextChanged += (_, _) => { _profile.SiteName = site.Text.Trim(); _profile.AppPoolName = _profile.SiteName; UpdateNavigationState(); };
        database.TextChanged += (_, _) => { _profile.DatabaseName = database.Text.Trim(); UpdateNavigationState(); };
        void RefreshModeMeaning() => modeMeaning.Text = _profile.BuildMode switch
        {
            "Fast Local Test" => "Compile/test only. The IIS website is NOT updated, so the browser can still show the previously hosted version.",
            "Fast IIS Update" => "Uses a verified successful staging artifact for unchanged inputs; frontend-only builds require an explicit independent frontend contract. Otherwise performs a fresh full publish. IIS, health and rollback checks remain mandatory.",
            "Full IIS Deploy" => "Complete publish, IIS/database preparation, health check and rollback protection.",
            "Prepared IIS Publish" => "Direct deploy of an already-built IIS publish. npm, frontend build, dotnet restore/build/publish and dependency sync are bypassed.",
            _ => "Uses the selected prepared-source/publish workflow."
        };
        buildMode.SelectedIndexChanged += (_, _) => { _profile.BuildMode = buildMode.SelectedItem?.ToString() ?? "Fast Local Test"; InvalidateEnvironmentEvidence(); RefreshModeMeaning(); InvalidateDependencyReadiness("Build mode changed; dependency readiness must be rechecked if required."); if (_profile.BuildMode == "Prepared IIS Publish") CommitAndValidatePreparedPublish(); else RunSourcePreflight(); };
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
        _pageTitle.Text = "Target and deployment identity";
        _pageDescription.Text = "Configure deployment identity, local/remote target, and prepared publish input when applicable.";
        var savedCredential = _appData.GetRemoteCredential(out var savedCredentialGeneration);
        Guid? generation = savedCredential.Remember &&
            string.Equals(savedCredential.UserName, _profile.RemoteUserName, StringComparison.Ordinal) &&
            string.Equals(savedCredential.Password, _profile.RemotePassword, StringComparison.Ordinal) &&
            (!string.Equals(_profile.TargetMode, "Remote IIS Server", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(savedCredential.Host, _profile.TargetHost, StringComparison.Ordinal))
            ? savedCredentialGeneration : null;
        var view = new UI.Pages.DeploymentTargetView(!string.IsNullOrWhiteSpace(_profile.SourceFolder) || _profile.BuildMode == "Prepared IIS Publish",
            _profile.ApplicationName, _profile.SiteName, _profile.DatabaseName, _profile.TargetMode,
            _profile.TargetHost, _profile.RemoteUserName, _profile.RemotePassword, _profile.RemoteWinRmPort,
            _profile.RemoteUseSsl, savedCredential.Remember, _profile.ReadyPublishFolder);
        var appName = view.AppName;
        var siteName = view.SiteName;
        var databaseName = view.DatabaseName;
        var targetMode = view.TargetMode;
        var host = view.Host;
        var remoteUser = view.RemoteUser;
        var remotePassword = view.RemotePassword;
        var remotePort = view.RemotePort;
        var remoteSsl = view.RemoteSsl;
        var rememberRemote = view.RememberRemote;
        var testRemote = view.TestRemote;
        var remoteState = view.RemoteState;
        var publish = view.Publish;
        var browsePublish = view.BrowsePublish;
        var detected = view.Detected;
        var framework = view.Framework;
        var node = view.Node;
        var modeHelp = view.ModeHelp;
        _content.Controls.Add(view);

        async Task RefreshDetectedAsync()
        {
            var ready = _profile.BuildMode == "Prepared IIS Publish";
            publish.Enabled = browsePublish.Enabled = ready;
            if (ready)
            {
                detected.Text = "Prepared Publish: VALIDATION REQUIRED — source build is bypassed.";
                framework.Text = "Runtime/Hosting Bundle is still validated on the target machine.";
                node.Text = "Node.js/npm not required by Deployment Manager.";
                modeHelp.Text = "Use this when Visual Studio or another build machine has already produced a publish folder. The wizard only performs server/database/IIS deployment steps.";
                _profile.RequiresNode = false;
            }
            else
            {
                var sourceFolder = _profile.SourceFolder;
                var buildMode = _profile.BuildMode;
                using var request = new CancellationTokenSource();
                void Stop(object? sender, EventArgs args) => request.Cancel();
                view.Disposed += Stop;
                detected.Text = "Checking the selected source...";
                try
                {
                    var result = await InspectSourcePreviewAsync(false, sourceFolder, request.Token);
                    if (request.IsCancellationRequested || view.IsDisposed || view.Disposing || IsDisposed || Disposing ||
                        _pageIndex != 1 || _profile.SourceFolder != sourceFolder || _profile.BuildMode != buildMode) return;
                    detected.Text = result.ProjectFile ?? "Not detected";
                    framework.Text = result.ProjectFile is null ? "—" : $".NET {result.FrameworkMajor}";
                    node.Text = result.ProjectFile is null ? "—" : result.RequiresNode ? "Node.js/npm detected" : "No Node.js frontend detected";
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    InternalDiagnostics.Record(ex, "Target source preview");
                    if (view.IsDisposed || view.Disposing || IsDisposed || Disposing || _pageIndex != 1 ||
                        _profile.SourceFolder != sourceFolder || _profile.BuildMode != buildMode) return;
                    detected.Text = "Source preview unavailable.";
                }
                finally { view.Disposed -= Stop; }
                modeHelp.Text = _profile.BuildMode == "Visual Studio prepared"
                    ? "Open/build the solution once in Visual Studio first. Deployment Manager skips dependency restore where possible, but still performs the final frontend build (if needed) and dotnet publish."
                    : _profile.BuildMode == "Fast Local Test"
                        ? "Fast Local Test performs only change-aware frontend and incremental backend builds. It does not run dotnet publish, stage files, modify IIS, or prepare rollback."
                        : _profile.BuildMode == "Fast IIS Update"
                            ? "Fast IIS Update verifies the last successful build artifact and source fingerprints. Unchanged inputs can reuse it; uncertain or changed inputs fall back to a fresh publish. Frontend-only mode requires an explicit project contract."
                            : "Full IIS Deploy creates a new publish and performs the complete IIS and database workflow.";
            }
            UpdateNavigationState();
        }

        bool IsValidIpv4(string value) => IPAddress.TryParse(value?.Trim(), out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && string.Equals(ip.ToString(), value?.Trim(), StringComparison.Ordinal);
        bool ValidateRemoteInputs(bool showMessage)
        {
            if (!string.Equals(targetMode.SelectedItem?.ToString(), "Remote IIS Server", StringComparison.OrdinalIgnoreCase)) return true;
            var ipText = host.Text.Trim(); string? error = null; Control? focus = null;
            if (string.IsNullOrWhiteSpace(ipText) || !IsValidIpv4(ipText)) { error = "Enter a valid IPv4 address for the remote IIS server (example: 192.168.1.50)."; focus = host; }
            else if (string.IsNullOrWhiteSpace(remoteUser.Text)) { error = "Remote User is required before testing or continuing."; focus = remoteUser; }
            else if (string.IsNullOrWhiteSpace(remotePassword.Text)) { error = "Remote Password is required before testing or continuing."; focus = remotePassword; }
            if (error is null) return true;
            remoteState.Text = "Remote target validation failed — " + error; remoteState.ForeColor = Color.Firebrick;
            if (showMessage) MessageBox.Show(this, error, "Remote target validation", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            focus?.Focus(); return false;
        }
        void ApplyTargetModeState()
        {
            _profile.TargetMode = targetMode.SelectedItem?.ToString() ?? "Local Server";
            var remoteSelected = _profile.TargetMode == "Remote IIS Server";
            host.Enabled = remoteUser.Enabled = remotePassword.Enabled = remotePort.Enabled = remoteSsl.Enabled = rememberRemote.Enabled = testRemote.Enabled = remoteSelected;
            remoteState.Text = remoteSelected ? "Remote readiness not tested." : "Local deployment selected.";
            remoteState.ForeColor = Color.DimGray;
            if (!remoteSelected) { _profile.TargetHost = Environment.MachineName; host.Text = string.Empty; }
        }
        targetMode.SelectedIndexChanged += (_, _) =>
        {
            // The remote host control is cleared in Local mode. Commit any
            // pending remote credentials while their original host is visible.
            FlushDeferredSettingsSaves();
            InvalidateEnvironmentEvidence();
            ApplyTargetModeState();
            UpdateNavigationState();
        };
        ApplyTargetModeState();
        void QueueRememberedRemoteCredential()
        {
            // Host is not a credential when the Local Server mode is selected.
            // Do not overwrite a stored remote host with the cleared local UI.
            if (rememberRemote.Checked && generation is Guid currentGeneration &&
                string.Equals(targetMode.SelectedItem?.ToString(), "Remote IIS Server", StringComparison.OrdinalIgnoreCase))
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
            finally { if (!testRemote.IsDisposed) testRemote.Enabled = string.Equals(targetMode.SelectedItem?.ToString(), "Remote IIS Server", StringComparison.OrdinalIgnoreCase); }
            });
        };
        browsePublish.Click += async (_, _) =>
        {
            if (!CanNavigateInteractively()) return;
            var startingFolder = await ResolveBrowseStartAsync(publish.Text, BrowseContext.Publish);
            if (view.IsDisposed || view.Disposing || !CanNavigateInteractively()) return;
            using var dialog = new FolderBrowserDialog { Description = "Select the already-published application folder", SelectedPath = startingFolder };
            if (dialog.ShowDialog(this) == DialogResult.OK) { publish.Text = dialog.SelectedPath; RememberBrowseSelection(dialog.SelectedPath, BrowseContext.Publish); }
        };
        appName.TextChanged += (_, _) =>
        {
            var previousApplicationName = _profile.ApplicationName; _profile.ApplicationName = appName.Text.Trim();
            _profile.HostingRoot = UpdateAutoHostingRootForApplicationName(_profile.HostingRoot, previousApplicationName, _profile.ApplicationName);
            SaveIdentitySettings(defer: true);
            SaveHostingSettings(defer: true);
        };
        siteName.TextChanged += (_, _) => { _profile.SiteName = siteName.Text.Trim(); _profile.AppPoolName = _profile.SiteName; SaveIdentitySettings(defer: true); UpdateNavigationState(); };
        databaseName.TextChanged += (_, _) => { _profile.DatabaseName = databaseName.Text.Trim(); SaveIdentitySettings(defer: true); UpdateNavigationState(); };
        appName.Leave += (_, _) => FlushDeferredSettingsSaves();
        siteName.Leave += (_, _) => FlushDeferredSettingsSaves();
        databaseName.Leave += (_, _) => FlushDeferredSettingsSaves();
        host.TextChanged += (_, _) =>
        {
            if (!string.Equals(_profile.TargetHost, host.Text.Trim(), StringComparison.Ordinal)) InvalidateEnvironmentEvidence();
            _profile.TargetHost = host.Text.Trim();
            if (string.Equals(targetMode.SelectedItem?.ToString(), "Remote IIS Server", StringComparison.OrdinalIgnoreCase))
            {
                var valid = IsValidIpv4(host.Text); remoteState.Text = valid ? "IPv4 format valid. Remote readiness not tested." : "Enter IPv4 only, for example 192.168.1.50.";
                remoteState.ForeColor = valid ? Color.DimGray : Color.Firebrick;
            }
            QueueRememberedRemoteCredential();
            UpdateNavigationState();
        };
        publish.TextChanged += (_, _) => { InvalidateEnvironmentEvidence(); _profile.ReadyPublishFolder = publish.Text.Trim(); UpdateNavigationState(); };
        _ = RefreshDetectedAsync();
    }

}
