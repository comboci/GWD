using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private sealed record StandardFastFrontendOwnership(StandardFastHosted Hosted, StandardFastEntry[] Entries);

    private static bool IsStandardFastFrontendHostedPath(string path)
        => path.StartsWith(StandardFastFrontendDirectory + "/", StringComparison.OrdinalIgnoreCase);

    private static void RequireStandardFastFrontendManifestIndependent(IEnumerable<string> files, CancellationToken ct)
    {
        var manifests = files.Where(x => Path.GetFileName(x).Contains("staticwebassets",
            StringComparison.OrdinalIgnoreCase)).ToArray();
        // Both the published prefix and the source path are forbidden in
        // SDK asset metadata. A Vite manifest INSIDE dist is part of the UI
        // payload and is transferred with its chunks, not treated as SDK metadata.
        RequireStandardFastStaticManifestIndependent(manifests, ct, StandardFastFrontendDirectory);
        RequireStandardFastStaticManifestIndependent(manifests, ct, "ClientApp");
    }

    private static StandardFastFrontendOwnership? CaptureStandardFastFrontendOwnership(DeploymentProfile profile,
        StandardFastReceipt? prior, StandardFastInputs current, StandardFastHosted? hosted, CancellationToken ct)
    {
        if (prior?.Frontend is not { Ready: true } old || current.Frontend is not { } now ||
            old.IdentityHash != now.IdentityHash || old.ClientRelative != now.ClientRelative ||
            hosted is null || hosted.Hash != prior.HostedHash || !MatchesStandardFastFrontendHosted(old, hosted))
            return null;
        try
        {
            var folder = DeploymentPathSafety.RelativeFile(profile.HostingRoot, StandardFastFrontendDirectory);
            var actual = CaptureStandardFastFrontendOutput(profile, folder, ct, out var entries);
            return actual.Hash == old.OutputHash && actual.Count == old.OutputCount ? new(hosted, entries) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return null; }
    }

    private static void RequireStandardFastFrontendPublished(DeploymentProfile profile, string output,
        StandardFastFrontendState frontend, CancellationToken ct)
    {
        if (!frontend.Ready) throw new IOException("Frontend preparation proof is incomplete.");
        var folder = DeploymentPathSafety.RelativeFile(output, StandardFastFrontendDirectory);
        var actual = CaptureStandardFastFrontendOutput(profile, folder, ct, out _);
        if (actual.Hash != frontend.OutputHash || actual.Count != frontend.OutputCount)
            throw new IOException("Native Publish did not produce the declared independent frontend mapping.");
        RequireStandardFastFrontendManifestIndependent(StandardFastFiles(output, null, ct), ct);
    }

    private static void RequireStandardFastFrontendDestination(DeploymentProfile profile, string destination,
        string? expectedHash, CancellationToken ct)
    {
        RequireStandardCopyTargetClear(profile.HostingRoot);
        RequireMinimalParents(profile, destination);
        if (StandardFastExcludedTarget(profile, profile.HostingRoot, destination))
            throw new IOException("Independent frontend path is protected.");
        var exists = SourceMetadata.OptionalFile(destination);
        if (expectedHash is null ? exists : !exists || WorkspaceSynchronizer.Hash(destination, ct) != expectedHash)
            throw new IOException("Independent frontend destination no longer matches the planned ownership.");
    }

    private static void RequireStandardFastFrontendNames(StandardFastEntry[] old, StandardFastEntry[] current)
    {
        var oldNames = old.Select(x => x.Path).ToDictionary(x => x, StringComparer.OrdinalIgnoreCase);
        foreach (var item in current)
            if (oldNames.TryGetValue(item.Path, out var oldName) && oldName != item.Path)
                throw new IOException("Case-only frontend rename requires ordinary publication/review on Windows.");
        // File/directory conflicts cannot safely be resolved by deleting a
        // tree. Reject before any direct transfer, never remove directories.
        var all = old.Select(x => x.Path).Concat(current.Select(x => x.Path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in all)
        {
            for (var slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1))
                if (all.Contains(name[..slash]))
                    throw new IOException("Frontend file/directory rename conflicts with the proven inventory.");
        }
    }

    private static async Task<long> CopyStandardFastFrontendFileAsync(DeploymentProfile profile, string source,
        string destination, string newHash, string? oldHash, CancellationToken ct)
    {
        RequireStandardFastFrontendDestination(profile, destination, oldHash, ct);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var temp = DeploymentPathSafety.Normalize(destination + ".gwd-copy-" + Guid.NewGuid().ToString("N") + ".tmp");
        var owned = false;
        try
        {
            long length;
            using (var from = new FileStream(DeploymentPathSafety.Normalize(source), FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var to = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                length = from.Length;
                if (length > StandardFastMaxBytes) throw new IOException("Frontend asset exceeds the copy budget.");
                await from.CopyToAsync(to, ct);
                if (to.Length != length) throw new IOException("Independent frontend copy length mismatch.");
                to.Flush(flushToDisk: true);
            }
            if (WorkspaceSynchronizer.Hash(temp, ct) != newHash)
                throw new IOException("Frontend output changed during copy.");
            File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(source));
            ct.ThrowIfCancellationRequested();
            RequireStandardFastFrontendDestination(profile, destination, oldHash, ct);
            File.Move(temp, destination, overwrite: oldHash is not null);
            owned = false;
            return length;
        }
        finally
        {
            if (owned && SourceMetadata.OptionalFile(temp)) File.Delete(temp);
        }
    }

    private static void RetireStandardFastFrontendObsolete(DeploymentProfile profile, string folder,
        StandardFastEntry[] old, StandardFastEntry[] current, CancellationToken ct, ref int retired)
    {
        // Old ownership is proven against the whole prior hosted receipt.
        // Confirm that the actual post-copy tree equals new files PLUS old
        // obsolete files. Any additional/unexpected bytes block deletion.
        RequireStandardFastFrontendNames(old, current);
        var next = current.ToDictionary(x => x.Path, x => x.Hash, StringComparer.Ordinal);
        var obsolete = old.Where(x => !next.ContainsKey(x.Path)).ToArray();
        var expected = StandardFastPayloadDigest(current.Concat(obsolete));
        var actual = CaptureStandardFastFrontendOutput(profile, folder, ct, out _);
        if (actual != expected)
            throw new IOException("Hosted frontend differs from the verified old/new union; no obsolete file retired.");
        foreach (var entry in obsolete)
        {
            ct.ThrowIfCancellationRequested();
            var path = DeploymentPathSafety.RelativeFile(folder, entry.Path);
            RequireStandardFastFrontendDestination(profile, path, entry.Hash, ct);
        }
        // Entry HTML and all new chunks are already in place. Retire only
        // positively owned stale names. Never remove unknown files/folders.
        foreach (var entry in obsolete)
        {
            ct.ThrowIfCancellationRequested();
            var path = DeploymentPathSafety.RelativeFile(folder, entry.Path);
            RequireStandardFastFrontendDestination(profile, path, entry.Hash, ct);
            File.Delete(path);
            if (SourceMetadata.OptionalFile(path)) throw new IOException("Frontend obsolete file retirement did not complete.");
            retired++;
        }
        if (CaptureStandardFastFrontendOutput(profile, folder, ct, out _) != StandardFastPayloadDigest(current))
            throw new IOException("Hosted frontend does not equal the new generated inventory after retirement.");
    }

    private async Task<(StandardTransferResult Result, StandardFastReceipt? Candidate)> TransferStandardFastFrontendAsync(
        DeploymentProfile profile, StandardDotNetOptions options, StandardFastReceipt prior,
        StandardFastInputs before, StandardFastFrontendOwnership ownership, BuildPerformanceTrace trace, CancellationToken ct)
    {
        var copied = 0;
        var retired = 0;
        long bytes = 0;
        try
        {
            if (!IsStandardFastFrontendOnly(prior, before))
                throw new IOException("Frontend-only transfer lacks matching backend provenance.");
            var prepared = await PrepareStandardFastFrontendAsync(profile, options, prior, before, trace, ct);
            var frontend = prepared.Frontend!;
            var client = DeploymentPathSafety.RelativeFile(profile.SourceFolder, frontend.ClientRelative);
            var source = DeploymentPathSafety.RelativeFile(client, "dist");
            var target = DeploymentPathSafety.RelativeFile(profile.HostingRoot, StandardFastFrontendDirectory);
            var produced = CaptureStandardFastFrontendOutput(profile, source, ct, out var incoming);
            if (produced.Hash != frontend.OutputHash || produced.Count != frontend.OutputCount)
                throw new IOException("Prepared frontend changed before transfer.");
            await RequireExclusivePhysicalTargetAsync(profile, ct, compareLocalVolumes: true);
            var hosted = TryCaptureStandardFastHosted(profile, ct, prepared.StaticFiles, frontend);
            var confirmed = CaptureStandardFastFrontendOwnership(profile, prior, prepared, hosted, ct);
            if (confirmed is null || confirmed.Hosted != ownership.Hosted ||
                StandardFastPayloadDigest(confirmed.Entries) != StandardFastPayloadDigest(ownership.Entries))
                throw new IOException("Frontend destination changed during preparation; no direct copy.");
            RequireStandardFastFrontendNames(confirmed.Entries, incoming);
            var old = confirmed.Entries.ToDictionary(x => x.Path, x => x.Hash, StringComparer.Ordinal);
            var changes = incoming.Where(x => !old.TryGetValue(x.Path, out var hash) || hash != x.Hash).ToArray();
            foreach (var item in changes)
            {
                ct.ThrowIfCancellationRequested();
                RequireStandardFastFrontendDestination(profile, DeploymentPathSafety.RelativeFile(target, item.Path),
                    old.GetValueOrDefault(item.Path), ct);
            }
            trace.AddSkipped("dotnet build", "Proven unchanged backend input and native compiler state.");
            trace.AddSkipped("dotnet publish", "Independent frontend mapping outside SDK Static Web Assets.");
            _runner.Report($"[FAST][PLAN] FRONTEND_ONLY: Build=0; Publish=0; planned copies={changes.Length}. Runtime NOT_VERIFIED.");
            OperationPerformanceBaseline.Current?.MarkPhase("Copy independent frontend assets");
            // Copy new/changed chunks and manifests before HTML entrypoints.
            foreach (var item in changes.OrderBy(x => x.Path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(x => x.Path == "index.html" ? 1 : 0))
            {
                bytes += await CopyStandardFastFrontendFileAsync(profile,
                    DeploymentPathSafety.RelativeFile(source, item.Path),
                    DeploymentPathSafety.RelativeFile(target, item.Path), item.Hash, old.GetValueOrDefault(item.Path), ct);
                copied++;
            }
            RetireStandardFastFrontendObsolete(profile, target, confirmed.Entries, incoming, ct, ref retired);
            await RequireExclusivePhysicalTargetAsync(profile, ct, compareLocalVolumes: true);
            var finalInputs = TryCaptureStandardFastInputs(profile, options, ct);
            var finalHosted = TryCaptureStandardFastHosted(profile, ct, prepared.StaticFiles, frontend);
            if (!SameStandardFastInputs(finalInputs, prepared) || finalHosted is null ||
                finalHosted.FrontendInvariantHash != confirmed.Hosted.FrontendInvariantHash ||
                !MatchesStandardFastFrontendHosted(frontend, finalHosted) ||
                !MatchesStandardFastStaticHosted(prepared.StaticFiles, finalHosted))
                throw new IOException("Frontend transfer completed but final backend/source/host evidence differs.");
            ct.ThrowIfCancellationRequested();
            var receipt = CreateStandardFastReceipt(profile, finalInputs!, finalHosted, ct);
            if (receipt is null || receipt.FrontendOnlyReceipt)
                throw new IOException("Frontend transfer cannot establish new complete success evidence.");
            _runner.Report($"[FAST][FRONTEND_ONLY] SUCCESS: copied={copied}, retired={retired}, bytes={bytes}; Publish NOT_RUN.");
            return (new StandardTransferResult("NOT_RUN", "SUCCESS", profile.HostingRoot, copied, 0, bytes,
                UnchangedFiles: finalHosted.Count - copied) { RetiredFiles = retired }, receipt);
        }
        catch (Exception ex)
        {
            var status = copied > 0 || retired > 0 ? "PARTIAL" : ex is OperationCanceledException ? "CANCELLED" : "FAILED";
            var error = SecretRedactor.Redact(ex.Message);
            _runner.Report($"[FAST][FRONTEND_ONLY] {status}: copied={copied}, retired={retired}; {error}. No automatic Publish, rollback or IIS restart.");
            return (new StandardTransferResult("NOT_RUN", status, profile.HostingRoot, copied, 0, bytes, error)
                { RetiredFiles = retired }, null);
        }
    }

    private async Task<StandardTransferResult> CompleteStandardFastFrontendPublishAsync(DeploymentProfile profile,
        StandardDotNetOptions options, StandardFastInputs compiledEvidence, string published,
        StandardFastFrontendOwnership? ownership, StandardTransferResult result, CancellationToken ct)
    {
        if (!result.Success || ownership is null) return result;
        var retired = 0;
        try
        {
            await RequireExclusivePhysicalTargetAsync(profile, ct, compareLocalVolumes: true);
            var current = TryCaptureStandardFastInputs(profile, options, ct);
            if (!SameStandardFastInputs(current, compiledEvidence) || current?.Frontend is not { Ready: true } frontend)
                throw new IOException("Frontend/source/native evidence changed during Publish copy; no obsolete file retired.");
            RequireStandardFastFrontendPublished(profile, published, frontend, ct);
            var source = DeploymentPathSafety.RelativeFile(published, StandardFastFrontendDirectory);
            var target = DeploymentPathSafety.RelativeFile(profile.HostingRoot, StandardFastFrontendDirectory);
            _ = CaptureStandardFastFrontendOutput(profile, source, ct, out var incoming);
            RetireStandardFastFrontendObsolete(profile, target, ownership.Entries, incoming, ct, ref retired);
            _runner.Report($"[FAST][FRONTEND] Retired {retired} prior-owned obsolete frontend file(s) after standard copy.");
            return result with { RetiredFiles = retired,
                TransferStatus = retired > 0 ? "SUCCESS" : result.TransferStatus };
        }
        catch (Exception ex)
        {
            var error = SecretRedactor.Redact(ex.Message);
            var status = result.CopiedFiles > 0 || retired > 0 ? "PARTIAL" :
                ex is OperationCanceledException ? "CANCELLED" : "FAILED";
            _runner.Report("[FAST][FRONTEND] " + status + ": post-publish frontend retirement/verification failed; " + error);
            return result with { TransferStatus = status, Error = error, RetiredFiles = retired };
        }
    }
}
