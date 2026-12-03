using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// This identity intentionally contains requested properties, not guessed
// evaluated properties. The key is NEVER permission to skip MSBuild.
internal sealed record StandardPublishScope(string SourceRoot, string ProjectPath, string Configuration,
    string? Framework, string? Runtime, bool? SelfContained, string DependencyMode,
    string? RestoreRepository, string DotNetExecutable);

public sealed record StandardPublishArtifactReference(string ScopeId, string GenerationId, string ReceiptSha256,
    string PayloadPath, int FileCount, long TotalBytes, string ProofKind);

internal sealed record StandardPublishEntry(string RelativePath, bool Directory, long Length,
    long LastWriteUtcTicks, long CreationUtcTicks, string? Sha256);

internal sealed record StandardPublishReceipt(int SchemaVersion, string ScopeId, string GenerationId,
    StandardPublishScope Scope, DateTimeOffset CompletedUtc, string ProofKind, StandardPublishEntry[] Entries);

internal sealed record StandardPublishLatest(int SchemaVersion, string ScopeId, string GenerationId, string ReceiptSha256);

// One current publish output for GWD's standard pipeline. Both the producer
// and future transfer/retry reader hold the store-wide and per-scope leases.
// A new publish explicitly supersedes the prior output; no output archive.
internal sealed class StandardPublishGeneration : IDisposable
{
    private readonly FileStream _lease, _currentLease;
    private readonly string _scopeFolder;
    private readonly StandardPublishScope _scope;
    private readonly string _scopeId, _generationId;
    private bool _completionStarted;
    internal string Folder { get; }
    internal string Payload { get; }

    internal StandardPublishGeneration(FileStream currentLease, FileStream lease, string scopeFolder, string scopeId, string generationId,
        string folder, StandardPublishScope scope)
    {
        _currentLease = currentLease; _lease = lease; _scopeFolder = scopeFolder; _scopeId = scopeId; _generationId = generationId;
        Folder = folder; Payload = DeploymentPathSafety.RelativeFile(folder, "payload"); _scope = scope;
    }

    internal StandardPublishArtifactReference Complete(bool fullSha256, CancellationToken ct)
    {
        if (_completionStarted || _lease.SafeFileHandle.IsClosed || _currentLease.SafeFileHandle.IsClosed)
            throw new IOException("This publish generation cannot be completed again.");
        _completionStarted = true;
        ct.ThrowIfCancellationRequested();
        var pending = DeploymentPathSafety.RelativeFile(Folder, StandardPublishStore.PendingName);
        if (SourceMetadata.ReadText(pending, 128) != _generationId)
            throw new IOException("Publish generation ownership marker changed.");
        var proofKind = fullSha256 ? StandardPublishStore.StrongProof : StandardPublishStore.MetadataProof;
        var entries = StandardPublishStore.Capture(Payload, fullSha256, ct);
        if (!entries.Any(e => !e.Directory && !e.RelativePath.Contains('/')))
            throw new IOException("Publish returned success but produced no root files.");
        var receipt = new StandardPublishReceipt(1, _scopeId, _generationId, _scope,
            DateTimeOffset.UtcNow, proofKind, entries);
        var receiptPath = DeploymentPathSafety.RelativeFile(Folder, StandardPublishStore.ReceiptName);
        // This digest covers the private receipt, not all payload bytes unless
        // the independent content-proof policy was explicitly enabled.
        var receiptSha = RecoveryPointContract.WriteComplete(receiptPath, receipt);
        var reference = StandardPublishStore.Reference(receipt, receiptSha, Payload);
        ct.ThrowIfCancellationRequested();
        File.Move(pending, DeploymentPathSafety.RelativeFile(Folder, StandardPublishStore.CompletedName), overwrite: false);

        // Publish the current pointer only after the new generation is sealed.
        // Earlier outputs were retired at operation entry, by owner policy.
        var latest = new StandardPublishLatest(1, _scopeId, _generationId, receiptSha);
        var latestCandidate = DeploymentPathSafety.RelativeFile(_scopeFolder, "latest-" + _generationId + ".json");
        RecoveryPointContract.WriteComplete(latestCandidate, latest);
        File.Move(latestCandidate, DeploymentPathSafety.RelativeFile(_scopeFolder, "latest.json"), overwrite: true);
        return reference;
    }

