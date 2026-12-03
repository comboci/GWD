using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// Only receipts created at a successful operation boundary authorize deletion.
// No age-only directory discovery, no backup or displaced-release category.
public static class PostSuccessArtifactCleanup
{
    internal sealed record Entry(string RelativePath, bool Directory, long Length, long LastWriteTicks);
    private sealed class Job
    {
        public Job() { }
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Root { get; set; } = "";
        public string Folder { get; set; } = "";
        public string ActiveTarget { get; set; } = "";
        public string[] ProtectedPaths { get; set; } = [];
        public Entry[] Entries { get; set; } = [];
        public DateTime FinishedUtc { get; set; }
        public DateTime DueUtc { get; set; }
        public string Status { get; set; } = "Pending";
        public string Detail { get; set; } = "";
        public int FilesDeleted { get; set; }
        public int DirectoriesDeleted { get; set; }
        public long LogicalBytesDeleted { get; set; }
        public long ElapsedMs { get; set; }
    }

    private const string Marker = ".gwd-v345-cleanup-owner";
    private static string QueueRoot(string appRoot)
    {
        var root = Path.Combine(appRoot, "PostSuccessCleanup");
        DeploymentPathSafety.Normalize(root);
        Directory.CreateDirectory(root);
        return root;
    }

    private static FileStream? TryLease(string path)
    {
        DeploymentPathSafety.Normalize(path);
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    public static async Task<IDisposable> AcquireOperationLeaseAsync(string appRoot, CancellationToken ct)
    {
        var path = Path.Combine(QueueRoot(appRoot), "operation.lock");
        var wait = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var lease = TryLease(path);
            if (lease is not null) return lease;
            if (wait.Elapsed > TimeSpan.FromSeconds(30))
                throw new IOException("Another operation owns the cleanup/build lease, or the lease cannot be opened.");
            await Task.Delay(50, ct);
        }
    }

    internal static Entry Describe(string root, string path, bool directory)
    {
        DeploymentPathSafety.Normalize(path);
        var relative = Path.GetRelativePath(root, path);
        if (directory) return new(relative, true, 0, 0);
        var info = new FileInfo(path);
        return new(relative, false, info.Length, info.LastWriteTimeUtc.Ticks);
    }

