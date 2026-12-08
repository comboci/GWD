using System.Globalization;
using System.Net.NetworkInformation;
using System.Text;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    internal sealed record InitialIisTargetPlan(string Site,string Pool,string Root,int Port,string Host,
        TechnologyBuildStrategy Strategy,int FrameworkMajor,string Runtime,string Ip = "*",string Authentication = "Preserve");
    private InitialIisTargetPlan? _authorizedInitialTarget;
    private InitialIisTargetPlan? _initialProvisionPending;
    private long? _initialProvisionSiteId;
    private bool _initialProvisionVerified;
    private bool _initialAutostartVerified;
    private bool _emptyInitialRecovery;
    private sealed record FailedInitialStartupRecovery(string Owner, string Child, long SiteId, string ManifestDigest);
    private FailedInitialStartupRecovery? _failedInitialStartupRecovery;
    private InitialIisTargetPlan? _failedInitialStartupPlan;
    private bool _initialStartupHealthRequired;
    private bool _sqliteStartupAuthorizationIssued;
    private sealed record InitialStagingProof(string Attempt,string Path,Dictionary<string,string> Inventory);
    private InitialStagingProof? _initialStagingProof;
    // Never carry feature evidence across owned deployment attempts or previews.
    private InitialIisFeatureEvidence _initialFeatureEvidence = new();

    private void ResetInitialIisProvision()
    {
        _initialFeatureEvidence = new();
        _emptyInitialRecovery=false;
        _failedInitialStartupRecovery=null;_failedInitialStartupPlan=null;_initialStartupHealthRequired=false;
        _sqliteStartupAuthorizationIssued=false;
        _authorizedInitialTarget=null;_initialProvisionPending=null;
        _initialProvisionSiteId=null;_initialProvisionVerified=false;_initialAutostartVerified=false;_initialStagingProof=null;
    }

    private async Task<PrerequisiteState> CheckInitialRuntimeFeaturesAsync(IisHostingContract runtime,CancellationToken ct,
        InitialIisFeatureEvidence? evidence = null, bool reuseFeatures = false)
    {
        var missing = await (evidence ?? new InitialIisFeatureEvidence()).CheckAsync(runtime.RequiredFeatures,
            (feature, token) => _runner.RunAsync("dism.exe","/Online /Get-FeatureInfo /FeatureName:"+feature+" /English",
                ct:token,timeout:TimeSpan.FromSeconds(60)), reuseFeatures, _runner.Report, ct);
        if(missing is not null) return new(false,"Required IIS Windows feature not verified: "+missing);
        return new(true,runtime.ManagedRuntimeVersion=="v4.0"?"ASP.NET v4 IIS features enabled.":"Required IIS features enabled.");
    }

    internal async Task EnableClassicIisFeaturesAsync(CancellationToken ct=default)
    {
        // Explicit action only; never invoked by discovery or background checks.
        // Do not change Windows feature state during an owned IIS deployment.
        if (_iisAttempt is { IsDisposed: false })
            throw new IOException("Windows IIS feature setup cannot run during an active IIS attempt.");
        _initialFeatureEvidence = new();
        var runtime=IisHostingContract.For(TechnologyBuildStrategy.ClassicMsBuild);
        var args="/Online /Enable-Feature "+string.Join(" ",runtime.RequiredFeatures.Select(x=>"/FeatureName:"+x))+" /All /NoRestart /English";
        await _runner.RunCheckedAsync("dism.exe",args,ct:ct,timeout:TimeSpan.FromMinutes(15));
        var state=await CheckInitialRuntimeFeaturesAsync(runtime,ct);
        if(!state.Installed)throw new IOException("Classic IIS feature setup requires review or a reboot: "+state.Detail);
    }

    private static void RequireEmptyInitialFolder(string root)
    {
        try
        {
            var attributes=File.GetAttributes(root);
            if((attributes&FileAttributes.Directory)==0||(attributes&FileAttributes.ReparsePoint)!=0)
                throw new IOException("New IIS destination must be a plain directory.");
            if(Directory.EnumerateFileSystemEntries(root).Any())
                throw new IOException("New IIS destination is not empty. No existing files will be overwritten.");
        }
        catch(FileNotFoundException){}
        catch(DirectoryNotFoundException){}
    }

    // A retry of a known, stopped, empty first-install target is not a backup
    // of a previous release. Never infer emptiness from the prior failure alone.
    private static bool IsExistingEmptyInitialRecoveryFolder(string root)
    {
        var path = DeploymentPathSafety.RequireApplicationDirectory(root);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory
            && !Directory.EnumerateFileSystemEntries(path).Any();
    }

    private static void RequireExistingEmptyInitialRecoveryFolder(string root)
    {
        if (!IsExistingEmptyInitialRecoveryFolder(root))
            throw new IOException("Initial recovery destination is missing or not empty; no unbacked replacement is permitted.");
    }

    private string InitialRecoveryIntent(DeploymentProfile profile)
        => "INITIAL_TARGET_CREATE_INTENT site=" + profile.SiteName + "; pool=" + profile.AppPoolName
            + "; root=" + DeploymentPathSafety.Normalize(profile.HostingRoot) + "; binding=*:"
            + profile.HttpPort + ":" + profile.HostHeader + "; CLR=";

    private bool CanRecoverEmptyInitialTarget(DeploymentProfile profile, string? incompleteMarker)
        => incompleteMarker is null && profile.BuildMode == "Full IIS Deploy"
            && !profile.UseDefaultIisWebsite && profile.DeploymentLayout == "Single Folder"
            && IisEndpoint.BindingIp(profile) == "*"
            && _iisAttempt!.HasOwnedPreTransferInitialRecovery(InitialRecoveryIntent(profile))
            && IsExistingEmptyInitialRecoveryFolder(profile.HostingRoot);

    private FailedInitialStartupRecovery? IdentifyFailedInitialStartupRecovery(DeploymentProfile profile, string? marker)
    {
        if (marker is null || Guid.TryParseExact(marker, "N", out _) ||
            profile.BuildMode != "Full IIS Deploy" || profile.TargetMode != "Local Server" ||
            profile.UseDefaultIisWebsite || profile.DeploymentLayout != "Single Folder" ||
            IisEndpoint.BindingIp(profile) != "*" || profile.CreateBackupBeforeDeployment ||
            KeepPreviousDeploymentEnabled || AutomaticRollbackEnabled || Protection.ExtendedSourceVerification ||
            FullSha256Enabled || ExtendedReleaseEnabled || profile.IisSiteSelection == "New")
            return null;
        if (!_iisAttempt!.HasOwnedPreTransferInitialRecovery(InitialRecoveryIntent(profile))) return null;
        if (SourceMetadata.OptionalFile(Path.Combine(profile.HostingRoot, ".deployment-success"))) return null;
        var receipt = ReadDirectReleaseManifest(profile.HostingRoot);
        using var doc = System.Text.Json.JsonDocument.Parse(receipt);
        var manifest = doc.RootElement;
        if (ManifestString(manifest, "identityKind") != "GwdOperation" ||
            ManifestString(manifest, "sourceRoot").Length == 0 ||
            !PathsEqual(ManifestString(manifest, "sourceRoot"), profile.SourceFolder) ||
            ManifestString(manifest, "apiProject") != Path.GetRelativePath(profile.SourceFolder, profile.ApiProjectPath))
            return null;
        var child = ReadOperationId(manifest);
        var owner = _iisAttempt.FailedInitialStartupRecoveryOwner(InitialRecoveryIntent(profile), child, out var siteId);
        if (owner is null) return null;
        _ = PublishedWebApplication.Inspect(profile.HostingRoot);
        return new(owner, child, siteId, DirectReleaseManifestDigest(receipt));
    }

    private async Task VerifyFailedInitialStartupRecoveryAsync(DeploymentProfile profile, string actualPath, CancellationToken ct)
    {
        RequireOwnedIisTarget(profile, requireMutation: false);
        var proof = _failedInitialStartupRecovery ?? throw new IOException("Initial startup recovery evidence is missing.");
        if (IdentifyFailedInitialStartupRecovery(profile, ReadIncompletePayloadMarker(profile.HostingRoot)) != proof ||
            !PathsEqual(Environment.ExpandEnvironmentVariables(actualPath), profile.HostingRoot))
            throw new IOException("Prior failed initial payload or target identity changed.");
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        IisHostingPathPolicy.RequireDedicatedRoot(root);
        var plan = new InitialIisTargetPlan(profile.SiteName, profile.AppPoolName, root, profile.HttpPort,
            profile.HostHeader, TechnologyBuildStrategy.DotNetPublish, profile.TargetFrameworkMajor, "",
            IisEndpoint.BindingIp(profile), profile.IisAuthenticationMode);
        await VerifyOwnedInitialTargetAsync(profile, plan, proof.SiteId, autostart: false, requireStopped: true, ct);
        if (_failedInitialStartupPlan is not null && _failedInitialStartupPlan != plan)
            throw new IOException("Prior initial target changed between checks.");
        _failedInitialStartupPlan = plan;
        _initialIisSiteId = proof.SiteId;
        _initialProvisionSiteId = proof.SiteId;
        _initialProvisionVerified = true;
        _iisAttempt!.Observe("FAILED_INITIAL_STARTUP_RETRY_VERIFIED siteId=" + proof.SiteId);
        _runner.Report("[RECOVERY] Verified stopped initial target after failed startup; only approved overlapping application files may be updated.");
    }

    private async Task VerifyResumedInitialTargetAsync(DeploymentProfile profile, string actualPath, CancellationToken ct)
    {
        RequireOwnedIisTarget(profile, requireMutation: false);
        if (!PathsEqual(Environment.ExpandEnvironmentVariables(actualPath), profile.HostingRoot) ||
            profile.BuildMode != "Full IIS Deploy" || profile.TargetMode != "Local Server" ||
            profile.DeploymentLayout != "Single Folder" || profile.UseDefaultIisWebsite ||
            IisEndpoint.BindingIp(profile) != "*" || profile.IisSiteSelection == "New")
            throw new IOException("Initial transfer retry target identity changed.");
        var id = RequireResumedInitialSiteId(profile);
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        IisHostingPathPolicy.RequireDedicatedRoot(root);
        var plan = new InitialIisTargetPlan(profile.SiteName, profile.AppPoolName, root, profile.HttpPort,
            profile.HostHeader, TechnologyBuildStrategy.DotNetPublish, profile.TargetFrameworkMajor, "",
            IisEndpoint.BindingIp(profile), profile.IisAuthenticationMode);
        if ((_failedInitialStartupPlan is not null && _failedInitialStartupPlan != plan) ||
            (_initialProvisionSiteId is long existing && existing != id))
            throw new IOException("Initial transfer retry evidence changed.");
        await VerifyOwnedInitialTargetAsync(profile, plan, id, autostart: false, requireStopped: true, ct);
        _failedInitialStartupPlan = plan;
        _initialIisSiteId = id;
        _initialProvisionSiteId = id;
        _initialProvisionVerified = true;
        _iisAttempt!.Observe("FAILED_INITIAL_STARTUP_RETRY_VERIFIED siteId=" + id);
        _runner.Report("[RECOVERY] Initial transfer retry identity verified; autostart stays disabled until HTTP and release checks pass.");
    }

    private async Task VerifyEmptyInitialRecoveryAsync(DeploymentProfile profile, string actualPath, CancellationToken ct)
    {
        RequireOwnedIisTarget(profile, requireMutation: false);
        if (!_iisAttempt!.HasOwnedPreTransferInitialRecovery(InitialRecoveryIntent(profile))
            || !PathsEqual(Environment.ExpandEnvironmentVariables(actualPath), profile.HostingRoot))
            throw new IOException("Initial recovery ownership or path changed.");
        IisEndpoint.Validate(profile);
        IisHostingContract.ValidateNewIdentity(profile.SiteName, profile.AppPoolName, profile.HttpPort, profile.HostHeader);
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        IisHostingPathPolicy.RequireDedicatedRoot(root);
        RequireExistingEmptyInitialRecoveryFolder(root);
        var source = GenericSourceDiscovery.Inspect(profile.SourceFolder, profile.ApiProjectPath, ct);
        // V384 scopes this exception to source-based modern .NET, the observed
        // V382 failure. Other technologies keep their existing recovery policy.
        if (!source.Ready || source.FrameworkMajor != profile.TargetFrameworkMajor || source.RequiresNode != profile.RequiresNode)
            throw new IOException("Empty initial recovery requires the same verified modern .NET source contract.");
        var plan = new InitialIisTargetPlan(profile.SiteName, profile.AppPoolName, root, profile.HttpPort,
            profile.HostHeader, TechnologyBuildStrategy.DotNetPublish, source.FrameworkMajor, "",
            IisEndpoint.BindingIp(profile), profile.IisAuthenticationMode);
        var id = await Iis().SiteIdAsync(plan.Site, ct);
        if ((_authorizedInitialTarget is not null && _authorizedInitialTarget != plan)
            || (_initialProvisionSiteId is long previousId && previousId != id))
            throw new IOException("Initial recovery target identity changed since verification.");
        // Reuse the existing independent first-install readback: exact binding,
        // root app, pool settings, autostart disabled, stopped states, no sharing.
        await VerifyOwnedInitialTargetAsync(profile, plan, id, autostart: false, requireStopped: true, ct);
        RequireExistingEmptyInitialRecoveryFolder(root);
        _authorizedInitialTarget = plan;
        _initialProvisionSiteId = id;
        _initialIisSiteId = id;
        _initialProvisionVerified = true;
        _iisAttempt.Observe("INITIAL_EMPTY_RECOVERY_VERIFIED siteId=" + id + "; backup policy unchanged");
        _runner.Report("[RECOVERY] Verified empty, dedicated initial target; no previous application to back up.");
    }

    // Read-only planning for source-based first installation; the explicit classic
    // empty-target action remains available to pre-provision an identity.
    internal Task<InitialIisTargetPlan> PlanInitialIisTargetAsync(DeploymentProfile profile,CancellationToken ct=default,bool prepareClassicOnly=false,bool allowCachedReservations=false)
        => PlanInitialIisTargetCoreAsync(profile,ct,prepareClassicOnly,allowCachedReservations,null,false);

    private async Task<InitialIisTargetPlan> PlanInitialIisTargetCoreAsync(DeploymentProfile profile,CancellationToken ct,
        bool prepareClassicOnly,bool allowCachedReservations,InitialIisFeatureEvidence? featureEvidence,bool reuseFeatures)
    {
        if(profile.BuildMode!="Full IIS Deploy"||profile.TargetMode!="Local Server"||
            !new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost)||profile.UseDefaultIisWebsite||
            profile.DeploymentLayout!="Single Folder")
            throw new IOException("Initial provisioning requires Full IIS Deploy and a dedicated local Single Folder site.");
        if(profile.IisSiteSelection == "Existing")throw new IOException("Selected existing IIS site is missing.");
        IisEndpoint.Validate(profile);
        IisHostingContract.ValidateNewIdentity(profile.SiteName,profile.AppPoolName,profile.HttpPort,profile.HostHeader);
        RequireFullIisHostingPath(profile);
        ValidateDeploymentPaths(profile);
        var source=GenericSourceDiscovery.Inspect(profile.SourceFolder,profile.ApiProjectPath,ct);
        var package=GetTechnologyPackagePlan(source);
        var strategy=source.Ready?TechnologyBuildStrategy.DotNetPublish:package.Strategy;
        if(!source.Ready&&!package.CanPrepare)throw new IOException(package.Detail);
        var runtime=IisHostingContract.For(strategy);
        if(prepareClassicOnly)
        {
            if(runtime.ManagedRuntimeVersion!="v4.0")throw new IOException("Empty classic target setup requires detected classic ASP.NET.");
        }
        else
        {
            if(!runtime.ActivationQualified)throw new IOException("IIS activation strategy is not qualified.");
            if(package.IsBrowser)RequireBrowserProfile(profile);
            if(package.IsClassic)RequireClassicProfile(profile);
            if(source.Ready&&(source.FrameworkMajor!=profile.TargetFrameworkMajor||source.RequiresNode!=profile.RequiresNode))
                throw new IOException("Source runtime changed; recheck source selection.");
        }
        var target=DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        IisHostingPathPolicy.RequireDedicatedRoot(target);
        foreach(var path in new[]{profile.SourceFolder,profile.WorkspaceRoot,profile.DeploymentRepositoryFolder,
            profile.BackupRoot,profile.DatabaseFilePath,profile.DatabaseCreationDirectory,profile.DataProtectionKeyRingPath}
            .Where(x=>!string.IsNullOrWhiteSpace(x)))
            DeploymentPathSafety.RequireSeparate(target,path);
        RequireEmptyInitialFolder(target);
        var iis=Iis();
        async Task<string> Inventory(string command)
        {
            var result=await iis.CheckedAsync(command,ct);
            if(result.Output.Contains("[... earlier process output omitted",StringComparison.Ordinal))
                throw new IOException("IIS inventory was truncated.");
            return result.Output;
        }
        var siteXml=await Inventory("list site /xml");
        var appXml=await Inventory("list app /xml");
        var vdirXml=await Inventory("list vdir /xml");
        var pools=IisInventoryParser.ParsePools(await Inventory("list apppool /xml"));
        var sites=IisInventoryParser.ParseSites(siteXml,appXml,vdirXml);
        IisHostingContract.RequireUnoccupied(profile.SiteName,profile.AppPoolName,profile.HttpPort,sites,pools);
        foreach(var (name,path) in IisInventoryParser.ParseVirtualDirectories(vdirXml))
        {
            // Even an inconsistent inventory with an orphaned selected root
            // VDIR must not be interpreted as a free first-install identity.
            if (string.Equals(name,profile.SiteName+"/",StringComparison.OrdinalIgnoreCase))
                throw new IOException("Initial target inventory already contains the selected root virtual directory.");
            var other=DeploymentPathSafety.Normalize(Environment.ExpandEnvironmentVariables(path));
            if(DeploymentPathSafety.Contains(target,other)||DeploymentPathSafety.Contains(other,target))
                throw new IOException("New target overlaps existing IIS virtual directory: "+name);
        }
        var port=await new IisPortSafety(_runner).InspectBindingsAsync(profile,IisPortSafety.ParseBindings(sites),ct,allowCachedReservations);
        if(port.BlocksDeployment||(port.Potential&&!port.ReservationOnly)||IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x=>x.Port==profile.HttpPort))
            throw new IOException("Initial IIS port ownership is not unambiguously free: "+port.Detail);
        var features=await CheckInitialRuntimeFeaturesAsync(runtime,ct,featureEvidence,reuseFeatures);
        if(!features.Installed)throw new IOException(features.Detail);
        if(strategy==TechnologyBuildStrategy.DotNetPublish)
        {
            var hosting=await new EnvironmentService(_runner).CheckHostingBundleAsync(source.FrameworkMajor,ct);
            if(!hosting.Installed)throw new IOException(hosting.Detail);
        }
        return new(profile.SiteName,profile.AppPoolName,target,profile.HttpPort,profile.HostHeader,strategy,source.FrameworkMajor,runtime.ManagedRuntimeVersion,IisEndpoint.BindingIp(profile),profile.IisAuthenticationMode);
    }

    internal async Task AuthorizeInitialIisProvisionAsync(DeploymentProfile profile,InitialIisTargetPlan approved,CancellationToken ct)
    {
        if(_iisAttempt is not {IsDisposed:false,Resolved:false,MutationStarted:false}||_iisAttempt.RequiresFullRedeploy)
            throw new IOException("Initial provisioning requires a fresh locked deployment attempt.");
        _iisAttempt.AssertOwnership();
        // Fresh feature evidence at authorization, inside this attempt's exclusive lease.
        var current=await PlanInitialIisTargetCoreAsync(profile,ct,false,false,_initialFeatureEvidence,false);
        if(current!=approved)throw new IOException("First-install target changed since operator confirmation.");
        _authorizedInitialTarget=current;
        _iisAttempt.Observe("INITIAL_TARGET_AUTHORIZED: "+current.Site+" / "+current.Pool+" / "+current.Root+" / "+current.Port);
    }

    private async Task RequireAuthorizedAbsentTargetAsync(DeploymentProfile profile,CancellationToken ct,bool allowCachedReservations=false)
    {
        if(_authorizedInitialTarget is not { } approved||_iisAttempt is not {IsDisposed:false,Resolved:false,MutationStarted:false})
            throw new IOException("Initial target is absent; operator confirmation and exclusive first-install lease are required.");
        _iisAttempt.AssertOwnership();
        // Only intermediate, non-mutating plans may reuse positive feature evidence.
        // Site/pool, path, port and hosting bundle checks still follow their original policy.
        if(await PlanInitialIisTargetCoreAsync(profile,ct,false,allowCachedReservations,_initialFeatureEvidence,true)!=approved)
            throw new IOException("Confirmed first-install target changed.");
    }

    // Current-attempt binding for the complete, newly generated staging tree.
    // A caller-supplied path or merely valid release manifest is not enough.
    private void SealInitialStaging(string stage,CancellationToken ct)
    {
        if(_authorizedInitialTarget is null)return;
        if(_iisAttempt is not {IsDisposed:false,Resolved:false,MutationStarted:false}||_initialStagingProof is not null)
            throw new IOException("Cannot seal initial staging outside the current unmutated attempt.");
        _iisAttempt.AssertOwnership();
        if(!HasIncompletePayload(stage))throw new IOException("Initial staging completion state is missing.");
        var watch=System.Diagnostics.Stopwatch.StartNew();
        using var hashes=new WorkspaceSynchronizer.SequentialHashReader();
        _initialStagingProof=new(_iisAttempt.Id,DeploymentPathSafety.Normalize(stage),CaptureRecoveryInventory(stage,ct,hashes));
        _iisAttempt.Observe("INITIAL_STAGING_SEALED files_and_directories="+_initialStagingProof.Inventory.Count);
        _runner.Report($"[PERF][INITIAL_STAGING] phase=SEAL; mandatory_ownership=true; full_hash_reads={hashes.FilesRead}; logical_hash_bytes={hashes.BytesRead}; elapsed_ms={watch.ElapsedMilliseconds}");
    }

    private InitialStagingProof RequireInitialStagingIdentity(string stage)
    {
        if(_initialStagingProof is not { } proof||_iisAttempt is not {IsDisposed:false,Resolved:false}||
            proof.Attempt!=_iisAttempt.Id||!PathsEqual(proof.Path,stage))
            throw new IOException("Staging does not belong to the current authorized initial installation.");
        _iisAttempt.AssertOwnership();
        return proof;
    }

    private void RequireInitialStaging(string stage,CancellationToken ct,string phase="REVALIDATE")
    {
        var proof=RequireInitialStagingIdentity(stage);
        var watch=System.Diagnostics.Stopwatch.StartNew();
        using var hashes=new WorkspaceSynchronizer.SequentialHashReader();
        VerifyRecoveryInventory(stage,proof.Inventory,ct,hashes);
        _runner.Report($"[PERF][INITIAL_STAGING] phase={phase}; mandatory_ownership=true; full_hash_reads={hashes.FilesRead}; logical_hash_bytes={hashes.BytesRead}; elapsed_ms={watch.ElapsedMilliseconds}");
    }

    // Only the current newly provisioned modern single-folder target can
    // use its sealed expected bytes during transfer planning. This is not
    // evidence of current bytes; RequireInitialStaging before transfer and
    // the per-file temporary/destination checks remain mandatory.
    private InitialStagingPlanEvidence? InitialStagingEvidenceForPlan(DeploymentProfile profile,string stage)
    {
        if(_initialProvisionPending is not { Strategy: TechnologyBuildStrategy.DotNetPublish } initial ||
            !_initialProvisionVerified || _initialProvisionSiteId is null ||
            _iisAttempt is not { IsDisposed:false,Resolved:false,MutationStarted:true,RequiresFullRedeploy:false } ||
            _emptyInitialRecovery || _failedInitialStartupPlan is not null ||
            !UsesMinimalTransfer(profile) || _browserActivation is not null || _classicActivation is not null)
            return null;
        RequireInitialProfileIdentity(profile,initial);
        var proof=RequireInitialStagingIdentity(stage);
        return new InitialStagingPlanEvidence(proof.Inventory,MinimalMetadata);
    }

    private async Task ProvisionInitialTargetAsync(DeploymentProfile profile,string staging,bool browser,CancellationToken ct)
    {
        // The activation preflight already checked this plan. Creation below
        // still re-reads reservations under the port lease immediately before mutation.
        await RequireAuthorizedAbsentTargetAsync(profile,ct,allowCachedReservations:true);
        RequireInitialStaging(staging,ct,"PRE_PROVISION");
        var plan=_authorizedInitialTarget!;
        if(browser!=(plan.Strategy is TechnologyBuildStrategy.StaticCopy or TechnologyBuildStrategy.NpmBrowserBuild))
            throw new IOException("Staged payload technology differs from authorized initial IIS target.");
        if(browser)RequireCurrentBrowserRelease(profile,staging,staging:true,ct);
        else if(plan.Strategy is TechnologyBuildStrategy.ClassicMsBuild or TechnologyBuildStrategy.ClassicWebSiteCompiler)
            RequireCurrentClassicRelease(profile,staging,staging:true,ct);
        else
        {
            if(!HasIncompletePayload(staging))throw new IOException("First-install staging is not marked as a current incomplete deployment.");
            var validation=ValidatePreparedPublish(staging);
            var integrity=VerifyActivatedDeployment(profile,staging);
            if(!validation.Ok||!integrity.Ok)
                throw new IOException("First-install payload is not verified: "+validation.Detail+" / "+integrity.Detail);
        }
        DeploymentPathSafety.RequireSeparate(plan.Root,staging);
        DeploymentCapacityGuard.Check(plan.Root,DeploymentCapacityGuard.EstimateCopyBytes(staging,ct),null,0);
        await CreateInitialTargetAsync(profile,plan,ct);
    }

    // Explicit setup, not an application deployment.
    internal async Task PrepareClassicEmptyTargetAsync(DeploymentProfile selection,InitialIisTargetPlan approved,CancellationToken ct=default)
    {
        var profile=selection.SnapshotForHealth();
        profile.BuildMode="Full IIS Deploy";
        using var lease=BeginIisAttempt(profile,allowFullRedeployRecovery:false);
        var plan=await PlanInitialIisTargetAsync(profile,ct,prepareClassicOnly:true);
        if(plan!=approved)throw new IOException("Classic target changed since operator confirmation.");
        await CreateInitialTargetAsync(profile,plan,ct);
        _iisAttempt!.RecordRecovery("EMPTY_CLASSIC_TARGET_PREPARED / SITE_AND_POOL_STOPPED / NOT_DEPLOYED");
        ResolveIisAttempt();
        _runner.Report("[IIS] Empty CLR v4 target prepared; no application, database or autostart enabled.");
    }

    private async Task CreateInitialTargetAsync(DeploymentProfile profile,InitialIisTargetPlan plan,CancellationToken ct)
    {
        if(_iisAttempt is not {IsDisposed:false,Resolved:false,MutationStarted:false}||_iisAttempt.RequiresFullRedeploy)
            throw new IOException("New IIS objects require a fresh current attempt lease.");
        _iisAttempt.AssertOwnership();
        var lockRoot=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"GenericWeb.DeploymentManager","TargetLocks");
        var portLock=DeploymentPathSafety.Normalize(Path.Combine(lockRoot,"initial-http-"+plan.Port+".lock"));
        using var portLease=new FileStream(portLock,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        // Always query DISM afresh at the final mutation boundary, even after a
        // long Publish or a successful intermediate check. External servicing
        // may have changed Windows features; cached evidence never authorizes creation.
        if(await PlanInitialIisTargetCoreAsync(profile,ct,plan.Runtime=="v4.0",false,_initialFeatureEvidence,false)!=plan)
            throw new IOException("New IIS target changed before creation.");
        _iisAttempt.Observe("INITIAL_TARGET_CREATE_INTENT site="+plan.Site+"; pool="+plan.Pool+"; root="+plan.Root+"; binding=*:"+plan.Port+":"+plan.Host+"; CLR="+plan.Runtime);
        _iisAttempt.BeginMutation();
        _initialProvisionPending=plan;
        RequireEmptyInitialFolder(plan.Root);
        Directory.CreateDirectory(plan.Root);
        RequireEmptyInitialFolder(plan.Root);
        var createdId=await RunInitialIisConfigurationAsync(plan,"create",0,ct);
        _initialProvisionSiteId=createdId;
        await VerifyOwnedInitialTargetAsync(profile,plan,createdId,autostart:false,requireStopped:true,ct);
        RequireEmptyInitialFolder(plan.Root);
        // A verified creation is already a mutation: retain its numeric site
        // identity even if the first STOP never runs.
        _initialIisSiteId=createdId;
        _initialIisStates=("Stopped","Stopped");
        _initialProvisionVerified=true;
        _iisAttempt.Observe("INITIAL_TARGET_CREATED_AND_VERIFIED siteId="+createdId+"; stopped; autostart=false");
        _runner.Report("[IIS] New dedicated website and application pool created and verified stopped.");
    }

    private void RequireInitialProfileIdentity(DeploymentProfile profile, InitialIisTargetPlan plan)
    {
        _iisAttempt!.AssertOwnership();
        if(!PathsEqual(profile.HostingRoot,plan.Root)||profile.SiteName!=plan.Site||profile.AppPoolName!=plan.Pool||
            profile.HttpPort!=plan.Port||profile.HostHeader!=plan.Host||IisEndpoint.BindingIp(profile)!=plan.Ip||profile.IisAuthenticationMode!=plan.Authentication)
            throw new IOException("Initial target identity changed.");
    }

    private async Task RequireInitialRuntimeReadbackAsync(DeploymentProfile profile, InitialIisTargetPlan plan,
        long id, string? requiredState, CancellationToken ct)
    {
        RequireInitialProfileIdentity(profile, plan);
        await RequireExclusivePhysicalTargetAsync(profile, ct);
        var observed = await Iis().ObserveExclusiveAsync(plan.Site, plan.Pool, ct);
        if (observed.SiteId != id) throw new IOException("New IIS site ID changed during independent readback.");
        ValidateSelectedHttpBinding(profile, observed.Bindings);
        if (requiredState is not null && (observed.Site != requiredState || observed.Pool != requiredState))
            throw new IOException("New IIS site and pool were not both verified " + requiredState + ".");
    }

    private async Task VerifyOwnedInitialTargetAsync(DeploymentProfile profile,InitialIisTargetPlan plan,long id,bool autostart,bool requireStopped,CancellationToken ct)
    {
        RequireInitialProfileIdentity(profile, plan);
        if(await RunInitialIisConfigurationAsync(plan,autostart?"verify-enabled":"verify-disabled",id,ct)!=id)
            throw new IOException("New IIS site identity mismatch.");
        await RequireInitialRuntimeReadbackAsync(profile, plan, id,
            requireStopped ? "Stopped" : autostart ? "Started" : null, ct);
    }

    private async Task GrantInitialTargetReadAccessAsync(DeploymentProfile profile,string publishFolder,CancellationToken ct)
    {
        if(_initialProvisionPending is not { } plan)return;
        if(!_initialProvisionVerified||_initialProvisionSiteId is not long id||!PathsEqual(publishFolder,plan.Root))
            throw new IOException("Cannot grant access to an unverified initial IIS target.");
        await VerifyOwnedInitialTargetAsync(profile,plan,id,autostart:false,requireStopped:true,ct);
        var sid = await ResolvePoolSidAsync(profile, ct);
        await _runner.RunCheckedAsync("icacls.exe",$"\"{plan.Root}\" /grant \"*{sid.Value}:(OI)(CI)RX\"",ct:ct);
    }

    internal async Task CompleteInitialIisTargetAsync(DeploymentProfile profile,CancellationToken ct=default)
    {
        if(_initialProvisionPending is not { } plan)return;
        if(!_initialProvisionVerified||_initialProvisionSiteId is not long id||_iisAttempt is not {Resolved:false,IsDisposed:false})
            throw new IOException("Initial IIS creation is not verified.");
        // A fresh AppCmd readback still precedes mutation. The enable script
        // independently verifies the full configuration and disabled autostart,
        // commits, then opens a NEW ServerManager for full post-commit readback.
        await RequireInitialRuntimeReadbackAsync(profile, plan, id, "Started", ct);
        _iisAttempt.Observe("INITIAL_TARGET_ENABLE_AUTOSTART_INTENT");
        if(await RunInitialIisConfigurationAsync(plan,"enable",id,ct)!=id)
            throw new IOException("Could not verify startup policy mutation.");
        await RequireInitialRuntimeReadbackAsync(profile, plan, id, "Started", ct);
        _initialAutostartVerified=true;
        _iisAttempt.Observe("INITIAL_TARGET_AUTOSTART_VERIFIED after IIS identity, startup state and selected completion policy checks");
    }

    private async Task RetainInitialTargetForRecoveryAsync(DeploymentProfile profile)
    {
        if(_initialProvisionPending is not { } plan)return;
        if(_iisAttempt is {Resolved:true})return; // do not undo a durably committed success
        if(!_initialProvisionVerified||_initialProvisionSiteId is not long id||_iisAttempt is not {IsDisposed:false,Resolved:false})
            throw new IOException("Initial IIS creation result is uncertain. New resources and unresolved recovery journal retained; review manually.");
        if(!PathsEqual(profile.HostingRoot,plan.Root)||profile.SiteName!=plan.Site||profile.AppPoolName!=plan.Pool||
            profile.HttpPort!=plan.Port||profile.HostHeader!=plan.Host||IisEndpoint.BindingIp(profile)!=plan.Ip||profile.IisAuthenticationMode!=plan.Authentication)
            throw new IOException("Initial target identity changed; automatic recovery blocked.");
        _iisAttempt.AssertOwnership();
        // Disable returns only after fresh full configuration readback in
        // the same process, including both disabled autostart flags.
        if(await RunInitialIisConfigurationAsync(plan,"disable",id,CancellationToken.None)!=id)
            throw new IOException("Could not disable and verify automatic start on the owned new target.");
        _initialAutostartVerified=false;
        _iisAttempt.Observe("INITIAL_TARGET_RECOVERY: verified new objects retained; autostart disabled; existing payload recovery follows; no database deleted.");
    }

    private Task<long> RunInitialIisConfigurationAsync(InitialIisTargetPlan plan,string operation,long expectedId,CancellationToken ct)
        => RunInitialIisConfigurationAsync(_runner, plan, operation, expectedId, ct);

    // Independent IIS management can create an empty stopped site using exactly
    // the same configuration contract as Full IIS Deploy. It never authorizes activation.
    internal static async Task<long> RunInitialIisConfigurationAsync(CommandRunner runner, InitialIisTargetPlan plan,
        string operation,long expectedId,CancellationToken ct,string expectedConfigHash = "",string expectedRedirectionHash = "")
    {
        var windows=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var powershell=Path.Combine(windows,"System32","WindowsPowerShell","v1.0","powershell.exe");
        var assembly=Path.Combine(windows,"System32","inetsrv","Microsoft.Web.Administration.dll");
        if(!File.Exists(powershell)||!File.Exists(assembly))throw new IOException("Windows PowerShell and IIS management assembly are required.");
        var environment=new Dictionary<string,string?>
        {
            ["GWD_IIS_INIT_ASSEMBLY"]=assembly,["GWD_IIS_INIT_SITE"]=plan.Site,["GWD_IIS_INIT_POOL"]=plan.Pool,
            ["GWD_IIS_INIT_ROOT"]=plan.Root,["GWD_IIS_INIT_PORT"]=plan.Port.ToString(CultureInfo.InvariantCulture),
            ["GWD_IIS_INIT_IP"]=plan.Ip,["GWD_IIS_INIT_AUTH"]=plan.Authentication,
            ["GWD_IIS_INIT_HOST"]=plan.Host,["GWD_IIS_INIT_CLR"]=plan.Runtime,
            ["GWD_IIS_INIT_OPERATION"]=operation,["GWD_IIS_INIT_ID"]=expectedId.ToString(CultureInfo.InvariantCulture),
            ["GWD_IIS_INIT_CONFIG_HASH"]=expectedConfigHash,["GWD_IIS_INIT_REDIRECT_HASH"]=expectedRedirectionHash
        };
        var encoded=Convert.ToBase64String(Encoding.Unicode.GetBytes(InitialIisConfigurationScript));
        var result=await runner.RunAsync(powershell,"-NoLogo -NoProfile -NonInteractive -EncodedCommand "+encoded,ct:ct,
            timeout:TimeSpan.FromSeconds(90),environment:environment);
        // Progress from first-use PowerShell modules is not an error stream.
        // Require a successful exit and one matching ID even if progress is present.
        // The raw command output is already retained in the deployment log.
        var evidence=InitialIisCommandEvidence.RequireVerifiedResult(result,expectedId);
        if(operation is "enable" or "disable")
        {
            InitialIisCommandEvidence.RequireAutostartReadback(result, operation);
            runner.Report("[IIS][POWERSHELL] Autostart " + operation + " and fresh full configuration readback verified in one process.");
        }
        if(evidence.ProgressOnly)
            runner.Report("[IIS][POWERSHELL] Complete CLIXML progress-only diagnostics ignored; exit and site ID verified. Independent IIS readback still required.");
        return evidence.SiteId;
    }

    // Fixed script only. Literal profile values are environment data, never code.
    private const string InitialIisConfigurationScript = """
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Add-Type -Path $env:GWD_IIS_INIT_ASSEMBLY
$siteName = [string]$env:GWD_IIS_INIT_SITE
$poolName = [string]$env:GWD_IIS_INIT_POOL
$root = [System.IO.Path]::GetFullPath([string]$env:GWD_IIS_INIT_ROOT).TrimEnd('\')
$port = [int]$env:GWD_IIS_INIT_PORT
$binding = [string]$env:GWD_IIS_INIT_IP + ':' + $port + ':' + [string]$env:GWD_IIS_INIT_HOST
$runtime = [string]$env:GWD_IIS_INIT_CLR
$op = [string]$env:GWD_IIS_INIT_OPERATION
$expected = [long]$env:GWD_IIS_INIT_ID
if ($runtime -notin @('', 'v4.0')) { throw 'Unsupported CLR.' }
function FullPath([string]$p) { return [System.IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($p)).TrimEnd('\') }
function Overlaps([string]$a,[string]$b) { return $a -ieq $b -or $a.StartsWith($b+'\',[StringComparison]::OrdinalIgnoreCase) -or $b.StartsWith($a+'\',[StringComparison]::OrdinalIgnoreCase) }
function AssertApprovedConfiguration {
    if ($env:GWD_IIS_INIT_CONFIG_HASH) {
        $configDir = Join-Path ([Environment]::SystemDirectory) 'inetsrv\config'
        if ((Get-FileHash -LiteralPath (Join-Path $configDir 'applicationHost.config') -Algorithm SHA256).Hash -cne $env:GWD_IIS_INIT_CONFIG_HASH -or
            (Get-FileHash -LiteralPath (Join-Path $configDir 'redirection.config') -Algorithm SHA256).Hash -cne $env:GWD_IIS_INIT_REDIRECT_HASH) {
            throw 'IIS configuration changed after approval.'
        }
    }
}
function AssertOwnedTarget($manager) {
    $site = $manager.Sites[$siteName]; $pool = $manager.ApplicationPools[$poolName]
    if ($null -eq $site -or $null -eq $pool -or $site.Id -ne $expected) { throw 'Site or pool identity mismatch.' }
    if ($site.Bindings.Count -ne 1 -or $site.Bindings[0].Protocol -ne 'http' -or $site.Bindings[0].BindingInformation -ine $binding) { throw 'Binding changed.' }
    if ($site.Applications.Count -ne 1 -or $site.Applications['/'].ApplicationPoolName -ine $poolName -or $site.Applications['/'].VirtualDirectories.Count -ne 1 -or (FullPath $site.Applications['/'].VirtualDirectories['/'].PhysicalPath) -ine $root) { throw 'Root application changed.' }
    if ([string]$pool.ManagedRuntimeVersion -ine $runtime -or [string]$pool.ManagedPipelineMode -ne 'Integrated' -or $pool.Enable32BitAppOnWin64 -or [string]$pool.ProcessModel.IdentityType -ne 'ApplicationPoolIdentity') { throw 'Pool configuration changed.' }
    $anon = $manager.GetApplicationHostConfiguration().GetSection('system.webServer/security/authentication/anonymousAuthentication',$siteName)
    if ([string]$anon.GetAttributeValue('userName') -ne '') { throw 'Site-scoped anonymous identity changed.' }
    foreach ($other in $manager.Sites) {
        if ($other.Id -eq $site.Id) { continue }
        foreach ($b in $other.Bindings) {
            if ($b.Protocol -in @('http','https') -and $b.BindingInformation -match (':' + $port + ':')) { throw 'Initial target port is no longer exclusive.' }
        }
        foreach ($app in $other.Applications) {
            if ($app.ApplicationPoolName -ieq $poolName) { throw 'Pool became shared.' }
            foreach ($vd in $app.VirtualDirectories) { if (Overlaps $root (FullPath $vd.PhysicalPath)) { throw 'Physical ownership changed.' } }
        }
    }
}
AssertApprovedConfiguration
$manager = New-Object Microsoft.Web.Administration.ServerManager
try {
    if ($op -eq 'create') {
        $inetpub = Join-Path ([System.IO.Path]::GetPathRoot($root)) 'inetpub'
        $wwwroot = Join-Path $inetpub 'wwwroot'
        if ($root -ieq $inetpub -or $root -ieq $wwwroot -or
            ($root.StartsWith($inetpub+'\',[StringComparison]::OrdinalIgnoreCase) -and -not $root.StartsWith($wwwroot+'\',[StringComparison]::OrdinalIgnoreCase))) { throw 'Shared IIS container is not an application directory.' }
        if ($null -ne $manager.Sites[$siteName] -or $null -ne $manager.ApplicationPools[$poolName]) { throw 'Site or pool already exists.' }
        if (-not [System.IO.Directory]::Exists($root) -or [System.IO.Directory]::GetFileSystemEntries($root).Length -ne 0) { throw 'Target must be empty.' }
        foreach ($other in $manager.Sites) {
            foreach ($b in $other.Bindings) {
                if ($b.Protocol -in @('http','https') -and $b.BindingInformation -match (':' + $port + ':')) { throw 'Port already bound.' }
            }
            foreach ($app in $other.Applications) {
                foreach ($vd in $app.VirtualDirectories) {
                    if (Overlaps $root (FullPath $vd.PhysicalPath)) { throw 'Target overlaps existing IIS content.' }
                }
            }
        }
        $pool = $manager.ApplicationPools.Add($poolName)
        $pool.ManagedRuntimeVersion = $runtime
        $pool.ManagedPipelineMode = [Microsoft.Web.Administration.ManagedPipelineMode]::Integrated
        $pool.Enable32BitAppOnWin64 = $false
        $pool.ProcessModel.IdentityType = [Microsoft.Web.Administration.ProcessModelIdentityType]::ApplicationPoolIdentity
        $pool.AutoStart = $false
        $site = $manager.Sites.Add($siteName,'http',$binding,$root)
        $site.Applications['/'].ApplicationPoolName = $poolName
        $site.ServerAutoStart = $false
        # Scoped to this new site; no global auth policy or enabled flag changed.
        $anon = $manager.GetApplicationHostConfiguration().GetSection('system.webServer/security/authentication/anonymousAuthentication',$siteName)
        $anon.SetAttributeValue('userName','')
        $anon.SetAttributeValue('password','')
        if ($env:GWD_IIS_INIT_AUTH -ne 'Preserve') {
            $windows = $manager.GetApplicationHostConfiguration().GetSection('system.webServer/security/authentication/windowsAuthentication',$siteName)
            $windows.SetAttributeValue('enabled',($env:GWD_IIS_INIT_AUTH -eq 'Windows'))
            $anon.SetAttributeValue('enabled',($env:GWD_IIS_INIT_AUTH -eq 'Anonymous'))
        }
        $id = $site.Id
        AssertApprovedConfiguration
        $manager.CommitChanges()
        Write-Output ("GWD_IIS_SITE_ID=" + $id)
    } else {
        AssertOwnedTarget $manager
        $site = $manager.Sites[$siteName]; $pool = $manager.ApplicationPools[$poolName]
        if ($op -eq 'enable' -or $op -eq 'disable') {
            $value = $op -eq 'enable'
            if ($value -and ([string]$site.State -ne 'Started' -or [string]$pool.State -ne 'Started')) { throw 'Autostart cannot be enabled before verified startup.' }
            if ($value -and ($site.ServerAutoStart -or $pool.AutoStart)) { throw 'Expected initial target autostart disabled before enabling.' }
            if ($site.ServerAutoStart -ne $value -or $pool.AutoStart -ne $value) {
                AssertApprovedConfiguration
                $site.ServerAutoStart = $value; $pool.AutoStart = $value
                $manager.CommitChanges()
            }
            # New configuration session, not the mutated in-memory objects.
            $manager.Dispose()
            $manager = $null
            $manager = New-Object Microsoft.Web.Administration.ServerManager
            AssertOwnedTarget $manager
            $site = $manager.Sites[$siteName]; $pool = $manager.ApplicationPools[$poolName]
            if ($site.ServerAutoStart -ne $value -or $pool.AutoStart -ne $value) { throw 'Autostart readback differs after commit.' }
            if ($value -and ([string]$site.State -ne 'Started' -or [string]$pool.State -ne 'Started')) { throw 'Site or pool stopped during autostart readback.' }
            $readback = if ($value) { 'enabled' } else { 'disabled' }
            Write-Output ("GWD_IIS_AUTOSTART_VERIFIED=" + $readback)
        } elseif ($op -eq 'verify-enabled' -or $op -eq 'verify-disabled') {
            $value = $op -eq 'verify-enabled'
            if ($site.ServerAutoStart -ne $value -or $pool.AutoStart -ne $value) { throw 'Autostart state differs.' }
        } else { throw 'Unsupported operation.' }
        Write-Output ("GWD_IIS_SITE_ID=" + $site.Id)
    }
} finally { if ($null -ne $manager) { $manager.Dispose() } }
""";
}
