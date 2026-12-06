using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using GenericWeb.DeploymentManager.UI.Pages;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private void OpenPublishOnly()
    {
        if (!CanNavigateInteractively() || IndependentUtilityOpen) return;
        var defaults = _profile.SnapshotForHealth();
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _deployment.CancelSourceInventoryPrefetch();
        _v345CleanupCancellation?.Cancel();
        _operationRunning = true;
        try
        {
            UpdateNavigationState();
            using var dialog = new PublishOnlyForm(defaults, _deployment.PublishStandardDotNetAsync);
            dialog.ShowDialog(this);
        }
        finally
        {
            _operationRunning = false;
            if (!IsDisposed && !Disposing) UpdateNavigationState();
        }
    }
}
