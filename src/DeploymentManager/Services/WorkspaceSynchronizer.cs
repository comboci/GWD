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
        || relative.Replace('\\', '/') is Manifest or ".gwd-workspace-manifest.json.tmp" or ".gwd-workspace.lock";

    public static string Hash(string file) => Hash(file, CancellationToken.None);

    private static string Hash(string file, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = File.OpenRead(file);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                hash.AppendData(buffer.AsSpan(0, read));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static Dictionary<string, string> Scan(string root, CancellationToken ct, Action<string> log, string phase, Action<string, int, int?>? reportProgress)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var progress = System.Diagnostics.Stopwatch.StartNew();
        log("[WORKSPACE] " + phase + " started.");
        reportProgress?.Invoke(phase, 0, null);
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
                    files.Add(relative, Hash(entry, ct));
                    if (progress.Elapsed >= TimeSpan.FromSeconds(2))
                    {
                        log($"[WORKSPACE] {phase}: {files.Count:N0} files hashed; still running.");
                        reportProgress?.Invoke(phase, files.Count, null);
                        progress.Restart();
                    }
                }
            }
        }
        Visit(root);
        log($"[WORKSPACE] {phase} completed: {files.Count:N0} files.");
        reportProgress?.Invoke(phase, files.Count, files.Count);
        return files;
    }

    // مقایسهٔ والد/فرزند باید برای ریشهٔ درایو نیز درست باشد؛ به ریشه جداکنندهٔ اضافی نچسبانید.
    private static bool IsSameOrNested(string path, string parent) =>
        path.Equals(parent, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(parent)
            ? parent : parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static Result Sync(string source, string workspace, Action<string> log, CancellationToken ct = default,
        Action<string, int, int?>? reportProgress = null)
    {
        // مسیر ریشهٔ درایو باید جداکنندهٔ پایانی خود را حفظ کند؛ C:\\ با C: یکسان نیست.
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        if (IsSameOrNested(source, workspace) || IsSameOrNested(workspace, source))
            throw new InvalidOperationException("Incoming source and workspace must be separate, non-nested directories.");
        var expected = Scan(source, ct, log, "Incoming source scan", reportProgress);
        Directory.CreateDirectory(workspace);
        var actual = Scan(workspace, ct, log, "Existing workspace scan", reportProgress);
        int added = 0, updated = 0, removed = 0, unchanged = 0;
        var obsolete = actual.Keys.Where(k => !expected.ContainsKey(k)).ToArray();
        var total = checked(expected.Count + obsolete.Length);
        var processed = 0;
        reportProgress?.Invoke("Workspace sync", 0, total);
        void ReportSyncItem()
        {
            processed++;
            reportProgress?.Invoke("Workspace sync", processed, total);
        }
        foreach (var (relative, hash) in expected)
        {
            ct.ThrowIfCancellationRequested();
            if (actual.TryGetValue(relative, out var destinationHash) && hash == destinationHash)
            {
                unchanged++; log($"[WORKSPACE] Unchanged: {relative}"); ReportSyncItem(); continue;
            }
            var destination = Path.Combine(workspace, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(source, relative), destination, true);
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
        var verified = Verify(source, workspace, log, ct, expected, reportProgress);
        ct.ThrowIfCancellationRequested();
        var manifestPath = Path.Combine(workspace, Manifest);
        File.WriteAllText(manifestPath + ".tmp", JsonSerializer.Serialize(new
        {
            SchemaVersion = 2, UpdatedAtUtc = DateTime.UtcNow, SourceFiles = expected,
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
            else { verified++; log($"[WORKSPACE] Verified: {relative}; SHA256={sourceHash}"); }
            reportProgress?.Invoke("Workspace SHA256 comparison", verified + mismatch, paths.Length);
        }
        log($"[WORKSPACE] Verification: Verified: {verified}; Mismatch: {mismatch}");
        if (mismatch != 0) throw new InvalidOperationException($"Workspace SHA256 verification failed ({mismatch} mismatch). Build/Publish blocked.");
        return verified;
    }
}
