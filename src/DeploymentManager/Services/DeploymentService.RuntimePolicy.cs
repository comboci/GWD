using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // One immutable settings snapshot per IIS attempt.
    private bool _advancedHealthCheckForAttempt;
    private bool _automaticRecoveryBackupForAttempt;
    public string RuntimeVerificationSummary { get; private set; } = "NOT_VERIFIED";

    private void RecordRuntimeCompletionEvidence(string http, string api, string frontend)
    {
        var disk = LastPerformanceSnapshot?.ArtifactEvidence?.DiskVerification ?? "UNAVAILABLE";
        RuntimeVerificationSummary = $"HTTP={http}; API={api}; FRONTEND={frontend}; ASSEMBLY_DISK={disk}; LIVE_ASSEMBLY_REVISION=NOT_ASSERTED";
        if (LastPerformanceSnapshot is { } trace) trace.RuntimeVerificationDetail = RuntimeVerificationSummary;
        _runner.Report("[RUNTIME][COMPLETION] " + RuntimeVerificationSummary);
    }

    // Fixed policy/receipt vocabulary; no path or secret is written here.
    // A recorded receipt is not a guarantee of continued existence/restorability.
    internal static string FormatBackupCompletionEvidence(bool appRequested, bool appReceipt,
        bool recoveryRequested, bool recoveryReceipt, bool previousRequested, bool previousRecorded,
        bool displacedRecorded, bool rollbackEnabled, bool rollbackMaterial)
    {
        static string Status(bool requested, bool recorded) => recorded ? "RECORDED" :
            requested ? "REQUESTED_NOT_RECORDED" : "OFF";
        return $"APPLICATION_BACKUP_RECEIPT={Status(appRequested, appReceipt)}; RECOVERY_POINT_RECEIPT={Status(recoveryRequested, recoveryReceipt)}; " +
            $"PREVIOUS_PAYLOAD={Status(previousRequested, previousRecorded)}; DISPLACED_TREE={(displacedRecorded ? "RECORDED" : "NOT_RECORDED")}; " +
            $"ROLLBACK_POLICY={(rollbackEnabled ? "ON" : "OFF")}; ROLLBACK_MATERIAL={(rollbackMaterial ? "RECORDED" : "NOT_RECORDED")}; RESTORE_DRILL=NOT_PERFORMED";
    }

    internal static bool ShouldVerifyRuntime(bool configured, bool recovery,
        bool firstInstall, bool specializedContract, bool strictVersion, bool databaseInitialization)
        => configured || recovery;

    public bool RequiresAdvancedRuntimeVerification(DeploymentProfile profile, string publishFolder)
    {
        RequireOwnedIisTarget(profile, requireMutation: true);
        if (_configuredPublishFolder is null || !PathsEqual(_configuredPublishFolder, publishFolder))
            throw new IOException("Runtime policy cannot be selected for an unconfigured release.");
        // A legacy recovery has an existing acceptance contract. Journal-bound direct retries can resolve on disk.
        return _advancedHealthCheckForAttempt || _initialStartupHealthRequired || _sqliteStartupAuthorizationIssued ||
            (_iisAttempt!.RequiresFullRedeploy && _minimalTransfer is null);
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
            string? diagnostics = null;
            try
            {
                diagnostics = await CollectStartupDiagnosticsAsync(profile, target, health, CancellationToken.None);
                _runner.Report(diagnostics);
            }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Collect runtime failure diagnostics"); }
            throw new IOException(StartupFailureSummary(health, target, diagnostics));
        }
        await VerifyDatabaseAfterStartupAsync(profile, ct);
        var disk = VerifyActivatedDeployment(profile, target);
        if (!disk.Ok) throw new IOException(disk.Detail);
        VerifyHostedAssemblyEvidence(target);
        var api = await VerifyRunningApiReleaseEvidenceAsync(profile, target, ct, recoveryProbe: IsFullRedeployRecovery);
        if (!api.Ok) throw new IOException(api.Detail);
        var frontend = await VerifyRunningFrontendReleaseEvidenceAsync(profile, target, ct, recoveryProbe: IsFullRedeployRecovery);
        if (!frontend.Ok) throw new IOException(frontend.Detail);
        _runner.Report($"[VERIFY] {disk.Detail} {api.Detail} {frontend.Detail}");
        await CompleteInitialIisTargetAsync(profile, ct);
        IisStage("HEALTH", "PASS");
        RecordRuntimeCompletionEvidence(health.HttpStatus is int status ? "PASS_" + status.ToString(System.Globalization.CultureInfo.InvariantCulture) : "PASS_STATUS_UNRECORDED",
            api.Evidence, frontend.Evidence);
        return health;
    }

    // Only a matching IIS event for this physical application may contribute
    // an exception type. Never copy raw HTTP HTML, arbitrary message text, or
    // other sites' exceptions into the operator dialog.
    internal static string StartupFailureSummary(HealthCheckResult health, string target, string? diagnostics)
    {
        if (health.Classification != "ASP.NET_CORE_STARTUP_FAILURE_500_30" || string.IsNullOrWhiteSpace(diagnostics))
            return health.Detail;
        var section = diagnostics.IndexOf("--- Windows Application Event Log", StringComparison.Ordinal);
        if (section < 0) return health.Detail;
        var events = System.Text.RegularExpressions.Regex.Split(diagnostics[section..], @"(?m)^TimeCreated\s*:");
        var targetPrefix = "physical root '" + Path.TrimEndingDirectorySeparator(target) + "\\'";
        foreach (var entry in events.Skip(1))
        {
            if (!entry.Contains("IIS AspNetCore Module", StringComparison.OrdinalIgnoreCase) ||
                !entry.Contains(targetPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var match = System.Text.RegularExpressions.Regex.Match(entry,
                @"Unhandled exception\.\s+((?:[A-Za-z_][A-Za-z0-9_]*\.)+[A-Za-z_][A-Za-z0-9_]*Exception)\s*:",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (!match.Success) continue;
            var frame = System.Text.RegularExpressions.Regex.Match(entry,
                @"(?m)^\s*at\s+([A-Za-z_][A-Za-z0-9_.+]*\.Configure)\(",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            var reason = entry.Contains("DATA_PROTECTION_ACL_READ_DENIED", StringComparison.Ordinal) ||
                (match.Groups[1].Value == "System.UnauthorizedAccessException" &&
                 entry.Contains("ProductionDataProtection.Configure", StringComparison.Ordinal) &&
                 entry.Contains("GetAccessControl", StringComparison.Ordinal))
                ? " — private Data Protection keyring ACL access denied." : "";
            return health.Detail + "\r\nApplication exception: " + match.Groups[1].Value + reason +
                (frame.Success ? "\r\nStartup frame: " + frame.Groups[1].Value : "");
        }
        return health.Detail;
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
        VerifyHostedAssemblyEvidence(publishFolder);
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
        RecordRuntimeCompletionEvidence("NOT_VERIFIED", "NOT_VERIFIED", "NOT_VERIFIED");
        RecordDeploymentHealth("NOT_VERIFIED; activated disk release and selected IIS Started states checked; application HTTP/live release probes were not run.");
    }
}
