using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private ProjectDeploymentRoute? _detectedProjectContract;
    private (bool Prepared,string Folder)? _detectedContractKey;
    private bool _sourceContractPending;
    private ContractOperationInput _contractOperation=new();
    private (ContractOperationPlan Plan,string Profile,long Stamp,string Proof)? _contractApproval;
    private Action? _refreshContractActions;
    private EnvironmentCheckKey? _contractEnvironmentAttempt;
    private long _contractEnvironmentAttemptAt;

    private ProjectDeploymentRoute? CurrentProjectContract => _detectedContractKey==NavigationSourceKey()?_detectedProjectContract:null;
    // Keep legacy/generic engine gates intact. A recognized contract is never
    // permission to enter the generic SQL db_owner/IIS mutation pipeline.
    private bool BlocksGenericWorkflow => CurrentProjectContract is not null||(_pageIndex==0&&_sourceContractPending);
    private bool HasStandardContract => CurrentProjectContract is {Blocked:false};
    private bool BlocksStageNavigation => BlocksGenericWorkflow&&!HasStandardContract;
    private bool ContractSourceReady => HasStandardContract&&(_pageIndex!=0||(_navigationSourceReady&&_sourcePresenterFresh?.Invoke()==true));

    private void InvalidateContractApproval()
    {
        _contractApproval=null;
        _refreshContractActions?.Invoke();
    }
    private void ClearProjectContract(bool pending=false)
    {
        InvalidateContractApproval();
        _detectedProjectContract=null;_detectedContractKey=null;_sourceContractPending=pending;
        _contractEnvironmentAttempt=null;
        if(!pending)_contractOperation=new();
    }
    private void AcceptProjectContract(ProjectDeploymentRoute? route,bool prepared,string folder)
    {
        if((prepared,folder.Trim())!=NavigationSourceKey())return;
        _sourceContractPending=false;
        _detectedProjectContract=route;_detectedContractKey=(prepared,folder.Trim());
        if(route is not null)
        {
            _deployment.CancelSourceInventoryPrefetch();CancelBackgroundVerification();CancelEnvironmentScan();
            InvalidateContractApproval();_contractEnvironmentAttempt=null;
            _contractOperation=new(_profile.BuildMode=="Fast IIS Update"?"FastUpdate":"Validate");
        }
    }

    // Reuse standard read-only environment scan. Do not run generic SQL
    // credential verification, generic path readiness or any mutation.
    private void StartContractEnvironmentVerification()
    {
        if(!ContractSourceReady||!IsHandleCreated||IsDisposed||Disposing||_pageActionRunning||
            _operationRunning||_autoDeployRunning||_dependencySyncRunning||FreshEnvironment||
            _environmentScanTask is {IsCompleted:false})return;
        var key=CurrentEnvironmentKey();
        if(_contractEnvironmentAttempt==key&&Environment.TickCount64-_contractEnvironmentAttemptAt<120000)return;
        _contractEnvironmentAttempt=key;_contractEnvironmentAttemptAt=Environment.TickCount64;
        _=ObserveContractEnvironmentAsync();
    }
    private async Task ObserveContractEnvironmentAsync()
    {
        try{await ScanEnvironmentAsync();}
        catch(OperationCanceledException){}
        catch(Exception ex){if(!IsDisposed&&!Disposing)AppendLog("[CONTRACT][ENVIRONMENT] "+SecretRedactor.Redact(ex.Message));}
    }

    private async Task ValidateContractStageAsync(int stage)
    {
        var route=CurrentProjectContract??throw new IOException("Select a detected deployment contract.");
        var snapshot=_profile.SnapshotForHealth();
        var fingerprint=ProfileFingerprint();
        await Task.Run(()=>ProjectDeploymentRouter.ValidateStage(route,snapshot,stage));
        if(CurrentProjectContract!=route||ProfileFingerprint()!=fingerprint)
            throw new IOException("Contract selection changed during validation. Recheck Project Source.");
        if(stage is 2 or 4)await ScanEnvironmentAsync();
    }

    private async Task NextContractStageAsync()
    {
        if(!ContractSourceReady)return;
        await BusyAsync(_next,async()=>
        {
            if(_pageIndex==7){await ExecuteContractOperationAsync(false);return;}
            await ValidateContractStageAsync(_pageIndex);
            ShowPage(AdjacentStage(_pageIndex,1));
        });
    }

    private async Task AutoPlanContractAsync()
    {
        if(!ContractSourceReady)return;
        await BusyAsync(_autoDeploy,async()=>
        {
            // Validate the same standard stages, but never silently choose
            // fresh Install, InitializeSql, or other destructive operation.
            foreach(var stage in StageOrder.Where(StageApplicable))
            {
                if(stage==0){await ValidateContractStageAsync(stage);continue;}
                ShowPage(stage);await ValidateContractStageAsync(stage);
            }
            AppendLog("[CONTRACT][AUTO] Standard stage review ready. Select an operation; Apply always requires explicit approval.");
            if(CurrentProjectContract is {ProjectFile:not null} route&&
                ProjectDeploymentRouter.Operations(route,_profile).Any(x=>x.Name==_contractOperation.Operation&&x.RequiresPackage)&&
                string.IsNullOrWhiteSpace(_profile.ReadyPublishFolder))
            {
                if(!await PrepareContractPackageAsync())return;
            }
            await ExecuteContractOperationAsync(false);
        });
    }

    private async Task<bool> PrepareContractPackageAsync()
    {
        var route=CurrentProjectContract??throw new IOException("Select a detected source contract.");
        if(route.ProjectFile is null)throw new IOException("This selection is already a prepared package.");
        var snapshot=_profile.SnapshotForHealth();
        var request=ProjectDeploymentRouter.CapturePackagePreparation(route,snapshot);
        var message=request.GitVerification
            ? "Build the exact clean Git HEAD of this trusted source in an isolated workspace? No IIS or database deployment is performed."
            : "Build/Publish the selected local source directly, without Git? Output is retained for local testing, not authorized for IIS activation by the existing release ABI.";
        if(MessageBox.Show(this,message,"Confirm source build",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return false;
        InvalidateContractApproval();
        var fingerprint=ProfileFingerprint();
        var progress=new Progress<string>(line=>{if(!IsDisposed&&!Disposing)AppendLog(line);});
        var package=await Task.Run(async()=>
        {
            ProjectDeploymentRouter.RequireCurrent(route,snapshot);
            return await ProjectDeploymentRouter.PreparePackageAsync(route,request,progress);
        });
        if(CurrentProjectContract!=route||ProfileFingerprint()!=fingerprint)
            throw new IOException("Source selection changed; the prepared package was not adopted.");
        if (!request.GitVerification)
        {
            // Never adopt a local-only output as an approved deployment package.
            _profile.ReadyPublishFolder="";
            AppendLog("[CONTRACT] SUCCESS — Local Publish only; no Git, IIS or SQL: "+package);
            MessageBox.Show(this,"Local Publish succeeded.\r\n"+package+"\r\nThe existing Portfolio runtime requires a real commit for deployment. Enable Git Verification explicitly for a verified deployable package.",
                "Local Publish successful",MessageBoxButtons.OK,MessageBoxIcon.Information);
            if(_pageIndex==7)RebuildCurrentPage();
            return false; // stop automatic Check/Plan; no release identity was established
        }
        _profile.ReadyPublishFolder=package;
        AppendLog("[CONTRACT] SUCCESS — Verified package prepared, NOT DEPLOYED: "+package);
        if(_pageIndex==7)RebuildCurrentPage();
        StartV345Cleanup();
        return true;
    }

    private async Task ExecuteContractOperationAsync(bool apply)
    {
        var route=CurrentProjectContract??throw new IOException("Select a detected source or package.");
        var snapshot=_profile.SnapshotForHealth();var input=_contractOperation;
        var fingerprint=ProfileFingerprint();
        var approved=_contractApproval;
        InvalidateContractApproval();
        var current=await Task.Run(()=>ProjectDeploymentRouter.CaptureOperation(route,snapshot,input));
        void RequireSame()
        {
            if(CurrentProjectContract!=route||ProfileFingerprint()!=fingerprint||_contractOperation!=input)
                throw new IOException("Operation inputs changed. Run Check / Plan again.");
        }
        RequireSame();
        string proof="";
        if(apply)
        {
            if(approved is not { } prior||!current.CanApply||prior.Plan.Fingerprint!=current.Fingerprint||
                prior.Profile!=fingerprint||Environment.TickCount64-prior.Stamp>300000)
                throw new IOException("A fresh matching successful plan is required (five-minute limit). Run Check / Plan again.");
            proof=prior.Proof;
            if(!ProjectProfileSaved&&!await SaveSelectedProjectAsync(false))return;
            RequireSavedProjectProfile();RequireSame();
            if(MessageBox.Show(this,"Apply "+current.Operation+"? "+current.Detail+
                "\r\nThe adapter will recheck live target safety before mutation. Failed operations may require explicit recovery; data is not automatically restored.",
                "Confirm deployment operation",MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            RequireSavedProjectProfile();RequireSame();
            var fresh=await Task.Run(()=>ProjectDeploymentRouter.CaptureOperation(route,snapshot,input));
            RequireSame();
            if(fresh.Fingerprint!=current.Fingerprint||Environment.TickCount64-prior.Stamp>300000)
                throw new IOException("Source/package or plan changed during approval. Plan again.");
            current=fresh;
        }
        CancelBackgroundVerification();CancelEnvironmentScan();
        AppendLog("[CONTRACT] "+current.Operation+(apply?" APPLY":" CHECK / PLAN")+" — "+current.Detail);
        var progress=new Progress<string>(line=>{if(!IsDisposed&&!Disposing)AppendLog(line);});
        _v345CleanupCancellation?.Cancel();
        string observed;
        using (await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(_appData.Root, CancellationToken.None))
            observed = await Task.Run(()=>current.Execute(apply,proof,progress));
        RequireSame();
        if(!apply&&current.CanApply)_contractApproval=(current,fingerprint,Environment.TickCount64,observed);
        AppendLog("[CONTRACT] "+current.Operation+(apply?" completed; verify operation output.":" Check / Plan passed; no deployment performed."));
        _refreshContractActions?.Invoke();
        if (apply) StartV345Cleanup();
    }
}
