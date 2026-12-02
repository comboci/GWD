using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    // V310 intentionally exposes inventory and a blocking safety boundary.
    // The global destructive operation is not enabled until its independent
    // all-sites backup/ownership and verified recovery transaction is tested.
    private async Task ShowCleanIisInventoryAsync()
    {
        if(!CanNavigateInteractively())return;
        if(_profile.TargetMode!="Local Server")
        {MessageBox.Show(this,"Remote cleanup is blocked until equivalent target-side ownership and backup evidence are available.","Clean IIS Websites",MessageBoxButtons.OK,MessageBoxIcon.Warning);return;}
        _pageActionRunning=true;
        try
        {
            UpdateNavigationState();
            var appcmd=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"System32","inetsrv","appcmd.exe");
            if(!File.Exists(appcmd))throw new IOException("IIS management unavailable.");
            async Task<string> Read(string args)
            {
                var result=await _runner.RunAsync(appcmd,args,timeout:TimeSpan.FromSeconds(30));
                if(result.ExitCode!=0||!string.IsNullOrWhiteSpace(result.Error)||result.Output.Contains("[... earlier process output omitted",StringComparison.Ordinal))
                    throw new IOException("IIS inventory failed: "+args);
                return result.Output;
            }
            var sitesXml=await Read("list site /xml");var appsXml=await Read("list app /xml");var vdirsXml=await Read("list vdir /xml");var poolsXml=await Read("list apppool /xml");
            var sites=IisInventoryParser.ParseSites(sitesXml,appsXml,vdirsXml);
            var pools=IisInventoryParser.ParsePools(poolsXml);
            var dirs=IisInventoryParser.ParseVirtualDirectories(vdirsXml);
            using var form=new Form{Text="Clean IIS Websites — inventory only",StartPosition=FormStartPosition.CenterParent,Width=1050,Height=750};
            var banner=new Label{Dock=DockStyle.Top,Height=80,ForeColor=Color.Firebrick,Text="DANGER — all-site cleanup could delete Default Web Site and NSPOffice on "+Environment.MachineName+".\r\nBLOCKED: a complete recoverable configuration/content backup and exclusive ownership of all paths have not been proven. No deletion is authorized."};
            var info=new TextBox{Dock=DockStyle.Fill,Multiline=true,ReadOnly=true,ScrollBars=ScrollBars.Both,WordWrap=false};
            info.Text=string.Join(Environment.NewLine,sites.Select(s=>$"{s.Name} | {s.State} | {s.Bindings} | {s.AppPool} | {s.PhysicalPath}"))+
                "\r\n\r\nAPPLICATION POOLS\r\n"+string.Join("\r\n",pools.Select(p=>$"{p.Name} | {p.State}"))+
                "\r\n\r\nVIRTUAL DIRECTORIES\r\n"+string.Join("\r\n",dirs.Select(x=>x.Key+" | "+x.Value))+
                "\r\n\r\nAPPLICATION DEPENDENCIES (raw inventory)\r\n"+appsXml;
            var buttons=new FlowLayoutPanel{Dock=DockStyle.Bottom,Height=46,FlowDirection=FlowDirection.RightToLeft};
            var cancel=new Button{Text="Cancel / Close",AutoSize=true,DialogResult=DialogResult.Cancel};
            var apply=new Button{Text="Delete all IIS websites — BLOCKED",AutoSize=true,Enabled=false,ForeColor=Color.Firebrick};
            buttons.Controls.AddRange([cancel,apply]);form.Controls.Add(info);form.Controls.Add(banner);form.Controls.Add(buttons);form.CancelButton=cancel;form.AcceptButton=cancel;
            form.ShowDialog(this);
        }
        catch(Exception ex){MessageBox.Show(this,SecretRedactor.Redact(ex.Message),"Cleanup inventory blocked",MessageBoxButtons.OK,MessageBoxIcon.Warning);}
        finally{_pageActionRunning=false;if(!IsDisposed&&!Disposing)UpdateNavigationState();}
    }
}
