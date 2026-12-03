using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // One immutable settings snapshot per IIS attempt.
    private bool _advancedHealthCheckForAttempt;
    private bool _automaticRecoveryBackupForAttempt;

    internal static bool ShouldVerifyRuntime(bool configured, bool recovery,
        bool firstInstall, bool specializedContract, bool strictVersion, bool databaseInitialization)
        => configured || recovery;

    public bool RequiresAdvancedRuntimeVerification(DeploymentProfile profile, string publishFolder)
    {
        RequireOwnedIisTarget(profile, requireMutation: true);
        if (_configuredPublishFolder is null || !PathsEqual(_configuredPublishFolder, publishFolder))
            throw new IOException("Runtime policy cannot be selected for an unconfigured release.");
        // A legacy recovery has an existing acceptance contract. Journal-bound direct retries can resolve on disk.
        return _advancedHealthCheckForAttempt || (_iisAttempt!.RequiresFullRedeploy && _minimalTransfer is null);
    }

    public async Task<HealthCheckResult?> CompleteDeploymentRuntimeAsync(DeploymentProfile profile, string target,
        CancellationToken ct = default)
    {
        IisStage("HEALTH", "RUNNING");
        if (!RequiresAdvancedRuntimeVerification(profile, target))
        {
            await CompleteWithoutAdvancedRuntimeAsync(profile, target, ct);
            return null;
        }
        var health = await HealthCheckAsync(profile, ct);
        RecordDeploymentHealth($"{health.Classification}; HTTP={health.HttpStatus}; URL={health.Url}; {health.Detail}");
        if (!health.Ok)
        {
            try { _runner.Report(await CollectStartupDiagnosticsAsync(profile, target, health, CancellationToken.None)); }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Collect runtime failure diagnostics"); }
            throw new IOException(health.Detail);
        }
        await VerifyDatabaseAfterStartupAsync(profile, ct);
        var disk = VerifyActivatedDeployment(profile, target);
        if (!disk.Ok) throw new IOException(disk.Detail);
        var api = await VerifyRunningApiReleaseAsync(profile, target, ct, recoveryProbe: IsFullRedeployRecovery);
        if (!api.Ok) throw new IOException(api.Detail);
        var frontend = await VerifyRunningFrontendReleaseAsync(profile, target, ct, recoveryProbe: IsFullRedeployRecovery);
        if (!frontend.Ok) throw new IOException(frontend.Detail);
        _runner.Report($"[VERIFY] {disk.Detail} {api.Detail} {frontend.Detail}");
        await CompleteInitialIisTargetAsync(profile, ct);
        IisStage("HEALTH", "PASS");
        return health;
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
        if (profile.DatabaseMode == DatabaseContract.Local && profile.DatabaseCreationPolicy == "Application initializes" &&
            !File.Exists(DatabaseContract.RequireLocalFile(profile)))
            _runner.Report("[DATABASE] Application-initialized database creation NOT_VERIFIED; the application has not created its file.");
        else await VerifyDatabaseAfterStartupAsync(profile, ct);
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
