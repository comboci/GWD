using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private ProjectDeploymentRoute? _detectedProjectContract;
    private (bool Prepared, string Folder)? _detectedContractKey;
    private bool _sourceContractPending;

    private ProjectDeploymentRoute? CurrentProjectContract => _detectedContractKey == NavigationSourceKey() ? _detectedProjectContract : null;
    private bool BlocksGenericWorkflow => CurrentProjectContract is not null || (_pageIndex == 0 && _sourceContractPending);

    private void ClearProjectContract(bool pending = false)
    {
        _detectedProjectContract = null;
        _detectedContractKey = null;
        _sourceContractPending = pending;
    }

    private void AcceptProjectContract(ProjectDeploymentRoute? route, bool prepared, string folder)
    {
        if ((prepared, folder.Trim()) != NavigationSourceKey()) return;
        _sourceContractPending = false;
        _detectedProjectContract = route;
        _detectedContractKey = (prepared, folder.Trim());
        if (route is not null)
        {
            _deployment.CancelSourceInventoryPrefetch();
            CancelBackgroundVerification();
            CancelEnvironmentScan();
        }
    }

    private bool OpenDetectedDeploymentWorkflow()
    {
        var route = CurrentProjectContract;
        if (route is null) return BlocksGenericWorkflow;
        if (route.Blocked)
        {
            MessageBox.Show(this, route.Detail, "Deployment contract blocked", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return true;
        }
        if (!CanNavigateInteractively() || (_pageIndex == 0 && _sourcePresenterFresh?.Invoke() != true)) return true;
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _deployment.CancelSourceInventoryPrefetch();
        _pageActionRunning = true;
        try
        {
            UpdateNavigationState();
            using var dialog = ProjectDeploymentRouter.CreateWorkflow(route, _profile.WorkspaceRoot,
                _profile.DeploymentRepositoryFolder, _profile.DependencyResolutionMode);
            if(dialog is PortfolioDeploymentForm portfolio)
                portfolio.BindProjectProfile(_profile,async ()=>
                {
                    if(!ProjectProfileSaved&&!await SaveSelectedProjectAsync(false))return false;
                    RequireSavedProjectProfile();return true;
                });
            dialog.ShowDialog(this);
        }
        catch (Exception ex) { MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Deployment workflow", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        finally { _pageActionRunning = false; if (!IsDisposed && !Disposing) UpdateNavigationState(); }
        return true;
    }
}
