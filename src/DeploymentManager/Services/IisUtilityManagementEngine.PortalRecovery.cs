using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

internal sealed partial class IisUtilityManagementEngine
{
    internal sealed record PortalRecoveryReview(string Proof, string Detail, string[] MarkerKeys);
    private sealed record PortalMarker(string Key, string Owner);
    private sealed record PortalRecoveryGroup(string Owner, string Root);

    internal sealed class PortalOperation : IDisposable
    {
        private readonly IisUtilityManagementEngine _engine;
        private readonly List<FileStream> _handles;
        private readonly HashSet<string> _keys;
        private readonly PortalRecoveryReview _review;
        private readonly bool _relocation;
        private bool _disposed;
        internal bool Relocation => _relocation;

        internal PortalOperation(IisUtilityManagementEngine engine, List<FileStream> handles,
            HashSet<string> keys, PortalRecoveryReview review, bool relocation)
        {
            _engine = engine; _handles = handles; _keys = keys; _review = review; _relocation = relocation;
        }

        internal void Require(IisUtilityManagementEngine engine, Snapshot snapshot, bool relocation)
        {
            if (_disposed || !ReferenceEquals(_engine, engine) || relocation != _relocation ||
                _handles.Count == 0 || _handles.Any(h => h.SafeFileHandle.IsClosed || h.SafeFileHandle.IsInvalid))
                throw new IOException("Website Portal operation no longer owns its approved locks.");
            RequireCurrent(snapshot);
            if (!PortalLockKeys(snapshot).All(_keys.Contains))
                throw new IOException("IIS target inventory changed during the portal operation.");
            var current = engine.ReviewPortalRecovery(snapshot, relocation);
            if (current.Proof != _review.Proof || current.MarkerKeys.Any(k => !_keys.Contains(k)))
                throw new IOException("IIS recovery evidence changed after portal review. Re-scan before continuing.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var handle in _handles)
            {
                try { handle.Dispose(); }
                catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Dispose portal operation lock"); } catch { } }
            }
        }
    }

    private static string PortalLockRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "GenericWeb.DeploymentManager", "TargetLocks");

    private string PortalPrivateRoot() => Path.Combine(appRoot, "WebsitePortal");

