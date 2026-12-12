using System.Security.Cryptography;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed class PublishRecoveryRequiredException(string message, Exception? inner = null) : IOException(message, inner);

public sealed partial class DeploymentService
{
    private const string PublishReceiptName = ".gwd-publish-owner.json";
    private sealed record PublishFile(string Path, string? Sha256);
    private sealed record PublishReceipt(int Schema, string Project, string Destination, PublishFile[] Entries);

    private async Task<StandardDotNetResult> PublishOwnedFolderAsync(DeploymentProfile selected, string destination,
        StandardDotNetOptions options, CancellationToken ct)
    {
        var trace = new BuildPerformanceTrace("Publish Only", options.DependencyMode);
        LastPerformanceSnapshot = trace;
        try { return await PublishOwnedFolderCoreAsync(selected, destination, options, ct, trace); }
        finally
        {
            trace.Complete();
            foreach (var stage in trace.Stages)
                ReportPublishTiming($"[PUBLISH PERF] {stage.Name}: {stage.Elapsed.TotalMilliseconds:F0} ms ({stage.Status}).");
            ReportPublishTiming($"[PUBLISH PERF] Total wall time: {trace.TotalElapsed.TotalMilliseconds:F0} ms.");
            ReportPublishTiming("[PUBLISH PERF] MSBuild target/child timings are overlapping evidence, not summed into total.");

            // Terminal diagnostics are best effort after the operation has decided its outcome.
            // Preserve a committed result or the original recovery exception if its log sink closes.
            void ReportPublishTiming(string message)
            {
                try { _runner.Report(message); }
                catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task<StandardDotNetResult> PublishOwnedFolderCoreAsync(DeploymentProfile selected, string destination,
        StandardDotNetOptions options, CancellationToken ct, BuildPerformanceTrace trace)
    {
        ct.ThrowIfCancellationRequested();
        var output = DeploymentPathSafety.RequireExclusiveLocalTarget(destination);
        RequireSeparateStandardOutput(selected, output);
        // This is a local filesystem boundary, not an IIS inventory probe.
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (!string.IsNullOrWhiteSpace(systemRoot))
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(Path.Combine(systemRoot, "inetpub"), output);
        var name = Path.GetFileName(output);
        if (name.EndsWith(".gwd-stage", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".gwd-previous", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".gwd-publish.lock", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a destination outside the reserved Publish Only recovery names.");
        var staging = DeploymentPathSafety.RequireExclusiveLocalTarget(output + ".gwd-stage");
        var previous = DeploymentPathSafety.RequireExclusiveLocalTarget(output + ".gwd-previous");
        foreach (var path in new[] { output, staging, previous })
        {
            RequireSeparateStandardOutput(selected, path);
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(_appData.Root, path);
        }
        var lockPath = DeploymentPathSafety.Normalize(output + ".gwd-publish.lock");
        RequireSeparateStandardOutput(selected, lockPath);
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(_appData.Root, lockPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        using var outputLease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (ExistsPublishPath(staging) || ExistsPublishPath(previous))
            throw Recovery("An earlier Publish Only staging or previous directory exists. No paths were removed.");
        if (ExistsPublishPath(output) && !Directory.Exists(output))
            throw new IOException("The selected output is not a directory.");
        CheckoutLease AcquirePublishLease()
        {
            try { return AcquireDirectCheckoutLease(selected); }
            catch (CompileRecoveryRequiredException ex) { throw Recovery(ex.Message, ex); }
        }
        using var sourceLease = AcquirePublishLease();
        var interruptionMarker = DeploymentPathSafety.Normalize(sourceLease.Name + ".publish-recovery");
        var project = DeploymentPathSafety.Normalize(selected.ApiProjectPath);
        // Do not read the previous payload bytes twice before the swap.
        // Preflight checks structure only; ownership is proven by a full
        // digest immediately before moving the old output, not by preflight.
        var prior = trace.Measure("Prior output layout (no content hash)", () =>
            Directory.Exists(output) ? VerifyPublishOwner(output, output, project, ct, verifyContents: false) : null);

        var markerCreated = false;
        var stageCreated = false;
        var movedPrevious = false;
        var activated = false;
        try
        {
            using (var marker = new FileStream(interruptionMarker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                markerCreated = true;
                JsonSerializer.Serialize(marker, new { project, output, staging, previous, startedUtc = DateTimeOffset.UtcNow });
                marker.Flush(flushToDisk: true);
            }
            Directory.CreateDirectory(staging);
            stageCreated = true;
            var result = await RunStandardDotNetAsync(selected, staging, options, ct, checkoutLeaseHeld: true, operationTrace: trace, publishOnly: true);
            var expected = trace.Measure("Output verification", () =>
            {
                VerifyPublishPayload(staging, result.SourceRoot, project, options, ct);
                return new PublishReceipt(1, project, output, CapturePublishEntries(staging, false, ct));
            });
            using (var stream = new FileStream(Path.Combine(staging, PublishReceiptName), FileMode.CreateNew,
                       FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, expected);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();

            // From here cancellation cannot interrupt a two-rename finalization.
            trace.Measure("Finalization", () =>
            {
                if (prior is not null)
                {
                    var current = VerifyPublishOwner(output, output, project, ct);
                    if (!current.Entries.SequenceEqual(prior.Entries))
                        throw new IOException("The prior publish output changed during staging.");
                    Directory.Move(output, previous);
                    movedPrevious = true;
                }
                Directory.Move(staging, output);
                activated = true;
            });
            trace.Measure("Cleanup", () =>
            {
                if (movedPrevious)
                {
                    var held = VerifyPublishOwner(previous, output, project, CancellationToken.None);
                    if (!held.Entries.SequenceEqual(prior!.Entries))
                        throw Recovery("The new output is present, but the prior output changed. It was preserved.");
                    DeleteVerifiedPreviousPublish(previous, held);
                }
                File.Delete(interruptionMarker);
            });
            return result with { PublishPath = output };
        }
        catch (Exception ex)
        {
            if (ex is PublishRecoveryRequiredException && !activated && !movedPrevious)
                throw Recovery("SDK completion is uncertain. Staging and checkout recovery marker were preserved: " +
                    interruptionMarker, ex);
            if (activated) throw Recovery("The new output is present. Previous output or cleanup needs review.", ex);
            if (movedPrevious)
            {
                try { Directory.Move(previous, output); }
                catch (Exception restoreError)
                {
                    throw Recovery("Previous output could not be put back. Both candidates were preserved.",
                        new AggregateException(ex, restoreError));
                }
            }
            if (stageCreated)
            {
                try { trace.Measure("Failed staging cleanup", () => DeleteStandardPublishDirectory(staging)); }
                catch (Exception cleanupError)
                {
                    throw Recovery("Prior output was preserved, but staging cleanup needs review.",
                        new AggregateException(ex, cleanupError));
                }
            }
            if (markerCreated)
            {
                try { File.Delete(interruptionMarker); }
                catch (Exception markerError)
                {
                    throw Recovery("The checkout recovery marker could not be removed.",
                        new AggregateException(ex, markerError));
                }
            }
            throw;
        }

        PublishRecoveryRequiredException Recovery(string message, Exception? ex = null) =>
            new($"RECOVERY_REQUIRED: {message} Final: {output}; Staged: {staging}; Previous: {previous}", ex);
    }

    private static bool ExistsPublishPath(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static PublishReceipt VerifyPublishOwner(string directory, string output, string project, CancellationToken ct,
        bool verifyContents = true)
    {
        var path = DeploymentPathSafety.Normalize(Path.Combine(directory, PublishReceiptName));
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new IOException("The output folder has no valid GWD Publish Only ownership receipt. Choose a new folder.");
        PublishReceipt? receipt;
        using (var stream = File.OpenRead(path)) receipt = JsonSerializer.Deserialize<PublishReceipt>(stream);
        if (receipt is not { Schema: 1, Entries: not null } ||
            !string.Equals(receipt.Project, project, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(receipt.Destination, output, StringComparison.OrdinalIgnoreCase) ||
            receipt.Entries.Any(entry => entry is null || string.IsNullOrWhiteSpace(entry.Path) ||
                (entry.Sha256 is not null && entry.Sha256.Length != 64)))
            throw new IOException("The output folder has invalid ownership metadata. No replacement was authorized.");
        var observed = CapturePublishEntries(directory, true, ct, verifyContents);
        var matches = verifyContents
            ? receipt.Entries.SequenceEqual(observed)
            : receipt.Entries.Select(item => (item.Path, IsDirectory: item.Sha256 is null))
                .SequenceEqual(observed.Select(item => (item.Path, IsDirectory: item.Sha256 is null)));
        if (!matches)
            throw new IOException("The output folder contains unknown or changed content. No replacement was authorized.");
        return receipt;
    }

    private static void DeleteVerifiedPreviousPublish(string directory, PublishReceipt receipt)
    {
        // Never recursively delete an earlier valid generation. Unknown
        // entries, including ones created after the last inventory, remain.
        foreach (var item in receipt.Entries.Where(x => x.Sha256 is not null))
        {
            var path = DeploymentPathSafety.RelativeFile(directory, item.Path);
            using (var stream = File.OpenRead(path))
                if (Convert.ToHexString(SHA256.HashData(stream)) != item.Sha256)
                    throw new IOException("An old publish file changed during cleanup.");
            File.Delete(path);
        }
        foreach (var item in receipt.Entries.Where(x => x.Sha256 is null).OrderByDescending(x => x.Path.Length))
            Directory.Delete(DeploymentPathSafety.RelativeFile(directory, item.Path), recursive: false);
        var owner = DeploymentPathSafety.RelativeFile(directory, PublishReceiptName);
        if (Directory.EnumerateFileSystemEntries(directory).Any(path =>
                !string.Equals(path, owner, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Unrecognized prior-output content was left in place.");
        File.Delete(owner);
        Directory.Delete(directory, recursive: false);
    }

    private static PublishFile[] CapturePublishEntries(string root, bool hasReceipt, CancellationToken ct, bool captureHashes = true)
    {
        var pending = new Stack<string>();
        var entries = new List<PublishFile>();
        pending.Push(DeploymentPathSafety.Normalize(root));
        while (pending.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                ct.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Publish ownership cannot include a reparse point.");
                var relative = Path.GetRelativePath(root, path);
                if (relative.Equals(PublishReceiptName, StringComparison.OrdinalIgnoreCase))
                {
                    if (hasReceipt && (attributes & FileAttributes.Directory) == 0) continue;
                    throw new IOException("The publish generated a reserved ownership receipt path.");
                }
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push(path);
                    entries.Add(new(relative, null));
                }
                else if (!captureHashes) entries.Add(new(relative, string.Empty)); // Known file kind, no content evidence.
                else
                {
                    using var file = File.OpenRead(path);
                    entries.Add(new(relative, Convert.ToHexString(SHA256.HashData(file))));
                }
            }
        }
        return entries.OrderBy(item => item.Path, StringComparer.Ordinal).ToArray();
    }
}
