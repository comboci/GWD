using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // One immutable settings snapshot per IIS attempt.
    private bool _advancedHealthCheckForAttempt = true;
    private bool _automaticRecoveryBackupForAttempt;

    internal static bool ShouldVerifyRuntime(bool configured, bool recovery,
        bool firstInstall, bool specializedContract, bool strictVersion, bool databaseInitialization)
        => configured || recovery || firstInstall || specializedContract || strictVersion || databaseInitialization;

    public bool RequiresAdvancedRuntimeVerification(DeploymentProfile profile, string publishFolder)
    {
        RequireOwnedIisTarget(profile, requireMutation: true);
        if (_configuredPublishFolder is null || !PathsEqual(_configuredPublishFolder, publishFolder))
            throw new IOException("Runtime policy cannot be selected for an unconfigured release.");
        var specialized = _browserActivation is not null || _classicActivation is not null ||
            File.Exists(Path.Combine(publishFolder, BrowserReleaseManifest)) ||
            File.Exists(Path.Combine(publishFolder, ClassicReleaseManifest)) ||
            profile.BuildMode == "Prepared IIS Publish" || profile.DeploymentLayout != "Single Folder";
        var strict = IsStrictUiVersionMode(profile) ||
            string.Equals(profile.ApiVersionContractMode, "Strict", StringComparison.OrdinalIgnoreCase);
        var databaseInitialization = profile.DatabaseMode == DatabaseContract.Local &&
            profile.DatabaseCreationPolicy == "Application initializes" &&
            !File.Exists(DatabaseContract.RequireLocalFile(profile));
        var required = ShouldVerifyRuntime(_advancedHealthCheckForAttempt, _iisAttempt!.RequiresFullRedeploy,
            _initialProvisionPending is not null, specialized, strict, databaseInitialization);
        if (required && !_advancedHealthCheckForAttempt)
            _runner.Report("[RUNTIME] Advanced Health Check is OFF; required recovery, first-install, strict, database-init or specialized release acceptance still applies.");
        return required;
    }

    // Shared ordinary deployment completion. No application HTTP request,
    // live API/frontend probe or startup wait is performed here.
    public async Task CompleteWithoutAdvancedRuntimeAsync(DeploymentProfile profile, string publishFolder,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (RequiresAdvancedRuntimeVerification(profile, publishFolder))
            throw new IOException("Current deployment contract requires actual runtime verification.");
        await RequireObservedSiteIdentityAsync(profile, ct);
        await Iis().RequireExclusivePoolAsync(profile.SiteName, profile.AppPoolName, ct);
        await RequireExclusivePhysicalTargetAsync(profile, ct);
        await RequireSelectedHttpBindingAsync(profile, ct);
        if (await Iis().ValidateAsync(profile.SiteName, profile.AppPoolName, ct) != ("Started", "Started"))
            throw new IOException("IIS site and application pool did not both reach Started.");
        var path = await GetSitePhysicalPathAsync(profile, ct);
        if (string.IsNullOrWhiteSpace(path) || !PathsEqual(path, publishFolder))
            throw new IOException("IIS physical path does not match the activated release.");
        var disk = VerifyActivatedDeployment(profile, publishFolder);
        if (!disk.Ok) throw new IOException(disk.Detail);
        _runner.Report("[VERIFY] " + disk.Detail);
        // Structural/existence checks, not a claim about application DB access.
        await VerifyDatabaseAfterStartupAsync(profile, ct);
        ct.ThrowIfCancellationRequested();
        RequireOwnedIisTarget(profile, requireMutation: true);
        await RequireObservedSiteIdentityAsync(profile, ct);
        _iisAttempt!.AuthorizeUnverifiedRuntimeCompletion();
        IisStage("HEALTH", "NOT_VERIFIED");
        RecordDeploymentHealth("NOT_VERIFIED; activated disk release and selected IIS Started states checked; application HTTP/live release probes were not run.");
    }
}
