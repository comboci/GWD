using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using GenericWeb.DeploymentManager.UI.Pages;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private bool _standalonePublishOpen;

    private void OpenPublishOnly()
    {
        if (!CanNavigateInteractively() || IndependentUtilityOpen || !RequireRegularBuildWindow()) return;
        var defaults = _profile.SnapshotForHealth();
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _deployment.CancelSourceInventoryPrefetch();
        _v345CleanupCancellation?.Cancel();
        _operationRunning = _standalonePublishOpen = true;
        try
        {
            // Suppress deployment probes in the owner monitor without changing
            // the active profile or the defaults passed to Publish Only.
            var healthInput = defaults.SnapshotForHealth();
            healthInput.BuildMode = "Publish Only";
            _healthMonitor.SubmitProfile(healthInput, sqlAdvisoryOnly: false);
            UpdateNavigationState();
            using var dialog = new PublishOnlyForm(defaults, _deployment.PublishOnlyAsync);
            dialog.ShowDialog(this);
        }
        finally
        {
            _operationRunning = _standalonePublishOpen = false;
            if (!IsDisposed && !Disposing) UpdateNavigationState();
        }
    }
}
