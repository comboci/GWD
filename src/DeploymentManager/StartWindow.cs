using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

internal sealed class StartWindow : Form
{
    private readonly RecentProjectStore store;
    private readonly ListView recent = new(){Dock=DockStyle.Fill,View=View.Details,FullRowSelect=true,MultiSelect=false};
    internal string? SelectedProfile {get;private set;}

    internal StartWindow(AppDataService data)
    {
        store=new(data);
        Text="Generic Web Deployment Manager — Start";
        StartPosition=FormStartPosition.CenterScreen;
        Width=1050;Height=570;MinimumSize=new Size(780,400);
        GwdUi.ConfigureForm(this);
        var root=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=3,Padding=new Padding(18)};
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));root.RowStyles.Add(new RowStyle(SizeType.Percent,100));root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(new Label{Text="Get started — choose a project",AutoSize=true,Font=GwdUi.DialogHeading},0,0);
        recent.Columns.Add("Project",200);recent.Columns.Add("Profile path",450);recent.Columns.Add("Last use / modified",150);recent.Columns.Add("Status",180);
        root.Controls.Add(recent,0,1);
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true};
        var fresh=new Button{Text="New Project",AutoSize=true};
        var open=new Button{Text="Open Existing Project...",AutoSize=true};
        var select=new Button{Text="Open selected recent project",AutoSize=true,Enabled=false};
        var refresh=new Button{Text="Refresh",AutoSize=true};
        var close=new Button{Text="Exit",DialogResult=DialogResult.Cancel,AutoSize=true};
        actions.Controls.AddRange([fresh,open,select,refresh,close]);root.Controls.Add(actions,0,2);Controls.Add(root);
        fresh.Click+=(_,_)=>{SelectedProfile=null;DialogResult=DialogResult.OK;Close();};
        open.Click+=(_,_)=>{using var pick=new OpenFileDialog{Title="Open deployment project",Filter="Project profiles (*.json)|*.json",InitialDirectory=store.ProfilesFolder};
            if(pick.ShowDialog(this)==DialogResult.OK)Choose(pick.FileName);};
        select.Click+=(_,_)=>OpenSelected();
        recent.DoubleClick+=(_,_)=>OpenSelected();
        recent.SelectedIndexChanged+=(_,_)=>select.Enabled=recent.SelectedItems.Count==1 && recent.SelectedItems[0].Tag is RecentProject {Valid:true};
        refresh.Click+=(_,_)=>RefreshProjects();
        CancelButton=close;
        Shown+=(_,_)=>RefreshProjects();
    }

    private void RefreshProjects()
    {
        recent.Items.Clear();
        foreach(var entry in store.List())
        {
            var item=new ListViewItem(new[]{entry.Name,entry.Path,entry.LastUseUtc==DateTime.MinValue?"Unknown":entry.LastUseUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),entry.Valid?entry.Detail:"Invalid / missing: "+entry.Detail}){Tag=entry};
            if(!entry.Valid)item.ForeColor=Color.Firebrick;
            recent.Items.Add(item);
        }
    }
    private void OpenSelected()
    {
        if(recent.SelectedItems.Count==1&&recent.SelectedItems[0].Tag is RecentProject{Valid:true} p)Choose(p.Path);
    }
    private void Choose(string path)
    {
        try
        {
            var loaded=WizardForm.ReadProjectProfileFile(path);
            if(string.IsNullOrWhiteSpace(loaded.Profile.ApplicationName))throw new InvalidDataException("Profile identity is incomplete.");
            SelectedProfile=Path.GetFullPath(path);DialogResult=DialogResult.OK;Close();
        }
        catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Cannot open project",MessageBoxButtons.OK,MessageBoxIcon.Warning);RefreshProjects();}
    }
}
