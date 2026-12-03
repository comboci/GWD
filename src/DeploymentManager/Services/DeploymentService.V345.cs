using GenericWeb.DeploymentManager.Models;
using System.Text.Json;
using System.Diagnostics;
using System.Security.Cryptography;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private static string[] CleanupProtectedPaths(DeploymentProfile profile) =>
        new[] { profile.SourceFolder, profile.ApiProjectPath, profile.WorkspaceRoot, profile.DeploymentRepositoryFolder,
            profile.InstallerCacheFolder, profile.HostingRoot, profile.BackupRoot, profile.DatabaseFilePath,
            ProjectStorage.Data(profile), profile.ApplicationBackupRoot, profile.RecoveryBackupRoot, profile.DatabaseBackupRoot,
            profile.DatabaseCreationDirectory, profile.DataProtectionKeyRingPath, profile.ReadyPublishFolder }
        .Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();

    private void RegisterLocalTestCleanup(DeploymentProfile profile, string output)
    {
        if (!profile.BackgroundCleanupAfterSuccess || !profile.AutomaticallyCleanOldTestArtifacts) return;
        try
        {
            var state = Path.Combine(output, ".gwd-local-build.json");
            if (!File.Exists(state)) state = Path.Combine(output, ".smart-deploy-state.json");
            var entries = new[] { PostSuccessArtifactCleanup.Describe(output, state, false) };
            PostSuccessArtifactCleanup.Enqueue(_appData.Root, Path.Combine(_appData.Root, "LocalTestResults"), output,
                "LocalTest", entries, CleanupProtectedPaths(profile), "", profile.TestArtifactRetentionDays);
            _runner.Report("[CLEANUP] Pending: local test report expires after " + profile.TestArtifactRetentionDays + " days.");
        }
        catch (Exception ex) { _runner.Report("[CLEANUP] Local test report retained: " + SecretRedactor.Redact(ex.Message)); }
    }

    private void RegisterSuccessfulStagingCleanup(DeploymentProfile profile, string active)
    {
        if (!profile.BackgroundCleanupAfterSuccess || _v345DisposableStage is null || _v345StageEntries is null) return;
        if (_iisAttempt is not { IsDisposed: false, Resolved: true } || !_iisAttempt.RecoveryMarkersClearedForCleanup())
        {
            _runner.Report("[CLEANUP] Skipped: unresolved recovery markers; staging retained.");
            return;
        }
        try
        {
            PostSuccessArtifactCleanup.Enqueue(_appData.Root, Path.Combine(profile.DeploymentRoot, "Staging"),
                _v345DisposableStage, "ConsumedStaging", _v345StageEntries,
                CleanupProtectedPaths(profile).Append(active).ToArray(), active, 0,
                _iisAttempt.ClearedRecoveryMarkerPathsForCleanup());
            _runner.Report("[CLEANUP] Pending: consumed staging. Backup and retained artifacts are excluded.");
        }
        catch (Exception ex) { _runner.Report("[CLEANUP] Staging retained: " + SecretRedactor.Redact(ex.Message)); }
        finally { _v345DisposableStage = null; _v345StageEntries = null; }
    }

    private sealed record NpmDependencyReceipt(string Key, string InstalledLockHash);

    private static string NpmDependencyKey(DeploymentProfile profile, string client, string toolchain)
    {
        var root = DeploymentPathSafety.Normalize(profile.SourceFolder);
        client = DeploymentPathSafety.Normalize(client);
        if (!DeploymentPathSafety.Contains(root, client))
            throw new IOException("Frontend outside verified source.");
        var lockFiles = new[] { "package-lock.json", "npm-shrinkwrap.json" }
            .Select(name => Path.Combine(client, name)).Where(File.Exists).ToArray();
        if (lockFiles.Length == 0) throw new IOException("A checked-in npm lockfile is required.");
        var paths = lockFiles.Append(Path.Combine(client, "package.json")).ToList();
        for (string? dir = client; dir is not null && DeploymentPathSafety.Contains(root, dir); dir = Path.GetDirectoryName(dir))
        {
            var config = Path.Combine(dir, ".npmrc");
            if (File.Exists(config)) paths.Add(config);
        }
        var userConfig = Environment.GetEnvironmentVariable("NPM_CONFIG_USERCONFIG");
        if (string.IsNullOrWhiteSpace(userConfig))
            userConfig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".npmrc");
        if (File.Exists(userConfig)) paths.Add(userConfig);
        var hashes = paths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .Select(path => new { Path = DeploymentPathSafety.Normalize(path), Hash = HashSingleFile(path) }).ToArray();
        return FastDigest(new { schema = 1, toolchain, mode = NormalizeDependencyMode(profile.DependencyResolutionMode),
            hashes });
    }

    private static string InstalledNpmLock(string client) =>
        DeploymentPathSafety.Normalize(Path.Combine(client, "node_modules", ".package-lock.json"));

    private static string NpmReceiptPath(string client) =>
        DeploymentPathSafety.Normalize(Path.Combine(client, "node_modules", ".gwd-v345-dependency.json"));

    private static bool HasLockedFrontendReceipt(DeploymentProfile profile, string client, string toolchain)
    {
        try
        {
            if (!CheckFrontendDependenciesFast(client).Ok) return false;
            var receipt = NpmReceiptPath(client);
            var installed = InstalledNpmLock(client);
            if (!File.Exists(receipt) || !File.Exists(installed) || new FileInfo(receipt).Length > 8192) return false;
            var evidence = JsonSerializer.Deserialize<NpmDependencyReceipt>(File.ReadAllText(receipt));
            return evidence is not null && evidence.Key == NpmDependencyKey(profile, client, toolchain) &&
                evidence.InstalledLockHash == HashSingleFile(installed) && InstalledNpmPackagesPresent(client, installed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return false; }
    }

    private static bool InstalledNpmPackagesPresent(string client, string installed)
    {
        // A hidden lock alone may survive manual deletion of a package. Check
        // all materialized package paths; optional platform packages absent from
        // the installed lock are not invented. Unknown linked layouts revalidate.
        using var doc = JsonDocument.Parse(SourceMetadata.ReadText(installed, 32 * 1024 * 1024));
        if (!doc.RootElement.TryGetProperty("packages", out var packages) || packages.ValueKind != JsonValueKind.Object)
            return false;
        foreach (var package in packages.EnumerateObject())
        {
            if (package.Name.Length == 0) continue;
            if (!package.Name.StartsWith("node_modules/", StringComparison.Ordinal) ||
                (package.Value.TryGetProperty("link", out var link) && link.ValueKind == JsonValueKind.True))
                return false;
            var folder = DeploymentPathSafety.RelativeFile(client, package.Name);
            if (!File.Exists(Path.Combine(folder, "package.json"))) return false;
        }
        return true;
    }

    private static void WriteNpmDependencyReceipt(DeploymentProfile profile, string client, string toolchain)
    {
        var health = CheckFrontendDependenciesFast(client);
        if (!health.Ok) throw new IOException(health.Detail);
        var installed = InstalledNpmLock(client);
        // Old npm versions which do not create an installed lock cannot justify
        // future skips. The current successful ci still qualifies this invocation.
        if (!File.Exists(installed)) return;
        var path = NpmReceiptPath(client);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new NpmDependencyReceipt(NpmDependencyKey(profile, client, toolchain), HashSingleFile(installed)));
            stream.Flush(true);
        }
        File.Move(temp, path, overwrite: true);
    }

    private async Task<string> FrontendToolchainKeyAsync(string client, string npm, CancellationToken ct)
    {
        var node = EnvironmentService.ResolveExecutable("node.exe", @"C:\Program Files\nodejs\node.exe");
        var nodeVersion = await _runner.RunCheckedAsync(node, "--version", client, ct);
        var npmVersion = await _runner.RunCheckedAsync(npm, "--version", client, ct);
        var settings = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Where(x => x.Key.ToString()!.StartsWith("npm_config_", StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Key.ToString(), StringComparer.OrdinalIgnoreCase)
            .Select(x => new { Name = x.Key.ToString(), Value = x.Value?.ToString() }).ToArray();
        return FastDigest(new { node, npm, nodeVersion = nodeVersion.Output.Trim(), npmVersion = npmVersion.Output.Trim(),
            platform = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, settings,
            nodeEnvironment = Environment.GetEnvironmentVariable("NODE_ENV") });
    }

    private static bool MatchesPreparedNpmInstallation(string client)
    {
        var installed = InstalledNpmLock(client);
        if (!File.Exists(installed) || !CheckFrontendDependenciesFast(client).Ok) return false;
        var shrinkwrap = Path.Combine(client, "npm-shrinkwrap.json");
        var source = File.Exists(shrinkwrap) ? shrinkwrap : Path.Combine(client, "package-lock.json");
        try
        {
            using var wanted = JsonDocument.Parse(SourceMetadata.ReadText(source, 32 * 1024 * 1024));
            using var actual = JsonDocument.Parse(SourceMetadata.ReadText(installed, 32 * 1024 * 1024));
            using var manifest = JsonDocument.Parse(SourceMetadata.ReadText(Path.Combine(client, "package.json"), 1024 * 1024));
            if (!wanted.RootElement.TryGetProperty("packages", out var declared) || declared.ValueKind != JsonValueKind.Object ||
                !declared.TryGetProperty("", out var root) ||
                !actual.RootElement.TryGetProperty("packages", out var present) || present.ValueKind != JsonValueKind.Object) return false;

            static bool SameField(JsonElement left, JsonElement right, string field)
            {
                var hasLeft = left.TryGetProperty(field, out var a);
                return right.TryGetProperty(field, out var b) == hasLeft && (!hasLeft || JsonElement.DeepEquals(a, b));
            }
            foreach (var key in new[] { "dependencies", "devDependencies", "optionalDependencies", "peerDependencies", "workspaces" })
                if (!SameField(manifest.RootElement, root, key)) return false;
            foreach (var package in declared.EnumerateObject())
            {
                if (package.Name == "") continue;
                if (!present.TryGetProperty(package.Name, out var found))
                {
                    if (package.Value.TryGetProperty("optional", out var optional) && optional.ValueKind == JsonValueKind.True) continue;
                    return false;
                }
                if (!found.TryGetProperty("version", out _) ||
                    !new[] { "version", "integrity", "resolved", "link" }.All(key => SameField(found, package.Value, key))) return false;
            }
            return present.EnumerateObject().All(p => declared.TryGetProperty(p.Name, out _)) &&
                InstalledNpmPackagesPresent(client, installed);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
        { return false; }
    }

    private async Task<bool> EnsureLockedFrontendDependenciesAsync(DeploymentProfile profile, string client,
        string npm, string toolchain, BuildPerformanceTrace trace, CancellationToken ct)
    {
        if (trace.Measure("npm cache receipt", () => HasLockedFrontendReceipt(profile, client, toolchain),
            "Lockfile, package settings, installed lock, toolchain and required local commands."))
        {
            trace.AddSkipped("npm ci/install", "Verified compatible locked installation retained.");
            trace.AddSkipped("npm ls", "Actual locked install receipt and required tools match.");
            return false;
        }
        if (!File.Exists(NpmReceiptPath(client)) && MatchesPreparedNpmInstallation(client) &&
            (await CheckFrontendDependenciesAsync(npm, client, ct)).Ok)
        {
            WriteNpmDependencyReceipt(profile, client, toolchain);
            trace.AddSkipped("npm ci/install", "Prepared dependency tree matches the selected lockfile and local build tools.");
            return false;
        }
        var before = NpmDependencyKey(profile, client, toolchain);
        var stale = NpmReceiptPath(client);
        if (File.Exists(stale)) File.Delete(stale);
        await trace.MeasureAsync("npm ci/install", () => RepairFrontendDependenciesAsync(npm, client, profile, ct),
            "Missing or incompatible locked dependency evidence; install once in actual build tree.");
        if (before != NpmDependencyKey(profile, client, toolchain))
            throw new IOException("Frontend lockfile or dependency configuration changed during npm installation.");
        WriteNpmDependencyReceipt(profile, client, toolchain);
        return true;
    }


    private const string WorkspaceOwnerName = ".gwd-workspace-owner.json";
    private sealed record WorkspaceOwner(string SourceRoot);

    private static bool WorkspaceOwnerMatches(string workspace, string source)
    {
        try
        {
            var marker = DeploymentPathSafety.Normalize(Path.Combine(workspace, WorkspaceOwnerName));
            if (File.Exists(marker))
                return new FileInfo(marker).Length <= 8192 &&
                    JsonSerializer.Deserialize<WorkspaceOwner>(File.ReadAllText(marker)) is { } owner &&
                    PathsEqual(owner.SourceRoot, source);
            // New synchronizer receipts establish the source root. V344
            // manifests without identity are not silently adopted.
            var manifest = DeploymentPathSafety.Normalize(Path.Combine(workspace, ".gwd-workspace-manifest.json"));
            if (!File.Exists(manifest) || new FileInfo(manifest).Length > 64L * 1024 * 1024) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            return doc.RootElement.TryGetProperty("SourceRoot", out var value) &&
                value.ValueKind == JsonValueKind.String && PathsEqual(value.GetString()!, source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return false; }
    }

    private static bool IsUnusedWorkspace(string workspace) => !Directory.Exists(workspace) ||
        !Directory.EnumerateFileSystemEntries(workspace).Any(x =>
            !Path.GetFileName(x).Equals(".gwd-workspace.lock", StringComparison.OrdinalIgnoreCase));

    private static string ResolveOwnedWorkspacePath(DeploymentProfile profile, string source)
    {
        var root = DeploymentPathSafety.RequireApplicationDirectory(profile.WorkspaceRoot);
        source = DeploymentPathSafety.Normalize(source);
        DeploymentPathSafety.RequireSeparate(root, source);
        var legacy = DeploymentPathSafety.RelativeFile(root, SanitizeFolderName(profile.ApplicationName));
        if (IsUnusedWorkspace(legacy) || WorkspaceOwnerMatches(legacy, source)) return legacy;
        var key = FastDigest(source.ToUpperInvariant())[..20];
        var scoped = DeploymentPathSafety.RelativeFile(root, SanitizeFolderName(profile.ApplicationName) + "--" + key);
        if (!IsUnusedWorkspace(scoped) && !WorkspaceOwnerMatches(scoped, source))
            throw new IOException("Workspace ownership is unknown. Choose a new workspace root; existing data was not modified.");
        return scoped;
    }

    private static void RequireOrInitializeWorkspaceOwner(string workspace, string source)
    {
        DeploymentPathSafety.Normalize(workspace);
        Directory.CreateDirectory(workspace);
        var marker = DeploymentPathSafety.RelativeFile(workspace, WorkspaceOwnerName);
        if (File.Exists(marker))
        {
            if (!WorkspaceOwnerMatches(workspace, source)) throw new IOException("Workspace owner does not match the selected source.");
            return;
        }
        if (!IsUnusedWorkspace(workspace) && !WorkspaceOwnerMatches(workspace, source))
            throw new IOException("Cannot adopt a workspace of unknown ownership.");
        using var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        JsonSerializer.Serialize(stream, new WorkspaceOwner(DeploymentPathSafety.Normalize(source)));
        stream.Flush(true);
    }

    private sealed record LocalGitEvidence(string? Head, HashSet<string> AuthoredPaths);
    private sealed record LocalCompilerInput(string Path, string Sha256, long LastWriteTicks);
    private sealed record LocalCompilerReceipt(string ConfigurationHash, DateTime FinishedUtc, LocalCompilerInput[] Inputs);

    private async Task<LocalGitEvidence?> ReadLocalGitEvidenceAsync(string root, CancellationToken ct)
    {
        root = DeploymentPathSafety.Normalize(root);
        var dotGit = Path.Combine(root, ".git");
        if (!Directory.Exists(dotGit) && !File.Exists(dotGit))
        {
            _runner.Report("[LOCAL][GIT] No Git metadata at selected canonical root. All non-cache inputs remain protected.");
            return null;
        }
        DeploymentPathSafety.Normalize(dotGit);
        async Task<(int ExitCode, string Output)> RunGit(params string[] args)
        {
            var info = new ProcessStartInfo("git.exe") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
            info.Environment["GIT_NO_LAZY_FETCH"] = "1";
            info.Environment["GIT_TERMINAL_PROMPT"] = "0";
            foreach (var arg in new[] { "--no-optional-locks", "-c", "core.fsmonitor=false", "-C", root }.Concat(args)) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new IOException("Git did not start.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { try { process.Kill(true); } catch { } throw; }
            var output = await stdout;
            _ = await stderr;
            return (process.ExitCode, output);
        }

        async Task<string> Git(params string[] args)
        {
            var result = await RunGit(args);
            if (result.ExitCode != 0) throw new IOException("Git checkout verification failed: " + args[0]);
            return result.Output;
        }
        string top;
        try { top = (await Git("rev-parse", "--show-toplevel")).Trim(); }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is 2 or 3)
        {
            _runner.Report("[SOURCE][GIT] Git unavailable. Commit NOT_VERIFIED.");
            return null;
        }
        if (!PathsEqual(top, root)) throw new IOException("Selected source has mismatched Git metadata.");
        var revision = await RunGit("rev-parse", "--verify", "--quiet", "HEAD^{commit}");
        string? head = null;
        if (revision.ExitCode == 0)
        {
            head = revision.Output.Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(head, @"\A(?:[0-9a-f]{40}|[0-9a-f]{64})\z"))
                throw new IOException("Invalid Git commit identifier.");
        }
        else
        {
            var branch = (await Git("symbolic-ref", "--quiet", "HEAD")).Trim();
            if (revision.ExitCode != 1 || !branch.StartsWith("refs/heads/", StringComparison.Ordinal) ||
                (await RunGit("show-ref", "--verify", "--quiet", branch)).ExitCode != 1)
                throw new IOException("Cannot establish local Git HEAD.");
        }
        var paths = (await Git("ls-files", "-z", "--cached", "--others", "--exclude-standard"))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dirty = (await Git("status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames", "--ignore-submodules=none"))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries).Length;
        _runner.Report($"[SOURCE][GIT] Local base commit={head ?? "(none)"}; working tree changes={dirty}; tracked and untracked paths={paths.Count}.");
        return new(head, paths);
    }

    private static LocalCompilerInput[] CaptureLocalInputs(string root, CancellationToken ct)
    {
        DeploymentPathSafety.Normalize(root);
        var inputs = new List<LocalCompilerInput>();
        foreach (var path in EnumerateFingerprintInputs(root))
        {
            ct.ThrowIfCancellationRequested();
            var before = new FileInfo(path);
            var ticks = before.LastWriteTimeUtc.Ticks;
            var bytes = before.Length;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            before.Refresh();
            if (before.Length != bytes || before.LastWriteTimeUtc.Ticks != ticks)
                throw new IOException("Local input changed during SHA256: " + path);
            inputs.Add(new(Path.GetRelativePath(root, path).Replace('\\', '/'), hash, ticks));
        }
        return inputs.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private bool RequiresForcedLocalBuild(DeploymentProfile profile, string configurationHash, LocalCompilerInput[] inputs)
    {
        try
        {
            var path = DeploymentPathSafety.Normalize(GetPersistentSmartStatePath(profile) + ".inputs.json");
            if (!File.Exists(path) || new FileInfo(path).Length > 64L * 1024 * 1024) return true;
            var previous = JsonSerializer.Deserialize<LocalCompilerReceipt>(File.ReadAllText(path));
            if (previous is null || previous.ConfigurationHash != configurationHash ||
                previous.FinishedUtc > DateTime.UtcNow || previous.Inputs is null) return true;
            var prior = previous.Inputs.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);
            var now = inputs.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);
            if (prior.Keys.Any(x => !now.ContainsKey(x))) return true;
            return inputs.Any(x => (!prior.TryGetValue(x.Path, out var old) || old.Sha256 != x.Sha256) &&
                x.LastWriteTicks <= previous.FinishedUtc.Ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return true; }
    }

    private void WriteLocalCompilerReceipt(DeploymentProfile profile, string configurationHash, LocalCompilerInput[] inputs, DateTime finished)
    {
        var path = DeploymentPathSafety.Normalize(GetPersistentSmartStatePath(profile) + ".inputs.json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new LocalCompilerReceipt(configurationHash, finished, inputs));
            stream.Flush(true);
        }
        File.Move(temp, path, overwrite: true);
    }

    private static void RequireUnchangedLocalInputs(string root, LocalCompilerInput[] before, LocalCompilerInput[] after,
        LocalGitEvidence? gitBefore, LocalGitEvidence? gitAfter, string? output, string? client)
    {
        if ((gitBefore is null) != (gitAfter is null) || gitBefore?.Head != gitAfter?.Head)
            throw new IOException("Git HEAD changed during local compilation.");
        var old = before.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);
        var current = after.ToDictionary(x => x.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var name in old.Keys.Union(current.Keys, StringComparer.OrdinalIgnoreCase))
        {
            if (old.TryGetValue(name, out var a) && current.TryGetValue(name, out var b) && a.Sha256 == b.Sha256) continue;
            var full = DeploymentPathSafety.RelativeFile(root, name);
            // A generated asset must be under the detected frontend output and
            // ignored by Git before AND after build. Never exempt tracked or
            // relevant untracked authored assets. Non-Git sources fail closed.
            var generated = gitBefore is not null && gitAfter is not null &&
                !gitBefore.AuthoredPaths.Contains(name) && !gitAfter.AuthoredPaths.Contains(name) &&
                ((output is not null && DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(output), full)) ||
                (client is not null && name.EndsWith(".tsbuildinfo", StringComparison.OrdinalIgnoreCase) &&
                    DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(client), full)));
            if (!generated) throw new IOException("Authored or unqualified local input changed during compilation: " + name);
        }
    }

    private static bool HasIndependentLocalFrontend(DeploymentProfile profile, string client)
    {
        // Existing fast-update declaration proves only that the backend can
        // survive a frontend-only change. The opposite dependency direction
        // requires its own explicit reviewed declaration and excluded output.
        try
        {
            var relative = Path.GetRelativePath(profile.SourceFolder, client).Replace('\\', '/');
            if (ReadIndependentOutput(profile.SourceFolder, relative) is null) return false;
            using var doc = JsonDocument.Parse(SourceMetadata.ReadText(
                Path.Combine(profile.SourceFolder, "gwd-fast-update.json"), 32768));
            return doc.RootElement.TryGetProperty("frontendIndependentOfBackend", out var independent) &&
                independent.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        { return false; }
    }

    public void RecordOperationToSuccess(TimeSpan elapsed)
    {
        LastPerformanceSnapshot?.RecordOperationToSuccess(elapsed,
            _iisAttempt is { IsDisposed: false } ? _iisAttempt.CaptureStageDurationsForPerformance() : null);
    }

}
