using System.Security.Cryptography;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

/// <summary>Mirrors explicit non-cache files and verifies actual bytes before build.</summary>
public static class WorkspaceSynchronizer
{
    public sealed record Result(int Added, int Updated, int Removed, int Unchanged, int Verified, int Mismatch)
    {
        internal IReadOnlyDictionary<string, string> VerifiedSourceFiles { get; init; } =
            new Dictionary<string, string>();
    }
    // Advisory snapshot only. Never persisted, and consumed at most once.
    internal sealed record FileStamp(long Length, long LastWriteTicks, long CreationTicks);
    internal sealed record SourceInventory(string Root, long CompletedAt, long CaptureMs,
        IReadOnlyDictionary<string, string> Hashes, IReadOnlyDictionary<string, FileStamp> Stamps);
    private sealed class StaleInventoryException(string message) : IOException(message) { }
    private const long MaxPrefetchAgeMs = 5 * 60 * 1000;

    private const string Manifest = ".gwd-workspace-manifest.json";
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
        { ".git", ".worktrees", "IIS-Publish", "bin", "obj", "node_modules", ".vs", "dist", "out",
            // Reserved generated-output directory names, not authored test projects.
            ".closeout", ".recovery", "TestResults" };

    public static bool IsExcludedDirectoryName(string name) => ExcludedDirectories.Contains(name);

