using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    // One ordinary stage renderer for any registered contract adapter. Fields
    // are profile-bound; operation-specific state is transient and invalidates
    // the approved plan. There is no second wizard or deployment Form.
    private void BuildContractStage(int stage)
    {
        var route=CurrentProjectContract??throw new InvalidOperationException("No detected project contract.");
        _pageTitle.Text=_steps[stage];_pageDescription.Text=ProjectDeploymentRouter.DescribeStage(route,stage);
        var scroll=new Panel{Dock=DockStyle.Fill,AutoScroll=true};
        var table=new TableLayoutPanel{Dock=DockStyle.Top,AutoSize=true,ColumnCount=3,Padding=new Padding(8)};
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute,205));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var owner=_profile;
        bool Fresh()=>!table.IsDisposed&&ReferenceEquals(owner,_profile)&&CurrentProjectContract==route;
        void Row(string caption,Control value,Control? action=null)
        {
            var n=table.RowCount++;table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(new Label{Text=caption,AutoSize=true,MaximumSize=new Size(200,0),Anchor=AnchorStyles.Left},0,n);
            table.Controls.Add(value,1,n);if(action is not null)table.Controls.Add(action,2,n);
        }
        void Changed()
        {
            InvalidateContractApproval();
            if(stage!=7)InvalidateEnvironmentEvidence();
            UpdateNavigationState();
        }
        foreach(var field in ProjectDeploymentRouter.DescribeFields(route,owner,stage))
        {
            if(field.Choices is {Length:>0} choices&&field.Write is not null)
            {
                var combo=new ComboBox{Dock=DockStyle.Fill,DropDownStyle=ComboBoxStyle.DropDownList};
                combo.Items.AddRange(choices.Cast<object>().ToArray());
                combo.SelectedItem=field.Value;
                combo.SelectionChangeCommitted+=(_,_)=>{
                    if(!Fresh()||!CanNavigateInteractively()||combo.SelectedItem is not string value)return;
                    field.Write(value);Changed();
                    if(field.Rebuild)RebuildCurrentPage();
                };
                Row(field.Label,combo);continue;
            }
            var box=new TextBox{Dock=DockStyle.Fill,Text=field.Value,ReadOnly=field.Write is null};
            if(field.Write is not null)box.TextChanged+=(_,_)=>{
                if(!Fresh()||!CanNavigateInteractively())return;
                field.Write(box.Text.Trim());Changed();
                if(stage==5)RefreshContractDatabaseSummary();
            };
            Button? browse=null;
            if(field.Folder&&field.Write is not null)
            {
                browse=new Button{Text="Browse",AutoSize=true};
                browse.Click+=(_,_)=>{
                    if(!Fresh()||!CanNavigateInteractively())return;
                    using var picker=new FolderBrowserDialog{Description=field.Label,ShowNewFolderButton=false};
                    if(picker.ShowDialog(this)==DialogResult.OK)box.Text=picker.SelectedPath;
                };
            }
            if(stage==5&&field.Label=="SQLite database file")_contractDatabasePathBox=box;
            Row(field.Label,box,browse);
        }
        if(stage==7)
        {
            var choices=ProjectDeploymentRouter.Operations(route,owner);
            var operation=new ComboBox{Dock=DockStyle.Fill,DropDownStyle=ComboBoxStyle.DropDownList};
            operation.Items.AddRange(choices.Select(x=>(object)x.Name).ToArray());
            operation.SelectedItem=choices.Any(x=>x.Name==_contractOperation.Operation)?_contractOperation.Operation:"Validate";
            if(operation.SelectedItem is string initial)_contractOperation=_contractOperation with{Operation=initial};
            Row("Operation",operation);
            var help=new Label{AutoSize=true,MaximumSize=new Size(700,0)};
            Row("Operation details",help);
            void Input(string caption,string value,Action<string> edit,bool folder=false)
            {
                var box=new TextBox{Dock=DockStyle.Fill,Text=value};
                box.TextChanged+=(_,_)=>{if(Fresh()&&CanNavigateInteractively()){edit(box.Text.Trim());Changed();}};
                Button? browse=null;
                if(folder)
                {
                    browse=new Button{Text="Browse",AutoSize=true};
                    browse.Click+=(_,_)=>{using var picker=new FolderBrowserDialog{Description=caption,ShowNewFolderButton=false};if(Fresh()&&CanNavigateInteractively()&&picker.ShowDialog(this)==DialogResult.OK)box.Text=picker.SelectedPath;};
                }
                Row(caption,box,browse);
            }
            Input("Rollback release ID",_contractOperation.ReleaseId,v=>_contractOperation=_contractOperation with{ReleaseId=v});
            Input("Restore backup folder",_contractOperation.BackupFolder,v=>_contractOperation=_contractOperation with{BackupFolder=v},true);
            Input("New isolated restore root",_contractOperation.RestoreRoot,v=>_contractOperation=_contractOperation with{RestoreRoot=v},true);
            var plan=new Button{Text="Check / Plan",AutoSize=true};
            var apply=new Button{Text="Apply approved plan",AutoSize=true,Enabled=false};
            var prepare=new Button{Text="Prepare verified package",AutoSize=true,Enabled=route.ProjectFile is not null};
            var actions=new FlowLayoutPanel{AutoSize=true,WrapContents=true,Dock=DockStyle.Fill};
            actions.Controls.AddRange([prepare,plan,apply]);Row("Actions",actions);
            var status=new Label{AutoSize=true,MaximumSize=new Size(700,0)};Row("Plan status",status);
            Action refresh=()=>{
                if(!Fresh())return;
                var selected=choices.SingleOrDefault(x=>x.Name==_contractOperation.Operation);
                help.Text=selected?.Detail+(selected is {CanApply:false}&&selected.Name is not ("Validate" or "Health")?
                    " Fast Local Test does not permit Apply; choose Full IIS Deploy or Fast IIS Update on Project Source.":"");
                apply.Enabled=selected?.CanApply==true&&_contractApproval is { } approved&&
                    approved.Profile==ProfileFingerprint()&&approved.Plan.Operation==_contractOperation.Operation&&
                    Environment.TickCount64-approved.Stamp<=300000;
                status.Text=apply.Enabled?"Successful matching plan; Apply requires explicit confirmation.":"Run Check / Plan with current settings.";
            };
            _refreshContractActions=refresh;
            table.Disposed+=(_,_)=>{if(_refreshContractActions==refresh)_refreshContractActions=null;};
            operation.SelectionChangeCommitted+=(_,_)=>{
                if(!Fresh()||!CanNavigateInteractively()||operation.SelectedItem is not string value)return;
                _contractOperation=_contractOperation with{Operation=value};Changed();refresh();
            };
            plan.Click+=async(_,_)=>await BusyAsync(plan,()=>ExecuteContractOperationAsync(false));
            apply.Click+=async(_,_)=>await BusyAsync(apply,()=>ExecuteContractOperationAsync(true));
            prepare.Click+=async(_,_)=>await BusyAsync(prepare,async()=>{await PrepareContractPackageAsync();});
            refresh();
            // The same persistent wizard log, not a second output window.
            var split=new SplitContainer{Dock=DockStyle.Fill,Orientation=Orientation.Horizontal};
            scroll.Controls.Add(table);split.Panel1.Controls.Add(scroll);split.Panel2.Controls.Add(_log);
            _content.Controls.Add(split);
        }
        else
        {
            scroll.Controls.Add(table);_content.Controls.Add(scroll);
        }
    }

    private TextBox? _contractDatabasePathBox;
    private void RefreshContractDatabaseSummary()
    {
        if(_contractDatabasePathBox is {IsDisposed:false,Disposing:false} box)
            box.Text=_profile.DatabaseProvider=="SQLite"?_profile.DatabaseFilePath:"Not applicable";
    }
}
