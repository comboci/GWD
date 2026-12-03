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

// A producer and future transfer/retry reader use the same per-scope lease.
// Completed generations are never reopened for publishing or deleted by GWD.
// The lease coordinates GWD, not arbitrary external writers.
internal sealed class StandardPublishGeneration : IDisposable
{
    private readonly FileStream _lease;
    private readonly string _scopeFolder;
    private readonly StandardPublishScope _scope;
    private readonly string _scopeId, _generationId;
    private bool _completionStarted;
    internal string Folder { get; }
    internal string Payload { get; }

    internal StandardPublishGeneration(FileStream lease, string scopeFolder, string scopeId, string generationId,
        string folder, StandardPublishScope scope)
    {
        _lease = lease; _scopeFolder = scopeFolder; _scopeId = scopeId; _generationId = generationId;
        Folder = folder; Payload = DeploymentPathSafety.RelativeFile(folder, "payload"); _scope = scope;
    }

    internal StandardPublishArtifactReference Complete(bool fullSha256, CancellationToken ct)
    {
        if (_completionStarted || _lease.SafeFileHandle.IsClosed)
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

        // Update latest only after the new generation is sealed. Failure or
        // cancellation earlier cannot invalidate or overwrite the old payload.
        var latest = new StandardPublishLatest(1, _scopeId, _generationId, receiptSha);
        var latestCandidate = DeploymentPathSafety.RelativeFile(_scopeFolder, "latest-" + _generationId + ".json");
        RecoveryPointContract.WriteComplete(latestCandidate, latest);
        File.Move(latestCandidate, DeploymentPathSafety.RelativeFile(_scopeFolder, "latest.json"), overwrite: true);
        return reference;
    }

    public void Dispose() => _lease.Dispose();
}

// Holds the receipt and scope lease during the caller's use of the artifact.
// Metadata-only inventory can detect set/size/time drift, not equal-metadata
// byte changes. A caller requiring byte proof must request it explicitly.
internal sealed class StandardPublishArtifactLease : IDisposable
{
    private readonly FileStream _scopeLease;
    private readonly RecoveryReceiptLease<StandardPublishReceipt> _receiptLease;
    internal StandardPublishReceipt Receipt => _receiptLease.Value;
    internal StandardPublishArtifactReference Reference { get; }

    internal StandardPublishArtifactLease(FileStream scopeLease,
        RecoveryReceiptLease<StandardPublishReceipt> receiptLease, StandardPublishArtifactReference reference)
    { _scopeLease = scopeLease; _receiptLease = receiptLease; Reference = reference; }

    public void Dispose()
    {
        try { _receiptLease.Dispose(); }
        finally { _scopeLease.Dispose(); }
    }
}

internal static class StandardPublishStore
{
    internal const string PendingName = ".gwd-standard-publish-incomplete";
    internal const string CompletedName = ".gwd-standard-publish-completed";
    internal const string ReceiptName = "artifact.json";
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
        Directory.CreateDirectory(scopeFolder);
        var leasePath = DeploymentPathSafety.RelativeFile(scopeFolder, ".gwd-scope.lock");
        var lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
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
            var generation = new StandardPublishGeneration(lease, scopeFolder, scopeId, generationId, folder, scope);
            Directory.CreateDirectory(generation.Payload);
            return generation;
        }
        catch { lease.Dispose(); throw; }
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
        var scopeFolder = ScopeFolder(Root(appRoot), reference.ScopeId);
        var expectedPayload = DeploymentPathSafety.RelativeFile(GenerationFolder(scopeFolder, reference.GenerationId), "payload");
        if (!string.Equals(expectedPayload, DeploymentPathSafety.Normalize(reference.PayloadPath), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Standard publish reference path differs from its owned generation.");
        var lease = OpenScopeLease(scopeFolder);
        try
        {
            return OpenUnderLease(scopeFolder, reference.ScopeId, reference.GenerationId,
                reference.ReceiptSha256, requireByteProof, lease, ct);
        }
        catch { lease.Dispose(); throw; }
    }

    internal static StandardPublishArtifactLease OpenLatest(string appRoot, string scopeId,
        bool requireByteProof, CancellationToken ct)
    {
        var scopeFolder = ScopeFolder(Root(appRoot), scopeId);
        var lease = OpenScopeLease(scopeFolder);
        try
        {
            using var latest = RecoveryReceiptLease<StandardPublishLatest>.Open(
                DeploymentPathSafety.RelativeFile(scopeFolder, "latest.json"));
            if (latest.Value.SchemaVersion != 1 || latest.Value.ScopeId != scopeId)
                throw new IOException("Standard publish latest receipt differs from the requested scope.");
            return OpenUnderLease(scopeFolder, scopeId, latest.Value.GenerationId, latest.Value.ReceiptSha256,
                requireByteProof, lease, ct);
        }
        catch { lease.Dispose(); throw; }
    }

    private static FileStream OpenScopeLease(string scopeFolder) => new(
        DeploymentPathSafety.RelativeFile(scopeFolder, ".gwd-scope.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static StandardPublishArtifactLease OpenUnderLease(string scopeFolder, string scopeId, string generationId,
        string sha, bool requireByteProof, FileStream lease, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RequireDigest(sha);
        var folder = GenerationFolder(scopeFolder, generationId);
        var payload = DeploymentPathSafety.RelativeFile(folder, "payload");
        if (SourceMetadata.OptionalFile(DeploymentPathSafety.RelativeFile(folder, PendingName)) ||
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
            return new StandardPublishArtifactLease(lease, receiptLease, Reference(receipt, receiptLease.Sha256, payload));
        }
        catch { receiptLease.Dispose(); throw; }
    }
}
