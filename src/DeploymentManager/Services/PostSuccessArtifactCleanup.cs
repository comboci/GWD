using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// Only receipts created at a successful operation boundary authorize deletion.
// No age-only directory discovery. Application-backup retention uses its own
// external receipts; displaced releases never enter this disposable-artifact queue.
public static class PostSuccessArtifactCleanup
{
    internal sealed record Entry(string RelativePath, bool Directory, long Length, long LastWriteTicks, long CreatedTicks = 0);
    private sealed class Job
    {
        public Job() { }
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Root { get; set; } = "";
        public string Folder { get; set; } = "";
        public string ActiveTarget { get; set; } = "";
        public string[] RecoveryMarkers { get; set; } = [];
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
        public long? ObservedFreeBytesBefore { get; set; }
        public long? ObservedFreeBytesAfter { get; set; }
    }

    private const string Marker = ".gwd-v345-cleanup-owner";
    private sealed class CleanupDeferredException : IOException { }
    private sealed class CleanupRefusedException(string reason) : IOException(reason) { }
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
        // A live shared request handle lets the low-priority worker yield even
        // before the next build has acquired the exclusive operation lease.
        var requestPath = Path.Combine(QueueRoot(appRoot), "operation.request.lock");
        var wait = Stopwatch.StartNew();
        FileStream? request = null;
        try
        {
            // Cleanup's exclusive request probe can briefly race a new build.
            // Treat a sharing violation as a bounded retry, not a build failure.
            while (request is null)
            {
                ct.ThrowIfCancellationRequested();
                try { request = new FileStream(requestPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite); }
                catch (IOException) when (wait.Elapsed < TimeSpan.FromSeconds(30)) { await Task.Delay(50, ct); }
            }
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
        finally { request?.Dispose(); }
    }

    internal static IDisposable? TryAcquireCleanupLease(string appRoot)
    {
        if (CleanupShouldYield(appRoot)) return null;
        var lease = TryLease(Path.Combine(QueueRoot(appRoot), "operation.lock"));
        if (lease is not null && CleanupShouldYield(appRoot)) { lease.Dispose(); return null; }
        return lease;
    }

    internal static bool CleanupShouldYield(string appRoot)
    {
        using var probe = TryLease(Path.Combine(QueueRoot(appRoot), "operation.request.lock"));
        return probe is null;
    }

    internal static Entry Describe(string root, string path, bool directory)
    {
        DeploymentPathSafety.Normalize(path);
        var relative = Path.GetRelativePath(root, path);
        if (directory) return new(relative, true, 0, 0);
        var info = new FileInfo(path);
        return new(relative, false, info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks);
    }

