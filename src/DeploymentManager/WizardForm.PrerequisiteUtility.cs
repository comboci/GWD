namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    // First-time provisioning still presents its setup steps. A saved local
    // .NET target does not need a fresh SDK/Node/installer inventory to publish.
    private bool SkipRoutinePrerequisites => UsesModernDotNet && ReuseSavedIisTarget;
    private int? _prerequisiteUtilityReturnPage;
    private bool PrerequisiteUtilityOpen => _prerequisiteUtilityReturnPage.HasValue && _pageIndex == 4;
    private bool IndependentUtilityOpen => IisUtilityOpen || PrerequisiteUtilityOpen;

    private void OpenPrerequisiteUtility()
    {
        if (!CanNavigateInteractively() || IndependentUtilityOpen) return;
        if (IsRemoteTarget)
        {
            MessageBox.Show(this, "Prerequisite Utility checks and installs on this computer only.",
                "Prerequisite Utility", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        CancelBackgroundVerification();
        CancelEnvironmentScan();
        _scanCompleted = false;
        _runtimesAutoVerified = false;
        _prerequisiteUtilityReturnPage = _pageIndex;
        NavigateToPage(4, forceRebuild: true);
    }

    private void ReturnFromPrerequisiteUtility()
    {
        if (!CanNavigateInteractively() || !PrerequisiteUtilityOpen) return;
        var previous = _prerequisiteUtilityReturnPage ?? 0;
        _prerequisiteUtilityReturnPage = null;
        if (!StageApplicable(previous)) previous = 0;
        NavigateToPage(previous, forceRebuild: previous == 4);
    }

    private async Task RefreshPrerequisiteUtilityAsync(bool force)
    {
        if (force) _environment.InvalidateToolchainReadiness();
        if (!UsesModernDotNet)
        {
            InvalidateEnvironmentEvidence();
            await ScanEnvironmentAsync();
            return;
        }
        // Display actual installed tools even in Compile Only mode. No SQL,
        // site/binding inventory, restore, build or automatic installation.
        var owner = _profile;
        var major = owner.TargetFrameworkMajor;
        var hosting = _environment.CheckHostingBundleAsync(major);
        var sdk = _environment.CheckDotNetSdkAsync(major);
        var node = _environment.CheckNodeAsync(required: true);
        await Task.WhenAll(hosting, sdk, node);
        if (IsDisposed || Disposing || !PrerequisiteUtilityOpen || !ReferenceEquals(owner, _profile)
            || major != owner.TargetFrameworkMajor) return;
        _hostingState = await hosting;
        _sdkState = await sdk;
        _nodeState = await node;
        AppendLog("[PREREQUISITES] Local tool status checked; advisory only. Build/restore remains the project's responsibility.");
    }
}
