using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool EditDatabaseConfiguration(DeploymentProfile owner,IWin32Window parent)
    {
        using var form=new Form{Text="Database / Connection Settings",StartPosition=FormStartPosition.CenterParent,Width=760,Height=510};
        var grid=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=2,AutoScroll=true,Padding=new Padding(16)};
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,190));grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        void Row(string caption,Control c){var i=grid.RowCount++;grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));grid.Controls.Add(new Label{Text=caption,AutoSize=true},0,i);grid.Controls.Add(c,1,i);}
        var mode=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};mode.Items.AddRange([DatabaseContract.Unknown,DatabaseContract.SqlServer,DatabaseContract.Local,DatabaseContract.None]);mode.SelectedItem=owner.DatabaseMode;Row("Database type",mode);
        var provider=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};provider.Items.AddRange(["SQLite","Access"]);provider.SelectedItem=owner.DatabaseProvider=="Access"?"Access":"SQLite";Row("Local provider",provider);
        var key=new TextBox{Text=owner.ConnectionStringName,Dock=DockStyle.Fill};Row("Connection string name",key);
        var db=new TextBox{Text=owner.DatabaseName,Dock=DockStyle.Fill};Row("SQL database name",db);
        var instance=new TextBox{Text=owner.SqlInstance,Dock=DockStyle.Fill};Row("SQL instance",instance);
        var file=new TextBox{Text=owner.DatabaseFilePath,Dock=DockStyle.Fill};Row("SQLite / MDB / ACCDB file",file);
        var browse=new Button{Text="Choose database file...",AutoSize=true};Row("",browse);
        browse.Click+=(_,_)=>{using var pick=new OpenFileDialog{Title="Choose existing database, or intended SQLite filename",Filter="Database files (*.db;*.sqlite;*.sqlite3;*.db3;*.mdb;*.accdb)|*.db;*.sqlite;*.sqlite3;*.db3;*.mdb;*.accdb",CheckFileExists=false};if(pick.ShowDialog(form)==DialogResult.OK)file.Text=pick.FileName;};
        var create=new CheckBox{Text="The application initializes its SQLite schema if this file is missing",AutoSize=true,Checked=owner.DatabaseCreationPolicy=="Application initializes"};Row("First SQLite installation",create);
        var detail=new Label{AutoSize=true,MaximumSize=new Size(500,0),Text="For local databases select a dedicated path outside the source, IIS publish, repository and backup trees. Access requires an existing valid database and installed matching provider. SQL Server storage is confirmed after the actual connection is verified. No credentials are stored in the profile."};Row("Policy",detail);
        var buttons=new FlowLayoutPanel{AutoSize=true,Dock=DockStyle.Bottom,FlowDirection=FlowDirection.RightToLeft};
        var save=new Button{Text="Apply to project",DialogResult=DialogResult.OK,AutoSize=true};var cancel=new Button{Text="Cancel",DialogResult=DialogResult.Cancel,AutoSize=true};
        buttons.Controls.AddRange([cancel,save]);form.Controls.Add(grid);form.Controls.Add(buttons);form.CancelButton=cancel;
        void Enable(){var local=mode.Text==DatabaseContract.Local;var sql=mode.Text==DatabaseContract.SqlServer;provider.Enabled=file.Enabled=browse.Enabled=local;create.Enabled=local&&provider.Text=="SQLite";key.Enabled=local||sql;db.Enabled=instance.Enabled=sql;}
        mode.SelectedIndexChanged+=(_,_)=>Enable();provider.SelectedIndexChanged+=(_,_)=>Enable();Enable();
        if(form.ShowDialog(parent)!=DialogResult.OK)return false;
        var staged=owner.SnapshotForHealth();
        staged.DatabaseMode=mode.Text;staged.DatabaseProvider=mode.Text==DatabaseContract.Local?provider.Text:mode.Text==DatabaseContract.SqlServer?"SqlServer":"";
        staged.ConnectionStringName=mode.Text is DatabaseContract.Local or DatabaseContract.SqlServer?key.Text.Trim():"";
        staged.DatabaseName=mode.Text==DatabaseContract.SqlServer?db.Text.Trim():"";staged.SqlInstance=mode.Text==DatabaseContract.SqlServer?instance.Text.Trim():"";
        staged.DatabaseFilePath=mode.Text==DatabaseContract.Local?file.Text.Trim():"";
        staged.DatabaseSelectionSource=owner.BuildMode=="Prepared IIS Publish"?owner.ReadyPublishFolder:owner.SourceFolder;
        if(mode.Text==DatabaseContract.Local){staged.DatabaseCreationPolicy=create.Checked&&provider.Text=="SQLite"?"Application initializes":"";staged.DatabaseCreationDirectory="";}
        else if(mode.Text!=owner.DatabaseMode||staged.DatabaseName!=owner.DatabaseName||staged.SqlInstance!=owner.SqlInstance)
        {staged.DatabaseCreationPolicy="";staged.DatabaseCreationDirectory="";staged.DatabaseCreationInstance="";staged.DatabaseCreationName="";}
        try{DatabaseContract.RequireSelection(staged);if(staged.DatabaseMode==DatabaseContract.Local)DatabaseContract.ValidateLocalFileSelection(staged);}
        catch(Exception ex){MessageBox.Show(parent,SecretRedactor.Redact(ex.Message),"Database settings incomplete",MessageBoxButtons.OK,MessageBoxIcon.Warning);return false;}
        DatabaseContract.CopySelection(staged,owner);return true;
    }

    private string DatabaseTypeChoice() => _profile.DatabaseMode switch
    {
        DatabaseContract.SqlServer => "SQL Server",
        DatabaseContract.Local when _profile.DatabaseProvider == "SQLite" => "SQLite",
        DatabaseContract.Local when _profile.DatabaseProvider == "Access" => "Access",
        DatabaseContract.None => "No Database",
        _ => "Unknown"
    };

    // A provider override changes only the deployment profile. Never convert or
    // overwrite a source connection, a database file, or database credentials.
    private void ApplyDatabaseTypeOverride(string choice)
    {
        if (choice == DatabaseTypeChoice()) return;
        if (choice is not ("SQL Server" or "SQLite" or "Access" or "No Database" or "Unknown"))
            throw new ArgumentException("Unsupported database choice.", nameof(choice));
        CancelBackgroundVerification();
        _profile.DatabaseMode = choice switch
        {
            "SQL Server" => DatabaseContract.SqlServer,
            "SQLite" or "Access" => DatabaseContract.Local,
            "No Database" => DatabaseContract.None,
            _ => DatabaseContract.Unknown
        };
        _profile.DatabaseProvider = choice == "SQL Server" ? "SqlServer" : choice is "SQLite" or "Access" ? choice : "";
        if (_profile.DatabaseMode is DatabaseContract.None or DatabaseContract.Unknown) _profile.ConnectionStringName = "";
        _profile.DatabaseName = _profile.SqlInstance = _profile.DatabaseFilePath = "";
        _profile.DatabaseCreationPolicy = _profile.DatabaseCreationDirectory = _profile.DatabaseCreationName = _profile.DatabaseCreationInstance = "";
        _profile.SqlPassword = ""; _profile.SqlCredentialConfigured = false;
        _profile.SqlUserName = ""; _profile.UseWindowsAuthentication = true;
        _profile.DatabaseSelectionSource = NavigationSourceKey().Folder;
        _autoSelectedSqlInstance = false;
        _sql.Connections.Invalidate(_profile, "Database provider changed");
        InvalidateEnvironmentEvidence();
    }

    private void AddDatabaseTypeSelector(FlowLayoutPanel body)
    {
        var mode = new ComboBox { Name = "DatabaseTypeOverride", DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
        mode.Items.AddRange(["Unknown", "SQL Server", "SQLite", "Access", "No Database"]);
        mode.SelectedItem = DatabaseTypeChoice();
        var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        row.Controls.Add(new Label { Text = "Database technology (detected or saved; change only if necessary)", AutoSize = true });
        row.Controls.Add(mode);
        row.Controls.Add(new Label { Text = "Changing provider does not migrate data or convert application code. A compatible source connection is required.", AutoSize = true, MaximumSize = new Size(740, 0) });
        body.Controls.Add(row);
        body.Controls.SetChildIndex(row, 0);
        mode.SelectionChangeCommitted += (_, _) =>
        {
            if (!CanNavigateInteractively() || mode.SelectedItem is not string choice || choice == DatabaseTypeChoice()) return;
            if (choice == "No Database" && MessageBox.Show(this,
                "Confirm that the selected application needs no database. This only changes the deployment profile; it does not migrate or remove a database.",
                "Confirm no database", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                mode.SelectedItem = DatabaseTypeChoice();
                return;
            }
            ApplyDatabaseTypeOverride(choice);
            RebuildCurrentPage();
        };
    }

    private void BuildUnresolvedDatabasePage()
    {
        _pageTitle.Text = "Database / Connection Settings";
        _pageDescription.Text = _profile.DatabaseMode == DatabaseContract.None
            ? "No database selected. Next skips this stage for subsequent navigation."
            : "No authoritative provider was found. Review the source configuration or explicitly correct the provider here.";
        var body = VerticalPanel();
        AddDatabaseTypeSelector(body);
        _content.Controls.Add(body);
    }

    // File-based providers use the ordinary database stage, not a project-specific
    // workflow. The profile is the single source of settings; no database is created here.
    private void BuildLocalDatabasePage()
    {
        _pageTitle.Text = "Database — " + _profile.DatabaseProvider;
        _pageDescription.Text = "Verify the configured connection and persistent database location. Existing files are never replaced by this stage.";
        var owner = _profile;
        var body = VerticalPanel();
        var provider = new Label { Text = "Detected provider: " + owner.DatabaseProvider, AutoSize = true };
        var key = new TextBox { Text = owner.ConnectionStringName, Width = 420 };
        var file = new TextBox { Text = owner.DatabaseFilePath, Width = 620 };
        var browse = new Button { Text = "Choose database file...", AutoSize = true };
        var creation = new CheckBox
        {
            Text = "The application initializes its SQLite schema if this file is missing",
            AutoSize = true, Enabled = !ClassicWorkflow && owner.DatabaseProvider == "SQLite",
            Checked = !ClassicWorkflow && owner.DatabaseProvider == "SQLite" && owner.DatabaseCreationPolicy == "Application initializes"
        };
        var status = new Label { Text = "Placement not checked for this visit.", AutoSize = true, MaximumSize = new Size(740, 0) };
        var check = new Button { Text = "Check database placement", AutoSize = true };
        AddDatabaseTypeSelector(body);
        body.Controls.Add(provider);
        body.Controls.Add(new Label { Text = "Connection string name", AutoSize = true });
        body.Controls.Add(key);
        body.Controls.Add(new Label { Text = "Persistent database file (absolute path)", AutoSize = true });
        body.Controls.Add(file);
        body.Controls.Add(browse);
        body.Controls.Add(creation);
        body.Controls.Add(new Label
        {
            Text = "Keep this file outside the source, build workspace, hosting, repository and backup trees. The parent directory must already exist. Access requires an existing database. SQLite creation requires explicit application-owned initialization. This check does not verify the application schema or runtime permissions.",
            AutoSize = true, MaximumSize = new Size(740, 0)
        });
        body.Controls.Add(check);
        body.Controls.Add(status);
        void Changed()
        {
            owner.ConnectionStringName = key.Text.Trim();
            owner.DatabaseFilePath = file.Text.Trim();
            owner.DatabaseCreationPolicy = creation.Enabled && creation.Checked ? "Application initializes" : "";
            owner.DatabaseSelectionSource = owner.BuildMode == "Prepared IIS Publish" ? owner.ReadyPublishFolder : owner.SourceFolder;
            status.Text = "Settings changed — placement not checked.";
            status.ForeColor = Color.DimGray;
            UpdateNavigationState();
        }
        key.TextChanged += (_, _) => { creation.Checked = false; Changed(); };
        file.TextChanged += (_, _) => { creation.Checked = false; Changed(); };
        creation.CheckedChanged += (_, _) => Changed();
        browse.Click += (_, _) =>
        {
            using var picker = new OpenFileDialog
            {
                Title = "Choose existing database or intended SQLite filename",
                Filter = owner.DatabaseProvider == "SQLite" ? "SQLite files (*.db;*.sqlite;*.sqlite3;*.db3)|*.db;*.sqlite;*.sqlite3;*.db3" : "Access files (*.mdb;*.accdb)|*.mdb;*.accdb",
                CheckFileExists = ClassicWorkflow || owner.DatabaseProvider != "SQLite"
            };
            if (picker.ShowDialog(this) == DialogResult.OK) file.Text = picker.FileName;
        };
        check.Click += (_, _) =>
        {
            try
            {
                var path = ClassicWorkflow ? DatabaseContract.RequireExistingLocalFile(owner) : DatabaseContract.RequireLocalFile(owner);
                status.Text = File.Exists(path)
                    ? "Existing file placement checked. Application/provider runtime and schema verification remain separate."
                    : "New SQLite file location checked. No database has been created.";
                status.ForeColor = Color.ForestGreen;
            }
            catch (Exception ex)
            {
                status.Text = SecretRedactor.Redact(ex.Message);
                status.ForeColor = Color.Firebrick;
            }
        };
        _content.Controls.Add(body);
    }

    // First database installation is part of the ordinary Database stage.
    // Read-only inventory proves absence before the operator can confirm a
    // creation policy. The final review never opens another placement dialog.
    private Action AddSqlPlacementControls(FlowLayoutPanel body)
    {
        var owner=_profile;
        var panel=new FlowLayoutPanel{AutoSize=true,FlowDirection=FlowDirection.TopDown,WrapContents=false,Width=800};
        var status=new Label{AutoSize=true,MaximumSize=new Size(740,0),Text="Check database storage to determine whether first installation is required."};
        var check=new Button{Text="Check database storage",AutoSize=true};
        var policy=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=300,Enabled=false};
        policy.Items.AddRange(["Choose storage policy...","SQL Server default","Custom directory"]);
        policy.SelectedIndex=0;
        var folder=new TextBox{Width=620,Enabled=false};
        var browse=new Button{Text="Browse directory...",AutoSize=true,Enabled=false};
        var confirm=new Button{Text="Confirm first database storage",AutoSize=true,Enabled=false};
        panel.Controls.Add(new Label{Text=ClassicWorkflow?"Existing classic database storage (read-only checks)":"First database installation",AutoSize=true});
        panel.Controls.Add(status);panel.Controls.Add(check);panel.Controls.Add(policy);
        panel.Controls.Add(folder);panel.Controls.Add(browse);panel.Controls.Add(confirm);
        body.Controls.Add(panel);
        string? inspectedFingerprint=null;
        bool loading=false;
        bool Current()=>ReferenceEquals(owner,_profile)&&!panel.IsDisposed&&inspectedFingerprint is not null&&
            inspectedFingerprint==_sql.Connections.Fingerprint(owner);
        void Refresh()
        {
            policy.Enabled=Current();
            folder.Enabled=browse.Enabled=policy.Enabled&&policy.Text=="Custom directory";
            confirm.Enabled=policy.Enabled&&policy.SelectedIndex>0;
        }
        void Invalidate()
        {
            if(inspectedFingerprint is not null&&!Current())
            {
                inspectedFingerprint=null;
                status.Text="SQL selection changed. Recheck database storage.";
                Refresh();
            }
        }
        void Edit()
        {
            if(!loading&&Current())
            {
                owner.DatabaseCreationPolicy=owner.DatabaseCreationDirectory=owner.DatabaseCreationName=owner.DatabaseCreationInstance="";
                status.Text="Storage selection changed; confirm the policy before continuing.";
                UpdateNavigationState();
            }
            Refresh();
        }
        policy.SelectedIndexChanged+=(_,_)=>Edit();
        folder.TextChanged+=(_,_)=>Edit();
        browse.Click+=(_,_)=>{
            using var picker=new FolderBrowserDialog{ShowNewFolderButton=false};
            if(picker.ShowDialog(this)==DialogResult.OK)folder.Text=picker.SelectedPath;
        };
        check.Click+=async(_,_)=>await BusyAsync(check,async()=>{
            inspectedFingerprint=null;Refresh();
            status.Text="Reading database storage metadata...";
            var snapshot=owner.SnapshotForHealth();
            var fingerprint=_sql.Connections.Fingerprint(owner);
            try
            {
                var placement=await _sql.InspectDatabasePlacementAsync(snapshot);
                if(panel.IsDisposed||!ReferenceEquals(owner,_profile))return;
                if(fingerprint!=_sql.Connections.Fingerprint(owner))
                {status.Text="SQL selection changed during inspection. Check again.";return;}
                if(placement.Exists)
                {
                    status.Text="Existing database — files retained: "+string.Join("; ",placement.Files);
                    return;
                }
                if(ClassicWorkflow)
                {
                    status.Text="Classic deployment requires an existing database; automatic database creation is not qualified.";
                    return;
                }
                inspectedFingerprint=fingerprint;
                loading=true;
                try
                {
                    var approved=SqlServerService.HasCreationSelection(owner);
                    policy.SelectedItem=approved?owner.DatabaseCreationPolicy:"Choose storage policy...";
                    folder.Text=approved?owner.DatabaseCreationDirectory:"";
                }
                finally{loading=false;}
                status.Text="Database does not exist. Default data/log paths: "+placement.DefaultDataPath+" / "+placement.DefaultLogPath+
                    (SqlServerService.HasCreationSelection(owner)?" — saved placement available.":" — choose and confirm storage.");
            }
            catch(Exception ex)
            {
                if(!panel.IsDisposed)status.Text="Storage not verified: "+SecretRedactor.Redact(ex.Message);
                throw;
            }
            finally{if(!panel.IsDisposed)Refresh();}
        });
        confirm.Click+=(_,_)=>{
            if(!CanNavigateInteractively()||ClassicWorkflow)return;
            if(!Current()){Invalidate();return;}
            try
            {
                SqlServerService.ConfirmCreationSelection(owner,policy.Text,folder.Text);
                status.Text="First installation location confirmed. Save the project profile before deployment.";
                AppendLog("[DATABASE] First creation placement selected in the Database stage.");
                UpdateNavigationState();
            }
            catch(Exception ex){status.Text=SecretRedactor.Redact(ex.Message);}
        };
        return Invalidate;
    }

    private async Task<bool> EnsureDatabasePlacementAsync(CancellationToken ct=default)
    {
        // Review uses the same provider placement validation as CLI, with no
        // duplicate settings dialog. A result for stale profile data is rejected.
        var owner=_profile;
        var snapshot=owner.SnapshotForHealth();
        var fingerprint=_sql.Connections.Fingerprint(owner);
        try
        {
            var placement=ClassicWorkflow
                ?await _deployment.RequireClassicDatabaseAsync(snapshot,ct)
                :await DatabaseLifecycle.RequirePlacementAsync(snapshot,_sql,ct);
            ct.ThrowIfCancellationRequested();
            if(!ReferenceEquals(owner,_profile)||fingerprint!=_sql.Connections.Fingerprint(owner)||
                snapshot.DatabaseMode!=owner.DatabaseMode||snapshot.DatabaseProvider!=owner.DatabaseProvider||
                snapshot.ConnectionStringName!=owner.ConnectionStringName||snapshot.DatabaseFilePath!=owner.DatabaseFilePath||
                snapshot.DatabaseCreationPolicy!=owner.DatabaseCreationPolicy||
                snapshot.DatabaseCreationDirectory!=owner.DatabaseCreationDirectory||
                snapshot.DatabaseCreationName!=owner.DatabaseCreationName||snapshot.DatabaseCreationInstance!=owner.DatabaseCreationInstance)
                throw new InvalidOperationException("Database selection changed during placement inspection.");
            AppendLog("[DATABASE] "+placement.Detail);
            return true;
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Return to the Database stage and verify storage: "+SecretRedactor.Redact(ex.Message),ex);
        }
    }

}