    private static void Save(string receipt, Job job)
    {
        var temp = receipt + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, job, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush(true);
        }
        File.Move(temp, receipt, overwrite: true);
    }

    internal static void Enqueue(string appRoot, string approvedRoot, string folder, string kind,
        IEnumerable<Entry> entries, string[] protectedPaths, string activeTarget, int retentionDays)
    {
        if (kind == "LocalTest" && retentionDays is not (2 or 3 or 7)) throw new IOException("Invalid retention policy.");
        if (kind == "ConsumedStaging" && retentionDays != 0) throw new IOException("Invalid staging policy.");
        var now = DateTime.UtcNow;
        var job = new Job { Id = Guid.NewGuid().ToString("N"), Kind = kind, Root = approvedRoot,
            Folder = folder, Entries = entries.ToArray(), ProtectedPaths = protectedPaths,
            ActiveTarget = activeTarget, FinishedUtc = now, DueUtc = now.AddDays(retentionDays) };
        ValidateScope(appRoot, job);
        var queue = QueueRoot(appRoot);
        var receipt = Path.Combine(queue, job.Id + ".json");
        var marker = Path.Combine(job.Folder, Marker);
        using (var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(job.Id);
            file.Write(bytes);
            file.Flush(true);
        }
        Save(receipt, job);
    }

    private static void ValidateScope(string appRoot, Job job)
    {
        if (!Guid.TryParseExact(job.Id, "N", out _)) throw new IOException("Invalid cleanup identity.");
        var root = DeploymentPathSafety.RequireApplicationDirectory(job.Root);
        var folder = DeploymentPathSafety.RequireApplicationDirectory(job.Folder);
        if (!string.Equals(Path.GetDirectoryName(folder), root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Cleanup folder is not a direct child of its approved root.");
        if (job.Kind == "LocalTest")
        {
            if (!string.Equals(root, DeploymentPathSafety.Normalize(Path.Combine(appRoot, "LocalTestResults")), StringComparison.OrdinalIgnoreCase)
                || !Guid.TryParseExact(Path.GetFileName(folder), "N", out _)
                || job.Entries.Length != 1 || job.Entries[0].Directory || job.Entries[0].RelativePath != ".smart-deploy-state.json")
                throw new IOException("Unqualified local test report.");
        }
        else if (job.Kind == "ConsumedStaging")
        {
            if (!string.Equals(Path.GetFileName(root), "Staging", StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(Path.GetFileName(folder), @"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{32}\z") ||
                string.IsNullOrWhiteSpace(job.ActiveTarget) || job.Entries.Length == 0)
                throw new IOException("Unqualified consumed staging.");
            DeploymentPathSafety.RequireSeparate(folder, job.ActiveTarget);
        }
        else throw new IOException("Cleanup category is not authorized.");
        foreach (var path in job.ProtectedPaths) DeploymentPathSafety.RequireSeparate(folder, path);
        DeploymentPathSafety.RequireSeparate(folder, QueueRoot(appRoot));
        // No deletion of a file not explicitly recorded by its generating/copying operation.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in job.Entries)
        {
            if (entry.RelativePath == Marker || !seen.Add(entry.RelativePath) || entry.Length < 0)
                throw new IOException("Invalid or duplicate cleanup inventory entry.");
            var canonical = DeploymentPathSafety.RelativeFile(folder, entry.RelativePath);
            if (!string.Equals(Path.GetRelativePath(folder, canonical), entry.RelativePath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Cleanup inventory path is not canonical.");
        }
    }

    private static void CheckOwner(Job job)
    {
        var marker = DeploymentPathSafety.RelativeFile(job.Folder, Marker);
        if (!File.Exists(marker) || File.ReadAllText(marker) != job.Id)
            throw new IOException("Cleanup ownership marker missing or changed.");
    }

    private static void CheckRecovery(Job job)
    {
        if (job.Kind != "ConsumedStaging") return;
        var target = DeploymentPathSafety.Normalize(job.ActiveTarget);
        if (!File.Exists(Path.Combine(target, ".deployment-success")) ||
            File.Exists(Path.Combine(target, ".deployment-incomplete")) ||
            File.Exists(target + ".gwd.unresolved") ||
            File.Exists(Path.Combine(Path.GetPathRoot(target)!, ".gwd-content.unresolved")))
            throw new IOException("Current IIS success/recovery evidence is not clear; staging retained.");
    }

    private static async Task CheckIisUnusedAsync(Job job, CancellationToken ct)
    {
        if (job.Kind != "ConsumedStaging") return;
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        if (!File.Exists(exe)) throw new IOException("IIS inventory is unavailable; staging retained.");
        var info = new ProcessStartInfo(exe, "list vdir /xml")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info) ?? throw new IOException("Could not inspect IIS inventory.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { try { process.Kill(true); } catch { } throw; }
        var xml = await stdout;
        _ = await stderr;
        if (process.ExitCode != 0) throw new IOException("IIS inventory command failed.");
        var vdirs = IisInventoryParser.ParseVirtualDirectories(xml);
        if (vdirs.Count == 0) throw new IOException("IIS inventory is empty; staging retained.");
        foreach (var (_, path) in vdirs)
            DeploymentPathSafety.RequireSeparate(job.Folder, Environment.ExpandEnvironmentVariables(path));
    }

    private static void ValidateInventory(Job job, CancellationToken ct)
    {
        var entries = job.Entries.ToDictionary(x => x.RelativePath, StringComparer.OrdinalIgnoreCase);
        void Walk(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                DeploymentPathSafety.Normalize(path);
                var relative = Path.GetRelativePath(job.Folder, path);
                if (relative == Marker) continue;
                if (!entries.TryGetValue(relative, out var item)) throw new IOException("Unrecorded content; cleanup refused: " + relative);
                var isDirectory = Directory.Exists(path);
                if (item.Directory != isDirectory) throw new IOException("Cleanup entry type changed.");
                if (isDirectory) Walk(path);
                else
                {
                    var current = Describe(job.Folder, path, false);
                    if (current.Length != item.Length || current.LastWriteTicks != item.LastWriteTicks)
                        throw new IOException("Cleanup entry changed; retained: " + relative);
                }
            }
        }
        Walk(job.Folder);
    }

    public static async Task RunAsync(string appRoot, Action<string> report, CancellationToken ct)
    {
        var queue = QueueRoot(appRoot);
        using var worker = TryLease(Path.Combine(queue, "worker.lock"));
        if (worker is null) { report("[CLEANUP] Skipped: another cleanup worker owns the queue."); return; }
        var operation = Path.Combine(queue, "operation.lock");
        foreach (var receipt in Directory.EnumerateFiles(queue, "*.json", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            Job? job = null;
            var elapsed = Stopwatch.StartNew();
            try
            {
                using (var lease = TryLease(operation))
                {
                    if (lease is null) { report("[CLEANUP] Pending: build/deploy lease is active."); return; }
                    DeploymentPathSafety.Normalize(receipt);
                    job = JsonSerializer.Deserialize<Job>(File.ReadAllText(receipt));
                    if (job is null || Path.GetFileName(receipt) != job.Id + ".json") throw new IOException("Invalid cleanup receipt.");
                    if (job.Status is "Completed" or "Skipped" || job.DueUtc > DateTime.UtcNow) { job = null; continue; }
                    ValidateScope(appRoot, job);
                    if (!Directory.Exists(job.Folder))
                    {
                        job.Status = "Completed"; job.Detail = "Folder already absent; recorded deletion counters may be partial.";
                        Save(receipt, job); continue;
                    }
                    CheckOwner(job);
                    CheckRecovery(job);
                    await CheckIisUnusedAsync(job, ct);
                    ValidateInventory(job, ct);
                    job.Status = "Running"; job.Detail = ""; Save(receipt, job);
                }
                report("[CLEANUP] Running: " + job.Kind + " " + job.Folder);
                // No recursive Delete. Only inventory entries are visited, and the
                // build/deploy lease is yielded after every individual deletion.
                var ordered = job.Entries.Where(x => !x.Directory)
                    .Concat(job.Entries.Where(x => x.Directory).OrderByDescending(x => x.RelativePath.Length));
                var checkpoint = Stopwatch.StartNew();
                var changesSinceCheckpoint = 0;
                foreach (var entry in ordered)
                {
                    ct.ThrowIfCancellationRequested();
                    using (var lease = TryLease(operation))
                    {
                        if (lease is null) { job.Status = "Pending"; job.Detail = "Build/deploy lease active."; Save(receipt, job); return; }
                        CheckOwner(job); CheckRecovery(job);
                        var path = DeploymentPathSafety.RelativeFile(job.Folder, entry.RelativePath);
                        if (entry.Directory)
                        {
                            if (Directory.Exists(path)) { Directory.Delete(path, false); job.DirectoriesDeleted++; }
                        }
                        else if (File.Exists(path))
                        {
                            var current = Describe(job.Folder, path, false);
                            if (current.Length != entry.Length || current.LastWriteTicks != entry.LastWriteTicks)
                                throw new IOException("Cleanup entry changed since approval.");
                            File.Delete(path); job.FilesDeleted++; job.LogicalBytesDeleted += entry.Length;
                        }
                        if (++changesSinceCheckpoint >= 128 || checkpoint.Elapsed >= TimeSpan.FromSeconds(5))
                        {
                            Save(receipt, job);
                            checkpoint.Restart();
                            changesSinceCheckpoint = 0;
                        }
                    }
                    await Task.Delay(15, ct); // cooperative low I/O duty cycle
                }
                using (var lease = TryLease(operation))
                {
                    if (lease is null) { job.Status = "Pending"; job.Detail = "Build/deploy lease active."; Save(receipt, job); return; }
                    CheckOwner(job); CheckRecovery(job);
                    if (Directory.EnumerateFileSystemEntries(job.Folder).Any(x => Path.GetFileName(x) != Marker))
                        throw new IOException("Unrecorded remaining contents; directory retained.");
                    File.Delete(Path.Combine(job.Folder, Marker));
                    Directory.Delete(job.Folder, false);
                    job.DirectoriesDeleted++;
                    job.Status = "Completed"; job.Detail = "Only recorded disposable artifacts deleted.";
                }
            }
            catch (OperationCanceledException)
            {
                if (job is not null) { job.Status = "Pending"; job.Detail = "Interrupted; resume from durable receipt."; }
                throw;
            }
            catch (Exception ex)
            {
                if (job is not null) { job.Status = "Failed"; job.Detail = SecretRedactor.Redact(ex.Message); }
                report("[CLEANUP] Failed/retained: " + SecretRedactor.Redact(ex.Message));
            }
            finally
            {
                if (job is not null && job.Status is not "Skipped" && job.DueUtc <= DateTime.UtcNow)
                {
                    job.ElapsedMs += elapsed.ElapsedMilliseconds;
                    try { Save(receipt, job); }
                    catch (Exception ex) { report("[CLEANUP] Receipt write warning: " + SecretRedactor.Redact(ex.Message)); }
                    report($"[CLEANUP] {job.Status}: files={job.FilesDeleted}; folders={job.DirectoriesDeleted}; logicalBytes={job.LogicalBytesDeleted}; elapsedMs={job.ElapsedMs}; {job.Detail}");
                }
            }
        }
    }
}