    // Only the failed/current owned attempt, under both producer leases.
    internal void DiscardFailed()
    {
        if (_currentLease.SafeFileHandle.IsClosed || _lease.SafeFileHandle.IsClosed)
            throw new IOException("Publish cleanup requires both producer leases.");
        StandardPublishStore.DiscardOwnedGeneration(_scopeFolder, _scopeId, _generationId, CancellationToken.None);
    }

    public void Dispose()
    {
        try { _lease.Dispose(); }
        finally { _currentLease.Dispose(); }
    }
}

// Holds the receipt and scope lease during the caller's use of the artifact.
// Metadata-only inventory can detect set/size/time drift, not equal-metadata
// byte changes. A caller requiring byte proof must request it explicitly.
internal sealed class StandardPublishArtifactLease : IDisposable
{
    private readonly FileStream _scopeLease, _currentLease;
    private readonly string _scopeFolder;
    private readonly RecoveryReceiptLease<StandardPublishReceipt> _receiptLease;
    internal StandardPublishReceipt Receipt => _receiptLease.Value;
    internal StandardPublishArtifactReference Reference { get; }

    internal StandardPublishArtifactLease(FileStream currentLease, FileStream scopeLease, string scopeFolder,
        RecoveryReceiptLease<StandardPublishReceipt> receiptLease, StandardPublishArtifactReference reference)
    { _currentLease = currentLease; _scopeLease = scopeLease; _scopeFolder = scopeFolder; _receiptLease = receiptLease; Reference = reference; }

    // AUD-40 may invoke this only after confirmed file transfer, or an explicit
    // operator discard. A failed transfer keeps the current artifact for retry.
    internal void DiscardCurrent()
    {
        if (_currentLease.SafeFileHandle.IsClosed || _scopeLease.SafeFileHandle.IsClosed)
            throw new IOException("Current publish lease is not held.");
        _receiptLease.Dispose();
        StandardPublishStore.DiscardOwnedGeneration(_scopeFolder, Reference.ScopeId, Reference.GenerationId, CancellationToken.None);
    }

    public void Dispose()
    {
        try { _receiptLease.Dispose(); }
        finally { try { _scopeLease.Dispose(); } finally { _currentLease.Dispose(); } }
    }
}

internal static class StandardPublishStore
{
    internal const string PendingName = ".gwd-standard-publish-incomplete";
    internal const string CompletedName = ".gwd-standard-publish-completed";
    internal const string ReceiptName = "artifact.json";
    private const string DiscardName = ".gwd-standard-publish-discarding";
    private const string CurrentLockName = ".gwd-current.lock";
    internal const string MetadataProof = "METADATA_ONLY";
    internal const string StrongProof = "SHA256";
    private const int MaxEntries = 100_000;

    // Separate schema namespace; old AUD-20 folders remain untouched.
    private static string Root(string appRoot) => DeploymentPathSafety.RequireExclusiveLocalTarget(
        Path.Combine(appRoot, "StandardPublishOutputs", "Scoped", "v1"));

