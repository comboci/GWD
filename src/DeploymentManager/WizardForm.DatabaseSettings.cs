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

    private async Task<bool> EnsureDatabasePlacementAsync(CancellationToken ct=default)
    {
        DatabaseContract.RequireSelection(_profile);
        if(_profile.BuildMode=="Fast Local Test"||_profile.DatabaseMode==DatabaseContract.None)return true;
        if(_profile.DatabaseMode==DatabaseContract.Local)
        {
            if(string.IsNullOrWhiteSpace(_profile.DatabaseFilePath)||!File.Exists(_profile.DatabaseFilePath)&&_profile.DatabaseCreationPolicy!="Application initializes")
                if(!EditDatabaseConfiguration(_profile,this))return false;
            DatabaseContract.RequireLocalFile(_profile);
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
