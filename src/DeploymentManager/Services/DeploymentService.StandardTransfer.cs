using System.Text;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed record StandardTransferResult(string PublishStatus, string TransferStatus, string TargetPath,
    int CopiedFiles, int PreservedFiles, long Bytes, string? Error = null, string CleanupStatus = "NOT_APPLICABLE",
    int UnchangedFiles = 0)
{
    public int RetiredFiles { get; init; }
    public string? FastPlan { get; init; }
    public bool Success => (TransferStatus is "SUCCESS" or "NO_CHANGES") && CleanupStatus != "BLOCKED";
}

public sealed partial class DeploymentService
{
    // One ordinary publish, one copy, then discard the temporary output even
    // on failure/cancellation. There is deliberately no persistent retry copy.
    public async Task<StandardTransferResult> DirectIisPublishAsync(DeploymentProfile selected,
        StandardDotNetOptions? options = null, CancellationToken ct = default, bool changedOnly = false)
    {
        var profile = selected.SnapshotForHealth();
        RequireStandardLocalTarget(profile);
        // An explicit caller option wins. With no override, Fast follows the
        // saved Fast profile policy (or the configured Fast mode default when
        // selecting Fast from another mode), exactly as mode selection in GUI.
        var effectiveOptions = options ?? new StandardDotNetOptions(changedOnly
            ? profile.BuildMode == "Fast IIS Update"
                ? NormalizeDependencyMode(profile.DependencyResolutionMode)
                : _appData.GetBuildDependencyModes().ForBuild("Fast IIS Update")
            : "Neutral");
        using var operation = await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(_appData.Root, ct);
        // One bounded, private receipt for the last ordinary Fast operation.
        // Invalidate before any publish/copy, including Direct and Prepared.
        // A crash or partial transfer cannot leave an older success reusable.
        var temporary = DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(_appData.Root, "StandardPublishTemp"));
        RequireSeparateStandardOutput(profile, temporary);
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(_appData.Root, profile.HostingRoot);
        var prior = changedOnly ? ReadStandardFastReceipt() : null;
        InvalidateStandardFastReceipt();
        if (Directory.Exists(temporary)) prior = null; // interrupted scratch, never trust previous success
        using var lease = OpenStandardPublishTemp(temporary);
        StandardTransferResult? result = null;
        StandardFastReceipt? candidate = null;
        StandardCopyTargetLease? fastTarget = null;
        CheckoutLease? fastCheckout = null;
        BuildPerformanceTrace? fastTrace = null;
        string? fastPlan = null;
        StandardFastFrontendOwnership? oldFrontend = null;
        Exception? primary = null;
        try
        {
            StandardFastInputs? before = null;
            if (changedOnly)
            {
                _sourceInventoryPrefetch.Cancel();
                fastCheckout = AcquireDirectCheckoutLease(profile);
                fastTarget = AcquireStandardCopyTarget(profile, temporary, ct);
                OperationPerformanceBaseline.Current?.MarkPhase("Fast pre-publish evidence");
                var decisionTrace = new BuildPerformanceTrace("Fast IIS Update", StandardDependencyMode(effectiveOptions.DependencyMode));
                fastTrace = decisionTrace;
                LastPerformanceSnapshot = decisionTrace;
                using var decisionCommands = _runner.BeginPerformanceTrace(decisionTrace);
                // Reject a wrong physical IIS target before expensive
                // source hashing, npm, or compiler/cache mutation. The
                // actual transfer still verifies identity at its boundary.
                await decisionTrace.MeasureAsync("Fast target preflight",
                    () => RequireExclusivePhysicalTargetAsync(profile, ct, compareLocalVolumes: true));
                RequireStandardCopyTargetClear(profile.HostingRoot);
                before = decisionTrace.Measure("Fast input / cache evidence",
                    () => TryCaptureStandardFastInputs(profile, effectiveOptions, ct));
                var staticOnly = IsStandardFastStaticOnly(prior, before);
                var isolatedNoOp = CanUseStandardFastIsolatedNoOp(prior, before);
                var noOp = isolatedNoOp || (before is not null && prior is not null && before.NativeValid &&
                    prior.CacheHash == before.CacheHash && MatchesStandardFastReceiptInputs(prior, before));
                var frontendOnly = before is not null && IsStandardFastFrontendOnly(prior, before);
                // Old hosted frontend ownership is useful even for a mixed
                // backend/frontend Publish: retire only proven obsolete files.
                var checkOldFrontend = before?.Frontend is { } nextFrontend && prior?.Frontend is { } previousFrontend &&
                    nextFrontend.IdentityHash == previousFrontend.IdentityHash;
                if (before is not null && prior is not null && (noOp || staticOnly || frontendOnly || checkOldFrontend))
                {
                    var hosted = decisionTrace.Measure("Fast hosted evidence",
                        () => TryCaptureStandardFastHosted(profile, ct, before.StaticFiles, before.Frontend));
                    if (hosted is not null && hosted.Hash == prior.HostedHash &&
                        MatchesStandardFastStaticHosted(prior.StaticFiles, hosted) &&
                        MatchesStandardFastFrontendHosted(prior.Frontend, hosted))
                        oldFrontend = CaptureStandardFastFrontendOwnership(profile, prior, before, hosted, ct);
                    if (hosted is not null && hosted.Hash == prior.HostedHash &&
                        MatchesStandardFastStaticHosted(prior.StaticFiles, hosted) &&
                        MatchesStandardFastFrontendHosted(prior.Frontend, hosted) &&
                        (noOp || staticOnly || (frontendOnly && oldFrontend is not null)))
                    {
                        // Never bypass current target identity, even on a no-op.
                        await decisionTrace.MeasureAsync("Read-only IIS target identity",
                            () => RequireExclusivePhysicalTargetAsync(profile, ct, compareLocalVolumes: true));
                        RequireStandardCopyTargetClear(profile.HostingRoot);
                        var confirmed = decisionTrace.Measure("Recheck hosted bytes",
                            () => TryCaptureStandardFastHosted(profile, ct, before.StaticFiles, before.Frontend));
                        var finalInputs = decisionTrace.Measure("Recheck input / cache evidence",
                            () => TryCaptureStandardFastInputs(profile, effectiveOptions, ct));
                        if (confirmed == hosted && SameStandardFastInputs(finalInputs, before))
                        {
                            ct.ThrowIfCancellationRequested();
                            if (frontendOnly && oldFrontend is not null)
                            {
                                // An independently prepared/served frontend
                                // has no SDK manifest dependency. This selected
                                // route is terminal even if npm/copy fails.
                                fastPlan = "FRONTEND_ONLY";
                                (result, candidate) = await decisionTrace.MeasureAsync("Independent frontend transfer",
                                    () => TransferStandardFastFrontendAsync(profile, effectiveOptions, prior, before,
                                        oldFrontend, decisionTrace, ct));
                            }
                            else if (staticOnly)
                            {
                                // A selected static transfer is terminal for this
                                // operation, including failure or partial copy.
                                // Never automatically publish after a mutation.
                                fastPlan = "STATIC_ONLY";
                                (result, candidate) = await decisionTrace.MeasureAsync("Independent static transfer",
                                    () => TransferStandardFastStaticAsync(profile, effectiveOptions, prior, before, hosted, ct));
                                decisionTrace.AddSkipped("dotnet build", "Only proven independent Content bytes changed.");
                                decisionTrace.AddSkipped("dotnet publish", "Verified explicit source-to-host mapping; no publish invoked.");
                                decisionTrace.AddSkipped("Frontend", "No compiler or npm process invoked.");
                            }
                            else
                            {
                                // A proven stage-2/3 no-op can also migrate
                                // to per-project native evidence, without
                                // invoking the compiler or retaining artifacts.
                                candidate = isolatedNoOp ? prior : CreateStandardFastReceipt(profile, finalInputs!, hosted, ct);
                                if (candidate is null || candidate.FrontendOnlyReceipt)
                                {
                                    // A newly detected compiler/host mismatch
                                    // disproves the old full receipt. Replan
                                    // without it; never promote partial proof.
                                    candidate = null;
                                    prior = null;
                                    oldFrontend = null;
                                    _runner.Report("[FAST][EVIDENCE] Previous full proof could not be corroborated; no no-op authorized.");
                                }
                                else
                                {
                                    decisionTrace.AddSkipped("dotnet build", isolatedNoOp
                                        ? "Unchanged authored inputs and verified isolated hosted publication; ordinary native cache remains unproved."
                                        : "Verified unchanged authored inputs, SDK, native cache and hosted files.");
                                    decisionTrace.AddSkipped("dotnet publish", "Same successful transfer receipt; no publish payload retained.");
                                    decisionTrace.AddSkipped("Frontend", "No compiler or npm process invoked.");
                                    decisionTrace.AddSkipped("Copy", "Verified hosted bytes and target identity.");
                                    fastPlan = isolatedNoOp ? "ISOLATED_HOST_NO_OP" : "NO_OP";
                                    _runner.Report("[FAST][PLAN] " + fastPlan +
                                        ": Build=0; Publish=0; npm=0; tsc=0; Vite=0; Copied=0. Runtime NOT_VERIFIED.");
                                    result = new StandardTransferResult("NOT_RUN", "NO_CHANGES", profile.HostingRoot, 0, 0, 0,
                                        UnchangedFiles: hosted.Count);
                                }
                            }
                            LastPerformanceSnapshot = decisionTrace;
                        }
                    }
                }
                if (result is null)
                    _runner.Report("[FAST][DECISION] Native publication required: " +
                        (before is null ? "unsupported or incomplete input coverage" :
                         prior is null ? "no valid previous success receipt" :
                         prior.InputsHash != before.InputsHash ? "effective inputs/toolchain changed" :
                         !before.NativeValid || prior.CacheHash != before.CacheHash ? "native compiler cache not proven" :
                         "hosted files or target evidence changed") +
                        "; dependency policy=" + StandardDependencyMode(effectiveOptions.DependencyMode) +
                        ". No compiler or MSBuild-child skip claimed.");
            }
            if (result is null)
            {
                // In supported products, prepare exactly the product-owned
                // frontend once, before SDK evaluation. An unknown target
                // never receives a guessed skip property or a second npm.
                if (before?.Frontend is not null)
                    before = await PrepareStandardFastFrontendAsync(profile, effectiveOptions, prior,
                        before, fastTrace!, ct);

                // The lock already proves this private scratch identity;
                // do not create a publish folder on NO_OP or direct asset
                // routes. Materialize it only for an actual SDK invocation.
                Directory.CreateDirectory(temporary);
                var payloadFolder = temporary;
                string? isolatedNative = null;
                StandardFastBackendPlan? backendPlan = null;
                StandardFastInputs? compiledEvidence = null;
                var trustedStart = false;
                if (changedOnly && before is not null)
                {
                    trustedStart = before.NativeEmpty || (prior is not null && before.NativeValid &&
                        before.CacheHash == prior.CacheHash &&
                        (MatchesStandardFastReceiptInputs(prior, before) || IsStandardFastStaticOnly(prior, before) ||
                         StandardFastFrontendBackendUnchanged(prior, before)));
                    if (!trustedStart)
                    {
                        backendPlan = PlanStandardFastBackend(prior, before);
                        if (backendPlan is not null)
                        {
                            // Refresh current target and source/cache proof
                            // before retiring any prior-owned intermediate.
                            await RequireExclusivePhysicalTargetAsync(profile, ct, compareLocalVolumes: true);
                            RequireStandardCopyTargetClear(profile.HostingRoot);
                            var confirmed = TryCaptureStandardFastInputs(profile, effectiveOptions, ct);
                            if (!SameStandardFastInputs(confirmed, before) ||
                                confirmed?.Backend is not { ClockSafe: true } ||
                                StandardFastDigest(confirmed.Backend) != StandardFastDigest(before.Backend))
                                throw new IOException("Backend source/cache evidence changed before repair; no compiler output was retired.");
                            OperationPerformanceBaseline.Current?.MarkPhase("Repair proven project compiler intermediates");
                            fastPlan = "BACKEND_INCREMENTAL";
                            _runner.Report("[FAST][PLAN] BACKEND_INCREMENTAL: one native Publish; no separate Build. " +
                                "Only changed projects, their transitive consumers or missing-output evidence are invalidated.");
                            ApplyStandardFastBackendPlan(profile, backendPlan, ct);
                            trustedStart = true;
                        }
                        else if (before.Backend is not null)
                        {
                            // Untrusted native state must not be used to
                            // publish old binaries. The SDK creates a clean,
                            // private native layout for this operation only.
                            // Existing ordinary bin/obj and user files remain.
                            payloadFolder = DeploymentPathSafety.RelativeFile(temporary, "payload");
                            isolatedNative = DeploymentPathSafety.RelativeFile(temporary, "native");
                            Directory.CreateDirectory(payloadFolder);
                            Directory.CreateDirectory(isolatedNative);
                            fastPlan = "CLEAN_NATIVE_PUBLISH";
                            _runner.Report("[FAST][PLAN] CLEAN_NATIVE_PUBLISH: unsupported cache provenance or global input change; " +
                                "one native Publish with operation-owned SDK artifacts, no original cache deletion.");
                        }
                    }
                    else _runner.Report("[FAST][PLAN] STANDARD_PUBLISH: trusted or cold native MSBuild state; one Publish, no separate Build.");
                }
                if (changedOnly && !trustedStart && backendPlan is null && isolatedNative is null)
                    _runner.Report("[FAST][PLAN] STANDARD_PUBLISH: no supported native repair proof; original project targets remain authoritative.");

                if (changedOnly) fastPlan ??= "STANDARD_PUBLISH";
                await RunStandardDotNetAsync(profile, payloadFolder, effectiveOptions, ct,
                    checkoutLeaseHeld: fastCheckout is not null, isolatedNativePath: isolatedNative,
                    preparedFrontend: before?.Frontend is not null ? before : null, operationTrace: fastTrace);
                if (changedOnly && before is not null)
                {
                    // Every admitted graph, including a cold ordinary
                    // Publish, must still have the same authored inputs
                    // before any destination mutation. A CLI exit alone
                    // does not establish repaired/isolated DLL provenance.
                    OperationPerformanceBaseline.Current?.MarkPhase("Verify native compiler outputs before transfer");
                    compiledEvidence = TryCaptureStandardFastInputs(profile, effectiveOptions, ct);
                    if (compiledEvidence is null || !compiledEvidence.EffectiveConfigValid ||
                        compiledEvidence.InputsHash != before.InputsHash || compiledEvidence.Frontend != before.Frontend)
                        throw new IOException("Source/toolchain/frontend changed during Publish; transfer blocked.");
                    if (isolatedNative is not null)
                    {
                        if (compiledEvidence.CacheHash != before.CacheHash)
                            throw new IOException("SDK changed ordinary native caches during isolated Publish; transfer blocked.");
                        RequireStandardFastIsolatedPayload(profile, before.Backend!, isolatedNative, payloadFolder,
                            effectiveOptions.Configuration ?? "Release", ct);
                    }
                    else if (backendPlan is not null)
                    {
                        if (!compiledEvidence.NativeValid || compiledEvidence.Backend is not { Complete: true } repaired)
                            throw new IOException("Repaired project compiler outputs are incomplete; transfer blocked.");
                        RequireStandardFastBackendPayload(profile, repaired, payloadFolder, ct);
                    }
                    else if (trustedStart && compiledEvidence.Backend is { Complete: true } native)
                        RequireStandardFastBackendPayload(profile, native, payloadFolder, ct);
                    if (compiledEvidence.Frontend is { } frontend)
                    {
                        RequireStandardFastFrontendPublished(profile, payloadFolder, frontend, ct);
                        // Reconfirm the prior complete hosted identity before
                        // any ordinary transfer can authorize old UI retirement.
                        if (oldFrontend is not null)
                        {
                            var currentHosted = TryCaptureStandardFastHosted(profile, ct, before.StaticFiles, frontend);
                            var confirmed = CaptureStandardFastFrontendOwnership(profile, prior, before, currentHosted, ct);
                            if (confirmed is null || confirmed.Hosted != oldFrontend.Hosted ||
                                StandardFastPayloadDigest(confirmed.Entries) != StandardFastPayloadDigest(oldFrontend.Entries))
                            {
                                oldFrontend = null;
                                _runner.Report("[FAST][FRONTEND] Old ownership changed before Publish copy; no obsolete file deletion authorized.");
                            }
                            else
                            {
                                _ = CaptureStandardFastFrontendOutput(profile,
                                    DeploymentPathSafety.RelativeFile(payloadFolder, StandardFastFrontendDirectory), ct, out var incoming);
                                RequireStandardFastFrontendNames(confirmed.Entries, incoming);
                            }
                        }
                    }
                }
                result = await CopyStandardIisFilesAsync(profile, payloadFolder, prepared: false, ct, changedOnly, fastTarget);
                if (before?.Frontend is not null)
                    result = await CompleteStandardFastFrontendPublishAsync(profile, effectiveOptions, compiledEvidence!,
                        payloadFolder, oldFrontend, result, ct);
                if (changedOnly && result.Success && before is not null)
                {
                    var after = TryCaptureStandardFastInputs(profile, effectiveOptions, ct);
                    if (compiledEvidence is not null && !SameStandardFastInputs(after, compiledEvidence))
                    {
                        result = result with
                        {
                            TransferStatus = result.CopiedFiles > 0 || result.RetiredFiles > 0 ? "PARTIAL" : "FAILED",
                            Error = "Source/toolchain/native/frontend evidence changed during transfer; new success receipt refused."
                        };
                        _runner.Report("[FAST][EVIDENCE] " + result.TransferStatus + ": " + result.Error);
                    }
                    else if (trustedStart || isolatedNative is not null || before.Frontend is not null)
                    {
                        var produced = TryCaptureStandardFastPayload(profile, payloadFolder, ct);
                        var hosted = TryCaptureStandardFastHosted(profile, ct, after?.StaticFiles, after?.Frontend);
                        if (after is not null && after.EffectiveConfigValid &&
                            (isolatedNative is not null || (trustedStart ? after.NativeValid : after.Frontend is { Ready: true })) &&
                            after.InputsHash == before.InputsHash && after.Frontend == before.Frontend &&
                            produced is not null && hosted is not null && produced == hosted.Payload &&
                            MatchesStandardFastStaticHosted(after.StaticFiles, hosted) &&
                            MatchesStandardFastFrontendHosted(after.Frontend, hosted))
                        {
                            candidate = CreateStandardFastReceipt(profile, after, hosted, ct,
                                frontendOnly: !trustedStart && isolatedNative is null, isolatedHost: isolatedNative is not null);
                            if (candidate is { IsolatedHostDigest: not null })
                                _runner.Report("[FAST][EVIDENCE] Verified isolated hosted success; unchanged next run may skip Publish, ordinary native cache remains unproved.");
                            else if (candidate is { FrontendOnlyReceipt: true })
                                _runner.Report("[FAST][EVIDENCE] Frontend-only success evidence; npm reuse permitted, ordinary native cache remains unproved.");
                        }
                        else _runner.Report("[FAST][EVIDENCE] Receipt not established: inputs/cache changed, cache is incomplete, or hosted payload differs from publish.");
                    }
                    else _runner.Report("[FAST][EVIDENCE] Receipt not established: preexisting or changed compiler state has no validated provenance.");
                }
            }
        }
        catch (Exception ex) { primary = ex; throw; }
        finally
        {
            // No cancellation token here: cancellation also requires cleanup.
            try
            {
                try
                {
                    OperationPerformanceBaseline.Current?.MarkPhase("Discard temporary publish output");
                    DeleteStandardPublishDirectory(temporary);
                    if (result is not null) result = result with { CleanupStatus = "SUCCESS" };
                    // Output sink failures cannot change the confirmed filesystem cleanup result.
                    try { _runner.Report("[PUBLISH] No temporary Publish payload or isolated native state retained."); }
                    catch (Exception logError) when (logError is IOException or ObjectDisposedException)
                    {
                        try { InternalDiagnostics.Record(logError, "Report completed direct publish cleanup"); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    var message = "OUTPUT_CLEANUP_BLOCKED: " + SecretRedactor.Redact(ex.Message);
                    try { _runner.Report("[PUBLISH] " + message); }
                    catch (Exception logError) { try { InternalDiagnostics.Record(logError, "Report blocked direct publish cleanup"); } catch { } }
                    if (primary is null && result is not null)
                        result = result with { CleanupStatus = "BLOCKED", Error = (result.Error is null ? "" : result.Error + "; ") + message };
                    else if (primary is null) throw;
                }
                // Persist only after the actual transfer/no-op and scratch
                // cleanup have succeeded, while all operation leases are held.
                if (primary is null && result is { Success: true } && candidate is not null &&
                    !ct.IsCancellationRequested)
                    TryWriteStandardFastReceipt(candidate);
            }
            finally
            {
                fastTrace?.Complete();
                try { fastTarget?.Dispose(); }
                finally { fastCheckout?.Dispose(); }
            }
        }
        if (changedOnly && result is not null) result = result with { FastPlan = fastPlan };
        return result!;
    }

    // External prepared input belongs to the operator; it is not copied into
    // a GWD staging/backup folder and is never deleted by this operation.
    public async Task<StandardTransferResult> PreparedIisCopyAsync(DeploymentProfile selected, string folder,
        CancellationToken ct = default)
    {
        var profile = selected.SnapshotForHealth();
        RequireStandardLocalTarget(profile);
        using var operation = await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(_appData.Root, ct);
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(_appData.Root, profile.HostingRoot);
        InvalidateStandardFastReceipt();
        return await CopyStandardIisFilesAsync(profile, folder, prepared: true, ct);
    }

    private static void RequireStandardLocalTarget(DeploymentProfile profile)
    {
        if (profile.TargetMode != "Local Server" || profile.DeploymentLayout != "Single Folder" ||
            profile.IisSiteSelection is not ("Existing" or "By name") || string.IsNullOrWhiteSpace(profile.SiteName))
            throw new IOException("Direct copy requires a saved existing local, dedicated Single Folder IIS target.");
        profile.HostingRoot = DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        if (!Directory.Exists(profile.HostingRoot))
            throw new IOException("The saved IIS hosting folder does not exist. Use IIS Utility for setup.");
    }

    // These are only filesystem boundaries, not deployment preflight.
    private static void RequireSeparateStandardOutput(DeploymentProfile profile, string output)
    {
        foreach (var other in new[] { profile.SourceFolder, profile.HostingRoot, profile.ReadyPublishFolder,
            profile.DeploymentRoot, profile.BackupRoot, profile.PersistentDataRoot, profile.ApplicationBackupRoot,
            profile.RecoveryBackupRoot, profile.DatabaseBackupRoot, profile.WorkspaceRoot, profile.DeploymentRepositoryFolder,
            profile.InstallerCacheFolder, profile.DatabaseFilePath, profile.DatabaseCreationDirectory, profile.DataProtectionKeyRingPath })
        {
            if (string.IsNullOrWhiteSpace(other) || !Path.IsPathFullyQualified(other)) continue;
            DeploymentPathSafety.RequireSeparate(output, other);
            if (Path.GetPathRoot(other) is { Length: 3 } drive && drive[1] == ':')
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(output, other);
        }
    }

    // Single fixed scratch directory with a small ownership lock, not a
    // generation store or receipt. After a crash the next Direct operation
    // clears only this proven private scratch. Never delete an unknown folder.
    private static FileStream OpenStandardPublishTemp(string temporary)
    {
        const string owner = "GWD temporary publish workspace v1";
        var lockPath = DeploymentPathSafety.Normalize(temporary + ".lock");
        var lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (lease.Length > 128) throw new IOException("Unrecognized temporary publish lock.");
            var bytes = new byte[checked((int)lease.Length)];
            lease.ReadExactly(bytes);
            var prior = Encoding.UTF8.GetString(bytes);
            if (prior == owner) DeleteStandardPublishDirectory(temporary);
            else
            {
                if (prior.Length != 0) throw new IOException("Unrecognized temporary publish ownership.");
                try { _ = File.GetAttributes(temporary); throw new IOException("Unowned temporary publish folder; deletion blocked."); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                lease.Write(Encoding.UTF8.GetBytes(owner));
                lease.Flush(flushToDisk: true);
            }
            // Ownership is established by the lock. Only a selected
            // Publish needs to materialize the directory.
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private static void DeleteStandardPublishDirectory(string directory)
    {
        var path = DeploymentPathSafety.Normalize(directory);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Temporary publish path is not a regular directory.");
        DeploymentPathSafety.RequirePlainTree(path);
        Directory.Delete(path, recursive: true);
    }

    private sealed class StandardCopyTargetLease(string target, FileStream targetLock, FileStream volumeLock) : IDisposable
    {
        public string Target { get; } = target;
        public void Dispose()
        {
            try { volumeLock.Dispose(); }
            finally { targetLock.Dispose(); }
        }
    }

    private StandardCopyTargetLease AcquireStandardCopyTarget(DeploymentProfile profile, string source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var target = profile.HostingRoot;
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(source, target);
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(_appData.Root, target);
        foreach (var reserved in new[] { profile.SourceFolder, profile.BackupRoot, profile.ApplicationBackupRoot,
            profile.RecoveryBackupRoot, profile.DatabaseBackupRoot, profile.WorkspaceRoot, profile.DeploymentRepositoryFolder,
            profile.InstallerCacheFolder })
            if (!string.IsNullOrWhiteSpace(reserved) && Path.IsPathFullyQualified(reserved))
            {
                DeploymentPathSafety.RequireSeparate(target, reserved);
                if (Path.GetPathRoot(reserved) is { Length: 3 } drive && drive[1] == ':')
                    DeploymentPathSafety.RequireSeparateLocalVolumePaths(target, reserved);
            }


        // Same physical leases as the previous ordinary transfer, acquired in the same order.
        var targetLock = new FileStream(DeploymentPathSafety.Normalize(target + ".gwd.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        FileStream? volumeLock = null;
        try
        {
            var volume = Path.GetPathRoot(target)!;
            volumeLock = new FileStream(DeploymentPathSafety.Normalize(Path.Combine(volume, ".gwd-content.lock")),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            RequireStandardCopyTargetClear(target);
            return new StandardCopyTargetLease(target, targetLock, volumeLock);
        }
        catch
        {
            try { volumeLock?.Dispose(); }
            finally { targetLock.Dispose(); }
            throw;
        }
    }

    private static void RequireStandardCopyTargetClear(string target)
    {
        var volume = Path.GetPathRoot(target)!;
        if (SourceMetadata.OptionalFile(Path.Combine(volume, ".gwd-content.unresolved")) ||
            HasIncompletePayload(target))
            throw new IOException("An unresolved legacy deployment exists. Review it before direct copying.");
        for (var ancestor = target; !string.IsNullOrEmpty(Path.GetDirectoryName(ancestor)); ancestor = Path.GetDirectoryName(ancestor)!)
            if (SourceMetadata.OptionalFile(ancestor + ".gwd.unresolved"))
                throw new IOException("An unresolved IIS target exists. Review it before direct copying.");
    }

    private async Task<StandardTransferResult> CopyStandardIisFilesAsync(DeploymentProfile profile, string folder,
        bool prepared, CancellationToken ct, bool changedOnly = false, StandardCopyTargetLease? heldTargetLease = null)
    {
        var publishStatus = prepared ? "NOT_RUN" : "SUCCESS";
        int copied = 0, preserved = 0, unchanged = 0;
        long bytes = 0;
        var target = profile.HostingRoot;
        try
        {
            OperationPerformanceBaseline.Current?.MarkPhase("Direct copy target identity");
            ct.ThrowIfCancellationRequested();
            var source = DeploymentPathSafety.RequireExclusiveLocalTarget(folder);
            if (HasIncompletePayload(source) ||
                SourceMetadata.OptionalFile(Path.Combine(source, TechnologyPackageOnlyMarker)))
                throw new IOException("The selected input is incomplete or package-only, not a ready IIS publish.");
            using var targetLease = heldTargetLease is null ? AcquireStandardCopyTarget(profile, source, ct) : null;
            // A Fast lease spans planning, publish, transfer and receipt commit.
            if (heldTargetLease is not null && !PathsEqual(heldTargetLease.Target, target))
                throw new IOException("Standard copy target lease does not match the selected hosting folder.");
            RequireStandardCopyTargetClear(target);

            // One read-only IIS virtual-directory inventory, no state queries,
            // binding/port/SQL scans, provisioning, stop, start or recycle.
            await RequireExclusivePhysicalTargetAsync(profile, ct, compareLocalVolumes: true);
            var application = PublishedWebApplication.Inspect(source);
            if (prepared)
            {
                var validation = ValidatePreparedApplication(source, application);
                if (!validation.Ok) throw new InvalidDataException(validation.Detail);
            }
            var existingConfig = DeploymentPathSafety.RelativeFile(target, "web.config");
            if (ExistsRegularFile(existingConfig))
            {
                var existing = PublishedWebApplication.Inspect(target, inspectTree: false);
                if (!string.Equals(existing.ApplicationBinary, application.ApplicationBinary, StringComparison.OrdinalIgnoreCase) ||
                    existing.FrameworkDependent != application.FrameworkDependent)
                    throw new IOException("The publish entrypoint differs from the existing hosted application. Use Full or IIS Utility.");
            }

            // Plan only the actual incoming file names. Do not hash the
            // destination tree or delete files absent from the source.
            var files = new List<(string Source, string Destination, string Relative)>();
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(source, file);
                var destination = DeploymentPathSafety.RelativeFile(target, relative);
                // Folder Publish receipts describe local source/output paths, not application content.
                if (MinimalMetadata(relative) || relative.Equals(PublishReceiptName, StringComparison.OrdinalIgnoreCase) ||
                    relative.Equals("gwd-release-integrity.json", StringComparison.OrdinalIgnoreCase) ||
                    relative.Equals("app_offline.htm", StringComparison.OrdinalIgnoreCase) || MinimalProtected(profile, relative) ||
                    DirectConfiguredData(profile, destination))
                { preserved++; continue; }
                RequireMinimalParents(profile, destination);
                var exists = ExistsRegularFile(destination);
                if (exists && (MinimalMutableConfiguration(profile, relative) ||
                    relative.Equals("web.config", StringComparison.OrdinalIgnoreCase)))
                { preserved++; continue; }
                files.Add((file, destination, relative));
            }

            if (!files.Any(f => f.Relative.Equals(application.ApplicationBinary, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("The startup application file is excluded by the configured data protection policy.");

            OperationPerformanceBaseline.Current?.MarkPhase(changedOnly ? "Compare and copy changes" : "Copy / overwrite");
            var incomingBuffer = changedOnly ? new byte[65536] : Array.Empty<byte>();
            var hostedBuffer = changedOnly ? new byte[incomingBuffer.Length] : Array.Empty<byte>();
            // Copy assets before the HTML entrypoint. This is not a globally
            // atomic release switch; runtime verification remains independent.
            foreach (var file in files.OrderBy(f => f.Relative.EndsWith("index.html", StringComparison.OrdinalIgnoreCase) ? 2 :
                changedOnly && IsStandardFastFrontendHostedPath(f.Relative.Replace('\\', '/')) &&
                (f.Relative.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                 f.Relative.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) ? 1 : 0))
            {
                ct.ThrowIfCancellationRequested();
                var input = DeploymentPathSafety.Normalize(file.Source);
                var destination = DeploymentPathSafety.RelativeFile(target, file.Relative);
                RequireMinimalParents(profile, destination);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                DeploymentPathSafety.Normalize(destination);
                // Recheck protected configuration before overwrite, and
                // use non-overwriting move when creating such a file.
                var preserveExisting = MinimalMutableConfiguration(profile, file.Relative) ||
                    file.Relative.Equals("web.config", StringComparison.OrdinalIgnoreCase);
                if (preserveExisting && ExistsRegularFile(destination))
                { preserved++; continue; }
                if (changedOnly && await MatchesHostedBytesAsync(input, destination, incomingBuffer, hostedBuffer, ct))
                { unchanged++; continue; }
                var temporary = DeploymentPathSafety.Normalize(destination + ".gwd-copy-" + Guid.NewGuid().ToString("N") + ".tmp");
                var ownedTemporary = false;
                try
                {
                    long length;
                    using (var from = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var to = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        ownedTemporary = true;
                        length = from.Length;
                        await from.CopyToAsync(to, ct);
                        if (to.Length != length) throw new IOException("Copy length mismatch: " + file.Relative);
                    }
                    File.SetLastWriteTimeUtc(temporary, File.GetLastWriteTimeUtc(input));
                    ct.ThrowIfCancellationRequested();
                    DeploymentPathSafety.Normalize(destination);
                    File.Move(temporary, destination, overwrite: !preserveExisting);
                    ownedTemporary = false;
                    copied++; bytes += length;
                }
                finally
                {
                    if (ownedTemporary && SourceMetadata.OptionalFile(temporary)) File.Delete(temporary);
                }
            }
            var outcome = changedOnly && copied == 0 ? "NO_CHANGES" : "SUCCESS";
            ReportStandardCopyOutcome($"[COPY] {outcome}: {copied} file(s), {bytes} bytes, {unchanged} identical, {preserved} protected/metadata file(s) skipped. Runtime NOT_VERIFIED.");
            return new(publishStatus, outcome, target, copied, preserved, bytes, UnchangedFiles: unchanged);
        }
        catch (Exception ex)
        {
            var status = copied > 0 ? "PARTIAL" : ex is OperationCanceledException ? "CANCELLED" : "FAILED";
            var error = SecretRedactor.Redact(ex.Message);
            ReportStandardCopyOutcome($"[COPY] {status}: {copied} file(s) copied; {error}. No rollback, IIS restart or automatic re-publish.");
            return new(publishStatus, status, target, copied, preserved, bytes, error, UnchangedFiles: unchanged);
        }
    }

    // Reporting a terminal result must not change the transfer result already observed.
    private void ReportStandardCopyOutcome(string message)
    {
        try { _runner.Report(message); }
        catch (Exception logError) when (logError is IOException or ObjectDisposedException)
        {
            try { InternalDiagnostics.Record(logError, "Report standard IIS copy outcome"); } catch { }
        }
    }

    private static async Task<bool> MatchesHostedBytesAsync(string input, string destination,
        byte[] incoming, byte[] hosted, CancellationToken ct)
    {
        FileStream existing;
        try { existing = new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return false; }
        using (existing)
        using (var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (source.Length != existing.Length) return false;
            long remaining = source.Length;
            while (remaining > 0)
            {
                ct.ThrowIfCancellationRequested();
                int count = (int)Math.Min(remaining, incoming.Length);
                await source.ReadExactlyAsync(incoming.AsMemory(0, count), ct);
                await existing.ReadExactlyAsync(hosted.AsMemory(0, count), ct);
                if (!incoming.AsSpan(0, count).SequenceEqual(hosted.AsSpan(0, count))) return false;
                remaining -= count;
            }
            return true;
        }
    }

    private static bool DirectConfiguredData(DeploymentProfile profile, string file)
    {
        var dataRoot = !string.IsNullOrWhiteSpace(profile.PersistentDataRoot) ? profile.PersistentDataRoot :
            Path.IsPathFullyQualified(profile.DeploymentRoot ?? "") ? ProjectStorage.Data(profile) : "";
        foreach (var path in new[] { dataRoot, profile.DatabaseCreationDirectory, profile.DataProtectionKeyRingPath,
            profile.DatabaseFilePath })
            if (!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
                DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(path), file)) return true;
        return false;
    }
}
