using System.Text.RegularExpressions;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Product-owned independence declaration, never an extension-based
    // inference about wwwroot, Vite or SDK-generated Static Web Assets.
    private const int StandardFastMaxStaticFiles = 64;
    private const long StandardFastMaxStaticFileBytes = 64L * 1024 * 1024;
    private const long StandardFastMaxStaticBytes = 256L * 1024 * 1024;
    private const string StandardFastStaticDirectory = "GwdIndependentStatic";
    private sealed record StandardFastStaticMapping(string SourceRelative, string TargetRelative);
    private sealed record StandardFastStaticFile(string SourceRelative, string TargetRelative, string Hash);

    private static bool IsStandardFastStaticFolderPath(string path)
        => path.StartsWith(StandardFastStaticDirectory + "/", StringComparison.OrdinalIgnoreCase);

    private static bool IsStandardFastStaticTargetName(string? path)
    {
        if (path is null || path.Length > 180 ||
            !Regex.IsMatch(path, @"\AGwdIndependentStatic/(?:[A-Za-z0-9_-]+/)*[A-Za-z0-9_-]+\.(?:txt|html|css|js|png|jpg|jpeg|gif|webp|svg|ico|woff|woff2|pdf)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        return !path.Split('/').Any(part => Regex.IsMatch(Path.GetFileNameWithoutExtension(part),
            @"\A(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    private static StandardFastStaticMapping ReadStandardFastStaticMapping(string root, string startup, XElement item)
    {
        var include = ((string?)item.Attribute("Include") ?? "").Replace('\\', '/');
        // Exact literal Content item, no Link, TargetPath, condition, glob,
        // Update, transforms, output copies or other metadata.
        if (item.Attributes().Count() != 3 || item.HasElements || !string.IsNullOrWhiteSpace(item.Value) ||
            (string?)item.Attribute("CopyToPublishDirectory") != "Always" ||
            (string?)item.Attribute("GwdIndependentStatic") != "true" ||
            !IsStandardFastStaticTargetName(include))
            throw new IOException("Content is not an explicit independent static mapping.");
        var source = DeploymentPathSafety.RelativeFile(Path.GetDirectoryName(startup)!, include);
        if (!DeploymentPathSafety.Contains(root, source) || !SourceMetadata.OptionalFile(source))
            throw new IOException("Independent static source is missing or outside the selected source.");
        var relative = Path.GetRelativePath(root, source).Replace('\\', '/');
        if (relative.Length > 240) throw new IOException("Independent static source path exceeds the receipt budget.");
        return new(relative, include);
    }

    private static bool IsStandardFastDigest(string? hash)
        => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);

    private static bool IsValidStandardFastReceipt(StandardFastReceipt? receipt)
    {
        if (receipt is null || receipt.AuditGeneration != StandardFastAuditGeneration ||
            !IsStandardFastDigest(receipt.InputsHash) ||
            !IsStandardFastDigest(receipt.CacheHash) || !IsStandardFastDigest(receipt.HostedHash) ||
            !IsValidStandardFastBackendReceipt(receipt) || !IsValidStandardFastFrontendReceipt(receipt) ||
            !IsValidStandardFastIsolatedReceipt(receipt)) return false;
        if (receipt.Schema == 1) return receipt.StaticScopeHash is null && receipt.StaticFiles is null;
        if (receipt.Schema != 2 || !IsStandardFastDigest(receipt.StaticScopeHash) ||
            receipt.StaticFiles is not { Length: > 0 and <= StandardFastMaxStaticFiles } files) return false;
        if (files.Any(x => x is null || string.IsNullOrWhiteSpace(x.SourceRelative) ||
            x.SourceRelative.Length > 240 || !IsStandardFastStaticTargetName(x.TargetRelative) ||
            !IsStandardFastDigest(x.Hash))) return false;
        if (files.Select(x => x.TargetRelative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length ||
            files.Select(x => x.SourceRelative).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length) return false;
        // The metadata must bind the mapping and bytes to the input proof.
        return receipt.InputsHash == StandardFastDigest(new { Scope = receipt.StaticScopeHash, Files = files });
    }

    private StandardFastReceipt? CreateStandardFastReceipt(DeploymentProfile profile, StandardFastInputs inputs,
        StandardFastHosted hosted, CancellationToken ct, bool frontendOnly = false, bool isolatedHost = false)
    {
        if ((isolatedHost && (frontendOnly || !inputs.EffectiveConfigValid || inputs.Backend is null)) ||
            (frontendOnly && inputs.Frontend is not { Ready: true }) ||
            !MatchesStandardFastFrontendHosted(inputs.Frontend, hosted))
        {
            _runner.Report("[FAST][FRONTEND] Receipt not established: generated output and hosted mapping differ.");
            return null;
        }
        var receipt = new StandardFastReceipt(inputs.StaticFiles is null ? 1 : 2,
            inputs.InputsHash, inputs.CacheHash, hosted.Hash, inputs.StaticScopeHash, inputs.StaticFiles,
            AuditGeneration: StandardFastAuditGeneration);
        if (inputs.Frontend is not null)
        {
            receipt = receipt with { Frontend = inputs.Frontend, FrontendOnlyReceipt = frontendOnly };
            receipt = receipt with { FrontendDigest = StandardFastFrontendDigest(receipt) };
        }
        // Isolated compiler artifacts have already been verified against
        // native Publish and the full hosted payload. Their deletion does
        // not invalidate that hosted success, but never certifies ordinary
        // bin/obj. This receipt authorizes only an unchanged-source no-op.
        if (isolatedHost) return receipt with { IsolatedHostDigest = StandardFastIsolatedDigest(receipt) };

        // Add native project provenance only if actual managed hosted DLLs
        // corroborate the verified native compiler outputs. Legacy receipts
        // and profiles with no proven conventional layout still work.
        if (frontendOnly || inputs.Backend is not { Complete: true } backend) return receipt;
        try
        {
            RequireStandardFastBackendPayload(profile, backend, profile.HostingRoot, ct);
            receipt = receipt with { Backend = backend };
            return receipt with { BackendDigest = StandardFastBackendDigest(receipt) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _runner.Report("[FAST][BACKEND] Project compiler receipt not established: " + SecretRedactor.Redact(ex.Message));
            // An actual native/host mismatch cannot authorize a whole
            // operation no-op. Retain at most the independently verified UI.
            return inputs.Frontend is { Ready: true }
                ? CreateStandardFastReceipt(profile, inputs, hosted, ct, frontendOnly: true)
                : null;
        }
    }

    private static bool SameStandardFastInputs(StandardFastInputs? current, StandardFastInputs previous)
        => current is not null && current.InputsHash == previous.InputsHash && current.CacheHash == previous.CacheHash &&
           current.NativeEmpty == previous.NativeEmpty && current.NativeValid == previous.NativeValid &&
           current.StaticScopeHash == previous.StaticScopeHash && current.Frontend == previous.Frontend &&
           current.EffectiveConfigValid == previous.EffectiveConfigValid;

    private static string StandardFastIsolatedDigest(StandardFastReceipt receipt)
        => StandardFastDigest(new
        {
            Kind = "verified-isolated-host-v1", receipt.AuditGeneration, receipt.InputsHash, receipt.CacheHash,
            receipt.HostedHash, receipt.StaticScopeHash, receipt.StaticFiles, receipt.Frontend
        });

    private static bool IsValidStandardFastIsolatedReceipt(StandardFastReceipt receipt)
        => receipt.IsolatedHostDigest is null ||
            (!receipt.FrontendOnlyReceipt && receipt.Backend is null && receipt.BackendDigest is null &&
             IsStandardFastDigest(receipt.IsolatedHostDigest) &&
             receipt.IsolatedHostDigest == StandardFastIsolatedDigest(receipt));

    private static bool MatchesStandardFastInputIdentity(StandardFastReceipt prior, StandardFastInputs current)
        => prior.Schema == (current.StaticFiles is null ? 1 : 2) &&
            prior.InputsHash == current.InputsHash && prior.StaticScopeHash == current.StaticScopeHash &&
            MatchesStandardFastFrontendReceipt(prior.Frontend, current.Frontend);

    private static bool MatchesStandardFastReceiptInputs(StandardFastReceipt prior, StandardFastInputs current)
        => !prior.FrontendOnlyReceipt && prior.IsolatedHostDigest is null &&
            MatchesStandardFastInputIdentity(prior, current);

    private static bool CanUseStandardFastIsolatedNoOp(StandardFastReceipt? prior, StandardFastInputs? current)
        => prior is { IsolatedHostDigest: not null } &&
            current is { EffectiveConfigValid: true, Backend: not null } &&
            prior.CacheHash == current.CacheHash && MatchesStandardFastInputIdentity(prior, current);

    private static bool IsStandardFastStaticOnly(StandardFastReceipt? prior, StandardFastInputs? current)
    {
        if (prior is not { Schema: 2, FrontendOnlyReceipt: false, IsolatedHostDigest: null, StaticFiles: { } oldFiles } ||
            current is not { NativeValid: true, StaticFiles: { } newFiles } ||
            prior.StaticScopeHash != current.StaticScopeHash || prior.CacheHash != current.CacheHash ||
            prior.InputsHash == current.InputsHash || oldFiles.Length != newFiles.Length ||
            !MatchesStandardFastFrontendBuild(prior.Frontend, current.Frontend)) return false;
        // Old paths are never used as filesystem authority. They must match
        // fresh declarations exactly; add/remove/rename cannot take this path.
        for (var i = 0; i < oldFiles.Length; i++)
            if (oldFiles[i].SourceRelative != newFiles[i].SourceRelative ||
                oldFiles[i].TargetRelative != newFiles[i].TargetRelative) return false;
        return oldFiles.Where((file, i) => file.Hash != newFiles[i].Hash).Any();
    }

    private static bool MatchesStandardFastStaticHosted(StandardFastStaticFile[]? expected, StandardFastHosted hosted)
        => expected is null ? hosted.StaticHash is null :
            hosted.StaticInvariantHash is not null &&
            hosted.StaticHash == StandardFastPayloadDigest(expected.Select(x => new StandardFastEntry(x.TargetRelative, x.Hash))).Hash;

    private static StandardFastStaticFile[]? CaptureStandardFastStaticSources(DeploymentProfile profile, string root,
        string startup, string[] sourceFiles, StandardFastStaticMapping[] mappings, CancellationToken ct)
    {
        if (mappings.Length == 0) return null;
        var declared = mappings.Select(x => x.SourceRelative).ToHashSet(StringComparer.Ordinal);
        var actual = sourceFiles.Select(x => Path.GetRelativePath(root, x).Replace('\\', '/')).ToHashSet(StringComparer.Ordinal);
        var independentRoot = DeploymentPathSafety.RelativeFile(Path.GetDirectoryName(startup)!, StandardFastStaticDirectory);
        foreach (var file in sourceFiles)
        {
            if (DeploymentPathSafety.Contains(independentRoot, file) &&
                !declared.Contains(Path.GetRelativePath(root, file).Replace('\\', '/')))
                throw new IOException("Unmapped file in the independent static directory.");
            if (Path.GetExtension(file).Equals(".resx", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Resource file indirection is outside the static independence proof.");
        }
        var result = new List<StandardFastStaticFile>();
        long total = 0;
        foreach (var mapping in mappings)
        {
            ct.ThrowIfCancellationRequested();
            if (!actual.Contains(mapping.SourceRelative))
                throw new IOException("Independent static mapping is not in the verified source inventory.");
            var file = DeploymentPathSafety.RelativeFile(root, mapping.SourceRelative);
            var destination = DeploymentPathSafety.RelativeFile(profile.HostingRoot, mapping.TargetRelative);
            if (StandardFastExcludedTarget(profile, profile.HostingRoot, destination))
                throw new IOException("Independent static mapping overlaps a preserved/protected destination.");
            RequireMinimalParents(profile, destination);
            var info = new FileInfo(file);
            var length = info.Length;
            var stamp = info.LastWriteTimeUtc.Ticks;
            if (length > StandardFastMaxStaticFileBytes || length > StandardFastMaxStaticBytes - total)
                throw new IOException("Independent static source exceeds the bounded byte budget.");
            total += length;
            var hash = WorkspaceSynchronizer.Hash(file, ct);
            info.Refresh();
            if (!info.Exists || info.Length != length || info.LastWriteTimeUtc.Ticks != stamp)
                throw new IOException("Independent static source changed while hashing.");
            result.Add(new(mapping.SourceRelative, mapping.TargetRelative, hash));
        }
        return result.ToArray();
    }

    private static void RequireStandardFastStaticManifestIndependent(IEnumerable<string> files, CancellationToken ct,
        string folder = StandardFastStaticDirectory)
    {
        // Defense in depth: no direct path if actual SDK manifest metadata
        // references the opted-in folder, including JSON-escaped strings.
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (!Path.GetFileName(file).Contains("staticwebassets", StringComparison.OrdinalIgnoreCase)) continue;
            var ext = Path.GetExtension(file);
            if (!new[] { ".json", ".props", ".targets", ".xml" }.Contains(ext, StringComparer.OrdinalIgnoreCase)) continue;
            var content = SourceMetadata.ReadText(file, 32 * 1024 * 1024);
            if (content.Contains(folder, StringComparison.OrdinalIgnoreCase))
                throw new IOException("SDK Static Web Assets metadata refers to the independent static directory.");
            if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var document = System.Text.Json.JsonDocument.Parse(content,
                    new System.Text.Json.JsonDocumentOptions { MaxDepth = 128 });
                bool ReferencesFolder(System.Text.Json.JsonElement element)
                    => element.ValueKind switch
                    {
                        System.Text.Json.JsonValueKind.String => element.GetString()?.Contains(folder, StringComparison.OrdinalIgnoreCase) == true,
                        System.Text.Json.JsonValueKind.Object => element.EnumerateObject().Any(x =>
                            x.Name.Contains(folder, StringComparison.OrdinalIgnoreCase) || ReferencesFolder(x.Value)),
                        System.Text.Json.JsonValueKind.Array => element.EnumerateArray().Any(ReferencesFolder),
                        _ => false
                    };
                if (ReferencesFolder(document.RootElement))
                    throw new IOException("SDK Static Web Assets manifest contains the independent static mapping.");
            }
        }
    }

    private async Task<(StandardTransferResult Result, StandardFastReceipt? Candidate)> TransferStandardFastStaticAsync(
        DeploymentProfile profile, StandardDotNetOptions options, StandardFastReceipt prior, StandardFastInputs before,
        StandardFastHosted hosted, CancellationToken ct)
    {
        var copied = 0;
        long bytes = 0;
        var target = profile.HostingRoot;
        try
        {
            if (!IsStandardFastStaticOnly(prior, before) ||
                !MatchesStandardFastStaticHosted(prior.StaticFiles, hosted) ||
                !MatchesStandardFastFrontendHosted(prior.Frontend, hosted) || hosted.Hash != prior.HostedHash)
                throw new IOException("Independent static transfer lacks matching previous ownership.");
            var current = before.StaticFiles!;
            var old = prior.StaticFiles!;
            var changed = current.Select((file, i) => (File: file, Old: old[i]))
                .Where(x => x.File.Hash != x.Old.Hash).ToArray();
            _runner.Report($"[FAST][PLAN] STATIC_ONLY: Build=0; Publish=0; npm=0; tsc=0; Vite=0; Planned copies={changed.Length}.");
            OperationPerformanceBaseline.Current?.MarkPhase("Copy proven independent static changes");

            foreach (var pair in changed.OrderBy(x => x.File.TargetRelative.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? 1 : 0))
            {
                ct.ThrowIfCancellationRequested();
                RequireStandardCopyTargetClear(target);
                var input = DeploymentPathSafety.RelativeFile(profile.SourceFolder, pair.File.SourceRelative);
                var destination = DeploymentPathSafety.RelativeFile(target, pair.File.TargetRelative);
                RequireMinimalParents(profile, destination);
                if (StandardFastExcludedTarget(profile, target, destination) ||
                    !SourceMetadata.OptionalFile(destination) || WorkspaceSynchronizer.Hash(destination, ct) != pair.Old.Hash)
                    throw new IOException("Previously owned static destination changed before copy: " + pair.File.TargetRelative);

                var temp = DeploymentPathSafety.Normalize(destination + ".gwd-copy-" + Guid.NewGuid().ToString("N") + ".tmp");
                var ownedTemp = false;
                try
                {
                    long length;
                    using (var from = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var to = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        ownedTemp = true;
                        length = from.Length;
                        if (length > StandardFastMaxStaticFileBytes || length > StandardFastMaxStaticBytes - bytes)
                            throw new IOException("Independent static file exceeds the copy budget.");
                        await from.CopyToAsync(to, ct);
                        if (to.Length != length) throw new IOException("Independent static copy length mismatch.");
                        to.Flush(flushToDisk: true);
                    }
                    if (WorkspaceSynchronizer.Hash(temp, ct) != pair.File.Hash)
                        throw new IOException("Independent static source bytes changed after the plan.");
                    File.SetLastWriteTimeUtc(temp, File.GetLastWriteTimeUtc(input));
                    ct.ThrowIfCancellationRequested();
                    RequireStandardCopyTargetClear(target);
                    RequireMinimalParents(profile, destination);
                    if (StandardFastExcludedTarget(profile, target, destination) ||
                        !SourceMetadata.OptionalFile(destination) || WorkspaceSynchronizer.Hash(destination, ct) != pair.Old.Hash)
                        throw new IOException("Static destination no longer matches its proven old bytes.");
                    File.Move(temp, destination, overwrite: true);
                    ownedTemp = false;
                    copied++;
                    bytes += length;
                }
                finally
                {
                    if (ownedTemp && SourceMetadata.OptionalFile(temp)) File.Delete(temp);
                }
            }

            // Do not seed a receipt merely because the copy calls passed.
            await RequireExclusivePhysicalTargetAsync(profile, ct, compareLocalVolumes: true);
            var finalInputs = TryCaptureStandardFastInputs(profile, options, ct);
            var finalHosted = TryCaptureStandardFastHosted(profile, ct, before.StaticFiles, before.Frontend);
            if (!SameStandardFastInputs(finalInputs, before) || finalHosted is null ||
                finalHosted.StaticInvariantHash != hosted.StaticInvariantHash ||
                finalHosted.Count != hosted.Count || !MatchesStandardFastStaticHosted(before.StaticFiles, finalHosted) ||
                !MatchesStandardFastFrontendHosted(before.Frontend, finalHosted))
                throw new IOException("Static transfer completed but final source/cache/host evidence does not match.");
            ct.ThrowIfCancellationRequested();
            var receipt = CreateStandardFastReceipt(profile, finalInputs!, finalHosted, ct);
            if (receipt is null || receipt.FrontendOnlyReceipt)
                throw new IOException("Static transfer cannot establish new complete success evidence.");
            _runner.Report($"[FAST][STATIC_ONLY] SUCCESS: copied={copied}, bytes={bytes}, Publish NOT_RUN, Runtime NOT_VERIFIED.");
            return (new StandardTransferResult("NOT_RUN", "SUCCESS", target, copied, 0, bytes,
                UnchangedFiles: finalHosted.Count - copied), receipt);
        }
        catch (Exception ex)
        {
            var status = copied > 0 ? "PARTIAL" : ex is OperationCanceledException ? "CANCELLED" : "FAILED";
            var error = SecretRedactor.Redact(ex.Message);
            _runner.Report($"[FAST][STATIC_ONLY] {status}: {copied} file(s) copied; {error}. No automatic Publish, rollback or IIS restart.");
            return (new StandardTransferResult("NOT_RUN", status, target, copied, 0, bytes, error), null);
        }
    }
}