    // File.Exists/Directory.Exists hide some access failures. An unreadable or
    // malformed object must not be interpreted as missing recovery evidence.
    private static bool PortalPlainExists(string path, bool directory)
    {
        DeploymentPathSafety.Normalize(path);
        try
        {
            var a = File.GetAttributes(path);
            if ((a & FileAttributes.ReparsePoint) != 0 || ((a & FileAttributes.Directory) != 0) != directory)
                throw new IOException("Unsafe recovery evidence: " + path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static byte[] ReadPortalEvidence(string path, int maximum)
    {
        if (!PortalPlainExists(path, false)) throw new IOException("Recovery evidence disappeared: " + path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < 1 || stream.Length > maximum)
            throw new IOException("Recovery evidence has an invalid size: " + path);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("Recovery evidence changed while reading: " + path);
        return bytes;
    }

    private static string? ReadPortalMarker(string path)
    {
        if (!PortalPlainExists(path, false)) return null;
        var owner = new UTF8Encoding(false, true).GetString(ReadPortalEvidence(path, 128)).Trim().TrimStart('\uFEFF');
        if (!PortalRecoveryIsolation.ValidOwner(owner))
            throw new IOException("Recovery marker has an invalid owner: " + path);
        return owner;
    }

    private static PortalMarker[] ReadPortalMarkers()
    {
        var directory = PortalLockRoot();
        if (!PortalPlainExists(directory, true)) return [];
        var result = new List<PortalMarker>();
        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*.unresolved", SearchOption.TopDirectoryOnly))
        {
            if (result.Count >= 300) throw new IOException("Recovery marker inventory exceeds the supported review scope.");
            var key = Path.GetFileNameWithoutExtension(path);
            if (!PortalRecoveryIsolation.ValidKey(key))
                throw new IOException("Recovery marker identity is not a target hash: " + path);
            result.Add(new(key.ToUpperInvariant(), ReadPortalMarker(path) ??
                throw new IOException("Recovery marker disappeared during review: " + path)));
        }
        if (result.Select(m => m.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Count)
            throw new IOException("Ambiguous recovery marker identities.");
        return result.OrderBy(m => m.Key, StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> PortalLockKeys(Snapshot snapshot) =>
        snapshot.Inventory.Sites.Select(s => PortalRecoveryIsolation.Key("site:" + s.Name))
            .Concat(snapshot.Inventory.Pools.Select(p => PortalRecoveryIsolation.Key("pool:" + p)))
            .Append(PortalRecoveryIsolation.Key("site:" + WebsitePortalService.SiteName))
            .Append(PortalRecoveryIsolation.Key("pool:" + WebsitePortalService.PoolName))
            .Append(PortalRecoveryIsolation.PathKey(WebsitePortalService.ContentRoot));

    // The marker name is one SHA256 of site, pool or path. Only an exact
    // three-key match may reconstruct a missing journal's candidate scope.
    // Saved profiles never authorize mutation/recovery of their own target.
    private IEnumerable<PortalRecoveryIsolation.Target> PortalRecoveryTargets(Snapshot snapshot)
    {
        foreach (var site in snapshot.Inventory.Sites)
        {
            if (!site.HasSingleRoot || site.Applications.Length != 1) continue;
            const string prefix = "/ | Pool: ";
            const string separator = " | / => ";
            var app = site.Applications[0];
            if (!app.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var at = app.IndexOf(separator, prefix.Length, StringComparison.Ordinal);
            if (at <= prefix.Length) continue;
            var pool = app[prefix.Length..at];
            var path = app[(at + separator.Length)..];
            if (pool.Contains('|') || path.Contains(" | ", StringComparison.Ordinal) ||
                path.Contains("; ", StringComparison.Ordinal) || !Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(path))) continue;
            if (!snapshot.Inventory.Pools.Contains(pool, StringComparer.OrdinalIgnoreCase)) continue;
            yield return new(site.Name, pool, Environment.ExpandEnvironmentVariables(path));
        }
        var profiles = Path.Combine(appRoot, "Profiles");
        if (!PortalPlainExists(profiles, true)) yield break;
        var files = Directory.EnumerateFileSystemEntries(profiles, "*.json", SearchOption.TopDirectoryOnly).Take(1001).ToArray();
        if (files.Length > 1000) throw new IOException("Too many saved profiles for safe recovery identity review.");
        foreach (var file in files)
        {
            PortalRecoveryIsolation.Target? target = null;
            try
            {
                if (!PortalPlainExists(file, false)) continue;
                var profile = WizardForm.ReadProjectProfileFile(file).Profile;
                if (profile.TargetMode == "Local Server" && new EnvironmentService(runner).IsLocalTarget(profile.TargetHost) &&
                    !string.IsNullOrWhiteSpace(profile.SiteName) && !string.IsNullOrWhiteSpace(profile.AppPoolName) &&
                    Path.IsPathFullyQualified(profile.HostingRoot))
                    target = new(profile.SiteName, profile.AppPoolName, profile.HostingRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidOperationException)
            {
                // Invalid profiles are not candidate ownership evidence.
            }
            if (target is not null) yield return target;
        }
    }

    private static void RequireNoPortalPathMarkers(string root)
    {
        root = DeploymentPathSafety.RequireExclusiveLocalTarget(root);
        for (var current = root; Path.GetDirectoryName(current) is not null; current = Path.GetDirectoryName(current)!)
            if (ReadPortalMarker(current + ".gwd.unresolved") is not null)
                throw new IOException("Recovery evidence intersects a portal directory: " + current);
        if (!PortalPlainExists(root, true)) return;
        var count = 0;
        void Inspect(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++count > 1000) throw new IOException("Portal directory scope is unexpectedly large.");
                var a = File.GetAttributes(entry);
                if ((a & FileAttributes.ReparsePoint) != 0 ||
                    Path.GetFileName(entry).EndsWith(".gwd.unresolved", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(entry).Equals(".gwd-content.unresolved", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Unsafe portal path or nested recovery marker: " + entry);
                if ((a & FileAttributes.Directory) != 0) Inspect(entry);
            }
        }
        Inspect(root);
    }

    // Read-only management path for missing journals. The old lock receipt is
    // a location hint only, not a recovery authorization. Never promote .tmp,
    // copy a journal from another root, or rename/delete a marker here.
    internal string DescribePortalRecoveryEvidence(Snapshot snapshot)
    {
        RequireCurrent(snapshot);
        var markers = ReadPortalMarkers();
        var lines = new List<string>
        {
            "IIS recovery evidence — read-only. Missing journals are not resolved deployments.",
            "No marker, journal, IIS configuration or project data will be changed."
        };
        var targets = markers.Length == 0 ? Array.Empty<PortalRecoveryIsolation.Target>() :
            PortalRecoveryTargets(snapshot).ToArray();
        foreach (var group in markers.GroupBy(m => m.Owner, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var keys = group.Select(m => m.Key).ToArray();
            var journal = Path.Combine(appRoot, "IisAttempts", group.Key + ".json");
            lines.Add("");
            lines.Add("Attempt: " + group.Key);
            lines.Add("Expected journal: " + journal);
            lines.Add("Journal: " + (PortalPlainExists(journal, false) ? "present (requires verification)" : "MISSING"));
            if (PortalPlainExists(journal + ".tmp", false))
                lines.Add("Temporary journal exists; preserve for manual inspection. Never promote automatically.");
            var target = PortalRecoveryIsolation.MatchMissingJournal(keys, targets);
            lines.Add(target is null ? "Exact live/saved local target: not established." :
                "Exact three-key local target: " + target.Site + " / " + target.Pool + " / " + target.Root);
            foreach (var key in keys)
            {
                lines.Add("Marker: " + Path.Combine(PortalLockRoot(), key + ".unresolved"));
                var lockPath = Path.Combine(PortalLockRoot(), key + ".lock");
                try
                {
                    if (!PortalPlainExists(lockPath, false) || new FileInfo(lockPath).Length == 0) continue;
                    var receipt = new UTF8Encoding(false, true).GetString(ReadPortalEvidence(lockPath, 8192));
                    var prefix = "attempt=" + group.Key + "; acquiredUtc=";
                    var at = receipt.IndexOf("; journal=", StringComparison.Ordinal);
                    if (receipt.StartsWith(prefix, StringComparison.Ordinal) && at > prefix.Length)
                    {
                        var hint = receipt[(at + "; journal=".Length)..].Trim();
                        if (Path.IsPathFullyQualified(hint) &&
                            Path.GetFileName(hint).Equals(group.Key + ".json", StringComparison.OrdinalIgnoreCase))
                            lines.Add("Recorded journal location (unverified hint): " + hint);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    lines.Add("Lock receipt is busy or unreadable; preserve it.");
                }
            }
        }
        try { lines.Add("\r\n" + ReviewPortalRecovery(snapshot, relocation: false).Detail); }
        catch (Exception ex) { lines.Add("\r\nPortal isolation not established: " + SecretRedactor.Redact(ex.Message)); }
        lines.Add("\r\nIf a journal is missing, locate the exact original journal/backup or matching managed profile. " +
            "For the owning deployment use Project IIS Target Settings / Review previous deployment; do not remove unresolved markers manually.");
        RequireCurrent(snapshot);
        return string.Join("\r\n", lines);
    }

    internal PortalRecoveryReview ReviewPortalRecovery(Snapshot snapshot, bool relocation)
    {
        RequireCurrent(snapshot);
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(WebsitePortalService.ContentRoot);
        var privateRoot = DeploymentPathSafety.RequireExclusiveLocalTarget(PortalPrivateRoot());
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(root, privateRoot);
        RequireNoPortalPathMarkers(root);
        RequireNoPortalPathMarkers(privateRoot);
        var markers = ReadPortalMarkers();
        if (relocation && markers.Length != 0)
            throw new IOException("Port 80 relocation is blocked by unresolved IIS deployment evidence. No portal files or IIS configuration have been changed. " +
                PendingRecoveryDetails());

        var groups = new List<PortalRecoveryGroup>();
        var evidence = new List<string>();
        var details = new List<string>();
        PortalRecoveryIsolation.Target[]? candidates = null;
        foreach (var group in markers.GroupBy(m => m.Owner, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var keys = group.Select(m => m.Key).Order(StringComparer.Ordinal).ToArray();
            var journal = Path.Combine(appRoot, "IisAttempts", group.Key + ".json");
            string targetRoot;
            string source;
            if (PortalPlainExists(journal, false))
            {
                var bytes = ReadPortalEvidence(journal, 4_194_304);
                using var doc = JsonDocument.Parse(bytes);
                var value = doc.RootElement;
                if (value.ValueKind != JsonValueKind.Object ||
                    value.EnumerateObject().GroupBy(property => property.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                    !value.TryGetProperty("AttemptId", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != group.Key ||
                    !value.TryGetProperty("TargetKeys", out var targetKeys) || targetKeys.ValueKind != JsonValueKind.Array ||
                    targetKeys.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String) ||
                    !PortalRecoveryIsolation.ExactKeys(keys, targetKeys.EnumerateArray().Select(x => x.GetString() ?? "")) ||
                    !value.TryGetProperty("ContentRoot", out var content) || content.ValueKind != JsonValueKind.String)
                    throw new IOException("Recovery journal does not prove a separate target: " + journal);
                targetRoot = content.GetString() ?? "";
                source = "journal " + Convert.ToHexString(SHA256.HashData(bytes));
            }
            else
            {
                candidates ??= PortalRecoveryTargets(snapshot).ToArray();
                var match = PortalRecoveryIsolation.MatchMissingJournal(keys, candidates);
                if (match is null)
                    throw new IOException("Recovery owner cannot be attributed to an exact separate target. Attempt: " + group.Key +
                        "; journal missing: " + journal + "; marker keys: " + string.Join(", ", keys) +
                        ". Restore the original journal from backup or locate the original matching local project profile. " +
                        "A missing journal is not a recovered deployment. No markers were removed.");
                targetRoot = match.Root;
                source = "missing journal; exact three-marker identity matches " + match.Site + " / " + match.Pool;
            }
            // Never authorize an operation touching another website's binding,
            // or an unresolved target which might include portal content/state.
            targetRoot = DeploymentPathSafety.RequireExclusiveLocalTarget(targetRoot);
            PortalRecoveryIsolation.RequireIndependentGroup(keys, targetRoot, WebsitePortalService.SiteName,
                WebsitePortalService.PoolName, root, privateRoot, relocation,
                DeploymentPathSafety.RequireSeparateLocalVolumePaths);
            var sibling = ReadPortalMarker(targetRoot + ".gwd.unresolved");
            if (sibling is not null && sibling != group.Key)
                throw new IOException("The prior target's physical recovery marker has another owner: " + targetRoot);
            groups.Add(new(group.Key, targetRoot));
            evidence.Add(group.Key + "|" + string.Join(",", keys) + "|" + targetRoot + "|" + source + "|" + sibling);
            details.Add("Attempt " + group.Key + ": " + source + "; target " + targetRoot +
                ". Evidence retained; deployment remains UNVERIFIED.");
        }

        // A volume marker can belong to a different target on that volume.
        // Permit it only if the corresponding exact target group is proven.
        // A volume marker alone never proves ownership or independence.
        var volumes = new[] { root, privateRoot }.Select(x => Path.GetPathRoot(x)!)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        foreach (var volume in volumes)
        {
            var owner = ReadPortalMarker(Path.Combine(volume, ".gwd-content.unresolved"));
            if (owner is not null && (relocation || !groups.Any(g => g.Owner == owner &&
                string.Equals(Path.GetPathRoot(g.Root), volume, StringComparison.OrdinalIgnoreCase))))
                throw new IOException("Unattributed or overlapping volume recovery evidence: " + volume + " (attempt " + owner + ").");
            evidence.Add("volume:" + volume + "|" + owner);
        }
        RequireCurrent(snapshot);
        var proof = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", evidence))));
        var detail = details.Count == 0 ? "No blocking recovery evidence in the reviewed portal scope." :
            "Independent portal-only operation; other IIS targets and all recovery evidence are preserved.\r\n" +
            string.Join("\r\n", details);
        return new(proof, detail, markers.Select(m => m.Key).ToArray());
    }

    // The catalog monitor is read-only except for an occasional atomic write
    // of websites.json. Reuse the already captured configuration projection;
    // no second native IIS scanner is started just to publish a heartbeat.
    internal void RequireCatalogNamespace(Snapshot snapshot, long portalId)
    {
        RequireCurrent(snapshot);
        var root = WebsitePortalService.ContentRoot;
        var state = PortalPrivateRoot();
        foreach (var site in snapshot.Inventory.Sites.Where(s => s.Id != portalId))
        foreach (var app in site.Applications)
        {
            const string poolSeparator = " | Pool: ";
            const string pathSeparator = " | ";
            var poolAt = app.IndexOf(poolSeparator, StringComparison.Ordinal);
            var dirsAt = poolAt < 0 ? -1 : app.IndexOf(pathSeparator, poolAt + poolSeparator.Length, StringComparison.Ordinal);
            if (poolAt < 0 || dirsAt < 0)
                throw new IOException("Catalog namespace inventory is ambiguous.");
            foreach (var dir in app[(dirsAt + pathSeparator.Length)..].Split("; ", StringSplitOptions.None))
            {
                const string arrow = " => ";
                var at = dir.IndexOf(arrow, StringComparison.Ordinal);
                if (at <= 0 || !dir.StartsWith("/", StringComparison.Ordinal) ||
                    dir.IndexOf(arrow, at + arrow.Length, StringComparison.Ordinal) >= 0)
                    throw new IOException("Catalog virtual directory identity is ambiguous.");
                var physical = Environment.ExpandEnvironmentVariables(dir[(at + arrow.Length)..]);
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(root, physical);
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(state, physical);
            }
        }
        RequireCurrent(snapshot);
    }

    internal PortalOperation AcquirePortalOperation(Snapshot snapshot, bool relocation, PortalRecoveryReview? reviewed,
        CancellationToken ct)
    {
        // Read-only proof FIRST. No portal directories or assets are created
        // before this review and the exclusive lock/revalidation boundary.
        var initial = ReviewPortalRecovery(snapshot, relocation);
        if (reviewed is not null && reviewed.Proof != initial.Proof)
            throw new IOException("Recovery evidence changed after review. Confirm the new plan.");
        var privateRoot = PortalPrivateRoot();
        var contentRoot = WebsitePortalService.ContentRoot;
        var keys = PortalLockKeys(snapshot).Append(PortalRecoveryIsolation.PathKey(privateRoot))
            .Concat(initial.MarkerKeys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var handles = new List<FileStream>();
        try
        {
            var lockRoot = DeploymentPathSafety.Normalize(PortalLockRoot());
            Directory.CreateDirectory(lockRoot);
            void Lock(string path)
            {
                ct.ThrowIfCancellationRequested();
                handles.Add(new FileStream(DeploymentPathSafety.Normalize(path), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None));
            }
            foreach (var key in keys.Order(StringComparer.Ordinal))
                Lock(Path.Combine(lockRoot, key + ".lock"));
            foreach (var directory in new[] { contentRoot, privateRoot }.Order(StringComparer.OrdinalIgnoreCase))
                Lock(directory + ".gwd.lock");
            foreach (var volume in new[] { contentRoot, privateRoot }.Select(x => Path.GetPathRoot(x)!)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
                Lock(Path.Combine(volume, ".gwd-content.lock"));
            var lease = new PortalOperation(this, handles, keys, initial, relocation);
            lease.Require(this, snapshot, relocation);
            runner.Report("[PORTAL] " + initial.Detail);
            return lease;
        }
        catch
        {
            foreach (var handle in handles) { try { handle.Dispose(); } catch { } }
            throw;
        }
    }
}