    // Used by source discovery only: prune before descent rather than walking
    // old copied solutions, npm caches and test results. Sync/Verify remain
    // authoritative for all included source bytes and linked input rejection.
    internal static IEnumerable<string> EnumerateSourceManifests(string root, string searchPattern)
    {
        if (!Directory.Exists(root)) yield break;
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.TopDirectoryOnly))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 &&
                    !IsExcluded(Path.GetRelativePath(root, file))) yield return file;
            }
            foreach (var child in Directory.EnumerateDirectories(directory))
            {
                if (IsExcludedDirectoryName(Path.GetFileName(child))) continue;
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                pending.Enqueue(child);
            }
        }
    }

    public static bool IsExcluded(string relative) => relative.Replace('\\', '/').Split('/').SkipLast(1).Any(ExcludedDirectories.Contains)
        || relative.Replace('\\', '/') is Manifest or ".gwd-workspace-manifest.json.tmp" or ".gwd-workspace.lock" or ".gwd-workspace-owner.json";

    public static string Hash(string file) => Hash(file, CancellationToken.None);

    internal static string Hash(string file, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try { return Hash(file, ct, buffer, hash, out _); }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    // Sequential operation-scoped reader. Reuse only scratch resources, never
    // a file digest or metadata-based trust. A partial failed read invalidates
    // the reader; callers must abort rather than combine subsequent bytes.
    internal sealed class SequentialHashReader : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private byte[]? _buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        private bool _faulted;
        internal long FilesRead { get; private set; }
        internal long BytesRead { get; private set; }

        internal string Read(string file, CancellationToken ct)
        {
            var buffer = _buffer ?? throw new ObjectDisposedException(nameof(SequentialHashReader));
            if (_faulted) throw new IOException("Hash reader cannot be reused after a failed read.");
            try
            {
                using var stream = File.OpenRead(file);
                return ReadCore(stream, ct, buffer);
            }
            catch { _faulted = true; throw; }
        }

        // Hash an already-open, operation-leased file object without closing it.
        internal string Read(Stream stream, CancellationToken ct)
        {
            var buffer = _buffer ?? throw new ObjectDisposedException(nameof(SequentialHashReader));
            if (_faulted) throw new IOException("Hash reader cannot be reused after a failed read.");
            try
            {
                if (!stream.CanRead || !stream.CanSeek) throw new IOException("A readable, seekable file lease is required.");
                stream.Position = 0;
                return ReadCore(stream, ct, buffer);
            }
            catch { _faulted = true; throw; }
        }

        private string ReadCore(Stream stream, CancellationToken ct, byte[] buffer)
        {
            var value = Hash(stream, ct, buffer, _hash, out var bytes);
            FilesRead++;
            BytesRead = checked(BytesRead + bytes);
            return value;
        }

        // Only the replacement loop may retry a sharing/lock violation.
        // Discard any partial digest before handing that exception back to
        // the existing bounded retry policy. Other failures remain terminal.
        internal string ReadForReplacement(string file, CancellationToken ct)
        {
            try { return Read(file, ct); }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33)
            {
                _ = _hash.GetHashAndReset();
                _faulted = false;
                throw;
            }
        }

        public void Dispose()
        {
            var buffer = _buffer;
            if (buffer is null) return;
            _buffer = null;
            try { _hash.Dispose(); }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
    }

    // One scratch buffer and SHA256 state per scan, never a cached file digest.
    // GetHashAndReset isolates each completed file; failure aborts the scan.
    private static string Hash(string file, CancellationToken ct, byte[] buffer,
        IncrementalHash hash, out long bytesRead)
    {
        using var stream = File.OpenRead(file);
        return Hash(stream, ct, buffer, hash, out bytesRead);
    }

    private static string Hash(Stream stream, CancellationToken ct, byte[] buffer,
        IncrementalHash hash, out long bytesRead)
    {
        ct.ThrowIfCancellationRequested();
        bytesRead = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            hash.AppendData(buffer.AsSpan(0, read));
            bytesRead += read;
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static FileStamp ReadStamp(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new StaleInventoryException("Prefetch input disappeared or became unsafe: " + file);
        return new(info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks);
    }

    internal static Dictionary<string, string> Scan(string root, CancellationToken ct, Action<string> log, string phase)
        => Scan(root, ct, log, phase, null);

    private static Dictionary<string, string> Scan(string root, CancellationToken ct, Action<string> log, string phase, Action<string, int, int?>? reportProgress,
        Dictionary<string, FileStamp>? capture = null, SourceInventory? prefetched = null)
    {
        ct.ThrowIfCancellationRequested();
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new StaleInventoryException("Workspace inventory cannot use a linked source or workspace root.");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var progress = System.Diagnostics.Stopwatch.StartNew();
        long hashedBytes = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        log("[WORKSPACE] " + phase + " started. utc=" + DateTimeOffset.UtcNow.ToString("O"));
        reportProgress?.Invoke(phase, 0, null);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        void Visit(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, entry).Replace('\\', '/');
                var attributes = File.GetAttributes(entry);
                if (attributes.HasFlag(FileAttributes.Directory) && IsExcludedDirectoryName(Path.GetFileName(entry))) continue;
                if (IsExcluded(relative)) continue;
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Workspace sync refuses non-excluded links: " + relative);
                if (attributes.HasFlag(FileAttributes.Directory)) Visit(entry);
                else
                {
                    if (prefetched is not null)
                    {
                        if (!prefetched.Stamps.TryGetValue(relative, out var stamp) || stamp != ReadStamp(entry) ||
                            !prefetched.Hashes.TryGetValue(relative, out var digest))
                            throw new StaleInventoryException("Prefetched source names or metadata changed: " + relative);
                        files.Add(relative, digest);
                    }
                    else
                    {
                        var before = capture is null ? null : ReadStamp(entry);
                        files.Add(relative, Hash(entry, ct, buffer, hash, out var bytesRead));
                        hashedBytes += bytesRead;
                        if (before is not null)
                        {
                            if (before != ReadStamp(entry) || before.Length != bytesRead)
                                throw new StaleInventoryException("Source changed during prefetch: " + relative);
                            capture!.Add(relative, before);
                        }
                    }
                    if (progress.Elapsed >= TimeSpan.FromSeconds(2))
                    {
                        log($"[WORKSPACE] {phase}: {files.Count:N0} files {(prefetched is null ? "hashed" : "metadata checked")}; still running.");
                        reportProgress?.Invoke(phase, files.Count, null);
                        progress.Restart();
                    }
                }
            }
        }
        try { Visit(root); }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        ct.ThrowIfCancellationRequested();
        if (prefetched is not null && files.Count != prefetched.Hashes.Count)
            throw new StaleInventoryException("Prefetched source inventory count changed.");
        log($"[WORKSPACE] {phase} completed: {files.Count:N0} files. hashBytes={hashedBytes}; elapsedMs={elapsed.ElapsedMilliseconds}; utc={DateTimeOffset.UtcNow:O}");
        reportProgress?.Invoke(phase, files.Count, files.Count);
        return files;
    }

    // Read-only, advisory work: no workspace lease, manifest write or compiler.
    internal static SourceInventory CaptureSourceInventory(string source, CancellationToken ct)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var stamps = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
        var hashes = Scan(source, ct, _ => { }, "Read-only source prefetch", null, capture: stamps);
        return new(source, Environment.TickCount64, elapsed.ElapsedMilliseconds,
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(hashes),
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, FileStamp>(stamps));
    }

    private static Dictionary<string, string>? TryUseSourceInventory(string source, SourceInventory? inventory,
        Action<string> log, CancellationToken ct, Action<string, int, int?>? reportProgress)
    {
        if (inventory is null) return null;
        ct.ThrowIfCancellationRequested();
        var age = Environment.TickCount64 - inventory.CompletedAt;
        if (!string.Equals(source, inventory.Root, StringComparison.OrdinalIgnoreCase) ||
            age < 0 || age > MaxPrefetchAgeMs)
        {
            log("[WORKSPACE] Prefetch not adopted: source root changed or snapshot expired.");
            return null;
        }
        try
        {
            // Metadata is only an inexpensive rejection filter, NEVER proof of bytes.
            // Verify still independently hashes current incoming and destination files.
            var expected = Scan(source, ct, log, "Validate prefetched source metadata", reportProgress, prefetched: inventory);
            log($"[WORKSPACE] Prefetch adopted: {expected.Count:N0} files; captureMs={inventory.CaptureMs}; ageMs={age}; final incoming/workspace SHA256 remains mandatory.");
            return expected;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log("[WORKSPACE] Prefetch rejected: " + ex.Message + "; performing full incoming SHA256 scan.");
            return null;
        }
    }

    // مقایسهٔ والد/فرزند باید برای ریشهٔ درایو نیز درست باشد؛ به ریشه جداکنندهٔ اضافی نچسبانید.
    private static bool IsSameOrNested(string path, string parent) =>
        path.Equals(parent, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(parent)
            ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static Result Sync(string source, string workspace, Action<string> log, CancellationToken ct = default,
        Action<string, int, int?>? reportProgress = null) =>
        SyncWithSourceInventory(source, workspace, log, ct, reportProgress, null);

    internal static Result SyncWithSourceInventory(string source, string workspace, Action<string> log, CancellationToken ct,
        Action<string, int, int?>? reportProgress, SourceInventory? inventory)
    {
        // مسیر ریشهٔ درایو باید جداکنندهٔ پایانی خود را حفظ کند؛ C:\\ با C: یکسان نیست.
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (IsSameOrNested(source, workspace) || IsSameOrNested(workspace, source))
            throw new InvalidOperationException("Incoming source and workspace must be separate, non-nested directories.");
        var expected = TryUseSourceInventory(source, inventory, log, ct, reportProgress)
            ?? Scan(source, ct, log, "Incoming source scan", reportProgress);
        Directory.CreateDirectory(workspace);
        var actual = Scan(workspace, ct, log, "Existing workspace scan", reportProgress);
        int added = 0, updated = 0, removed = 0, unchanged = 0;
        long logicalCopyBytes = 0;
        var obsolete = actual.Keys.Where(k => !expected.ContainsKey(k)).ToArray();
        var total = checked(expected.Count + obsolete.Length);
        var processed = 0;
        var syncElapsed = System.Diagnostics.Stopwatch.StartNew();
        var syncProgress = System.Diagnostics.Stopwatch.StartNew();
        reportProgress?.Invoke("Workspace sync", 0, total);
        void ReportSyncItem()
        {
            processed++;
            if (processed == total || syncProgress.ElapsedMilliseconds >= 250)
            {
                reportProgress?.Invoke("Workspace sync", processed, total);
                syncProgress.Restart();
            }
        }
        foreach (var (relative, hash) in expected)
        {
            ct.ThrowIfCancellationRequested();
            if (actual.TryGetValue(relative, out var destinationHash) && hash == destinationHash)
            {
                unchanged++;
                // Keep one deterministic sample for existing diagnostic/fault-injection
                // consumers. Thousands of unchanged files need no individual disk/UI log.
                if (unchanged == 1) log($"[WORKSPACE] Unchanged: {relative}");
                ReportSyncItem(); continue;
            }
            var destination = Path.Combine(workspace, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(source, relative), destination, true);
            logicalCopyBytes = checked(logicalCopyBytes + new FileInfo(destination).Length);
            // Mark changed build inputs as newly written; an old/equal Incoming timestamp
            // must not let MSBuild reuse binaries compiled from the previous contents.
            File.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
            if (actual.ContainsKey(relative)) { updated++; log($"[WORKSPACE] Updated: {relative}"); }
            else { added++; log($"[WORKSPACE] Added: {relative}"); }
            ReportSyncItem();
        }
        foreach (var relative in obsolete)
        {
            ct.ThrowIfCancellationRequested();
            File.Delete(Path.Combine(workspace, relative));
            removed++; log($"[WORKSPACE] Removed: {relative}");
            ReportSyncItem();
        }
        log($"[WORKSPACE] Copy/remove completed: Added: {added}; Updated: {updated}; Removed: {removed}; Unchanged: {unchanged}; elapsedMs={syncElapsed.ElapsedMilliseconds}; logicalReadBytes={logicalCopyBytes}; logicalWriteBytes={logicalCopyBytes}");
        var verified = Verify(source, workspace, log, ct, expected, reportProgress);
        ct.ThrowIfCancellationRequested();
        var manifestPath = Path.Combine(workspace, Manifest);
        File.WriteAllText(manifestPath + ".tmp", JsonSerializer.Serialize(new
        {
            SchemaVersion = 2, SourceRoot = source, UpdatedAtUtc = DateTime.UtcNow, SourceFiles = expected,
            Verified = verified, HashAlgorithm = "SHA256"
        }, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(manifestPath + ".tmp", manifestPath, true);
        log($"[WORKSPACE] Added: {added}; Updated: {updated}; Removed: {removed}; Unchanged: {unchanged}; Verified: {verified}; Mismatch: 0");
        return new(added, updated, removed, unchanged, verified, 0) { VerifiedSourceFiles = expected };
    }

    public static int Verify(string source, string workspace, Action<string> log, CancellationToken ct = default,
        IReadOnlyDictionary<string, string>? expected = null, Action<string, int, int?>? reportProgress = null)
    {
        var sources = Scan(source, ct, log, "Verify incoming source", reportProgress);
        var destinations = Scan(workspace, ct, log, "Verify synchronized workspace", reportProgress);
        int verified = 0, mismatch = 0;
        var paths = sources.Keys.Union(destinations.Keys, StringComparer.OrdinalIgnoreCase)
            .Union(expected?.Keys ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
        var comparisonElapsed = System.Diagnostics.Stopwatch.StartNew();
        var comparisonProgress = System.Diagnostics.Stopwatch.StartNew();
        reportProgress?.Invoke("Workspace SHA256 comparison", 0, paths.Length);
        foreach (var relative in paths)
        {
            ct.ThrowIfCancellationRequested();
            sources.TryGetValue(relative, out var sourceHash);
            destinations.TryGetValue(relative, out var workspaceHash);
            var stable = expected is null || (expected.TryGetValue(relative, out var original) && original == sourceHash);
            if (sourceHash is null || workspaceHash is null || sourceHash != workspaceHash || !stable)
            {
                mismatch++;
                log($"[WORKSPACE] Mismatch: {relative}; source SHA256={sourceHash ?? "MISSING"}; workspace SHA256={workspaceHash ?? "MISSING"}; source snapshot stable={stable}");
            }
            else
            {
                verified++;
                if (verified == 1) log($"[WORKSPACE] Verified: {relative}; SHA256={sourceHash}");
            }
            if (verified + mismatch == paths.Length || comparisonProgress.ElapsedMilliseconds >= 250)
            {
                reportProgress?.Invoke("Workspace SHA256 comparison", verified + mismatch, paths.Length);
                comparisonProgress.Restart();
            }
        }
        log($"[WORKSPACE] Verification: Verified: {verified}; Mismatch: {mismatch}; elapsedMs={comparisonElapsed.ElapsedMilliseconds}");
        if (mismatch != 0) throw new InvalidOperationException($"Workspace SHA256 verification failed ({mismatch} mismatch). Build/Publish blocked.");
        return verified;
    }
}
