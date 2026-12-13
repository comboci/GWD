using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private static readonly HashSet<string> V310OptionalProfileFields = new(StringComparer.Ordinal)
    {
        nameof(DeploymentProfile.DatabaseMode),nameof(DeploymentProfile.DatabaseProvider),nameof(DeploymentProfile.ConnectionStringName),
        nameof(DeploymentProfile.DatabaseFilePath),nameof(DeploymentProfile.DatabaseCreationDirectory),nameof(DeploymentProfile.DatabaseCreationPolicy),
        nameof(DeploymentProfile.DatabaseCreationInstance),nameof(DeploymentProfile.DatabaseCreationName),nameof(DeploymentProfile.DatabaseSelectionSource)
    };
    private string? _selectedProjectPath, _savedProfileFingerprint, _savedProfileFileHash;
    private bool _autoDeployAllowed;
    private static string FingerprintForProfile(DeploymentProfile profile, bool sourceLocked) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new{profile=ProjectOnlyProfileNode(profile),locked=sourceLocked}))));
    private string ProfileFingerprint() => FingerprintForProfile(_profile, _sourceLocked);
    private bool ProjectHasUnsavedChanges => _savedProfileFingerprint != ProfileFingerprint();
    private bool ProjectProfileSaved => _selectedProjectPath is not null && File.Exists(_selectedProjectPath) && !ProjectHasUnsavedChanges;
    private void RequireSavedProjectProfile()
    {
        if(!ProjectProfileSaved || WorkspaceSynchronizer.Hash(_selectedProjectPath!)!=_savedProfileFileHash)
            throw new IOException("The current project profile must be saved and unchanged on disk before deployment.");
    }

    internal void InitializeStartupProject(string? path)
    {
        try
        {
            if(path is not null)
            {
                path=new RecentProjectStore(_appData).Import(path);
                ApplyLoadedProject(path,ReadProjectProfileSnapshot(path));
                return;
            }
        }
        catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Profile unavailable; starting a new project",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        ResetProjectSession(CreateBlankProject(_appData.GetDeploymentRepositoryFolder(),_appData.GetWorkspaceRoot(),_dependencyModes),false);
        _savedProfileFingerprint=ProfileFingerprint();
        UpdateNavigationState();
    }
    private void ApplyLoadedProject(string path,(DeploymentProfile Profile,bool SourceLocked,string FileHash) loaded)
    {
        if(string.IsNullOrWhiteSpace(loaded.Profile.ApplicationName))throw new InvalidDataException("Profile identity is incomplete.");
        // Keep the verified file read-only and non-replaceable through publication
        // of its identity. The fingerprint always describes the parsed bytes.
        using (var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (current.Length is < 2 or > 2097152 || Convert.ToHexString(SHA256.HashData(current)) != loaded.FileHash)
                throw new IOException("The selected profile changed while loading. Select it again.");
            ResetProjectSessionCore(loaded.Profile,loaded.SourceLocked,render:false);
            _selectedProjectPath=Path.GetFullPath(path);
            _loadedProjectProfile=true;
            _savedProfileFingerprint=ProfileFingerprint();_savedProfileFileHash=loaded.FileHash;
            _savedIisBinding=IisProfileBinding.From(loaded.Profile);
            _autoDeployAllowed=true;
        }
        ShowPage(0);
        try { new RecentProjectStore(_appData).RecordUse(path); }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Record loaded project use"); AppendLog("[PROFILE] Loaded; recent-project metadata could not be updated."); }
        UpdateNavigationState();
    }
    private async Task<bool> SaveSelectedProjectAsync(bool choosePath, bool allowDuringSqlPreflight = false)
    {
        // This method is also called from the explicit Auto Deploy/Next review
        // flow while navigation owns the UI. A save is never an Apply command.
        if((_operationRunning && !allowDuringSqlPreflight)||_dependencySyncRunning)return false;
        if(allowDuringSqlPreflight && (!_operationRunning || _profile.SqlFullDeployConnectionString is null ||
            _profile.BuildMode != "Full IIS Deploy" || !IndependentSqlWorkflow)) return false;
        if(!DrainSettingsSaves())return false;
        var path=_selectedProjectPath;
        var expectedFileHash=_selectedProjectPath is null?null:_savedProfileFileHash;
        try
        {
            DatabaseContract.ValidateMode(_profile);
            if(string.IsNullOrWhiteSpace(_profile.ApplicationName))throw new InvalidOperationException("Set the application name before saving.");
            if(string.IsNullOrWhiteSpace(path))
            {
                Directory.CreateDirectory(ProfilesFolder);
                using var dialog=new SaveFileDialog{Title="Save Project Profile",Filter="Deployment profile (*.json)|*.json",
                    InitialDirectory=ProfilesFolder,FileName=path??SanitizeFileName(_profile.ApplicationName)+".json",AddExtension=true,DefaultExt="json",OverwritePrompt=false};
                if(dialog.ShowDialog(this)!=DialogResult.OK)return false;
                path=DeploymentPathSafety.Normalize(dialog.FileName);
                if(!string.Equals(Path.GetDirectoryName(path),Path.GetFullPath(ProfilesFolder),StringComparison.OrdinalIgnoreCase)
                    || !Path.GetExtension(path).Equals(".json",StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Choose a JSON file in the managed Profiles folder.");
                if(File.Exists(path))
                {
                    var candidateHash=WorkspaceSynchronizer.Hash(path);
                    var existing=ReadProjectProfileFile(path);
                    if(WorkspaceSynchronizer.Hash(path)!=candidateHash)
                        throw new IOException("The selected profile changed while reading. Select it again.");
                    if(MessageBox.Show(this,
                        $"Overwrite the existing profile '{Path.GetFileName(path)}'?\r\n\r\nExisting: {existing.Profile.ApplicationName} / {existing.Profile.TargetHost} / {existing.Profile.SiteName}\r\nNew: {_profile.ApplicationName} / {_profile.TargetHost} / {_profile.SiteName}\r\n\r\nOnly saved settings are replaced. No deployment, IIS or history changes.",
                        "Overwrite Project Profile",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)
                        return false;
                    expectedFileHash=candidateHash;
                }
            }
            if(string.Equals(path,_selectedProjectPath,StringComparison.OrdinalIgnoreCase) && (!File.Exists(path)||WorkspaceSynchronizer.Hash(path!)!=_savedProfileFileHash))
                throw new IOException("The saved profile changed or disappeared outside GWD. Reload it or Save As a different file.");
            var captured=_profile.SnapshotForHealth();var locked=_sourceLocked;var fingerprint=ProfileFingerprint();
            var wasBusy=_pageActionRunning;_pageActionRunning=true;
            UpdateNavigationState();
            try
            {
                await Task.Run(()=>new RecentProjectStore(_appData).Save(path!,captured,locked,expectedFileHash));
                var verified=await Task.Run(()=>ReadProjectProfileSnapshot(path!));
                VerifyProjectProfile(captured,locked,(verified.Profile,verified.SourceLocked));
                _selectedProjectPath=path;_savedProfileFingerprint=fingerprint;_savedProfileFileHash=verified.FileHash;
                _savedIisBinding=IisProfileBinding.From(verified.Profile);
                new RecentProjectStore(_appData).RecordUse(path!);
                try { AppendLog("[PROFILE] Verified saved project: "+path+" (credentials excluded)."); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
                { InternalDiagnostics.Record(ex, "Report verified project save"); }
                return !ProjectHasUnsavedChanges;
            }
            finally{_pageActionRunning=wasBusy;if(!IsDisposed&&!Disposing)UpdateNavigationState();}
        }
        catch (Exception ex)
        {
            var clean = SecretRedactor.Redact(ex.Message);
            try { AppendLog("[PROFILE] Save blocked: " + clean); }
            catch (Exception logError) when (logError is IOException or ObjectDisposedException or UnauthorizedAccessException)
            { InternalDiagnostics.Record(logError, "Report blocked project save"); }
            MessageBox.Show(this, clean, "Profile save blocked", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }
    private async Task OfferReviewSaveAsync()
    {
        if(IsDisposed||Disposing||_pageIndex!=_steps.Length-1||!CanNavigateInteractively()||ProjectProfileSaved)return;
        // Only explicit arrival at Review offers save. It does not deploy.
        _pageActionRunning=true;
        try
        {
            UpdateNavigationState();
            if(IndependentSqlWorkflow || await EnsureDatabasePlacementAsync())await SaveSelectedProjectAsync(false);
        }
        catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Review settings incomplete",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        finally{_pageActionRunning=false;if(!IsDisposed&&!Disposing)UpdateNavigationState();}
    }

    private async Task<bool> ConfirmProjectSwitchAsync()
    {
        // A switch closes modeless tools to retire their connection/plan context.
        // Do not silently discard an independent SQL editor's unsaved text.
        if (_sqlUtilityWindow is { IsDisposed: false } && MessageBox.Show(this,
            "Switching projects closes the SQL Utility and discards its unsaved editor text and session credentials. Save any script first. Continue?",
            "Close project utility session", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return false;
        if(!ProjectHasUnsavedChanges)return true;
        var result=MessageBox.Show(this,"Save the current project's changes before switching? Yes = Save, No = discard changes, Cancel = keep current project.",
            "Unsaved project",MessageBoxButtons.YesNoCancel,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button3);
        return result==DialogResult.No||(result==DialogResult.Yes&&await SaveSelectedProjectAsync(false));
    }
    private void PopulateRecentProjects(ToolStripMenuItem menu)
    {
        menu.DropDownItems.Clear();
        IReadOnlyList<RecentProject> entries;
        try{entries=new RecentProjectStore(_appData).List();}
        catch(Exception ex){menu.DropDownItems.Add(new ToolStripMenuItem("Profile inventory blocked — "+SecretRedactor.Redact(ex.Message)){Enabled=false});return;}
        foreach(var entry in entries)
        {
            var item=new ToolStripMenuItem(entry.Name+" — "+(entry.LastUseUtc==DateTime.MinValue?"Unknown":entry.LastUseUtc.ToLocalTime().ToString("g"))){Enabled=entry.Valid&&CanStartProjectSwitch(),ToolTipText=entry.Path+Environment.NewLine+entry.Detail};
            item.Click+=async(_,_)=>await LoadRecentProjectAsync(entry.Path);
            menu.DropDownItems.Add(item);
        }
        if(menu.DropDownItems.Count==0)menu.DropDownItems.Add(new ToolStripMenuItem("No saved projects"){Enabled=false});
    }
    private async Task LoadRecentProjectAsync(string path)
    {
        if(!CanStartProjectSwitch()||!await ConfirmProjectSwitchAsync()||!CanStartProjectSwitch()||!DrainSettingsSaves())return;
        _pageActionRunning=true;
        try
        {
            UpdateNavigationState();
            var imported=await Task.Run(()=>ReadProjectProfileSnapshot(path));
            if(!IsDisposed&&!Disposing)ApplyLoadedProject(path,imported);
        }
        catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Profile load failed",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        finally{_pageActionRunning=false;if(!IsDisposed&&!Disposing)UpdateNavigationState();}
    }

    private async Task ManageProjectsAsync()
    {
        if(!CanStartProjectSwitch())return;
        using var dialog=new StartWindow(_appData,manageOnly:true,activeProfile:_selectedProjectPath);
        if(dialog.ShowDialog(this)==DialogResult.OK&&dialog.SelectedProfile is { } path)
            await LoadRecentProjectAsync(path);
    }

    private void ExportProfileCopy()
    {
        if(!CanNavigateInteractively())return;
        using var pick=new SaveFileDialog{Title="Export a profile copy (not a managed project)",Filter="Project profile (*.json)|*.json",FileName=SanitizeFileName(_profile.ApplicationName)+".json",AddExtension=true,DefaultExt="json",OverwritePrompt=true};
        if(pick.ShowDialog(this)!=DialogResult.OK)return;
        try
        {
            var path=DeploymentPathSafety.Normalize(pick.FileName);
            if(DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(_appData.Root),path))
                throw new IOException("Export outside GWD's internal data folders. Use Save Profile for the managed copy.");
            WriteProjectProfileFile(path,_profile.SnapshotForHealth(),_sourceLocked);
            MessageBox.Show(this,"Profile copy exported; the managed project was not changed.","Export Profile Copy");
        }
        catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Export blocked",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
    }

    private void OpenGlobalSettingsHub()
    {
        if(!CanNavigateInteractively()||!DrainSettingsSaves())return;
        using var form=new GwdForm{Text="Settings — global defaults",StartPosition=FormStartPosition.CenterParent,Width=540,Height=260};
        var panel=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false,Padding=new Padding(16)};
        panel.Controls.Add(new Label{Text="These settings apply to new projects. Existing saved profiles are not rewritten.",AutoSize=true,MaximumSize=new Size(480,0)});
        var paths=new Button{Text="Repository / Workspace / Release paths...",AutoSize=true};
        var modes=new Button{Text="Build Mode / Dependency Policies...",AutoSize=true};
        var close=new Button{Text="Close",DialogResult=DialogResult.Cancel,AutoSize=true};
        paths.Click+=(_,_)=>OpenManagerSettings(form);
        modes.Click+=async(_,_)=>await OpenBuildDependencyPoliciesAsync();
        panel.Controls.AddRange([paths,modes,close]);form.Controls.Add(panel);form.CancelButton=close;form.ShowDialog(this);
    }

    private void OpenProjectSettings()
    {
        if(!CanNavigateInteractively())return;
        using var form=new GwdForm{Text="Project Settings",StartPosition=FormStartPosition.CenterParent,Width=760,Height=640};
        var scroll=new Panel{Dock=DockStyle.Fill,AutoScroll=true};
        var grid=new TableLayoutPanel{Dock=DockStyle.Top,AutoSize=true,ColumnCount=2,Padding=new Padding(12)};
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,190));grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        TextBox Add(string label,string value){var row=grid.RowCount++;var t=new TextBox{Text=value,Dock=DockStyle.Fill};grid.Controls.Add(new Label{Text=label,AutoSize=true},0,row);grid.Controls.Add(t,1,row);return t;}
        void Summary(string label,string value){var control=Add(label,value);control.ReadOnly=true;}
        Summary("Application (Project Source)",_profile.ApplicationName);
        Summary("IIS site (Project IIS target)",_profile.SiteName);Summary("App pool (Project IIS target)",_profile.AppPoolName);
        Summary("Selected HTTP binding",IisProfileBinding.From(_profile).Endpoint);
        Summary("Saved HTTP binding",_savedIisBinding?.Endpoint ?? "(not saved)");
        Summary("Host header (Project IIS target)",_profile.HostHeader);Summary("Health endpoint (Project IIS target)",_profile.HealthPath);
        Summary("Source folder (Project Source)",_profile.SourceFolder);
        Summary("Hosting folder (Project IIS target)",_profile.HostingRoot);
        var deployment=Add("Deployment work root",_profile.DeploymentRoot);
        var backup=Add("Legacy backup base",_profile.BackupRoot);
        var data=Add("Persistent data root",_profile.PersistentDataRoot);
        data.PlaceholderText=ProjectStorage.Data(_profile);
        var application=Add("Application backup root",_profile.ApplicationBackupRoot);
        var recovery=Add("Recovery backup root",_profile.RecoveryBackupRoot);
        var databaseBackup=Add("Database backup root",_profile.DatabaseBackupRoot);
        foreach (var box in new[] { application, recovery, databaseBackup }) box.PlaceholderText="Use legacy backup base";
        var repo=Add("Dependency repository",_profile.DeploymentRepositoryFolder);var work=Add("Build workspace",_profile.WorkspaceRoot);
        var n=grid.RowCount++;grid.Controls.Add(new Label{Text="Dependency policy (Project Source)",AutoSize=true},0,n);grid.Controls.Add(new Label{Text=NormalizeDependencyMode(_profile.DependencyResolutionMode),AutoSize=true},1,n);
        var database=new Button{Text="Database / Connection Settings...",AutoSize=true};
        var staged=_profile.SnapshotForHealth();
        database.Click+=(_,_)=>{EditDatabaseConfiguration(staged,form);};
        n=grid.RowCount++;grid.Controls.Add(database,1,n);
        scroll.Controls.Add(grid);form.Controls.Add(scroll);
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=50,FlowDirection=FlowDirection.RightToLeft};
        var ok=new Button{Text="Apply to project",AutoSize=true,DialogResult=DialogResult.OK};var cancel=new Button{Text="Cancel",AutoSize=true,DialogResult=DialogResult.Cancel};
        buttons.Controls.AddRange([cancel,ok]);form.Controls.Add(buttons);form.CancelButton=cancel;
        form.FormClosing += (_, e) =>
        {
            if (form.DialogResult != DialogResult.OK) return;
            try
            {
                staged.DeploymentRoot = deployment.Text.Trim();
                staged.BackupRoot = backup.Text.Trim();
                staged.PersistentDataRoot = data.Text.Trim();
                staged.ApplicationBackupRoot = application.Text.Trim();
                staged.RecoveryBackupRoot = recovery.Text.Trim();
                staged.DatabaseBackupRoot = databaseBackup.Text.Trim();
                staged.DeploymentRepositoryFolder = repo.Text.Trim();
                staged.WorkspaceRoot = work.Text.Trim();
                staged.InstallerCacheFolder = Path.Combine(staged.DeploymentRepositoryFolder, "Installers");
                if (staged.DatabaseProvider == "SQLite" &&
                    !string.Equals(ProjectStorage.Data(staged), ProjectStorage.Data(_profile), StringComparison.OrdinalIgnoreCase) &&
                    SqliteStartupInitialization.ReadRelativeFile(SqliteStartupInitialization.SourceFolder(staged), staged) is string relative)
                {
                    var previous = SqliteStartupInitialization.ExpectedFile(_profile, relative);
                    if (string.IsNullOrWhiteSpace(staged.DatabaseFilePath) || string.Equals(previous, staged.DatabaseFilePath, StringComparison.OrdinalIgnoreCase))
                        staged.DatabaseFilePath = SqliteStartupInitialization.ExpectedFile(staged, relative);
                    staged.DatabaseCreationPolicy = "";
                }
                ProjectStorage.Validate(staged);
            }
            catch (Exception ex)
            {
                e.Cancel = true;
                MessageBox.Show(form, ex.Message, "Storage paths", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        if(form.ShowDialog(this)!=DialogResult.OK)return;
        _profile.PersistentDataRoot=staged.PersistentDataRoot;
        _profile.ApplicationBackupRoot=staged.ApplicationBackupRoot;
        _profile.RecoveryBackupRoot=staged.RecoveryBackupRoot;
        _profile.DatabaseBackupRoot=staged.DatabaseBackupRoot;
        _profile.DeploymentRoot=deployment.Text.Trim();_profile.BackupRoot=backup.Text.Trim();
        _profile.DeploymentRepositoryFolder=repo.Text.Trim();_profile.WorkspaceRoot=work.Text.Trim();_profile.InstallerCacheFolder=Path.Combine(_profile.DeploymentRepositoryFolder,"Installers");
        DatabaseContract.CopySelection(staged,_profile);
        InvalidateEnvironmentEvidence();InvalidateDependencyReadiness("Project settings changed; recheck required.");
        RebuildCurrentPage();UpdateNavigationState();
    }
}
