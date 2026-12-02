using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

// Dedicated modal workflow; deliberately does not read or write WizardForm's
// current DeploymentProfile, global SQL settings or NSPOffice profile.
public sealed class PortfolioDeploymentForm : Form
{
    private readonly Dictionary<string,TextBox> fields=new();
    private readonly Label sqliteLocation=new(){AutoSize=true,MaximumSize=new Size(650,0)};
    private readonly ComboBox provider=new(){DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    private readonly ComboBox operation=new(){DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    private readonly Button plan=new(){Text="Check / Plan",AutoSize=true};
    private readonly Button apply=new(){Text="Apply",AutoSize=true,Enabled=false};
    private readonly TextBox output=new(){Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,WordWrap=false,Dock=DockStyle.Fill};
    private readonly Label status=new(){AutoSize=true,Text="Choose an HTTP package and operation."};
    private PortfolioDeploymentRequest? approved;
    private bool busy;
    private readonly ProjectDeploymentRoute? sourceContract;
    private readonly string workspaceRoot;
    private readonly string repositoryRoot;
    private GenericWeb.DeploymentManager.Models.DeploymentProfile? projectProfile;
    private Func<Task<bool>>? saveProfile;
    private readonly Button preparePackage = new(){Text="Prepare package from source",AutoSize=true};
    private readonly ComboBox dependencyPolicy = new(){DropDownStyle=ComboBoxStyle.DropDownList,Width=150};

    public PortfolioDeploymentForm() : this(null,"","","Hybrid") { }

    internal PortfolioDeploymentForm(ProjectDeploymentRoute? contract,string workspace,string repository,string dependencyMode)
    {
        sourceContract=contract;workspaceRoot=workspace;repositoryRoot=repository;
        dependencyPolicy.Items.AddRange(new object[]{"Offline Only","Hybrid","Online"});
        dependencyPolicy.SelectedItem=dependencyPolicy.Items.Contains(dependencyMode)?dependencyMode:"Hybrid";
        Text="NSP Portfolio — HTTP only / port 5088";
        StartPosition=FormStartPosition.CenterParent;Width=960;Height=830;
        MinimumSize=new Size(780,600);GwdUi.ConfigureForm(this);
        var root=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(12)};
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent,60));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent,40));
        var intro=new Label{AutoSize=true,MaximumSize=new Size(860,0),
            Text="Dedicated local IIS workflow: NSPPortfolio / NSPPortfolioPool. HTTP 5088 only. SQLite is the default for a fresh compatible project; SQL Server is optional. Validate, Install, then Activate (SQL Server only: InitializeSql first). Existing projects and port 80 are not modified. Apply requires a fresh successful plan."};
        root.Controls.Add(intro,0,0);
        var scroller=new Panel{Dock=DockStyle.Fill,AutoScroll=true};
        var table=new TableLayoutPanel{Dock=DockStyle.Top,AutoSize=true,ColumnCount=3,Padding=new Padding(0,4,0,4)};
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,190));table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,90));
        void Row(string title,Control control,Control? extra=null)
        {
            var row=table.RowCount++;table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(new Label{Text=title,AutoSize=true,Anchor=AnchorStyles.Left},0,row);
            table.Controls.Add(control,1,row);if(extra!=null)table.Controls.Add(extra,2,row);
        }
        operation.Items.AddRange(PortfolioDeployment.Operations.Cast<object>().ToArray());operation.SelectedIndex=0;
        Row("Operation",operation);
        provider.Items.Add("SqlServer");
        if(sourceContract is null || sourceContract.SupportsSQLite) provider.Items.Insert(0,"SQLite");
        provider.SelectedItem=sourceContract?.SupportsSQLite==true?"SQLite":"SqlServer";
        Row("Database provider",provider);
        void Field(string key,string title,string initial="",bool folder=false)
        {
            var box=new TextBox{Text=initial,Dock=DockStyle.Fill};fields.Add(key,box);
            box.TextChanged+=(_,_)=>InvalidatePlan();
            Button? browse=null;
            if(folder)
            {
                browse=new Button{Text="Browse",AutoSize=true};
                browse.Click+=(_,_)=>{using var pick=new FolderBrowserDialog{Description=title,ShowNewFolderButton=false};if(pick.ShowDialog(this)==DialogResult.OK)box.Text=pick.SelectedPath;};
            }
            Row(title,box,browse);
        }
        if(sourceContract?.ProjectFile is not null)
        {
            Row("Detected source",new Label{Text=sourceContract.Root,AutoSize=true,MaximumSize=new Size(650,0)});
            Row("Build dependency policy",dependencyPolicy);
            Row("Build from trusted HEAD",preparePackage);
            preparePackage.Click+=async(_,_)=>await PrepareSourcePackageAsync();
            dependencyPolicy.SelectedIndexChanged+=(_,_)=>InvalidatePlan();
        }
        Field("PackageFolder","Verified publish folder",sourceContract?.PackageFolder??"",true);
        Field("HostingRoot","Hosting root",@"D:\NSPPortfolio");
        Field("DataRoot","Persistent data / asset root",@"D:\NSPPortfolioData",true);
        Row("SQLite database file",sqliteLocation);
        Field("BackupRoot","Backup root",@"D:\NSPPortfolioBackups");
        Field("SqlInstance","Local SQL instance","localhost");
        Field("DatabaseCreationDirectory","SQL MDF/LDF folder (blank = server default)","",true);
        Field("IPAddress","Local server IPv4");
        Field("HttpHost","HTTP host / IPv4");
        Field("ManagerUsers","Manager users (; separated)");
        Field("ManagerGroups","Manager groups (; separated)");
        Field("ReaderUsers","Reader users (; separated)");
        Field("ReaderGroups","Reader groups (; separated)");
        Field("ReleaseId","Rollback release ID");
        Field("BackupFolder","Restore backup folder","",true);
        Field("RestoreRoot","New isolated restore root");
        scroller.Controls.Add(table);root.Controls.Add(scroller,0,1);
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,WrapContents=true};
        actions.Controls.Add(plan);actions.Controls.Add(apply);actions.Controls.Add(status);root.Controls.Add(actions,0,2);
        root.Controls.Add(output,0,3);Controls.Add(root);
        operation.SelectedIndexChanged+=(_,_)=>InvalidatePlan();
        void RefreshSqliteLocation()
        {
            if(provider.Text!="SQLite"){sqliteLocation.Text="Not applicable (SQL Server selected).";return;}
            var rootPath=fields["DataRoot"].Text.Trim();
            sqliteLocation.Text=Path.IsPathFullyQualified(rootPath)
                ? Path.Combine(rootPath,"database","Portfolio.db")+" — creation on explicit fresh Install; not an existing database verification."
                : "Choose the intended absolute server-local data root.";
        }
        fields["DataRoot"].TextChanged+=(_,_)=>RefreshSqliteLocation();
        void RefreshProvider()
        {
            RefreshSqliteLocation();
            var sqlite=provider.Text=="SQLite";
            fields["SqlInstance"].Enabled=fields["DatabaseCreationDirectory"].Enabled=!sqlite;
            var old=operation.Text;
            operation.Items.Clear();
            operation.Items.AddRange(PortfolioDeployment.Operations.Where(x=>!sqlite || x is not ("InitializeSql" or "Backup" or "RestoreDrill")).Cast<object>().ToArray());
            operation.SelectedItem=operation.Items.Contains(old)?old:"Validate";
            InvalidatePlan();
        }
        provider.SelectedIndexChanged+=(_,_)=>RefreshProvider();
        RefreshProvider();
        plan.Click+=async(_,_)=>await Execute(false);
        apply.Click+=async(_,_)=>await Execute(true);
        FormClosing+=(_,e)=>{if(busy){e.Cancel=true;status.Text="Operation running. Do not interrupt an IIS or SQL mutation."; }};
    }
    private void InvalidatePlan(){approved=null;apply.Enabled=false;if(!busy)status.Text="Run Check / Plan for these settings.";}
    private PortfolioDeploymentRequest CaptureRequest(bool execute)
    {
        string Get(string name)=>fields[name].Text.Trim();
        string[] Split(string name)=>Get(name).Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        return new(){Operation=(string)operation.SelectedItem!,Apply=execute,DatabaseProvider=provider.Text,PackageFolder=Get("PackageFolder"),
            HostingRoot=Get("HostingRoot"),DataRoot=Get("DataRoot"),BackupRoot=Get("BackupRoot"),
            SqlInstance=provider.Text=="SQLite"?"":Get("SqlInstance"),IPAddress=Get("IPAddress"),HttpHost=Get("HttpHost"),
            DatabaseCreationDirectory=provider.Text=="SQLite"?"":Get("DatabaseCreationDirectory"),DatabaseCreationPolicy=provider.Text=="SQLite"?"Application initializes":Get("DatabaseCreationDirectory").Length==0?"SQL Server default":"Custom directory",
            ManagerUsers=Split("ManagerUsers"),ManagerGroups=Split("ManagerGroups"),ReaderUsers=Split("ReaderUsers"),ReaderGroups=Split("ReaderGroups"),
            ReleaseId=Get("ReleaseId"),BackupFolder=Get("BackupFolder"),RestoreRoot=Get("RestoreRoot")};
    }
    internal void BindProjectProfile(GenericWeb.DeploymentManager.Models.DeploymentProfile profile,Func<Task<bool>> save)
    {
        projectProfile=profile;saveProfile=save;
        if(provider.Items.Contains(profile.DatabaseProvider))provider.SelectedItem=profile.DatabaseProvider;
        void Set(string key,string value){if(!string.IsNullOrWhiteSpace(value))fields[key].Text=value;}
        Set("HostingRoot",profile.HostingRoot);Set("DataRoot",profile.PortfolioAssetRoot);Set("BackupRoot",profile.BackupRoot);
        Set("SqlInstance",profile.SqlInstance);Set("DatabaseCreationDirectory",profile.DatabaseCreationDirectory);
        Set("IPAddress",profile.PortfolioIPAddress);Set("HttpHost",profile.PortfolioHttpHost);
        Set("ManagerUsers",profile.PortfolioManagerUsers);Set("ManagerGroups",profile.PortfolioManagerGroups);
        Set("ReaderUsers",profile.PortfolioReaderUsers);Set("ReaderGroups",profile.PortfolioReaderGroups);
        if(sourceContract?.PackageFolder is null)Set("PackageFolder",profile.ReadyPublishFolder);
    }
    private void StoreProjectSettings(PortfolioDeploymentRequest request)
    {
        if(projectProfile is not { } p)return;
        p.ApplicationName=PortfolioHttpContractAdapter.AssemblyName;p.SiteName=PortfolioDeployment.Site;p.AppPoolName=PortfolioDeployment.Pool;
        var sqlite=request.DatabaseProvider=="SQLite";
        p.DatabaseName=sqlite?"":PortfolioDeployment.Site;p.DatabaseMode=sqlite?DatabaseContract.Local:DatabaseContract.SqlServer;p.DatabaseProvider=request.DatabaseProvider;p.ConnectionStringName="Portfolio";
        p.DatabaseFilePath=sqlite?Path.Combine(request.DataRoot,"database","Portfolio.db"):"";
        p.HttpPort=5088;p.HostHeader="";p.HealthPath="/api/health";p.UseDefaultIisWebsite=false;p.TargetMode="Local Server";
        p.HostingRoot=request.HostingRoot;p.PortfolioAssetRoot=request.DataRoot;p.BackupRoot=request.BackupRoot;
        p.SqlInstance=request.SqlInstance;p.DatabaseCreationDirectory=request.DatabaseCreationDirectory;p.DatabaseCreationPolicy=request.DatabaseCreationPolicy;
        p.DatabaseCreationName=p.DatabaseName;p.DatabaseCreationInstance=p.SqlInstance;
        p.PortfolioIPAddress=request.IPAddress;p.PortfolioHttpHost=request.HttpHost;
        p.PortfolioManagerUsers=string.Join(";",request.ManagerUsers);p.PortfolioManagerGroups=string.Join(";",request.ManagerGroups);
        p.PortfolioReaderUsers=string.Join(";",request.ReaderUsers);p.PortfolioReaderGroups=string.Join(";",request.ReaderGroups);
        p.ReadyPublishFolder=request.PackageFolder;p.DependencyResolutionMode=dependencyPolicy.Text;p.OfflineBuild=p.DependencyResolutionMode=="Offline Only";
    }

    private async Task PrepareSourcePackageAsync()
    {
        var contract=sourceContract;
        if(busy || contract?.ProjectFile is null)return;
        if(MessageBox.Show(this,"Build the exact clean Git HEAD of this trusted source? This runs its normal .NET build in an isolated GWD workspace; it does not deploy or change IIS/SQL. The source must be trusted.","Confirm source build",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        var target=CaptureRequest(false);
        var mode=(string)dependencyPolicy.SelectedItem!;
        InvalidatePlan();busy=true;plan.Enabled=apply.Enabled=operation.Enabled=preparePackage.Enabled=dependencyPolicy.Enabled=provider.Enabled=false;
        foreach(var f in fields.Values)f.ReadOnly=true;
        status.Text="Preparing verified HTTP package (no IIS/SQL action)...";
        try
        {
            var progress=new Progress<string>(line=>output.AppendText(line+Environment.NewLine));
            var package=await Task.Run(()=>PortfolioSourceBuilder.PrepareAsync(contract,workspaceRoot,repositoryRoot,mode,target,progress));
            fields["PackageFolder"].Text=package;
            operation.SelectedItem="Validate";
            status.Text="Verified package ready. Choose an operation and run Check / Plan.";
        }
        catch(Exception ex){status.Text="Package preparation failed — no deployment performed.";output.AppendText(SecretRedactor.Redact(ex.Message)+Environment.NewLine);}
        finally
        {
            busy=false;plan.Enabled=operation.Enabled=preparePackage.Enabled=dependencyPolicy.Enabled=provider.Enabled=true;
            foreach(var f in fields.Values)f.ReadOnly=false;
        }
    }
    // The operator explicitly chooses the future SQLite storage root before
    // the first install plan. Nothing is created by this dialog or the plan.
    private bool ChooseFreshSqliteRoot()
    {
        using var dialog=new Form{Text="First SQLite installation — database location",StartPosition=FormStartPosition.CenterParent,
            Width=760,Height=245,MinimizeBox=false,MaximizeBox=false};
        var layout=new TableLayoutPanel{Dock=DockStyle.Fill,Padding=new Padding(12),ColumnCount=1,RowCount=4};
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label{AutoSize=true,MaximumSize=new Size(700,0),Text="No pre-existing database is required. Choose a NEW dedicated local data folder. Install will initialize Portfolio.db; Check / Plan creates nothing. Do not select an existing data folder."},0,0);
        var path=new TextBox{Dock=DockStyle.Top,Text=fields["DataRoot"].Text.Trim()};
        layout.Controls.Add(path,0,1);
        var preview=new Label{AutoSize=true,MaximumSize=new Size(700,0)};
        layout.Controls.Add(preview,0,2);
        var buttons=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true,FlowDirection=FlowDirection.RightToLeft};
        var cancel=new Button{Text="Cancel",AutoSize=true,DialogResult=DialogResult.Cancel};
        var ok=new Button{Text="Confirm location",AutoSize=true};
        buttons.Controls.Add(cancel);buttons.Controls.Add(ok);layout.Controls.Add(buttons,0,3);
        dialog.Controls.Add(layout);dialog.CancelButton=cancel;
        void Preview()
        {
            var value=path.Text.Trim();ok.Enabled=Path.IsPathFullyQualified(value);
            preview.Text=ok.Enabled?"Database file: "+Path.Combine(value,"database","Portfolio.db"):"Enter an absolute path, e.g. D:\\NSPPortfolioData";
        }
        path.TextChanged+=(_,_)=>Preview();Preview();
        ok.Click+=(_,_)=>{
            try{
                var rootPath=DeploymentPathSafety.RequireExclusiveLocalTarget(path.Text.Trim());
                if(new DriveInfo(Path.GetPathRoot(rootPath)!).DriveType!=DriveType.Fixed)throw new IOException("Choose a fixed local drive.");
                if(File.Exists(rootPath)||Directory.Exists(rootPath))throw new IOException("Choose a NEW dedicated folder that does not exist. Existing data will not be overwritten.");
                fields["DataRoot"].Text=rootPath;dialog.DialogResult=DialogResult.OK;dialog.Close();
            }catch(Exception ex){MessageBox.Show(dialog,SecretRedactor.Redact(ex.Message),"Database location",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        };
        return dialog.ShowDialog(this)==DialogResult.OK;
    }

    private async Task Execute(bool execute)
    {
        if(busy)return;
        if(!execute&&provider.Text=="SQLite"&&operation.Text=="Install"&&!ChooseFreshSqliteRoot())return;
        var request=CaptureRequest(execute);
        if(execute)
        {
            if(approved==null||System.Text.Json.JsonSerializer.Serialize(approved)!=System.Text.Json.JsonSerializer.Serialize(request with{Apply=false}))
            {InvalidatePlan();return;}
            if(request.Operation=="Install"&&request.DatabaseProvider=="SQLite"&&MessageBox.Show(this,
                "Create a NEW SQLite database at "+Path.Combine(request.DataRoot,"database","Portfolio.db")+"? Existing data will not be replaced.",
                "Confirm first SQLite database",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            if(projectProfile is not null && saveProfile is not null)
            {
                StoreProjectSettings(request);
                if(!await saveProfile())return;
            }
            if(request.Operation=="InitializeSql"&&MessageBox.Show(this,"For a missing database, use "+(request.DatabaseCreationDirectory.Length==0?"the SQL Server default MDF/LDF location":request.DatabaseCreationDirectory)+"? Existing database files are never relocated.","First database placement",MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            if(MessageBox.Show(this,"Apply "+request.Operation+" to the dedicated Portfolio target? No changes to NSPOffice are intended.","Confirm Portfolio operation",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        }
        approved=null;busy=true;plan.Enabled=apply.Enabled=preparePackage.Enabled=dependencyPolicy.Enabled=provider.Enabled=false;operation.Enabled=false;
        foreach(var f in fields.Values)f.ReadOnly=true;
        status.Text="Running "+request.Operation+(execute?" (Apply)":" (read-only plan)");
        output.AppendText(Environment.NewLine+"=== "+status.Text+" ==="+Environment.NewLine);
        try
        {
            await PortfolioDeployment.RunAsync(request,new Progress<string>(line=>output.AppendText(line+Environment.NewLine)));
            status.Text=execute?"Operation completed. Verify the output.":"Check / Plan passed.";
            if(!execute&&request.Operation is not ("Validate" or "Health"))approved=request;
        }
        catch(Exception e){status.Text="Failed — review output.";output.AppendText(SecretRedactor.Redact(e.Message)+Environment.NewLine);}
        finally
        {
            busy=false;operation.Enabled=true;plan.Enabled=true;preparePackage.Enabled=dependencyPolicy.Enabled=provider.Enabled=true;apply.Enabled=approved!=null;
            foreach(var f in fields.Values)f.ReadOnly=false;
        }
    }
}