    private static bool SameFile(Entry current, Entry expected) =>
        current.Length == expected.Length && current.LastWriteTicks == expected.LastWriteTicks &&
        (expected.CreatedTicks == 0 || current.CreatedTicks == expected.CreatedTicks);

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
        IEnumerable<Entry> entries, string[] protectedPaths, string activeTarget, int retentionDays,
        string[]? recoveryMarkers = null, string? existingOwner = null)
    {
        if (kind == "LocalTest" && retentionDays is not (2 or 3 or 7)) throw new IOException("Invalid retention policy.");
        if (kind == "ConsumedStaging" && retentionDays != 0) throw new IOException("Invalid temporary artifact policy.");
        var now = DateTime.UtcNow;
        var job = new Job { Id = existingOwner ?? Guid.NewGuid().ToString("N"), Kind = kind, Root = approvedRoot,
            Folder = folder, Entries = entries.ToArray(), ProtectedPaths = protectedPaths,
            ActiveTarget = activeTarget, RecoveryMarkers = recoveryMarkers ?? [],
            FinishedUtc = now, DueUtc = now.AddDays(retentionDays) };
        ValidateScope(appRoot, job);
        var queue = QueueRoot(appRoot);
        var receipt = Path.Combine(queue, job.Id + ".json");
        if (existingOwner is null) MarkOwned(job.Folder, job.Id);
        else CheckOwner(job);
        Save(receipt, job);
    }

    internal static void MarkOwned(string folder, string id)
    {
        var marker = DeploymentPathSafety.RelativeFile(folder, Marker);
        using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(System.Text.Encoding.UTF8.GetBytes(id));
        file.Flush(true);
    }

    private static void ValidateScope(string appRoot, Job job, bool inspectEntries = false)
    {
        if (!Guid.TryParseExact(job.Id, "N", out _)) throw new CleanupRefusedException("Invalid cleanup identity.");
        var root = DeploymentPathSafety.RequireApplicationDirectory(job.Root);
        var folder = DeploymentPathSafety.RequireApplicationDirectory(job.Folder);
        if (!string.Equals(Path.GetDirectoryName(folder), root, StringComparison.OrdinalIgnoreCase))
            throw new CleanupRefusedException("Cleanup folder is not a direct child of its approved root.");
        if (job.Kind == "LocalTest")
        {
            if (!string.Equals(root, DeploymentPathSafety.Normalize(Path.Combine(appRoot, "LocalTestResults")), StringComparison.OrdinalIgnoreCase)
                || !Guid.TryParseExact(Path.GetFileName(folder), "N", out _)
                || job.Entries.Length != 1 || job.Entries[0].Directory || job.Entries[0].RelativePath is not (".smart-deploy-state.json" or ".gwd-local-build.json"))
                throw new CleanupRefusedException("Unqualified local test report.");
        }
        else if (job.Kind is "SourceSnapshot" or "PackageWork")
        {
            var snapshot = job.Kind == "SourceSnapshot";
            var expected = snapshot ? Path.Combine(appRoot, "SourceSnapshots") : Path.Combine(appRoot, "PackageOperations", "TechnologyPackages");
            if (!string.Equals(root, DeploymentPathSafety.Normalize(expected), StringComparison.OrdinalIgnoreCase) ||
                !(snapshot ? Guid.TryParseExact(Path.GetFileName(folder), "N", out _) :
                    Regex.IsMatch(Path.GetFileName(folder), @"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{32}\z")) ||
                job.DueUtc != job.FinishedUtc || (job.ActiveTarget.Length != 0 && job.RecoveryMarkers.Length == 0))
                throw new CleanupRefusedException("Unqualified disposable build directory.");
        }
        else if (job.Kind == "ConsumedStaging")
        {
            if (!string.Equals(Path.GetFileName(root), "Staging", StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(Path.GetFileName(folder), @"\A(?:[0-9]{8}-[0-9]{6}-|browser-|classic-)[0-9a-f]{32}\z") ||
                string.IsNullOrWhiteSpace(job.ActiveTarget) || job.Entries.Length == 0 ||
                job.RecoveryMarkers.Length == 0)
                throw new CleanupRefusedException("Unqualified consumed staging.");
            DeploymentPathSafety.RequireSeparate(folder, job.ActiveTarget);
        }
        else throw new CleanupRefusedException("Cleanup category is not authorized.");
        foreach (var path in job.ProtectedPaths) DeploymentPathSafety.RequireSeparate(folder, path);
        DeploymentPathSafety.RequireSeparate(folder, QueueRoot(appRoot));
        if (!inspectEntries) return;
        // No deletion of a file not explicitly recorded by its generating/copying operation.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in job.Entries)
        {
            if (seen.Count % 64 == 0 && CleanupShouldYield(appRoot)) throw new CleanupDeferredException();
            if (entry.RelativePath.Equals(Marker, StringComparison.OrdinalIgnoreCase) || !seen.Add(entry.RelativePath) || entry.Length < 0)
                throw new CleanupRefusedException("Invalid or duplicate cleanup inventory entry.");
            var canonical = DeploymentPathSafety.RelativeFile(folder, entry.RelativePath);
            if (!string.Equals(Path.GetRelativePath(folder, canonical), entry.RelativePath, StringComparison.OrdinalIgnoreCase))
                throw new CleanupRefusedException("Cleanup inventory path is not canonical.");
        }
    }

    private static void CheckOwner(Job job)
    {
        var marker = DeploymentPathSafety.RelativeFile(job.Folder, Marker);
        if (!File.Exists(marker) || File.ReadAllText(marker) != job.Id)
            throw new CleanupRefusedException("Cleanup ownership marker missing or changed.");
    }

    private static void CheckRecovery(Job job)
    {
        if (string.IsNullOrWhiteSpace(job.ActiveTarget)) return;
        var target = DeploymentPathSafety.Normalize(job.ActiveTarget);
        var success = DeploymentPathSafety.RelativeFile(target, ".deployment-success");
        if ((File.GetAttributes(success) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new CleanupRefusedException("IIS success marker is not a regular file.");
        foreach (var marker in job.RecoveryMarkers.Concat(new[] { Path.Combine(target, ".deployment-incomplete"),
            target + ".gwd.unresolved", Path.Combine(Path.GetPathRoot(target)!, ".gwd-content.unresolved") }).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var path = DeploymentPathSafety.Normalize(marker);
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new CleanupRefusedException("Recovery marker parent unavailable.");
            try { _ = File.GetAttributes(path); throw new CleanupRefusedException("Recovery evidence present; staging retained: " + path); }
            catch (FileNotFoundException) { }
        }
    }

    internal static async Task<bool> WaitForInventoryAsync(string appRoot, Process process, CancellationToken ct)
    {
        var exit = process.WaitForExitAsync(ct);
        while (!exit.IsCompleted)
        {
            if (CleanupShouldYield(appRoot)) return false;
            await Task.WhenAny(exit, Task.Delay(100, ct));
        }
        await exit;
        return true;
    }

    private static async Task CheckIisUnusedAsync(string appRoot, Job job, CancellationToken ct)
    {
        if (job.Kind == "LocalTest") return;
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        if (!File.Exists(exe) && job.Kind is ("SourceSnapshot" or "PackageWork") && job.ActiveTarget.Length == 0) return;
        if (!File.Exists(exe)) throw new CleanupRefusedException("IIS inventory is unavailable; staging retained.");
        var info = new ProcessStartInfo(exe, "list vdir /xml")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info) ?? throw new CleanupRefusedException("Could not inspect IIS inventory.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try { if (!await WaitForInventoryAsync(appRoot, process, timeout.Token)) throw new CleanupDeferredException(); }
        catch { try { process.Kill(true); } catch { } throw; }
        var xml = await stdout;
        _ = await stderr;
        if (process.ExitCode != 0) throw new CleanupRefusedException("IIS inventory command failed.");
        var vdirs = IisInventoryParser.ParseVirtualDirectories(xml);
        if (vdirs.Count == 0 && job.ActiveTarget.Length > 0) throw new CleanupRefusedException("IIS inventory is empty; staging retained.");
        foreach (var (_, path) in vdirs)
        {
            var servedPath = Environment.ExpandEnvironmentVariables(path);
            DeploymentPathSafety.RequireSeparate(job.Folder, servedPath);
            // Distinct spellings are not proof of distinct on-disk folders.
            // If the fixed-volume identity cannot be verified, keep the files.
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(job.Folder, servedPath);
        }
    }

    private static void ValidateInventory(string appRoot, Job job, CancellationToken ct)
    {
        var entries = job.Entries.ToDictionary(x => x.RelativePath, StringComparer.OrdinalIgnoreCase);
        void Walk(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                DeploymentPathSafety.Normalize(path);
                if (CleanupShouldYield(appRoot)) throw new CleanupDeferredException();
                var relative = Path.GetRelativePath(job.Folder, path);
                if (relative == Marker) continue;
                if (!entries.TryGetValue(relative, out var item)) throw new CleanupRefusedException("Unrecorded content; cleanup refused: " + relative);
                var isDirectory = Directory.Exists(path);
                if (item.Directory != isDirectory) throw new CleanupRefusedException("Cleanup entry type changed.");
                if (isDirectory) Walk(path);
                else
                {
                    var current = Describe(job.Folder, path, false);
                    if (!SameFile(current, item))
                        throw new CleanupRefusedException("Cleanup entry changed; retained: " + relative);
                }
            }
        }
        Walk(job.Folder);
    }

    private static long? ObserveFreeBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public static string ReadStatus(string appRoot)
    {
        var queue = DeploymentPathSafety.Normalize(Path.Combine(appRoot, "PostSuccessCleanup"));
        if (!Directory.Exists(queue))
        {
            var backupStatus = ApplicationBackupRetention.ReadStatus(appRoot);
            return string.IsNullOrWhiteSpace(backupStatus) ? "No cleanup jobs recorded." : backupStatus;
        }
        var rows = new List<string>();
        foreach (var receipt in Directory.EnumerateFiles(queue, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(20))
        {
            try
            {
                DeploymentPathSafety.Normalize(receipt);
                var job = JsonSerializer.Deserialize<Job>(File.ReadAllText(receipt));
                if (job is null) continue;
                var freeDelta = job.ObservedFreeBytesAfter - job.ObservedFreeBytesBefore;
                rows.Add($"{job.Status} | {job.Kind} | due {job.DueUtc:yyyy-MM-dd HH:mm} UTC\r\n" +
                    $"{job.Folder}\r\nFiles={job.FilesDeleted}; folders={job.DirectoriesDeleted}; logical bytes={job.LogicalBytesDeleted}; " +
                    $"observed free-space delta={freeDelta?.ToString() ?? "unavailable"}; elapsed={job.ElapsedMs} ms\r\n{job.Detail}");
            }
            catch (Exception ex) { rows.Add("Receipt unavailable: " + SecretRedactor.Redact(ex.Message)); }
        }
        var applicationBackups = ApplicationBackupRetention.ReadStatus(appRoot);
        if (!string.IsNullOrWhiteSpace(applicationBackups)) rows.Add(applicationBackups);
        return rows.Count == 0 ? "No cleanup jobs recorded." : string.Join("\r\n\r\n", rows);
    }

    private static bool CleanupEnabled(string appRoot, Job? job = null)
    {
        var policy = AppDataService.ReadOperationSettings(appRoot).BuildCleanup;
        if (!policy.BackgroundCleanupAfterSuccess) return false;
        if (job?.Kind != "LocalTest") return true;
        if (!policy.AutomaticallyCleanOldTestArtifacts) return false;
        // Respect increased retention of queued artifacts; never shorten a durable due date.
        var currentDue = job.FinishedUtc.AddDays(policy.TestArtifactRetentionDays);
        if (currentDue > job.DueUtc) job.DueUtc = currentDue;
        return job.DueUtc <= DateTime.UtcNow;
    }

    public static async Task RunAsync(string appRoot, Action<string> report, CancellationToken ct)
    {
        if (!CleanupEnabled(appRoot)) { report("[CLEANUP] Disabled in Software Settings."); return; }
        var queue = QueueRoot(appRoot);
        using var worker = TryLease(Path.Combine(queue, "worker.lock"));
        if (worker is null) { report("[CLEANUP] Skipped: another cleanup worker owns the queue."); return; }
        await ApplicationPayloadProofStore.RunAsync(appRoot, report, ct);
        await ApplicationBackupRetention.RunAsync(appRoot, report, ct);
        foreach (var receipt in Directory.EnumerateFiles(queue, "*.json", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            Job? job = null;
            var elapsed = Stopwatch.StartNew();
            try
            {
                using (var lease = TryAcquireCleanupLease(appRoot))
                {
                    if (lease is null) { report("[CLEANUP] Pending: build/deploy lease is active."); return; }
                    DeploymentPathSafety.Normalize(receipt);
                    job = JsonSerializer.Deserialize<Job>(File.ReadAllText(receipt));
                    if (job is null || Path.GetFileName(receipt) != job.Id + ".json") throw new IOException("Invalid cleanup receipt.");
                    if (job.Status == "Completed" || job.DueUtc > DateTime.UtcNow || !CleanupEnabled(appRoot, job)) { job = null; continue; }
                    ValidateScope(appRoot, job, inspectEntries: true);
                    if (job.Kind == "ConsumedStaging" && ApplicationPayloadProofStore.HasPendingStage(appRoot, job.Folder))
                        throw new CleanupRefusedException("Publish ownership proof is pending; staging retained for background verification.");
                    if (!Directory.Exists(job.Folder))
                    {
                        job.Status = "Completed"; job.Detail = "Folder already absent; recorded deletion counters may be partial.";
                        Save(receipt, job); continue;
                    }
                    CheckOwner(job);
                    CheckRecovery(job);
                    job.ObservedFreeBytesBefore ??= ObserveFreeBytes(job.Folder);
                    await CheckIisUnusedAsync(appRoot, job, ct);
                    if (job.Kind is not ("SourceSnapshot" or "PackageWork")) ValidateInventory(appRoot, job, ct);
                    job.Status = "Running"; job.Detail = ""; Save(receipt, job);
                }
                report("[CLEANUP] Running: " + job.Kind + " " + job.Folder);
                // Only recorded entries are eligible. Once a lease is yielded,
                // the old IIS inventory cannot authorize any more deletion.
                // Keep a small batch to avoid one AppCmd launch per file; a
                // foreground operation is still checked before every entry.
                const int entriesPerLease = 16;
                var ordered = job.Entries.Where(x => !x.Directory)
                    .Concat(job.Entries.Where(x => x.Directory).OrderByDescending(x => x.RelativePath.Length));
                var checkpoint = Stopwatch.StartNew();
                var changesSinceCheckpoint = 0;
                foreach (var batch in ordered.Chunk(entriesPerLease))
                {
                    ct.ThrowIfCancellationRequested();
                    using (var lease = TryAcquireCleanupLease(appRoot))
                    {
                        if (lease is null) { job.Status = "Pending"; job.Detail = "Build/deploy lease active."; Save(receipt, job); return; }
                        if (!CleanupEnabled(appRoot, job)) throw new CleanupDeferredException();
                        CheckOwner(job); CheckRecovery(job);
                        await CheckIisUnusedAsync(appRoot, job, ct);
                        foreach (var entry in batch)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (!CleanupEnabled(appRoot, job) || CleanupShouldYield(appRoot)) throw new CleanupDeferredException();
                            CheckOwner(job); CheckRecovery(job);
                            var path = DeploymentPathSafety.RelativeFile(job.Folder, entry.RelativePath);
                            if (entry.Directory)
                            {
                                if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                                {
                                    ct.ThrowIfCancellationRequested();
                                    if (CleanupShouldYield(appRoot)) throw new CleanupDeferredException();
                                    Directory.Delete(path, false);
                                    job.DirectoriesDeleted++;
                                }
                            }
                            else if (File.Exists(path))
                            {
                                var current = Describe(job.Folder, path, false);
                                if (!SameFile(current, entry))
                                {
                                    if (job.Kind is "SourceSnapshot" or "PackageWork") continue;
                                    throw new CleanupRefusedException("Cleanup entry changed since approval.");
                                }
                                ct.ThrowIfCancellationRequested();
                                if (CleanupShouldYield(appRoot)) throw new CleanupDeferredException();
                                File.Delete(path); job.FilesDeleted++; job.LogicalBytesDeleted += entry.Length;
                            }
                            // A durable checkpoint in bounded batches avoids writing a
                            // large inventory after every file. After a process crash,
                            // counters may be a lower bound; missing entries are safely skipped.
                            if (++changesSinceCheckpoint >= 128 || checkpoint.Elapsed >= TimeSpan.FromSeconds(5))
                            {
                                Save(receipt, job);
                                checkpoint.Restart();
                                changesSinceCheckpoint = 0;
                            }
                        }
                    }
                    await Task.Delay(15, ct); // cooperative low I/O duty cycle
                }
                using (var lease = TryAcquireCleanupLease(appRoot))
                {
                    if (lease is null) { job.Status = "Pending"; job.Detail = "Build/deploy lease active."; Save(receipt, job); return; }
                    if (!CleanupEnabled(appRoot, job)) throw new CleanupDeferredException();
                    CheckOwner(job); CheckRecovery(job);
                    await CheckIisUnusedAsync(appRoot, job, ct);
                    if (CleanupShouldYield(appRoot)) throw new CleanupDeferredException();
                    if (Directory.EnumerateFileSystemEntries(job.Folder).Any(x => Path.GetFileName(x) != Marker))
                        throw new CleanupRefusedException("Unrecorded or changed contents retained.");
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
            catch (CleanupDeferredException)
            {
                if (job is not null) { job.Status = "Pending"; job.Detail = "New operation requested."; }
                return;
            }
            catch (CleanupRefusedException ex)
            {
                if (job is not null) { job.Status = "Skipped"; job.Detail = SecretRedactor.Redact(ex.Message); }
                report("[CLEANUP] Skipped/retained: " + SecretRedactor.Redact(ex.Message));
            }
            catch (Exception ex)
            {
                if (job is not null) { job.Status = "Failed"; job.Detail = SecretRedactor.Redact(ex.Message); }
                report("[CLEANUP] Failed/retained: " + SecretRedactor.Redact(ex.Message));
            }
            finally
            {
                if (job is not null && job.DueUtc <= DateTime.UtcNow)
                {
                    job.ElapsedMs += elapsed.ElapsedMilliseconds;
                    job.ObservedFreeBytesAfter = ObserveFreeBytes(job.Folder);
                    try { Save(receipt, job); }
                    catch (Exception ex) { report("[CLEANUP] Receipt write warning: " + SecretRedactor.Redact(ex.Message)); }
                    report($"[CLEANUP] {job.Status}: files={job.FilesDeleted}; folders={job.DirectoriesDeleted}; logicalBytes={job.LogicalBytesDeleted}; observedFreeSpaceDelta={job.ObservedFreeBytesAfter-job.ObservedFreeBytesBefore}; elapsedMs={job.ElapsedMs}; {job.Detail}");
                }
            }
        }
    }
}
