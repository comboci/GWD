using GenericWeb.DeploymentManager.Models;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private readonly CommandRunner _runner;
    private readonly SqlServerService _sql;
    private readonly AppDataService _appData;
    private readonly SourceInventoryPrefetch _sourceInventoryPrefetch = new();

    internal void StartSourceInventoryPrefetch(string source, string api) => _sourceInventoryPrefetch.Start(source, api);
    internal void CancelSourceInventoryPrefetch() => _sourceInventoryPrefetch.Cancel();
    private SmartDeployState? _lastPreparedState;
    private string? _activeRollbackFolder;
    private string? _activeRollbackManifestSha;
    private string? _activeDisplacedFolder;
    private string? _activeDisplacedTarget;
    private string? _v345CreatedStage;
    private string? _v345DisposableStage;
    private List<PostSuccessArtifactCleanup.Entry>? _v345StageEntries;
    public DeploymentService(CommandRunner runner, SqlServerService sql, AppDataService appData) { _runner = runner; _sql = sql; _appData = appData; }

    private IisDeploymentAttempt? _iisAttempt;
    public bool IsFullRedeployRecovery => _iisAttempt is { IsDisposed: false, RequiresFullRedeploy: true };
    public string? CurrentVerifiedBackup => _activeRollbackFolder;

    // Safe after a preflight, build or activation-plan rejection: the journal,
    // not the caller's current phase, proves whether the hosted target changed.
    public bool TryFinalizeRejectedIisPreflight()
    {
        try
        {
            if (_filesChanged || _iisAttempt?.TryCloseRejectedPreflight() != true) return false;
            // A proven read-only rejection bypasses failure cleanup in both UI and CLI.
            // Release the operation-owned source handles before temporary staging cleanup.
            ReleaseMinimalStagingSnapshot();
            _runner.Report("[RECOVERY] No IIS or hosted-file mutation occurred in this attempt. No rollback required.");
            return true;
        }
        catch (Exception ex)
        {
            _runner.Report("[RECOVERY] No-mutation journal could not be finalized; review remains required: " + SecretRedactor.Redact(ex.Message));
            return false;
        }
    }
    private bool _filesChanged;
    private (string Site, string Pool)? _initialIisStates;
    private long? _initialIisSiteId;
    private string? _configuredPublishFolder;
    public IDisposable BeginIisAttempt(DeploymentProfile profile, string? attemptId = null, bool allowFullRedeployRecovery = false, bool disableAutomaticRollback = false)
    {
        if (_iisAttempt is { IsDisposed: false }) throw new IOException("Another IIS deployment attempt is active in this engine.");
        ReleaseMinimalStagingSnapshot();
        if (!string.Equals(profile.TargetMode, "Local Server", StringComparison.OrdinalIgnoreCase)
            || !new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost))
            throw new IOException("LOCAL_TARGET_SAFETY_BLOCK: a remote or unknown target profile cannot be executed by the local IIS engine.");
        var attemptSettings = ReadProtection();
        attemptSettings.ApplyOperationPolicy(profile);
        RequireFullIisHostingPath(profile);
        ValidateDeploymentPaths(profile);
        if (disableAutomaticRollback) attemptSettings.AutomaticRollback = false;
        _attemptProtection = attemptSettings;
        if (attemptSettings.IsReadOnlyFallback)
            throw new IOException("Deployment protection settings are unreadable. Review or recover settings before changing IIS.");
        _advancedHealthCheckForAttempt = attemptSettings.AdvancedHealthCheck;
        _automaticRecoveryBackupForAttempt = attemptSettings.AutomaticRecoveryBackup;
        _activeRollbackFolder = null;
        _deploymentArtifacts = null;
        _minimalTransfer = null;
        _minimalStaging = null;
        _activeRollbackManifestSha = null;
        _directSourcePublishProof = null;
        _operationManifestDigest = null;
        _lastPreparedState = null;
        _applicationPublishProof = null;
        _previousApplicationPublishProof = null;
        _applicationPublishStage = null;
        _activeDisplacedFolder = null;
        _activeDisplacedTarget = null;
        _filesChanged = false;
        _recoveryReleaseVerified = false;
        _keyringExplicitProfile = false;
        _effectiveKeyringPath = null;
        _effectiveKeyringRequiresUserProfile = false;
        _effectiveSecurityKeyring = false;
        _effectiveWindowsDefaultKeyring = null;
        _initialIisStates = null;
        _initialIisSiteId = null;
        _configuredPublishFolder = null;
        _browserActivation = null;
        _browserLiveVerified = false;
        _classicActivation=null;_classicLiveVerified=false;
        ResetInitialIisProvision();
        ResetRecoveryPoint();
        RuntimeVerificationSummary = "NOT_VERIFIED";
        _iisAttempt = new IisDeploymentAttempt(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GenericWeb.DeploymentManager", "TargetLocks"),
            Path.Combine(_appData.Root, "IisAttempts"),
            new[] { "site:" + profile.SiteName, "pool:" + profile.AppPoolName, "path:" + Path.GetFullPath(profile.HostingRoot).TrimEnd('\\', '/') },
            attemptId ?? Guid.NewGuid().ToString("N"), _runner.Report,
            DeploymentPathSafety.Normalize(profile.HostingRoot), allowFullRedeployRecovery: allowFullRedeployRecovery);
        try
        {
            var incompleteMarker = allowFullRedeployRecovery ? ReadIncompletePayloadMarker(profile.HostingRoot) : null;
            if (allowFullRedeployRecovery && (incompleteMarker is not null || _iisAttempt.RequiresFullRedeploy))
            {
                if (!string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase) || !Directory.Exists(profile.HostingRoot))
                    throw new IOException("Automatic full recovery requires an existing, exclusively owned Single Folder target; ambiguous or missing payload retained.");
                var minimalRecovery = CanResumeMinimalTransfer(profile);
                if (!minimalRecovery && incompleteMarker is not null && Guid.TryParseExact(incompleteMarker, "N", out _))
                    throw new IOException("Interrupted direct-transfer marker has no matching owned pending transfer and recovery journal. Manual recovery review required; no hosted files were changed.");
                _emptyInitialRecovery = !minimalRecovery && CanRecoverEmptyInitialTarget(profile, incompleteMarker);
                if (!minimalRecovery && !_emptyInitialRecovery)
                    _failedInitialStartupRecovery = IdentifyFailedInitialStartupRecovery(profile, incompleteMarker);
                _initialStartupHealthRequired = _failedInitialStartupRecovery is not null ||
                    minimalRecovery && _iisAttempt.HasOwnedPreTransferInitialRecovery(InitialRecoveryIntent(profile));
                if (!minimalRecovery && !_emptyInitialRecovery && _failedInitialStartupRecovery is null &&
                    (!profile.CreateBackupBeforeDeployment || !KeepPreviousDeploymentEnabled))
                    throw new IOException("RECOVERY_BACKUP_REQUIRED: explicitly enable Backup Previous Build and Keep Previous Deployment before retrying recovery; IIS was not changed.");
                _iisAttempt.RequireFullRedeploy();
                // Prepared publish already performs a complete replacement; it
                // may not have a source project from which to rebuild.
                if (profile.BuildMode != "Prepared IIS Publish") profile.BuildMode = "Full IIS Deploy";
                _runner.Report(minimalRecovery
                    ? "[RECOVERY] Owned interrupted direct transfer detected. Fresh publish will replace only its recorded application files; no backup policy change is required."
                    : _emptyInitialRecovery
                        ? "[RECOVERY] Prior initial creation journal and empty destination qualified; fresh IIS identity verification required. Backup policy unchanged."
                        : _failedInitialStartupRecovery is not null
                            ? "[RECOVERY] Prior verified initial transfer failed startup. A fresh scoped publish/overlay requires explicit approval; backup settings unchanged."
                            : "[RECOVERY] Previous incomplete deployment detected. Full replacement selected; verified backup and rollback retention mandatory.");
            }
        }
        catch { _iisAttempt.Dispose(); _iisAttempt = null; throw; }
        ReportIis($"[IIS] GWD={ProductInfo.Version}; attempt={_iisAttempt.Id}; site={profile.SiteName}; pool={profile.AppPoolName}; path={profile.HostingRoot}; initial state is an observation, not proof deployment caused a later failure.");
        return new DeploymentAttemptLease(this, _iisAttempt);
    }
    public async Task ReviewResolvedDeploymentAsync(DeploymentProfile profile, string owner, CancellationToken ct = default)
    {
        if (!string.Equals(profile.TargetMode, "Local Server", StringComparison.OrdinalIgnoreCase)
            || !new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost)
            || !string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Recovery review requires a local Single Folder target.");
        ValidateDeploymentPaths(profile);
        var target = DeploymentPathSafety.Normalize(profile.HostingRoot);
        var journalRoot = Path.Combine(_appData.Root, "IisAttempts");
        using var lease = new IisDeploymentAttempt(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GenericWeb.DeploymentManager", "TargetLocks"),
            journalRoot, new[] { "site:" + profile.SiteName, "pool:" + profile.AppPoolName, "path:" + Path.GetFullPath(profile.HostingRoot).TrimEnd('\\', '/') },
            Guid.NewGuid().ToString("N"), _runner.Report, target, owner);
        // The fresh exclusive root observation proves state and pool assignment
        // together; no second inverse root-pool lookup is necessary.
        await Iis().ObserveExclusiveAsync(profile.SiteName, profile.AppPoolName, ct, expectedSiteId: null, requiredState: "Started");
        var actual = await GetSitePhysicalPathAsync(profile, ct);
        if (string.IsNullOrWhiteSpace(actual) || !PathsEqual(actual, target)) throw new IOException("IIS path mismatch.");
        var health = await HealthCheckAsync(profile, ct);
        if (!health.Ok) throw new IOException(health.Detail);
        var api = await VerifyRunningApiReleaseEvidenceAsync(profile, target, ct, recoveryProbe: true);
        if (!api.Ok) throw new IOException(api.Detail);
        if (api.Evidence == "NOT_VERIFIED")
            throw new IOException("Recovery review requires an actual API release check; recovery markers retained. " + api.Detail);
        var frontend = await VerifyRunningFrontendReleaseEvidenceAsync(profile, target, ct, recoveryProbe: true);
        if (!frontend.Ok) throw new IOException(frontend.Detail);
        if (frontend.Evidence == "NOT_VERIFIED")
            throw new IOException("Recovery review requires an actual frontend release check; recovery markers retained. " + frontend.Detail);
        lease.ArchiveVerifiedRecovery(owner, journalRoot, target);
    }

    public void RecordDeploymentHealth(string detail) => ReportIis("[HEALTH] " + detail);
    private DeploymentWorkProgress? _currentIisWork;
    public DeploymentWorkProgress? CurrentIisWork => Volatile.Read(ref _currentIisWork);

    public void IisStage(string stage, string state)
    {
        if (state == "RUNNING")
            Volatile.Write(ref _currentIisWork, new DeploymentWorkProgress(stage, System.Diagnostics.Stopwatch.GetTimestamp()));
        _iisAttempt?.Stage(stage, state);
        if (_iisAttempt is not null) OperationPerformanceBaseline.Current?.ObserveIisStage(stage, state);
        if (state != "RUNNING" && CurrentIisWork?.Stage == stage)
            Volatile.Write(ref _currentIisWork, null);
    }
    public void ResolveIisAttempt()
    {
        if (_iisAttempt is { RequiresFullRedeploy: true } && !_recoveryReleaseVerified)
        {
            _iisAttempt.RecordRecovery("RETRY_REQUIRED / PRIOR_MARKERS_RETAINED");
            _runner.Report("[RECOVERY] Previous unresolved evidence retained; retry with Full Deployment.");
            return;
        }
        _iisAttempt?.Resolve(); _filesChanged = false;
    }
    public void RecordExternallyManagedFileMutation()
    {
        if (_iisAttempt is null || _iisAttempt.IsDisposed || !_iisAttempt.MutationStarted || _iisAttempt.Resolved)
            throw new IOException("An active, unresolved IIS attempt is required before externally managed file changes.");
        // CLI rollback owns its folder-swap compensation. Persist a conservative
        // write-ahead signal in the durable attempt journal, but do not set this
        // engine's _filesChanged flag (which selects the deploy-specific rollback).
        _iisAttempt.FilesChanged = true;
    }

    private IisSafety Iis()
    {
        var appcmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        if (!File.Exists(appcmd)) throw new IOException("IIS_MANAGEMENT_UNAVAILABLE: appcmd.exe was not found; deployment blocked.");
        return new IisSafety((args, ct) => _runner.RunIisInventoryAsync(appcmd, args, ct, TimeSpan.FromSeconds(60)), ReportIis);
    }

    private void ReportIis(string message)
    {
        var safe = SecretRedactor.Redact(message);
        _runner.Report(safe);
        try { _iisAttempt?.Observe(safe); }
        catch (Exception ex) { _runner.Report("[DIAGNOSTICS] Could not persist IIS observation: " + ex.Message); try { InternalDiagnostics.Record(ex, "Persist IIS observation"); } catch { } }
    }

    public async Task ValidateIisPreflightAsync(DeploymentProfile profile, CancellationToken ct = default, bool requireExistingTarget = false, bool allowCachedReservations = false)
    {
        RequireFullIisHostingPath(profile);
        ValidateDeploymentPaths(profile);
        if (profile.DatabaseMode == DatabaseContract.External && _automaticRecoveryBackupForAttempt)
            throw new IOException("Coordinated snapshots are unavailable for this external provider. Review the recovery policy before deployment.");
        // BeginIisAttempt resets backup ownership; a repeated preflight within
        // this attempt must not discard an already verified rollback receipt.
        IisStage("PREFLIGHT", "RUNNING");
        IisEndpoint.Validate(profile);
        // For an already-authorized but not-yet-created target, the full
        // fresh initial-target plan below establishes absence itself. Do not
        // run a second vdir/site inventory just to reach that same plan.
        // This provisional null is never evidence of absence or permission
        // to create; RequireAuthorizedAbsentTargetAsync must still succeed.
        var authorizedFirstInstall = _authorizedInitialTarget is not null && !_initialProvisionVerified &&
            _iisAttempt is { IsDisposed: false, Resolved: false, MutationStarted: false, RequiresFullRedeploy: false } &&
            !_emptyInitialRecovery && _failedInitialStartupRecovery is null && !_initialStartupHealthRequired &&
            !requireExistingTarget && profile.IisSiteSelection != "Existing" && profile.BuildMode == "Full IIS Deploy";
        var present = authorizedFirstInstall ? null : await GetSitePhysicalPathAsync(profile,ct);
        var sqliteStartup=SqliteStartupInitialization.ReadRelativeFile(SqliteStartupInitialization.SourceFolder(profile),profile);
        if(sqliteStartup is not null)
        {
            var file=DatabaseContract.RequireLocalFile(profile);
            SqliteStartupInitialization.ValidatePlacement(profile,file,sqliteStartup);
            SqliteStartupInitialization.RequireHealthPath(profile,
                SqliteStartupInitialization.ReadHealthPath(SqliteStartupInitialization.SourceFolder(profile),profile));
            if(!File.Exists(file)&&present is not null&&_initialProvisionPending is null)
                throw new IOException("The declared SQLite database is missing for an existing IIS target. Use explicit application recovery; no IIS changes were made.");
        }
        if(present is null)
        {
            if (_emptyInitialRecovery || _failedInitialStartupRecovery is not null || _initialStartupHealthRequired)
                throw new IOException("Previously created recovery site is absent; no IIS mutation permitted.");
            if(requireExistingTarget || profile.IisSiteSelection == "Existing")
                throw new IOException("IIS_SAVED_TARGET_MISSING: selected existing site is absent. Use Project / Project IIS Target Settings to select or explicitly set up a target. No site is created.");
            if(profile.BuildMode=="Fast IIS Update")throw new IOException("FAST_BASELINE_MISSING: site Not Present. No update without a verified baseline.");
            await RequireAuthorizedAbsentTargetAsync(profile,ct,allowCachedReservations);
            if (authorizedFirstInstall)
                _runner.Report("[IIS][PERF] Authorized first-install preflight used one fresh complete target plan; separate absence inventory omitted.");
            IisStage("PREFLIGHT","PASS");
            ReportIis("[PREFLIGHT] Confirmed free first-install target; IIS objects will be created only after verified staging.");
            return;
        }
        // Only ordinary, leased, existing Single Folder preflight may group
        // the site/port observations. Initial, recovery and backup-sensitive
        // paths keep their original independent evidence and ordering.
        var combinePortInspection = PreserveExistingIisConfiguration(profile) &&
            _iisAttempt is { IsDisposed: false, Resolved: false, MutationStarted: false, RequiresFullRedeploy: false } &&
            _initialProvisionPending is null && !_emptyInitialRecovery &&
            _failedInitialStartupRecovery is null && !_initialStartupHealthRequired &&
            !_automaticRecoveryBackupForAttempt;
        var port = combinePortInspection ? null : await new IisPortSafety(_runner).InspectAsync(profile, ct, allowCachedReservations);
        if (port?.BlocksDeployment == true) throw new IOException(port.Detail);
        // Recovery is independent of application backup. Validate its selected
        // destination only when an existing application will be backed up.
        if (_automaticRecoveryBackupForAttempt)
        {
            var recoveryRoot = RecoveryPointContract.Root(profile);
            RecoveryPointContract.RequireSeparateFromProject(profile, recoveryRoot);
            if (profile.DatabaseMode != DatabaseContract.None && !string.IsNullOrWhiteSpace(profile.DatabaseBackupRoot))
                DeploymentPathSafety.RequireExclusiveLocalTarget(profile.DatabaseBackupRoot);
        }
        if (_emptyInitialRecovery)
        {
            if (port is null || port.Potential) throw new IOException("Empty initial recovery requires unambiguous port ownership: " + (port?.Detail ?? "No independent port observation."));
            await VerifyEmptyInitialRecoveryAsync(profile, present, ct);
        }
        if (_failedInitialStartupRecovery is not null)
        {
            if (port is null || port.Potential) throw new IOException("Initial startup retry requires unambiguous port ownership: " + (port?.Detail ?? "No independent port observation."));
            await VerifyFailedInitialStartupRecoveryAsync(profile, present, ct);
        }
        else if (_initialStartupHealthRequired)
        {
            if (port is null || port.Potential) throw new IOException("Initial transfer retry requires unambiguous port ownership: " + (port?.Detail ?? "No independent port observation."));
            await VerifyResumedInitialTargetAsync(profile, present, ct);
        }
        if((profile.IisSiteSelection == "New" || _authorizedInitialTarget is not null) && !_initialProvisionVerified)
            throw new IOException("A previously absent IIS target appeared after confirmation; no existing resource will be adopted.");
        var state = await ValidateExistingIisTargetReadOnlyAsync(profile, present, ct,
            combinePortInspection, allowCachedReservations);
        ReportIis($"[PREFLIGHT] IIS observation; initial_site={state.Site}; initial_pool={state.Pool}; stopped_policy=allow_verified_stop_then_start");
        if (_iisAttempt is { IsDisposed: false })
        {
            if (HasIncompletePayload(profile.HostingRoot) && !_iisAttempt.RequiresFullRedeploy)
                throw new IOException("Incomplete payload requires a new full-redeployment lease; no files changed.");
            if (_iisAttempt.RequiresFullRedeploy)
                await RequireExclusivePhysicalTargetAsync(profile, ct);
        }
        IisStage("PREFLIGHT", "PASS");
    }

    // Shared read-only identity proof for navigation and the leased deployment preflight.
    // It never adopts or mutates another target, and cannot authorize first installation.
    internal async Task<(string Site, string Pool)> ValidateExistingIisTargetReadOnlyAsync(
        DeploymentProfile profile, string actualPath, CancellationToken ct,
        bool combinePortInspection = false, bool allowCachedReservations = false)
    {
        var iis = Iis();
        var observed = combinePortInspection
            ? await new IisPortSafety(_runner).ObserveExistingTargetAsync(iis, profile, ct, allowCachedReservations)
            : await iis.ObserveExclusiveAsync(profile.SiteName, profile.AppPoolName, ct);
        if (string.IsNullOrWhiteSpace(actualPath)) throw new IOException("IIS physical path is unknown; deployment blocked.");
        if (string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase) &&
            !PathsEqual(Environment.ExpandEnvironmentVariables(actualPath), profile.HostingRoot))
            throw new IOException($"IIS_PROFILE_PATH_MISMATCH: site='{profile.SiteName}'; configured_path='{profile.HostingRoot}'; actual_path='{actualPath}'. Use Project / Project IIS Target Settings to select the existing hosting folder; deployment blocked before backup.");
        ValidateSelectedHttpBinding(profile, observed.Bindings);
        await VerifyAuthenticationAsync(profile, ct);
        return (observed.Site, observed.Pool);
    }

    public BuildPerformanceTrace? LastPerformanceSnapshot { get; private set; }

    public sealed record PreparedPublishValidation(bool Ok, string Detail, string? ApplicationBinary = null, bool MetadataPresent = false, int FrameworkMajor=0);

    public static PreparedPublishValidation ValidatePreparedPublish(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return new(false, "Prepared Publish: INVALID — folder does not exist.");
        try
        {
            if(File.Exists(Path.Combine(folder,TechnologyPackageOnlyMarker)))
                return new(false,"Package-only output is not authorized for the current IIS activation engine.");
            return ValidatePreparedApplication(folder, PublishedWebApplication.Inspect(folder));
        }
        catch(Exception ex) when(ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or System.Xml.XmlException)
        {
            return new(false,"Prepared Publish: INVALID — "+SecretRedactor.Redact(ex.Message));
        }
    }


    private static PreparedPublishValidation ValidatePreparedApplication(string folder, PublishedWebApplication entry)
    {
        var metadata = Path.Combine(folder, "BUILD-METADATA.json");
        var present = SourceMetadata.OptionalFile(metadata);
        if (present)
        {
            using var stream = File.OpenRead(metadata);
            if (stream.Length > 1024 * 1024)
                return new(false, "Prepared Publish: INVALID — build metadata is oversized.");
            using var doc = JsonDocument.Parse(stream);
            foreach (var key in new[] { "build", "publish", "iis_validation" })
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String ||
                    !string.Equals(value.GetString(), "PASS", StringComparison.OrdinalIgnoreCase))
                    return new(false, "Prepared Publish: INVALID — BUILD-METADATA.json requires " + key + "=PASS.",
                        entry.ApplicationBinary, true, entry.FrameworkMajor);
            }
        }
        return new(true, $"Prepared Publish: VALID — Application: {entry.ApplicationBinary}; Runtime: {(entry.FrameworkMajor > 0 ? ".NET " + entry.FrameworkMajor : "self-contained / not independently established")}; Static root: {(entry.HasStaticRoot ? "present" : "not required by ANCM")}; Source Build Required: NO; Frontend Build Required: NO; .NET Publish Required: NO; Metadata: {(present ? "PASS" : "not present")}",
            entry.ApplicationBinary, present, entry.FrameworkMajor);
    }

    private sealed record SmartDeployState(
        string FrontendHash,
        string BackendHash,
        string DependencyHash,
        string MigrationHash,
        DateTime CreatedAtUtc,
        string BackendDependencyHash = "",
        string FrontendOutputHash = "",
        string SourceVersion = "",
        bool DependenciesValidated = false,
        int FingerprintSchemaVersion = 0,
        string ConfigurationHash = "");

    // V259: never interpret pre-F3 fingerprint records as complete evidence.
    // JSON records without this field deserialize as schema 0, not version 3.
    private const int CurrentFingerprintSchemaVersion = 3;

    private sealed record WorkspaceSyncResult(DeploymentProfile Profile, string Workspace, int Added, int Updated, int Unchanged, int Removed, int Verified, IReadOnlyDictionary<string, string> VerifiedSourceFiles);

    public void ResetPerformanceSnapshot()
    {
        LastPerformanceSnapshot = null;
        RuntimeVerificationSummary = "NOT_VERIFIED";
        _lastPreparedState = null;
    }

    private static string HashFiles(IEnumerable<string> files, string root)
    {
        using var sha = SHA256.Create();
        // Reuse scratch space for all files; identical byte stream and SHA256.
        var buffer = new byte[64 * 1024];
        // All callers enumerate existing files. Open directly so a disappearing
        // input fails verification instead of silently dropping out of the digest.
        foreach (var file in files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\','/');
            var utf8 = System.Text.Encoding.UTF8;
            var header = utf8.GetMaxByteCount(rel.Length) < buffer.Length
                ? buffer : new byte[utf8.GetByteCount(rel) + 1];
            int length = utf8.GetBytes(rel.AsSpan(), header.AsSpan());
            header[length++] = (byte)'\n';
            sha.TransformBlock(header, 0, length, null, 0);
            using var fs = File.OpenRead(file);
            int read;
            while ((read = fs.Read(buffer, 0, buffer.Length)) > 0) sha.TransformBlock(buffer, 0, read, null, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }

    private static string HashDirectory(string folder)
    {
        if (!Directory.Exists(folder)) return "NONE";
        return HashFiles(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories), folder);
    }

    // V302: preserve the V3 digest byte stream (ordered relative path + LF +
    // file bytes) for every group, while reading shared inputs only once.
    // No persistent hashes, timestamp-based shortcuts or live payload changes.
    private static string[] HashFingerprintGroups(string root, string[][] groups, Action<string> report)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var membership = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        long memberships = 0;
        bool independentOrder = false;
        for (var group = 0; group < groups.Length; group++)
        {
            foreach (var file in groups[group])
            {
                memberships++;
                if (!membership.TryGetValue(file, out var indexes))
                    membership.Add(file, indexes = new List<int>());
                // Nested frontend roots can include a file more than once.
                // Keep duplicates and original stable sorting in that case.
                if (indexes.Contains(group)) independentOrder = true;
                indexes.Add(group);
            }
        }
        // Different spellings tied under the legacy comparer must also retain
        // their original per-group stable order; do not merge case aliases.
        if (membership.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != membership.Count)
            independentOrder = true;

        var digests = new List<IncrementalHash>(groups.Length);
        var buffer = new byte[64 * 1024];
        long reads = 0, bytes = 0;
        try
        {
            for (var i = 0; i < groups.Length; i++)
                digests.Add(IncrementalHash.CreateHash(HashAlgorithmName.SHA256));

            void AppendFile(string file, IReadOnlyList<int> indexes)
            {
                // A disappeared or substituted input is an error, not a silently
                // shortened fingerprint. The initial inventory rejected links.
                var attributes = File.GetAttributes(file);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("FINGERPRINT_INCOMPLETE: unsafe input: " + file);
                using var stream = File.OpenRead(file);
                var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                var name = System.Text.Encoding.UTF8.GetBytes(relative + "\n");
                foreach (var index in indexes) digests[index].AppendData(name);
                reads++;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    bytes += read;
                    foreach (var index in indexes) digests[index].AppendData(buffer.AsSpan(0, read));
                }
            }

            if (independentOrder)
            {
                for (var i = 0; i < groups.Length; i++)
                {
                    var index = new[] { i };
                    foreach (var file in groups[i].OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                        AppendFile(file, index);
                }
            }
            else
            {
                foreach (var item in membership.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
                    AppendFile(item.Key, item.Value);
            }

            var result = digests.Select(h => Convert.ToHexString(h.GetHashAndReset())).ToArray();
            report($"[FINGERPRINT] Grouped SHA256: memberships={memberships}; fileReads={reads}; hashBytes={bytes}; independentOrder={independentOrder}; elapsedMs={elapsed.ElapsedMilliseconds}");
            return result;
        }
        finally
        {
            foreach (var digest in digests) digest.Dispose();
        }
    }

    // Release F2: hash the published executable payload, not mutable database
    // connection strings or frontend files. Include nested runtime dependencies.
    // A filename-only or project-name-only digest cannot bind the deployed API.
    private static string HashPublishedApiPayload(string publishFolder)
    {
        if (!Directory.Exists(publishFolder))
            throw new IOException("API_PAYLOAD_UNVERIFIED: release directory is missing.");
        // Only the top-level wwwroot is excluded from API evidence.
        // Nested directories of the same name still contribute to the digest.
        static IEnumerable<string> ApiCandidates(string root)
        {
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
            {
                if (entry is DirectoryInfo directory)
                {
                    if (directory.Name.Equals("wwwroot", StringComparison.OrdinalIgnoreCase)) continue;
                    foreach (var file in Directory.EnumerateFiles(directory.FullName, "*", SearchOption.AllDirectories))
                        yield return file;
                }
                else yield return entry.FullName;
            }
        }
        var files = ApiCandidates(publishFolder)
            .Where(file => file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".so", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (!files.Any(file => file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("API_PAYLOAD_UNVERIFIED: published API has no executable assembly.");
        foreach (var file in files)
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException("API_PAYLOAD_UNVERIFIED: unsafe executable path: " + file);
        }
        return HashFiles(files, publishFolder);
    }

    // SHA of frontend output before GWD writes its own identity marker.
    // Excluding that marker avoids a self-referential release digest.
    private static string HashFrontendWithoutReleaseMarker(string root)
    {
        if (!Directory.Exists(root))
            throw new IOException("FRONTEND_PAYLOAD_UNVERIFIED: wwwroot is missing.");
        var absoluteRoot = Path.GetFullPath(root);
        var marker = Path.Combine(absoluteRoot, "gwd-frontend-release.json");
        var files = Directory.EnumerateFiles(absoluteRoot, "*", SearchOption.AllDirectories)
            .Where(file => !string.Equals(file, marker, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (files.Length == 0)
            throw new IOException("FRONTEND_PAYLOAD_UNVERIFIED: wwwroot has no application files.");
        return HashFiles(files, root);
    }

    private static bool IsGeneratedPath(string rel)
    {
        var p = "/" + rel.Replace('\\','/').Trim('/') + "/";
        return WorkspaceSynchronizer.IsExcluded(rel.TrimEnd('\\', '/') + "/.source-input") ||
            p.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/.git/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/.worktrees/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/dist/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/build/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/out/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/.vite/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/iis-publish/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/publish/", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateSourceFiles(string root, Func<string,bool> include, IEnumerable<string>? inventory = null)
    {
        if (!Directory.Exists(root)) return Array.Empty<string>();
        return (inventory ?? EnumerateFingerprintInputs(root)).Where(f =>
        {
            var rel = Path.GetRelativePath(root, f).Replace('\\','/');
            // Shared root inventory must not include siblings or ancestors.
            if (rel == ".." || rel.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(rel)) return false;
            if (IsGeneratedPath(rel) || WorkspaceSynchronizer.IsExcluded(rel)) return false;
            return include(rel);
        });
    }

    private static IReadOnlyList<string> FindFrontendRoots(DeploymentProfile profile, IEnumerable<string>? inventory = null)
    {
        if (!Directory.Exists(profile.SourceFolder)) return Array.Empty<string>();
        return (inventory ?? EnumerateFingerprintInputs(profile.SourceFolder))
            .Where(x => Path.GetFileName(x).Equals("package.json", StringComparison.OrdinalIgnoreCase))
            .Where(x =>
            {
                var relative = Path.GetRelativePath(profile.SourceFolder, x);
                return !IsGeneratedPath(relative) && !WorkspaceSynchronizer.IsExcluded(relative);
            })
            .Select(Path.GetDirectoryName)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => Path.GetFullPath(x!))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsUnderAnyRoot(string file, IReadOnlyList<string> roots)
    {
        var full = Path.GetFullPath(file).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return roots.Any(root => full.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    // Enumerate exactly the non-cache workspace inputs, including unknown file
    // extensions and authored build/SQL/scripts. Unlike IsGeneratedPath this
    // does not silently omit a legitimate project's build/ or publish/ folder.
    // Skip only files/trees explicitly excluded by WorkspaceSynchronizer.
    private static IEnumerable<string> EnumerateFingerprintInputs(string root)
    {
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("FINGERPRINT_INCOMPLETE: synchronized source root is unavailable: " + root);
        IEnumerable<string> Visit(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    // IsExcluded evaluates a file-relative path, so append a
                    // synthetic child when deciding whether to recurse.
                    if (WorkspaceSynchronizer.IsExcluded(relative + "/.fingerprint-input")) continue;
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("FINGERPRINT_INCOMPLETE: source contains a linked directory: " + relative);
                    foreach (var nested in Visit(entry)) yield return nested;
                }
                else
                {
                    if (WorkspaceSynchronizer.IsExcluded(relative)) continue;
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("FINGERPRINT_INCOMPLETE: source contains a linked file: " + relative);
                    yield return entry;
                }
            }
        }
        return Visit(root);
    }

    // Only nonsecret configuration is committed to the state manifest.
    // Credentials are intentionally excluded; changing them cannot be treated
    // as proof of a matching live database or API process.
    private static string HashDeploymentInputs(DeploymentProfile profile)
    {
        var identity = JsonSerializer.Serialize(new
        {
            FingerprintSchemaVersion = CurrentFingerprintSchemaVersion,
            profile.ApplicationName, profile.ApiProjectPath,
            profile.SourceFolder, profile.TargetFrameworkMajor, profile.RequiresNode,
            profile.BuildMode, profile.TargetMode, profile.TargetHost,
            profile.SiteName, profile.AppPoolName, profile.HostingRoot, profile.DeploymentLayout,
            profile.HttpPort, profile.HostHeader, profile.IisBindingIp, profile.IisAuthenticationMode, profile.HealthPath,
            profile.UseDefaultIisWebsite, profile.SqlInstance, profile.DatabaseName,
            profile.DatabaseMode, profile.DatabaseProvider, profile.ConnectionStringName, profile.ExternalConnectionTarget, profile.DatabaseFilePath,
            profile.DatabaseCreationDirectory, profile.DatabaseCreationPolicy,
            profile.UseWindowsAuthentication, profile.SqlUserName,
            profile.DependencyResolutionMode, profile.OfflineBuild,
            profile.UiVersionContractMode, profile.ApiVersionContractMode,
            profile.PreserveProductionFiles,
            profile.DeploymentRoot, profile.WorkspaceRoot, profile.DeploymentRepositoryFolder
        });
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
    }

    private SmartDeployState ComputeSmartState(DeploymentProfile profile, string frontendOutputHash = "")
        => ComputeSmartStateFromInventory(profile, frontendOutputHash, null);

    private SmartDeployState ComputeSmartStateFromInventory(DeploymentProfile profile, string frontendOutputHash = "",
        IReadOnlyDictionary<string, string>? verifiedSourceFiles = null)
    {
        // One fresh, pruned inventory supplies all source fingerprint groups.
        // Never reuse a previous deployment's inventory or verified manifest here.
        var root = Path.GetFullPath(profile.SourceFolder);
        var inventoryElapsed = System.Diagnostics.Stopwatch.StartNew();
        var inventory = EnumerateFingerprintInputs(root).ToArray();
        _runner.Report($"[FINGERPRINT] Source inventory: files={inventory.Length}; elapsedMs={inventoryElapsed.ElapsedMilliseconds}");
        var frontendRoots = FindFrontendRoots(profile, inventory);
        var frontendExcludeRoots = frontendRoots.Where(fr => !PathsEqual(fr, root)).ToArray();
        var frontendFiles = new List<string>();
        var dependencyFiles = new List<string>();
        foreach (var fr in frontendRoots)
        {
            frontendFiles.AddRange(EnumerateSourceFiles(fr, rel =>
                !rel.Equals("package.json", StringComparison.OrdinalIgnoreCase) &&
                !rel.Equals("package-lock.json", StringComparison.OrdinalIgnoreCase) &&
                !rel.Equals("npm-shrinkwrap.json", StringComparison.OrdinalIgnoreCase) &&
                !rel.Equals("pnpm-lock.yaml", StringComparison.OrdinalIgnoreCase) &&
                !rel.Equals("yarn.lock", StringComparison.OrdinalIgnoreCase), inventory));
            foreach (var name in new[]{"package.json","package-lock.json","npm-shrinkwrap.json","pnpm-lock.yaml","yarn.lock"})
            {
                var candidate = Path.Combine(fr, name);
                if (File.Exists(candidate)) dependencyFiles.Add(candidate);
            }
        }

        // F3: fingerprint every synchronized non-frontend input, not just a
        // selected set of .cs/.csproj/.json extensions. This includes .razor,
        // .cshtml, .resx, .proto, .sql, custom MSBuild scripts/config and files
        // with unknown extensions. Extra rebuilds are safer than stale binaries.
        var backendInputs = inventory
            .Where(file => !IsUnderAnyRoot(file, frontendExcludeRoots))
            .ToArray();
        bool MigrationInput(string file)
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var path = "/" + rel;
            return path.Contains("/Migrations/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/Database/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/Schema/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/Seeds/", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/Seed/", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".sql", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith("DbInitializer.cs", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith("DbContext.cs", StringComparison.OrdinalIgnoreCase);
        }
        bool BackendDependencyInput(string file)
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var name = Path.GetFileName(rel);
            // Include MSBuild/NuGet policies, custom targets and command scripts.
            // When in doubt, require dependency revalidation on a changed input.
            return rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".lock.json", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".config", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".toml", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".sh", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "global.json", StringComparison.OrdinalIgnoreCase);
        }
        var groups = new[]
        {
            frontendFiles.ToArray(), dependencyFiles.ToArray(), backendInputs,
            backendInputs.Where(MigrationInput).ToArray(), backendInputs.Where(BackendDependencyInput).ToArray()
        };
        // Same-operation workspace verification has already read every included
        // source byte. Local state uses a separate, domain-tagged digest schema.
        // Never import a prior operation's manifest or trust size/timestamps.
        string[] digests;
        if (verifiedSourceFiles is not null &&
            new HashSet<string>(inventory.Select(file => Path.GetRelativePath(root, file).Replace('\\', '/')),
                StringComparer.OrdinalIgnoreCase).SetEquals(verifiedSourceFiles.Keys))
        {
            digests = groups.Select(group => FastDigest(group.OrderBy(file => file, StringComparer.Ordinal)
                .Select(file => {
                    var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                    return new { Path = relative, Sha256 = verifiedSourceFiles[relative] };
                }).ToArray())).ToArray();
            _runner.Report("[FINGERPRINT] Same-operation verified SHA256 inventory reused; no file-byte reread for grouped local fingerprint.");
        }
        else digests = HashFingerprintGroups(root, groups, _runner.Report);
        var sourceVersion = TryReadSourceVersionFromInventory(profile, inventory);
        // Re-enumerate names, not bytes, to reject added/removed/renamed/linked
        // inputs during grouping. This is not a claim of an atomic filesystem
        // snapshot; the independent workspace SHA256 gate remains mandatory.
        var recheckElapsed = System.Diagnostics.Stopwatch.StartNew();
        if (!new HashSet<string>(inventory, StringComparer.Ordinal).SetEquals(EnumerateFingerprintInputs(root)))
            throw new IOException("FINGERPRINT_INCOMPLETE: source inventory changed during fingerprinting.");
        _runner.Report($"[FINGERPRINT] Inventory recheck: files={inventory.Length}; elapsedMs={recheckElapsed.ElapsedMilliseconds}");
        var frontendHash = frontendRoots.Count == 0 ? "NONE" : digests[0];
        var dependencyHash = frontendRoots.Count == 0 ? "NONE" : digests[1];
        return new SmartDeployState(frontendHash, digests[2], dependencyHash, digests[3], DateTime.UtcNow,
            digests[4], frontendOutputHash, sourceVersion,
            FingerprintSchemaVersion: CurrentFingerprintSchemaVersion,
            ConfigurationHash: HashDeploymentInputs(profile));
    }

    private string GetPersistentSmartStatePath(DeploymentProfile profile)
    {
        var repository = string.IsNullOrWhiteSpace(profile.DeploymentRepositoryFolder) ? profile.InstallerCacheFolder : profile.DeploymentRepositoryFolder;
        var projectKey = profile.BuildMode == "Fast Local Test" ? Path.GetFullPath(profile.ApiProjectPath) : Path.GetFileName(profile.ApiProjectPath);
        var keySeed = $"{profile.ApplicationName}|{Path.GetFullPath(profile.SourceFolder).TrimEnd('\\')}|{projectKey}";
        var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(keySeed)))[..20];
        var root = profile.BuildMode == "Fast Local Test"
            ? Path.Combine(_appData.Root, "LocalBuildState", profile.LocalBuildConfiguration)
            : Path.Combine(repository, "BuildState", SanitizeFolderName(profile.ApplicationName));
        DeploymentPathSafety.Normalize(root);
        Directory.CreateDirectory(root);
        return Path.Combine(root, key + ".json");
    }

    private SmartDeployState? ReadSmartState(DeploymentProfile profile)
    {
        try
        {
            var path = GetPersistentSmartStatePath(profile);
            if (File.Exists(path)) return JsonSerializer.Deserialize<SmartDeployState>(File.ReadAllText(path));
            if (profile.BuildMode == "Fast Local Test") return null;
            // V14.26/14.27 compatibility: import the old hosted state once.
            var legacy = Path.Combine(profile.HostingRoot, ".smart-deploy-state.json");
            return File.Exists(legacy) ? JsonSerializer.Deserialize<SmartDeployState>(File.ReadAllText(legacy)) : null;
        }
        catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Read persistent smart deploy state"); } catch { } return null; }
    }

    // F4: these checks protect the dormant hosted-reuse branch only. A GWD
    // lease coordinates cooperating deployments, NOT arbitrary external writers.
    // Do not weaken normal deployment policy or assume a selected Backup checkbox
    // proves a completed/recoverable backup; activation must still verify one.
    private void RequireFastHostedReusePreMutationLease(DeploymentProfile profile)
    {
        var attempt = _iisAttempt;
        if (attempt is null || attempt.IsDisposed || attempt.MutationStarted
            || attempt.Resolved || attempt.FilesChanged || _filesChanged)
            throw new IOException("FAST_BASELINE_UNVERIFIED: an unresolved, unmodified IIS attempt is required.");
        attempt.AssertOwnership();
        if (!string.Equals(profile.TargetMode, "Local Server", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase))
            throw new IOException("FAST_BASELINE_UNVERIFIED: an exclusively owned local Single Folder deployment is required.");
        if (_activeRollbackFolder is not null || _activeDisplacedFolder is not null
            || _activeDisplacedTarget is not null)
            throw new IOException("FAST_BASELINE_UNVERIFIED: a prior/in-progress rollback or displaced release is still owned by the engine.");
    }

    // F4: compare a stable, per-file SHA256+directory inventory across source
    // and copied staging before the staging payload is modified by F2 overlay.
    // The destination already contains its own .deployment-incomplete marker:
    // retain it, but exclude exactly that marker from the copied-payload check.
    // All other extra/missing/changed files or directories must fail closed.
    private static void VerifyHostedBaselineStagingSnapshot(
        string hostedRoot, string stagingRoot, Dictionary<string, string> expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        DeploymentPathSafety.RequireSeparate(hostedRoot, stagingRoot);
        DeploymentPathSafety.RequirePlainTree(hostedRoot);
        DeploymentPathSafety.RequirePlainTree(stagingRoot);
        VerifyRecoveryInventory(hostedRoot, expected, ct);
        var staged = CaptureRecoveryInventory(stagingRoot, ct);
        if (!staged.Remove("F:.deployment-incomplete"))
            throw new IOException("FAST_SNAPSHOT_UNVERIFIED: staging incomplete marker is missing; deployment ownership evidence was not preserved.");
        if (staged.Count != expected.Count
            || expected.Any(pair => !staged.TryGetValue(pair.Key, out var hash)
                || !string.Equals(hash, pair.Value, StringComparison.Ordinal)))
            throw new IOException("FAST_SNAPSHOT_UNVERIFIED: staged copy differs from the hosted SHA256/directory snapshot; hosted files or copy may have changed.");
        ct.ThrowIfCancellationRequested();
    }

    // F1: read-only, fail-closed evidence gate for the dormant hosted-baseline
    // optimization. This is NOT permission to enable any Fast IIS skip path:
    // F2-F5 (fresh release/API manifests, migrations, TOCTOU and rollback tests)
    // remain required. Never trust the persistent source hash by itself.
    private async Task RequireHostedBaselineProvenanceAsync(
        DeploymentProfile profile, SmartDeployState previousState, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (previousState.FingerprintSchemaVersion != CurrentFingerprintSchemaVersion
            || string.IsNullOrWhiteSpace(previousState.ConfigurationHash))
            throw new IOException("FAST_BASELINE_UNVERIFIED: legacy or incomplete fingerprint policy; full publish required.");
        if (!string.Equals(profile.BuildMode, "Fast IIS Update", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(profile.TargetMode, "Local Server", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase))
            throw new IOException("FAST_BASELINE_UNVERIFIED: only a locked local Single Folder IIS target can supply hosted baseline evidence.");
        if (_iisAttempt is not { IsDisposed: false, Resolved: false, MutationStarted: false })
            throw new IOException("FAST_BASELINE_UNVERIFIED: an owned, unmodified IIS attempt lock is required.");

        if (!_advancedHealthCheckForAttempt || !ExtendedReleaseEnabled || !FullSha256Enabled)
            throw new IOException("FAST_BASELINE_UNVERIFIED: live release reuse requires enabled health, release and payload verification.");
        var hostedRoot = DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        if (!Directory.Exists(hostedRoot))
            throw new IOException("FAST_BASELINE_UNVERIFIED: hosted directory is missing.");
        DeploymentPathSafety.RequirePlainTree(hostedRoot);
        // File.Exists can silently return false on access-denied paths. Attribute
        // probing rejects unreadable or present incomplete markers instead.
        try
        {
            _ = File.GetAttributes(Path.Combine(hostedRoot, ".deployment-incomplete"));
            throw new IOException("FAST_BASELINE_UNVERIFIED: hosted deployment is incomplete.");
        }
        catch (FileNotFoundException) { }

        var physicalPath = await GetSitePhysicalPathAsync(profile, ct);
        if (string.IsNullOrWhiteSpace(physicalPath)
            || !string.Equals(DeploymentPathSafety.Normalize(physicalPath), hostedRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("FAST_BASELINE_UNVERIFIED: IIS root physical path does not equal the locked hosting root.");
        // The current exclusive root observation proves both assignment and
        // exclusivity, with fresh stable states after the path read.
        await Iis().ObserveExclusiveAsync(profile.SiteName, profile.AppPoolName, ct,
            expectedSiteId: null, requiredState: "Started");
        ct.ThrowIfCancellationRequested();

        var hostedStatePath = Path.Combine(hostedRoot, ".smart-deploy-state.json");
        var manifestPath = Path.Combine(hostedRoot, "gwd-release-integrity.json");
        var markerPath = Path.Combine(hostedRoot, "wwwroot", "gwd-frontend-release.json");
        if (!File.Exists(hostedStatePath) || !File.Exists(manifestPath) || !File.Exists(markerPath))
            throw new IOException("FAST_BASELINE_UNVERIFIED: hosted state, release manifest or frontend marker is missing.");

        var hostedState = JsonSerializer.Deserialize<SmartDeployState>(File.ReadAllText(hostedStatePath));
        if (hostedState is null || hostedState != previousState)
            throw new IOException("FAST_BASELINE_UNVERIFIED: repository fingerprint differs from the hosted build-state snapshot.");
        using var manifestDocument = JsonDocument.Parse(File.ReadAllText(manifestPath));
        using var markerDocument = JsonDocument.Parse(File.ReadAllText(markerPath));
        static string RequiredString(JsonElement obj, string property)
        {
            if (obj.ValueKind != JsonValueKind.Object ||
                !obj.TryGetProperty(property, out var value) ||
                value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(value.GetString()))
                throw new IOException("FAST_BASELINE_UNVERIFIED: required release evidence missing: " + property);
            return value.GetString()!.Trim();
        }

        var manifest = manifestDocument.RootElement;
        var marker = markerDocument.RootElement;
        var operationId = ReadOperationId(manifest);
        if (operationId != ReadOperationId(marker))
            throw new IOException("FAST_BASELINE_UNVERIFIED: frontend and hosted operation identifiers disagree.");
        var expectedHash = RequiredString(manifest, "frontendSha256");
        if (!Regex.IsMatch(expectedHash, @"\A[0-9A-F]{64}\z", RegexOptions.CultureInvariant)
            || !Regex.IsMatch(RequiredString(marker, "frontendBuildSha256"), @"\A[0-9A-F]{64}\z", RegexOptions.CultureInvariant)
            || !string.Equals(previousState.FrontendOutputHash, expectedHash, StringComparison.Ordinal))
            throw new IOException("FAST_BASELINE_UNVERIFIED: hosted frontend SHA256 evidence is missing or inconsistent.");
        var sourceVersion = RequiredString(manifest, "sourceVersion");
        if (string.Equals(sourceVersion, "unknown", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(sourceVersion, previousState.SourceVersion, StringComparison.Ordinal)
            || !string.Equals(sourceVersion, RequiredString(marker, "sourceVersion"), StringComparison.Ordinal))
            throw new IOException("FAST_BASELINE_UNVERIFIED: hosted release version evidence does not match persistent state.");
        if (!manifest.TryGetProperty("uiVersionVerified", out var versionEvidence)
            || versionEvidence.ValueKind != JsonValueKind.True)
            throw new IOException("FAST_BASELINE_UNVERIFIED: verified frontend version contract is required for reuse.");
        if (!string.Equals(HashDirectory(Path.Combine(hostedRoot, "wwwroot")), expectedHash, StringComparison.Ordinal))
            throw new IOException("FAST_BASELINE_UNVERIFIED: hosted frontend bytes differ from recorded SHA256.");
        if (!string.Equals(
                HashFrontendWithoutReleaseMarker(Path.Combine(hostedRoot, "wwwroot")),
                RequiredString(marker, "frontendBuildSha256"), StringComparison.Ordinal))
            throw new IOException("FAST_BASELINE_UNVERIFIED: pre-marker frontend build payload differs from published marker.");
        // Legacy manifests without API payload evidence cannot be Fast Reuse baselines.
        var recordedApiHash = RequiredString(manifest, "apiPayloadSha256");
        if (!Regex.IsMatch(recordedApiHash, @"\A[0-9A-F]{64}\z", RegexOptions.CultureInvariant)
            || !string.Equals(HashPublishedApiPayload(hostedRoot), recordedApiHash, StringComparison.Ordinal))
            throw new IOException("FAST_BASELINE_UNVERIFIED: hosted API executable payload differs from release manifest.");

        // A folder/manifest match alone cannot prove what IIS is actually
        // serving. Demand a matching release ID over HTTP, not just HTTP 200.
        var liveFrontend = await VerifyRunningFrontendReleaseAsync(profile, hostedRoot, ct);
        if (!liveFrontend.Ok)
            throw new IOException("FAST_BASELINE_UNVERIFIED: " + liveFrontend.Detail);
        // Compatible API mode can report HTTP success while release identity is
        // UNVERIFIED. Refuse baseline reuse unless strict API version evidence
        // is explicitly required and the live strict check also passes.
        if (!string.Equals(profile.ApiVersionContractMode, "Strict", StringComparison.OrdinalIgnoreCase))
            throw new IOException("FAST_BASELINE_UNVERIFIED: strict live API version evidence is required.");
        var liveApi = await VerifyRunningApiReleaseAsync(profile, hostedRoot, ct);
        if (!liveApi.Ok)
            throw new IOException("FAST_BASELINE_UNVERIFIED: " + liveApi.Detail);
        ct.ThrowIfCancellationRequested();
        _runner.Report("[FAST][PROVENANCE] Read-only IIS site/pool/path, hosted build-state, frontend SHA256 and live release markers verified.");
    }

    // F2: reissue identity only in a NEW staging directory after the hosted
    // baseline passed the F1 read-only gate. This method is deliberately
    // reachable only from the currently DISABLED Fast IIS shortcut.
    private void ReissueReusedReleaseEvidence(
        DeploymentProfile profile, string stagedPublish, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!profile.RequiresNode || _iisAttempt is not
            { IsDisposed: false, Resolved: false, MutationStarted: false })
            throw new IOException("FAST_REUSE_BLOCKED: a locked, unmodified attempt and frontend contract are required.");
        DeploymentPathSafety.RequirePlainTree(stagedPublish);
        var frontendRoot = Path.Combine(stagedPublish, "wwwroot");
        var sourceVersion = TryReadSourceVersion(profile);
        if (string.IsNullOrWhiteSpace(sourceVersion) ||
            string.Equals(sourceVersion, "unknown", StringComparison.OrdinalIgnoreCase))
            throw new IOException("FAST_REUSE_BLOCKED: source release version is unknown.");
        var versionFile = Path.Combine(frontendRoot, "gwd-ui-version.json");
        if (!File.Exists(versionFile))
            throw new IOException("FAST_REUSE_BLOCKED: an app-owned UI version contract is required.");
        using (var versionDoc = JsonDocument.Parse(File.ReadAllText(versionFile)))
        {
            if (!versionDoc.RootElement.TryGetProperty("version", out var uiVersion) ||
                uiVersion.ValueKind != JsonValueKind.String ||
                !ReleaseVersionContract.Matches(sourceVersion, uiVersion.GetString()))
                throw new IOException("FAST_REUSE_BLOCKED: frontend version does not match current source release.");
        }

        var client = FindClientFolder(profile)
            ?? throw new IOException("FAST_REUSE_BLOCKED: frontend source cannot be located.");
        var markerPath = Path.Combine(frontendRoot, "gwd-frontend-release.json");
        // Remove ONLY the copied staging marker. Never mutate the hosted root.
        // If the marker is unreadable/linked, the plain-tree check fails first.
        if (File.Exists(markerPath)) File.Delete(markerPath);
        ct.ThrowIfCancellationRequested();
        var frontendBuildHash = HashFrontendWithoutReleaseMarker(frontendRoot);
        var operationId = RequirePublishOperationId();
        File.WriteAllText(markerPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1, operationId, identityKind = "GwdOperation", sourceVersion,
            frontendBuildSha256 = frontendBuildHash
        }));
        var finalFrontendHash = HashDirectory(frontendRoot);
        var apiHash = HashPublishedApiPayload(stagedPublish);
        File.WriteAllText(Path.Combine(stagedPublish, "gwd-release-integrity.json"),
            JsonSerializer.Serialize(new
            {
                operationId, identityKind = "GwdOperation", schemaVersion = 1,
                sourceRoot = Path.GetFullPath(profile.SourceFolder),
                apiProject = Path.GetRelativePath(profile.SourceFolder, profile.ApiProjectPath),
                frontend = Path.GetRelativePath(profile.SourceFolder, client),
                sourceVersion, frontendSha256 = finalFrontendHash,
                apiPayloadSha256 = apiHash, uiVersionVerified = true,
                verifiedAtUtc = DateTime.UtcNow
            }, new JsonSerializerOptions { WriteIndented = true }));
        // Verify the newly written staging evidence before it can become a
        // candidate for activation. This is not an HTTP/API process attestation.
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(HashDirectory(frontendRoot), finalFrontendHash, StringComparison.Ordinal)
            || !string.Equals(HashPublishedApiPayload(stagedPublish), apiHash, StringComparison.Ordinal))
            throw new IOException("FAST_REUSE_BLOCKED: staged frontend/API payload changed during release sealing.");
        _runner.Report("[FAST][INTEGRITY] Current operation recorded with frontend marker and API payload SHA256; application release identity is unchanged.");
    }

    private void WriteSmartState(string output, SmartDeployState state)
    {
        File.WriteAllText(Path.Combine(output,".smart-deploy-state.json"), JsonSerializer.Serialize(state, new JsonSerializerOptions{WriteIndented=true}));
        _lastPreparedState = state;
    }

    private void CommitPersistentSmartState(DeploymentProfile profile, SmartDeployState state)
    {
        var path = GetPersistentSmartStatePath(profile);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, path, true);
        _runner.Report($"[FAST] Persistent successful build state committed: {path}");
    }

    internal static string TryReadSourceVersion(DeploymentProfile profile) =>
        TryReadSourceVersionFromInventory(profile, null);

    private static string TryReadSourceVersionFromInventory(DeploymentProfile profile, IEnumerable<string>? inventory)
    {
        try
        {
            var root = Path.GetFullPath(profile.SourceFolder);
            var manifest = Path.Combine(root, "deployment.manifest.json");
            var props = Path.Combine(root, "Directory.Build.props");
            // The project deployment manifest is authoritative when present.
            // Never replace an invalid/contradictory manifest with a random nested
            // version.txt, or confuse its release label with its API version.
            var hasManifest = File.Exists(manifest) || Directory.Exists(manifest);
            if (inventory is not null && inventory.Contains(manifest, StringComparer.OrdinalIgnoreCase) != hasManifest)
                throw new IOException("Deployment manifest presence changed since source inventory.");
            if (hasManifest)
            {
                using var doc = JsonDocument.Parse(ReadBoundedVersionMetadata(manifest));
                var metadata = doc.RootElement;
                if (!metadata.TryGetProperty("schemaVersion", out var schema) ||
                    schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var schemaNumber) || schemaNumber != 1)
                    throw new IOException("Unsupported deployment manifest schema.");
                var version = ReadLiteralVersion(metadata, "version");
                var label = metadata.TryGetProperty("releaseLabel", out _) ? ReadLiteralVersion(metadata, "releaseLabel") : "";
                if (metadata.TryGetProperty("backend", out var backend))
                {
                    if (backend.ValueKind != JsonValueKind.Object)
                        throw new IOException("Invalid deployment manifest backend.");
                    if (backend.TryGetProperty("project", out var project))
                    {
                        if (project.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(project.GetString()))
                            throw new IOException("Invalid deployment manifest backend project.");
                        var relative = project.GetString()!.Replace('\\', '/');
                        if (Path.IsPathRooted(relative) || relative.Contains(':') ||
                            relative.Split('/').Any(part => part is "" or "." or "..") ||
                            !PathsEqual(Path.Combine(root, relative), profile.ApiProjectPath))
                            throw new IOException("Deployment manifest identifies a different backend project.");
                    }
                }
                var hasProps = File.Exists(props) || Directory.Exists(props);
                if (inventory is not null && inventory.Contains(props, StringComparer.OrdinalIgnoreCase) != hasProps)
                    throw new IOException("Build properties presence changed since source inventory.");
                if (hasProps) ValidateManifestBuildProperties(props, version, label);
                return version;
            }

            // Legacy projects remain supported. Prefer root release files; if
            // none exist, accept declarations local to the selected application.
            var names = new[] { "version.txt", "version.json", "build-version.txt", "release-version.txt" };
            var apiDirectory = string.IsNullOrWhiteSpace(profile.ApiProjectPath) ? null : Path.GetDirectoryName(Path.GetFullPath(profile.ApiProjectPath));
            string[] VersionFiles(string directory) => names.Select(name => Path.Combine(directory, name))
                .Where(path => !IsGeneratedPath(Path.GetRelativePath(root, path)) &&
                    (inventory is null ? SourceMetadata.OptionalFile(path) : inventory.Contains(path, StringComparer.OrdinalIgnoreCase))).ToArray();
            var rootCandidates = VersionFiles(root);
            var apiCandidates = rootCandidates.Length == 0 && apiDirectory is not null && DeploymentPathSafety.Contains(root, apiDirectory)
                ? VersionFiles(apiDirectory) : Array.Empty<string>();
            var selected = rootCandidates.Length > 0 ? rootCandidates : apiCandidates;
            string? observed = null;
            foreach (var file in selected.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var text = ReadBoundedVersionMetadata(file, 512).Trim();
                string value;
                if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                {
                    using var doc = JsonDocument.Parse(text);
                    value = ReadLiteralVersion(doc.RootElement, doc.RootElement.TryGetProperty("version", out _) ? "version" : "Version");
                }
                else value = ValidateLiteralVersion(text.Split(new[]{'\r','\n'}, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault());
                if (observed is not null && !ReleaseVersionContract.Matches(observed, value))
                    throw new IOException("Conflicting legacy source release metadata.");
                observed ??= value;
            }
            return observed ?? "";
        }
        catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Read source version metadata"); } catch { } }
        return "";
    }

    private static string ReadBoundedVersionMetadata(string path, long maximumBytes = 1024 * 1024)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Unsafe release metadata path.");
        using var stream = File.OpenRead(path);
        if (stream.Length == 0 || stream.Length > maximumBytes)
            throw new IOException("Release metadata size is outside the supported bound.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string ValidateLiteralVersion(string? value)
    {
        value = value?.Trim();
        if (string.IsNullOrWhiteSpace(value) || !ReleaseVersionContract.Matches(value, value) || value.Any(char.IsControl) ||
            value.Contains("$(") || value.Contains("@(") || value.Contains("%("))
            throw new IOException("Invalid or nonliteral source release version.");
        return value!;
    }

    private static string ReadLiteralVersion(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String)
            throw new IOException("Missing or invalid release metadata property: " + property);
        return ValidateLiteralVersion(value.GetString());
    }

    private static void ValidateManifestBuildProperties(string path, string version, string label)
    {
        // This is a conservative corroboration of literal source declarations,
        // not an MSBuild evaluator. Conditional or imported values are not proof.
        using var input = new StringReader(ReadBoundedVersionMetadata(path));
        using var xml = System.Xml.XmlReader.Create(input, new System.Xml.XmlReaderSettings
        {
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            XmlResolver = null
        });
        var document = System.Xml.Linq.XDocument.Load(xml);
        if (document.Root?.Name.LocalName != "Project")
            throw new IOException("Invalid Directory.Build.props.");
        var declarations = document.Root.Elements().Where(e => e.Name.LocalName == "PropertyGroup")
            .SelectMany(group => group.Elements())
            .Where(e => e.Name.LocalName is "ProductVersion" or "ProductReleaseLabel" or "Version")
            .ToArray();
        foreach (var declaration in declarations)
        {
            if (declaration.Attribute("Condition") is not null || declaration.Parent?.Attribute("Condition") is not null ||
                declaration.HasElements)
                throw new IOException("Conditional release metadata cannot establish a literal release.");
            var value = declaration.Value.Trim();
            if (declaration.Name.LocalName == "Version" && value == "$(ProductVersion)" &&
                declarations.Any(e => e.Name.LocalName == "ProductVersion"))
                continue;
            value = ValidateLiteralVersion(value);
            var expected = declaration.Name.LocalName == "ProductReleaseLabel" ? label : version;
            if (expected.Length > 0 && !ReleaseVersionContract.Matches(expected, value))
                throw new IOException("Deployment manifest and build properties disagree.");
        }
    }

    private static string? ResolveFrontendOutputFolder(string clientFolder, DeploymentProfile? profile = null)
    {
        if (profile is not null && GenericSourceDiscovery.ReadFrontendOutputDeclaration(profile.SourceFolder) is { } declared)
        {
            var path = DeploymentPathSafety.RelativeFile(clientFolder, declared);
            return Directory.Exists(path) ? path : null;
        }
        var candidates = new[]
        {
            Path.GetFullPath(Path.Combine(clientFolder, "..", "wwwroot")),
            Path.Combine(clientFolder, "wwwroot"),
            Path.Combine(clientFolder, "dist"),
            Path.Combine(clientFolder, "build"),
            Path.Combine(clientFolder, "out")
        }.Where(path => Directory.Exists(path) && (profile is null ||
            DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(profile.SourceFolder), DeploymentPathSafety.Normalize(path))))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (candidates.Length == 0) return null;
        return candidates.OrderByDescending(GetDirectoryLatestWriteUtc).First();
    }

    private static DateTime GetDirectoryLatestWriteUtc(string folder)
    {
        try { return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(Directory.GetLastWriteTimeUtc(folder)).Max(); }
        catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Read directory latest write time"); } catch { } return DateTime.MinValue; }
    }

    private sealed record FastCachePaths(string Root, string NpmCache, string NugetPackages);

    private static FastCachePaths GetFastCachePaths(DeploymentProfile profile)
    {
        var repository = string.IsNullOrWhiteSpace(profile.DeploymentRepositoryFolder)
            ? profile.InstallerCacheFolder
            : profile.DeploymentRepositoryFolder;
        return new FastCachePaths(repository, Path.Combine(repository, "Node", "npm-cache"), Path.Combine(repository, "NuGet", "packages"));
    }

    public Task<string> PublishAsync(DeploymentProfile profile, CancellationToken ct = default) =>
        WithBuildArtifactsAsync(profile, () => PublishCoreAsync(profile, ct));

    private async Task<string> PublishCoreAsync(DeploymentProfile profile, CancellationToken ct)
    {
        var operationSettings = _iisAttempt is { IsDisposed: false } && _attemptProtection is not null ? _attemptProtection : ReadProtection();
        operationSettings.ApplyOperationPolicy(profile);
        ProjectStorage.Validate(profile);
        _buildProtection = operationSettings;
        _operationManifestDigest = null;
        _v345CreatedStage = null;
        _v345DisposableStage = null;
        _v345StageEntries = null;
        _directSourcePublishProof = null;
        profile.DependencyResolutionMode = NormalizeDependencyMode(profile.DependencyResolutionMode);
        profile.OfflineBuild = IsOfflineOnly(profile);
        var trace = new BuildPerformanceTrace(profile.BuildMode, profile.DependencyResolutionMode);
        LastPerformanceSnapshot = trace;
        using var commandTrace = _runner.BeginPerformanceTrace(trace);
        using var offlineNpm = profile.OfflineBuild && profile.BuildMode != "Prepared IIS Publish"
            ? _runner.BeginOfflineNpmEnvironment(GetOfflinePaths(profile).NpmCache) : null;
        var standalone = _iisAttempt is not { IsDisposed: false } && profile.BuildMode != "Fast Local Test";
        var previousOperation = _standalonePublishOperation.Value;
        if (standalone) _standalonePublishOperation.Value = Guid.NewGuid().ToString("N");
        try
        {
        if (profile.BuildMode != "Fast Local Test") await CheckRemoteVersionAsync(profile, ct);
        if(profile.BuildMode!="Prepared IIS Publish")
        {
            var source=trace.Measure("Source Discovery", () => GenericSourceDiscovery.Inspect(profile.SourceFolder,profile.ApiProjectPath,ct),
                "Fresh executable source contract qualification.");
            if(!source.Ready)
            {
                var technology=GetTechnologyPackagePlan(source);
                if(technology.SupportsStandardWorkflow(profile.BuildMode))
                {
                    if (standalone) return await PrepareTechnologyPackageAsync(profile, ct);
                    if (profile.BuildMode != "Fast Local Test") DatabaseContract.RequireSelection(profile);
                    _lastPreparedState=null;_pendingFastArtifact=null;_fastArtifactReused=false;_fastFullFallback=false;
                    return await PublishTechnologyWorkflowAsync(profile,source,technology,ct);
                }
            }
            if(!source.Ready||source.StartupProject is null||source.RequiresNode!=profile.RequiresNode||source.FrameworkMajor!=profile.TargetFrameworkMajor)
                throw new IOException("Source contract changed or incomplete; recheck source selection. "+source.Detail);
            // The source preview describes recognition; qualification of the
            // actual package builder (including npm lock/runtime policy) must
            // also hold at the executable build boundary.
            var qualified=GetTechnologyPackagePlan(source);
            if(!qualified.CanPrepare||qualified.Strategy!=TechnologyBuildStrategy.DotNetPublish)
                throw new IOException("Source package plan is not qualified: "+qualified.Detail);
            // Catch unrepairable keyring ACLs before workspace sync, npm or
            // dotnet publish. The later exact staged config remains decisive.
            await PreflightSourceKeyringAclAsync(profile, source.StartupProject, ct);
        }
        if (profile.BuildMode != "Fast Local Test")
        {
            DatabaseContract.RequireSelection(profile);
            if (profile.DatabaseMode == DatabaseContract.Local) DatabaseContract.RequireLocalFile(profile);
        }
        _lastPreparedState = null;
        _pendingFastArtifact = null;
        _fastArtifactReused = false;
        _fastFullFallback = false;
        IReadOnlyDictionary<string, string>? verifiedFastInputs = null;
        var incomingProfile = profile;
        // Work from the selected local source. Preserve workspace ownership and
        // optional content verification independently of source distribution.
        var protection = Protection;
        if (protection is { IsReadOnlyFallback: true })
            throw new IOException("Build protection settings are unreadable. Review or recover settings before building.");
        var snapshot = protection.SourceSnapshot && profile.BuildMode != "Prepared IIS Publish";
        using var snapshotInputLease = snapshot ? AcquireDirectCheckoutLease(profile) : null;
        if (snapshot) profile = trace.Measure("Source snapshot", () => CreateSourceSnapshot(profile, ct));
        var directCheckout = profile.BuildMode != "Prepared IIS Publish" && (snapshot || !protection.StableWorkspaceSync);
        if (directCheckout) _sourceInventoryPrefetch.Cancel();
        _runner.Report(directCheckout ? "[SOURCE] Direct build/publish uses the selected source and its generated caches." : "[PREPARE] Acquiring stable workspace lease...");
        using var checkoutLease = directCheckout ? AcquireDirectCheckoutLease(profile) : null;
        using var workspaceLease = directCheckout ? null : AcquireWorkspaceLease(profile);
        if (directCheckout)
        {
            var clone = JsonSerializer.Deserialize<DeploymentProfile>(JsonSerializer.Serialize(profile))
                ?? throw new IOException("Could not clone local build profile.");
            clone.SourceFolder = ResolveCanonicalSourceRoot(profile.SourceFolder, profile.ApiProjectPath);
            DeploymentPathSafety.Normalize(clone.SourceFolder);
            clone.DirectCheckoutBuild = true;
            clone.SqlPassword = profile.SqlPassword;
            clone.SqlCredentialConfigured = profile.SqlCredentialConfigured;
            clone.SqlFullDeployConnectionString = profile.SqlFullDeployConnectionString;
            clone.RemotePassword = profile.RemotePassword;
            _sql.Connections.ShareSession(profile, clone);
            profile = clone;
            trace.AddSkipped("Stable workspace sync", "Direct build selected; compiler uses the selected source incremental caches.");
        }
        else if (!string.Equals(profile.BuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase))
        {
            var incoming = profile.SourceFolder;
            _runner.Report("[WORKSPACE] Starting required source/workspace verification. Completed advisory prefetch may supply the initial snapshot only.");
            var lockedWorkspace = Path.GetDirectoryName(workspaceLease!.Name) ?? throw new IOException("Workspace lease path missing.");
            var sync = trace.Measure("Stable workspace sync", () => PrepareStableWorkspaceCore(profile, ct, lockedWorkspace), "Synchronizes changed source files under the exact owned lease while preserving node_modules/bin/obj build caches.");
            profile = sync.Profile;
            profile.DirectCheckoutBuild = false;
            verifiedFastInputs = sync.VerifiedSourceFiles;
            _runner.CodeQuality?.BindVerifiedSourceFingerprint(sync.VerifiedSourceFiles);
            _runner.Report($"[WORKSPACE] Incoming source (read-only): {incoming}");
            _runner.Report($"[WORKSPACE] Path: {sync.Workspace}");
            _runner.Report($"[WORKSPACE] Added: {sync.Added}; Updated: {sync.Updated}; Unchanged: {sync.Unchanged}; Removed: {sync.Removed}; Verified: {sync.Verified}; Mismatch: 0");
        }
        if (!string.Equals(profile.BuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase))
            VerifyBuildSourceIdentity(profile);
        var extendedSourceInputs = protection.ExtendedSourceVerification && profile.BuildMode is not ("Prepared IIS Publish" or "Fast Local Test")
            ? WorkspaceSynchronizer.Scan(profile.SourceFolder, ct, _runner.Report, "Extended source verification before build") : null;
        if (profile.BuildMode == "Fast Local Test")
        {
            if (profile.LocalBuildConfiguration is not ("Debug" or "Release"))
                throw new IOException("Unsupported local build configuration.");
            var localRoot = Path.Combine(_appData.Root, "LocalTestResults");
            DeploymentPathSafety.RequireSeparate(localRoot, profile.SourceFolder);
            DeploymentPathSafety.Normalize(localRoot);
            Directory.CreateDirectory(localRoot);
            var localOutput = Path.Combine(localRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(localOutput);
            await BuildFastLocalTestAsync(profile, localOutput, trace, ct, verifiedFastInputs,
                minimalBuild: !protection.ExtendedSourceVerification);
            RegisterLocalTestCleanup(profile, localOutput);
            return localOutput;
        }
        var version = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N");
        var stagingRoot = Path.Combine(profile.DeploymentRoot, "Staging");
        var output = Path.Combine(stagingRoot, version);
        trace.Measure("Staging cleanup / create", () =>
        {
            ValidateDeploymentPaths(incomingProfile);
            DeploymentPathSafety.Normalize(stagingRoot);
            Directory.CreateDirectory(stagingRoot);
            if (Directory.Exists(output)) throw new IOException("Unique staging path already exists; no content was removed.");
            Directory.CreateDirectory(output);
            TrackTemporaryPublishFolder(output);
            File.WriteAllText(Path.Combine(output, ".deployment-incomplete"), DateTime.Now.ToString("O"));
        }, "Creates a unique publish staging folder; other attempts and retained staging are preserved.");
        _v345CreatedStage = output;
        _runner.Report($"[DEPLOY] Building into staging folder: {output}");
        _runner.Report($"[BUILD] Build mode: {profile.BuildMode}");
        if (string.Equals(profile.BuildMode, "Fast IIS Update", StringComparison.OrdinalIgnoreCase))
            _runner.Report("[FAST][LEGACY] Fresh package only; retained publish reuse is disabled.");
        _runner.Report($"[BUILD] Dependency mode: {profile.DependencyResolutionMode}");
        _runner.Report($"[BUILD] Offline build: {(profile.OfflineBuild ? "ENABLED" : "DISABLED")}");
        trace.Measure("Dependency preflight", () => ReportDependencyCheck(profile), "Read-only dependency policy check.");
        if (profile.OfflineBuild)
            _runner.Report("[OFFLINE] Internet NuGet/npm dependency retrieval is disabled for build stages. Change-aware modes may skip restore/build when the fingerprint proves it safe.");

        // No retained publish payload is a Fast cache. Modern Fast uses the
        // separate standard copy route; legacy adapters prepare a fresh package.
        if (profile.BuildMode == "Fast IIS Update")
        {
            _fastFullFallback = true;
            // profile is the exclusively owned workspace clone, not the
            // operator's selected mode. Execute actual Full dependency/build logic.
            profile.BuildMode = "Full IIS Deploy";
            _runner.Report("[FAST][LEGACY] Fresh controlled package; no saved Publish artifact reuse.");
        }

        string? builtFrontendOutputFolder = null;

        if (profile.BuildMode == "Prepared IIS Publish")
        {
            if (HasIncompletePayload(profile.ReadyPublishFolder))
                throw new IOException("Incoming prepared publish is marked incomplete. Build a verified complete artifact; hosted files were not changed.");
            _runner.Report("[PREPARED] MODE = PREPARED_PUBLISH");
            _runner.Report($"[PREPARED] SOURCE = {profile.ReadyPublishFolder}");
            var validation = ValidatePreparedPublish(profile.ReadyPublishFolder);
            _runner.Report($"[PREPARED] PREPARED_VALIDATION = {(validation.Ok ? "PASS" : "FAIL")}");
            if (!validation.Ok) throw new InvalidOperationException("PREPARED_PUBLISH_INVALID: " + validation.Detail);
            trace.AddSkipped("Dependency resolution", "Prepared Publish is already built; package resolution is forbidden.");
            trace.AddSkipped("Frontend build", "Prepared Publish is already built; npm/vite are forbidden.");
            trace.AddSkipped("Backend build", "Prepared Publish is already built; dotnet build is forbidden.");
            trace.AddSkipped("dotnet publish", "Prepared Publish is already published.");
            _runner.Report("[PREPARED] BUILD_FRONTEND = SKIPPED");
            _runner.Report("[PREPARED] BUILD_BACKEND = SKIPPED");
            _runner.Report("[PREPARED] DOTNET_PUBLISH = SKIPPED");
            _runner.Report($"[PREPARED] Staging validated prepared files: {profile.ReadyPublishFolder} -> {output}");
            trace.Measure("Prepared publish copy", () => CopyDirectory(profile.ReadyPublishFolder, output, ct), "Copies the validated prepared publish into deployment staging without invoking any source-build stage.");
            trace.Measure("Published assembly evidence", () => CapturePublishedAssemblyEvidence(trace, output, null));
            _runner.Report("[PREPARED] FILE_STAGE = PASS");
            return output;
        }

        if (!File.Exists(profile.ApiProjectPath))
            throw new FileNotFoundException("ASP.NET Core project was not found.", profile.ApiProjectPath);

        // The current Core publish always writes a new GWD operation receipt.
        // Reject a known strict-policy ownership blocker before expensive build
        // commands; ordinary overlay approval still belongs to activation.
        trace.Measure("Existing release receipt preflight",
            () => CheckExistingReleaseReceiptBeforePublish(incomingProfile, ct));

        // Choose the sole owner before offline readiness; never preinstall
        // project-owned npm dependencies in GWD and then invoke the target.
        var projectOwnsFrontend = profile.RequiresNode && HasProjectOwnedLocalFrontend(profile);
        if (projectOwnsFrontend) trace.AddSkipped("GWD frontend build", "MSBuild owns the explicitly declared frontend target.");
        // Otherwise preserve the existing explicit GWD frontend-owner contract.
        if (profile.RequiresNode && !projectOwnsFrontend)
        {
            var clientFolder = FindClientFolder(profile);
            if (clientFolder is null)
                throw new InvalidOperationException("Node.js is required but no package.json was found under the selected source.");

            var npm = EnvironmentService.ResolveExecutable("npm.cmd", @"C:\Program Files\nodejs\npm.cmd");
            _runner.Report($"[FRONTEND] Client folder: {clientFolder}");
            var frontendToolchain = await FrontendToolchainKeyAsync(clientFolder, npm, ct);
            var repaired = await EnsureLockedFrontendDependenciesAsync(profile, clientFolder, npm, frontendToolchain,
                trace, ct);

            _runner.Report("[FRONTEND] Starting the project-defined frontend build script. All npm/TypeScript/Vite output will be streamed below...");
            var build = await trace.MeasureAsync("Frontend build", () => _runner.RunAsync(npm, "run build --loglevel=error", clientFolder, ct), "Project-defined npm/TypeScript/Vite build script.");

            // One automatic repair/retry is allowed only for a missing local build tool such as tsc/vite.
            if (build.ExitCode != 0 && !repaired && LooksLikeMissingBuildTool(build))
            {
                _runner.Report("[FRONTEND] Build failed because a local build executable appears to be missing. Running one automatic npm repair, then retrying build once...");
                await trace.MeasureAsync("Frontend dependency repair (retry)", () => RepairFrontendDependenciesAsync(npm, clientFolder, profile, ct), "One automatic repair after a missing local build tool.");
                WriteNpmDependencyReceipt(profile, clientFolder, frontendToolchain);
                build = await trace.MeasureAsync("Frontend build retry", () => _runner.RunAsync(npm, "run build --loglevel=error", clientFolder, ct), "One automatic build retry after dependency repair.");
            }

            if (build.ExitCode != 0)
                ThrowBuildFailure(npm, build);

            _runner.Report("[FRONTEND] Frontend build completed successfully.");
            builtFrontendOutputFolder = ResolveFrontendOutputFolder(clientFolder, profile);
            if (builtFrontendOutputFolder is null)
                throw new DirectoryNotFoundException("Frontend build succeeded but no supported output folder was found (wwwroot/dist/build/out). Fast Deploy refuses to continue with a possibly stale UI.");
            _runner.Report($"[FRONTEND] Fresh output detected: {builtFrontendOutputFolder}");
        }

        var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
        var prepared = profile.BuildMode == "Visual Studio prepared";
        var restoreProperties = prepared ? " --no-restore" : BuildRestoreProperties(profile);
        // Match the standard direct Compile/Publish contract for an ordinary
        // reusable checkout. The project, not GWD, decides whether its
        // dependency and frontend caches are valid. Source snapshots and
        // workspace mirrors keep their existing strict frontend behavior
        // until generated-cache ownership/exclusions are qualified there.
        var requestIncrementalFrontend = projectOwnsFrontend && directCheckout && !snapshot &&
            !protection.ExtendedSourceVerification && profile.BuildMode == "Full IIS Deploy";
        string BuildPublishArguments(string destination) =>
            $"publish \"{profile.ApiProjectPath}\" -c Release -o \"{destination}\"" +
            restoreProperties + (profile.RequiresNode && !projectOwnsFrontend ? " -p:SkipClientBuild=true" : "") +
            (requestIncrementalFrontend ? " -p:GwdIncrementalBuild=true" : "") +
            " --verbosity minimal -clp:PerformanceSummary;DisableConsoleColor";
        if (requestIncrementalFrontend)
            _runner.Report("[PUBLISH][INCREMENTAL] Project-owned frontend incremental contract requested; project verifies inputs and outputs. No GWD npm, forced clean, or extra backend build.");
        else if (projectOwnsFrontend)
            _runner.Report("[PUBLISH][INCREMENTAL] Strict project frontend retained for the selected source/protection policy.");
        _runner.Report("[MSBUILD] Publish performance summary enabled; overlapping target/task times are not additive.");
        // A project may explicitly own both incremental frontend preparation
        // and fresh native SDK static-web-assets registration. Only the
        // ordinary direct incremental path may retain this SDK metadata.
        // Unknown/strict/snapshot projects retain the previous preparation;
        // every path retains the bounded real missing-asset recovery below.
        var retainNativeAssetCache = requestIncrementalFrontend &&
            NativePublishCachePolicy.IsLocalIncrementalEnvironment(Environment.GetEnvironmentVariable("CI"),
                Environment.GetEnvironmentVariable("ContinuousIntegrationBuild")) &&
            NativePublishCachePolicy.IsExplicitOptIn(profile.ApiProjectPath);
        if (retainNativeAssetCache)
        {
            trace.AddSkipped("Static Web Assets cache preparation", "Explicit project-owned native SDK cache contract; repair only on an actual missing-asset diagnostic.");
            _runner.Report("[STATIC-ASSETS] Native SDK metadata retained; project owns current input registration. No forced compiler skip.");
        }
        else if (profile.RequiresNode)
        {
            var removed = trace.Measure("Static Web Assets cache preparation",
                () => RemoveStaleStaticWebAssetMetadata(profile, "Release", ct),
                "Invalidates only known SDK metadata in the selected project's conventional obj/Release tree; no source or compiler clean.");
            _runner.Report($"[STATIC-ASSETS] Pre-publish SDK metadata invalidation: {removed} file(s). NuGet, node_modules and compiled assemblies retained.");
        }
        ct.ThrowIfCancellationRequested();
        _runner.Report("[PUBLISH] dotnet publish attempt 1 (MSBuild owns required targets).");
        var first = await trace.MeasureAsync("dotnet publish",
            () => _runner.RunAsync(dotnet, BuildPublishArguments(output), profile.SourceFolder, ct),
            "Release publish with normal NuGet restore and the selected frontend owner.");
        ct.ThrowIfCancellationRequested();
        if (first.ExitCode != 0)
        {
            var diagnostic = first.Error + "\r\n" + first.Output;
            if (!IsStaleStaticWebAssetFailure(diagnostic))
                throw new InvalidOperationException($"{dotnet} exited with code {first.ExitCode}.\r\n{diagnostic}");

            _runner.Report("[STATIC-ASSETS] SDK reported a missing asset. Checking the selected project's generated metadata before deciding whether a retry is justified.");
            var removed = trace.Measure("Static Web Assets recovery",
                () => RemoveStaleStaticWebAssetMetadata(profile, "Release", ct),
                "One bounded recovery of known SDK metadata; custom intermediate paths and other projects are not guessed.");
            if (removed == 0)
                throw new InvalidOperationException($"Static Web Assets failed and no repairable generated SDK metadata was found in the selected project. Publish was not repeated.\r\n{diagnostic}");
            // Retry uses a fresh owned path; both outputs are discarded by the
            // enclosing operation cleanup after success or failure.
            ct.ThrowIfCancellationRequested();
            var failedOutput = output;
            var retryOutput = Path.Combine(stagingRoot, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
            DeploymentPathSafety.Normalize(retryOutput);
            if (Directory.Exists(retryOutput) || File.Exists(retryOutput))
                throw new IOException("Static Web Assets recovery staging already exists.");
            Directory.CreateDirectory(retryOutput);
            TrackTemporaryPublishFolder(retryOutput);
            File.WriteAllText(Path.Combine(retryOutput, ".deployment-incomplete"), DateTime.Now.ToString("O"));
            output = retryOutput;
            _v345CreatedStage = output;
            _runner.Report($"[STATIC-ASSETS] Repaired {removed} SDK metadata file(s). Failed staging scheduled for end-of-operation disposal: {failedOutput}");
            var retryArguments = BuildPublishArguments(output) + (prepared ? "" : " --no-restore");
            _runner.Report("[PUBLISH] dotnet publish attempt 2 (one missing-asset recovery only).");
            var retry = await trace.MeasureAsync("dotnet publish recovery attempt",
                () => _runner.RunAsync(dotnet, retryArguments, profile.SourceFolder, ct),
                "Only a recognized missing-asset failure followed by actual SDK metadata invalidation can retry.");
            ct.ThrowIfCancellationRequested();
            if (retry.ExitCode != 0)
                throw new InvalidOperationException($"Static Web Assets repair was attempted once, but dotnet publish still failed with code {retry.ExitCode}.\r\n{retry.Error}\r\n{retry.Output}");
            _runner.Report("[STATIC-ASSETS] Recovery publish succeeded.");
        }
        _runner.Report("[BACKEND] dotnet publish completed successfully.");
        if (projectOwnsFrontend)
        {
            builtFrontendOutputFolder = Path.Combine(output, "wwwroot");
            if (!Directory.Exists(builtFrontendOutputFolder) || !Directory.EnumerateFiles(builtFrontendOutputFolder,"*",SearchOption.AllDirectories).Any())
                throw new IOException("Project-owned frontend publish is empty.");
            _runner.Report("[FRONTEND] MSBuild-owned frontend already in publish output; no GWD overlay.");
        }

        if (builtFrontendOutputFolder is not null && !projectOwnsFrontend)
        {
            var outputWwwroot = Path.Combine(output, "wwwroot");
            if (Directory.Exists(outputWwwroot)) Directory.Delete(outputWwwroot, true);
            trace.Measure("Frontend staging overlay", () => CopyDirectory(builtFrontendOutputFolder, outputWwwroot, ct), "Overlays fresh frontend output into publish staging.");
            _runner.Report("[FRONTEND] Fresh frontend output explicitly overlaid into publish staging; stale source-tree wwwroot cannot win.");
        }

        // V77: enforce frontend/backend source-tree identity before accepting staging.
        if (profile.BuildMode != "Prepared IIS Publish" && profile.RequiresNode)
        {
            var clientIdentity = FindClientFolder(profile)
                ?? throw new InvalidOperationException("RELEASE_IDENTITY: Frontend source cannot be resolved.");
            var apiIdentity = Path.GetDirectoryName(Path.GetFullPath(profile.ApiProjectPath))
                ?? throw new InvalidOperationException("RELEASE_IDENTITY: Backend source cannot be resolved.");
            var rootIdentity = Path.GetFullPath(profile.SourceFolder).TrimEnd(Path.DirectorySeparatorChar);
            foreach (var component in new[] { apiIdentity, clientIdentity })
            {
                var relative = Path.GetRelativePath(rootIdentity, component);
                if (Path.IsPathRooted(relative) || relative == ".." ||
                    relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                    IsGeneratedPath(relative))
                    throw new InvalidOperationException("RELEASE_IDENTITY: Component escapes the incoming source root: " + relative);
            }
            if (!DeploymentPathSafety.Contains(apiIdentity, clientIdentity) &&
                !GenericSourceDiscovery.IsDeclaredFrontend(rootIdentity,profile.ApiProjectPath,clientIdentity))
                throw new InvalidOperationException("RELEASE_IDENTITY: Frontend does not belong to the selected backend project.");
            _runner.Report("[RELEASE-IDENTITY] PASS: frontend/backend association verified by source tree or explicit deployment manifest.");
        }

        // Diagnostic identity is read from the exact published managed entry,
        // not inferred from a folder name or the current repository branch.
        trace.Measure("Published assembly evidence", () => CapturePublishedAssemblyEvidence(trace, output, profile));
        if (profile.RequiresNode)
            trace.Measure("Frontend release evidence", () => WriteSelectedPublishEvidence(profile, output, builtFrontendOutputFolder, projectOwnsFrontend));
        trace.Measure("Staged connection configuration", () => WriteConnectionString(output, profile),
            "Existing staging-only connection configuration; no database operation added.");
        if (!profile.RequiresNode)
            trace.Measure("Server-hosted release receipt", () => WriteServerHostedReleaseManifest(profile, output));
        var sealDirectReceipt = CanUseDirectSourcePublish(profile, directCheckout, protection);
        if (sealDirectReceipt)
            trace.AddSkipped("Operation receipt identity", "Included in the same fresh, owned Direct publish receipt observation.");
        else
            _operationManifestDigest = trace.Measure("Operation receipt identity", () => DirectReleaseManifestDigest(ReadDirectReleaseManifest(output)));
        if (extendedSourceInputs is not null)
            trace.Measure("Extended source verification after publish", () => VerifyExtendedSourceInputs(profile.SourceFolder, extendedSourceInputs, ct));
        if (extendedSourceInputs is not null)
            _runner.CodeQuality?.BindVerifiedSourceFingerprint(extendedSourceInputs);
        if (!protection.ExtendedSourceVerification)
        {
            trace.AddSkipped("Final fingerprint scan", "Extended Source Verification OFF: standard successful publish does not create a full source fingerprint.");
            trace.AddSkipped("Frontend output hash (duplicate)", "The fresh release manifest already contains the output hash.");
            if (sealDirectReceipt)
                _operationManifestDigest = trace.Measure<string>("Direct publish receipt", () => SealDirectSourcePublish(incomingProfile, profile, output),
                    "Current attempt, operation identity and exact release manifest from one read; no source digest or Fast Reuse evidence fabricated.");
        }
        else
        {
            var finalFrontendOutputHash = protection.FullSha256Verification
                ? trace.Measure("Frontend output hash", () => HashDirectory(Path.Combine(output, "wwwroot")), "Explicit full SHA256 verification.") : "";
            var finalState = trace.Measure("Final fingerprint scan", () => ComputeSmartState(profile, finalFrontendOutputHash) with { DependenciesValidated = !prepared }, "Recomputes source fingerprints for the successful staging output.");
            trace.Measure("Write build state", () => WriteSmartState(output, finalState), "Writes staging Fast Build state manifest.");
        }
        if (standalone)
        {
            ValidateStagedApplication(profile, output, ct);
            if (!PathsEqual(_v345CreatedStage!, output) || !HasIncompletePayload(output))
                throw new IOException("Standalone publish staging ownership is missing.");
            File.Delete(DeploymentPathSafety.RelativeFile(output, PackageIncompleteMarker));
        }
        else if (_authorizedInitialTarget is not null)
            trace.Measure("Initial staging seal", () => SealInitialStaging(output, ct),
                "Mandatory current-attempt byte inventory; independent pre-provision and pre-transfer verification retained.");
        return output;
        }
        finally
        {
            _standalonePublishOperation.Value = previousOperation;
            _buildProtection = null;
            trace.Complete();
            _runner.Report($"[PERF] Build pipeline total: {trace.TotalElapsed:hh\\:mm\\:ss\\.fff}. Use Build Performance for the stage breakdown.");
        }
    }

    private static bool IsStaleStaticWebAssetFailure(string text) =>
        text.Contains("Microsoft.NET.Sdk.StaticWebAssets", StringComparison.OrdinalIgnoreCase) &&
        text.Contains("No file exists for the asset", StringComparison.OrdinalIgnoreCase);

    // Names generated by the .NET Static Web Assets SDK, not a wildcard clean.
    // These are regenerated by normal Build/Publish; compiler outputs, NuGet
    // assets, authored files and frontend outputs are deliberately untouched.
    private static readonly HashSet<string> StaticWebAssetsMetadataNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "staticwebassets.build.json", "staticwebassets.build.json.cache",
        "staticwebassets.publish.json", "staticwebassets.publish.json.cache",
        "staticwebassets.development.json", "staticwebassets.pack.json",
        "staticwebassets.build.endpoints.json", "staticwebassets.publish.endpoints.json",
        "staticwebassets.references.upToDateCheck.txt", "staticwebassets.removed.txt",
        "rpswa.dswa.cache.json", "swae.build.ex.cache", "swae.publish.ex.cache"
    };

    private static int RemoveStaleStaticWebAssetMetadata(DeploymentProfile profile, string configuration, CancellationToken ct)
    {
        if (configuration is not ("Release" or "Debug"))
            throw new IOException("Unsupported SDK metadata configuration.");
        ct.ThrowIfCancellationRequested();
        var source = DeploymentPathSafety.Normalize(profile.SourceFolder);
        var project = DeploymentPathSafety.Normalize(profile.ApiProjectPath);
        if (!DeploymentPathSafety.Contains(source, project) ||
            WorkspaceSynchronizer.IsExcluded(Path.GetRelativePath(source, project)))
            throw new IOException("Selected project is outside the authorized source tree.");
        var projectDirectory = Path.GetDirectoryName(project)!;
        var intermediate = Path.Combine(projectDirectory, "obj", configuration);
        // Reject linked obj/config roots. Do not follow links or remove directories.
        intermediate = DeploymentPathSafety.Normalize(intermediate);
        if (!Directory.Exists(intermediate)) return 0;
        var candidates = new List<string>();
        void Visit(string directory, int depth)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                if (!StaticWebAssetsMetadataNames.Contains(Path.GetFileName(file))) continue;
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                candidates.Add(DeploymentPathSafety.Normalize(file));
            }
            // Conventional SDK layout: obj/Configuration[/TFM[/RID]].
            // Never recurse into generated asset payload directories or other projects.
            if (depth >= 2) return;
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(child);
                if (depth == 0 && !System.Text.RegularExpressions.Regex.IsMatch(name,
                    @"\Anet(?:coreapp|standard)?[0-9][a-zA-Z0-9.-]*\z",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                if (depth == 1 && !System.Text.RegularExpressions.Regex.IsMatch(name,
                    @"\A(?:win|linux|osx|freebsd|browser|android|ios|maccatalyst|tvos)(?:[-.][a-zA-Z0-9]+)+\z",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                Visit(DeploymentPathSafety.Normalize(child), depth + 1);
            }
        }
        Visit(intermediate, 0);
        var removed = 0;
        foreach (var file in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var safe = DeploymentPathSafety.Normalize(file);
            if (!DeploymentPathSafety.Contains(intermediate, safe) ||
                !StaticWebAssetsMetadataNames.Contains(Path.GetFileName(safe)))
                throw new IOException("SDK metadata path escaped its selected intermediate directory.");
            if (!File.Exists(safe)) continue;
            File.Delete(safe);
            removed++;
        }
        return removed;
    }

    private sealed class CheckoutLease(FileStream primary, FileStream? compatibility) : IDisposable
    {
        internal string Name => primary.Name;
        public void Dispose()
        {
            try { compatibility?.Dispose(); }
            finally { primary.Dispose(); }
        }
    }

    private static string CheckoutIdentityRoot(string selected)
    {
        // A repo marker is used only as a boundary, not parsed or executed.
        // Plain source folders use the explicit source selection, never an
        // inferred root that changes with the startup project or solution.
        for (var directory = new DirectoryInfo(selected); directory is not null; directory = directory.Parent)
        {
            var marker = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(marker) || File.Exists(marker))
                return DeploymentPathSafety.Normalize(directory.FullName);
        }
        return selected;
    }

    // The persistent file is a lock identity, not a mutable record. A read
    // handle with FileShare.None excludes every reader/writer, including old
    // elevated GUI releases that request a read/write handle. Existing locks
    // can therefore be reused by standard users with read-only inherited ACLs.
    // CreateNew never truncates an existing file; a concurrent creation fails
    // closed instead of creating a second identity or clearing recovery markers.
    private static FileStream OpenCheckoutLock(string path)
    {
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); }
        catch (FileNotFoundException)
        {
            return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }
    }

    private CheckoutLease AcquireDirectCheckoutLease(DeploymentProfile profile)
    {
        var selected = DeploymentPathSafety.Normalize(profile.SourceFolder);
        if (!Directory.Exists(selected)) throw new DirectoryNotFoundException("Selected source folder does not exist.");
        var root = CheckoutIdentityRoot(selected);
        var locks = Path.Combine(_appData.Root, "LocalBuildLocks");
        DeploymentPathSafety.RequireSeparate(root, locks);
        DeploymentPathSafety.Normalize(locks);
        Directory.CreateDirectory(locks);
        static string Key(string folder) =>
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(folder.ToUpperInvariant())));
        var primaryPath = Path.Combine(locks, Key(root) + ".lock");
        // Preserve the prior program's exact lock and markers during upgrades.
        // Do not move or silently clear any historical recovery evidence.
        var compatibilityRoot = DeploymentPathSafety.Normalize(ResolveCanonicalSourceRoot(selected,
            string.IsNullOrWhiteSpace(profile.ApiProjectPath) ? null : profile.ApiProjectPath));
        var compatibilityPath = Path.Combine(locks, Key(compatibilityRoot) + ".lock");
        var primary = OpenCheckoutLock(DeploymentPathSafety.Normalize(primaryPath));
        FileStream? compatibility = null;
        try
        {
            if (!PathsEqual(primaryPath, compatibilityPath))
                compatibility = OpenCheckoutLock(DeploymentPathSafety.Normalize(compatibilityPath));
            foreach (var lease in new[] { primary, compatibility })
            {
                if (lease is null) continue;
                var compile = DeploymentPathSafety.Normalize(lease.Name + ".compile-recovery");
                var publish = DeploymentPathSafety.Normalize(lease.Name + ".publish-recovery");
                var pendingMarker = ExistsPublishPath(compile) ? compile : ExistsPublishPath(publish) ? publish : null;
                if (pendingMarker is not null)
                    throw new CompileRecoveryRequiredException("An earlier compile or publish on this checkout requires review. Recovery marker (not the lock file): " + pendingMarker);
            }
            return new CheckoutLease(primary, compatibility);
        }
        catch
        {
            try { compatibility?.Dispose(); }
            finally { primary.Dispose(); }
            throw;
        }
    }

    private static FileStream? AcquireWorkspaceLease(DeploymentProfile profile, string? selectedRoot = null)
    {
        if (string.Equals(profile.BuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(profile.WorkspaceRoot)) throw new InvalidOperationException("Choose a Stable Build Workspace folder.");
        var source = selectedRoot ?? ResolveCanonicalSourceRoot(profile.SourceFolder, profile.ApiProjectPath);
        var workspace = ResolveOwnedWorkspacePath(profile, source);
        if (PathsEqual(source, workspace) || workspace.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || source.StartsWith(workspace + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Incoming and workspace must be separate, non-nested directories.");
        Directory.CreateDirectory(workspace);
        var lease = new FileStream(Path.Combine(workspace, ".gwd-workspace.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try { RequireOrInitializeWorkspaceOwner(workspace, source); return lease; }
        catch { lease.Dispose(); throw; }
    }

    private WorkspaceSyncResult PrepareStableWorkspace(DeploymentProfile sourceProfile, CancellationToken ct)
        => PrepareStableWorkspaceCore(sourceProfile, ct, ResolveOwnedWorkspacePath(sourceProfile,
            ResolveCanonicalSourceRoot(sourceProfile.SourceFolder, sourceProfile.ApiProjectPath)));

    private WorkspaceSyncResult PrepareStableWorkspaceCore(DeploymentProfile sourceProfile, CancellationToken ct, string lockedWorkspace)
    {
        if (string.IsNullOrWhiteSpace(sourceProfile.WorkspaceRoot))
            throw new InvalidOperationException("Choose a Stable Build Workspace folder on the first page.");
        if (!Directory.Exists(sourceProfile.SourceFolder))
            throw new DirectoryNotFoundException("Incoming source folder was not found: " + sourceProfile.SourceFolder);

        var sourceRoot = ResolveCanonicalSourceRoot(sourceProfile.SourceFolder, sourceProfile.ApiProjectPath);
        var workspaceFull = DeploymentPathSafety.Normalize(lockedWorkspace);
        if (!DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(sourceProfile.WorkspaceRoot), workspaceFull))
            throw new IOException("Workspace lease is outside its configured root.");
        if (PathsEqual(sourceRoot, workspaceFull) || workspaceFull.StartsWith(sourceRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Stable Build Workspace must be outside the incoming source folder.");

        var apiRelative = Path.GetRelativePath(sourceRoot, Path.GetFullPath(sourceProfile.ApiProjectPath));
        if (apiRelative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(apiRelative))
            throw new InvalidOperationException("The detected API project is outside the incoming source folder.");
        var workspaceApi = Path.Combine(workspaceFull, apiRelative);
        if (!File.Exists(sourceProfile.ApiProjectPath) || WorkspaceSynchronizer.IsExcluded(apiRelative)) throw new FileNotFoundException("API project must exist in non-excluded incoming source.", sourceProfile.ApiProjectPath);

        // PublishAsync owns the workspace lease before reaching this point.
        // Consume a completed, same-source prefetch once; a direct engine call
        // or missing/stale/unfinished prefetch uses the ordinary full scan.
        RequireOrInitializeWorkspaceOwner(workspaceFull, sourceRoot);
        var prefetched = _sourceInventoryPrefetch.Take(sourceProfile.SourceFolder, sourceProfile.ApiProjectPath);
        var sync = WorkspaceSynchronizer.SyncWithSourceInventory(sourceRoot, workspaceFull, _runner.Report, ct,
            (phase, done, total) => LastPerformanceSnapshot?.UpdateWork(phase, done, total), prefetched);

        var cloned = JsonSerializer.Deserialize<DeploymentProfile>(JsonSerializer.Serialize(sourceProfile))
            ?? throw new InvalidOperationException("Could not create the stable workspace build profile.");
        cloned.SqlPassword = sourceProfile.SqlPassword;
        cloned.SqlCredentialConfigured = sourceProfile.SqlCredentialConfigured;
        cloned.SqlFullDeployConnectionString = sourceProfile.SqlFullDeployConnectionString;
        cloned.RemotePassword = sourceProfile.RemotePassword;
        _sql.Connections.ShareSession(sourceProfile, cloned);
        cloned.SourceFolder = workspaceFull;
        cloned.ApiProjectPath = workspaceApi;
        return new WorkspaceSyncResult(cloned, workspaceFull, sync.Added, sync.Updated, sync.Unchanged, sync.Removed, sync.Verified, sync.VerifiedSourceFiles);
    }

    public static string ResolveCanonicalSourceRoot(string selectedFolder, string? apiProjectPath = null)
    {
        var selected = Path.GetFullPath(selectedFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(selected)) return selected;
        if(File.Exists(Path.Combine(selected,"deployment.manifest.json")))return selected;

        // A release package often wraps the real repository in one versioned directory.
        // Use the nearest ancestor of the detected web project that contains the repository src folder,
        // so the stable workspace receives src/... directly and never the Vxx package wrapper.
        string? api = null;
        if (!string.IsNullOrWhiteSpace(apiProjectPath) && File.Exists(apiProjectPath))
        {
            var full = Path.GetFullPath(apiProjectPath);
            var relative = Path.GetRelativePath(selected, full);
            if (!Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                !WorkspaceSynchronizer.IsExcluded(relative))
                api = full;
        }
        api ??= WorkspaceSynchronizer.EnumerateSourceManifests(selected, "*.csproj")
            .FirstOrDefault(p => File.ReadAllText(p).Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase));
        if (api is not null)
        {
            var manifestCursor = Directory.GetParent(api)?.FullName;
            while (!string.IsNullOrWhiteSpace(manifestCursor) && DeploymentPathSafety.Contains(selected, manifestCursor))
            {
                if (File.Exists(Path.Combine(manifestCursor, "deployment.manifest.json"))) return manifestCursor;
                if (PathsEqual(manifestCursor, selected)) break;
                manifestCursor = Directory.GetParent(manifestCursor)?.FullName;
            }
            var cursor = Directory.GetParent(api)?.FullName;
            while (!string.IsNullOrWhiteSpace(cursor) && cursor.StartsWith(selected, StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(Path.Combine(cursor, "src"))) return cursor.TrimEnd(Path.DirectorySeparatorChar);
                if (PathsEqual(cursor, selected)) break;
                cursor = Directory.GetParent(cursor)?.FullName;
            }
        }

        var children = Directory.GetDirectories(selected)
            .Where(p => !WorkspaceSynchronizer.IsExcludedDirectoryName(Path.GetFileName(p)) &&
                (File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0).ToArray();
        if (children.Length == 1 &&
            (Directory.Exists(Path.Combine(children[0], "src")) || Directory.EnumerateFiles(children[0], "*.sln", SearchOption.TopDirectoryOnly).Any()))
            return Path.GetFullPath(children[0]).TrimEnd(Path.DirectorySeparatorChar);
        return selected;
    }

    private static string HashSingleFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private async Task BuildFastLocalTestAsync(DeploymentProfile profile, string output, BuildPerformanceTrace trace, CancellationToken ct,
        IReadOnlyDictionary<string, string>? verifiedSourceFiles = null, bool minimalBuild = false)
    {
        if (!File.Exists(profile.ApiProjectPath))
            throw new FileNotFoundException("ASP.NET Core project was not found.", profile.ApiProjectPath);

        _runner.Report("[LOCAL] Fast Local Test: no dotnet publish, IIS staging/activation, file deployment, or rollback preparation will run.");
        if (minimalBuild)
        {
            await BuildMinimalLocalTestAsync(profile, output, trace, ct);
            return;
        }
        var directInputs = profile.DirectCheckoutBuild
            ? trace.Measure("Direct checkout SHA256 inventory", () => CaptureLocalInputs(profile.SourceFolder, ct), "Actual source bytes plus compiler timestamp evidence.")
            : null;
        if (directInputs is not null)
        {
            verifiedSourceFiles = directInputs.ToDictionary(x => x.Path, x => x.Sha256, StringComparer.OrdinalIgnoreCase);
            _runner.CodeQuality?.BindVerifiedSourceFingerprint(verifiedSourceFiles);
        }
        var current = trace.Measure("Fast fingerprint scan", () => ComputeSmartStateFromInventory(profile, verifiedSourceFiles: verifiedSourceFiles),
            "Uses the same-operation verified SHA256 inventory; source bytes are not reread for fingerprint groups.");
        var clientFolder = profile.RequiresNode ? FindClientFolder(profile)
            ?? throw new IOException("Node.js is required but no associated frontend was found.") : null;
        var toolchain = clientFolder is not null
            ? await trace.MeasureAsync("Local toolchain validation", () => FastToolchainHashAsync(profile, clientFolder, ct), "Checks actual SDK, Node, npm and environment identity.")
            : (await _runner.RunCheckedAsync(EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe"),
                "--version", profile.SourceFolder, ct)).Output.Trim();
        current = current with { ConfigurationHash = FastDigest(new { toolchain, profile.SourceFolder,
            profile.ApiProjectPath, profile.TargetFrameworkMajor, profile.RequiresNode, profile.DependencyResolutionMode,
            profile.DeploymentRepositoryFolder, profile.LocalBuildConfiguration, profile.DirectCheckoutBuild,
            Fingerprint = "V345-local-v1" }) };
        string FrontendOutputEvidence()
        {
            if (clientFolder is null) return "";
            var folder = ResolveFrontendOutputFolder(clientFolder, profile);
            if (folder is null || !Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any()) return "";
            DeploymentPathSafety.RequirePlainTree(folder);
            return FastDigest(new { Path = Path.GetFullPath(folder), Hash = HashDirectory(folder) });
        }
        var previous = trace.Measure("Read previous build state", () => ReadSmartState(profile), "Loads the last successful change-aware state.");
        if (previous is not null && (previous.FingerprintSchemaVersion != CurrentFingerprintSchemaVersion
            || string.IsNullOrWhiteSpace(previous.ConfigurationHash)))
        {
            _runner.Report("[LOCAL][FINGERPRINT] Old/incomplete input coverage cannot justify build skips; validate and rebuild with policy V3.");
            previous = null;
        }
        var configurationChanged = previous is null
            || !string.Equals(current.ConfigurationHash, previous.ConfigurationHash, StringComparison.Ordinal);
        var frontendChanged = previous is null || !string.Equals(current.FrontendHash, previous.FrontendHash, StringComparison.Ordinal);
        var backendChanged = previous is null || configurationChanged
            || !string.Equals(current.BackendHash, previous.BackendHash, StringComparison.Ordinal)
            || !string.Equals(current.MigrationHash, previous.MigrationHash, StringComparison.Ordinal);
        var dependenciesChanged = previous is null || configurationChanged
            || !string.Equals(current.DependencyHash, previous.DependencyHash, StringComparison.Ordinal)
            || !string.Equals(current.BackendDependencyHash, previous.BackendDependencyHash, StringComparison.Ordinal);
        // Unknown backend-side scripts/config may also feed the frontend build.
        // Rebuild both components on any such input change instead of silently
        // trusting an unchanged ClientApp-only hash.
        var frontendOutput = FrontendOutputEvidence();
        var independent = clientFolder is not null && HasIndependentLocalFrontend(profile, clientFolder);
        var frontendWorkRequired = frontendChanged || dependenciesChanged || (backendChanged && !independent) ||
            (clientFolder is not null && (string.IsNullOrWhiteSpace(frontendOutput) ||
                !string.Equals(frontendOutput, previous?.FrontendOutputHash, StringComparison.Ordinal)));
        _runner.Report($"[LOCAL] Frontend changed: {frontendChanged}; Backend changed: {backendChanged}; Dependencies changed: {dependenciesChanged}");

        var projectOwnsFrontend = clientFolder is not null && HasProjectOwnedLocalFrontend(profile);
        if (clientFolder is not null && !projectOwnsFrontend)
        {
            var npm = EnvironmentService.ResolveExecutable("npm.cmd", @"C:\Program Files\nodejs\npm.cmd");
            var dependencyKey = await FrontendToolchainKeyAsync(clientFolder, npm, ct);
            var installed = await EnsureLockedFrontendDependenciesAsync(profile, clientFolder, npm, dependencyKey,
                trace, ct);
            frontendWorkRequired |= installed;
            if (frontendWorkRequired)
            {
                var build = await trace.MeasureAsync("Frontend incremental build",
                    () => _runner.RunAsync(npm, "run build --loglevel=error", clientFolder, ct),
                    "One frontend owner: GWD builds the project script; MSBuild receives SkipClientBuild=true.");
                if (build.ExitCode != 0 && !installed && LooksLikeMissingBuildTool(build))
                {
                    await RepairFrontendDependenciesAsync(npm, clientFolder, profile, ct);
                    WriteNpmDependencyReceipt(profile, clientFolder, dependencyKey);
                    build = await trace.MeasureAsync("Frontend build retry",
                        () => _runner.RunAsync(npm, "run build --loglevel=error", clientFolder, ct),
                        "One bounded retry after locked dependency repair.");
                }
                if (build.ExitCode != 0) ThrowBuildFailure(npm, build);
            }
            else trace.AddSkipped("Frontend build", "Inputs, toolchain, locked dependency receipt and frontend output bytes match.");
        }
        else
        {
            trace.AddSkipped("GWD frontend build", projectOwnsFrontend ? "The MSBuild target owns the frontend." : "No Node frontend declared.");
        }

        // Always invoke MSBuild. Fingerprint equality does not prove that the
        // required compiler outputs still exist or that the compiler cache is valid.
        {
            var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
            var buildArguments = $"build \"{profile.ApiProjectPath}\" -c {profile.LocalBuildConfiguration}" +
                BuildRestoreProperties(profile) + (clientFolder is not null && !projectOwnsFrontend ? " -p:SkipClientBuild=true" : "") +
                " --verbosity minimal";
            // Direct checkout does not get the synchronizer's updated-input
            // timestamps. A changed content fingerprint must defeat stale MSBuild
            // timestamp-based incremental results (even if length/time match).
            if (directInputs is not null && RequiresForcedLocalBuild(profile, current.ConfigurationHash, directInputs))
            {
                _runner.Report("[LOCAL] Compiler timestamp proof is incomplete, an input was deleted or its content changed without a fresh timestamp. Force MSBuild rebuild.");
                buildArguments += " --no-incremental";
            }
            await trace.MeasureAsync("dotnet incremental build", async () =>
            {
                ct.ThrowIfCancellationRequested();
                var first = await _runner.RunAsync(dotnet, buildArguments, profile.SourceFolder, ct);
                ct.ThrowIfCancellationRequested();
                if (first.ExitCode == 0) return;

                var diagnostic = first.Error + "\r\n" + first.Output;
                if (!IsStaleStaticWebAssetFailure(diagnostic))
                    throw new InvalidOperationException($"{dotnet} exited with code {first.ExitCode}.\r\n{diagnostic}");

                var removed = RemoveStaleStaticWebAssetMetadata(profile, profile.LocalBuildConfiguration, ct);
                if (removed == 0)
                    throw new InvalidOperationException($"Static Web Assets failed and no repairable generated SDK metadata was found. Build was not repeated.\r\n{diagnostic}");
                _runner.Report($"[STATIC-ASSETS] Repaired {removed} selected-project SDK metadata file(s); one legacy incremental build retry. Source, node_modules, bin, and NuGet restore state were preserved.");
                ct.ThrowIfCancellationRequested();
                var retry = await _runner.RunAsync(dotnet, buildArguments + " --no-restore", profile.SourceFolder, ct);
                ct.ThrowIfCancellationRequested();
                if (retry.ExitCode != 0)
                    throw new InvalidOperationException($"Static Web Assets repair was attempted once during Fast Local Test, but dotnet build still failed with code {retry.ExitCode}.\r\n{retry.Error}\r\n{retry.Output}");
                _runner.Report("[STATIC-ASSETS] Fast Local Test recovery build succeeded.");
            }, "MSBuild incremental build; repairs stale generated Static Web Assets metadata and retries once when required. dotnet publish is intentionally not used.");
        }
        trace.AddSkipped("dotnet publish", "Fast Local Test never publishes.");
        trace.AddSkipped("IIS activation", "Fast Local Test does not modify IIS.");
        trace.AddSkipped("Rollback preparation", "No hosted files were changed.");
        var finalFrontendOutput = FrontendOutputEvidence();
        if (clientFolder is not null && !projectOwnsFrontend && string.IsNullOrWhiteSpace(finalFrontendOutput))
            throw new IOException("Frontend build output is missing or empty.");
        LocalCompilerInput[]? finalDirectInputs = null;
        if (directInputs is not null)
        {
            finalDirectInputs = trace.Measure("Direct checkout final SHA256", () => CaptureLocalInputs(profile.SourceFolder, ct),
                "Rejects mutations of inventoried source inputs during compilation.");
            RequireUnchangedLocalInputs(profile.SourceFolder, directInputs, finalDirectInputs);
            var finalInventory = finalDirectInputs.ToDictionary(x => x.Path, x => x.Sha256, StringComparer.OrdinalIgnoreCase);
            current = ComputeSmartStateFromInventory(profile, verifiedSourceFiles: finalInventory) with { ConfigurationHash = current.ConfigurationHash };
        }
        var finalState = current with { CreatedAtUtc = DateTime.UtcNow,
            DependenciesValidated = true, FrontendOutputHash = finalFrontendOutput };
        if (finalDirectInputs is not null) WriteLocalCompilerReceipt(profile, finalState.ConfigurationHash, finalDirectInputs, finalState.CreatedAtUtc);
        trace.Measure("Write local build state", () => CommitPersistentSmartState(profile, finalState), "Commits fingerprints only after all required local builds succeed.");
        WriteSmartState(output, finalState);
        _runner.Report("[LOCAL] Fast Local Test completed successfully. Source compiled as required; no deployment was performed.");
    }

    private static (bool Ok, string Detail) CheckFrontendDependenciesFast(string clientFolder)
    {
        var nodeModules = Path.Combine(clientFolder, "node_modules");
        if (!Directory.Exists(nodeModules))
            return (false, "node_modules is missing.");

        var missingBins = DetectBuildCommandBinaries(clientFolder)
            .Where(command => !LocalNpmBinaryExists(clientFolder, command))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missingBins.Length > 0)
            return (false, "Missing local build executable(s): " + string.Join(", ", missingBins));

        return (true, "Fast check passed; node_modules and required local build executables are present. npm ls was skipped.");
    }

    private async Task<(bool Ok, string Detail)> CheckFrontendDependenciesAsync(string npm, string clientFolder, CancellationToken ct)
    {
        var nodeModules = Path.Combine(clientFolder, "node_modules");
        if (!Directory.Exists(nodeModules))
            return (false, "node_modules is missing.");

        var missingBins = DetectBuildCommandBinaries(clientFolder)
            .Where(command => !LocalNpmBinaryExists(clientFolder, command))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (missingBins.Length > 0)
            return (false, "Missing local build executable(s): " + string.Join(", ", missingBins));

        var ls = await _runner.RunAsync(npm, "ls --depth=0 --loglevel=error", clientFolder, ct);
        if (ls.ExitCode != 0)
            return (false, "npm reports an incomplete/invalid top-level dependency tree.");

        return (true, "node_modules and the package dependency tree are healthy.");
    }

    private async Task RepairFrontendDependenciesAsync(string npm, string clientFolder, DeploymentProfile profile, CancellationToken ct)
    {
        var cache = GetFastCachePaths(profile).NpmCache;
        Directory.CreateDirectory(cache);
        var mode = NormalizeDependencyMode(profile.DependencyResolutionMode);
        var command = File.Exists(Path.Combine(clientFolder, "package-lock.json")) ||
            File.Exists(Path.Combine(clientFolder, "npm-shrinkwrap.json")) ? "ci" : "install";
        DeploymentPathSafety.Normalize(Path.Combine(clientFolder, "node_modules"));
        var portfolioLock = command == "ci" ? PortfolioInstallIdentity(clientFolder) : null;
        var arguments = BuildNpmInstallArguments(mode, cache, command, ignoreScripts: false);
        if (command == "ci") arguments += " --include=dev --include=optional --include=peer";
        if (mode == "Offline Only")
        {
            _runner.Report($"[FRONTEND] Frontend Strategy: Offline Only. Shared npm cache: {cache}");
            _runner.Report("[FRONTEND] npm network access: DISABLED (--offline).");
            try
            {
                await _runner.RunCheckedAsync(npm, arguments, clientFolder, ct, TimeSpan.FromMinutes(2));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (LooksLikeBrokenNativeFrontendBinary(ex.ToString()))
                {
                    await RepairBrokenEsbuildAndRetryAsync(npm, arguments, clientFolder, ct, TimeSpan.FromMinutes(2));
                    _runner.Report("[FRONTEND] npm dependency restore/repair completed after native esbuild repair.");
                    return;
                }
                throw new InvalidOperationException("Offline frontend dependency restore failed. Required npm packages are not present in the shared local repository/cache. No Internet fallback was attempted. " + ex.Message, ex);
            }
        }
        else
        {
            _runner.Report(mode == "Hybrid"
                ? "[FRONTEND] Hybrid npm: local repository/system cache first; Internet registry fallback enabled."
                : mode=="Neutral" ? "[FRONTEND] Neutral npm: project/toolchain configuration; no GWD cache or network policy override."
                : "[FRONTEND] Online npm: standard Internet registry resolution; offline flags are disabled.");
            try
            {
                await _runner.RunCheckedAsync(npm, arguments, clientFolder, ct);
            }
            catch (Exception ex) when (mode == "Hybrid" && ex is not OperationCanceledException)
            {
                if (LooksLikeBrokenNativeFrontendBinary(ex.ToString()))
                {
                    await RepairBrokenEsbuildAndRetryAsync(npm, arguments, clientFolder, ct, null);
                    _runner.Report("[FRONTEND] npm dependency restore/repair completed after native esbuild repair.");
                    return;
                }
                if (LooksLikeNodeOutOfMemory(ex.ToString()))
                    throw new InvalidOperationException("Frontend dependency processing ran out of Node.js memory while using the adaptive, system-safe heap limit. Close other memory-heavy applications and retry. This is not an Internet/cache dependency failure.", ex);
                throw new InvalidOperationException("Hybrid dependency resolution exhausted local caches and the online registry fallback failed. Check Internet/registry access and the requested package version. " + ex.Message, ex);
            }
            catch (Exception ex) when ((mode is "Online" or "Neutral") && ex is not OperationCanceledException && LooksLikeBrokenNativeFrontendBinary(ex.ToString()))
            {
                await RepairBrokenEsbuildAndRetryAsync(npm, arguments, clientFolder, ct, null);
                _runner.Report("[FRONTEND] npm dependency restore/repair completed after native esbuild repair.");
                return;
            }
        }
        // Only a successful clean install can supply the project's lock receipt.
        if (portfolioLock != null && portfolioLock == PortfolioInstallIdentity(clientFolder))
        {
            try
            {
                var modules = Path.Combine(clientFolder, "node_modules");
                if ((File.GetAttributes(modules) & FileAttributes.ReparsePoint) == 0 &&
                    File.Exists(Path.Combine(modules, "typescript", "bin", "tsc")) &&
                    File.Exists(Path.Combine(modules, "vite", "package.json")) &&
                    File.Exists(Path.Combine(modules, "esbuild", "package.json")))
                {
                    using (var receipt = new FileStream(Path.Combine(modules, ".portfolio-lock"),
                        FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        receipt.Write(System.Text.Encoding.ASCII.GetBytes(portfolioLock));
                    _runner.Report("[FRONTEND] Portfolio lock receipt created after npm ci.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _runner.Report("[FRONTEND] Portfolio receipt unavailable; project will validate dependencies.");
            }
        }
        _runner.Report("[FRONTEND] npm dependency restore/repair completed.");
    }

    private static string? PortfolioInstallIdentity(string folder)
    {
        try
        {
            if (File.Exists(Path.Combine(folder, "npm-shrinkwrap.json"))) return null;
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "package.json")));
            var root = manifest.RootElement;
            // Portfolio refuses a lock-only receipt for overrides and workspaces.
            if (root.TryGetProperty("overrides", out _) || root.TryGetProperty("workspaces", out _) ||
                !root.TryGetProperty("name", out var name) || name.GetString() != "@nsp/portfolio-module" ||
                !root.TryGetProperty("scripts", out var scripts) ||
                !scripts.TryGetProperty("build", out var build) || build.GetString() != "node build/build.mjs")
                return null;
            var script = File.ReadAllText(Path.Combine(folder, "build", "build.mjs"));
            if (!script.Contains("node_modules/.portfolio-lock", StringComparison.Ordinal) ||
                !script.Contains("fs.writeFileSync(installed,lockHash)", StringComparison.Ordinal)) return null;
            return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(
                Path.Combine(folder, "package-lock.json")))).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task RepairBrokenEsbuildAndRetryAsync(string npm, string arguments, string clientFolder, CancellationToken ct, TimeSpan? timeout)
    {
        _runner.Report("[FRONTEND] Broken/incompatible esbuild native binary detected (EFTYPE/ENOEXEC). Removing only esbuild packages from the stable workspace and retrying npm once.");
        var nodeModules = Path.Combine(clientFolder, "node_modules");
        foreach (var folder in new[] { Path.Combine(nodeModules, "esbuild"), Path.Combine(nodeModules, "@esbuild") })
        {
            if (!Directory.Exists(folder)) continue;
            try
            {
                DeploymentPathSafety.RequirePlainTree(folder);
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception cleanupEx) { throw new InvalidOperationException("Could not remove the broken esbuild package from the stable workspace: " + folder + ". " + cleanupEx.Message, cleanupEx); }
        }
        try { await _runner.RunCheckedAsync(npm, arguments, clientFolder, ct, timeout); }
        catch (Exception retryEx) when (retryEx is not OperationCanceledException) { throw new InvalidOperationException("Automatic esbuild native-binary repair was attempted once, but npm still failed. The source folder was not modified; review Diagnostics for the retry output. " + retryEx.Message, retryEx); }
    }

    private static string BuildNpmInstallArguments(string mode, string cache, string command, bool ignoreScripts)
    {
        mode = NormalizeDependencyMode(mode);
        // Let npm schedule dependency scripts normally for locked installs.
        // Preserve explicit script policy for repairs and unlocked installs.
        var scriptOption = ignoreScripts ? " --ignore-scripts" :
            command == "ci" ? string.Empty : " --foreground-scripts";
        return mode switch
        {
            "Offline Only" => $"{command} --offline --cache \"{cache}\" --no-audit --no-fund{scriptOption} --loglevel=error",
            "Hybrid" => $"{command} --prefer-offline --cache \"{cache}\" --no-audit --no-fund{scriptOption} --loglevel=error",
            _ => $"{command} --no-audit --no-fund{scriptOption} --loglevel=error"
        };
    }

    private static string NormalizeDependencyMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return "Hybrid";
        if (string.Equals(mode, "Neutral", StringComparison.OrdinalIgnoreCase)) return "Neutral";
        if (string.Equals(mode, "Offline Only", StringComparison.OrdinalIgnoreCase)) return "Offline Only";
        if (string.Equals(mode, "Hybrid", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "Local First", StringComparison.OrdinalIgnoreCase)) return "Hybrid";
        if (string.Equals(mode, "Online", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "Online / Normal", StringComparison.OrdinalIgnoreCase)) return "Online";
        return "Offline Only";
    }

    private static bool IsOfflineOnly(DeploymentProfile profile) => NormalizeDependencyMode(profile.DependencyResolutionMode) == "Offline Only";

    public sealed record OfflinePackageValidation(bool Ok, string Detail);
    private sealed record OfflinePaths(string Root, string NugetPackages, string NugetFeed, string Config, string NpmCache, string Metadata);

    private static OfflinePaths GetOfflinePaths(DeploymentProfile profile)
    {
        var repository = string.IsNullOrWhiteSpace(profile.DeploymentRepositoryFolder) ? profile.InstallerCacheFolder : profile.DeploymentRepositoryFolder;
        var projectKey = SanitizeFolderName(string.IsNullOrWhiteSpace(profile.ApplicationName) ? "default-project" : profile.ApplicationName);
        var metadataRoot = Path.Combine(repository, "Projects", projectKey);
        return new OfflinePaths(repository, Path.Combine(repository, "NuGet", "packages"), Path.Combine(repository, "NuGet", "feed"), Path.Combine(repository, "Config", "NuGet.Offline.config"), Path.Combine(repository, "Node", "npm-cache"), Path.Combine(metadataRoot, "offline-package.json"));
    }

    private static OfflinePaths GetOfflinePathsForSource(string anyPathInsideSource)
    {
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GenericWebDeploymentManager", "Repository");
        return new OfflinePaths(fallback, Path.Combine(fallback, "NuGet", "packages"), Path.Combine(fallback, "NuGet", "feed"), Path.Combine(fallback, "Config", "NuGet.Offline.config"), Path.Combine(fallback, "Node", "npm-cache"), Path.Combine(fallback, "Projects", "legacy", "offline-package.json"));
    }

    private static string BuildSourceRestoreArguments(DeploymentProfile profile, string packages, string? config, bool offlineOnly)
    {
        if (offlineOnly && string.IsNullOrWhiteSpace(config))
            throw new InvalidOperationException("Offline restore requires an explicit local-only NuGet configuration.");
        var configuration = profile.BuildMode == "Fast Local Test" ? profile.LocalBuildConfiguration : "Release";
        if (configuration is not ("Debug" or "Release")) throw new IOException("Unsupported build configuration.");
        if(!offlineOnly && NormalizeDependencyMode(profile.DependencyResolutionMode)=="Neutral")
        {
            if(!string.IsNullOrWhiteSpace(config))throw new InvalidOperationException("Neutral restore cannot inject a GWD NuGet configuration.");
            return $"restore \"{profile.ApiProjectPath}\" -p:Configuration={configuration} -p:SkipClientBuild=true --verbosity minimal";
        }
        var args = $"restore \"{profile.ApiProjectPath}\" --packages \"{packages}\" -p:Configuration={configuration} -p:SkipClientBuild=true --verbosity minimal";
        if (!string.IsNullOrWhiteSpace(config)) args += $" --configfile \"{config}\"";
        if (offlineOnly) args += " --no-http-cache";
        return args;
    }

    private static void WriteNugetConfigIfChanged(string path, IReadOnlyList<string> lines)
    {
        // Preserve the timestamp of an unchanged configuration so repeated
        // restores can use NuGet's own input-graph/no-op checks. Do not infer
        // package validity from this file, timestamps or a cached receipt.
        path = Path.GetFullPath(path);
        DeploymentPathSafety.Normalize(path);
        var content = new System.Text.UTF8Encoding(false).GetBytes(string.Join(Environment.NewLine, lines) + Environment.NewLine);
        if (File.Exists(path))
        {
            var info = new FileInfo(path);
            if (info.Length == content.LongLength && File.ReadAllBytes(path).AsSpan().SequenceEqual(content))
                return;
        }
        // Never expose a partially written configuration to concurrent restores.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static string WriteNugetConfig(DeploymentProfile profile, bool offlineOnly)
    {
        var paths = GetOfflinePaths(profile);
        Directory.CreateDirectory(paths.Root);
        Directory.CreateDirectory(paths.NugetPackages);
        Directory.CreateDirectory(paths.NugetFeed);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.Config)!);
        Directory.CreateDirectory(Path.GetDirectoryName(paths.Metadata)!);
        var configPath = offlineOnly ? paths.Config : Path.Combine(Path.GetDirectoryName(paths.Config)!, "NuGet.LocalFirst.config");
        WriteNugetConfigIfChanged(configPath, BuildNugetConfigLines(profile, offlineOnly));
        return configPath;
    }

    // The Fast planner hashes the same effective config bytes without
    // creating a config or starting a restore during the decision.
    private static IReadOnlyList<string> BuildNugetConfigLines(DeploymentProfile profile, bool offlineOnly)
    {
        var paths = GetOfflinePaths(profile);
        var escPackages = System.Security.SecurityElement.Escape(paths.NugetPackages) ?? paths.NugetPackages;
        var escFeed = System.Security.SecurityElement.Escape(paths.NugetFeed) ?? paths.NugetFeed;
        var systemPackages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var fallbackCaches = new[] { Environment.GetEnvironmentVariable("NUGET_PACKAGES"), systemPackages }
            .OfType<string>().Where(path => Path.IsPathFullyQualified(path) && Directory.Exists(path) && !PathsEqual(path, paths.NugetPackages))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var lines = new List<string>
        {
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>",
            "<configuration>",
            "  <config>",
            $"    <add key=\"globalPackagesFolder\" value=\"{escPackages}\" />",
            "  </config>"
        };
        if (fallbackCaches.Length > 0)
        {
            lines.Add("  <fallbackPackageFolders>");
            for (var index = 0; index < fallbackCaches.Length; index++)
                lines.Add($"    <add key=\"Prepared cache {index + 1}\" value=\"{System.Security.SecurityElement.Escape(fallbackCaches[index])}\" />");
            lines.Add("  </fallbackPackageFolders>");
        }
        lines.Add("  <packageSources>");
        lines.Add("    <clear />");
        lines.Add($"    <add key=\"DeploymentManager Local\" value=\"{escFeed}\" />");
        if (!offlineOnly) lines.Add("    <add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" protocolVersion=\"3\" />");
        lines.Add("  </packageSources>");
        lines.Add("</configuration>");
        lines.Add(string.Empty);
        return lines;
    }

    private static void WriteOfflineNugetConfig(OfflinePaths paths)
    {
        // Kept for legacy call sites; profile-aware configuration is generated by WriteNugetConfig.
        Directory.CreateDirectory(paths.Root);
        Directory.CreateDirectory(paths.NugetPackages);
        Directory.CreateDirectory(paths.NugetFeed);
    }

    private void ReportDependencyCheck(DeploymentProfile profile)
    {
        try
        {
            var paths = GetOfflinePaths(profile);
            var mode = NormalizeDependencyMode(profile.DependencyResolutionMode);
            _runner.Report("[DEPENDENCY]");
            _runner.Report($"Mode: {mode}");
            if(mode=="Neutral")
            {
                _runner.Report("GWD offline repository override: skipped; project/toolchain configuration controls restore.");
                return;
            }
            if (mode == "Online")
            {
                _runner.Report("Offline Repository: Skipped");
                _runner.Report("NPM Source: Internet");
                return;
            }
            if (mode == "Offline Only") _runner.Report("Cache Validation Started");
            else _runner.Report("Resolution: Local Repository -> System Cache -> Internet Registry");
            _runner.Report($"[DEPENDENCY-CHECK] Repository: {paths.Root}");
            _runner.Report($"[DEPENDENCY-CHECK] Mode: {mode}");
            if (File.Exists(profile.ApiProjectPath))
            {
                var doc = System.Xml.Linq.XDocument.Load(profile.ApiProjectPath);
                foreach (var pr in doc.Descendants().Where(x => x.Name.LocalName == "PackageReference"))
                {
                    var name = pr.Attribute("Include")?.Value ?? pr.Attribute("Update")?.Value;
                    var version = pr.Attribute("Version")?.Value ?? pr.Elements().FirstOrDefault(x => x.Name.LocalName == "Version")?.Value;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version)) continue;
                    var local = Directory.Exists(Path.Combine(paths.NugetPackages, name.ToLowerInvariant(), version.ToLowerInvariant()));
                    var system = Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", name.ToLowerInvariant(), version.ToLowerInvariant()));
                    var status = local ? "LOCAL" : system ? "SYSTEM CACHE" : profile.OfflineBuild ? "MISSING" : "ONLINE REQUIRED";
                    _runner.Report($"[DEPENDENCY-CHECK] [{status}] NuGet {name} {version}");
                }
            }
        }
        catch (Exception ex) { _runner.Report("[DEPENDENCY-CHECK] Scanner warning: " + ex.Message); }
    }

    private void CollectNugetPackagesIntoLocalFeed(OfflinePaths paths)
    {
        Directory.CreateDirectory(paths.NugetFeed);
        var roots = new[]
        {
            paths.NugetPackages,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages")
        }.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);

        var copied = 0;
        foreach (var root in roots)
        {
            foreach (var file in Directory.EnumerateFiles(root, "*.nupkg", SearchOption.AllDirectories))
            {
                try
                {
                    var destination = Path.Combine(paths.NugetFeed, Path.GetFileName(file));
                    if (!File.Exists(destination) || new FileInfo(destination).Length != new FileInfo(file).Length)
                    {
                        File.Copy(file, destination, true);
                        copied++;
                    }
                }
                catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Copy NuGet archive into local feed: " + file); } catch { } }
            }
        }
        _runner.Report($"[OFFLINE-PREP] NuGet local feed synchronized. New/updated package archives: {copied}; feed: {paths.NugetFeed}");
    }

    private async Task<CommandResult> PopulateNpmOfflineCacheFromCleanInstallAsync(string npm, string client, string cache, CancellationToken ct)
    {
        Directory.CreateDirectory(cache);
        var temp = Path.Combine(Path.GetTempPath(), "GenericWebDeploymentManager", "npm-offline-prep", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            foreach (var name in new[] { "package.json", "package-lock.json", "npm-shrinkwrap.json", ".npmrc" })
            {
                var source = Path.Combine(client, name);
                if (File.Exists(source)) File.Copy(source, Path.Combine(temp, name), true);
            }
            if (!File.Exists(Path.Combine(temp, "package.json")))
                return new CommandResult(-1, "", "package.json is missing from the detected frontend folder.");

            var hasLock = File.Exists(Path.Combine(temp, "package-lock.json")) || File.Exists(Path.Combine(temp, "npm-shrinkwrap.json"));
            var command = hasLock ? "ci" : "install";
            _runner.Report($"[OFFLINE-PREP] Populating npm cache from a CLEAN temporary {command}. Existing source node_modules will not be trusted.");
            return await _runner.RunAsync(npm,
                $"{command} --cache \"{cache}\" --prefer-online --no-audit --no-fund --ignore-scripts --loglevel=error",
                temp, ct, TimeSpan.FromMinutes(10));
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Cleanup temporary npm online-prep folder"); } catch { } }
        }
    }

    private async Task<CommandResult> ValidateNpmOfflineCacheFromCleanInstallAsync(string npm, string client, string cache, CancellationToken ct)
    {
        var temp = Path.Combine(Path.GetTempPath(), "GenericWebDeploymentManager", "npm-offline-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            foreach (var name in new[] { "package.json", "package-lock.json", "npm-shrinkwrap.json", ".npmrc" })
            {
                var source = Path.Combine(client, name);
                if (File.Exists(source)) File.Copy(source, Path.Combine(temp, name), true);
            }
            if (!File.Exists(Path.Combine(temp, "package.json")))
                return new CommandResult(-1, "", "package.json is missing from the detected frontend folder.");

            var hasLock = File.Exists(Path.Combine(temp, "package-lock.json")) || File.Exists(Path.Combine(temp, "npm-shrinkwrap.json"));
            var command = hasLock ? "ci" : "install";
            _runner.Report($"[OFFLINE-TEST] Verifying npm cache with a CLEAN temporary {command} and --offline. No source node_modules reuse.");
            return await _runner.RunAsync(npm,
                BuildNpmInstallArguments("Offline Only", cache, command, ignoreScripts: true),
                temp, ct, TimeSpan.FromMinutes(5));
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Cleanup temporary npm offline-test folder"); } catch { } }
        }
    }

    public async Task<OfflinePackageValidation> PrepareOfflinePackageAsync(DeploymentProfile profile, CancellationToken ct = default)
    {
        ReadProtection().ApplyOperationPolicy(profile);
        ProjectStorage.Validate(profile);
        if (NormalizeDependencyMode(profile.DependencyResolutionMode) == "Online")
            return new(true, "Online mode: offline repository preparation skipped.");
        if (NormalizeDependencyMode(profile.DependencyResolutionMode) == "Neutral")
            return new(false, "Neutral uses project-defined dependency settings; choose an explicit cache policy to prepare an offline repository.");
        if (profile.BuildMode == "Prepared IIS Publish") return new(true, "Prepared publish mode does not require source dependency caches.");
        if (!File.Exists(profile.ApiProjectPath)) return new(false, "ASP.NET Core project was not detected.");
        var paths = GetOfflinePaths(profile);
        var onlineConfig = WriteNugetConfig(profile, offlineOnly: false);
        var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
        _runner.Report("[OFFLINE-PREP] Preparing reusable dependency cache in the selected Deployment Repository.");
        _runner.Report($"[OFFLINE-PREP] Root: {paths.Root}");
        _runner.Report("[ONLINE-ONCE] Synchronizing missing .NET packages into the shared local repository. Internet may be used for missing packages only.");
        await _runner.RunCheckedAsync(dotnet,
            BuildSourceRestoreArguments(profile, paths.NugetPackages, onlineConfig, offlineOnly: false),
            profile.SourceFolder, ct);
        CollectNugetPackagesIntoLocalFeed(paths);

        if (profile.RequiresNode)
        {
            var client = FindClientFolder(profile) ?? throw new InvalidOperationException("Node frontend was detected but package.json was not found.");
            var npm = EnvironmentService.ResolveExecutable("npm.cmd", @"C:\Program Files\nodejs\npm.cmd");
            Directory.CreateDirectory(paths.NpmCache);
            _runner.Report($"[ONLINE-ONCE] Synchronizing COMPLETE npm cache in shared repository: {paths.NpmCache}");
            var npmPrep = await PopulateNpmOfflineCacheFromCleanInstallAsync(npm, client, paths.NpmCache, ct);
            if (npmPrep.ExitCode != 0)
                return new(false, "Online npm cache preparation failed. " + npmPrep.Error);
        }

        var validation = await ValidateOfflinePackageCoreAsync(profile, ct);
        if (validation.Ok)
        {
            var metadata = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                application = profile.ApplicationName,
                apiProject = Path.GetRelativePath(profile.SourceFolder, profile.ApiProjectPath),
                targetFramework = profile.TargetFrameworkMajor,
                frontend = profile.RequiresNode,
                preparedAtUtc = DateTime.UtcNow
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(paths.Metadata, metadata);
        }
        return validation;
    }

    public async Task<OfflinePackageValidation> ValidateOfflinePackageAsync(DeploymentProfile profile, CancellationToken ct = default)
    {
        ReadProtection().ApplyOperationPolicy(profile);
        if (!IsOfflineOnly(profile))
            return new(false, $"Offline readiness validation was skipped because Dependency Mode is {NormalizeDependencyMode(profile.DependencyResolutionMode)}.");
        return await ValidateOfflinePackageCoreAsync(profile, ct);
    }

    private async Task<OfflinePackageValidation> ValidateOfflinePackageCoreAsync(DeploymentProfile profile, CancellationToken ct)
    {
        if (profile.BuildMode == "Prepared IIS Publish") return new(true, "Prepared publish folder is available; source build is skipped.");
        if (!File.Exists(profile.ApiProjectPath)) return new(false, "ASP.NET Core project file is missing.");
        var paths = GetOfflinePaths(profile);
        try
        {
            var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
            _runner.Report("[OFFLINE] .NET Restore: OFFLINE validation");
            _runner.Report($"[OFFLINE] NuGet Sources: local-only config {paths.Config}");
            var restore = await _runner.RunAsync(dotnet,
                BuildProjectRestoreArguments(profile, offlineOnly: true),
                profile.SourceFolder, ct, TimeSpan.FromMinutes(2));
            if (restore.ExitCode != 0)
                return new(false, "Offline dependency restore failed. One or more required NuGet packages/versions are unavailable in the local cache. Internet NuGet is disabled. " + restore.Error);

            if (profile.RequiresNode)
            {
                var client = FindClientFolder(profile);
                if (client is null) return new(false, "Frontend was detected but package.json is missing.");
                var npm = EnvironmentService.ResolveExecutable("npm.cmd", @"C:\Program Files\nodejs\npm.cmd");
                if (!Directory.Exists(paths.NpmCache)) return new(false, "Frontend npm offline cache is missing: " + paths.NpmCache);
                var install = await ValidateNpmOfflineCacheFromCleanInstallAsync(npm, client, paths.NpmCache, ct);
                if (install.ExitCode != 0)
                    return new(false, "Offline frontend dependency validation failed from a clean temporary install. Required npm packages are unavailable in the local cache. Internet npm is disabled. " + install.Error);
            }
            return new(true, $"Offline Package: READY. Local dependency root: {paths.Root}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new(false, ex.Message);
        }
    }

    private static IReadOnlyList<string> DetectBuildCommandBinaries(string clientFolder)
    {
        try
        {
            var packagePath = Path.Combine(clientFolder, "package.json");
            if (!File.Exists(packagePath)) return Array.Empty<string>();
            var root = JsonNode.Parse(File.ReadAllText(packagePath));
            var build = root?["scripts"]?["build"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(build)) return Array.Empty<string>();

            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "node", "npm", "npm.cmd", "npx", "npx.cmd", "cmd", "cmd.exe",
                "powershell", "powershell.exe", "pwsh", "echo", "set", "if", "call"
            };

            var commands = new List<string>();
            foreach (var segment in Regex.Split(build, @"\s*(?:&&|\|\||;)\s*"))
            {
                var trimmed = segment.Trim();
                if (trimmed.Length == 0) continue;
                var token = Regex.Match(trimmed, @"^[^\s]+").Value.Trim('"', '\'');
                if (string.IsNullOrWhiteSpace(token) || token.Contains('=') || skip.Contains(token)) continue;
                if (token.Contains('\\') || token.Contains('/')) continue;
                commands.Add(token);
            }
            return commands;
        }
        catch (Exception ex)
        {
            try { InternalDiagnostics.Record(ex, "Parse frontend package build commands"); } catch { }
            return Array.Empty<string>();
        }
    }

    private static bool LocalNpmBinaryExists(string clientFolder, string command)
    {
        var bin = Path.Combine(clientFolder, "node_modules", ".bin");
        return File.Exists(Path.Combine(bin, command + ".cmd"))
            || File.Exists(Path.Combine(bin, command + ".exe"))
            || File.Exists(Path.Combine(bin, command));
    }

    private static bool LooksLikeMissingBuildTool(CommandResult result)
    {
        var text = result.Output + "\n" + result.Error;
        return text.Contains("is not recognized as an internal or external command", StringComparison.OrdinalIgnoreCase)
            || text.Contains("command not found", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ENOENT", StringComparison.OrdinalIgnoreCase)
            || text.Contains("could not determine executable", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeNodeOutOfMemory(string text) =>
        text.Contains("heap out of memory", StringComparison.OrdinalIgnoreCase)
        || text.Contains("NewSpace::EnsureCurrentCapacity", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Allocation failed", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeBrokenNativeFrontendBinary(string text) =>
        (text.Contains("esbuild", StringComparison.OrdinalIgnoreCase) || text.Contains("rollup", StringComparison.OrdinalIgnoreCase))
        && (text.Contains("EFTYPE", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ENOEXEC", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not a valid Win32 application", StringComparison.OrdinalIgnoreCase));

    private static void ThrowBuildFailure(string npm, CommandResult build)
    {
        var detail = build.Error + "\r\n" + build.Output;
        if (LooksLikeNodeOutOfMemory(detail))
            throw new InvalidOperationException("Frontend build ran out of Node.js memory while using the adaptive, system-safe heap limit. Close other memory-heavy applications and retry.\r\n" + detail);
        throw new InvalidOperationException(
            $"{Path.GetFileName(npm)} frontend build exited with code {build.ExitCode}.\r\n" +
            "The detailed npm/TypeScript/Vite output is already in View Logs.\r\n" +
            build.Error + "\r\n" + build.Output);
    }

    public void ValidateStagedApplication(DeploymentProfile profile, string stage, CancellationToken ct = default)
    {
        if (_browserActivation is not null) RequireCurrentBrowserRelease(profile, stage, staging: true, ct);
        else if (_classicActivation is not null) RequireCurrentClassicRelease(profile, stage, staging: true, ct);
        else if (profile.BuildMode == "Prepared IIS Publish")
        {
            var result = ValidatePreparedPublish(stage);
            if (!result.Ok) throw new IOException(result.Detail);
        }
        else
        {
            _ = PublishedWebApplication.Inspect(stage);
            if (profile.RequiresNode && !Directory.EnumerateFiles(Path.Combine(stage, "wwwroot"), "*", SearchOption.AllDirectories).Any())
                throw new IOException("Published frontend files are missing.");
        }
    }

    public Task<string> ActivateStagingAsync(DeploymentProfile profile, string stagingFolder, CancellationToken ct = default)
        => ActivateStagingAsync(profile, stagingFolder, ct, approveExistingOverlay: null);

    public async Task<string> ActivateStagingAsync(DeploymentProfile profile, string stagingFolder, CancellationToken ct,
        Func<IReadOnlyList<string>, bool>? approveExistingOverlay)
    {
        if (!Directory.Exists(stagingFolder)) throw new DirectoryNotFoundException("Staging folder was not found: " + stagingFolder);
        if(File.Exists(Path.Combine(stagingFolder,TechnologyPackageOnlyMarker)))
            throw new IOException("Package-only output cannot be activated by the current IIS deployment engine.");
        await ValidateIisPreflightAsync(profile, ct);
        using var preparation = new ActivationPreparationTrace(_runner.Report, "ACTIVATION_PREP", "STAGED_VALIDATION");
        var browser = _browserActivation is not null||File.Exists(Path.Combine(stagingFolder,BrowserReleaseManifest));
        var classic = _classicActivation is not null||File.Exists(Path.Combine(stagingFolder,ClassicReleaseManifest));
        if(browser&&classic)throw new IOException("Mixed release contracts are not deployable.");
        if ((browser && _browserActivation is null) || (classic && _classicActivation is null))
            throw new IOException("Staged technology receipt does not belong to this operation.");
        ValidateStagedApplication(profile, stagingFolder, ct);
        if((!browser&&File.Exists(Path.Combine(profile.HostingRoot,BrowserReleaseManifest)))||
           (!classic&&File.Exists(Path.Combine(profile.HostingRoot,ClassicReleaseManifest))))
            throw new IOException("Technology switch from a verified target requires an explicit migration and recovery plan.");
        preparation.Next("STAGED_PAYLOAD_PROOF");
        // Validate the new staging payload and persistent paths before STOP.
        // Recovery never uses an incremental hosted baseline.
        if (_directSourcePublishProof is not null)
        {
            if (!PathsEqual(_directSourcePublishProof.Stage, stagingFolder))
                throw new IOException("Direct publish staging path differs from the current attempt.");
            VerifyDirectSourcePublishedPayload(profile, stagingFolder);
        }
        else if (_operationManifestDigest is not null)
            VerifyCurrentOperationPublishDisk(profile, stagingFolder);
        else VerifyServerHostedStagingIfDeclared(stagingFolder,profile);
        if(profile.BuildMode=="Prepared IIS Publish")ValidatePreparedRecoveryIntegrity(stagingFolder);
        preparation.Next("TARGET_AVAILABILITY");
        // A confirmed absent target must remain absent. Never fall through into
        // existing-target activation if an external IIS administrator creates it.
        if(_authorizedInitialTarget is not null && !_initialProvisionVerified)
        {
            await ProvisionInitialTargetAsync(profile,stagingFolder,browser,ct);
            // The creation boundary just obtained fresh reservation evidence.
            // Revalidate all binding/pool/path/listener evidence; only the
            // advisory reservation list may be reused within its short age.
            await ValidateIisPreflightAsync(profile,ct,allowCachedReservations:true);
        }
        else if(await GetSitePhysicalPathAsync(profile,ct) is null)
            throw new IOException("Target disappeared after preflight; a new explicit first-install attempt is required.");
        if(browser)await RequireBrowserTargetAsync(profile,ct);
        if(classic)await RequireClassicTargetAsync(profile,ct);
        preparation.Next("RECOVERY_STAGING_VALIDATION");
        if (_iisAttempt is { RequiresFullRedeploy: true })
        {
            if (profile.BuildMode is not ("Full IIS Deploy" or "Prepared IIS Publish"))
                throw new IOException("Recovery requires a complete staged release.");
            var validation = ValidatePreparedPublish(stagingFolder);
            if (!validation.Ok) throw new IOException("Recovery staging validation failed: " + validation.Detail);
            var integrity = VerifyActivatedDeployment(profile, stagingFolder);
            if (!integrity.Ok) throw new IOException("Recovery staging integrity failed: " + integrity.Detail);
            if (profile.BuildMode == "Prepared IIS Publish") ValidatePreparedRecoveryIntegrity(stagingFolder);
            if (!HasIncompletePayload(stagingFolder))
                throw new IOException("Recovery staging marker missing; incomplete or foreign output rejected.");
        }
        preparation.Next("PATH_AND_TREE_SAFETY");
        var target = ResolveActivePublishFolder(profile);
        var singleFolder = profile.DeploymentLayout == "Single Folder";
        var previousPayload = singleFolder ? target : await GetSitePhysicalPathAsync(profile, ct)
            ?? throw new IOException("Previous versioned site path could not be established.");
        var previousSite = profile.SnapshotForHealth();
        previousSite.HostingRoot = previousPayload;
        if (!singleFolder)
        {
            await RequireExclusivePhysicalTargetAsync(previousSite, ct);
            DeploymentPathSafety.RequireSeparate(previousPayload, stagingFolder);
        }
        DeploymentPathSafety.RequireApplicationDirectory(target);
        DeploymentPathSafety.RequirePlainTree(target);
        DeploymentPathSafety.RequirePlainTree(stagingFolder);
        DeploymentPathSafety.RequireSeparate(stagingFolder, target);
        foreach (var relative in profile.PreserveProductionFiles ?? Array.Empty<string>())
            if (!string.IsNullOrWhiteSpace(relative)) DeploymentPathSafety.RelativeFile(target, relative);
        preparation.Next("PUBLISH_PROOF");
        CaptureApplicationPublishProof(profile, stagingFolder, ct);
        if (_failedInitialStartupRecovery is not null && (browser || classic))
            throw new IOException("Initial startup retry requires the same modern application technology.");
        preparation.Next("TRANSFER_PLANNING");
        var minimal = UsesMinimalTransfer(profile) && (!_iisAttempt!.RequiresFullRedeploy ||
            _failedInitialStartupRecovery is not null || CanResumeMinimalTransfer(profile));
        var minimalPlan = minimal ? await PlanMinimalTransfer(profile, stagingFolder, ct, approveExistingOverlay) : null;
        preparation.Next("PERSISTENT_DATA_AND_BACKUP_POLICY");
        // A browser release has a complete immutable asset inventory; no server
        // data or application configuration may be overlaid into that inventory.
        var persistentDirectories = browser||classic||minimal ? Array.Empty<string>() : GetPersistentDirectories(profile, previousPayload);
        if (persistentDirectories.Length > 0 && singleFolder)
            RequireExplicitBackupForPersistentData(profile);
        var applicationBackupRequested = profile.CreateBackupBeforeDeployment;
        var rollback = applicationBackupRequested ? CreateUniqueRollbackFolder(profile) : null;
        if (rollback is not null)
        {
            DeploymentPathSafety.RequireSeparate(rollback, previousPayload);
            DeploymentPathSafety.RequireSeparate(rollback, target);
            DeploymentPathSafety.RequireSeparate(rollback, stagingFolder);
        }
        ValidatePersistentKeyring(profile, previousPayload, stagingFolder);
        preparation.Next("KEYRING_PREFLIGHT");
        if (!browser && !classic)
        {
            await PreflightSelectedKeyringAclAsync(profile, ct);
            if (PreserveExistingIisConfiguration(profile))
                await RequireExistingKeyringPoolProfileAsync(profile, ct);
        }
        preparation.Next("CAPACITY");
        // Only reserve space for actual copies. With application backup OFF,
        // do not inspect an unused backup volume or size the entire old release.
        var stagedBytes = minimalPlan is null ? DeploymentCapacityGuard.EstimateCopyBytes(stagingFolder, ct)
            : EstimateMinimalTransferBytes(profile, stagingFolder, minimalPlan, ct);
        var backupBytes = applicationBackupRequested && !_automaticRecoveryBackupForAttempt
            ? DeploymentCapacityGuard.EstimateCopyBytes(previousPayload, ct) : 0L;
        var rollbackReserve = !minimal && AutomaticRollbackEnabled && applicationBackupRequested
            ? (_automaticRecoveryBackupForAttempt ? DeploymentCapacityGuard.EstimateCopyBytes(previousPayload, ct) : backupBytes) : 0L;
        long preservedReserve = 0;
        foreach (var relative in persistentDirectories)
            preservedReserve = checked(preservedReserve + DeploymentCapacityGuard.EstimateCopyBytes(
                DeploymentPathSafety.RelativeFile(previousPayload, relative), ct));
        if (!classic && !minimal)
            foreach (var relative in profile.PreserveProductionFiles ?? Array.Empty<string>())
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(relative)) continue;
                var file = DeploymentPathSafety.RelativeFile(previousPayload, relative);
                if (ExistsRegularFile(file))
                    preservedReserve = checked(preservedReserve + DeploymentCapacityGuard.EstimateFileCopyBytes(file));
            }
        var targetBytes = checked(stagedBytes + rollbackReserve + preservedReserve);
        DeploymentCapacityGuard.Check(target, targetBytes, backupBytes > 0 ? rollback : null, backupBytes);
        _runner.Report("[CAPACITY] Estimated activation and recovery space available; recheck before copying. Concurrent disk use remains possible.");
        preparation.Next("STOP_PREPARATION");
        if (minimalPlan is not null)
            RequireMinimalStagingInventory(stagingFolder, minimalPlan, ct);
        // Stop and verify before taking the deployable snapshot. A backup taken while
        // the application is writing files cannot establish a coherent rollback version.
        if (_emptyInitialRecovery)
        {
            RequireInitialStaging(stagingFolder, ct);
            RequireExistingEmptyInitialRecoveryFolder(target);
        }
        preparation.Complete();
        IisStage("STOP", "RUNNING");
        try
        {
            await StopSiteForDeploymentAsync(profile, ct);
            await WaitForAppPoolStoppedAsync(profile, ct);
            if (_emptyInitialRecovery)
            {
                _initialProvisionPending = _authorizedInitialTarget
                    ?? throw new IOException("Verified initial recovery plan is missing.");
                RequireExistingEmptyInitialRecoveryFolder(target);
            }
            IisStage("STOP", "PASS");
        }
        catch (Exception stopEx)
        {
            // STOP can partially mutate IIS before reporting failure or cancellation.
            // Restore the original states before propagating the failed preflight.
            try { await RestoreOriginalIisStatesAsync(profile); }
            catch (Exception recoveryEx)
            {
                try { InternalDiagnostics.Record(recoveryEx, "Restore IIS after failed deployment stop"); }
                catch { }
                throw new AggregateException("Deployment STOP failed and IIS state recovery also failed.", stopEx, recoveryEx);
            }
            throw;
        }
        var optionalBackupRequested = applicationBackupRequested || _automaticRecoveryBackupForAttempt ||
            (minimalPlan is not null && (KeepPreviousDeploymentEnabled || AutomaticRollbackEnabled));
        if (optionalBackupRequested) IisStage("BACKUP", "RUNNING");
        // Optional backup preparation happens after IIS is stopped. A failure here must
        // restore the original IIS states rather than leaving the site offline.
        try
        {
        if(browser)await RequireBrowserTargetAsync(profile,ct); // recheck previous inventory after STOP
        if(classic)await RequireClassicTargetAsync(profile,ct);
        if (!singleFolder) await RequireExclusivePhysicalTargetAsync(previousSite, ct);
        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? profile.HostingRoot);
        if (optionalBackupRequested)
        {
            if (_automaticRecoveryBackupForAttempt) await CaptureDeploymentRecoveryPointAsync(profile,ct);
            if (rollback is not null && Directory.Exists(previousPayload) && Directory.EnumerateFileSystemEntries(previousPayload).Any())
                await CaptureApplicationBackupAsync(profile, previousPayload, rollback, ct);
            else if (applicationBackupRequested) _runner.Report("[BACKUP] No previous application to capture.");
            if (minimalPlan is not null && (KeepPreviousDeploymentEnabled || AutomaticRollbackEnabled))
                await PrepareMinimalUndoAsync(profile, minimalPlan, ct);
            IisStage("BACKUP", _activeRollbackFolder is not null || CurrentRecoveryPoint is not null ||
                _previousPayload is not null || _canUndoMinimal ? "PASS" : "SKIPPED");
        }
        else
        {
            IisStage("BACKUP", "SKIPPED");
            _runner.Report("[BACKUP] OFF — no application backup, recovery point, previous-release copy or rollback material requested.");
        }
        }
        catch (Exception backupEx)
        {
            try { await RestoreOriginalIisStatesAsync(profile); }
            catch (Exception recoveryEx)
            {
                try { InternalDiagnostics.Record(recoveryEx, "Restore IIS after backup preparation failure"); }
                catch { }
                throw new AggregateException("Backup preparation failed and original IIS states could not be restored.", backupEx, recoveryEx);
            }
            throw;
        }

        // V384: initial-recovery qualification is never permission to displace newly arrived files.
        // The actual swap boundary below also rechecks the empty directory and IIS identity.
        // V65: IIS may report the site/pool stopped before worker-process file handles are fully released.
        // Wait for the pool state and use bounded lock-aware retry instead of a one-shot Directory.Delete.
        try
        {
            // A wait failure after stopping the site must enter the activation recovery handler.
            await WaitForAppPoolStoppedAsync(profile, ct);
            if (minimalPlan is not null)
            {
                if (_failedInitialStartupRecovery is { } prior)
                {
                    if (_failedInitialStartupPlan is null ||
                        DirectReleaseManifestDigest(ReadDirectReleaseManifest(target)) != prior.ManifestDigest)
                        throw new IOException("Prior initial payload receipt changed before transfer.");
                    await VerifyOwnedInitialTargetAsync(profile, _failedInitialStartupPlan, prior.SiteId,
                        autostart: false, requireStopped: true, ct);
                }
                else if (_failedInitialStartupPlan is { } resumed)
                {
                    if (_initialProvisionSiteId is not long id || !CanResumeMinimalTransfer(profile))
                        throw new IOException("Initial transfer retry ownership is no longer verified.");
                    await VerifyOwnedInitialTargetAsync(profile, resumed, id,
                        autostart: false, requireStopped: true, ct);
                }
                await TransferMinimalAsync(profile, stagingFolder, minimalPlan, ct);
                // Only after transfer: reuse first-install ACL/autostart completion
                // without the empty-folder-only swap/staging requirement.
                if (_failedInitialStartupPlan is not null)
                    _initialProvisionPending = _failedInitialStartupPlan;
                return target;
            }
            // Target deletion belongs to the guarded activation phase: a failed delete
            // must also trigger recovery instead of bypassing the catch block.
            // Copy the entire staged release to a sibling directory before touching the live folder.
            // This prevents a staging-copy failure from destroying the currently hosted files.
            IisStage("FILE_DEPLOY", "RUNNING");
            // Backup may have consumed space on this volume (or an alias).
            DeploymentCapacityGuard.Check(target, targetBytes, null, 0);
            var fullTarget = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parentFolder = Path.GetDirectoryName(fullTarget) ?? throw new IOException("Hosted path has no parent directory.");
            var preparedRelease = Path.Combine(parentFolder, Path.GetFileName(fullTarget) + ".gwd-new-" + Guid.NewGuid().ToString("N"));
            var displacedRelease = Path.Combine(parentFolder, Path.GetFileName(fullTarget) + ".gwd-previous-" + Guid.NewGuid().ToString("N"));
            try
            {
                if(_initialProvisionPending is not null)RequireInitialStaging(stagingFolder,ct);
                var disposableEntries = _v345CreatedStage is not null && PathsEqual(_v345CreatedStage, stagingFolder)
                    && !ShouldRetainFastArtifact(stagingFolder) ? new List<PostSuccessArtifactCleanup.Entry>() : null;
                CopyDirectory(stagingFolder, preparedRelease, ct, disposableEntries);
                _v345StageEntries = disposableEntries;
                if(_initialProvisionPending is { } initial)
                {
                    if(!_initialProvisionVerified||_initialProvisionSiteId is not long initialId)
                        throw new IOException("Initial target is not verified.");
                    VerifyRecoveryInventory(preparedRelease,_initialStagingProof!.Inventory,ct);
                    await VerifyOwnedInitialTargetAsync(profile,initial,initialId,autostart:false,requireStopped:true,ct);
                    RequireEmptyInitialFolder(fullTarget);
                }
                ct.ThrowIfCancellationRequested();
                await WaitForAppPoolStoppedAsync(profile, ct);
                DeploymentPathSafety.RequirePlainTree(fullTarget);
                DeploymentPathSafety.RequirePlainTree(preparedRelease);
                if (!singleFolder) await RequireExclusivePhysicalTargetAsync(previousSite, ct);
                if(!browser&&!classic) PreservePersistentDirectories(profile, previousPayload, preparedRelease, ct);
                // Copy old configuration before swapping, never after activation.
                foreach (var relative in classic ? Array.Empty<string>() : (profile.PreserveProductionFiles ?? Array.Empty<string>()))
                {
                    if (string.IsNullOrWhiteSpace(relative)) continue;
                    var previous = DeploymentPathSafety.RelativeFile(previousPayload, relative);
                    var next = DeploymentPathSafety.RelativeFile(preparedRelease, relative);
                    if (!ExistsRegularFile(previous)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(next)!);
                    File.Copy(previous, next, overwrite: true);
                    _runner.Report("[CONFIG] Preserved production file: " + relative);
                }
                if(!classic)PreparePersistentKeyringConfiguration(profile, preparedRelease);
                if (_directSourcePublishProof is not null)
                    VerifyDirectSourcePublishedPayload(profile, preparedRelease, intermediate: true);
                else if (_operationManifestDigest is not null)
                    VerifyCurrentOperationPublishDisk(profile, preparedRelease);
                else VerifyServerHostedStagingIfDeclared(preparedRelease,profile);
                // Old data/configuration may not change executable or frontend
                // release bytes. Revalidate the actual replacement before the swap.
                if(browser)
                {
                    var proof=ReadBrowserRelease(preparedRelease,ct);
                    if(_browserActivation is null||proof.OperationId!=_browserActivation.OperationId||
                        WorkspaceSynchronizer.Hash(Path.Combine(preparedRelease,BrowserReleaseManifest))!=_browserActivation.ManifestSha)
                        throw new IOException("Browser replacement differs from verified staging; original live payload retained.");
                }
                else if(classic)
                {
                    var proof=ReadClassicRelease(preparedRelease,ct);
                    if(_classicActivation is null||proof.OperationId!=_classicActivation.OperationId||
                        WorkspaceSynchronizer.Hash(Path.Combine(preparedRelease,ClassicReleaseManifest))!=_classicActivation.ManifestSha)
                        throw new IOException("Classic replacement differs from verified staging; original live payload retained.");
                }
                else if (FullSha256Enabled && _directSourcePublishProof is null &&
                    (!string.Equals(HashPublishedApiPayload(stagingFolder), HashPublishedApiPayload(preparedRelease), StringComparison.Ordinal) ||
                    !string.Equals(HashDirectory(Path.Combine(stagingFolder, "wwwroot")), HashDirectory(Path.Combine(preparedRelease, "wwwroot")), StringComparison.Ordinal)))
                    throw new IOException("Preserved data overlaps executable/frontend integrity; original live payload retained.");
                if (_iisAttempt is { RequiresFullRedeploy: true }) await RequireExclusivePhysicalTargetAsync(profile, ct);
                if(_initialProvisionPending is { } newTarget)
                {
                    if(!_initialProvisionVerified||_initialProvisionSiteId is not long newId)
                        throw new IOException("Initial target verification lost before swap.");
                    await VerifyOwnedInitialTargetAsync(profile,newTarget,newId,autostart:false,requireStopped:true,ct);
                    RequireEmptyInitialFolder(fullTarget);
                    VerifyRecoveryInventory(preparedRelease,_initialStagingProof!.Inventory,ct);
                }
                if (_emptyInitialRecovery) RequireExistingEmptyInitialRecoveryFolder(fullTarget);
                _iisAttempt?.Observe("PREPARED_SWAP target=" + fullTarget + "; displaced=" + displacedRelease);
                _filesChanged = true;
                if (_iisAttempt is not null) _iisAttempt.FilesChanged = true;
                if (Directory.Exists(fullTarget))
                {
                    Directory.Move(fullTarget, displacedRelease);
                    _activeDisplacedFolder = displacedRelease;
                    _activeDisplacedTarget = fullTarget;
                }
                try { Directory.Move(preparedRelease, fullTarget); }
                catch
                {
                    if (!Directory.Exists(fullTarget) && Directory.Exists(displacedRelease))
                    {
                        Directory.Move(displacedRelease, fullTarget);
                        _activeDisplacedFolder = null;
                        _activeDisplacedTarget = null;
                    }
                    throw;
                }
            }
            finally
            {
                if (Directory.Exists(preparedRelease))
                {
                    try { Directory.Delete(preparedRelease, recursive: true); }
                    catch (Exception ex)
                    {
                        // Diagnostics must not replace an activation error or skip rollback.
                        try { InternalDiagnostics.Record(ex, "Remove incomplete prepared release"); }
                        catch { }
                    }
                }
            }
            // Staging cleanup is not part of activation: a locked leftover must not
            // trigger rollback of an otherwise successfully activated release.
            try
            {
                if (ShouldRetainFastArtifact(stagingFolder))
                    _runner.Report("[FAST][CACHE] Verified build candidate retained in isolated staging pending successful commit.");
                else if (_v345StageEntries is not null && _v345CreatedStage is not null &&
                    PathsEqual(_v345CreatedStage, stagingFolder))
                {
                    _v345DisposableStage = stagingFolder;
                    _runner.Report("[CLEANUP] Owned consumed staging queued only after successful health and recovery resolution.");
                }
                else _runner.Report("[CLEANUP] Unqualified staging retained for manual review.");
            }
            catch (Exception cleanupEx)
            {
                // Staging cleanup is best-effort. A diagnostics failure must not
                // turn an otherwise successful activation into a rollback.
                try { InternalDiagnostics.Record(cleanupEx, "Cleanup staging folder after activation"); }
                catch { }
                _runner.Report("[DEPLOY] Staging cleanup deferred; active release was not rolled back.");
            }
            IisStage("FILE_DEPLOY", "PASS");
            _runner.Report("[DEPLOY] FILE_DEPLOY = PASS");
            _runner.Report($"[DEPLOY] Activated hosted site folder: {target}");
            return target;
        }
        catch (Exception activationEx)
        {
            try { InternalDiagnostics.Record(activationEx, "Activate staging folder"); } catch { }
            // GUI and CLI both enter CleanupFailedDeploymentAsync once, under this attempt's policy.
            throw;
        }
    }

    private async Task WaitForAppPoolStoppedAsync(DeploymentProfile profile, CancellationToken ct)
    {
        var iis = Iis();
        var site = await iis.StateAsync("site", profile.SiteName, ct);
        var pool = await iis.StateAsync("apppool", profile.AppPoolName, ct);
        if (site != "Stopped" || pool != "Stopped")
            throw new IOException($"FILE_DEPLOY blocked: site={site}; apppool={pool}; both must be verified Stopped immediately before file replacement.");
        _runner.Report("[DEPLOY] SITE_AND_APPPOOL_STOP_CONFIRMED = PASS");
    }

    private async Task DeleteDirectoryWithRetryAsync(string path, CancellationToken ct)
    {
        const int maxAttempts = 12;
        Exception? last = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!Directory.Exists(path)) return;
                // Clear read-only attributes that can otherwise masquerade as replacement failures.
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                }
                Directory.Delete(path, recursive: true);
                _runner.Report($"[DEPLOY] HOSTED_FOLDER_RELEASE = PASS; attempts={attempt}");
                return;
            }
            catch (IOException ex) { last = ex; }
            catch (UnauthorizedAccessException ex) { last = ex; }

            var delayMs = Math.Min(2000, 250 * attempt);
            _runner.Report($"[DEPLOY] HOSTED_FOLDER_LOCK = RETRY {attempt}/{maxAttempts}; wait={delayMs}ms; {last!.Message}");
            await Task.Delay(delayMs, ct);
        }
        throw new IOException($"Hosted folder is still locked after {maxAttempts} attempts: {path}. Another process is holding files in the IIS content folder. IIS site/app pool remain recoverable and the validated rollback backup was preserved.", last);
    }

    private void RequireOwnedIisTarget(DeploymentProfile profile,bool requireMutation)
    {
        if(_iisAttempt is not {IsDisposed:false,Resolved:false} attempt||requireMutation&&!attempt.MutationStarted)
            throw new IOException("Current unresolved IIS target lease is required.");
        attempt.AssertTarget(profile.SiteName,profile.AppPoolName,profile.HostingRoot);
    }

    private async Task RequireObservedSiteIdentityAsync(DeploymentProfile profile,CancellationToken ct)
    {
        if(_initialIisSiteId is not long id||await Iis().SiteIdAsync(profile.SiteName,ct)!=id)
            throw new IOException("IIS site identity changed or was not observed by this deployment attempt.");
    }

    // Replace redundant separate ID, root-pool and state probes only when
    // all are needed in this same fresh boundary. Never cache live state.
    private Task<IisSafety.ExclusiveObservation> ObserveOwnedIisTargetAsync(DeploymentProfile profile,
        CancellationToken ct, string? requiredState = null)
    {
        RequireOwnedIisTarget(profile, requireMutation: true);
        if (_initialIisSiteId is not long id)
            throw new IOException("IIS site identity was not observed by this deployment attempt.");
        return Iis().ObserveExclusiveAsync(profile.SiteName, profile.AppPoolName, ct, id, requiredState);
    }

    public async Task StopSiteForDeploymentAsync(DeploymentProfile profile, CancellationToken ct = default)
    {
        RequireOwnedIisTarget(profile,requireMutation:false);
        var attempt=_iisAttempt!;
        var iis = Iis();
        var observed = await iis.ObserveExclusiveAsync(profile.SiteName, profile.AppPoolName, ct);
        var states = (Site: observed.Site, Pool: observed.Pool);
        var id = observed.SiteId;
        if (attempt.RequiresFullRedeploy||profile.DeploymentLayout=="Single Folder")
            await RequireExclusivePhysicalTargetAsync(profile, ct);
        if(await iis.SiteIdAsync(profile.SiteName,ct)!=id||
            _initialIisSiteId is long prior&&prior!=id||_initialProvisionSiteId is long provisioned&&provisioned!=id)
            throw new IOException("IIS site identity changed before STOP.");
        RequireOwnedIisTarget(profile,requireMutation:false);
        _initialIisSiteId=id;
        if (_initialIisStates is null)
        {
            // Only capture original states once ownership and isolation pass.
            _initialIisStates = states;
            attempt.Observe($"ORIGINAL_IIS_STATE siteId={id}; site={states.Site}; pool={states.Pool}");
        }
        attempt.BeginMutation();
        await iis.TransitionAsync("site", profile.SiteName, "Stopped", ct);
        await RequireObservedSiteIdentityAsync(profile,ct);
        await iis.RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,ct);
        RequireOwnedIisTarget(profile,requireMutation:true);
        await iis.TransitionAsync("apppool", profile.AppPoolName, "Stopped", ct);
    }

    public async Task RestoreOriginalIisStatesAsync(DeploymentProfile profile)
    {
        RequireOwnedIisTarget(profile,requireMutation:false);
        // A pre-STOP refusal must not start/stop any IIS object in compensation.
        var attempt=_iisAttempt!;
        if(!attempt.MutationStarted)return;
        if (_initialIisStates is not { } original)
            throw new IOException("Original IIS states unavailable; automatic restart blocked.");
        var iis = Iis();
        await RequireObservedSiteIdentityAsync(profile,CancellationToken.None);
        await iis.RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,CancellationToken.None);
        if(profile.DeploymentLayout=="Single Folder")await RequireExclusivePhysicalTargetAsync(profile,CancellationToken.None);
        var failures = new List<Exception>();
        // Stop a previously stopped site before changing its pool. Start a running site last.
        async Task Restore(string kind, string name, string state)
        {
            try
            {
                RequireOwnedIisTarget(profile,requireMutation:true);
                await RequireObservedSiteIdentityAsync(profile,CancellationToken.None);
                await iis.RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,CancellationToken.None);
                await iis.TransitionAsync(kind, name, state, CancellationToken.None);
            }
            catch (Exception ex) { failures.Add(new IOException($"Restore original {kind} state {state} failed.", ex)); }
        }
        if (original.Site == "Stopped") await Restore("site", profile.SiteName, original.Site);
        await Restore("apppool", profile.AppPoolName, original.Pool);
        if (original.Site == "Started") await Restore("site", profile.SiteName, original.Site);
        if (failures.Count > 0) throw new AggregateException("Original IIS state recovery failed; unresolved markers retained.", failures);
        var verified = await iis.ValidateAsync(profile.SiteName, profile.AppPoolName, CancellationToken.None);
        if (verified != original) throw new IOException("Original IIS states were not restored; unresolved markers retained.");
        await RequireObservedSiteIdentityAsync(profile,CancellationToken.None);
        attempt.Observe($"ORIGINAL_IIS_STATE_RESTORED site={verified.Site}; pool={verified.Pool}");
    }

    public (bool Ok, string Detail) VerifyActivatedDeployment(DeploymentProfile profile, string publishFolder)
    {
        try
        {
            if (_minimalTransfer is not null && PathsEqual(profile.HostingRoot, publishFolder))
            {
                VerifyMinimalTransfer(profile);
                return (true, "Current publish application files verified in place; unknown and persistent content retained.");
            }
            if (_directSourcePublishProof is not null)
            {
                VerifyDirectSourcePublishedPayload(profile, publishFolder);
                return (true, "Current published release bytes and startup entry verified; extended source fingerprint NOT_PERFORMED.");
            }
            if (_operationManifestDigest is not null && (!Protection.ExtendedSourceVerification || !FullSha256Enabled))
            {
                VerifyCurrentOperationPublishDisk(profile, publishFolder);
                return (true, "Current operation publish receipt and startup entry verified; Extended Source Verification=" +
                    (Protection.ExtendedSourceVerification ? "ON" : "OFF") + "; Full SHA256 Verification=" +
                    (FullSha256Enabled ? "ON" : "OFF") + ".");
            }
            if(_classicActivation is not null||File.Exists(Path.Combine(publishFolder,ClassicReleaseManifest)))
            {
                RequireCurrentClassicRelease(profile,publishFolder,staging:false,CancellationToken.None);
                return(true,"Classic ASP.NET release: complete activated file inventory and current attempt identity verified.");
            }
            if(_browserActivation is not null||File.Exists(Path.Combine(publishFolder,BrowserReleaseManifest)))
            {
                RequireCurrentBrowserRelease(profile,publishFolder,staging:false,CancellationToken.None);
                return(true,"Browser release: complete activated file inventory and current attempt identity verified.");
            }
            if (string.Equals(profile.BuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase))
            {
                var prepared = ValidatePreparedPublish(publishFolder);
                _runner.Report($"[PREPARED] ACTIVATED_VALIDATION = {(prepared.Ok ? "PASS" : "FAIL")}");
                return prepared.Ok
                    ? (true, "Prepared Publish activated validation passed. Source compilation was not executed.")
                    : (false, "Prepared Publish activated validation failed: " + prepared.Detail);
            }
            var statePath = Path.Combine(publishFolder, ".smart-deploy-state.json");
            if (!File.Exists(statePath)) return (false, "Fast Deploy state manifest is missing from the activated deployment.");
            var state = JsonSerializer.Deserialize<SmartDeployState>(File.ReadAllText(statePath));
            if (state is null) return (false, "Fast Deploy state manifest is invalid.");

            // PublishAsync builds from the synchronized Stable Workspace. Comparing against the
            // original version-wrapped source profile caused false stale-frontend failures.
            var currentSource = _lastPreparedState ?? ComputeSmartState(profile);
            if (!string.Equals(currentSource.FrontendHash, state.FrontendHash, StringComparison.Ordinal) ||
                !string.Equals(currentSource.DependencyHash, state.DependencyHash, StringComparison.Ordinal))
                return (false, "STALE FRONTEND DETECTED — deployed build-state does not match the current frontend source fingerprint.");
            if (!string.Equals(currentSource.BackendHash, state.BackendHash, StringComparison.Ordinal) ||
                !string.Equals(currentSource.MigrationHash, state.MigrationHash, StringComparison.Ordinal))
                return (false, "STALE BACKEND DETECTED — deployed build-state does not match the current backend source fingerprint.");

            // V76: activated release must retain the same frontend bytes as the verified staging output.
            var integrityPath = Path.Combine(publishFolder, "gwd-release-integrity.json");
            if (!File.Exists(integrityPath))
                return (false, "RELEASE_INTEGRITY: Activated deployment is missing release integrity manifest.");
            using var integrityDoc = JsonDocument.Parse(File.ReadAllText(integrityPath));
            var integrity = integrityDoc.RootElement;
            if(IsServerHostedRelease(integrity))
            {
                if(profile.RequiresNode||IsStrictUiVersionMode(profile))
                    return(false,"SERVER_HOSTED_INTEGRITY: Independent frontend requirement conflicts with the published contract.");
                RequireServerHostedIntegrity(publishFolder,integrity);
                if(!integrity.TryGetProperty("sourceVersion",out var declaredVersion)||declaredVersion.ValueKind!=JsonValueKind.String||
                    !string.Equals(declaredVersion.GetString()??"",state.SourceVersion??"",StringComparison.Ordinal))
                    return(false,"SERVER_HOSTED_INTEGRITY: Source version differs from the verified build state.");
                return(true,"Server-hosted release: startup binary, immutable server resources and source fingerprints verified.");
            }
            if (!integrity.TryGetProperty("frontendSha256", out var hashProperty) ||
                hashProperty.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(hashProperty.GetString()))
                return (false, "RELEASE_INTEGRITY: Frontend hash is missing from activated manifest.");
            if (!integrity.TryGetProperty("apiProject", out var apiProperty) ||
                !integrity.TryGetProperty("frontend", out var clientProperty) ||
                apiProperty.ValueKind != JsonValueKind.String ||
                clientProperty.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(apiProperty.GetString()) ||
                string.IsNullOrWhiteSpace(clientProperty.GetString()) ||
                IsGeneratedPath(apiProperty.GetString()!) ||
                IsGeneratedPath(clientProperty.GetString()!))
                return (false, "RELEASE_INTEGRITY: Invalid component paths in activated manifest.");
            var deployedWwwroot = Path.Combine(publishFolder, "wwwroot");
            var deployedOutputHash = HashDirectory(deployedWwwroot);
            if (!string.Equals(hashProperty.GetString(), deployedOutputHash, StringComparison.Ordinal))
                return (false, "RELEASE_INTEGRITY: Activated frontend differs from staged release SHA256.");
            if (integrity.TryGetProperty("apiPayloadSha256", out var apiPayloadValue))
            {
                // New releases carry this digest. Older manifests remain readable,
                // but are NOT eligible for Fast Reuse (F1 requires the field).
                if (apiPayloadValue.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(apiPayloadValue.GetString()) ||
                    !Regex.IsMatch(apiPayloadValue.GetString()!, @"\A[0-9A-F]{64}\z", RegexOptions.CultureInvariant) ||
                    !string.Equals(apiPayloadValue.GetString(), HashPublishedApiPayload(publishFolder), StringComparison.Ordinal))
                    return (false, "RELEASE_INTEGRITY: Activated API executable payload differs from staged SHA256.");
                _runner.Report("[API-PAYLOAD] Activated API binary/dependency SHA256 matches the release manifest (disk evidence only).");
            }
            else
                _runner.Report("[API-PAYLOAD] UNVERIFIED (legacy manifest): no API executable digest; Fast Reuse is prohibited.");
            if (integrity.TryGetProperty("sourceVersion", out var manifestVersion) &&
                manifestVersion.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(state.SourceVersion) &&
                !string.Equals(manifestVersion.GetString(), state.SourceVersion, StringComparison.Ordinal))
                return (false, "RELEASE_INTEGRITY: Source version differs between build state and release manifest.");
            _runner.Report("[RELEASE-INTEGRITY] PASS: Activated frontend hash matches release manifest.");
            if (!string.IsNullOrWhiteSpace(state.FrontendOutputHash) && state.FrontendOutputHash != "NONE" &&
                !string.Equals(deployedOutputHash, state.FrontendOutputHash, StringComparison.Ordinal))
                return (false, "STALE FRONTEND DETECTED — activated wwwroot hash does not match the frontend output produced/reused for this deployment.");

            var versionInfo = string.IsNullOrWhiteSpace(state.SourceVersion) ? "" : $" Source version: {state.SourceVersion}.";
            return (true, $"Fast Deploy verification passed. Source fingerprints and deployed frontend output are consistent.{versionInfo}");
        }
        catch (Exception ex)
        {
            return (false, "Post-deploy verification failed: " + ex.Message);
        }
    }

    // V78: Query the running API rather than trusting the staging manifest alone.
    // A healthy HTTP 200 is not sufficient if IIS is still serving a different release.
    public async Task<(bool Ok, string Detail)> VerifyRunningApiReleaseAsync(
        DeploymentProfile profile, string publishFolder, CancellationToken ct = default, bool recoveryProbe = false)
    {
        var result = await VerifyRunningApiReleaseEvidenceAsync(profile, publishFolder, ct, recoveryProbe);
        return (result.Ok, result.Detail);
    }

    private async Task<(bool Ok, string Detail, string Evidence)> VerifyRunningApiReleaseEvidenceAsync(
        DeploymentProfile profile, string publishFolder, CancellationToken ct, bool recoveryProbe)
    {
        static (bool Ok, string Detail, string Evidence) Result(bool ok, string detail, string evidence = "NOT_VERIFIED") =>
            (ok, detail, ok ? evidence : "FAILED");
        if (!ExtendedReleaseEnabled || (!_advancedHealthCheckForAttempt && !recoveryProbe))
            return Result(true, "Live API release verification NOT_VERIFIED: optional verification is OFF.");
        try
        {
            if(File.Exists(Path.Combine(publishFolder,BrowserReleaseManifest)))
            {
                if(profile.DatabaseMode!=DatabaseContract.None)return Result(false,"Browser hosting cannot provision an application database.");
                _=ReadBrowserRelease(publishFolder,ct);
                return Result(true,"API release identity NOT_APPLICABLE for an immutable browser-only release.", "NOT_APPLICABLE");
            }
            if(File.Exists(Path.Combine(publishFolder,ClassicReleaseManifest)))
            {
                var classic=ReadClassicRelease(publishFolder,ct);
                var result=await VerifyClassicHttpAsync(profile,publishFolder,classic,ct);
                return Result(result.Ok,result.Detail+" Application-owned semantic API version remains unverified (Compatible).", "SEMANTIC_VERSION_NOT_VERIFIED");
            }
            // Prepared packages must carry the same release identity contract as source builds.
            // Never turn missing identity evidence into a successful deployment.

            var manifestPath = Path.Combine(publishFolder, "gwd-release-integrity.json");
            if (!File.Exists(manifestPath))
                return Result(false, "RELEASE_VERSION: Release integrity manifest missing.");
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct));
            var strictApiVersion = string.Equals(profile.ApiVersionContractMode, "Strict", StringComparison.OrdinalIgnoreCase);
            var hasExpectedVersion = doc.RootElement.TryGetProperty("sourceVersion", out var expectedValue) &&
                expectedValue.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(expectedValue.GetString()) &&
                !string.Equals(expectedValue.GetString(), "unknown", StringComparison.OrdinalIgnoreCase);
            if (!hasExpectedVersion && strictApiVersion)
                return Result(false, "RELEASE_VERSION: Strict mode requires a valid expected API version.");
            var expected = hasExpectedVersion ? expectedValue.GetString()!.Trim() : "";
            var host = IisEndpoint.LocalHost(profile);
            var path=string.IsNullOrWhiteSpace(profile.HealthPath)?"/":profile.HealthPath;
            if(!path.StartsWith('/'))path="/"+path;
            var url = $"http://{host}:{profile.HttpPort}{path}";
            using var client = IisEndpoint.LocalClient(profile, TimeSpan.FromSeconds(12));
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                return Result(false, $"RELEASE_VERSION: API version probe returned HTTP {(int)response.StatusCode}.");
            using var actual = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var hasObservedVersion = actual.RootElement.TryGetProperty("version", out var version) &&
                version.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(version.GetString()) &&
                !string.Equals(version.GetString(), "unknown", StringComparison.OrdinalIgnoreCase);
            if (!hasObservedVersion && strictApiVersion)
                return Result(false, "RELEASE_VERSION: Strict mode requires a valid version in API health response.");
            if (!hasExpectedVersion || !hasObservedVersion)
            {
                _runner.Report("[API-VERSION] UNVERIFIED (Compatible): expected or observed API version is missing; HTTP health passed, release identity not asserted.");
                return Result(true, "RELEASE_VERSION: API HTTP health PASS; API version UNVERIFIED (Compatible).", "UNVERIFIED_COMPATIBLE");
            }
            var observed = version.GetString()!.Trim();
            if (!ReleaseVersionContract.Matches(expected, observed))
                return Result(false, $"RELEASE_VERSION: Expected API {expected}, running API reports {observed}.");
            return Result(true, $"RELEASE_VERSION: Running API version label matches: {observed}. Live assembly revision is not asserted.", "VERSION_LABEL_MATCH");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Result(false, "RELEASE_VERSION: API verification failed: " + ex.Message);
        }
    }

    // V79: Read the frontend marker over HTTP, not from the deployment directory.
    // Prevent success when the API is new but IIS serves an older wwwroot.
    private bool IsStrictUiVersionMode(DeploymentProfile profile) =>
        ExtendedReleaseEnabled && string.Equals(profile.UiVersionContractMode, "Strict", StringComparison.OrdinalIgnoreCase);

    public async Task<(bool Ok, string Detail)> VerifyRunningFrontendReleaseAsync(
        DeploymentProfile profile, string publishFolder, CancellationToken ct = default, bool recoveryProbe = false)
    {
        var result = await VerifyRunningFrontendReleaseEvidenceAsync(profile, publishFolder, ct, recoveryProbe);
        return (result.Ok, result.Detail);
    }

    private async Task<(bool Ok, string Detail, string Evidence)> VerifyRunningFrontendReleaseEvidenceAsync(
        DeploymentProfile profile, string publishFolder, CancellationToken ct, bool recoveryProbe)
    {
        static (bool Ok, string Detail, string Evidence) Result(bool ok, string detail, string evidence = "NOT_VERIFIED") =>
            (ok, detail, ok ? evidence : "FAILED");
        if (!ExtendedReleaseEnabled || (!_advancedHealthCheckForAttempt && !recoveryProbe))
            return Result(true, "Live frontend release verification NOT_VERIFIED: optional verification is OFF.");
        try
        {
            if(File.Exists(Path.Combine(publishFolder,BrowserReleaseManifest)))
            {
                var release=ReadBrowserRelease(publishFolder,ct);
                var result=await VerifyBrowserHttpAsync(profile,publishFolder,release,ct);
                if(result.Ok&&_browserActivation is { } proof&&release.OperationId==proof.OperationId&&
                    PathsEqual(publishFolder,proof.Target)&&WorkspaceSynchronizer.Hash(Path.Combine(publishFolder,BrowserReleaseManifest))==proof.ManifestSha)
                    _browserLiveVerified=true;
                return Result(result.Ok,result.Detail, FullSha256Enabled ? "BROWSER_MARKER_AND_ENTRY_BYTES_MATCH" : "BROWSER_OPERATION_MARKER_MATCH");
            }
            if(File.Exists(Path.Combine(publishFolder,ClassicReleaseManifest)))
            {
                var classic=ReadClassicRelease(publishFolder,ct);
                var result=await VerifyClassicHttpAsync(profile,publishFolder,classic,ct);
                if(result.Ok&&_classicActivation is { } proof&&classic.OperationId==proof.OperationId&&
                    PathsEqual(publishFolder,proof.Target)&&WorkspaceSynchronizer.Hash(Path.Combine(publishFolder,ClassicReleaseManifest))==proof.ManifestSha)
                    _classicLiveVerified=true;
                return Result(result.Ok,result.Detail+" Server-rendered frontend; independent semantic UI version is not asserted.", "CLASSIC_MARKER_MATCH");
            }
            // Prepared publish is not exempt from live frontend release verification.

            var manifestPath = Path.Combine(publishFolder, "gwd-release-integrity.json");
            if (!File.Exists(manifestPath))
                return Result(false, "FRONTEND_RELEASE: Integrity manifest missing.");
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct));
            var root = manifest.RootElement;
            if(IsServerHostedRelease(root))
            {
                if(profile.RequiresNode||IsStrictUiVersionMode(profile))
                    return Result(false,"FRONTEND_RELEASE: Independent frontend identity is required but the package declares server-hosted rendering.");
                if (_minimalTransfer is not null) VerifyMinimalTransfer(profile);
                else RequireServerHostedIntegrity(publishFolder,root);
                _runner.Report("[FRONTEND_RELEASE] NOT_APPLICABLE: no separately built frontend; immutable server resources verified. Live API identity is checked independently.");
                return Result(true,"No independent frontend release marker applies; configured server disk checks passed. Live API identity remains a separate check.", "NOT_APPLICABLE");
            }
            var operationId = ReadOperationId(root);
            var hash = root.TryGetProperty("frontendSha256", out var recordedHash) ? recordedHash : default;
            if (FullSha256Enabled && hash.ValueKind != JsonValueKind.String)
                return Result(false, "FRONTEND_RELEASE: Frontend hash missing.");
            var host = IisEndpoint.LocalHost(profile);
            var url = $"http://{host}:{profile.HttpPort}/gwd-frontend-release.json";
            using var client = IisEndpoint.LocalClient(profile, TimeSpan.FromSeconds(12));
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                return Result(false, $"FRONTEND_RELEASE: HTTP {(int)response.StatusCode} retrieving frontend marker.");
            using var observed = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (ReadOperationId(observed.RootElement) != operationId)
                return Result(false, "FRONTEND_RELEASE: IIS is serving another deployment operation.");
            // V101: use the *recorded build evidence*, not a runtime guess.
            // Strict mode rejects missing evidence; Compatible mode logs UNVERIFIED.
            var strictUiVersion = IsStrictUiVersionMode(profile);
            var hasEvidence = root.TryGetProperty("uiVersionVerified", out var evidence) &&
                evidence.ValueKind == JsonValueKind.True;
            if (!hasEvidence && strictUiVersion)
                return Result(false, "UI_VERSION_CONTRACT: Strict mode requires verified frontend version evidence.");
            if (hasEvidence)
            {
                using var uiResponse = await client.GetAsync(
                    $"http://{host}:{profile.HttpPort}/gwd-ui-version.json", ct);
                if (!uiResponse.IsSuccessStatusCode)
                    return Result(false, $"UI_VERSION_CONTRACT: Live UI endpoint returned HTTP {(int)uiResponse.StatusCode}.");
                using var liveUi = JsonDocument.Parse(await uiResponse.Content.ReadAsStringAsync(ct));
                if (!liveUi.RootElement.TryGetProperty("version", out var liveVersion) ||
                    liveVersion.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(liveVersion.GetString()))
                    return Result(false, "UI_VERSION_CONTRACT: Live UI version is missing.");
                if (!root.TryGetProperty("sourceVersion", out var expectedVersion) ||
                    expectedVersion.ValueKind != JsonValueKind.String ||
                    !ReleaseVersionContract.Matches(expectedVersion.GetString(), liveVersion.GetString()))
                    return Result(false, $"UI_VERSION_CONTRACT: Live UI {liveVersion.GetString()} differs from source release.");
            }
            else
                _runner.Report("[UI-VERSION] UNVERIFIED (Compatible): semantic UI version not asserted; HTTP operation marker checked, full asset hash follows selected policy.");
            var deployedHash = FullSha256Enabled ? (_minimalTransfer is not null
                ? MinimalFrontendHash(profile) : HashDirectory(Path.Combine(publishFolder, "wwwroot"))) : "";
            if (FullSha256Enabled && !string.Equals(hash.GetString(), deployedHash, StringComparison.Ordinal))
                return Result(false, "FRONTEND_RELEASE: Activated frontend differs from staged release.");
            return Result(true, "FRONTEND_RELEASE: HTTP operation marker matches; " +
                (FullSha256Enabled ? "configured disk SHA-256 verification passed; " : "optional full asset SHA-256 NOT_PERFORMED; ") +
                (hasEvidence ? "semantic UI version label matches." : "semantic UI version NOT_VERIFIED (Compatible)."),
                hasEvidence ? "OPERATION_AND_UI_LABEL_MATCH" : "OPERATION_MARKER_MATCH");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Result(false, "FRONTEND_RELEASE: Verification failed: " + ex.Message);
        }
    }

    public void FinalizeSuccessfulDeployment(DeploymentProfile profile, string currentPublishFolder)
    {
        ReleaseMinimalStagingSnapshot();
        try { CommitMinimalTransfer(profile); }
        catch (Exception ex) { _runner.Report("[DEPLOY] Ownership bookkeeping deferred; durable pending transfer retained: " + SecretRedactor.Redact(ex.Message)); }
        if (profile.BackgroundCleanupAfterSuccess)
            RegisterSuccessfulApplicationBackupRetention(profile, currentPublishFolder);
        try
        {
            var statePath = Path.Combine(currentPublishFolder, ".smart-deploy-state.json");
            if (File.Exists(statePath))
            {
                var state = JsonSerializer.Deserialize<SmartDeployState>(File.ReadAllText(statePath));
                if (state is not null) CommitPersistentSmartState(profile, state);
            }
        }
        catch (Exception ex) { _runner.Report("[FAST] Warning: persistent build-state commit failed: " + ex.Message); }
        // Do not retain or index a duplicate Publish payload as a build cache.
        _pendingFastArtifact = null;
        // V159: cleanup of this attempt is delayed until the IIS attempt is resolved.
        // Never remove the only previous payload before the deployment is committed.
        // Retain recovery ownership until the attempt journal and markers resolve.
        // A later COMMIT/Resolve failure must still be able to restore this backup.
        if (profile.BackgroundCleanupAfterSuccess)
        {
            CleanupPreviousDeployments(profile, currentPublishFolder);
            if (_temporaryPublishFolders is null)
            {
                RegisterSuccessfulStagingCleanup(profile, currentPublishFolder);
                RegisterDeploymentBuildArtifacts(profile, currentPublishFolder);
            }
            try { RegisterMinimalUndoCleanup(profile, currentPublishFolder); }
            catch (Exception ex) { _runner.Report("[CLEANUP] Temporary rollback material retained: " + SecretRedactor.Redact(ex.Message)); }
        }
        else _deploymentArtifacts = null; // No optional background cleanup registration.
    }

    public void CleanupCommittedAttempt(DeploymentProfile profile)
    {
        // V345: backups and previous payloads are not automatic retention targets.
        // An unknown application may own unique data outside the declared paths.
        // Even when Keep Previous is OFF, retain an unqualified displaced tree.
        // Report receipts from this attempt, never assume a new backup exists.
        // This is not a restore drill or an inventory of historical backups.
        var appReceipt = _activeRollbackFolder is not null && _activeRollbackManifestSha is not null;
        var recoveryReceipt = _currentRecoveryPoint is not null && _currentRecoveryPointManifestSha is not null;
        var backup = FormatBackupCompletionEvidence(profile.CreateBackupBeforeDeployment, appReceipt,
            _automaticRecoveryBackupForAttempt, recoveryReceipt, KeepPreviousDeploymentEnabled,
            _previousPayload is not null, _activeDisplacedFolder is not null, AutomaticRollbackEnabled,
            _canUndoMinimal || appReceipt || recoveryReceipt);
        if (LastPerformanceSnapshot is { } trace) trace.BackupVerificationDetail = backup;
        _runner.Report("[BACKUP][COMPLETION] " + backup);
        _runner.Report($"[DATA] Unqualified historical files/backups are not authorized for automatic removal. FastArtifactReused={_fastArtifactReused}; FullPublishFallback={_fastFullFallback}");
        if (_iisAttempt is null || !_iisAttempt.RecoveryMarkersClearedForCleanup()) return;
        var displaced = _activeDisplacedFolder;
        var target = _activeDisplacedTarget;
        if (!string.IsNullOrWhiteSpace(displaced) && !string.IsNullOrWhiteSpace(target) &&
            Directory.Exists(displaced))
        {
            DeploymentPathSafety.RequireApplicationDirectory(target);
            DeploymentPathSafety.RequireSeparate(displaced, target);
            DeploymentPathSafety.Normalize(displaced);
            if (!Directory.Exists(target)) throw new IOException("Active IIS payload not verified.");
            var ownerMarker = DeploymentPathSafety.RelativeFile(displaced, ".gwd-retained-by-manager");
            using var owner = new FileStream(ownerMarker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            owner.Write(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(target)));
            owner.Flush(true); // manual preview rechecks the full tree before any deletion
        }
    }

    private void RequireExplicitBackupForPersistentData(DeploymentProfile profile)
    {
        if (!profile.CreateBackupBeforeDeployment || !KeepPreviousDeploymentEnabled)
            throw new IOException("PERSISTENT_DATA_BACKUP_REQUIRED: enable Backup Previous Build and Keep Previous Deployment explicitly before deployment; no automatic policy change is permitted.");
    }

    // A recovery inherited from the older folder-swap engine retains its original backup requirements.
    public void ValidatePreviousPayloadBackupPolicy(DeploymentProfile profile, string? previousSitePath)
    {
        // Missing previous payload is normal on a clean first install or an
        // otherwise verified empty target. Do not mask an unreadable path, file
        // or genuine unresolved attempt as "not found".
        if (string.IsNullOrWhiteSpace(previousSitePath))
        {
            _runner.Report("[IIS] No previous site folder; previous application backup not applicable.");
            return;
        }
        try
        {
            var attributes = File.GetAttributes(previousSitePath);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Previous hosted path is not a directory.");
        }
        catch (FileNotFoundException)
        {
            _runner.Report("[IIS] Previous hosted folder does not exist; no previous application payload to back up.");
            return;
        }
        catch (DirectoryNotFoundException)
        {
            _runner.Report("[IIS] Previous hosted folder does not exist; no previous application payload to back up.");
            return;
        }
        if (!IsFullRedeployRecovery || _failedInitialStartupRecovery is not null || CanResumeMinimalTransfer(profile)) return;
        if (!profile.CreateBackupBeforeDeployment || !KeepPreviousDeploymentEnabled)
        {
            if (GetPersistentDirectories(profile, previousSitePath).Length > 0)
                RequireExplicitBackupForPersistentData(profile);
        }
    }

    private string ResolveActivePublishFolder(DeploymentProfile profile)
    {
        if (string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase))
            return profile.HostingRoot.TrimEnd('\\');

        var sourceName = Path.GetFileName(profile.SourceFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(sourceName)) sourceName = "release-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var release = SanitizeFolderName(sourceName);
        var candidate = Path.Combine(profile.HostingRoot, release);
        candidate += "-" + Guid.NewGuid().ToString("N");
        return candidate;
    }

    private string GetRollbackFolder(DeploymentProfile profile)
        => _activeRollbackFolder ?? string.Empty; // Never adopt an unrelated or historical backup.

    private static string GetRollbackRoot(DeploymentProfile profile)
        => GetApplicationBackupRoot(profile);

    internal static string ApplicationBackupPath(DeploymentProfile profile) =>
        Path.Combine(ProjectStorage.ApplicationBase(profile), SanitizeFolderName(profile.ApplicationName), "ApplicationBackups");

    public static string GetApplicationBackupRoot(DeploymentProfile profile)
    {
        DeploymentPathSafety.RequireExclusiveLocalTarget(ProjectStorage.ApplicationBase(profile));
        return DeploymentPathSafety.RequireExclusiveLocalTarget(ApplicationBackupPath(profile));
    }

    private static string CreateUniqueRollbackFolder(DeploymentProfile profile)
    {
        var root = GetRollbackRoot(profile);
        var id = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..8];
        return Path.Combine(root, id);
    }

    private void CleanupOldRollbackBackups(DeploymentProfile profile, int keep)
    {
        // A directory's name/age does not prove ownership or that its attempt resolved.
        // Legacy and incomplete backups may be the only recovery copy; retain them.
        _runner.Report("[CLEANUP] Backups retained: automatic retention requires verified ownership and resolved-attempt metadata. Review disk capacity and retained backups manually.");
    }

    private static string SanitizeFolderName(string value)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '-');
        var name = value.Trim();
        return string.IsNullOrWhiteSpace(name) || name is "." or ".." ? "release" : name;
    }

    public async Task ConfigureIisAsync(DeploymentProfile profile, string publishFolder, CancellationToken ct = default,
        string? approvedPreviousPath = null, string? approvedNextPath = null, bool requireUnchangedPath = false)
    {
        if(File.Exists(Path.Combine(publishFolder,TechnologyPackageOnlyMarker)))
            throw new IOException("Package-only output cannot be configured on IIS.");
        RequireOwnedIisTarget(profile,requireMutation:true);
        var folder=DeploymentPathSafety.RequireExclusiveLocalTarget(publishFolder);
        if(!DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(profile.HostingRoot),folder))
            throw new IOException("CONFIGURE target is outside the owned hosting root.");
        var iis = Iis();
        await ObserveOwnedIisTargetAsync(profile, ct, "Stopped");
        void RequireSavedPath(string? actual)
        {
            if (requireUnchangedPath && (string.IsNullOrWhiteSpace(actual) ||
                !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(publishFolder)), StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Saved IIS path changed. No path rewrite is permitted for repeat deployment. Review Project IIS Target Settings.");
        }
        // Preserve the early saved-path guard in the exceptional initial ACL
        // route; ordinary repeat deployment has no initial ACL mutation.
        if (requireUnchangedPath && _initialProvisionPending is not null)
            RequireSavedPath(await GetSitePhysicalPathAsync(profile, ct));
        await GrantInitialTargetReadAccessAsync(profile,publishFolder,ct);
        if(_classicActivation is not null||File.Exists(Path.Combine(publishFolder,ClassicReleaseManifest)))
        {
            RequireCurrentClassicRelease(profile,publishFolder,staging:false,ct);
            await RequireClassicPoolAsync(profile,ct);
            var active=await GetSitePhysicalPathAsync(profile,ct);
            RequireSavedPath(active);
            if(string.IsNullOrWhiteSpace(active)||!PathsEqual(active,publishFolder))
                throw new IOException("Classic IIS path changed; no binding or pool reconfiguration permitted.");
            if (!string.IsNullOrWhiteSpace(profile.PersistentDataRoot)) await GrantPersistentDataAccessAsync(profile, ct);
            _configuredPublishFolder=folder;
            _runner.Report("[IIS] Compatible CLR v4 x64 Integrated pool retained; no Core keyring or database ACL mutation.");
            return;
        }
        if(_browserActivation is not null||File.Exists(Path.Combine(publishFolder,BrowserReleaseManifest)))
        {
            RequireCurrentBrowserRelease(profile,publishFolder,staging:false,ct);
            await RequireBrowserPoolAsync(profile,ct);
            var active=await GetSitePhysicalPathAsync(profile,ct);
            RequireSavedPath(active);
            if(string.IsNullOrWhiteSpace(active)||!PathsEqual(active,publishFolder))
                throw new IOException("Browser IIS path changed; no pool or binding will be reconfigured.");
            _configuredPublishFolder=folder;
            _runner.Report("[IIS] Browser release: compatible existing No Managed Code pool retained; no server data ACL or keyring mutation.");
            return;
        }
        // Do not rewrite an unchanged physical path. Versioned layouts may
        // legitimately select a different verified release path.
        var existingPath = await GetSitePhysicalPathAsync(profile, ct);
        RequireSavedPath(existingPath);
        if (requireUnchangedPath)
            _runner.Report("[IIS][PERF] CONFIGURE engine verified saved path; no separate GUI path observation required.");
        if (string.IsNullOrWhiteSpace(existingPath))
            throw new IOException("IIS physical path is unavailable; configuration was not changed.");
        if (!PathsEqual(existingPath, folder))
        {
            if (requireUnchangedPath || PreserveExistingIisConfiguration(profile))
                throw new IOException("Repeat deployment cannot rewrite an existing IIS path; review Project IIS Target Settings.");
            if (approvedPreviousPath is null || approvedNextPath is null || !PathsEqual(existingPath, approvedPreviousPath) || !PathsEqual(folder, approvedNextPath))
                throw new IOException("Changing the IIS physical path requires confirmation of both paths.");
            await iis.CheckedAsync($"set vdir /vdir.name:\"{profile.SiteName}/\" /physicalPath:\"{publishFolder}\"", ct);
        }
        else
            _runner.Report("[IIS] Existing physical path matches the selected release; no IIS path rewrite.");
        await GrantPersistentDataAccessAsync(profile, ct);
        await ProvisionPersistentKeyringAsync(profile, publishFolder, ct, preservePoolConfiguration: PreserveExistingIisConfiguration(profile));
        await RequireObservedSiteIdentityAsync(profile,ct);
        var configuredPath=await GetSitePhysicalPathAsync(profile,ct);
        if(string.IsNullOrWhiteSpace(configuredPath)||!PathsEqual(configuredPath,folder))
            throw new IOException("Configured IIS path differs from the verified release.");
        _configuredPublishFolder=folder;
    }


    public async Task<string?> GetSitePhysicalPathAsync(DeploymentProfile profile, CancellationToken ct = default)
    {
        var appcmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        if (!File.Exists(appcmd)) throw new IOException("IIS management unavailable.");
        var iis=Iis();
        var directoryResult = await iis.CheckedAsync("list vdir /xml", ct);
        if (directoryResult.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
            throw new IOException("IIS virtual-directory inventory is incomplete.");
        var directories = IisInventoryParser.ParseVirtualDirectories(directoryResult.Output);
        // A fresh exact root VDIR is positive path evidence. Site identity,
        // pool exclusivity, port and mutation gates are still checked separately.
        if (directories.TryGetValue(profile.SiteName + "/", out var value))
        {
            if (string.IsNullOrWhiteSpace(value)) throw new IOException("IIS root virtual directory path is empty.");
            return value;
        }
        var inventory = await iis.CheckedAsync("list site /xml", ct);
        if (inventory.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
            throw new IOException("IIS site inventory is incomplete.");
        var names = IisInventoryParser.ParseSiteNames(inventory.Output);
        if (!names.Contains(profile.SiteName, StringComparer.OrdinalIgnoreCase))
        {
            _runner.Report("[IIS] Not Present: selected site absent from successful complete inventory.");
            return null;
        }
        throw new IOException("IIS inventory is inconsistent: an existing site has no established root directory.");
    }

    private async Task RunRollbackCommandCheckedAsync(string executable, string arguments, string operation)
    {
        try
        {
            var result = await Iis().CheckedAsync(arguments, CancellationToken.None);
            if (result.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;
                throw new IOException($"Rollback {operation} failed (exit {result.ExitCode}): {detail}");
            }
        }
        catch (TimeoutException ex)
        {
            throw new IOException($"Rollback {operation} timed out after 60 seconds.", ex);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new IOException($"Rollback {operation} could not start the required command.", ex);
        }
    }

    public async Task CleanupFailedDeploymentAsync(DeploymentProfile profile, string? failedPublishFolder, string? previousSitePath, CancellationToken ct = default)
    {
        ReleaseMinimalStagingSnapshot();
        // Even direct callers must avoid recovery work for a proven read-only rejection.
        if (TryFinalizeRejectedIisPreflight())
        {
            _runner.Report("[ROLLBACK] SKIPPED: hosted files were not changed.");
            return;
        }
        _recoveryReleaseVerified = false;
        _iisAttempt?.RevokeVerifiedRedeploy();
        ReportDataRecoveryBoundary();
        await RetainInitialTargetForRecoveryAsync(profile);
        if (_minimalTransfer is { } transfer && _filesChanged)
        {
            // Keep the site stopped until the changed files are restored or a journal-bound retry succeeds.
            await StopSiteForDeploymentAsync(profile, CancellationToken.None);
            await WaitForAppPoolStoppedAsync(profile, CancellationToken.None);
            if (AutomaticRollbackEnabled && _canUndoMinimal && !_iisAttempt!.RequiresFullRedeploy)
            {
                await UndoMinimalTransferAsync(profile, transfer);
                return;
            }
            _iisAttempt!.RecordRecovery("OWNED_DIRECT_TRANSFER_INCOMPLETE / FRESH_PUBLISH_RETRY_REQUIRED / PERSISTENT_DATA_RETAINED");
            _runner.Report("[RECOVERY] IIS remains stopped. No previous application or database was restored. Retry deployment from a fresh publish; application backup is not required for the recorded replaceable files.");
            return;
        }
        // A null publish path is not evidence that no hosted files were changed.
        // For Single Folder deployments, a valid rollback backup still requires recovery.
        if (!_filesChanged)
        {
            if (_iisAttempt is { MutationStarted: true, Resolved: false })
            {
                await RestoreOriginalIisStatesAsync(profile);
                _iisAttempt.RecordRecovery("FILES_UNCHANGED / ORIGINAL_IIS_STATES_VERIFIED / HTTP_NOT_CHECKED");
                ResolveIisAttempt();
            }
            _runner.Report("[ROLLBACK] SKIPPED: hosted files were not changed.");
            return;
        }
        if (!AutomaticRollbackEnabled)
        {
            await StopSiteForDeploymentAsync(profile, CancellationToken.None);
            await WaitForAppPoolStoppedAsync(profile, CancellationToken.None);
            _iisAttempt!.RecordRecovery("AUTOMATIC_ROLLBACK_OFF / FILES_AND_RECOVERY_EVIDENCE_RETAINED / RETRY_REQUIRED");
            _runner.Report("[ROLLBACK] OFF in Software Settings. IIS remains stopped; no previous payload or database was restored.");
            return;
        }
        var hasSingleFolderBackup = string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(GetRollbackFolder(profile));
        if (!hasSingleFolderBackup
            && string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(_activeDisplacedFolder) && Directory.Exists(_activeDisplacedFolder))
        {
            var target = Path.GetFullPath(profile.HostingRoot);
            var displaced = _activeDisplacedFolder;
            if (string.IsNullOrWhiteSpace(_activeDisplacedTarget) || !PathsEqual(target, _activeDisplacedTarget))
                throw new IOException("Rollback refused: previous payload does not match the active deployment target.");
            DeploymentPathSafety.RequireApplicationDirectory(target);
            DeploymentPathSafety.RequirePlainTree(displaced);
            // A partially successful STOP must not leave the original payload offline
            // when verification fails before any folder has been moved.
            try
            {
                await StopSiteForDeploymentAsync(profile, CancellationToken.None);
                await WaitForAppPoolStoppedAsync(profile, CancellationToken.None);
                DeploymentPathSafety.RequireApplicationDirectory(target);
                DeploymentPathSafety.RequirePlainTree(target);
                DeploymentPathSafety.RequirePlainTree(displaced);
                PreserveRollbackPersistentData(profile, target, displaced, CancellationToken.None);
            }
            catch (Exception stopEx)
            {
                try { await RestoreOriginalIisStatesAsync(profile); }
                catch (Exception iisRecoveryEx)
                {
                    try { InternalDiagnostics.Record(iisRecoveryEx, "Restore IIS after displaced-folder rollback pre-swap failure"); }
                    catch { }
                    throw new AggregateException("Displaced-folder rollback pre-swap failed and IIS state recovery also failed.", stopEx, iisRecoveryEx);
                }
                throw;
            }
            var failed = target + ".gwd-failed-" + Guid.NewGuid().ToString("N");
            try
            {
                if (Directory.Exists(target)) Directory.Move(target, failed);
            }
            catch (Exception moveEx)
            {
                // No hosted files were displaced: recover the original IIS state.
                if (Directory.Exists(target) && !Directory.Exists(failed))
                {
                    try { await RestoreOriginalIisStatesAsync(profile); }
                    catch (Exception iisRecoveryEx)
                    {
                        try { InternalDiagnostics.Record(iisRecoveryEx, "Restore IIS after displaced-folder rollback first move failure"); }
                        catch { }
                        throw new AggregateException("Displaced-folder rollback first move failed and IIS recovery also failed.", moveEx, iisRecoveryEx);
                    }
                }
                throw;
            }
            try { Directory.Move(displaced, target); }
            catch (Exception replacementEx)
            {
                try
                {
                    if (!Directory.Exists(target) && Directory.Exists(failed))
                        Directory.Move(failed, target);
                }
                catch (Exception folderRecoveryEx)
                {
                    throw new AggregateException("Displaced-folder rollback replacement and original-folder restoration both failed.", replacementEx, folderRecoveryEx);
                }
                if (Directory.Exists(target) && !Directory.Exists(failed))
                {
                    try { await RestoreOriginalIisStatesAsync(profile); }
                    catch (Exception iisRecoveryEx)
                    {
                        try { InternalDiagnostics.Record(iisRecoveryEx, "Restore IIS after displaced-folder rollback replacement failure"); }
                        catch { }
                        throw new AggregateException("Displaced-folder rollback replacement failed and IIS recovery also failed.", replacementEx, iisRecoveryEx);
                    }
                }
                throw;
            }
            _activeDisplacedFolder = null;
            _activeDisplacedTarget = null;
            _runner.Report("[ROLLBACK] Files restored from the current-attempt displaced folder; failed payload retained: " + failed);
            await CompleteRestoredReleaseAsync(profile, target, CancellationToken.None);
            return;
        }
        if (string.IsNullOrWhiteSpace(failedPublishFolder) && !hasSingleFolderBackup) return;
        // Recovery must finish even if the original deployment was cancelled.
        // Callers must not pass the cancelled deployment token into compensating actions.
        var recoveryToken = CancellationToken.None;
        // External rollback commands have individual 60-second limits; file moves
        // remain non-cancellable to avoid interrupting the recovery swap.
        _runner.Report($"[CLEANUP] Cleaning failed deployment: {failedPublishFolder}");

        var rollback = GetRollbackFolder(profile);
        // A missing backup cannot safely restore an existing Single Folder installation.
        // Do not fall through to versioned-folder cleanup and remove the active site.
        if (string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase)
            && !Directory.Exists(rollback)
            && !string.IsNullOrWhiteSpace(previousSitePath)
            && Directory.Exists(previousSitePath))
        {
            throw new IOException("Single Folder rollback cannot proceed: previous deployment exists but its backup is missing. Active files and site configuration were left unchanged.");
        }
        if (string.Equals(profile.DeploymentLayout, "Single Folder", StringComparison.OrdinalIgnoreCase) && Directory.Exists(rollback))
        {
            _runner.Report("[ROLLBACK] Restoring the previous Single Folder deployment.");
            // Reject an incomplete or foreign backup before stopping the running site.
            // A missing/corrupt manifest must not take a potentially healthy site offline.
            var target = Path.GetFullPath(profile.HostingRoot);
            DeploymentPathSafety.RequireApplicationDirectory(target);
            var approvedRollback = RequireCompleteRollback(profile, rollback, target, out var rollbackPayload);
            _iisAttempt?.RecordRecovery("FILES_NOT_RESTORED / IIS_UNVERIFIED");
            DeploymentPathSafety.RequirePlainTree(target);
            // Prepare the recovery payload before touching the active folder. A failed
            // copy must not destroy the only remaining hosted deployment.
            var parent = Path.GetDirectoryName(target) ?? throw new IOException("Hosted path has no parent directory.");
            var prepared = Path.Combine(parent, Path.GetFileName(target) + ".gwd-restore-" + Guid.NewGuid().ToString("N"));
            var displaced = Path.Combine(parent, Path.GetFileName(target) + ".gwd-displaced-" + Guid.NewGuid().ToString("N"));
            try
            {
                CopyRecoveryPayloadWithDeadline(rollbackPayload, prepared, approvedRollback.Inventory);

                // Do not stop a potentially healthy site until the verified recovery copy is ready.
                // A partially completed STOP or a failed state verification must not
                // leave IIS offline while the original hosted files are unchanged.
                try
                {
                    await StopSiteForDeploymentAsync(profile, recoveryToken);
                    await WaitForAppPoolStoppedAsync(profile, recoveryToken);
                }
                catch (Exception stopEx)
                {
                    try { await RestoreOriginalIisStatesAsync(profile); }
                    catch (Exception recoveryEx)
                    {
                        try { InternalDiagnostics.Record(recoveryEx, "Restore IIS after failed rollback STOP"); }
                        catch { }
                        throw new AggregateException("Rollback STOP failed and original IIS states could not be restored; hosted files were preserved.", stopEx, recoveryEx);
                    }
                    throw new IOException("Rollback STOP failed; original IIS states restored and hosted files preserved.", stopEx);
                }
                // The active directory may have changed while recovery was prepared.
                // Never move a reparse-point tree or an unsafe replacement target.
                try
                {
                    DeploymentPathSafety.RequireApplicationDirectory(target);
                    DeploymentPathSafety.RequirePlainTree(target);
                    DeploymentPathSafety.RequirePlainTree(prepared);
                    PreserveRollbackPersistentData(profile, target, prepared, recoveryToken);
                }
                catch (Exception validationEx)
                {
                    // No hosted files have been moved. Restore IIS if final path
                    // validation fails after the verified STOP.
                    try { await RestoreOriginalIisStatesAsync(profile); }
                    catch (Exception recoveryEx)
                    {
                        try { InternalDiagnostics.Record(recoveryEx, "Restore IIS after rollback path validation failure"); }
                        catch { }
                        throw new AggregateException("Rollback path validation failed and IIS state recovery also failed.", validationEx, recoveryEx);
                    }
                    throw;
                }
                // Once replacement begins, cancellation must not interrupt recovery.
                // A failed first move leaves the original payload in place; restore IIS.
                try
                {
                    if (Directory.Exists(target)) Directory.Move(target, displaced);
                    try
                    {
                        Directory.Move(prepared, target);
                    }
                    catch
                    {
                        if (!Directory.Exists(target) && Directory.Exists(displaced))
                            Directory.Move(displaced, target);
                        throw;
                    }
                }
                catch (Exception swapEx)
                {
                    // If the original folder is back in place, recover its IIS state.
                    // Otherwise keep IIS stopped and report the unsafe recovery state.
                    if (Directory.Exists(target) && !Directory.Exists(displaced))
                    {
                        try { await RestoreOriginalIisStatesAsync(profile); }
                        catch (Exception recoveryEx)
                        {
                            try { InternalDiagnostics.Record(recoveryEx, "Restore IIS after rollback folder swap failure"); }
                        catch { }
                            throw new AggregateException("Rollback folder swap failed and IIS state recovery also failed.", swapEx, recoveryEx);
                        }
                    }
                    throw;
                }
                // Preserve the displaced release until IIS state and HTTP health are
                // verified. A successful folder swap alone does not prove recovery;
                // retain the prior payload for manual recovery if later steps fail.
                if (Directory.Exists(displaced))
                    _runner.Report("[ROLLBACK] Displaced release retained for manual recovery: " + displaced);
            }
            finally
            {
                if (Directory.Exists(prepared))
                {
                    try { Directory.Delete(prepared, recursive: true); }
                    catch (Exception ex)
                    {
                        // Cleanup runs in finally; never replace the primary
                        // recovery error or prevent subsequent IIS restoration.
                        try { InternalDiagnostics.Record(ex, "Cleanup prepared rollback folder"); }
                        catch { }
                    }
                }
            }
            await CompleteRestoredReleaseAsync(profile, target, recoveryToken);
            return;
        }
        var appcmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        if (File.Exists(appcmd))
        {
            // A failed STOP or site-path probe must not strand a versioned
            // deployment offline before its IIS configuration is changed.
            string? current;
            try
            {
                // A missing or unusable previous release cannot be recovered.
                // Reject it before stopping the currently configured site.
                if (string.IsNullOrWhiteSpace(previousSitePath)
                    || !Directory.Exists(previousSitePath)
                    || (!string.IsNullOrWhiteSpace(failedPublishFolder) && PathsEqual(previousSitePath, failedPublishFolder)))
                    throw new IOException("Recovery blocked: no valid previous site path. IIS and failed files preserved for manual recovery.");
                DeploymentPathSafety.RequireApplicationDirectory(previousSitePath);
                DeploymentPathSafety.RequirePlainTree(previousSitePath);
                await StopSiteForDeploymentAsync(profile, recoveryToken);
                current = await GetSitePhysicalPathAsync(profile, recoveryToken);
                if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(failedPublishFolder)
                    || !PathsEqual(current, failedPublishFolder))
                    throw new IOException("Recovery could not prove the active IIS path; failed files preserved for manual review.");
            }
            catch (Exception preflightEx)
            {
                try { await RestoreOriginalIisStatesAsync(profile); }
                catch (Exception iisRecoveryEx)
                {
                    try { InternalDiagnostics.Record(iisRecoveryEx, "Restore IIS after versioned rollback preflight failure"); }
                    catch { }
                    throw new AggregateException("Versioned rollback preflight failed and original IIS states could not be restored.", preflightEx, iisRecoveryEx);
                }
                throw;
            }
            if (!string.IsNullOrWhiteSpace(current) && !string.IsNullOrWhiteSpace(failedPublishFolder) && PathsEqual(current, failedPublishFolder))
            {
                if (!string.IsNullOrWhiteSpace(previousSitePath) && Directory.Exists(previousSitePath) && !PathsEqual(previousSitePath, failedPublishFolder))
                {
                    // The previous release may have been replaced by an unsafe
                    // directory after preflight and IIS STOP. Validate again
                    // immediately before changing the active IIS physical path.
                    try
                    {
                        DeploymentPathSafety.RequireApplicationDirectory(previousSitePath);
                        DeploymentPathSafety.RequirePlainTree(previousSitePath);
                        foreach (var relative in GetPersistentDirectories(profile, previousSitePath)
                            .Union(GetPersistentDirectories(profile, failedPublishFolder), StringComparer.OrdinalIgnoreCase))
                        {
                            var prior = DeploymentPathSafety.RelativeFile(previousSitePath, relative);
                            var live = DeploymentPathSafety.RelativeFile(failedPublishFolder, relative);
                            if (!Directory.Exists(prior) || !Directory.Exists(live))
                                throw new IOException("Persistent directories differ; both releases have been retained: " + relative);
                            VerifyRecoveryInventory(prior, CaptureRecoveryInventory(live, recoveryToken), recoveryToken);
                        }
                    }
                    catch (Exception validationEx)
                    {
                        try { await RestoreOriginalIisStatesAsync(profile); }
                        catch (Exception iisRecoveryEx)
                        {
                            try { InternalDiagnostics.Record(iisRecoveryEx, "Restore IIS after versioned rollback previous-path revalidation failure"); }
                            catch { }
                            throw new AggregateException("Previous release path became unsafe and original IIS states could not be restored.", validationEx, iisRecoveryEx);
                        }
                        throw;
                    }
                    _runner.Report($"[ROLLBACK] Restoring IIS site '{profile.SiteName}' to previous path: {previousSitePath}");
                    try
                    {
                        await RunRollbackCommandCheckedAsync(appcmd, $"set vdir /vdir.name:\"{profile.SiteName}/\" /physicalPath:\"{previousSitePath}\"", "restore previous site path");
                    }
                    catch (Exception pathRecoveryEx)
                    {
                        // appcmd can fail after a partial mutation. Verify the actual
                        // IIS path before restarting the original service states.
                        string? actualPath;
                        try { actualPath = await GetSitePhysicalPathAsync(profile, recoveryToken); }
                        catch (Exception probeEx)
                        {
                            throw new AggregateException("Versioned rollback path change failed and the active IIS path could not be verified; IIS remains stopped for manual recovery.", pathRecoveryEx, probeEx);
                        }
                        if (!string.IsNullOrWhiteSpace(actualPath)
                            && (PathsEqual(actualPath, previousSitePath) || PathsEqual(actualPath, failedPublishFolder!)))
                        {
                            try { await RestoreOriginalIisStatesAsync(profile); }
                            catch (Exception iisRecoveryEx)
                            {
                                throw new AggregateException("Versioned rollback path change failed and IIS state recovery also failed.", pathRecoveryEx, iisRecoveryEx);
                            }
                        }
                        throw new IOException("Versioned rollback path change failed; current IIS path was inspected and the original error is preserved.", pathRecoveryEx);
                    }
                    // A successful appcmd exit does not prove the IIS vdir points
                    // at the recovered release. Verify before starting the site.
                    var verifiedPreviousPath = await GetSitePhysicalPathAsync(profile, recoveryToken);
                    if (string.IsNullOrWhiteSpace(verifiedPreviousPath)
                        || !PathsEqual(verifiedPreviousPath, previousSitePath))
                    {
                        var verificationEx = new IOException("Versioned rollback path verification failed after appcmd; recovery is unverified.");
                        // If appcmd reported success but IIS still points at the
                        // original failed release, no path swap took effect. Restore
                        // the pre-attempt IIS state instead of stranding it stopped.
                        if (!string.IsNullOrWhiteSpace(verifiedPreviousPath)
                            && PathsEqual(verifiedPreviousPath, failedPublishFolder!))
                        {
                            try { await RestoreOriginalIisStatesAsync(profile); }
                            catch (Exception iisRecoveryEx)
                            {
                                try { InternalDiagnostics.Record(iisRecoveryEx, "Restore IIS after versioned rollback path verification mismatch"); }
                                catch { }
                                throw new AggregateException("Versioned rollback path verification failed and IIS state recovery also failed.", verificationEx, iisRecoveryEx);
                            }
                        }
                        throw verificationEx;
                    }
                    await CompleteRestoredReleaseAsync(profile, verifiedPreviousPath, recoveryToken);
                }
                else
                {
                    // The previous release can disappear between preflight and
                    // the IIS path mutation. Nothing has been changed in IIS yet.
                    var missingPrevious = new IOException("Recovery blocked: previous site path became unavailable after IIS STOP. Failed files preserved for manual recovery.");
                    try { await RestoreOriginalIisStatesAsync(profile); }
                    catch (Exception iisRecoveryEx)
                    {
                        try { InternalDiagnostics.Record(iisRecoveryEx, "Restore IIS after previous release disappeared during versioned rollback"); }
                        catch { }
                        throw new AggregateException("Previous release became unavailable and original IIS states could not be restored.", missingPrevious, iisRecoveryEx);
                    }
                    throw missingPrevious;
                }
            }
            else throw new IOException("Recovery could not prove the active IIS path; failed files preserved for manual review.");
        }
        else throw new IOException("IIS unavailable during recovery; files preserved.");

        // IIS recovery does not prove that the caller-supplied folder is an owned,
        // disposable artifact. Retain it for inspection rather than deleting a tree.
        _runner.Report("[CLEANUP] Failed release retained for manual review: " + failedPublishFolder);
    }

    private async Task CompleteRestoredReleaseAsync(DeploymentProfile profile, string restoredRoot, CancellationToken recoveryToken)
    {
        // The filesystem swap, IIS state, HTTP response and release identity
        // are separate observations. Keep the durable journal honest on each.
        const string pending = "FILES_RESTORED / IIS_HTTP_NOT_VERIFIED";
        _iisAttempt?.RecordRecovery(pending);
        _runner.Report("[ROLLBACK] " + pending);
        try { await RestoreOriginalIisStatesAsync(profile); }
        catch (Exception ex) { throw new IOException("FILES_RESTORED / IIS_RECOVERY_FAILED: " + ex.Message, ex); }

        if ((!_advancedHealthCheckForAttempt && !IsFullRedeployRecovery) ||
            _initialIisStates is not { Site: "Started", Pool: "Started" })
        {
            const string skipped = "FILES_RESTORED / ORIGINAL_IIS_STATES_VERIFIED / HTTP_NOT_CHECKED";
            _iisAttempt?.RecordRecovery(skipped);
            _runner.Report("[ROLLBACK] " + skipped);
            ResolveIisAttempt();
            return;
        }

        var recoveredHealth = await HealthCheckAsync(profile, recoveryToken);
        if (!recoveredHealth.Ok)
        {
            _iisAttempt?.RecordRecovery("FILES_RESTORED / HTTP_CHECK_FAILED");
            throw new IOException("FILES_RESTORED / HTTP_CHECK_FAILED: " + recoveredHealth.Detail);
        }
        const string reachable = "FILES_RESTORED / HTTP_HEALTH_PASS / RELEASE_IDENTITY_NOT_VERIFIED";
        _iisAttempt?.RecordRecovery(reachable);
        if (ExistsRegularFile(Path.Combine(restoredRoot, "gwd-release-integrity.json")) ||
            ExistsRegularFile(Path.Combine(restoredRoot, BrowserReleaseManifest)) ||
            ExistsRegularFile(Path.Combine(restoredRoot, ClassicReleaseManifest)))
        {
            var api = await VerifyRunningApiReleaseEvidenceAsync(profile, restoredRoot, recoveryToken, recoveryProbe: false);
            if (!api.Ok) throw new IOException("Rollback API identity verification failed: " + api.Detail);
            var frontend = await VerifyRunningFrontendReleaseEvidenceAsync(profile, restoredRoot, recoveryToken, recoveryProbe: false);
            if (!frontend.Ok) throw new IOException("Rollback frontend identity verification failed: " + frontend.Detail);
            // A successful optional probe can mean skipped, compatible, or only
            // a marker/label match. Retain the actual evidence, not an aggregate claim.
            var evidence = $"{reachable} / API_EVIDENCE={api.Evidence} / FRONTEND_EVIDENCE={frontend.Evidence}";
            _iisAttempt?.RecordRecovery(evidence);
            _runner.Report("[ROLLBACK] " + evidence);
        }
        else _runner.Report("[ROLLBACK] " + reachable + " (legacy release without manifest).");

        ResolveIisAttempt();
    }

    public void MarkDeploymentSuccessful(string publishFolder)
    {
        if(_iisAttempt is null)throw new IOException("No deployment attempt can publish a success marker.");
        _iisAttempt.RequireCompletionEvidence(publishFolder);
        if(_configuredPublishFolder is null||!PathsEqual(_configuredPublishFolder,publishFolder))
            throw new IOException("Deployment success path differs from the configured release.");
        DeploymentPathSafety.RequirePlainTree(publishFolder);
        if(File.Exists(Path.Combine(publishFolder,TechnologyPackageOnlyMarker)))
            throw new IOException("Package-only output cannot be marked as a successful deployment.");
        if(_classicActivation is not null||File.Exists(Path.Combine(publishFolder,ClassicReleaseManifest)))
        {
            if(_classicActivation is not { } classic||(_advancedHealthCheckForAttempt&&ExtendedReleaseEnabled&&!_classicLiveVerified)||_iisAttempt is not {IsDisposed:false,Resolved:false}||
                _iisAttempt.Id!=classic.Attempt||!PathsEqual(publishFolder,classic.Target)||
                WorkspaceSynchronizer.Hash(Path.Combine(publishFolder,ClassicReleaseManifest))!=classic.ManifestSha||
                ReadClassicRelease(publishFolder,CancellationToken.None).OperationId!=classic.OperationId)
                throw new IOException("Classic deployment success requires current attempt, disk and live application health proof.");
        }
        if(_initialProvisionPending is not null&&(!_initialProvisionVerified||!_initialAutostartVerified||
            _iisAttempt is not {IsDisposed:false,Resolved:false}||!PathsEqual(publishFolder,_initialProvisionPending.Root)))
            throw new IOException("Initial IIS target cannot be marked successful until its verified startup policy is committed.");
        if(_browserActivation is not null||File.Exists(Path.Combine(publishFolder,BrowserReleaseManifest)))
        {
            if(_browserActivation is not { } browser||(_advancedHealthCheckForAttempt&&ExtendedReleaseEnabled&&!_browserLiveVerified)||_iisAttempt is not {IsDisposed:false,Resolved:false}||
                _iisAttempt.Id!=browser.Attempt||!PathsEqual(publishFolder,browser.Target)||
                WorkspaceSynchronizer.Hash(Path.Combine(publishFolder,BrowserReleaseManifest))!=browser.ManifestSha||
                ReadBrowserRelease(publishFolder,CancellationToken.None).OperationId!=browser.OperationId)
                throw new IOException("Browser deployment success requires current attempt, disk and live HTTP release proof.");
        }
        if (_minimalTransfer is { } transfer &&
            (!PathsEqual(transfer.Target, publishFolder) || transfer.AttemptId != _iisAttempt.Id ||
             !string.Equals(ReadIncompletePayloadMarker(publishFolder), transfer.AttemptId, StringComparison.Ordinal)))
            throw new IOException("Direct-transfer completion marker does not identify the current owned attempt; recovery evidence retained.");
        if (_iisAttempt is { RequiresFullRedeploy: true })
        {
            if (!HasIncompletePayload(publishFolder))
                throw new IOException("Recovery completion marker is missing; prior journal retained.");
            _iisAttempt.ConfirmVerifiedRedeploy();
        }
        var marker = Path.Combine(publishFolder, ".deployment-incomplete");
        var success = Path.Combine(publishFolder, ".deployment-success");
        var pending = success + "." + Guid.NewGuid().ToString("N") + ".tmp";
        // Never clear the incomplete marker before the success record has been
        // published. A crash between the two operations must leave at least the
        // incomplete marker for manual recovery review.
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(DateTime.Now.ToString("O")));
                stream.Flush(flushToDisk: true);
            }
            // Same-directory rename: publication precedes incomplete-marker cleanup.
            var successHash = _canUndoMinimal ? WorkspaceSynchronizer.Hash(pending) : null;
            File.Move(pending, success, overwrite: true);
            RecordMinimalWrite(success, successHash);
            if (File.Exists(marker))
            {
                File.Delete(marker);
                RecordMinimalWrite(marker, null);
                if (File.Exists(marker))
                    throw new IOException("Deployment completion marker could not be cleared: " + marker);
            }
            _recoveryReleaseVerified = true;
        }
        finally
        {
            if (File.Exists(pending))
            {
                try { File.Delete(pending); }
                catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Cleanup temporary deployment success marker"); } catch { } }
            }
        }
    }

    private static bool PathsEqual(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Compare deployment paths"); } catch { } return string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
    }

    public async Task RestartAppAsync(DeploymentProfile profile, CancellationToken ct = default)
    {
        var iis = Iis();
        if(_iisAttempt is {IsDisposed:false})
            await ObserveOwnedIisTargetAsync(profile, ct);
        else
            await iis.ObserveExclusiveAsync(profile.SiteName, profile.AppPoolName, ct);
        // TransitionAsync still reads current state immediately before each
        // mutation and polls it afterwards; never reuse this observation.
        await iis.TransitionAsync("apppool", profile.AppPoolName, "Started", ct);
        await iis.TransitionAsync("site", profile.SiteName, "Started", ct);
    }

    public sealed record HealthCheckResult(bool Ok, string Detail, string Classification, int? HttpStatus = null, string? Url = null)
    {
        public int? Attempts { get; init; }
    }

    public async Task<HealthCheckResult> HealthCheckAsync(DeploymentProfile profile, CancellationToken ct = default)
    {
        try
        {
            var iis = Iis();
            var site = await iis.StateAsync("site", profile.SiteName, ct);
            var pool = await iis.StateAsync("apppool", profile.AppPoolName, ct);
            if (site == "Unknown" || pool == "Unknown") return new(false, $"site={site}; pool={pool}", "IIS_MANAGEMENT_FAILURE");
            if (site != "Started") return new(false, "IIS site is " + site, "IIS_SITE_DOWN");
            if (pool != "Started") return new(false, "IIS app pool is " + pool, "IIS_APPPOOL_DOWN");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(false, ex.Message, "IIS_MANAGEMENT_FAILURE"); }

        if(FullSha256Enabled && File.Exists(Path.Combine(profile.HostingRoot,ClassicReleaseManifest)))
        {
            try
            {
                var classic=ReadClassicRelease(profile.HostingRoot,ct);
                HealthCheckResult? result=null;
                for(var retry=0;retry<4;retry++)
                {
                    result=await VerifyClassicHttpAsync(profile,profile.HostingRoot,classic,ct);
                    if(result.Ok)return result;
                    if(retry<3)await Task.Delay(TimeSpan.FromSeconds(2*(retry+1)),ct);
                }
                return result!;
            }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {return new(false,SecretRedactor.Redact(ex.Message),"CLASSIC_RELEASE_INVALID");}
        }
        if(FullSha256Enabled && File.Exists(Path.Combine(profile.HostingRoot,BrowserReleaseManifest)))
        {
            try
            {
                var release=ReadBrowserRelease(profile.HostingRoot,ct);
                HealthCheckResult? result=null;
                for(var retry=0;retry<4;retry++)
                {
                    result=await VerifyBrowserHttpAsync(profile,profile.HostingRoot,release,ct);
                    if(result.Ok)return result;
                    if(retry<3)await Task.Delay(TimeSpan.FromSeconds(2*(retry+1)),ct);
                }
                return result!;
            }
            catch(Exception ex) when(ex is not OperationCanceledException)
            {return new(false,SecretRedactor.Redact(ex.Message),"BROWSER_RELEASE_INVALID");}
        }

        var host = IisEndpoint.LocalHost(profile);
        var path = string.IsNullOrWhiteSpace(profile.HealthPath) ? "/" : profile.HealthPath;
        if (!path.StartsWith('/')) path = "/" + path;
        var url = $"http://{host}:{profile.HttpPort}{path}";
        using var http = IisEndpoint.LocalClient(profile, TimeSpan.FromSeconds(12));
        HealthCheckResult? last = null;
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var response = await http.GetAsync(url, ct);
                var body = await response.Content.ReadAsStringAsync(ct);
                if (body.Length > 4000) body = body[..4000] + "\r\n[response truncated]";
                var status = (int)response.StatusCode;
                var protocolMismatch = IsHttpProtocolMismatch(status, response.Headers.Location, body);
                var classification = protocolMismatch ? "HTTP_PROTOCOL_MISMATCH" :
                    status == 500 && body.Contains("500.30", StringComparison.OrdinalIgnoreCase)
                    ? "ASP.NET_CORE_STARTUP_FAILURE_500_30"
                    : status == 404 ? "HEALTH_ENDPOINT_NOT_FOUND"
                    : response.IsSuccessStatusCode ? "HEALTHY" : "HTTP_FAILURE";
                var detail = $"Layer IIS: Site/AppPool Started. Layer HTTP/Application: {status} {response.StatusCode} — {url} (attempt {attempt}/4)";
                if (classification == "ASP.NET_CORE_STARTUP_FAILURE_500_30")
                    detail += "\r\nASP.NET Core failed to start (500.30). See the scoped startup exception and Application Event Log.";
                else if (!response.IsSuccessStatusCode)
                    detail += "\r\nResponse body omitted from the dialog; detailed diagnostics are in the log.";
                last = new(response.IsSuccessStatusCode && !protocolMismatch, detail, classification, status, url) { Attempts = attempt };
                if (last.Ok) return last;
                if (protocolMismatch)
                    return last with { Detail = "HTTP-only deployment: the application or IIS requires HTTPS. No certificate, binding, or environment change was made. " + last.Detail };
                if (classification == "HEALTH_ENDPOINT_NOT_FOUND" && path != "/" && !_sqliteStartupAuthorizationIssued &&
                    _iisAttempt is not { RequiresFullRedeploy: true })
                {
                    try
                    {
                        var rootUrl = $"http://{host}:{profile.HttpPort}/";
                        using var rootResponse = await http.GetAsync(rootUrl, ct);
                        if (rootResponse.IsSuccessStatusCode)
                            return new(true, $"Configured health endpoint returned 404, but application root is reachable: {(int)rootResponse.StatusCode} {rootResponse.StatusCode} — {rootUrl}. No rollback required for a missing optional endpoint.", "HEALTH_ENDPOINT_MISSING_APP_REACHABLE", (int)rootResponse.StatusCode, rootUrl) { Attempts = attempt };
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _runner.Report("[HEALTH] Root fallback after health-endpoint 404 failed: " + ex.Message); }
                }
                // A persistent startup crash benefits from one short retry, while warm-up/transient failures get all retries.
                if (classification == "ASP.NET_CORE_STARTUP_FAILURE_500_30" && attempt >= 2) break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                last = new(false, $"Layer IIS: Site/AppPool Started. Layer HTTP: request failed — {url} (attempt {attempt}/4)\r\n{ex.Message}", "HTTP_UNREACHABLE", null, url) { Attempts = attempt };
            }
            if (attempt < 4) await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
        }
        return last ?? new(false, $"Health check did not complete — {url}", "UNKNOWN", null, url);
    }

    public async Task<string> CollectStartupDiagnosticsAsync(DeploymentProfile profile, string publishFolder, HealthCheckResult health, CancellationToken ct = default)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("=== V71 POST-DEPLOY STARTUP DIAGNOSTICS ===");
        sb.AppendLine($"Classification: {health.Classification}");
        sb.AppendLine($"URL: {health.Url ?? "(none)"}");
        sb.AppendLine($"HTTP: {(health.HttpStatus?.ToString() ?? "n/a")}");
        sb.AppendLine(health.Detail);
        sb.AppendLine();
        try
        {
            var appcmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
            if (File.Exists(appcmd))
            {
                var pool = await Iis().CheckedAsync($"list apppool /name:\"{profile.AppPoolName}\"", ct);
                var site = await Iis().CheckedAsync($"list site /name:\"{profile.SiteName}\"", ct);
                sb.AppendLine("--- IIS ---"); sb.AppendLine(pool.Output); sb.AppendLine(site.Output);
            }
            var dotnet = await _runner.RunAsync("dotnet", "--list-runtimes", ct: ct, timeout: TimeSpan.FromSeconds(10));
            sb.AppendLine("--- Installed .NET runtimes ---"); sb.AppendLine(dotnet.Output);
        }
        catch (Exception ex) { sb.AppendLine("Runtime/IIS diagnostic warning: " + ex.Message); }

        try
        {
            var webConfig = Path.Combine(publishFolder, "web.config");
            if (File.Exists(webConfig))
            {
                var xml = File.ReadAllText(webConfig);
                xml = Regex.Replace(xml, "(?is)<connectionStrings.*?</connectionStrings>", "<connectionStrings>[REDACTED]</connectionStrings>");
                xml = Regex.Replace(xml, @"(?i)(password|pwd|user id|uid)\s*=\s*[^;""']+", "$1=[REDACTED]");
                sb.AppendLine("--- web.config (secrets redacted) ---"); sb.AppendLine(xml.Length > 12000 ? xml[..12000] + "\r\n[truncated]" : xml);
            }
        }
        catch (Exception ex) { sb.AppendLine("web.config diagnostic warning: " + ex.Message); }

        try
        {
            var candidates = Directory.Exists(publishFolder)
                ? Directory.EnumerateFiles(publishFolder, "*.log", SearchOption.AllDirectories)
                    .Where(x => Path.GetFileName(x).StartsWith("stdout", StringComparison.OrdinalIgnoreCase) || x.Contains("Logs", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(File.GetLastWriteTimeUtc).Take(4).ToArray() : Array.Empty<string>();
            foreach (var file in candidates)
            {
                var text = File.ReadAllText(file);
                if (text.Length > 12000) text = text[^12000..];
                text = Regex.Replace(text, @"(?i)(password|pwd)\s*[=:]\s*\S+", "$1=[REDACTED]");
                sb.AppendLine($"--- log: {file} ---"); sb.AppendLine(text);
            }
        }
        catch (Exception ex) { sb.AppendLine("stdout/log diagnostic warning: " + ex.Message); }

        try
        {
            var ps = "Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=(Get-Date).AddMinutes(-10)} -ErrorAction SilentlyContinue | " +
                     "Where-Object { $_.ProviderName -match 'IIS|AspNetCore|.NET Runtime|Application Error' } | " +
                     "Select-Object -First 30 TimeCreated,ProviderName,Id,LevelDisplayName,Message | Format-List";
            var ev = await _runner.RunAsync("powershell.exe", "-NoProfile -NonInteractive -Command \"" + ps.Replace("\"", "`\"") + "\"", ct: ct, timeout: TimeSpan.FromSeconds(15));
            sb.AppendLine("--- Windows Application Event Log (last 10 min) ---");
            sb.AppendLine(ev.Output); if (!string.IsNullOrWhiteSpace(ev.Error)) sb.AppendLine(ev.Error);
        }
        catch (Exception ex) { sb.AppendLine("Event Log diagnostic warning: " + ex.Message); }
        return SecretRedactor.Redact(sb.ToString());
    }

    public async Task CollectIisFailureDiagnosticsAsync(DeploymentProfile profile)
    {
        var ps = "Get-WinEvent -FilterHashtable @{LogName='System';StartTime=(Get-Date).AddHours(-1)} -ErrorAction Stop | Where-Object {$_.ProviderName -match 'WAS|W3SVC'} | Select-Object -First 30 TimeCreated,ProviderName,Id,Message | Format-List";
        await IisDiagnostics.CollectAsync(
            async command => { await Iis().CheckedAsync(command, CancellationToken.None); },
            () => _runner.RunAsync("powershell.exe", "-NoProfile -NonInteractive -Command \"" + ps + "\"", ct: CancellationToken.None, timeout: TimeSpan.FromSeconds(15)),
            profile.SiteName, profile.AppPoolName, ReportIis);
        _runner.Report("[MANUAL RECOVERY] Inspect read-only appcmd site/pool states, binding, physical path and WAS/W3SVC events. Retain backup and attempt journal. Repair IIS management with an administrator before explicitly starting only the intended site/pool. Verify HTTP health and deployed release. Clear unresolved markers only after verification. GWD does not reset IIS or restart Windows services.");
    }

    // Source integrity gate: never discover a frontend from excluded build or workspace directories.
    // A valid frontend belongs to the same API project tree as the selected backend.
    private static string? FindClientFolder(DeploymentProfile profile)
    {
        if(!Directory.Exists(profile.SourceFolder)||!File.Exists(profile.ApiProjectPath))return null;
        var evidence=GenericSourceDiscovery.FindFrontend(profile.SourceFolder,profile.ApiProjectPath);
        if(evidence.Required&&evidence.Root is null)throw new InvalidOperationException(evidence.Detail);
        return evidence.Root;
    }

    private static void VerifyBuildSourceIdentity(DeploymentProfile profile)
    {
        var api = Path.GetFullPath(profile.ApiProjectPath);
        var root = Path.GetFullPath(profile.SourceFolder).TrimEnd(Path.DirectorySeparatorChar);
        if (!api.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            IsGeneratedPath(Path.GetRelativePath(root, api)))
            throw new InvalidOperationException("SOURCE_INTEGRITY: Backend project must be inside the canonical Source Root, not a worktree.");
        if (profile.RequiresNode)
        {
            var frontend = FindClientFolder(profile) ?? throw new InvalidOperationException("SOURCE_INTEGRITY: Expected associated frontend project is missing.");
            if (IsGeneratedPath(Path.GetRelativePath(root, frontend)))
                throw new InvalidOperationException("SOURCE_INTEGRITY: Frontend is inside an excluded or worktree path.");
        }
    }

    // The deadline applies to preparing the replacement, never to the directory swap.
    // File.Copy itself is synchronous; cancellation is checked between files only.
    private static void CopyRecoveryPayloadWithDeadline(string source, string destination, Dictionary<string,string> approvedInventory)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            VerifyRecoveryInventory(source, approvedInventory, deadline.Token);
            BackupIntegrity.CopyNewTree(source, destination, deadline.Token);
            VerifyRecoveryInventory(destination, approvedInventory, deadline.Token);
            VerifyRecoveryInventory(source, approvedInventory, deadline.Token);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Recovery preparation exceeded 10 minutes; folder replacement was not started.", ex);
        }
    }

    private sealed record RecoveryBackup(string AttemptId, string Target, Dictionary<string, string> Inventory,
        string? Id = null, string? Project = null, DateTime? CreatedUtc = null, string? RecoveryPointId = null, string? RecoveryManifestSha = null);

    private RecoveryBackup RequireCompleteRollback(DeploymentProfile profile, string rollback, string target, out string payload)
    {
        if (_iisAttempt is null || _iisAttempt.IsDisposed || _activeRollbackFolder != rollback ||
            _activeRollbackManifestSha is null)
            throw new IOException("Rollback source is not owned by the current locked attempt.");
        _iisAttempt.AssertOwnership();
        using var receipt = RecoveryReceiptLease<RecoveryBackup>.Open(rollback + ".complete.json", _activeRollbackManifestSha);
        var manifest=receipt.Value;
        if (manifest.AttemptId != _iisAttempt.Id || !PathsEqual(manifest.Target, target) || manifest.Inventory is null)
            throw new IOException("Rollback completion manifest does not match this attempt and target.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var bound = ResolveApplicationPayload(profile, rollback, manifest, deadline.Token);
        payload = bound.Folder;
        return manifest with { Inventory = bound.Inventory };
    }

    private static Dictionary<string, string> CaptureRecoveryInventory(string root, CancellationToken ct,
        WorkspaceSynchronizer.SequentialHashReader? stagingHashes = null)
    {
        DeploymentPathSafety.Normalize(root);
        var inventory = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string directory)
        {
            ct.ThrowIfCancellationRequested();
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Recovery payload contains a reparse point: " + directory);
            inventory.Add("D:" + Path.GetRelativePath(root, directory), "");
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                ct.ThrowIfCancellationRequested();
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Recovery payload contains a reparse point: " + file);
                string digest;
                if (stagingHashes is not null)
                    digest = stagingHashes.Read(file, ct);
                else
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                    digest = Convert.ToHexString(SHA256.HashData(stream));
                }
                inventory.Add("F:" + Path.GetRelativePath(root, file), digest);
            }
            foreach (var child in Directory.EnumerateDirectories(directory)) Visit(child);
        }
        Visit(root);
        return inventory;
    }

    private static void VerifyRecoveryInventory(string root, Dictionary<string, string> expected, CancellationToken ct,
        WorkspaceSynchronizer.SequentialHashReader? stagingHashes = null)
    {
        var actual = CaptureRecoveryInventory(root, ct, stagingHashes);
        if (actual.Count != expected.Count || expected.Any(pair => !actual.TryGetValue(pair.Key, out var hash) || hash != pair.Value))
            throw new IOException("Recovery payload SHA256/directory inventory mismatch: " + root);
    }

    private static void CopyDirectory(string sourceDir, string destinationDir, CancellationToken ct = default,
        List<PostSuccessArtifactCleanup.Entry>? copiedEntries = null)
    {
        DeploymentPathSafety.RequireSeparate(sourceDir, destinationDir);
        DeploymentPathSafety.RequirePlainTree(sourceDir);
        DeploymentPathSafety.RequirePlainTree(destinationDir);
        CopyDirectoryContents(sourceDir, destinationDir, ct, copiedEntries, sourceDir);
    }

    private static void CopyDirectoryContents(string sourceDir, string destinationDir, CancellationToken ct,
        List<PostSuccessArtifactCleanup.Entry>? copiedEntries = null, string? inventoryRoot = null)
    {
        ct.ThrowIfCancellationRequested();
        DeploymentPathSafety.Normalize(sourceDir);
        DeploymentPathSafety.Normalize(destinationDir);
        Directory.CreateDirectory(destinationDir);
        // Capture subdirectories in the same scan, keeping files before children
        // and closing the search handle before descending.
        List<string>? children = null;
        foreach (var entry in new DirectoryInfo(sourceDir).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (entry is DirectoryInfo)
            {
                (children ??= new List<string>()).Add(entry.FullName);
                continue;
            }
            var file = entry.FullName;
            var target = Path.Combine(destinationDir, entry.Name);
            DeploymentPathSafety.Normalize(file);
            DeploymentPathSafety.Normalize(target);
            File.Copy(file, target, overwrite: true);
            if (copiedEntries is not null)
                copiedEntries.Add(PostSuccessArtifactCleanup.Describe(inventoryRoot!, file, false));
        }
        if (children is null) return;
        foreach (var directory in children)
        {
            ct.ThrowIfCancellationRequested();
            if (copiedEntries is not null)
                copiedEntries.Add(PostSuccessArtifactCleanup.Describe(inventoryRoot!, directory, true));
            CopyDirectoryContents(directory, Path.Combine(destinationDir, Path.GetFileName(directory)), ct, copiedEntries, inventoryRoot);
        }
    }

    internal static void RequireFullIisHostingPath(DeploymentProfile profile)
    {
        if (profile.BuildMode != "Full IIS Deploy" || profile.TargetMode != "Local Server") return;
        if (profile.UseDefaultIisWebsite)
            throw new IOException("IIS_SHARED_ROOT_FORBIDDEN: Full IIS Deploy requires a dedicated site and application folder. Select New or an existing dedicated site in IIS settings.");
        IisHostingPathPolicy.RequireDedicatedRoot(profile.HostingRoot);
    }

    // Advisory path validation only; not ownership or mutation authorization.
    internal static void ValidateLocationReadOnly(DeploymentProfile profile)
    {
        if (profile.TargetMode != "Local Server" || string.IsNullOrWhiteSpace(profile.ApplicationName) ||
            string.IsNullOrWhiteSpace(profile.SiteName))
            throw new InvalidOperationException("Local deployment identity is incomplete.");
        DatabaseContract.RequireSelection(profile);
        RequireFullIisHostingPath(profile);
        if (profile.UseDefaultIisWebsite &&
            (!string.Equals(profile.HostingRoot.TrimEnd('\\'), @"C:\inetpub\wwwroot", StringComparison.OrdinalIgnoreCase) ||
                profile.HttpPort != 80 || profile.DeploymentLayout != "Single Folder"))
            throw new InvalidOperationException("Default website settings need confirmation.");
        ValidateDeploymentPaths(profile);
    }

    private static void ValidateDeploymentPaths(DeploymentProfile profile)
    {
        ProjectStorage.Validate(profile);
        DeploymentPathSafety.RequireApplicationDirectory(profile.HostingRoot);
        var staging = Path.Combine(DeploymentPathSafety.RequireApplicationDirectory(profile.DeploymentRoot), "Staging");
        DeploymentPathSafety.RequireSeparate(profile.HostingRoot, staging);
        DeploymentPathSafety.RequireSeparate(profile.HostingRoot, ProjectStorage.Data(profile));
        // Protect configured and historical backup paths from overlap even
        // when disabled. Check an actual backup volume only when needed.
        var backup = profile.CreateBackupBeforeDeployment ? GetRollbackRoot(profile) : null;
        var backupContainers = new[]
        {
            string.IsNullOrWhiteSpace(profile.BackupRoot) ? null :
                Path.Combine(profile.BackupRoot, SanitizeFolderName(profile.ApplicationName)),
            Path.Combine(profile.DeploymentRoot, "Backups", SanitizeFolderName(profile.ApplicationName)),
            backup
        }.Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var container in backupContainers)
        {
            DeploymentPathSafety.RequireSeparate(profile.HostingRoot, container);
            DeploymentPathSafety.RequireSeparate(staging, container);
        }
        var activeSource = string.Equals(profile.BuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase)
            ? profile.ReadyPublishFolder : profile.SourceFolder;
        foreach (var source in new[] { activeSource }.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            DeploymentPathSafety.RequireSeparate(profile.HostingRoot, source);
            DeploymentPathSafety.RequireSeparate(staging, source);
            foreach (var container in backupContainers)
                DeploymentPathSafety.RequireSeparate(container, source);
        }
    }

    // Plan the entire base/Production pair before writing either file or
    // provisioning SQL. A malformed override cannot leave a partial rewrite.
    private sealed record ConnectionSettingsPlan(string Path,JsonObject Root,JsonObject Strings,string[] Keys,string Original);
    private static List<ConnectionSettingsPlan> InspectPublishedConnectionSettings(string publishFolder,DeploymentProfile profile)
    {
        DatabaseContract.RequireSelection(profile);
        var plans=new List<ConnectionSettingsPlan>();
        if(profile.DatabaseMode==DatabaseContract.None)return plans;
        var named=!string.IsNullOrWhiteSpace(profile.ConnectionStringName);
        foreach(var name in new[]{"appsettings.json","appsettings.Production.json"})
        {
            var path=DeploymentPathSafety.RelativeFile(publishFolder,name);
            if(!SourceMetadata.OptionalFile(path))continue;
            var original=SourceMetadata.ReadText(path,2*1024*1024);
            using var doc=JsonDocument.Parse(original,new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip,MaxDepth=32});
            if(doc.RootElement.ValueKind!=JsonValueKind.Object)
                throw new IOException("Application settings must contain a JSON object.");
            var sections=doc.RootElement.EnumerateObject().Where(x=>x.Name.Equals("ConnectionStrings",StringComparison.OrdinalIgnoreCase)).ToArray();
            if(sections.Length>1)throw new IOException("Ambiguous published ConnectionStrings section.");
            // Never fabricate a ConnectionStrings section for a legacy profile.
            if(sections.Length==0)continue;
            if(sections.Length==1&&sections[0].Value.ValueKind!=JsonValueKind.Object)
                throw new IOException("Published ConnectionStrings override must be an object.");
            if(sections.Length==1&&sections[0].Value.EnumerateObject().GroupBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).Any(g=>g.Count()!=1))
                throw new IOException("Ambiguous connection key in published settings.");
            var node=JsonNode.Parse(original,documentOptions:new JsonDocumentOptions{AllowTrailingCommas=true,CommentHandling=JsonCommentHandling.Skip,MaxDepth=32}) as JsonObject
                ??throw new IOException("Invalid published application settings.");
            var strings=(JsonObject)node[sections[0].Name]!;
            // An unnamed legacy SQL profile may use only one unambiguous,
            // actually declared key across base and Production settings.
            // New profiles already require explicit selection.
            var keys=named?strings.Select(x=>x.Key).Where(x=>x.Equals(profile.ConnectionStringName,StringComparison.OrdinalIgnoreCase)).ToArray():
                strings.Select(x=>x.Key).ToArray();
            if(keys.Length==0)continue;
            foreach(var key in keys)
            {
                if(strings[key] is not JsonValue val||!val.TryGetValue<string>(out var value)||value is null)
                    throw new IOException("Selected published connection must be a string.");
                if(profile.DatabaseMode==DatabaseContract.Local)
                    _=DatabaseContract.RewriteLocalConnection(value,profile);
                else if (DatabaseContract.NeedsSql(profile)) DatabaseContract.RequireSqlConnectionTemplate(value);
                else if (string.IsNullOrWhiteSpace(value) && profile.ExternalConnectionTarget.Length==0) throw new IOException("External connection is empty.");
            }
            plans.Add(new(path,node,strings,keys,original));
        }
        if(plans.Count==0)
            throw new IOException("Selected connection string key was not present in the published settings; no key was fabricated.");
        if(!named&&plans.SelectMany(p=>p.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=1)
            throw new IOException("Multiple connection string keys were found. Select the exact connection string name in Database / Connection Settings; no settings were changed.");
        return plans;
    }

    public void WriteConnectionString(string publishFolder, DeploymentProfile profile)
    {
        var plans=InspectPublishedConnectionSettings(publishFolder,profile);
        if (profile.DatabaseMode == DatabaseContract.External && profile.ExternalConnectionTarget.Length==0) return; // Existing provider owns its connection options.
        // Compute all values first; failed provider validation cannot partially
        // change the base/Production pair. Individual renames are atomic, not
        // a multi-file transaction; a later I/O failure enters normal recovery.
        foreach(var plan in plans)
            foreach(var key in plan.Keys)
                plan.Strings[key]=profile.DatabaseMode==DatabaseContract.Local
                    ?DatabaseContract.RewriteLocalConnection(plan.Strings[key]?.GetValue<string>()??"",profile)
                    :profile.DatabaseMode==DatabaseContract.External ? profile.ExternalConnectionTarget :
                    (profile.BuildMode == "Full IIS Deploy" ? profile.SqlFullDeployConnectionString : null) ?? _sql.BuildConnectionString(profile);
        foreach(var plan in plans)
            if(SourceMetadata.ReadText(plan.Path,2*1024*1024)!=plan.Original)
                throw new IOException("Published connection settings changed after inspection.");
        foreach(var plan in plans)
        {
            var temporary=plan.Path+".gwd-"+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                using(var writer=new StreamWriter(output,new System.Text.UTF8Encoding(false)))
                {
                    writer.Write(plan.Root.ToJsonString(new(){WriteIndented=true}));
                    writer.Flush();output.Flush(true);
                }
                if(SourceMetadata.ReadText(plan.Path,2*1024*1024)!=plan.Original)
                    throw new IOException("Published connection settings changed before replacement.");
                var changedHash = _canUndoMinimal ? WorkspaceSynchronizer.Hash(temporary) : null;
                File.Move(temporary,plan.Path,overwrite:true);
                RecordMinimalWrite(plan.Path, changedHash);
            }
            finally
            {
                if(File.Exists(temporary))
                {
                    try{File.Delete(temporary);}
                    catch(Exception ex){try{InternalDiagnostics.Record(ex,"Remove temporary connection settings");}catch{}}
                }
            }
        }
    }

    public sealed record CleanupCandidate(string Path, DateTime ModifiedUtc, long Bytes, bool IsActive, string Kind);

    public async Task<IReadOnlyList<CleanupCandidate>> DiscoverDeploymentCleanupAsync(DeploymentProfile profile, CancellationToken ct = default)
    {
        // Reserved contract release/data recovery must use its validated
        // operation adapter; never adopt its files into generic cleanup.
        if (_iisAttempt is { IsDisposed: false }) throw new IOException("Cleanup blocked during an active deployment attempt.");
        var activeIisPath = await GetSitePhysicalPathAsync(profile, ct);
        if (string.IsNullOrWhiteSpace(activeIisPath))
        {
            _runner.Report("[CLEANUP] No Previous Deployment Found (site Not Present). Unknown directories are retained; no deletion authorized.");
            return Array.Empty<CleanupCandidate>();
        }
        var active = Path.GetFullPath(activeIisPath);
        if (!Directory.Exists(active)) throw new IOException("Cleanup blocked: active IIS directory does not exist.");
        var hosting = Path.GetFullPath(profile.HostingRoot);
        var parent = Path.GetDirectoryName(hosting) ?? throw new IOException("Hosting parent is unknown.");
        var baseName = Path.GetFileName(hosting.TrimEnd(Path.DirectorySeparatorChar));
        ProjectStorage.Validate(profile);
        var candidates = new List<(string Path, string Kind)>();
        if (Directory.Exists(parent))
        {
            foreach (var directory in Directory.EnumerateDirectories(parent, baseName + ".gwd-previous-*", SearchOption.TopDirectoryOnly))
                candidates.Add((directory, "Previous IIS release"));
            foreach (var directory in Directory.EnumerateDirectories(parent, baseName + ".gwd-displaced-*", SearchOption.TopDirectoryOnly))
                candidates.Add((directory, "Displaced IIS release"));
        }
        var backupRoot = GetRollbackRoot(profile);
        if (Directory.Exists(backupRoot))
            foreach (var directory in Directory.EnumerateDirectories(backupRoot, "*", SearchOption.TopDirectoryOnly))
                candidates.Add((directory, "Application backup"));
        // New recovery points and drill artifacts can be the only coherent
        // database copy. They are never eligible for generic cleanup.
        var recoveryRoot=RecoveryPointContract.Root(profile);
        if(Directory.Exists(recoveryRoot))
            foreach(var directory in Directory.EnumerateDirectories(recoveryRoot,"*",SearchOption.TopDirectoryOnly))
                candidates.Add((directory,"Recovery point (retained)"));
        var drillRoot=RecoveryPointContract.DrillRoot(profile);
        if(Directory.Exists(drillRoot))
            foreach(var directory in Directory.EnumerateDirectories(drillRoot,"*",SearchOption.TopDirectoryOnly))
                candidates.Add((directory,"Restore drill (retained)"));
        var output = new List<CleanupCandidate>
        {
            new(active, Directory.GetLastWriteTimeUtc(active), 0, true, "ACTIVE IIS — protected")
        };
        foreach (var item in candidates.DistinctBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.GetFullPath(item.Path);
            DeploymentPathSafety.RequirePlainTree(path);
            bool isActive = PathsEqual(path, active) || PathsEqual(path, hosting)
                || active.StartsWith(path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                || hosting.StartsWith(path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            // A matching folder name is not proof that GWD created it.
            // Unknown and incomplete recovery artifacts are visible but never deletable here.
            bool verifiedOwnership = item.Kind == "Application backup" && !BackupIntegrity.IsRetiring(path) &&
                File.Exists(path + ".complete.json");
            var retainedRoots = new[] { ProjectStorage.Data(profile), profile.SourceFolder, profile.ReadyPublishFolder,
                profile.WorkspaceRoot, profile.DeploymentRepositoryFolder, profile.InstallerCacheFolder,
                profile.DataProtectionKeyRingPath, profile.DatabaseFilePath, profile.DatabaseCreationDirectory,
                profile.DatabaseBackupRoot, profile.RecoveryBackupRoot };
            bool overlapsData = retainedRoots.Where(x => !string.IsNullOrWhiteSpace(x)).Select(DeploymentPathSafety.Normalize)
                .Any(root => DeploymentPathSafety.Contains(path, root) || DeploymentPathSafety.Contains(root, path));
            bool protectedCandidate = overlapsData || isActive || !verifiedOwnership ||
                item.Kind is "Recovery point (retained)" or "Restore drill (retained)";
            long size = 0;
            if (!isActive)
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse-point file blocks cleanup: " + file);
                    size += new FileInfo(file).Length;
                }
            output.Add(new CleanupCandidate(path, Directory.GetLastWriteTimeUtc(path), size, protectedCandidate,
                verifiedOwnership ? item.Kind : item.Kind + " (unverified — protected)"));
        }
        return output.OrderByDescending(x => x.ModifiedUtc).ToArray();
    }

    public async Task DeleteDeploymentCleanupCandidateAsync(DeploymentProfile profile, string selectedPath, CancellationToken ct = default)
    {
        if (_iisAttempt is { IsDisposed: false }) throw new IOException("Cleanup blocked during an active deployment attempt.");
        using var operation = await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(_appData.Root, ct);
        var candidates = await DiscoverDeploymentCleanupAsync(profile, ct);
        var candidate = candidates.SingleOrDefault(x => PathsEqual(x.Path, selectedPath) && !x.IsActive && x.Kind == "Application backup")
            ?? throw new IOException("This directory has no eligible application backup receipt.");
        var folder = candidate.Path;
        if (!PathsEqual(Path.GetDirectoryName(folder)!, GetApplicationBackupRoot(profile))) throw new IOException("Unexpected backup root.");
        var sidecar = folder + ".complete.json";
        using var receipt = RecoveryReceiptLease<RecoveryBackup>.Open(sidecar);
        var manifest = receipt.Value;
        if (!Guid.TryParseExact(manifest.Id, "N", out _) || !Guid.TryParseExact(manifest.AttemptId, "N", out _) ||
            manifest.Project != profile.ApplicationName || !PathsEqual(manifest.Target, profile.HostingRoot))
            throw new IOException("Selected backup does not match the project and hosting target.");
        var proof = new ApplicationPayloadProof(profile.ApplicationName, profile.SiteName, profile.AppPoolName,
            profile.HostingRoot, manifest.AttemptId, manifest.Inventory);
        using var target = ApplicationBackupRetention.AcquireTargetLease(proof) ?? throw new IOException("IIS target is busy.");
        await RequireRecoveryRootOutsideIisAsync(folder, ct);
        RequirePrivateRecoveryDirectory(folder);
        ApplicationBackupRetention.RequireClearTarget(proof);
        ApplicationBackupRetention.ValidateSuccessfulAttempt(_appData.Root, proof, allowManualBackup: true);
        using var journal = RecoveryReceiptLease<BackupCaptureEvidence>.Open(DeploymentPathSafety.RelativeFile(
            Path.Combine(_appData.Root, "IisAttempts"), manifest.AttemptId + ".json"));
        if (journal.Value.Observations?.Contains("BACKUP_COMPLETE " + receipt.Sha256 + " " + folder, StringComparer.OrdinalIgnoreCase) != true)
            throw new IOException("The successful attempt did not record this exact backup receipt and folder.");
        var settings = _appData.GetSettings();
        if (settings.IsReadOnlyFallback || settings.KeepPreviousDeployment ||
            File.Exists(DeploymentPathSafety.RelativeFile(Path.Combine(profile.DeploymentRoot, "PreviousDeployments"), manifest.AttemptId + ".previous.json")))
            throw new IOException("The previous deployment is protected.");
        VerifyRecoveryInventory(folder, manifest.Inventory, ct);
        if (manifest.RecoveryPointId is null && manifest.RecoveryManifestSha is null)
        {
            using var published = RecoveryReceiptLease<ApplicationPayloadProof>.Open(ApplicationPublishProofPath(profile));
            if (published.Value.Project != proof.Project || published.Value.Site != proof.Site || published.Value.Pool != proof.Pool ||
                !PathsEqual(published.Value.Target, proof.Target)) throw new IOException("Published file evidence belongs to another target.");
            ApplicationBackupRetention.ValidateSuccessfulAttempt(_appData.Root, published.Value);
            ApplicationBackupRetention.RequirePublishedInventory(folder, published.Value.Inventory, manifest.Inventory);
        }
        else if (!Guid.TryParseExact(manifest.RecoveryPointId, "N", out _) || manifest.RecoveryManifestSha is not { Length: 64 } ||
            manifest.Inventory.Count != 1 || manifest.Inventory.GetValueOrDefault("D:.") != "")
            throw new IOException("Unrecognized recovery point reference; directory retained.");
        var retiring = folder + ".retiring.json";
        RecoveryPointContract.WriteComplete(retiring, new { manifest.AttemptId, receipt.Sha256, Manual = true });
        long bytes = 0;
        var count = 0;
        foreach (var (key, hash) in manifest.Inventory.Where(x => x.Key.StartsWith("F:", StringComparison.Ordinal)))
        {
            ct.ThrowIfCancellationRequested();
            var file = DeploymentPathSafety.RelativeFile(folder, key[2..]);
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Delete);
            if (Convert.ToHexString(SHA256.HashData(input)) != hash) throw new IOException("Backup file changed; retained: " + file);
            File.Delete(file);
            bytes += input.Length;
            count++;
        }
        foreach (var key in manifest.Inventory.Keys.Where(k => k.StartsWith("D:", StringComparison.Ordinal) && k != "D:.")
            .OrderByDescending(k => k.Length))
            Directory.Delete(DeploymentPathSafety.RelativeFile(folder, key[2..]), false);
        Directory.Delete(folder, false);
        receipt.Dispose();
        File.Delete(sidecar);
        File.Delete(retiring);
        _runner.Report($"[CLEANUP] Removed {count} application backup files ({bytes} bytes): {folder}");
    }

    private sealed record BackupCaptureEvidence(string[]? Observations);

    public void CleanupPreviousDeployments(DeploymentProfile profile, string currentPublishFolder)
    {
        if (!profile.CleanupPreviousDeployments || !string.Equals(profile.DeploymentLayout, "Versioned Folders", StringComparison.OrdinalIgnoreCase)) return;
        // Other child folders may be unrelated applications or another attempt's recovery.
        _runner.Report("[CLEANUP] Previous release folders retained: ownership and recovery resolution must be verified before deletion.");
    }

}