    internal static string ScopeId(StandardPublishScope scope)
    {
        var key = JsonSerializer.Serialize(new
        {
            Source = scope.SourceRoot.ToUpperInvariant(), Project = scope.ProjectPath.ToUpperInvariant(),
            scope.Configuration, scope.Framework, scope.Runtime, scope.SelfContained, scope.DependencyMode,
            Repository = scope.RestoreRepository?.ToUpperInvariant(), DotNet = scope.DotNetExecutable.ToUpperInvariant()
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    }

    private static void RequireDigest(string value)
    {
        if (value is null || value.Length != 64 || !value.All(Uri.IsHexDigit))
            throw new IOException("Invalid standard publish identity.");
    }

    private static string ScopeFolder(string store, string scopeId)
    {
        RequireDigest(scopeId);
        return DeploymentPathSafety.RelativeFile(store, scopeId.ToUpperInvariant());
    }

    private static string GenerationFolder(string scopeFolder, string generationId)
    {
        if (!Guid.TryParseExact(generationId, "N", out var id) || id == Guid.Empty || generationId != id.ToString("N"))
            throw new IOException("Invalid standard publish generation.");
        return DeploymentPathSafety.RelativeFile(scopeFolder, "generations/" + generationId);
    }

    private static void RejectConfiguredOverlap(string store, DeploymentProfile profile)
    {
        // All configured path roles are reserved lexically. No IIS or SQL
        // discovery, target availability test or permission grant is made.
        // The local hosting identity receives a separate local-volume check.
        // Transfer must still verify the actual live IIS destination later.
        var paths = new[] { profile.HostingRoot, profile.ReadyPublishFolder, profile.DeploymentRoot,
            profile.PersistentDataRoot, profile.BackupRoot, profile.ApplicationBackupRoot, profile.RecoveryBackupRoot,
            profile.DatabaseBackupRoot, profile.WorkspaceRoot, profile.DeploymentRepositoryFolder, profile.InstallerCacheFolder,
            profile.DatabaseFilePath, profile.DatabaseCreationDirectory, profile.DataProtectionKeyRingPath };
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) continue;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (DeploymentPathSafety.Contains(full.TrimEnd('\\', '/'), store) ||
                DeploymentPathSafety.Contains(store, full))
                throw new IOException("Standard publish storage overlaps a configured hosting, data, backup or working path: " + full);
        }
    }

