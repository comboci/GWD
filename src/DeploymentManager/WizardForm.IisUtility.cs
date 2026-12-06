using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    // A saved selection is configuration, not proof of a currently live target.
    // Loading a profile never grants permission to create or adopt another site.
    private bool RequiresExistingIisTarget => !IsRemoteTarget &&
        (_profile.IisSiteSelection == "Existing" ||
         (_loadedProjectProfile && _profile.IisSiteSelection == "By name"));

    private bool ReuseSavedIisTarget => _selectedProjectPath is not null &&
        RequiresExistingIisTarget &&
        _profile.BuildMode != "Fast Local Test" &&
        _profile.DeploymentLayout == "Single Folder" &&
        !string.IsNullOrWhiteSpace(_profile.SiteName) &&
        !string.IsNullOrWhiteSpace(_profile.AppPoolName) &&
        Path.IsPathFullyQualified(_profile.HostingRoot) &&
        (_profile.BuildMode != "Full IIS Deploy" || (!_profile.UseDefaultIisWebsite && !IisHostingPathPolicy.IsSharedContainer(_profile.HostingRoot))) &&
        _profile.HttpPort is >= 1 and <= 65535 &&
        (!_profile.UseDefaultIisWebsite || (_profile.HttpPort == 80 &&
            string.IsNullOrWhiteSpace(_profile.HostHeader) &&
            string.Equals(Path.TrimEndingDirectorySeparator(_profile.HostingRoot), @"C:\inetpub\wwwroot", StringComparison.OrdinalIgnoreCase)));

    private string WorkflowPositionCaption => IisUtilityOpen ? "IIS Utility — independent of deployment workflow" :
        PrerequisiteUtilityOpen ? "Prerequisite Utility — independent of deployment workflow" :
        $"Step {VisibleStageNumber(_pageIndex)} of {VisibleStageCount}";

    private void OpenIisUtility()
    {
        if (!CanNavigateInteractively() || IndependentUtilityOpen) return;
        if (IsRemoteTarget)
        {
            MessageBox.Show(this, "IIS Utility manages this computer only. Remote IIS management is not supported.",
                "IIS Utility", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        CancelBackgroundVerification();
        _iisUtilityReturnPage = _pageIndex;
        // Reuse the established page and its scoped, confirmed management
        // operations. This is not a mandatory or numbered setup step.
        NavigateToPage(3, forceRebuild: true);
    }

    private void ReturnFromIisUtility()
    {
        if (!CanNavigateInteractively() || !IisUtilityOpen) return;
        var previous = _iisUtilityReturnPage ?? 0;
        _iisUtilityReturnPage = null;
        // Profile edits remain unsaved until the ordinary Save Profile action.
        // Never start Compile or Deploy on leaving the utility.
        if (!StageApplicable(previous)) previous = 0;
        NavigateToPage(previous, forceRebuild: previous == 3);
    }
}
