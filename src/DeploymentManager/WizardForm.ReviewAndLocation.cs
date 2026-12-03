using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text.Json;
using System.IO.Compression;
using GenericWeb.DeploymentManager.UI.Pages;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private void BuildDeploymentLocationPage()
    {
        _pageTitle.Text = "Deployment location";
        _pageDescription.Text = "Choose the IIS hosting folder. For first-install creation, use a dedicated empty folder outside every existing IIS site, for example C:\\WebSites\\MyApp. Default web root takeover is not automatic.";
        var fallbackRoot = Path.Combine(@"C:\inetpub\wwwroot", SafeApplicationFolderName(_profile.ApplicationName));
        var view = new DeploymentLocationView(_profile.ApplicationName, _profile.HostingRoot, _profile.DeploymentLayout,
            _profile.UseDefaultIisWebsite, _profile.CleanupPreviousDeployments, fallbackRoot);
        _locationView = view;
        _content.Controls.Add(view);
        view.Activate(choice =>
        {
            _profile.UseDefaultIisWebsite = choice.UseDefault;
            _profile.HostingRoot = choice.Folder;
            _profile.DeploymentLayout = choice.Layout;
            _profile.CleanupPreviousDeployments = choice.CleanupOlder;
            if (_profile.UseDefaultIisWebsite) { _profile.HttpPort = 80; _profile.HostHeader = string.Empty; }
            // Project-specific settings are written only by Save Project Profile.
            UpdateNavigationState();
        }, FlushDeferredSettingsSaves);
        view.PublishCurrent();
    }

    private double _reviewSplitRatio = 0.42;

    private void BuildReviewPage()
    {
        _pageTitle.Text = "Review and deploy";
        _pageDescription.Text = "Review the plan. Depending on Build mode, Deploy either builds the source or uses prepared publish files, then prepares the database, configures IIS, and performs runtime verification when required by the selected protection policy.";
        var deploymentReady = (CurrentProjectResult == "Successful" && !string.IsNullOrWhiteSpace(_lastSuccessfulPublishPath)) || Directory.Exists(_profile.HostingRoot);
        var host = IisEndpoint.DisplayHost(_profile);
        var siteUrl = _profile.HttpPort == 80 ? $"http://{host}" : $"http://{host}:{_profile.HttpPort}";
        var folder = string.IsNullOrWhiteSpace(_lastSuccessfulPublishPath) ? _profile.HostingRoot : _lastSuccessfulPublishPath;
        var state = new ReviewStageState(_profile.BuildMode, DescribeReview(), _deploymentStatus,
            _profile.CreateBackupBeforeDeployment, _appData.GetSettings().KeepPreviousDeployment || _profile.KeepPreviousDeploymentForRollback,
            _profile.PreviousDeploymentRetentionCount, _operationRunning, deploymentReady,
            _activity.Text, _deploymentElapsedText, ReviewElapsedColor(), _logViewMode.ToString(), _reviewSplitRatio,
            _profile.ApplicationBackupRetentionDays, _profile.AutomaticallyCleanExpiredApplicationBackups);
        var view = new ReviewStageView(state, _log);
        _reviewView = view;
        _content.Controls.Add(view);
        view.Activate(new ReviewStageActions(
            index =>
            {
                SelectBuildMode(index switch { 1 => "Fast IIS Update", 2 => "Full IIS Deploy", _ => "Fast Local Test" });
                InvalidateEnvironmentEvidence();
                InvalidateDependencyReadiness("Build mode changed; dependency readiness must be rechecked if required.");
                UpdateDashboard();
                return DescribeReview();
            },
            (backup, keep, count) =>
            {
                if (backup.HasValue) _profile.CreateBackupBeforeDeployment = backup.Value;
                if (count.HasValue) _profile.PreviousDeploymentRetentionCount = count.Value;
                UpdateNavigationState(); // Changing recovery policy makes the selected profile dirty.
            },
            selected =>
            {
                if (Enum.TryParse<LogViewMode>(selected, out var mode)) { _logViewMode = mode; RenderVisibleLog(); }
            },
            ratio => _reviewSplitRatio = ratio,
            () => OpenSiteWithBrowser(siteUrl, new BrowserChoice("System Default", null)),
            () => OpenTarget(folder!),
            (days, cleanExpired) =>
            {
                if (days.HasValue) _profile.ApplicationBackupRetentionDays = days.Value;
                if (cleanExpired.HasValue) _profile.AutomaticallyCleanExpiredApplicationBackups = cleanExpired.Value;
                UpdateNavigationState(); // The complete profile fingerprint includes retention settings.
            }));
        view.ApplicationBackup.Click += async (_, _) => await ManualApplicationBackupAsync(view.ApplicationBackup, restore: false);
        view.ApplicationRestore.Click += async (_, _) => await ManualApplicationBackupAsync(view.ApplicationRestore, restore: true);
        var onlineAllowed=!IsRemoteTarget&&!_profile.UseDefaultIisWebsite&&
            _profile.DatabaseMode==DatabaseContract.Local&&_profile.DatabaseProvider=="SQLite";
        view.SqliteOnlineBackup.Visible=onlineAllowed;
        view.SqliteOnlineRestore.Visible=onlineAllowed;
        view.SqliteOnlineBackup.Click+=async(_,_)=>await BusyAsync(view.SqliteOnlineBackup,async()=>
        {
            if(IsRemoteTarget)throw new IOException("SQLite online backup requires the standard local workflow.");
            var snapshot=_profile.SnapshotForHealth();
            var source=await Task.Run(()=>SqliteOnlineBackupContract.RequireSelection(snapshot));
            var root=await Task.Run(()=>SqliteOnlineBackupContract.Root(snapshot));
            if(MessageBox.Show(this,
                $"Create an online database-only SQLite snapshot? \r\nSource: {source}\r\nBackup root: {root}\r\nIIS will not be stopped. This copies only the selected database, NOT application files, external attachments or other databases. It cannot replace a deployment recovery point.",
                "Confirm SQLite online backup",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            CancelBackgroundVerification();
            var point=await Task.Run(()=>_deployment.CreateSqliteOnlineBackupAsync(snapshot));
            AppendLog("[SQLITE ONLINE] Database-only snapshot completed: "+point);
            if(!view.IsDisposed)MessageBox.Show(this,"Database-only snapshot verified. No IIS state change or production restore was performed.\r\n"+point,
                "SQLite backup completed",MessageBoxButtons.OK,MessageBoxIcon.Information);
        });
        view.SqliteOnlineRestore.Click+=async(_,_)=>await BusyAsync(view.SqliteOnlineRestore,async()=>
        {
            if(IsRemoteTarget)throw new IOException("SQLite online restore drill requires the standard local workflow.");
            var snapshot=_profile.SnapshotForHealth();
            var root=await Task.Run(()=>SqliteOnlineBackupContract.Root(snapshot));
            if(!Directory.Exists(root))throw new IOException("No SQLite database-only backup folder exists for this project.");
            using var picker=new FolderBrowserDialog{Description="Choose a completed SQLite online backup folder (database only)",SelectedPath=root,ShowNewFolderButton=false};
            if(picker.ShowDialog(this)!=DialogResult.OK)return;
            var point=picker.SelectedPath;
            var evidence=await Task.Run(()=>_deployment.InspectSqliteOnlineBackup(snapshot,point));
            if(MessageBox.Show(this,
                $"Restore SQLite online backup {evidence.Manifest.Id} to a NEW isolated folder?\r\nThis is a database-only test copy; the live database and IIS will not be replaced or reconfigured.",
                "Confirm SQLite database-only restore drill",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            CancelBackgroundVerification();
            var restored=await Task.Run(()=>_deployment.RestoreSqliteOnlineBackupAsync(snapshot,point,evidence.ManifestSha256));
            AppendLog("[SQLITE ONLINE][DRILL] "+restored);
            if(!view.IsDisposed)MessageBox.Show(this,"Database-only test copy verified; production data unchanged.\r\n"+restored,
                "SQLite restore drill completed",MessageBoxButtons.OK,MessageBoxIcon.Information);
        });
        view.BackupNow.Click+=async(_,_)=>await BusyAsync(view.BackupNow,async()=>
        {
            if(IsRemoteTarget)throw new IOException("Recovery points require the standard local deployment workflow.");
            var snapshot=_profile.SnapshotForHealth();
            if(MessageBox.Show(this,
                $"Create a complete recovery point for '{snapshot.ApplicationName}'?\r\nThe selected IIS site and app pool will be stopped during backup, then their original states restored. The source and live database will not be overwritten. Backup folder: {RecoveryPointContract.Root(snapshot)}\r\nContinue?",
                "Confirm recovery point",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            CancelBackgroundVerification();
            var point=await Task.Run(()=>_deployment.CreateRecoveryPointNowAsync(snapshot));
            AppendLog("[RECOVERY] Completed recovery point: "+point);
            if(!view.IsDisposed)MessageBox.Show(this,"Recovery point completed; original IIS states restored. HTTP health was not checked.\r\n"+point,
                "Backup completed",MessageBoxButtons.OK,MessageBoxIcon.Information);
        });
        view.OpenRecoveryPoints.Click+=async(_,_)=>await BusyAsync(view.OpenRecoveryPoints,async()=>
        {
            var snapshot=_profile.SnapshotForHealth();
            var root=await Task.Run(()=>RecoveryPointContract.Root(snapshot));
            if(!Directory.Exists(root))throw new IOException("No recovery point folder exists for the selected project yet.");
            OpenTarget(root);
        });
        view.RestoreDrill.Click+=async(_,_)=>await BusyAsync(view.RestoreDrill,async()=>
        {
            if(IsRemoteTarget)throw new IOException("Restore drill requires the standard local workflow.");
            var snapshot=_profile.SnapshotForHealth();
            var root=await Task.Run(()=>RecoveryPointContract.Root(snapshot));
            if(!Directory.Exists(root))throw new IOException("No recovery point folder exists for this project.");
            using var picker=new FolderBrowserDialog{Description="Choose a completed recovery point folder (not its payload)",SelectedPath=root,ShowNewFolderButton=false};
            if(picker.ShowDialog(this)!=DialogResult.OK)return;
            var point=picker.SelectedPath;
            var inspected=await Task.Run(()=>_deployment.InspectRecoveryPointEvidence(snapshot,point));
            var manifest=inspected.Manifest;
            var consequence=manifest.Database.State=="SqlServer"
                ?"A NEW restricted SQL database will be restored on the same local instance "+manifest.Database.SqlServer+". It consumes disk space and is not automatically deleted. This is not a security-isolated SQL instance."
                :"Files will be restored only to a new test folder; no existing database file is replaced.";
            if(MessageBox.Show(this,
                $"Restore recovery point {manifest.Id} created {manifest.CreatedUtc:u}?\r\n{consequence}\r\nNo IIS site will be started or reconfigured; production data is not restored over its original location.",
                "Confirm restore drill",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            CancelBackgroundVerification();
            var restored=await Task.Run(()=>_deployment.RestoreRecoveryPointAsync(snapshot,point,expectedManifestSha:inspected.ManifestSha256));
            AppendLog("[RECOVERY] "+restored.Detail+" "+restored.Folder);
            if(!view.IsDisposed)MessageBox.Show(this,restored.Detail+"\r\n"+restored.Folder+
                (restored.RestoredSqlDatabase.Length>0?"\r\nNew SQL database: "+restored.RestoredSqlDatabase:""),
                "Restore drill completed",MessageBoxButtons.OK,MessageBoxIcon.Information);
        });
    }

    private Color ReviewElapsedColor() => CurrentProjectResult switch
    {
        "Successful" => Color.ForestGreen,
        "Failed" or "RecoveryFailed" => Color.Firebrick,
        "Cancelled" => Color.DarkOrange,
        _ => Color.RoyalBlue
    };

    private async Task ManualApplicationBackupAsync(Button button, bool restore)
    {
        string? success = null;
        await BusyAsync(button, async () =>
        {
            var profile = _profile.SnapshotForHealth();
            var root = DeploymentService.GetApplicationBackupRoot(profile);
            var message = $"Back up '{profile.ApplicationName}' to {root}?";
            string? backup = null;
            if (restore)
            {
                using var picker = new FolderBrowserDialog { SelectedPath = root, ShowNewFolderButton = false,
                    Description = "Select the completed application backup to restore" };
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                backup = DeploymentPathSafety.Normalize(picker.SelectedPath);
                if (!string.Equals(Path.GetDirectoryName(backup), root, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Select a backup from this project's application backup directory.");
                message = $"Restore application files from {backup} to {profile.HostingRoot}? The current application is retained in a separate folder.";
            }
            if (MessageBox.Show(this, message + "\r\nThe IIS site and pool will be stopped briefly and returned to their original states.",
                restore ? "Restore application files" : "Back up application files", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _v345CleanupCancellation?.Cancel();
            CancelBackgroundVerification();
            using var operation = await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(_appData.Root, CancellationToken.None);
            if (backup is null)
                success = "Application backup completed: " + await Task.Run(() => _deployment.CreateApplicationBackupNowAsync(profile));
            else
            {
                var result = await Task.Run(() => _deployment.RestoreApplicationBackupAsync(profile, backup));
                success = $"Application restored to {result.Target}. Previous files: {result.PreviousFolder}. Runtime: {result.Runtime}.";
            }
            AppendLog(success);
        });
        if (success is not null && !IsDisposed && !Disposing)
        {
            NotifyUi(UiNoticeKind.Success, success);
            QueueCleanupAfterSuccess();
        }
    }

    private string DescribeReview() => $"Application: {_profile.ApplicationName}\r\nBuild mode (selected on Project Source): {GenericWeb.DeploymentManager.Models.BuildDependencyModes.DisplayMode(_profile.BuildMode)}\r\nHosted website action: {(_profile.BuildMode == "Fast Local Test" ? "UNCHANGED — compile only" : "UPDATE after successful build")}\r\nDependency mode: {_profile.DependencyResolutionMode}\r\nOffline build: {_profile.OfflineBuild}\r\nTarget mode: {_profile.TargetMode}\r\nTarget: {_profile.TargetHost}\r\nDeployment Repository: {_profile.DeploymentRepositoryFolder}\r\nStable Build Workspace: {_profile.WorkspaceRoot}\r\nIncoming Source: {_profile.SourceFolder}\r\nReady publish folder: {_profile.ReadyPublishFolder}\r\nAPI project: {_profile.ApiProjectPath}\r\nBuild strategy: {_standardBuildStrategy}\r\nTarget runtime: {(BrowserWorkflow?"IIS Static Content / No Managed Code":ClassicWorkflow?"Classic .NET Framework / CLR v4 x64 Integrated":".NET "+_profile.TargetFrameworkMajor)}\r\nNode required: {_profile.RequiresNode}\r\nSQL: {_profile.SqlInstance}\r\nDatabase type: {_profile.DatabaseMode}\r\nDatabase: {_profile.DatabaseName}\r\nConnection key: {_profile.ConnectionStringName}\r\nDatabase file: {_profile.DatabaseFilePath}\r\nFirst SQL storage: {_profile.DatabaseCreationPolicy} {_profile.DatabaseCreationDirectory}\r\nHosted site folder: {_profile.HostingRoot}\r\nDeployment layout: {_profile.DeploymentLayout}\r\nDefault IIS website: {_profile.UseDefaultIisWebsite}\r\nPersistent data root: {ProjectStorage.Data(_profile)}\r\nApplication backup base: {ProjectStorage.ApplicationBase(_profile)}\r\nRecovery backup base: {ProjectStorage.RecoveryBase(_profile)}\r\nDatabase backup base: {ProjectStorage.DatabaseBase(_profile)}\r\nApplication backup: {(_profile.CreateBackupBeforeDeployment ? "ENABLED" : "DISABLED")}\r\nAutomatic recovery backup: configured separately in Software Settings\r\nDatabase rollback: explicit restore drill only; production data never overwritten automatically\r\nIIS site: {_profile.SiteName}\r\nApp pool: {_profile.AppPoolName}\r\nPort: {_profile.HttpPort}\r\nHealth: {_profile.HealthPath}";

}
