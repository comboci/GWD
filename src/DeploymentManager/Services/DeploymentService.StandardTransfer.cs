using System.Text;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed record StandardTransferResult(string PublishStatus, string TransferStatus, string TargetPath,
    int CopiedFiles, int PreservedFiles, long Bytes, string? Error = null, string CleanupStatus = "NOT_APPLICABLE",
    int UnchangedFiles = 0)
{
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
        var temporary = DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(_appData.Root, "StandardPublishTemp"));
        RequireSeparateStandardOutput(profile, temporary);
        using var lease = OpenStandardPublishTemp(temporary);
        StandardTransferResult? result = null;
        Exception? primary = null;
        try
        {
            if (changedOnly)
                _runner.Report("[FAST][PLAN] STANDARD_PUBLISH: pre-build input/target proof not yet established; dependency policy=" +
                    StandardDependencyMode(effectiveOptions.DependencyMode) + ". No compiler skip claimed.");
            await RunStandardDotNetAsync(profile, temporary, effectiveOptions, ct);
            result = await CopyStandardIisFilesAsync(profile, temporary, prepared: false, ct, changedOnly);
        }
        catch (Exception ex) { primary = ex; throw; }
        finally
        {
            // No cancellation token here: cancellation also requires cleanup.
            try
            {
                OperationPerformanceBaseline.Current?.MarkPhase("Discard temporary publish output");
                DeleteStandardPublishDirectory(temporary);
                if (result is not null) result = result with { CleanupStatus = "SUCCESS" };
                _runner.Report("[PUBLISH] Temporary output removed; no Publish archive retained.");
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
        }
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
            Directory.CreateDirectory(temporary);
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

    private async Task<StandardTransferResult> CopyStandardIisFilesAsync(DeploymentProfile profile, string folder,
        bool prepared, CancellationToken ct, bool changedOnly = false)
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

            // Participate in the legacy physical destination leases, without
            // creating a deployment journal or starting an IIS mutation attempt.
            using var targetLease = new FileStream(DeploymentPathSafety.Normalize(target + ".gwd.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var volume = Path.GetPathRoot(target)!;
            using var volumeLease = new FileStream(DeploymentPathSafety.Normalize(Path.Combine(volume, ".gwd-content.lock")),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (SourceMetadata.OptionalFile(Path.Combine(volume, ".gwd-content.unresolved")) ||
                HasIncompletePayload(target))
                throw new IOException("An unresolved legacy deployment exists. Review it before direct copying.");
            for (var ancestor = target; !string.IsNullOrEmpty(Path.GetDirectoryName(ancestor)); ancestor = Path.GetDirectoryName(ancestor)!)
                if (SourceMetadata.OptionalFile(ancestor + ".gwd.unresolved"))
                    throw new IOException("An unresolved IIS target exists. Review it before direct copying.");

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
                if (MinimalMetadata(relative) || relative.Equals("gwd-release-integrity.json", StringComparison.OrdinalIgnoreCase) ||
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
            foreach (var file in files.OrderBy(f => f.Relative.EndsWith("index.html", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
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
            _runner.Report($"[COPY] {outcome}: {copied} file(s), {bytes} bytes, {unchanged} identical, {preserved} protected/metadata file(s) skipped. Runtime NOT_VERIFIED.");
            return new(publishStatus, outcome, target, copied, preserved, bytes, UnchangedFiles: unchanged);
        }
        catch (Exception ex)
        {
            var status = copied > 0 ? "PARTIAL" : ex is OperationCanceledException ? "CANCELLED" : "FAILED";
            var error = SecretRedactor.Redact(ex.Message);
            _runner.Report($"[COPY] {status}: {copied} file(s) copied; {error}. No rollback, IIS restart or automatic re-publish.");
            return new(publishStatus, status, target, copied, preserved, bytes, error, UnchangedFiles: unchanged);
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
