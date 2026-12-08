using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

internal sealed class StartWindow : GwdForm
{
    private readonly RecentProjectStore store;
    private readonly ListView recent = new(){Dock=DockStyle.Fill,View=View.Details,FullRowSelect=true,MultiSelect=false};
    private readonly string? activeProfile;
    private readonly Label notice=new(){Dock=DockStyle.Fill,AutoSize=true};
    internal string? SelectedProfile {get;private set;}

    internal StartWindow(AppDataService data,bool manageOnly=false,string? activeProfile=null)
    {
        store=new(data);
        this.activeProfile=activeProfile;
        Text=manageOnly?$"Manage Projects — GWD {ProductInfo.DisplayVersion}":$"Generic Web Deployment Manager {ProductInfo.DisplayVersion} — Open Project";
        StartPosition=manageOnly?FormStartPosition.CenterParent:FormStartPosition.CenterScreen;
        Width=1200;Height=620;MinimumSize=new Size(850,420);
        GwdUi.ConfigureForm(this);
        var root=new TableLayoutPanel{Dock=DockStyle.Fill,ColumnCount=1,RowCount=4,Padding=new Padding(18)};
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));root.RowStyles.Add(new RowStyle(SizeType.AutoSize));root.RowStyles.Add(new RowStyle(SizeType.Percent,100));root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(new Label{Text=manageOnly?$"Manage saved profiles — GWD {ProductInfo.DisplayVersion}":$"Open Project — GWD {ProductInfo.DisplayVersion}",AutoSize=true,Font=GwdUi.DialogHeading},0,0);
        root.Controls.Add(notice,0,1);
        recent.Columns.Add("Project profile",180);recent.Columns.Add("Profile path",450);recent.Columns.Add("Last use / modified",150);recent.Columns.Add("Status / deployment identity",360);
        recent.ShowItemToolTips=true;
        root.Controls.Add(recent,0,2);
        var actions=new FlowLayoutPanel{Dock=DockStyle.Fill,AutoSize=true};
        var fresh=new Button{Text="New Project",AutoSize=true,Visible=!manageOnly};
        var open=new Button{Text="Import Existing Project...",AutoSize=true};
        var select=new Button{Text="Open selected project",AutoSize=true,Enabled=false};
        var rename=new Button{Text="Rename Project...",AutoSize=true,Enabled=false};
        var delete=new Button{Text="Delete Project...",AutoSize=true,Enabled=false,ForeColor=Color.Firebrick};
        var refresh=new Button{Text="Refresh",AutoSize=true};
        var archive=new Button{Text="Open Profile Archive",AutoSize=true};
        var close=new Button{Text=manageOnly?"Close":"Exit",DialogResult=DialogResult.Cancel,AutoSize=true};
        actions.Controls.AddRange([fresh,open,select,rename,delete,refresh,archive,close]);root.Controls.Add(actions,0,3);Controls.Add(root);
        fresh.Click+=(_,_)=>{SelectedProfile=null;DialogResult=DialogResult.OK;Close();};
        open.Click+=(_,_)=>{using var pick=new OpenFileDialog{Title="Import deployment project",Filter="Project profiles (*.json)|*.json",InitialDirectory=store.ProfilesFolder};
            if(pick.ShowDialog(this)==DialogResult.OK)Choose(pick.FileName);};
        select.Click+=(_,_)=>OpenSelected();
        recent.DoubleClick+=(_,_)=>OpenSelected();
        var menu=new ContextMenuStrip();
        var contextOpen=new ToolStripMenuItem("Open Project",null,(_,_)=>OpenSelected());
        var contextRename=new ToolStripMenuItem("Rename Project...",null,(_,_)=>RenameSelected());
        var contextDelete=new ToolStripMenuItem("Delete Project...",null,(_,_)=>DeleteSelected());
        menu.Items.AddRange([contextOpen,contextRename,contextDelete]);
        recent.ContextMenuStrip=menu;
        void SyncButtons()
        {
            var entry=SelectedEntry();
            select.Enabled=contextOpen.Enabled=entry?.Valid==true;
            rename.Enabled=contextRename.Enabled=entry is {Valid:true}&&!IsActive(entry);
            delete.Enabled=contextDelete.Enabled=entry is not null&&entry.FileHash.Length>0&&!IsActive(entry);
        }
        recent.SelectedIndexChanged+=(_,_)=>SyncButtons();
        menu.Opening+=(_,_)=>SyncButtons();
        recent.MouseDown+=(_,e)=>{if(e.Button==MouseButtons.Right&&recent.GetItemAt(e.X,e.Y) is { } item)item.Selected=true;};
        rename.Click+=(_,_)=>RenameSelected();
        delete.Click+=(_,_)=>DeleteSelected();
        refresh.Click+=(_,_)=>RefreshProjects();
        archive.Click+=(_,_)=>{
            try
            {
                if(!Directory.Exists(store.ArchiveFolder)){MessageBox.Show(this,"There are no archived profiles yet.","Profile Archive");return;}
                var folder=DeploymentPathSafety.Normalize(store.ArchiveFolder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder){UseShellExecute=true});
            }
            catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Cannot open archive",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        };
        CancelButton=close;
        Shown+=(_,_)=>RefreshProjects();
        Disposed+=(_,_)=>menu.Dispose();
    }

    private RecentProject? SelectedEntry()=>recent.SelectedItems.Count==1?recent.SelectedItems[0].Tag as RecentProject:null;
    private bool IsActive(RecentProject entry)=>activeProfile is not null&&string.Equals(Path.GetFullPath(activeProfile),entry.Path,StringComparison.OrdinalIgnoreCase);

    private void RefreshProjects(bool migrate=true)
    {
        recent.Items.Clear();
        try
        {
            var entries=migrate?store.List():store.ListCurrent();
            foreach(var entry in entries)
            {
                var detail=entry.Valid?entry.Detail:"Invalid: "+entry.Detail;
                if(IsActive(entry))detail+=" | Currently open";
                var item=new ListViewItem(new[]{entry.Name,entry.Path,entry.LastUseUtc==DateTime.MinValue?"Unknown":entry.LastUseUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),detail}){Tag=entry,ToolTipText=detail};
                if(!entry.Valid)item.ForeColor=Color.Firebrick;
                recent.Items.Add(item);
            }
            notice.Text=entries.Any(x=>x.Detail.Contains("Other saved settings archived",StringComparison.Ordinal))
                ?"Profiles are unified. Some older settings differ and were preserved in Profile Archive. Review the active profile before deploying."
                :"One managed profile folder: "+store.ProfilesFolder+". Delete permanently removes the selected profile only. IIS, databases, source and backups remain unchanged.";
            notice.ForeColor=Color.DarkSlateGray;
            if(Directory.Exists(store.LegacyFolder)&&Directory.EnumerateFiles(store.LegacyFolder,"*.json",SearchOption.TopDirectoryOnly).Any())
                notice.Text+=" Some unreadable legacy profiles remain in the old Projects folder; review them manually." ;
        }
        catch(Exception ex){notice.Text="Profile inventory blocked: "+SecretRedactor.Redact(ex.Message);notice.ForeColor=Color.Firebrick;}
    }
    private void OpenSelected()
    {
        if(SelectedEntry() is {Valid:true} p)Choose(p.Path);
    }
    private void Choose(string path)
    {
        try
        {
            SelectedProfile=store.Import(path);DialogResult=DialogResult.OK;Close();
        }
        catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Cannot open project",MessageBoxButtons.OK,MessageBoxIcon.Warning);RefreshProjects();}
    }
    private void DeleteSelected()
    {
        if(SelectedEntry() is not { } entry||IsActive(entry))return;
        if(MessageBox.Show(this,"Permanently delete '"+entry.Name+"'?\r\n\r\nThe saved profile will be deleted, not archived. No website, application pool, source, database, deployment files, logs or backups will be deleted.\r\n\r\n"+entry.Path,
            "Delete Project",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
        try
        {
            store.Delete(entry);
            RefreshProjects(migrate:false);
        }
        catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Delete blocked",MessageBoxButtons.OK,MessageBoxIcon.Warning);RefreshProjects(migrate:false);}
    }
    private void RenameSelected()
    {
        if(SelectedEntry() is not {Valid:true} entry||IsActive(entry))return;
        using var form=new GwdForm{Text="Rename Project — profile only",StartPosition=FormStartPosition.CenterParent,Width=510,Height=180};
        var panel=new FlowLayoutPanel{Dock=DockStyle.Fill,FlowDirection=FlowDirection.TopDown,WrapContents=false,Padding=new Padding(12)};
        var name=new TextBox{Text=entry.Name,Width=450};
        var ok=new Button{Text="Rename",DialogResult=DialogResult.OK,AutoSize=true};
        var cancel=new Button{Text="Cancel",DialogResult=DialogResult.Cancel,AutoSize=true};
        panel.Controls.Add(new Label{Text="Changes the profile name, not the application or IIS identity.",AutoSize=true});
        panel.Controls.Add(name);var buttons=new FlowLayoutPanel{AutoSize=true};buttons.Controls.AddRange([ok,cancel]);panel.Controls.Add(buttons);form.Controls.Add(panel);form.CancelButton=cancel;
        if(form.ShowDialog(this)!=DialogResult.OK)return;
        try{store.Rename(entry,name.Text);RefreshProjects();}
        catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Rename blocked",MessageBoxButtons.OK,MessageBoxIcon.Warning);RefreshProjects();}
    }
}