    internal static StandardPublishGeneration Begin(string appRoot, DeploymentProfile profile,
        StandardPublishScope scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var store = Root(appRoot);
        // First adapter: local fixed-volume source and store, no reparse or
        // mapped aliases. Compile Only retains its previous source rules.
        var source = DeploymentPathSafety.RequireExclusiveLocalTarget(scope.SourceRoot);
        DeploymentPathSafety.RequireSeparate(source, store);
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(source, store);
        RejectConfiguredOverlap(store, profile);
        // Inspect only the configured local hosting path identity, if present.
        // No connection, IIS inventory or server state query. A local alias
        // or reparse path that cannot be compared safely must not receive output.
        if (profile.TargetMode == "Local Server" && Path.IsPathFullyQualified(profile.HostingRoot ?? "") &&
            Path.GetPathRoot(profile.HostingRoot) is { Length: 3 } hostDrive && hostDrive[1] == ':')
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(store, profile.HostingRoot);
        var scopeId = ScopeId(scope);
        var scopeFolder = ScopeFolder(store, scopeId);
        Directory.CreateDirectory(store);
        var currentLease = OpenCurrentLease(store);
        FileStream? lease = null;
        string? ownedGeneration = null;
        try
        {
            // Owner explicitly rejects retention across projects/configurations.
            // Retire only proved GWD generation directories, before a new build.
            RetirePreviousOutputs(store, ct);
            Directory.CreateDirectory(scopeFolder);
            var leasePath = DeploymentPathSafety.RelativeFile(scopeFolder, ".gwd-scope.lock");
            lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            ct.ThrowIfCancellationRequested();
            var generationId = Guid.NewGuid().ToString("N");
            var folder = GenerationFolder(scopeFolder, generationId);
            try
            {
                _ = File.GetAttributes(folder);
                throw new IOException("Standard publish generation already exists.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            Directory.CreateDirectory(folder);
            DeploymentPathSafety.Normalize(folder);
            if (Directory.EnumerateFileSystemEntries(folder).Any())
                throw new IOException("Standard publish generation is not empty.");
            using (var marker = new FileStream(DeploymentPathSafety.RelativeFile(folder, PendingName),
                FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                marker.Write(Encoding.UTF8.GetBytes(generationId));
                marker.Flush(flushToDisk: true);
            }
            ownedGeneration = generationId;
            var generation = new StandardPublishGeneration(currentLease, lease, scopeFolder, scopeId, generationId, folder, scope);
            Directory.CreateDirectory(generation.Payload);
            return generation;
        }
        catch
        {
            try
            {
                if (ownedGeneration is not null)
                    DiscardOwnedGeneration(scopeFolder, scopeId, ownedGeneration, CancellationToken.None);
            }
            catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Standard publish allocation cleanup; next publish remains blocked until owned cleanup succeeds"); } catch { } }
            finally { try { lease?.Dispose(); } finally { currentLease.Dispose(); } }
            throw;
        }
    }

    internal static StandardPublishArtifactReference Reference(StandardPublishReceipt receipt, string sha, string payload)
        => new(receipt.ScopeId, receipt.GenerationId, sha, payload,
            receipt.Entries.Count(e => !e.Directory), receipt.Entries.Where(e => !e.Directory).Sum(e => e.Length), receipt.ProofKind);

    internal static StandardPublishEntry[] Capture(string payload, bool fullSha256, CancellationToken ct)
    {
        var root = DeploymentPathSafety.Normalize(payload);
        if (!Directory.Exists(root)) throw new IOException("Publish payload is missing.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<StandardPublishEntry>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            DeploymentPathSafety.Normalize(folder);
            foreach (var entry in Directory.EnumerateFileSystemEntries(folder))
            {
                ct.ThrowIfCancellationRequested();
                if (entries.Count >= MaxEntries) throw new IOException("Publish inventory exceeds the supported entry limit.");
                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                if (!seen.Add(relative)) throw new IOException("Ambiguous publish inventory path: " + relative);
                var safe = DeploymentPathSafety.RelativeFile(root, relative);
                var attributes = File.GetAttributes(safe);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Publish payload contains a reparse point: " + relative);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    entries.Add(new(relative, true, 0, 0, 0, null));
                    pending.Push(safe);
                    continue;
                }
                var before = new FileInfo(safe);
                if (!before.Exists || (before.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Publish output became unsafe: " + relative);
                var length = before.Length;
                var written = before.LastWriteTimeUtc.Ticks;
                var created = before.CreationTimeUtc.Ticks;
                var hash = fullSha256 ? WorkspaceSynchronizer.Hash(safe, ct) : null;
                before.Refresh();
                if (!before.Exists || (before.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                    before.Length != length || before.LastWriteTimeUtc.Ticks != written || before.CreationTimeUtc.Ticks != created)
                    throw new IOException("Publish output changed during inventory: " + relative);
                entries.Add(new(relative, false, length, written, created, hash));
            }
        }
        return entries.OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // Future transfer must supply the specific successful generation or resolve
    // the latest reference under the scope lease, not reuse an arbitrary folder.
    internal static StandardPublishArtifactLease Open(string appRoot, StandardPublishArtifactReference reference,
        bool requireByteProof, CancellationToken ct)
    {
        var store = Root(appRoot);
        var currentLease = OpenCurrentLease(store);
        FileStream? lease = null;
        try
        {
            var scopeFolder = ScopeFolder(store, reference.ScopeId);
            var expectedPayload = DeploymentPathSafety.RelativeFile(GenerationFolder(scopeFolder, reference.GenerationId), "payload");
            if (!string.Equals(expectedPayload, DeploymentPathSafety.Normalize(reference.PayloadPath), StringComparison.OrdinalIgnoreCase))
                throw new IOException("Standard publish reference path differs from its owned generation.");
            lease = OpenScopeLease(scopeFolder);
            RequireCurrentPointer(scopeFolder, reference.ScopeId, reference.GenerationId, reference.ReceiptSha256);
            return OpenUnderLease(scopeFolder, reference.ScopeId, reference.GenerationId,
                reference.ReceiptSha256, requireByteProof, currentLease, lease, ct);
        }
        catch { try { lease?.Dispose(); } finally { currentLease.Dispose(); } throw; }
    }

    internal static StandardPublishArtifactLease OpenLatest(string appRoot, string scopeId,
        bool requireByteProof, CancellationToken ct)
    {
        var store = Root(appRoot);
        var currentLease = OpenCurrentLease(store);
        FileStream? lease = null;
        try
        {
            var scopeFolder = ScopeFolder(store, scopeId);
            lease = OpenScopeLease(scopeFolder);
            using var latest = RecoveryReceiptLease<StandardPublishLatest>.Open(
                DeploymentPathSafety.RelativeFile(scopeFolder, "latest.json"));
            if (latest.Value.SchemaVersion != 1 || latest.Value.ScopeId != scopeId)
                throw new IOException("Standard publish latest receipt differs from the requested scope.");
            return OpenUnderLease(scopeFolder, scopeId, latest.Value.GenerationId, latest.Value.ReceiptSha256,
                requireByteProof, currentLease, lease, ct);
        }
        catch { try { lease?.Dispose(); } finally { currentLease.Dispose(); } throw; }
    }

    private static void RequireCurrentPointer(string scopeFolder, string scopeId, string generationId, string sha)
    {
        using var latest = RecoveryReceiptLease<StandardPublishLatest>.Open(
            DeploymentPathSafety.RelativeFile(scopeFolder, "latest.json"));
        if (latest.Value.SchemaVersion != 1 || latest.Value.ScopeId != scopeId ||
            latest.Value.GenerationId != generationId ||
            !string.Equals(latest.Value.ReceiptSha256, sha, StringComparison.OrdinalIgnoreCase))
            throw new IOException("This publish is not the current output; publish again if needed.");
    }

    private static FileStream OpenScopeLease(string scopeFolder) => new(
        DeploymentPathSafety.RelativeFile(scopeFolder, ".gwd-scope.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static StandardPublishArtifactLease OpenUnderLease(string scopeFolder, string scopeId, string generationId,
        string sha, bool requireByteProof, FileStream currentLease, FileStream lease, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireDigest(sha);
        var folder = GenerationFolder(scopeFolder, generationId);
        var payload = DeploymentPathSafety.RelativeFile(folder, "payload");
        if (SourceMetadata.OptionalFile(DeploymentPathSafety.RelativeFile(folder, DiscardName)) ||
            SourceMetadata.OptionalFile(DeploymentPathSafety.RelativeFile(folder, PendingName)) ||
            SourceMetadata.ReadText(DeploymentPathSafety.RelativeFile(folder, CompletedName), 128) != generationId)
            throw new IOException("Publish generation is not complete.");
        var receiptLease = RecoveryReceiptLease<StandardPublishReceipt>.Open(
            DeploymentPathSafety.RelativeFile(folder, ReceiptName), sha);
        try
        {
            var receipt = receiptLease.Value;
            if (receipt.SchemaVersion != 1 || receipt.ScopeId != scopeId || receipt.GenerationId != generationId ||
                receipt.Scope is null || ScopeId(receipt.Scope) != scopeId ||
                receipt.Entries is null || receipt.Entries.Length is < 1 or > MaxEntries ||
                receipt.ProofKind is not (MetadataProof or StrongProof))
                throw new IOException("Standard publish artifact identity or inventory is invalid.");
            var strong = receipt.ProofKind == StrongProof;
            if (requireByteProof && !strong)
                throw new IOException("This artifact has metadata-only evidence; byte-identical reuse is not established.");
            var observed = Capture(payload, strong, ct);
            if (!observed.Any(e => !e.Directory && !e.RelativePath.Contains('/')) ||
                !observed.SequenceEqual(receipt.Entries))
                throw new IOException("Standard publish payload differs from the completed inventory.");
            return new StandardPublishArtifactLease(currentLease, lease, scopeFolder, receiptLease, Reference(receipt, receiptLease.Sha256, payload));
        }
        catch { receiptLease.Dispose(); throw; }
    }
    private static FileStream OpenCurrentLease(string store) => new(
        DeploymentPathSafety.RelativeFile(store, CurrentLockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    // All standard publish producers/readers participate in the current lease.
    // Scan only this reserved store schema, never an arbitrary user directory.
    private static void RetirePreviousOutputs(string store, CancellationToken ct)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(store).ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            if (name == CurrentLockName) continue;
            if (name.Length != 64 || !name.All(Uri.IsHexDigit) || name != name.ToUpperInvariant())
                throw new IOException("Unrecognized entry in standard publish store; no deletion authorized: " + name);
            var scopeFolder = ScopeFolder(store, name);
            if (!OwnedDirectoryExists(scopeFolder))
                throw new IOException("Invalid standard publish scope directory.");
            using var lease = new FileStream(DeploymentPathSafety.RelativeFile(scopeFolder, ".gwd-scope.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var generations = DeploymentPathSafety.RelativeFile(scopeFolder, "generations");
            if (OwnedDirectoryExists(generations))
            {
                foreach (var folder in Directory.EnumerateFileSystemEntries(generations).ToArray())
                {
                    ct.ThrowIfCancellationRequested();
                    DiscardOwnedGeneration(scopeFolder, name, Path.GetFileName(folder), ct);
                }
            }
            // A failed prior pointer publication may leave only a small receipt.
            // Retire validated index files after the payloads are gone.
            foreach (var index in Directory.EnumerateFiles(scopeFolder, "latest*.json").ToArray())
            {
                var safe = DeploymentPathSafety.RelativeFile(scopeFolder, Path.GetFileName(index));
                using (var receipt = RecoveryReceiptLease<StandardPublishLatest>.Open(safe))
                {
                    var value = receipt.Value;
                    if (value.SchemaVersion != 1 || value.ScopeId != name)
                        throw new IOException("Unrecognized standard publish index; manual review required.");
                    RequireDigest(value.ReceiptSha256);
                    _ = GenerationFolder(scopeFolder, value.GenerationId);
                    if (Path.GetFileName(safe) != "latest.json" &&
                        Path.GetFileName(safe) != "latest-" + value.GenerationId + ".json")
                        throw new IOException("Unexpected publish index name.");
                }
                File.Delete(safe);
            }
        }
    }

    private static bool OwnedDirectoryExists(string path)
    {
        path = DeploymentPathSafety.Normalize(path);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Expected an owned, non-reparse publish directory: " + path);
        return true;
    }

    private static bool IsOwnedGenerationReceiptTemp(string name) =>
        name.StartsWith(ReceiptName + ".", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal) &&
        Guid.TryParseExact(name[(ReceiptName.Length + 1)..^4], "N", out _);

    // Only a proved generation in the reserved store can be discarded. The
    // discard marker is written before deletion so a locked/interrupted
    // cleanup can be resumed safely; never follow reparse points or delete
    // unknown siblings. Do not retain historical payloads as a fallback.
    internal static void DiscardOwnedGeneration(string scopeFolder, string scopeId, string generationId, CancellationToken ct)
    {
        RequireDigest(scopeId);
        if (!Path.GetFileName(scopeFolder).Equals(scopeId, StringComparison.Ordinal))
            throw new IOException("Publish scope identity mismatch.");
        var folder = GenerationFolder(scopeFolder, generationId);
        if (!OwnedDirectoryExists(folder))
            throw new IOException("Publish generation is not an owned directory: " + folder);
        DeploymentPathSafety.RequirePlainTree(folder);
        var pending = DeploymentPathSafety.RelativeFile(folder, PendingName);
        var completed = DeploymentPathSafety.RelativeFile(folder, CompletedName);
        var discarding = DeploymentPathSafety.RelativeFile(folder, DiscardName);
        var receiptPath = DeploymentPathSafety.RelativeFile(folder, ReceiptName);
        var payload = DeploymentPathSafety.RelativeFile(folder, "payload");
        bool Marker(string path)
        {
            if (!SourceMetadata.OptionalFile(path)) return false;
            if (SourceMetadata.ReadText(path, 128) != generationId)
                throw new IOException("Publish output ownership marker differs: " + path);
            return true;
        }
        var isPending = Marker(pending);
        var isCompleted = Marker(completed);
        var isDiscarding = Marker(discarding);
        var children = Directory.EnumerateFileSystemEntries(folder).ToArray();
        if (!isPending && !isCompleted && !isDiscarding)
        {
            if (children.Length == 0) { Directory.Delete(folder); return; }
            throw new IOException("Publish output ownership cannot be established; no deletion authorized: " + folder);
        }
        if (isPending && isCompleted && !isDiscarding)
            throw new IOException("Conflicting generation markers; manual review required.");
        foreach (var child in children)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(child);
            var directory = (File.GetAttributes(child) & FileAttributes.Directory) != 0;
            if (name == "payload" ? !directory :
                directory || (name != PendingName && name != CompletedName && name != DiscardName &&
                    name != ReceiptName && !IsOwnedGenerationReceiptTemp(name)))
                throw new IOException("Unknown publish generation entry; deletion blocked: " + child);
        }
        if (isCompleted && !isDiscarding)
        {
            using var receiptLease = RecoveryReceiptLease<StandardPublishReceipt>.Open(receiptPath);
            var receipt = receiptLease.Value;
            if (receipt.SchemaVersion != 1 || receipt.ScopeId != scopeId || receipt.GenerationId != generationId ||
                receipt.Scope is null || ScopeId(receipt.Scope) != scopeId || receipt.Entries is null)
                throw new IOException("Completed publish receipt ownership cannot be established.");
            // Do not hash every old output merely to discard it. Detect
            // unexpected files/metadata; altered or unowned material is not
            // silently removed. A matching generation is expendable by policy.
            var observed = Capture(payload, fullSha256: false, ct);
            if (!observed.SequenceEqual(receipt.Entries.Select(e => e with { Sha256 = null })))
                throw new IOException("Previous publish output was modified outside GWD; review it before discarding.");
        }
        if (!isDiscarding)
        {
            using var marker = new FileStream(discarding, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            marker.Write(Encoding.UTF8.GetBytes(generationId));
            marker.Flush(flushToDisk: true);
        }
        // Open/OpenLatest refuse a discard marker even if an old pointer
        // survives a crash. Remove a matching index before touching payload.
        var latestPath = DeploymentPathSafety.RelativeFile(scopeFolder, "latest.json");
        if (SourceMetadata.OptionalFile(latestPath))
        {
            bool matches;
            using (var latest = RecoveryReceiptLease<StandardPublishLatest>.Open(latestPath))
            {
                if (latest.Value.SchemaVersion != 1 || latest.Value.ScopeId != scopeId)
                    throw new IOException("Current output index ownership mismatch.");
                matches = latest.Value.GenerationId == generationId;
            }
            if (matches) File.Delete(latestPath);
        }
        ct.ThrowIfCancellationRequested();
        // This is the only recursive removal: the proved owned generation's
        // payload, inside StandardPublishOutputs/Scoped/v1. Never source,
        // bin/obj, NuGet, hosted content, DB or configured backup directories.
        if (OwnedDirectoryExists(payload))
        {
            DeploymentPathSafety.RequirePlainTree(payload);
            Directory.Delete(payload, recursive: true);
        }
        if (OwnedDirectoryExists(payload))
            throw new IOException("Publish payload removal was incomplete; discard marker retained.");
        foreach (var child in children.Where(p => Path.GetFileName(p) != "payload" && Path.GetFileName(p) != DiscardName))
        {
            ct.ThrowIfCancellationRequested();
            var safe = DeploymentPathSafety.RelativeFile(folder, Path.GetFileName(child));
            if (SourceMetadata.OptionalFile(safe)) File.Delete(safe);
        }
        if (Directory.EnumerateFileSystemEntries(folder).Any(p =>
                !Path.GetFileName(p).Equals(DiscardName, StringComparison.Ordinal)))
            throw new IOException("Publish cleanup remains incomplete; discard marker retained.");
        if (SourceMetadata.ReadText(discarding, 128) != generationId)
            throw new IOException("Discard marker ownership changed.");
        File.Delete(discarding);
        Directory.Delete(folder, recursive: false);
    }

}
