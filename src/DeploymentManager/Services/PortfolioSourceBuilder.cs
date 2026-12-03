using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Contract-specific recipe. Generic source-build and restore paths remain unchanged.
internal static class PortfolioSourceBuilder
{
    private const string BuildProperties = " -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false";
    private const long MaximumSnapshotBytes = 512L * 1024 * 1024;
    private sealed record GitFile(string Path, string Blob);

    private static async Task<string> GitAsync(string source, CancellationToken ct, params string[] args)
    {
        var info = new ProcessStartInfo("git.exe") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var arg in new[] { "--no-optional-locks", "-C", source }.Concat(args)) info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new IOException("Git could not start.");
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("Local Git inspection/archive timed out.");
        }
        await Task.WhenAll(stdout, stderr);
        if (process.ExitCode != 0) throw new IOException("Local Git operation failed: " + SecretRedactor.Redact(await stderr));
        return await stdout;
    }

    private static string[] Paths(string source, bool sqlite) => ["server",
        .. PortfolioHttpContractAdapter.EditorInputs.Where(p=>p!="index.html" || !sqlite || File.Exists(Path.Combine(source,p))),
        .. (File.Exists(Path.Combine(source, "gwd-deployment.json")) ? new[] { "gwd-deployment.json" } : Array.Empty<string>())];

    private static async Task<string> RequireCleanHeadAsync(string source, string[] paths, CancellationToken ct)
    {
        var root = (await GitAsync(source, ct, "rev-parse", "--show-toplevel")).Trim();
        if (!string.Equals(Path.GetFullPath(root), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Source must be the root of its trusted Git checkout. For ZIP exports, select an already verified publish package instead.");
        var head = (await GitAsync(source, ct, "rev-parse", "HEAD")).Trim();
        if (!Regex.IsMatch(head, @"\A[a-f0-9]{40}\z")) throw new IOException("A real 40-hex source commit is required; no synthetic commit is permitted.");
        var tracked = await GitAsync(source, ct, "status", "--porcelain=v1", "-z", "--untracked-files=no", "--ignore-submodules=none");
        if (tracked.Length != 0) throw new IOException("Tracked source changes are present. Build a reviewed clean commit or use a prepared package; GWD will not commit changes.");
        var status = await GitAsync(source, ct, ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none", "--", .. paths]);
        foreach (var line in status.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("?? ", StringComparison.Ordinal) || !WorkspaceSynchronizer.IsExcluded(line[3..]))
                throw new IOException("Uncommitted build input in selected source scope. Generated bin/obj caches may remain; authored inputs must belong to HEAD.");
        }
        return head;
    }

    private static async Task<Dictionary<string, GitFile>> ReadTreeAsync(string source, string head, string[] paths, bool sqlite, CancellationToken ct)
    {
        var raw = await GitAsync(source, ct, ["ls-tree", "-r", "-z", "--full-tree", head, "--", .. paths]);
        var result = new Dictionary<string, GitFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in raw.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t'); if (tab < 0) throw new IOException("Unexpected Git tree record.");
            var meta = line[..tab].Split(' '); var path = line[(tab + 1)..];
            if (meta.Length != 3 || meta[0] is not ("100644" or "100755") || meta[1] != "blob" ||
                !Regex.IsMatch(meta[2], @"\A[a-f0-9]{40}\z") || !IsSafePath(path) || WorkspaceSynchronizer.IsExcluded(path) ||
                !result.TryAdd(path, new(path, meta[2])))
                throw new IOException("Unsupported Git input (link, submodule, generated tracked output or ambiguous path): " + path);
        }
        if (result.Count == 0 || !PortfolioHttpContractAdapter.RequiredSourceInputs(sqlite).All(p => result.ContainsKey(p)))
            throw new IOException("Committed source inventory is incomplete.");
        return result;
    }

    private static bool IsSafePath(string path) => path.Length > 0 && !path.StartsWith('/') && !path.Contains('\\') && !path.Contains(':') &&
        path.Split('/').All(p => p is not ("" or "." or "..") && !p.EndsWith('.') && !p.EndsWith(' ') && p.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);

    private static void ExtractVerifiedArchive(string zipPath, string destination, Dictionary<string, GitFile> expected, CancellationToken ct)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var extracted = new HashSet<string>(StringComparer.OrdinalIgnoreCase); long total = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.FullName.EndsWith('/')) continue; // directories are created only from verified file paths
            if (!IsSafePath(entry.FullName) || !expected.TryGetValue(entry.FullName, out var item) || item.Path != entry.FullName ||
                !extracted.Add(entry.FullName) || entry.Length < 0 || entry.Length > MaximumSnapshotBytes ||
                (total = checked(total + entry.Length)) > MaximumSnapshotBytes)
                throw new IOException("Unsafe, unexpected or oversized Git archive entry: " + entry.FullName);
            var output = DeploymentPathSafety.RelativeFile(destination, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1); // exact Git blob identity, not a substitute for SHA256 release validation
            hash.AppendData(Encoding.UTF8.GetBytes("blob " + entry.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0"));
            using (var input = entry.Open())
            using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[65536]; long copied = 0; int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    ct.ThrowIfCancellationRequested(); copied += read;
                    if (copied > entry.Length) throw new IOException("Archive byte count mismatch.");
                    hash.AppendData(buffer.AsSpan(0, read)); file.Write(buffer, 0, read);
                }
                if (copied != entry.Length) throw new IOException("Archive byte count mismatch.");
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(item.Blob, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Archive differs from committed Git blob (export filters are not accepted): " + entry.FullName);
        }
        if (extracted.Count != expected.Count) throw new IOException("Git archive omitted committed inputs.");
    }

    // A warm owned workspace is usable only if every non-cache file
    // has the exact committed Git blob identity. SHA256 is collected in the
    // same read and compared after the build; timestamps alone prove nothing.
    private static Dictionary<string, string> CaptureCommittedWorkspace(string work,
        Dictionary<string, GitFile> expected, CancellationToken ct)
    {
        DeploymentPathSafety.Normalize(work);
        if (!Directory.Exists(work)) throw new DirectoryNotFoundException(work);
        var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var buffer = new byte[128 * 1024];
        long readBytes = 0;
        void Visit(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(work, path).Replace('\\', '/');
                var attr = File.GetAttributes(path);
                if (attr.HasFlag(FileAttributes.Directory) && WorkspaceSynchronizer.IsExcludedDirectoryName(Path.GetFileName(path))) continue;
                if (WorkspaceSynchronizer.IsExcluded(relative)) continue;
                if (attr.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked committed workspace input: " + relative);
                if (attr.HasFlag(FileAttributes.Directory)) { Visit(path); continue; }
                if (!expected.TryGetValue(relative, out var item) || item.Path != relative || actual.ContainsKey(relative))
                    throw new IOException("Unexpected committed workspace input: " + relative);
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var length = input.Length;
                if (length < 0 || length > MaximumSnapshotBytes || checked(readBytes + length) > MaximumSnapshotBytes)
                    throw new IOException("Committed workspace inventory exceeds snapshot limit.");
                using var git = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                git.AppendData(Encoding.UTF8.GetBytes("blob " + length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\0"));
                long bytes = 0; int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    ct.ThrowIfCancellationRequested(); bytes += n;
                    git.AppendData(buffer.AsSpan(0, n)); sha.AppendData(buffer.AsSpan(0, n));
                }
                if (bytes != length || !Convert.ToHexString(git.GetHashAndReset()).Equals(item.Blob, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Workspace file differs from committed Git blob: " + relative);
                readBytes += bytes;
                actual.Add(relative, Convert.ToHexString(sha.GetHashAndReset()));
            }
        }
        Visit(work);
        if (actual.Count != expected.Count) throw new IOException("Committed workspace input inventory incomplete.");
        return actual;
    }


    // The existing application ABI requires an actual Git commit in a deployed
    // release manifest. Local build does not assert a deployment identity.
    // The marker deliberately prevents treating local output as an IIS package.
    private static async Task<string> PrepareLocalPublishAsync(ProjectDeploymentRoute route, string repository,
        string dependencyMode, PortfolioDeploymentRequest target, IProgress<string> progress, string appRoot, CancellationToken ct)
    {
        var source = DeploymentPathSafety.Normalize(route.Root);
        var project = DeploymentPathSafety.RelativeFile(source, Path.GetRelativePath(source, route.ProjectFile!));
        var version = PortfolioHttpContractAdapter.ValidateSource(source, project, ct);
        if (version != route.Version) throw new IOException("Selected source version changed; reselect the project.");
        var root = DeploymentPathSafety.RequireApplicationDirectory(Path.Combine(appRoot, "PortfolioLocalPublish"));
        DeploymentPathSafety.RequireSeparate(root, source);
        foreach (var other in new[] { target.HostingRoot, target.DataRoot, target.BackupRoot, repository }
            .Where(x => !string.IsNullOrWhiteSpace(x)))
            DeploymentPathSafety.RequireSeparate(root, other);
        var output = Path.Combine(root, Guid.NewGuid().ToString("N"));
        DeploymentPathSafety.Normalize(output);
        Directory.CreateDirectory(root);
        if (Directory.Exists(output)) throw new IOException("Local publish output collision.");
        Directory.CreateDirectory(output);
        File.WriteAllText(Path.Combine(output, DeploymentService.TechnologyPackageOnlyMarker),
            "LOCAL_PUBLISH_ONLY: no verified Git commit or deployable release identity.");
        var profile = new DeploymentProfile { SourceFolder = source, ApiProjectPath = project,
            ApplicationName = PortfolioDeployment.Site, BuildMode = "Full IIS Deploy", RequiresNode = false,
            DeploymentRepositoryFolder = repository, InstallerCacheFolder = Path.Combine(repository, "Installers"),
            DependencyResolutionMode = dependencyMode };
        var runner = new CommandRunner(); runner.Output += progress.Report;
        var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
        var restoreArgument = "";
        var timer = Stopwatch.StartNew();
        progress.Report("[CONTRACT][LOCAL] Git Verification OFF: selected source, no Git commands, source archive, workspace sync or full source inventory.");
        if (dependencyMode != "Neutral")
        {
            var restore = DeploymentService.PortfolioRestoreArguments(profile) + BuildProperties;
            await runner.RunCheckedAsync(dotnet, restore, source, ct, TimeSpan.FromMinutes(10));
            progress.Report($"[CONTRACT][LOCAL][RESTORE] elapsedMs={timer.ElapsedMilliseconds}");
            restoreArgument = " --no-restore";
        }
        timer.Restart();
        await runner.RunCheckedAsync(dotnet, $"publish \"{project}\" -c Release -o \"{output}\"{restoreArgument} --verbosity minimal" + BuildProperties,
            source, ct, TimeSpan.FromMinutes(15));
        DeploymentPathSafety.RequirePlainTree(output);
        _ = PublishedWebApplication.Inspect(output);
        if (File.Exists(Path.Combine(output, PortfolioHttpContractAdapter.ReleaseManifest)))
            throw new IOException("Unexpected deployment identity in local output. No commit was generated by GWD.");
        // The publish output is an operator-requested artifact, not cleanup scratch.
        File.WriteAllText(Path.Combine(output, ".gwd-local-publish.json"), JsonSerializer.Serialize(new
        {
            status = "LOCAL_PUBLISH_SUCCEEDED_NOT_DEPLOYABLE", version, commit = (string?)null,
            finishedUtc = DateTime.UtcNow, sourceVerification = "NOT_PERFORMED",
            deploymentAuthorized = false
        }));
        progress.Report($"[CONTRACT][LOCAL][PUBLISH] elapsedMs={timer.ElapsedMilliseconds}; SUCCESS: local publish only. IIS/SQL unchanged; commit identity unavailable.");
        return output;
    }

    internal static async Task<string> PrepareAsync(ProjectDeploymentRoute route, string workspaceRoot, string repository,
        string dependencyMode, PortfolioDeploymentRequest target, IProgress<string> progress, CancellationToken ct = default,
        bool backgroundCleanup = true, bool gitVerification = false)
    {
        var appRoot = new AppDataService().Root;
        using var operationLease = await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(appRoot, ct);
        if (route.ProjectFile is null || route.Blocked) throw new IOException("A recognized source contract is required.");
        var source = DeploymentPathSafety.Normalize(route.Root);
        var checkedRoute = ProjectDeploymentRouter.Detect(source, ct);
        if (checkedRoute is not { Blocked: false, ProjectFile: not null } || checkedRoute.AdapterId != PortfolioHttpContractAdapter.ContractId || checkedRoute.Version != route.Version || checkedRoute.SupportsSQLite != route.SupportsSQLite ||
            !string.Equals(checkedRoute.ProjectFile, route.ProjectFile, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Source contract changed. Return to Project Source and reselect the folder.");
        if (!gitVerification)
            return await PrepareLocalPublishAsync(checkedRoute, repository, dependencyMode, target, progress, appRoot, ct);
        var workspace = DeploymentPathSafety.RequireApplicationDirectory(workspaceRoot);
        var repo = DeploymentPathSafety.RequireApplicationDirectory(repository);
        DeploymentPathSafety.RequireSeparate(source, workspace);
        DeploymentPathSafety.RequireSeparate(source, repo);
        foreach (var path in new[] { target.HostingRoot, target.DataRoot, target.BackupRoot })
        {
            DeploymentPathSafety.RequireSeparate(path, workspace);
            DeploymentPathSafety.RequireSeparate(path, repo);
        }
        var total = Stopwatch.StartNew(); var phase = Stopwatch.StartNew();
        var paths = Paths(source, checkedRoute.SupportsSQLite);
        var head = await RequireCleanHeadAsync(source, paths, ct);
        var expected = await ReadTreeAsync(source, head, paths, checkedRoute.SupportsSQLite, ct);
        progress.Report($"[CONTRACT][SOURCE] Exact HEAD {head}; selected committed build inputs={expected.Count}; no npm or unrelated research/archive files. elapsedMs={phase.ElapsedMilliseconds}");
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source.ToUpperInvariant()))).ToLowerInvariant();
        var owner = Path.Combine(workspace, "gwd-contract-workspaces", PortfolioHttpContractAdapter.ContractId, scope);
        var marker = Path.Combine(owner, "owner.txt");
        DeploymentPathSafety.Normalize(owner);
        Directory.CreateDirectory(Path.GetDirectoryName(owner)!);
        // Exclusive parent lease before initialization, even on first creation.
        using var lease = new FileStream(owner + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!Directory.Exists(owner))
        {
            Directory.CreateDirectory(owner);
            File.WriteAllText(marker, source);
        }
        else if (!File.Exists(marker) || !string.Equals(File.ReadAllText(DeploymentPathSafety.Normalize(marker)), source, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Existing adapter workspace has no matching ownership marker; nothing overwritten.");
        var work = Path.Combine(owner, "build");
        var attempt = Path.Combine(owner, "attempts", Guid.NewGuid().ToString("N"));
        var temporary = Path.Combine(attempt, "source-inputs");
        var snapshot = Path.Combine(temporary, "source"); var zip = Path.Combine(temporary, "source.zip");
        var output = Path.Combine(attempt, "publish");
        Dictionary<string, string>? committed = null;
        phase.Restart();
        try
        {
            committed = CaptureCommittedWorkspace(work, expected, ct);
            progress.Report($"[CONTRACT][SOURCE] Exact committed workspace verified: {committed.Count} files; archive/snapshot/sync skipped; elapsedMs={phase.ElapsedMilliseconds}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            progress.Report("[CONTRACT][FALLBACK] Fresh verified Git archive required: " + SecretRedactor.Redact(ex.Message));
        }
        var relativeProject = Path.GetRelativePath(source, checkedRoute.ProjectFile);
        var workProject = Path.Combine(work, relativeProject);
        string version;
        if (committed is null)
        {
            Directory.CreateDirectory(snapshot);
            phase.Restart();
            await GitAsync(source, ct, ["archive", "--format=zip", "--output=" + zip, head, "--", .. paths]);
            ExtractVerifiedArchive(zip, snapshot, expected, ct);
            var snapProject = Path.Combine(snapshot, relativeProject);
            version = PortfolioHttpContractAdapter.ValidateSource(snapshot, snapProject, ct);
            if (version != checkedRoute.Version) throw new IOException("Committed source version differs from preview.");
            progress.Report($"[CONTRACT][SNAPSHOT] {expected.Count} committed blob identities verified; elapsedMs={phase.ElapsedMilliseconds}");
            phase.Restart();
            DeploymentPathSafety.RequireSeparate(snapshot, work);
            DeploymentPathSafety.Normalize(work);
            var sync = WorkspaceSynchronizer.Sync(snapshot, work, progress.Report, ct);
            if (sync.Verified != expected.Count || sync.Mismatch != 0) throw new IOException("Workspace contract inventory mismatch.");
            progress.Report($"[CONTRACT][SYNC] elapsedMs={phase.ElapsedMilliseconds}");
        }
        else version = PortfolioHttpContractAdapter.ValidateSource(work, workProject, ct);
        if (version != checkedRoute.Version) throw new IOException("Committed source version differs from preview.");
        var profile = new DeploymentProfile { SourceFolder = work, ApiProjectPath = workProject,
            ApplicationName = PortfolioDeployment.Site, BuildMode = "Full IIS Deploy", RequiresNode = false,
            DeploymentRepositoryFolder = repo, InstallerCacheFolder = Path.Combine(repo, "Installers"), DependencyResolutionMode = dependencyMode };
        var runner = new CommandRunner(); runner.Output += progress.Report;
        var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
        phase.Restart();
        var sdk = await runner.RunCheckedAsync(dotnet, "--version", work, ct, TimeSpan.FromSeconds(30));
        progress.Report("[CONTRACT][SDK] " + sdk.Output.Trim());
        var restore = DeploymentService.PortfolioRestoreArguments(profile) + BuildProperties;
        await runner.RunCheckedAsync(dotnet, restore, work, ct, TimeSpan.FromMinutes(10));
        progress.Report($"[CONTRACT][RESTORE] elapsedMs={phase.ElapsedMilliseconds}");
        phase.Restart();
        Directory.CreateDirectory(output);
        await runner.RunCheckedAsync(dotnet, $"publish \"{profile.ApiProjectPath}\" -c Release --no-restore -o \"{output}\" -p:SkipClientBuild=true --verbosity minimal" + BuildProperties,
            work, ct, TimeSpan.FromMinutes(15));
        progress.Report($"[CONTRACT][PUBLISH] elapsedMs={phase.ElapsedMilliseconds}");
        // Build must not modify tracked build inputs; final full SHA256 checks
        // independently confirm workspace against the original archive snapshot.
        if (committed is null) WorkspaceSynchronizer.Verify(snapshot, work, progress.Report, ct);
        else
        {
            var final = CaptureCommittedWorkspace(work, expected, ct);
            if (final.Count != committed.Count || committed.Any(x => !final.TryGetValue(x.Key, out var hash) || hash != x.Value))
                throw new IOException("Committed workspace changed during compilation.");
        }
        if (await RequireCleanHeadAsync(source, paths, ct) != head) throw new IOException("Source HEAD changed during preparation.");
        phase.Restart();
        var manifest = new { contract = 2, protocol = "http", serverVersion = version, browserVersion = 348, sqlSchema = 3,
            commit = head, releaseId = version + "-" + head[..12], createdUtc = DateTime.UtcNow.ToString("O"), files = PortfolioHttpContractAdapter.Inventory(output, ct) };
        using (var file = new FileStream(Path.Combine(output, PortfolioHttpContractAdapter.ReleaseManifest), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(file, manifest, new JsonSerializerOptions { WriteIndented = true });
        PortfolioHttpContractAdapter.ValidatePackage(output, ct);
        await PortfolioDeployment.RunAsync(target with { Operation = "Validate", Apply = false, PackageFolder = output }, progress);
        progress.Report($"[CONTRACT][PACKAGE] Verified by embedded adapter; elapsedMs={phase.ElapsedMilliseconds}; preparationTotalMs={total.ElapsedMilliseconds}");
        if (backgroundCleanup && committed is null)
        {
            try
            {
                var entries = expected.Keys.Select(name => PostSuccessArtifactCleanup.Describe(temporary,
                    Path.Combine(snapshot, name.Replace('/', Path.DirectorySeparatorChar)), false)).ToList();
                entries.Add(PostSuccessArtifactCleanup.Describe(temporary, zip, false));
                entries.Add(PostSuccessArtifactCleanup.Describe(temporary, snapshot, true));
                entries.AddRange(Directory.EnumerateDirectories(snapshot, "*", SearchOption.AllDirectories)
                    .Select(path => PostSuccessArtifactCleanup.Describe(temporary, path, true)));
                PostSuccessArtifactCleanup.Enqueue(appRoot, attempt, temporary, "PortfolioTemporary", entries,
                    new[] { source, work, output, target.HostingRoot, target.DataRoot, target.BackupRoot,
                        Path.Combine(repo, "NuGet"), Path.Combine(repo, "Node"), Path.Combine(repo, "Installers") },
                    "", 0);
                progress.Report("[CLEANUP] Pending: consumed Portfolio ZIP/snapshot; verified publish package is protected.");
            }
            catch (Exception ex) { progress.Report("[CLEANUP] Portfolio temporary inputs retained: " + SecretRedactor.Redact(ex.Message)); }
        }
        return output; // retained independent package; no deployment or deletion of other packages
    }
}

public sealed partial class DeploymentService
{
    // Reuse V307's real policy and configuration-aligned restore arguments.
    internal static string PortfolioRestoreArguments(DeploymentProfile profile)
    {
        var paths = GetOfflinePaths(profile);
        Directory.CreateDirectory(paths.NugetPackages);
        var offline = IsOfflineOnly(profile);
        var config = offline ? WriteNugetConfig(profile, offlineOnly: true)
            : NormalizeDependencyMode(profile.DependencyResolutionMode) == "Hybrid" ? WriteNugetConfig(profile, offlineOnly: false) : null;
        return BuildSourceRestoreArguments(profile, paths.NugetPackages, config, offline);
    }
}
