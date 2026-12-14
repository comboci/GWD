using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Only explicitly queued, completed application snapshots are eligible. Directory
// names, timestamps and a backup receipt alone never authorize removing old data.
internal static class ApplicationBackupRetention
{
    private sealed class Job
    {
        public int SchemaVersion { get; set; } = 1;
        public string Id { get; set; } = "";
        public string Project { get; set; } = "";
        public string Site { get; set; } = "";
        public string Pool { get; set; } = "";
        public string Target { get; set; } = "";
        public string Folder { get; set; } = "";
        public string ManifestSha { get; set; } = "";
        public string AttemptId { get; set; } = "";
        public string[] RecoveryMarkers { get; set; } = [];
        public ApplicationPayloadProof? Proof { get; set; }
        public DateTime EnqueuedUtc { get; set; }
        public DateTime? DueUtc { get; set; }
        public string Status { get; set; } = "Pending";
        public string Detail { get; set; } = "";
        public bool DeletionStarted { get; set; }
        public bool PayloadRemoved { get; set; }
        public int FilesDeleted { get; set; }
        public int DirectoriesDeleted { get; set; }
        public long LogicalBytesDeleted { get; set; }
        public long ElapsedMs { get; set; }
        public long? FreeBytesBefore { get; set; }
        public long? FreeBytesAfter { get; set; }
    }

    private sealed record Manifest(string AttemptId, string Target, Dictionary<string, string> Inventory,
        string? Id = null, string? Project = null, DateTime? CreatedUtc = null, string? RecoveryPointId = null, string? RecoveryManifestSha = null);
    private sealed record RetirementMarker(string JobId, string AttemptId, string ManifestSha);
    private sealed class RetainedException(string reason) : IOException(reason);
    private sealed class DeferredException(string reason) : IOException(reason);
    private sealed class FileLeases(List<FileStream> streams) : IDisposable
    {
        public void Dispose() { foreach (var stream in streams.AsEnumerable().Reverse()) stream.Dispose(); }
    }

