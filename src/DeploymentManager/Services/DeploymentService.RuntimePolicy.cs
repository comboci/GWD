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
        // A verified, journal-bound minimal retry can complete on disk without
        // asserting HTTP health. Other unresolved recovery contracts still need
        // their original acceptance evidence. An app-initialized database may
        // require a first request before its file can be verified.
        var legacyRecovery = _iisAttempt!.RequiresFullRedeploy && _minimalTransfer is null;
        var databaseInitialization = profile.DatabaseMode == DatabaseContract.Local &&
            profile.DatabaseCreationPolicy == "Application initializes" &&
            !File.Exists(DatabaseContract.RequireLocalFile(profile));
        if (!_advancedHealthCheckForAttempt && (legacyRecovery || databaseInitialization))
            _runner.Report("[RUNTIME] Required legacy recovery or database-initialization acceptance remains enabled.");
        return _advancedHealthCheckForAttempt || legacyRecovery || databaseInitialization;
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
        // Versioned layouts activate a verified child, not the hosting
        // container. Check actual ownership of that child without changing the
        // attempt's root identity or the saved profile.
        if (!DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(profile.HostingRoot),
                DeploymentPathSafety.Normalize(publishFolder)))
            throw new IOException("Runtime completion target escapes the owned hosting root.");
        var selectedRoot = profile.SnapshotForHealth();
        selectedRoot.HostingRoot = publishFolder;
        await RequireExclusivePhysicalTargetAsync(selectedRoot, ct);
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
        await CompleteInitialIisTargetAsync(profile, ct);
        if (_iisAttempt!.RequiresFullRedeploy)
        {
            if (_minimalTransfer is not { } transfer || transfer.AttemptId != _iisAttempt.Id ||
                !_iisAttempt.InheritsRecoveryOwner(transfer.RecoveryOwner))
                throw new IOException("No-HTTP recovery requires a verified current minimal transfer and inherited recovery owner.");
            _iisAttempt.AuthorizeUnverifiedMinimalRecoveryCompletion();
        }
        else _iisAttempt.AuthorizeUnverifiedRuntimeCompletion();
        IisStage("HEALTH", "NOT_VERIFIED");
        RecordDeploymentHealth("NOT_VERIFIED; activated disk release and selected IIS Started states checked; application HTTP/live release probes were not run.");
    }
}
