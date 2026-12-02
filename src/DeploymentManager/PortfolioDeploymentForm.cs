using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

// Dedicated modal workflow; deliberately does not read or write WizardForm's
// current DeploymentProfile, global SQL settings or NSPOffice profile.
public sealed class PortfolioDeploymentForm : Form
{
    private readonly Dictionary<string,TextBox> fields=new();
    private readonly ComboBox operation=new(){DropDownStyle=ComboBoxStyle.DropDownList,Dock=DockStyle.Fill};
    private readonly Button plan=new(){Text="Check / Plan",AutoSize=true};
    private readonly Button apply=new(){Text="Apply",AutoSize=true,Enabled=false};
    private readonly TextBox output=new(){Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,WordWrap=false,Dock=DockStyle.Fill};
    private readonly Label status=new(){AutoSize=true,Text="Choose an HTTP package and operation."};
    private PortfolioDeploymentRequest? approved;
    private bool busy;

    public PortfolioDeploymentForm()
    {
        Text="NSP Portfolio — HTTP only / port 5088";
        StartPosition=FormStartPosition.CenterParent;Width=960;Height=830;
        MinimumSize=new Size(780,600);GwdUi.ConfigureForm(this);
        var root=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(12)};
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent,60));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent,40));
        var intro=new Label{AutoSize=true,MaximumSize=new Size(860,0),
            Text="Dedicated local IIS workflow: NSPPortfolio / NSPPortfolioPool / NSPPortfolio database. HTTP 5088 only. Existing projects and port 80 are not modified. Start with Validate, Install, InitializeSql, Activate. Apply always requires a fresh successful plan."};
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
        Field("PackageFolder","Verified publish folder","",true);
        Field("HostingRoot","Hosting root",@"D:\NSPPortfolio");
        Field("DataRoot","Asset root",@"D:\NSPPortfolioData");
        Field("BackupRoot","Backup root",@"D:\NSPPortfolioBackups");
        Field("SqlInstance","Local SQL instance","localhost");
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
        plan.Click+=async(_,_)=>await Execute(false);
        apply.Click+=async(_,_)=>await Execute(true);
        FormClosing+=(_,e)=>{if(busy){e.Cancel=true;status.Text="Operation running. Do not interrupt an IIS or SQL mutation."; }};
    }
    private void InvalidatePlan(){approved=null;apply.Enabled=false;if(!busy)status.Text="Run Check / Plan for these settings.";}
    private PortfolioDeploymentRequest CaptureRequest(bool execute)
    {
        string Get(string name)=>fields[name].Text.Trim();
        string[] Split(string name)=>Get(name).Split(';',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        return new(){Operation=(string)operation.SelectedItem!,Apply=execute,PackageFolder=Get("PackageFolder"),
            HostingRoot=Get("HostingRoot"),DataRoot=Get("DataRoot"),BackupRoot=Get("BackupRoot"),
            SqlInstance=Get("SqlInstance"),IPAddress=Get("IPAddress"),HttpHost=Get("HttpHost"),
            ManagerUsers=Split("ManagerUsers"),ManagerGroups=Split("ManagerGroups"),ReaderUsers=Split("ReaderUsers"),ReaderGroups=Split("ReaderGroups"),
            ReleaseId=Get("ReleaseId"),BackupFolder=Get("BackupFolder"),RestoreRoot=Get("RestoreRoot")};
    }
    private async Task Execute(bool execute)
    {
        if(busy)return;
        var request=CaptureRequest(execute);
        if(execute)
        {
            if(approved==null||System.Text.Json.JsonSerializer.Serialize(approved)!=System.Text.Json.JsonSerializer.Serialize(request with{Apply=false}))
            {InvalidatePlan();return;}
            if(MessageBox.Show(this,"Apply "+request.Operation+" to the dedicated Portfolio target? No changes to NSPOffice are intended.","Confirm Portfolio operation",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        }
        approved=null;busy=true;plan.Enabled=apply.Enabled=false;operation.Enabled=false;
        foreach(var f in fields.Values)f.ReadOnly=true;
        status.Text="Running "+request.Operation+(execute?" (Apply)":" (read-only plan)");
        output.AppendText(Environment.NewLine+"=== "+status.Text+" ==="+Environment.NewLine);
        try
        {
            await PortfolioDeployment.RunAsync(request,new Progress<string>(line=>output.AppendText(line+Environment.NewLine)));
            status.Text=execute?"Operation completed. Verify the output.":"Check / Plan passed.";
            if(!execute&&request.Operation!="Validate")approved=request;
        }
        catch(Exception e){status.Text="Failed — review output.";output.AppendText(SecretRedactor.Redact(e.Message)+Environment.NewLine);}
        finally
        {
            busy=false;operation.Enabled=true;plan.Enabled=true;apply.Enabled=approved!=null;
            foreach(var f in fields.Values)f.ReadOnly=false;
        }
    }
}