    private static readonly HashSet<string> Metadata = new(StringComparer.OrdinalIgnoreCase)
    { ".deployment-incomplete", ".deployment-success", ".smart-deploy-state.json" };
    private static readonly HashSet<string> PersistentSegments = new(StringComparer.OrdinalIgnoreCase)
    { "App_Data", "Data", "Uploads", "Attachments", "KeyRing", "Keys", "DataProtection-Keys" };
    private static readonly HashSet<string> DatabaseAndKeyExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".db", ".db3", ".sqlite", ".sqlite3", ".mdb", ".accdb", ".mdf", ".ndf", ".ldf", ".bak", ".trn", ".key", ".pfx", ".p12", ".pem" };
    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool SamePath(string a, string b) => Same(DeploymentPathSafety.Normalize(a), DeploymentPathSafety.Normalize(b));
    private static string Queue(string appRoot) => DeploymentPathSafety.Normalize(Path.Combine(appRoot, "ApplicationBackupRetention"));
    private static string LockRoot => DeploymentPathSafety.Normalize(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GenericWeb.DeploymentManager", "TargetLocks"));
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));
    private static string[] TargetKeys(ApplicationPayloadProof proof) => new[]
        { "site:" + proof.Site, "pool:" + proof.Pool, "path:" + DeploymentPathSafety.Normalize(proof.Target) }
        .Select(Digest).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    private static string BackupRoot(DeploymentProfile profile)
    {
        var name = profile.ApplicationName;
        foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '-');
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") throw new RetainedException("Invalid application backup identity.");
        return DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(ProjectStorage.ApplicationBase(profile), name, "ApplicationBackups"));
    }

    // Called after successful resolution. This only records the request; it does
    // not enumerate, hash, plan or delete backup content during deployment.
    internal static void Enqueue(string appRoot, DeploymentProfile profile, string folder, string manifestSha,
        string attemptId, string[] recoveryMarkers, ApplicationPayloadProof? proof)
    {
        if (!profile.BackgroundCleanupAfterSuccess || !profile.AutomaticallyCleanExpiredApplicationBackups) return;
        var job = new Job
        {
            Id = Guid.NewGuid().ToString("N"), Project = profile.ApplicationName, Site = profile.SiteName,
            Pool = profile.AppPoolName, Target = DeploymentPathSafety.Normalize(profile.HostingRoot),
            Folder = DeploymentPathSafety.Normalize(folder), ManifestSha = manifestSha, AttemptId = attemptId,
            RecoveryMarkers = recoveryMarkers.ToArray(), Proof = proof is null ? null : proof with
            { Inventory = new Dictionary<string, string>(proof.Inventory, StringComparer.OrdinalIgnoreCase) },
            EnqueuedUtc = DateTime.UtcNow, DueUtc = DateTime.UtcNow.AddDays(7)
        };
        ValidateRequest(job);
        if (!SamePath(Path.GetDirectoryName(job.Folder)!, BackupRoot(profile)))
            throw new RetainedException("Application backup is outside the selected backup root.");
        var queue = Queue(appRoot);
        Directory.CreateDirectory(queue);
        Save(Path.Combine(queue, job.Id + ".json"), job);
    }

    private static void ValidateRequest(Job job)
    {
        if (job.SchemaVersion != 1 || !Guid.TryParseExact(job.Id, "N", out _) ||
            !Guid.TryParseExact(job.AttemptId, "N", out _) || job.ManifestSha.Length != 64 ||
            !job.ManifestSha.All(Uri.IsHexDigit) || string.IsNullOrWhiteSpace(job.Project) ||
            string.IsNullOrWhiteSpace(job.Site) || string.IsNullOrWhiteSpace(job.Pool) || job.RecoveryMarkers.Length == 0)
            throw new RetainedException("Unqualified application backup cleanup request.");
        DeploymentPathSafety.RequireExclusiveLocalTarget(job.Target);
        DeploymentPathSafety.RequireExclusiveLocalTarget(job.Folder);
        DeploymentPathSafety.RequireSeparate(job.Target, job.Folder);
        if (!Same(Path.GetFileName(Path.GetDirectoryName(job.Folder)), "ApplicationBackups") ||
            !Regex.IsMatch(Path.GetFileName(job.Folder), @"\A[0-9]{8}-[0-9]{6}-[0-9]{3}-[0-9a-f]{8}\z", RegexOptions.CultureInvariant))
            throw new RetainedException("Only queued shared-engine application backup folders are eligible.");
    }

    private static void Save(string path, Job job)
    {
        DeploymentPathSafety.Normalize(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, job, new JsonSerializerOptions { WriteIndented = true });
                if (stream.Length > 32 * 1024 * 1024) throw new IOException("Application backup cleanup receipt is oversized.");
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // These are the same existing leases used by deployment. Cleanup never
    // creates/truncates a target lock or adopts/removes an unresolved marker.
    internal static IDisposable? AcquireTargetLease(ApplicationPayloadProof proof)
    {
        var target = DeploymentPathSafety.RequireExclusiveLocalTarget(proof.Target);
        var paths = TargetKeys(proof).Select(key => Path.Combine(LockRoot, key + ".lock"))
            .Concat(new[] { target + ".gwd.lock", Path.Combine(Path.GetPathRoot(target)!, ".gwd-content.lock") });
        var streams = new List<FileStream>();
        try
        {
            foreach (var path in paths)
            {
                DeploymentPathSafety.Normalize(path);
                streams.Add(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
            }
            return new FileLeases(streams);
        }
        catch (IOException) { foreach (var stream in streams.AsEnumerable().Reverse()) stream.Dispose(); return null; }
        catch { foreach (var stream in streams.AsEnumerable().Reverse()) stream.Dispose(); throw; }
    }

    internal static void ValidateSuccessfulAttempt(string appRoot, ApplicationPayloadProof proof, bool allowManualBackup = false)
    {
        if (!Guid.TryParseExact(proof.AttemptId, "N", out _) || string.IsNullOrWhiteSpace(proof.Project) ||
            string.IsNullOrWhiteSpace(proof.Site) || string.IsNullOrWhiteSpace(proof.Pool))
            throw new RetainedException("Published application proof lacks an attempt identity.");
        var path = DeploymentPathSafety.RelativeFile(Path.Combine(appRoot, "IisAttempts"), proof.AttemptId + ".json");
        using var receipt = RecoveryReceiptLease<JsonElementBox>.Open(path);
        // The journal is an anonymous JSON object, so inspect its exact leased bytes.
        var journal = receipt.Value;
        var manualBackup = allowManualBackup && !journal.FilesChanged &&
            journal.Recovery == "APPLICATION_BACKUP_COMPLETE / FILES_UNCHANGED / ORIGINAL_IIS_STATES_VERIFIED";
        if (journal.AttemptId != proof.AttemptId || !journal.Resolved || !journal.MutationStarted ||
            journal.ContentRoot is null || !SamePath(journal.ContentRoot, proof.Target) || journal.TargetKeys is null ||
            !journal.TargetKeys.Order(StringComparer.Ordinal).SequenceEqual(TargetKeys(proof), StringComparer.Ordinal) ||
            (!manualBackup && (journal.Stages is null || !journal.Stages.TryGetValue("COMMIT", out var commit) ||
                commit != "PASS" || !HasCompletedRuntimePolicy(journal))))
            throw new RetainedException("Application backup attempt is unresolved or successful release ownership is unproven.");
    }

    // Retention proves replaceable published bytes, not HTTP health. An
    // unchecked deployment must carry explicit durable completion evidence.
    private static bool HasCompletedRuntimePolicy(JsonElementBox journal)
    {
        if (journal.Stages is not { } stages || !stages.TryGetValue("HEALTH", out var health)) return false;
        if (health == "PASS") return true;
        return health == "NOT_VERIFIED" && journal.RuntimeCompletionWithoutHttp &&
            (!journal.RequiresFullRedeploy || journal.MinimalRecoveryCompletionWithoutHttp) && journal.FilesChanged &&
            new[] { "PREFLIGHT", "BUILD", "STOP", "FILE_DEPLOY", "CONFIGURE", "START" }
                .All(stage => stages.TryGetValue(stage, out var state) && state == "PASS");
    }

    private sealed class JsonElementBox
    {
        public string AttemptId { get; set; } = "";
        public bool Resolved { get; set; }
        public bool MutationStarted { get; set; }
        public bool FilesChanged { get; set; }
        public bool RequiresFullRedeploy { get; set; }
        public bool RuntimeCompletionWithoutHttp { get; set; }
        public bool MinimalRecoveryCompletionWithoutHttp { get; set; }
        public string? Recovery { get; set; }
        public string? ContentRoot { get; set; }
        public string[]? TargetKeys { get; set; }
        public Dictionary<string, string>? Stages { get; set; }
    }

    private static Manifest RequireEvidence(string appRoot, Job job)
    {
        var proof = job.Proof ?? throw new RetainedException("No prior staged-output proof; legacy or unknown application data is retained.");
        if (!Same(job.Project, proof.Project) || !Same(job.Site, proof.Site) || !Same(job.Pool, proof.Pool) ||
            !SamePath(job.Target, proof.Target)) throw new RetainedException("Prior staged-output proof belongs to another application target.");
        ValidateSuccessfulAttempt(appRoot, proof);
        ValidateSuccessfulAttempt(appRoot, proof with { AttemptId = job.AttemptId }, allowManualBackup: true);
        using var receipt = RecoveryReceiptLease<Manifest>.Open(job.Folder + ".complete.json", job.ManifestSha);
        var manifest = receipt.Value;
        if (!Guid.TryParseExact(manifest.Id, "N", out _) || manifest.AttemptId != job.AttemptId ||
            !Same(manifest.Project, job.Project) || !SamePath(manifest.Target, job.Target) ||
            manifest.CreatedUtc is not { Kind: DateTimeKind.Utc } created || created > DateTime.UtcNow.AddMinutes(5))
            throw new RetainedException("Backup completion identity or recorded creation time is missing or changed.");
        // A combined backup owns only its empty catalog directory and completion sidecar.
        // Never follow the recovery point reference during retention.
        if (Guid.TryParseExact(manifest.RecoveryPointId, "N", out _) && manifest.RecoveryManifestSha is { Length: 64 } digest &&
            digest.All(Uri.IsHexDigit) && manifest.Inventory.Count == 1 && manifest.Inventory.GetValueOrDefault("D:.") == "")
            return manifest;
        RequirePublishedInventory(job.Folder, proof.Inventory, manifest.Inventory);
        return manifest;
    }

    internal static void RequirePublishedInventory(string folder, Dictionary<string, string> published, Dictionary<string, string> captured)
    {
        var expected = NormalizeInventory(folder, published);
        var actual = NormalizeInventory(folder, captured);
        if (actual.Count != expected.Count || actual.Any(item => !expected.TryGetValue(item.Key, out var hash) || !Same(item.Value, hash)))
            throw new RetainedException("Application backup contains bytes or directories not proven to originate in published output.");
    }

    private static Dictionary<string, string> NormalizeInventory(string folder, Dictionary<string, string> inventory)
    {
        if (inventory is null || !inventory.TryGetValue("D:.", out var root) || root != "")
            throw new RetainedException("Application payload inventory lacks its root.");
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, hash) in inventory)
        {
            if (key == "D:.") { result.Add(key, hash); continue; }
            if (key.Length < 3 || key[..2] is not ("D:" or "F:")) throw new RetainedException("Invalid application payload inventory key.");
            var relative = key[2..];
            var full = DeploymentPathSafety.RelativeFile(folder, relative);
            if (!Same(Path.GetRelativePath(folder, full), relative) || !paths.Add(relative))
                throw new RetainedException("Noncanonical or duplicate application payload path.");
            if (key.StartsWith("F:", StringComparison.Ordinal) && Metadata.Contains(relative)) continue;
            if (relative.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).Any(PersistentSegments.Contains) ||
                DatabaseAndKeyExtensions.Contains(Path.GetExtension(relative)) ||
                Path.GetFileName(relative).StartsWith("key-", StringComparison.OrdinalIgnoreCase) && Path.GetExtension(relative).Equals(".xml", StringComparison.OrdinalIgnoreCase))
                throw new RetainedException("Database, uploads, attachments, keyring or persistent data evidence is retained: " + relative);
            if (key.StartsWith("F:", StringComparison.Ordinal) ? hash.Length != 64 || !hash.All(Uri.IsHexDigit) : hash != "")
                throw new RetainedException("Invalid application payload digest.");
            result.Add(key, hash);
        }
        if (!result.Keys.Any(x => x.StartsWith("F:", StringComparison.Ordinal)))
            throw new RetainedException("Application payload has no proven executable/static files.");
        return result;
    }

    private sealed class PolicyScope : IDisposable
    {
        private readonly Mutex _mutex;
        private readonly List<FileStream> _profiles;
        internal DeploymentProfile Profile { get; }
        internal PolicyScope(Mutex mutex, List<FileStream> profiles, DeploymentProfile profile)
        { _mutex = mutex; _profiles = profiles; Profile = profile; }
        public void Dispose()
        {
            foreach (var stream in _profiles) stream.Dispose();
            _mutex.ReleaseMutex(); _mutex.Dispose();
        }
    }

    // The writer mutex is thread-affine. Callers must never await while holding
    // this scope; it covers only synchronous policy checks and one deletion.
    private static PolicyScope CurrentPolicy(string appRoot, Job job)
    {
        var mutex = new Mutex(false, @"Global\NSP.GWD.ProjectProfileWriter.V1");
        var acquired = false;
        var streams = new List<FileStream>();
        try
        {
            try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new DeferredException("A project profile writer is active.");
            var folder = DeploymentPathSafety.Normalize(Path.Combine(appRoot, "Profiles"));
            if (!Directory.Exists(folder)) throw new RetainedException("No managed saved profile is available for current retention policy.");
            var matches = new List<DeploymentProfile>();
            foreach (var path in Directory.EnumerateFiles(folder, "*.json", SearchOption.TopDirectoryOnly))
            {
                DeploymentPathSafety.Normalize(path);
                streams.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                var profile = WizardForm.ReadProjectProfileFile(path).Profile;
                foreach (var protectedPath in new[] { profile.SourceFolder, profile.ApiProjectPath, profile.ReadyPublishFolder,
                    profile.HostingRoot, profile.WorkspaceRoot, profile.DeploymentRepositoryFolder, profile.InstallerCacheFolder,
                    profile.DatabaseFilePath, profile.DatabaseCreationDirectory, profile.DataProtectionKeyRingPath,
                    ProjectStorage.Data(profile), profile.RecoveryBackupRoot, profile.DatabaseBackupRoot }.Where(x => !string.IsNullOrWhiteSpace(x)))
                    DeploymentPathSafety.RequireSeparate(job.Folder, protectedPath);
                if (Same(profile.ApplicationName, job.Project) && Same(profile.SiteName, job.Site) && Same(profile.AppPoolName, job.Pool) &&
                    profile.TargetMode == "Local Server" && SamePath(profile.HostingRoot, job.Target)) matches.Add(profile);
            }
            if (matches.Count != 1) throw new RetainedException("Saved retention policy is missing or ambiguous; application backup retained.");
            var selected = matches[0];
            AppDataService.ReadOperationSettings(appRoot).ApplyOperationPolicy(selected);
            if (!selected.BackgroundCleanupAfterSuccess || !selected.AutomaticallyCleanExpiredApplicationBackups)
                throw new DeferredException("Automatic application backup cleanup is disabled in Software Settings.");
            if (selected.ApplicationBackupRetentionDays is < 1 or > 3650 ||
                !SamePath(Path.GetDirectoryName(job.Folder)!, BackupRoot(selected)))
                throw new RetainedException("Current backup root or retention policy differs from this queued backup.");
            if ((selected.PreserveProductionDirectories ?? []).Any(relative =>
                job.Proof!.Inventory.Keys.Any(key => key.Length > 2 &&
                    (Same(key[2..], relative) || key[2..].StartsWith(relative.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))))
                throw new RetainedException("Backup includes explicitly preserved persistent directories.");
            return new PolicyScope(mutex, streams, selected);
        }
        catch
        {
            foreach (var stream in streams) stream.Dispose();
            if (acquired) mutex.ReleaseMutex();
            mutex.Dispose(); throw;
        }
    }

    internal static void RequireClearTarget(ApplicationPayloadProof proof) =>
        RequireRecoveryClear(new Job { Proof = proof, Target = proof.Target });

    private static void RequireRecoveryClear(Job job)
    {
        var proof = job.Proof!;
        var expected = TargetKeys(proof).Select(key => Path.Combine(LockRoot, key + ".unresolved"))
            .Concat(new[] { job.Target + ".gwd.unresolved", Path.Combine(job.Target, ".deployment-incomplete"),
                Path.Combine(Path.GetPathRoot(job.Target)!, ".gwd-content.unresolved") });
        foreach (var marker in expected.Concat(job.RecoveryMarkers).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var path = DeploymentPathSafety.Normalize(marker);
            if (!Directory.Exists(Path.GetDirectoryName(path))) throw new RetainedException("Recovery marker parent is unavailable.");
            try { _ = File.GetAttributes(path); throw new RetainedException("Unresolved recovery evidence is present: " + path); }
            catch (FileNotFoundException) { }
        }
        var success = DeploymentPathSafety.RelativeFile(job.Target, ".deployment-success");
        if ((File.GetAttributes(success) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new RetainedException("Active application success marker is unavailable.");
    }

    private static async Task RequireUnusedByIisAsync(string appRoot, string folder, CancellationToken ct)
    {
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        var start = new ProcessStartInfo(exe, "list vdir /xml")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(start) ?? throw new RetainedException("IIS inventory is unavailable.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try { if (!await PostSuccessArtifactCleanup.WaitForInventoryAsync(appRoot, process, timeout.Token)) throw new DeferredException("Build/deploy requested the shared operation lease."); }
        catch { try { process.Kill(true); } catch { } throw; }
        var xml = await stdout;
        _ = await stderr;
        if (process.ExitCode != 0) throw new RetainedException("IIS inventory command failed.");
        var vdirs = IisInventoryParser.ParseVirtualDirectories(xml);
        if (vdirs.Count == 0) throw new RetainedException("IIS inventory is empty; backup retained.");
        foreach (var (_, physical) in vdirs)
        {
            var servedPath = Environment.ExpandEnvironmentVariables(physical);
            DeploymentPathSafety.RequireSeparate(folder, servedPath);
            // Distinct spellings are not proof of distinct on-disk folders.
            // If the fixed-volume identity cannot be verified, keep the files.
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(folder, servedPath);
        }
    }

    private static void ThrowIfBuildRequested(string appRoot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (PostSuccessArtifactCleanup.CleanupShouldYield(appRoot))
            throw new DeferredException("Build/deploy requested the shared operation lease.");
    }

    private static void RequireRetirementMarker(Job job, bool allowCreate)
    {
        var path = DeploymentPathSafety.Normalize(job.Folder + ".retiring.json");
        var expected = new RetirementMarker(job.Id, job.AttemptId, job.ManifestSha);
        if (!BackupIntegrity.IsRetiring(job.Folder))
        {
            if (!allowCreate) throw new RetainedException("Retirement marker is missing; backup retained.");
            RecoveryPointContract.WriteComplete(path, expected);
        }
        using var marker = RecoveryReceiptLease<RetirementMarker>.Open(path);
        if (marker.Value != expected)
            throw new RetainedException("Retirement marker belongs to another job or backup; retained.");
    }

    private static void ArmFirstRetirementMutation(string appRoot, string receiptPath, Job job, Manifest manifest, CancellationToken ct)
    {
        if (job.DeletionStarted)
        {
            RequireRetirementMarker(job, allowCreate: false);
            return;
        }

        // The backup remains available during planning or while waiting for a
        // lease. Establish the exact intact inventory again under all current
        // gates, before making restore selection treat it as retired.
        RequireRemainingInventory(appRoot, job, manifest, ct);
        ThrowIfBuildRequested(appRoot, ct);
        RequireRetirementMarker(job, allowCreate: true);
        job.DeletionStarted = true;
        job.Status = "Running";
        job.Detail = "Retirement armed immediately before the first eligible mutation.";
        Save(receiptPath, job);
    }

    private static void RequireRemainingInventory(string appRoot, Job job, Manifest manifest, CancellationToken ct)
    {
        var expected = manifest.Inventory;
        var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "D:." };
        void Visit(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ThrowIfBuildRequested(appRoot, ct);
                DeploymentPathSafety.Normalize(path);
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new RetainedException("Linked backup entries are retained.");
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                var key = (isDirectory ? "D:" : "F:") + Path.GetRelativePath(job.Folder, path);
                if (!expected.TryGetValue(key, out var hash)) throw new RetainedException("Backup contains unrecorded content: " + key);
                observed.Add(key);
                if (isDirectory) Visit(path);
                else VerifyFile(appRoot, path, hash, ct);
            }
        }
        Visit(job.Folder);
        if (!job.DeletionStarted && (observed.Count != expected.Count || expected.Keys.Any(key => !observed.Contains(key))))
            throw new RetainedException("Application backup is incomplete; no retention deletion is authorized.");
    }

    private static void VerifyFile(string appRoot, string path, string expectedHash, CancellationToken ct)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = file.Read(buffer, 0, buffer.Length)) != 0)
        {
            ThrowIfBuildRequested(appRoot, ct);
            digest.AppendData(buffer, 0, read);
        }
        if (!Same(Convert.ToHexString(digest.GetHashAndReset()), expectedHash)) throw new RetainedException("Application backup file changed: " + path);
    }

    private static long? FreeBytes(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // An armed retirement is not an intact retained backup. PayloadRemoved is
    // recorded separately before sidecars are removed, so a failed finalization
    // must not be presented as retention or as completed cleanup.
    private static string ReportedStatus(Job job)
    {
        if (job.Status == "Completed" || !job.DeletionStarted) return job.Status;
        if (job.PayloadRemoved)
            return "Payload removal recorded; finalization unconfirmed (" + job.Status + ")";
        if (job.Status == "Retained" || job.Status == "Pending")
            return "Retirement armed; backup integrity unconfirmed (" + job.Status + ")";
        return job.Status;
    }

    internal static string ReadStatus(string appRoot)
    {
        var queue = Queue(appRoot);
        if (!Directory.Exists(queue)) return "No application backup retention jobs recorded.";
        var rows = new List<string>();
        foreach (var path in Directory.EnumerateFiles(queue, "*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(20))
        {
            try
            {
                using var receipt = RecoveryReceiptLease<Job>.Open(path);
                var job = receipt.Value;
                rows.Add($"{ReportedStatus(job)} | ApplicationBackup | due={job.DueUtc?.ToString("u") ?? "not evaluated"}\r\n{job.Folder}\r\n" +
                    $"Files={job.FilesDeleted}; folders={job.DirectoriesDeleted}; logical bytes={job.LogicalBytesDeleted}; " +
                    $"free before={job.FreeBytesBefore?.ToString() ?? "unavailable"}; free after={job.FreeBytesAfter?.ToString() ?? "unavailable"}; observed free-space delta={(job.FreeBytesAfter - job.FreeBytesBefore)?.ToString() ?? "unavailable"}; elapsed={job.ElapsedMs} ms\r\n{job.Detail}");
            }
            catch (Exception ex) { rows.Add("Application backup receipt unavailable: " + SecretRedactor.Redact(ex.Message)); }
        }
        return rows.Count == 0 ? "No application backup retention jobs recorded." : string.Join("\r\n\r\n", rows);
    }

    internal static async Task RunAsync(string appRoot, Action<string> report, CancellationToken ct)
    {
        var settings = AppDataService.ReadOperationSettings(appRoot);
        if (!settings.BuildCleanup.BackgroundCleanupAfterSuccess || !settings.BuildCleanup.AutomaticallyCleanExpiredApplicationBackups) return;
        var queue = Queue(appRoot);
        if (!Directory.Exists(queue)) return;
        foreach (var receiptPath in Directory.EnumerateFiles(queue, "*.json", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            Job? job = null;
            var elapsed = Stopwatch.StartNew();
            try
            {
                using (var receipt = RecoveryReceiptLease<Job>.Open(receiptPath)) job = receipt.Value;
                if (Path.GetFileName(receiptPath) != job.Id + ".json") throw new RetainedException("Cleanup receipt filename differs from its identity.");
                ValidateRequest(job);
                if (job.Status == "Completed") { job = null; continue; }
                if (!job.DeletionStarted && job.EnqueuedUtc > DateTime.UtcNow.AddDays(-7)) { job = null; continue; }
                if (job.Proof is null) throw new RetainedException("No prior staged-output proof; application backup retained.");
                using (var operation = PostSuccessArtifactCleanup.TryAcquireCleanupLease(appRoot))
                {
                    if (operation is null) throw new DeferredException("Build/deploy requested the shared operation lease.");
                    using var target = AcquireTargetLease(job.Proof) ?? throw new DeferredException("IIS target lease is active or unavailable.");
                    await RequireUnusedByIisAsync(appRoot, job.Folder, ct);
                    using var policy = CurrentPolicy(appRoot, job);
                    var manifest = RequireEvidence(appRoot, job);
                    RequireRecoveryClear(job);
                    job.DueUtc = manifest.CreatedUtc!.Value.AddDays(Math.Max(7, policy.Profile.ApplicationBackupRetentionDays));
                    if (job.DueUtc > DateTime.UtcNow)
                    {
                        job.Status = "Pending"; job.Detail = "Current saved application backup retention period has not expired.";
                        Save(receiptPath, job); continue;
                    }
                    // Keep Previous is an explicit rollback policy. Until a newer
                    // independently verified rollback copy can be established,
                    // retain this copy even when its ordinary retention expires.
                    if (policy.Profile.KeepPreviousDeploymentForRollback)
                        throw new RetainedException("Keep Previous Deployment is enabled; rollback backup retained for explicit review.");
                    job.FreeBytesBefore ??= FreeBytes(job.Folder);
                    if (job.PayloadRemoved && !job.DeletionStarted)
                        throw new RetainedException("Retirement receipt has an inconsistent mutation state.");
                    if (job.DeletionStarted)
                    {
                        RequireRetirementMarker(job, allowCreate: false);
                        if (!job.PayloadRemoved) RequireRemainingInventory(appRoot, job, manifest, ct);
                    }
                    job.Status = job.DeletionStarted ? "Running" : "Pending";
                    job.Detail = job.DeletionStarted
                        ? "Resuming a previously armed retirement; counters may be lower bounds after interruption."
                        : "Eligibility observed; not retired until an eligible deletion is ready.";
                    Save(receiptPath, job);
                }

                // Every deletion reacquires the operation and global target leases.
                // A new build can take priority between any two file deletions.
                using var originalReceipt = RecoveryReceiptLease<Manifest>.Open(job.Folder + ".complete.json", job.ManifestSha);
                var entries = originalReceipt.Value.Inventory.Where(x => x.Key.StartsWith("F:", StringComparison.Ordinal))
                    .Concat(originalReceipt.Value.Inventory.Where(x => x.Key.StartsWith("D:", StringComparison.Ordinal) && x.Key != "D:.")
                        .OrderByDescending(x => x.Key.Length)).Select(x => x.Key).ToArray();
                foreach (var key in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    using (var operation = PostSuccessArtifactCleanup.TryAcquireCleanupLease(appRoot))
                    {
                        if (operation is null) throw new DeferredException("Build/deploy requested the shared operation lease.");
                        using var target = AcquireTargetLease(job.Proof) ?? throw new DeferredException("IIS target lease is active or unavailable.");
                        await RequireUnusedByIisAsync(appRoot, job.Folder, ct);
                        using var policy = CurrentPolicy(appRoot, job);
                        var manifest = RequireEvidence(appRoot, job);
                        RequireRecoveryClear(job);
                        job.DueUtc = manifest.CreatedUtc!.Value.AddDays(Math.Max(7, policy.Profile.ApplicationBackupRetentionDays));
                        if (job.DueUtc > DateTime.UtcNow || policy.Profile.KeepPreviousDeploymentForRollback)
                            throw new RetainedException("Current saved policy protects this application backup.");
                        ThrowIfBuildRequested(appRoot, ct);
                        if (job.DeletionStarted) RequireRetirementMarker(job, allowCreate: false);
                        var path = DeploymentPathSafety.RelativeFile(job.Folder, key[2..]);
                        FileAttributes attributes;
                        try { attributes = File.GetAttributes(path); }
                        catch (FileNotFoundException) { continue; }
                        catch (DirectoryNotFoundException) { continue; }
                        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new RetainedException("Linked backup entry appeared; retained.");
                        if (key.StartsWith("D:", StringComparison.Ordinal))
                        {
                            if ((attributes & FileAttributes.Directory) == 0) throw new RetainedException("Backup entry type changed.");
                            if (Directory.EnumerateFileSystemEntries(path).Any())
                                throw new RetainedException("A backup directory still contains files; it was retained.");
                            ArmFirstRetirementMutation(appRoot, receiptPath, job, manifest, ct);
                            Directory.Delete(path, false); job.DirectoriesDeleted++;
                        }
                        else
                        {
                            if ((attributes & FileAttributes.Directory) != 0) throw new RetainedException("Backup entry type changed.");
                            VerifyFile(appRoot, path, manifest.Inventory[key], ct);
                            ThrowIfBuildRequested(appRoot, ct);
                            var bytes = new FileInfo(path).Length;
                            ArmFirstRetirementMutation(appRoot, receiptPath, job, manifest, ct);
                            File.Delete(path); job.FilesDeleted++; job.LogicalBytesDeleted += bytes;
                        }
                        Save(receiptPath, job);
                    }
                    await Task.Delay(15, ct);
                }
                originalReceipt.Dispose(); // The completion sidecar is deliberately removed last.
                using (var operation = PostSuccessArtifactCleanup.TryAcquireCleanupLease(appRoot))
                {
                    if (operation is null) throw new DeferredException("Build/deploy requested the shared operation lease.");
                    using var target = AcquireTargetLease(job.Proof) ?? throw new DeferredException("IIS target lease is active or unavailable.");
                    await RequireUnusedByIisAsync(appRoot, job.Folder, ct);
                    using var policy = CurrentPolicy(appRoot, job);
                    var manifest = RequireEvidence(appRoot, job);
                    RequireRecoveryClear(job);
                    if (manifest.CreatedUtc!.Value.AddDays(Math.Max(7, policy.Profile.ApplicationBackupRetentionDays)) > DateTime.UtcNow || policy.Profile.KeepPreviousDeploymentForRollback)
                        throw new RetainedException("Current saved policy protects the remaining backup evidence.");
                    ThrowIfBuildRequested(appRoot, ct);
                    if (!job.DeletionStarted)
                        throw new RetainedException("No eligible backup entry was deleted; retirement finalization is blocked.");
                    RequireRetirementMarker(job, allowCreate: false);
                    if (!job.PayloadRemoved)
                    {
                        Directory.Delete(job.Folder, false); job.DirectoriesDeleted++;
                        job.PayloadRemoved = true; Save(receiptPath, job);
                    }
                    File.Delete(job.Folder + ".complete.json");
                    // Remove the marker last. Any interruption before this point
                    // leaves a retired, never silently selectable backup.
                    File.Delete(job.Folder + ".retiring.json");
                    job.Status = "Completed"; job.Detail = "Expired owned application backup removed; database backups, recovery points and unknown data were excluded.";
                }
            }
            catch (OperationCanceledException)
            {
                if (job is not null) { job.Status = "Pending"; job.Detail = "Cleanup cancelled or yielded to a new operation; durable ownership evidence retained."; }
                throw;
            }
            catch (DeferredException ex)
            {
                if (job is not null) { job.Status = "Pending"; job.Detail = ex.Message; }
                report("[APPLICATION BACKUP CLEANUP] Deferred: " + SecretRedactor.Redact(ex.Message));
                return;
            }
            catch (Exception ex)
            {
                if (job is not null) { job.Status = "Retained"; job.Detail = SecretRedactor.Redact(ex.Message); }
                report("[APPLICATION BACKUP CLEANUP] " + (job is null ? "Receipt unavailable" : ReportedStatus(job)) + ": " + SecretRedactor.Redact(ex.Message));
            }
            finally
            {
                if (job is not null)
                {
                    job.ElapsedMs += elapsed.ElapsedMilliseconds;
                    job.FreeBytesAfter = FreeBytes(job.Folder);
                    var receiptSaved = false;
                    try { Save(receiptPath, job); receiptSaved = true; }
                    catch (Exception ex) { report("[APPLICATION BACKUP CLEANUP] Receipt write warning: " + SecretRedactor.Redact(ex.Message)); }
                    var reported = !receiptSaved && job.Status == "Completed"
                        ? "Removal finished; completed receipt not confirmed"
                        : ReportedStatus(job);
                    report($"[APPLICATION BACKUP CLEANUP] {reported}: files={job.FilesDeleted}; folders={job.DirectoriesDeleted}; logicalBytes={job.LogicalBytesDeleted}; freeBefore={job.FreeBytesBefore}; freeAfter={job.FreeBytesAfter}; elapsedMs={job.ElapsedMs}; {job.Detail}");
                }
            }
        }
    }
}
