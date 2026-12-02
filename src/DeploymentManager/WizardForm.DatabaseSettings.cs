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
            AutoSize = true, Enabled = owner.DatabaseProvider == "SQLite",
            Checked = owner.DatabaseProvider == "SQLite" && owner.DatabaseCreationPolicy == "Application initializes"
        };
        var status = new Label { Text = "Placement not checked for this visit.", AutoSize = true, MaximumSize = new Size(740, 0) };
        var check = new Button { Text = "Check database placement", AutoSize = true };
        body.Controls.Add(provider);
        body.Controls.Add(new Label { Text = "Connection string name (from project settings)", AutoSize = true });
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
                CheckFileExists = owner.DatabaseProvider != "SQLite"
            };
            if (picker.ShowDialog(this) == DialogResult.OK) file.Text = picker.FileName;
        };
        check.Click += (_, _) =>
        {
            try
            {
                var path = DatabaseContract.RequireLocalFile(owner);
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

    private async Task<bool> EnsureDatabasePlacementAsync(CancellationToken ct=default)
    {
        DatabaseContract.RequireSelection(_profile);
        if(_profile.BuildMode=="Fast Local Test"||_profile.DatabaseMode==DatabaseContract.None)return true;
        if(_profile.DatabaseMode==DatabaseContract.Local)
        {
            // Review and deployment revalidate the same profile. Never open a
            // second settings editor or infer consent for a missing database here.
            ct.ThrowIfCancellationRequested();
            try { DatabaseContract.RequireLocalFile(_profile); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            { throw new InvalidOperationException("Return to the Database stage: " + SecretRedactor.Redact(ex.Message), ex); }
            return true;
        }
        if(!DatabaseContract.NeedsSql(_profile))return false;
        // This is a read-only metadata query. Never create a database at this step.
        var placement=await _sql.InspectDatabasePlacementAsync(_profile,ct);
        if(placement.Exists)
        {
            AppendLog("[DATABASE] Existing database — preserve physical files: "+string.Join("; ",placement.Files));
            return true;
        }
        if(SqlServerService.HasCreationSelection(_profile))return true;
        using var dialog=new Form{Text="First database installation",StartPosition=FormStartPosition.CenterParent,Width=780,Height=260};
        var panel=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false,Padding=new Padding(14)};
        panel.Controls.Add(new Label{AutoSize=true,MaximumSize=new Size(720,0),Text=$"Database '{_profile.DatabaseName}' does not exist on '{_profile.SqlInstance}'. Choose where the SQL Server service will create the MDF and LDF files. Defaults: {placement.DefaultDataPath} / {placement.DefaultLogPath}. Existing databases will never be relocated."});
        var useDefault=new RadioButton{Text="Use SQL Server default data/log locations",AutoSize=true,Checked=true};
        var custom=new RadioButton{Text="Use a dedicated local directory",AutoSize=true};var folder=new TextBox{Width=620,Enabled=false};var browse=new Button{Text="Browse...",AutoSize=true,Enabled=false};
        custom.CheckedChanged+=(_,_)=>folder.Enabled=browse.Enabled=custom.Checked;
        browse.Click+=(_,_)=>{using var pick=new FolderBrowserDialog{ShowNewFolderButton=false};if(pick.ShowDialog(dialog)==DialogResult.OK)folder.Text=pick.SelectedPath;};
        var buttons=new FlowLayoutPanel{AutoSize=true};var ok=new Button{Text="Confirm location",DialogResult=DialogResult.OK,AutoSize=true};var cancel=new Button{Text="Cancel",DialogResult=DialogResult.Cancel,AutoSize=true};buttons.Controls.AddRange([ok,cancel]);
        panel.Controls.AddRange([useDefault,custom,folder,browse,buttons]);dialog.Controls.Add(panel);dialog.CancelButton=cancel;
        if(dialog.ShowDialog(this)!=DialogResult.OK)return false;
        _profile.DatabaseCreationDirectory=custom.Checked?DatabaseContract.ValidateExternalDatabaseDirectory(_profile,folder.Text.Trim()):"";
        _profile.DatabaseCreationPolicy=custom.Checked?"Custom directory":"SQL Server default";
        _profile.DatabaseCreationInstance=_profile.SqlInstance;_profile.DatabaseCreationName=_profile.DatabaseName;
        AppendLog("[DATABASE] First creation placement selected. Save project profile before deployment.");
        return true;
    }
}
