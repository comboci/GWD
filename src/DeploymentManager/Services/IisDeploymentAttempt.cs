using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

// Diagnostic-only occurrence history. Stages below remain the authoritative
// latest recovery state, not the sum or outcome of historical observations.
public sealed record IisStageTiming(string Name, string Status, DateTimeOffset? StartedAtUtc,
    DateTimeOffset? EndedAtUtc, double? ElapsedMilliseconds);

public sealed class IisDeploymentAttempt : IDisposable
{
    private readonly List<FileStream> _locks = new();
    private readonly Action<string> _log;
    private readonly string _journal;
    private readonly string[] _unresolved;
    private readonly string[] _targetKeys;
    private readonly string? _contentRoot;
    private readonly Dictionary<string, string> _inheritedMarkers = new(StringComparer.OrdinalIgnoreCase);
    public bool RequiresFullRedeploy { get; private set; }
    private bool _verifiedRedeploy;
    private bool _runtimeCompletionWithoutHttp;
    private bool _minimalRecoveryCompletionWithoutHttp;
    private readonly bool _allowFullRedeployRecovery;
    public void RequireFullRedeploy()
    {
        AssertOwnership();
        if (!_allowFullRedeployRecovery || MutationStarted || Resolved)
            throw new IOException("Full redeploy recovery requires a fresh deployment lease.");
        RequiresFullRedeploy = true;
        Save();
    }
    public void ConfirmVerifiedRedeploy()
    {
        AssertOwnership();
        if (!RequiresFullRedeploy) return;
        if (!MutationStarted || !_states.TryGetValue("HEALTH", out var health) ||
            !(health == "PASS" || health == "NOT_VERIFIED" && _runtimeCompletionWithoutHttp &&
                _minimalRecoveryCompletionWithoutHttp && FilesChanged && HasCompletedDeploymentStages()) ||
            !_states.TryGetValue("COMMIT", out var commit) || commit != "PASS")
            throw new IOException("Recovery completion requires verified health or explicitly authorized minimal transfer completion.");
        _verifiedRedeploy = true;
    }
    public void RevokeVerifiedRedeploy() => _verifiedRedeploy = false;
    private string ExpectedOwner(string path) => _inheritedMarkers.TryGetValue(path, out var owner) ? owner : Id;
    private readonly Dictionary<string, string> _states = new();
    private readonly Dictionary<string, (long Timestamp, DateTimeOffset Utc)> _starts = new();
    private readonly Dictionary<string, double> _durations = new();
    private readonly List<IisStageTiming> _stageTimings = new();
    private readonly List<string> _observations = new();
    // A resolved journal is not sufficient permission to discard recovery copies:
    // marker deletion can fail or be interrupted after resolution is committed.
    private bool _recoveryMarkersCleared;
    public bool IsDisposed { get; private set; }
    public string Recovery { get; private set; } = "NOT_ATTEMPTED";
    public void Observe(string text) { if (IsDisposed) return; _observations.Add(text); Save(); }
    public void RecordRecovery(string result) { Recovery = result; Save(); }
    public string Id { get; }
    internal bool InheritsRecoveryOwner(string owner)
    {
        AssertOwnership();
        return _inheritedMarkers.Values.Contains(owner, StringComparer.Ordinal);
    }
    // The inherited marker must refer to one complete, matching earlier
    // attempt. No marker is archived or cleared by this qualification.
    internal bool HasOwnedPreTransferInitialRecovery(string initialIntent)
    {
        AssertOwnership();
        if (!RequiresFullRedeploy || MutationStarted || Resolved || _contentRoot is null
            || _inheritedMarkers.Count != _unresolved.Length) return false;
        var owners = _inheritedMarkers.Values.Distinct(StringComparer.Ordinal).ToArray();
        if (owners.Length != 1) return false;
        var path = DeploymentPathSafety.Normalize(Path.Combine(Path.GetDirectoryName(_journal)!, owners[0] + ".json"));
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is < 2 or > 4194304 ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (!root.TryGetProperty("AttemptId", out var owner) || owner.GetString() != owners[0]
            || !root.TryGetProperty("ContentRoot", out var content) ||
                !string.Equals(content.GetString(), _contentRoot, StringComparison.OrdinalIgnoreCase)
            || !root.TryGetProperty("TargetKeys", out var keys) || keys.ValueKind != JsonValueKind.Array
            || !keys.EnumerateArray().Select(x => x.GetString()).Order(StringComparer.Ordinal)
                .SequenceEqual(_targetKeys.Order(StringComparer.Ordinal))) return false;
        return IsPreTransferInitialJournal(root, initialIntent);
    }

    // Admit only an exact child of the fully matched empty initial owner.
    // The hosted operation receipt supplies the child ID, not overwrite authority.
    internal string? FailedInitialStartupRecoveryOwner(string initialIntent, string child, out long siteId)
    {
        siteId = 0;
        if (!Guid.TryParseExact(child, "N", out _) || !HasOwnedPreTransferInitialRecovery(initialIntent))
            return null;
        var owner = _inheritedMarkers.Values.Distinct(StringComparer.Ordinal).Single();
        if (child == owner) return null;
        var path = DeploymentPathSafety.Normalize(Path.Combine(Path.GetDirectoryName(_journal)!, child + ".json"));
        var info = new FileInfo(path);
        if (!info.Exists || info.Length is < 2 or > 4194304 ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (!root.TryGetProperty("AttemptId", out var id) || id.GetString() != child ||
            !root.TryGetProperty("ContentRoot", out var content) ||
            !string.Equals(content.GetString(), _contentRoot, StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty("TargetKeys", out var keys) || keys.ValueKind != JsonValueKind.Array ||
            !keys.EnumerateArray().Select(x => x.GetString()).Order(StringComparer.Ordinal)
                .SequenceEqual(_targetKeys.Order(StringComparer.Ordinal)) ||
            !root.TryGetProperty("InheritedMarkers", out var inherited) || inherited.ValueKind != JsonValueKind.Object)
            return null;
        var recorded = inherited.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString(), StringComparer.OrdinalIgnoreCase);
        if (recorded.Count != _inheritedMarkers.Count ||
            _inheritedMarkers.Any(x => !recorded.TryGetValue(x.Key, out var value) || value != x.Value))
            return null;
        if (!IsFailedInitialStartupJournal(root, out siteId)) return null;
        return owner;
    }

    internal static bool IsFailedInitialStartupJournal(JsonElement root, out long siteId)
    {
        siteId = 0;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("RequiresFullRedeploy", out var recovery) || recovery.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("MutationStarted", out var mutation) || mutation.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("FilesChanged", out var changed) || changed.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("Resolved", out var resolved) || resolved.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("Recovery", out var result) ||
            result.GetString() != "AUTOMATIC_ROLLBACK_OFF / FILES_AND_RECOVERY_EVIDENCE_RETAINED / RETRY_REQUIRED" ||
            !root.TryGetProperty("Stages", out var stages) || stages.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("Observations", out var observations) || observations.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var stage in new[] { "BUILD", "STOP", "FILE_DEPLOY", "CONFIGURE", "START" })
            if (!stages.TryGetProperty(stage, out var value) || value.GetString() != "PASS") return false;
        if (!stages.TryGetProperty("HEALTH", out var health) || health.GetString() != "FAILED" ||
            !stages.TryGetProperty("COMMIT", out var commit) || commit.GetString() != "SKIPPED") return false;
        const string prefix = "INITIAL_EMPTY_RECOVERY_VERIFIED siteId=";
        const string suffix = "; backup policy unchanged";
        var ids = observations.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => x.GetString()!).Where(x => x.StartsWith(prefix, StringComparison.Ordinal) &&
                x.EndsWith(suffix, StringComparison.Ordinal))
            .Select(x => x[prefix.Length..^suffix.Length]).Distinct(StringComparer.Ordinal).ToArray();
        return ids.Length == 1 && long.TryParse(ids[0], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out siteId) && siteId > 0;
    }

    internal static bool IsPreTransferInitialJournal(JsonElement root, string initialIntent)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("MutationStarted", out var mutation) || mutation.ValueKind != JsonValueKind.True
            || !root.TryGetProperty("FilesChanged", out var changed) || changed.ValueKind != JsonValueKind.False
            || !root.TryGetProperty("Resolved", out var resolved) || resolved.ValueKind != JsonValueKind.False
            || !root.TryGetProperty("Stages", out var stages) || stages.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("Observations", out var observations) || observations.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var stage in new[] { "FILE_DEPLOY", "CONFIGURE", "START", "HEALTH", "COMMIT" })
            if (!stages.TryGetProperty(stage, out var value) || value.ValueKind != JsonValueKind.String
                || value.GetString() is not ("PENDING" or "SKIPPED")) return false;
        return observations.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String
            && string.Equals(x.GetString(), initialIntent, StringComparison.OrdinalIgnoreCase));
    }

    private bool _filesChanged;
    public bool FilesChanged
    {
        get => _filesChanged;
        set
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_filesChanged == value) return;
            AssertOwnership();
            _filesChanged = value;
            // Persist the conservative write-ahead state before the caller swaps files.
            // On persistence failure the caller must abort; do not reset this evidence.
            Save();
        }
    }
    public bool MutationStarted { get; private set; }
    public bool Resolved { get; private set; }
    public IisDeploymentAttempt(string lockRoot, string journalRoot, IEnumerable<string> targets, string id, Action<string> log, string? contentRoot = null, string? resolvedRecoveryOwner = null, bool allowFullRedeployRecovery = false)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("Invalid IIS attempt identifier.", nameof(id));
        Id = id; _log = log;
        _allowFullRedeployRecovery = allowFullRedeployRecovery;
        _contentRoot = contentRoot is null ? null : DeploymentPathSafety.Normalize(contentRoot);
        Directory.CreateDirectory(lockRoot);
        Directory.CreateDirectory(journalRoot);
        var keys = targets.Select(x => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(x.ToUpperInvariant())))).Distinct().Order().ToArray();
        _targetKeys = keys;
        var lockPaths = keys.Select(key => Path.Combine(lockRoot, key + ".lock")).ToList();
        var markers = keys.Select(key => Path.Combine(lockRoot, key + ".unresolved")).ToList();
        if (contentRoot is not null)
        {
            // A sibling survives directory swaps and is the same filesystem object for
            // all operators accessing this content root, including a shared UNC target.
            var target = DeploymentPathSafety.RequireExclusiveLocalTarget(contentRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            lockPaths.Add(target + ".gwd.lock");
            markers.Add(target + ".gwd.unresolved");
            // Conservatively serialize the whole filesystem root. Unlike a child
            // sentinel, this lease cannot move when a deployment tree is swapped.
            // Access denied is a failed preflight, never permission to omit the lease.
            var volumeRoot = Path.GetPathRoot(Path.GetFullPath(contentRoot))!;
            lockPaths.Add(Path.Combine(volumeRoot, ".gwd-content.lock"));
            markers.Add(Path.Combine(volumeRoot, ".gwd-content.unresolved"));
        }
        _unresolved = markers.ToArray();
        _journal = Path.Combine(journalRoot, id + ".json");
        try
        {
            // Acquire exclusive leases without truncating the previous owner's
            // diagnostics. An unresolved attempt must not lose its lock evidence
            // merely because another process tried to start deployment.
            foreach (var path in lockPaths)
            {
                DeploymentPathSafety.Normalize(path);
                var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                _locks.Add(lease);
            }
            // Fail closed when marker attributes are unreadable: File.Exists can
            // silently return false for access-denied paths.
            var resolvedMarkers = new List<string>();
            foreach (var path in _unresolved)
            {
                DeploymentPathSafety.Normalize(path);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) { continue; }
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new IOException("IIS_UNRESOLVED_ATTEMPT: unsafe recovery marker; manual inspection required: " + path);
                if (resolvedRecoveryOwner is not null && ReadRecoveryOwner(path) == resolvedRecoveryOwner)
                {
                    resolvedMarkers.Add(path);
                    continue;
                }
                if (allowFullRedeployRecovery && resolvedRecoveryOwner is null)
                {
                    var owner = ReadRecoveryOwner(path);
                    _inheritedMarkers.Add(path, owner);
                    continue;
                }
                throw new IOException("IIS_UNRESOLVED_ATTEMPT: deployment blocked; inspect prior backup, IIS and HTTP before manual resolution. Marker: "
                    + path + "; " + DescribeUnresolvedMarker(path, journalRoot));
            }
            if (resolvedRecoveryOwner is not null && resolvedMarkers.Count > 0)
                RequireResolvedRecoveryTarget(resolvedRecoveryOwner, journalRoot, resolvedMarkers);
            if (_inheritedMarkers.Count > 0)
            {
                // All leases are held before inspecting prior ownership. A
                // volume marker alone never proves this site owns the payload.
                foreach (var owner in _inheritedMarkers.Values.Distinct(StringComparer.Ordinal))
                    RequireMatchingRecoveryJournal(owner, lockRoot, journalRoot);
                RequiresFullRedeploy = true;
            }
            if (contentRoot is not null)
            {
                var target = DeploymentPathSafety.RequireExclusiveLocalTarget(contentRoot);
                DeploymentPathSafety.RequirePlainTree(target);
                // Pre-volume-lease attempts left sibling markers. A parent or child
                // target must not bypass that historical recovery protection.
                // File.Exists silently treats some access errors as "not found":
                // GetAttributes fails closed instead, retaining earlier lock evidence.
                for (var ancestor = target; !string.IsNullOrEmpty(Path.GetDirectoryName(ancestor)); ancestor = Path.GetDirectoryName(ancestor)!)
                    if (!(resolvedRecoveryOwner is not null || _inheritedMarkers.ContainsKey(ancestor + ".gwd.unresolved")) || !_unresolved.Contains(ancestor + ".gwd.unresolved", StringComparer.OrdinalIgnoreCase))
                        RequireNoHistoricalMarker(ancestor + ".gwd.unresolved", journalRoot, "Ancestor", wasEnumerated: false);
                bool targetExists;
                try
                {
                    var targetAttributes = File.GetAttributes(target);
                    if ((targetAttributes & FileAttributes.Directory) == 0)
                        throw new IOException("IIS recovery scan blocked: hosted target is not a directory: " + target);
                    targetExists = true;
                }
                catch (FileNotFoundException) { targetExists = false; }
                catch (DirectoryNotFoundException) { targetExists = false; }
                if (targetExists)
                {
                    // Enumerate files AND directories: a malformed folder with a
                    // recovery-marker name must not escape the historical scan.
                    foreach (var path in Directory.EnumerateFileSystemEntries(target, "*.gwd.unresolved", SearchOption.AllDirectories))
                        RequireNoHistoricalMarker(path, journalRoot, "Nested", wasEnumerated: true);
                }
            }
            // Publish this attempt's lock identity only after all recovery
            // markers have been checked. Existing lock contents are otherwise
            // retained for forensic inspection after a crash/restart.
            foreach (var lease in _locks)
            {
                lease.SetLength(0);
                var owner = Encoding.UTF8.GetBytes($"attempt={Id}; acquiredUtc={DateTime.UtcNow:O}; journal={_journal}");
                lease.Write(owner);
                lease.Flush(flushToDisk: true);
            }
            foreach (var stage in new[] { "PREFLIGHT", "BUILD", "BACKUP", "STOP", "FILE_DEPLOY", "CONFIGURE", "START", "HEALTH", "COMMIT" })
                _states[stage] = "PENDING";
            Save();
        }
        catch { foreach (var item in _locks) item.Dispose(); throw; }
    }
    private static string ReadRecoveryOwner(string path)
    {
        DeploymentPathSafety.Normalize(path);
        var info = new FileInfo(path);
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            info.Length is < 1 or > 128) throw new IOException("Invalid recovery marker length: " + path);
        var owner = File.ReadAllText(path).Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(owner, @"\A[A-Za-z0-9_-]{1,80}\z"))
            throw new IOException("Invalid recovery marker owner: " + path);
        return owner;
    }

    private void RequireMatchingRecoveryJournal(string owner, string lockRoot, string journalRoot)
    {
        var journal = DeploymentPathSafety.Normalize(Path.Combine(journalRoot, owner + ".json"));
        var info = new FileInfo(journal);
        if (!info.Exists || info.Length is < 2 or > 4194304 ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Prior recovery journal unavailable; ownership cannot be established.");
        using var doc = JsonDocument.Parse(File.ReadAllText(journal));
        var root = doc.RootElement;
        if (root.GetProperty("AttemptId").GetString() != owner)
            throw new IOException("Prior recovery journal owner mismatch.");
        if (root.TryGetProperty("TargetKeys", out var keys))
        {
            var prior = keys.EnumerateArray().Select(x => x.GetString()).Order(StringComparer.Ordinal).ToArray();
            if (!prior.SequenceEqual(_targetKeys.Order(StringComparer.Ordinal)) ||
                !string.Equals(root.GetProperty("ContentRoot").GetString(), _contentRoot, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Prior attempt belongs to a different IIS target.");
            return;
        }
        // V292 and earlier did not record target identities in the journal.
        // Require the complete exact site/pool/path marker set (and the
        // physical sibling when supplied), all naming this same prior owner.
        if (_targetKeys.Length != 3 ||
            !root.GetProperty("MutationStarted").GetBoolean() ||
            !_targetKeys.All(key => _inheritedMarkers.TryGetValue(Path.Combine(lockRoot, key + ".unresolved"), out var value) && value == owner) ||
            (_contentRoot is not null && (!_inheritedMarkers.TryGetValue(_contentRoot + ".gwd.unresolved", out var sibling) || sibling != owner)))
            throw new IOException("Legacy recovery ownership is incomplete or ambiguous; no files or markers changed.");
    }

    private void RequireResolvedRecoveryTarget(string owner, string journalRoot, IReadOnlyCollection<string> markers)
    {
        if (_contentRoot is null || !System.Text.RegularExpressions.Regex.IsMatch(owner, @"\A[A-Za-z0-9_-]{1,80}\z"))
            throw new IOException("Resolved recovery target is invalid; recovery markers retained.");
        var journal = DeploymentPathSafety.Normalize(Path.Combine(journalRoot, owner + ".json"));
        var info = new FileInfo(journal);
        if (!info.Exists || info.Length is < 2 or > 4194304 ||
            (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Resolved recovery journal unavailable; recovery markers retained.");
        using var doc = JsonDocument.Parse(File.ReadAllText(journal));
        var root = doc.RootElement;
        if (root.GetProperty("AttemptId").GetString() != owner || !root.GetProperty("Resolved").GetBoolean())
            throw new IOException("Prior attempt is not the selected resolved recovery owner.");
        if (root.TryGetProperty("TargetKeys", out var keys))
        {
            var prior = keys.EnumerateArray().Select(x => x.GetString()).Order(StringComparer.Ordinal).ToArray();
            if (!prior.SequenceEqual(_targetKeys.Order(StringComparer.Ordinal)) ||
                !string.Equals(root.GetProperty("ContentRoot").GetString(), _contentRoot, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Resolved attempt belongs to a different IIS target; recovery markers retained.");
            return;
        }
        // A shared volume marker cannot prove legacy ownership. Match the exact
        // site, pool, and path markers plus the physical sibling under the leases.
        if (root.TryGetProperty("ContentRoot", out _) || _targetKeys.Length != 3 ||
            !root.GetProperty("MutationStarted").GetBoolean() ||
            !_unresolved.Take(_targetKeys.Length).All(path => markers.Contains(path, StringComparer.OrdinalIgnoreCase)) ||
            !markers.Contains(_contentRoot + ".gwd.unresolved", StringComparer.OrdinalIgnoreCase))
            throw new IOException("Legacy resolved recovery ownership is incomplete or ambiguous; recovery markers retained.");
    }

    public void ArchiveVerifiedRecovery(string owner, string journalRoot, string contentRoot)
    {
        AssertOwnership();
        if (!string.Equals(DeploymentPathSafety.Normalize(contentRoot), _contentRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Recovery archive target changed; recovery markers retained.");
        var owned = new List<string>();
        foreach (var path in _unresolved)
        {
            DeploymentPathSafety.Normalize(path);
            FileAttributes attrs;
            try { attrs = File.GetAttributes(path); } catch (FileNotFoundException) { continue; }
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || ReadRecoveryOwner(path) != owner)
                throw new IOException("Unverified recovery marker: " + path);
            owned.Add(path);
        }
        if (owned.Count == 0) throw new IOException("No owned recovery markers; manual review required.");
        RequireResolvedRecoveryTarget(owner, journalRoot, owned);
        var incomplete = Path.Combine(contentRoot, ".deployment-incomplete");
        DeploymentPathSafety.Normalize(incomplete);
        var marker = DeploymentService.ReadIncompletePayloadMarker(contentRoot);
        if (marker is not null)
        {
            // New direct transfers identify their attempt in the payload marker,
            // independently of the resolved attempt's sibling/volume markers.
            if (Guid.TryParseExact(marker, "N", out _) && !string.Equals(marker, owner, StringComparison.Ordinal))
                throw new IOException("Incomplete payload marker belongs to another attempt; recovery markers retained.");
            owned.Add(incomplete);
        }
        Observe("Operator verified prior resolved attempt " + owner + "; archiving markers.");
        foreach (var path in owned.AsEnumerable().Reverse())
            File.Move(path, path + ".reviewed-" + Guid.NewGuid().ToString("N"));
    }

    // Historical ancestor/nested marker inspection is strictly read-only.
    // Missing is accepted only when the path was not returned by enumeration;
    // unreadable, replaced, directory or reparse-point markers block deployment.
    private static void RequireNoHistoricalMarker(string markerPath, string journalRoot, string scope, bool wasEnumerated)
    {
        DeploymentPathSafety.Normalize(markerPath);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(markerPath); }
        catch (FileNotFoundException) when (!wasEnumerated) { return; }
        catch (FileNotFoundException ex)
        {
            throw new IOException(scope + " recovery marker disappeared during inspection; manual review required: " + markerPath, ex);
        }
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException(scope + " recovery marker is a directory or reparse point; manual review required: " + markerPath);
        throw new IOException(scope + " recovery marker blocks deployment: " + markerPath + "; "
            + DescribeUnresolvedMarker(markerPath, journalRoot));
    }

    // Diagnostic-only inspection: marker text is untrusted and never used to
    // authorize deletion, rollback or any IIS mutation.
    internal static string DescribeUnresolvedMarker(string markerPath, string journalRoot)
    {
        try
        {
            var marker = new FileInfo(markerPath);
            if ((marker.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return "marker unsafe; journal state UNVERIFIED";
            var length = marker.Length;
            if (length is < 1 or > 128)
                return "marker owner unreadable/invalid; journal state UNVERIFIED";
            var ownerId = File.ReadAllText(markerPath).Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(ownerId, @"\A[A-Za-z0-9_-]{1,80}\z"))
                return "marker owner invalid; journal state UNVERIFIED";
            var journalPath = Path.Combine(journalRoot, ownerId + ".json");
            if (!File.Exists(journalPath))
                return $"attempt={ownerId}; journal={journalPath}; journal missing; state UNVERIFIED";
            var info = new FileInfo(journalPath);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is < 2 or > 4_194_304)
                return $"attempt={ownerId}; journal={journalPath}; journal unsafe/unreadable; state UNVERIFIED";
            using var doc = JsonDocument.Parse(File.ReadAllText(journalPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return $"attempt={ownerId}; journal={journalPath}; journal root is not an object; state UNVERIFIED; MANUAL_REVIEW_REQUIRED";
            if (!root.TryGetProperty("AttemptId", out var value) ||
                value.ValueKind != JsonValueKind.String ||
                !string.Equals(value.GetString(), ownerId, StringComparison.Ordinal))
                return $"attempt={ownerId}; journal={journalPath}; journal owner mismatch; state UNVERIFIED";
            string Flag(string name) =>
                root.TryGetProperty(name, out var flag) &&
                (flag.ValueKind == JsonValueKind.True || flag.ValueKind == JsonValueKind.False)
                    ? flag.GetBoolean().ToString().ToLowerInvariant() : "unknown";
            var contentRoot = root.TryGetProperty("ContentRoot", out var content) && content.ValueKind == JsonValueKind.String
                ? (content.GetString() ?? "").Replace('\r', ' ').Replace('\n', ' ') : "(unverified)";
            return $"attempt={ownerId}; content_root={contentRoot}; journal={journalPath}; resolved={Flag("Resolved")}; " +
                   $"mutation_started={Flag("MutationStarted")}; files_changed={Flag("FilesChanged")}; MANUAL_REVIEW_REQUIRED";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        {
            return "marker/journal inspection unavailable (" + ex.GetType().Name + "); MANUAL_REVIEW_REQUIRED";
        }
    }

    public void Stage(string stage, string state)
    {
        if (IsDisposed) return;
        var now = Stopwatch.GetTimestamp();
        var utc = DateTimeOffset.UtcNow;
        _states[stage] = state;
        double? elapsed = 0;
        if (state == "RUNNING")
        {
            if (_starts.ContainsKey(stage))
                CompleteStageTiming(stage, "SUPERSEDED_WITHOUT_COMPLETION", now, utc);
            _starts[stage] = (now, utc);
        }
        else
            elapsed = CompleteStageTiming(stage, state, now, utc);
        var display = elapsed?.ToString("F0", System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        var cumulative = _durations.GetValueOrDefault(stage).ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
        _log($"[DEPLOY] attempt={Id}; {stage}={state}; elapsed_ms={display}; measured_cumulative_ms={cumulative}");
        Save();
    }

    private double? CompleteStageTiming(string stage, string state, long now, DateTimeOffset utc)
    {
        DateTimeOffset? startedUtc = null;
        double? elapsed = null;
        if (_starts.Remove(stage, out var started))
        {
            startedUtc = started.Utc;
            elapsed = Stopwatch.GetElapsedTime(started.Timestamp, now).TotalMilliseconds;
        }
        else if (state == "SKIPPED") elapsed = 0;
        // An unmatched terminal observation is not a new timed execution.
        // In particular, rollback must not double-count a completed COMMIT.
        _stageTimings.Add(new(stage, state, startedUtc, utc, elapsed));
        if (elapsed is double measured)
            _durations[stage] = _durations.GetValueOrDefault(stage) + measured;
        return elapsed;
    }
    public void BeginMutation()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        AssertOwnership();
        if (Resolved) throw new IOException("A resolved IIS attempt cannot begin another mutation.");
        if (MutationStarted) return;
        // Write-ahead marker survives application termination, including a partial STOP.
        var createdMarkers = new List<string>();
        try
        {
            foreach (var path in _unresolved)
            {
                DeploymentPathSafety.Normalize(path);
                if (_inheritedMarkers.TryGetValue(path, out var owner))
                {
                    if (ReadRecoveryOwner(path) != owner) throw new IOException("Inherited recovery marker changed.");
                    continue; // Preserve original marker and prior journal through the new build.
                }
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                // Track the marker immediately: even a failed write or flush
                // can leave a newly created file on disk.
                createdMarkers.Add(path);
                stream.Write(Encoding.UTF8.GetBytes(Id));
                stream.Flush(flushToDisk: true);
            }
        }
        catch
        {
            // No IIS mutation has begun. Remove only markers created by this
            // attempt; an interrupted marker creation must not permanently
            // block the next deployment. Keep any marker that cannot be safely
            // removed, so manual recovery remains conservative.
            foreach (var path in createdMarkers)
            {
                try
                {
                    // Only remove the marker if this attempt still owns its content.
                    // A different writer may have replaced it after our CreateNew.
                    if (File.Exists(path) && File.ReadAllText(path) == Id)
                        File.Delete(path);
                }
                catch (Exception ex)
                {
                    // Diagnostics are best-effort. A diagnostics write failure
                    // must not replace the marker-creation error or interrupt
                    // cleanup of the remaining markers.
                    try { InternalDiagnostics.Record(ex, "Remove incomplete IIS mutation marker"); }
                    catch { }
                }
            }
            throw;
        }
        MutationStarted = true;
        // Once marker creation succeeds, a journal failure must retain all
        // markers: the caller may already be about to mutate IIS.
        Save();
    }
    // A rejected read-only preflight has no mutation to recover. Close only
    // this journal after proving that no marker exists; never delete evidence.
    internal bool TryCloseRejectedPreflight()
    {
        if (IsDisposed || Resolved || MutationStarted || FilesChanged ||
            RequiresFullRedeploy || _inheritedMarkers.Count != 0) return false;
        AssertOwnership();
        foreach (var path in _unresolved)
        {
            DeploymentPathSafety.Normalize(path);
            try { _ = File.GetAttributes(path); return false; }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        var previous = Recovery;
        Recovery = "PREFLIGHT_REJECTED / NO_IIS_OR_HOSTED_FILE_MUTATION / NO_ROLLBACK_REQUIRED";
        Resolved = true;
        try { Save(); }
        catch { Resolved = false; Recovery = previous; throw; }
        // A read-only rejection must not authorize artifact/backup cleanup.
        return true;
    }

    public void Resolve()
    {
        AssertOwnership();
        if (RequiresFullRedeploy && !_verifiedRedeploy)
            throw new IOException("Previous incomplete deployment remains unresolved until a new full deployment is verified.");
        foreach (var path in _unresolved)
        {
            DeploymentPathSafety.Normalize(path);
            if (MutationStarted && !Resolved && !File.Exists(path))
                throw new IOException("Recovery marker is missing; automatic resolution blocked: " + path);
            if (File.Exists(path) && File.ReadAllText(path).Trim() != ExpectedOwner(path))
                throw new IOException("Recovery marker belongs to another attempt; it was not removed: " + path);
        }
        // Persist resolution before clearing write-ahead recovery markers.
        // A failed journal write must not remove the protection against a new mutation.
        Resolved = true;
        try { Save(); }
        catch { Resolved = false; throw; }
        // Once the journal is durably resolved, a marker cleanup failure is not a
        // deployment failure: rolling back a healthy release would be unsafe.
        // Retain any undeleted marker to block subsequent deployments until reviewed.
        // Locks stay open until Dispose. Never delete lock files or expire another lease.
        _recoveryMarkersCleared = false;
        var markerCleanupFailed = false;
        foreach (var path in _unresolved)
        {
            try
            {
                if (File.Exists(path) && ReadRecoveryOwner(path) == ExpectedOwner(path))
                    File.Delete(path);
            }
            catch (IOException ex)
            {
                markerCleanupFailed = true;
                RecordMarkerCleanupWarning(path, ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                markerCleanupFailed = true;
                RecordMarkerCleanupWarning(path, ex);
            }
        }
        // Never authorize backup deletion based solely on Resolved=true.
        _recoveryMarkersCleared = !markerCleanupFailed;
    }
    public bool RecoveryMarkersClearedForCleanup()
    {
        if (IsDisposed || !Resolved || !_recoveryMarkersCleared) return false;
        try
        {
            AssertOwnership();
            foreach (var path in _unresolved)
            {
                // A vanished parent is not proof that a recovery marker was cleared.
                var parent = Path.GetDirectoryName(path);
                if (string.IsNullOrWhiteSpace(parent) || !Directory.Exists(parent))
                    return false;
                try
                {
                    _ = File.GetAttributes(path);
                    return false; // A marker still exists.
                }
                catch (FileNotFoundException) { } // Verified absent.
                catch (DirectoryNotFoundException) { return false; }
            }
            return true;
        }
        catch (Exception ex)
        {
            // Cleanup is optional; journal/marker inspection errors retain backups.
            try { InternalDiagnostics.Record(ex, "Verify recovery marker removal before backup cleanup"); }
            catch { }
            return false;
        }
    }
    internal IReadOnlyDictionary<string, double> CaptureStageDurationsForPerformance() =>
        new Dictionary<string, double>(_durations, StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyList<IisStageTiming> CaptureStageTimingsForPerformance() =>
        _stageTimings.Concat(_starts.Select(x => new IisStageTiming(x.Key, "RUNNING",
            x.Value.Utc, null, null))).ToArray();

    internal string[] ClearedRecoveryMarkerPathsForCleanup()
    {
        if (!RecoveryMarkersClearedForCleanup())
            throw new IOException("Current attempt recovery markers are not verified clear.");
        return _unresolved.ToArray();
    }

    private void RecordMarkerCleanupWarning(string path, Exception error)
    {
        try { _log("[IIS] Resolved journal; recovery marker cleanup requires manual review: " + path); }
        catch { }
        try { InternalDiagnostics.Record(error, "Remove resolved IIS recovery marker"); }
        catch { }
    }
    internal void AssertTarget(string site,string pool,string hostingRoot)
    {
        AssertOwnership();
        if(Resolved)throw new IOException("Resolved IIS attempt cannot authorize a target operation.");
        var normalized=DeploymentPathSafety.Normalize(hostingRoot);
        var keys=new[]{"site:"+site,"pool:"+pool,"path:"+normalized}
            .Select(x=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(x.ToUpperInvariant()))));
        if(!string.Equals(_contentRoot,normalized,StringComparison.OrdinalIgnoreCase)||
            !_targetKeys.ToHashSet(StringComparer.Ordinal).SetEquals(keys))
            throw new IOException("IIS target/profile differs from the active deployment lease.");
    }

    private bool HasCompletedDeploymentStages() =>
        new[] { "PREFLIGHT", "BUILD", "STOP", "FILE_DEPLOY", "CONFIGURE", "START" }
            .All(stage => _states.TryGetValue(stage, out var state) && state == "PASS");

    // This is an engine authorization, not a way to relabel failed health.
    internal void AuthorizeUnverifiedRuntimeCompletion() => AuthorizeNoHttpCompletion(minimalRecovery: false);

    // The engine invokes this only after checking the exact current transfer,
    // inherited recovery owner, deployed files, database placement and IIS.
    internal void AuthorizeUnverifiedMinimalRecoveryCompletion() => AuthorizeNoHttpCompletion(minimalRecovery: true);

    private void AuthorizeNoHttpCompletion(bool minimalRecovery)
    {
        AssertOwnership();
        if (Resolved || RequiresFullRedeploy != minimalRecovery || !MutationStarted || !FilesChanged || _contentRoot is null ||
            !HasCompletedDeploymentStages() || !_states.TryGetValue("HEALTH", out var health) || health != "RUNNING")
            throw new IOException("Unverified runtime completion requires a fully completed owned deployment and matching recovery policy.");
        if (minimalRecovery && _inheritedMarkers.Count == 0)
            throw new IOException("Minimal recovery completion requires inherited recovery ownership.");
        _runtimeCompletionWithoutHttp = true;
        _minimalRecoveryCompletionWithoutHttp = minimalRecovery;
        Save();
    }

    internal void RequireCompletionEvidence(string publishFolder)
    {
        AssertOwnership();
        var runtimeComplete = _states.TryGetValue("HEALTH", out var health) &&
            (health == "PASS" || (health == "NOT_VERIFIED" && _runtimeCompletionWithoutHttp &&
                (!RequiresFullRedeploy || _minimalRecoveryCompletionWithoutHttp) && FilesChanged && HasCompletedDeploymentStages()));
        if(Resolved||!MutationStarted||_contentRoot is null||
            !DeploymentPathSafety.Contains(_contentRoot,DeploymentPathSafety.Normalize(publishFolder))||
            !runtimeComplete||
            !_states.TryGetValue("COMMIT",out var commit)||commit!="PASS")
            throw new IOException("Deployment success requires current target ownership, mutation, completed runtime policy and commit stage.");
    }

    public void AssertOwnership()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_locks.Count == 0 || _locks.Any(x => x.SafeFileHandle.IsClosed || x.SafeFileHandle.IsInvalid))
            throw new IOException("Deployment exclusive lease is no longer owned.");
        if (!Resolved)
            foreach (var path in MutationStarted ? _unresolved : _inheritedMarkers.Keys.ToArray())
            {
                DeploymentPathSafety.Normalize(path);
                if (!File.Exists(path) || File.ReadAllText(path).Trim() != ExpectedOwner(path))
                    throw new IOException("Deployment recovery marker ownership is no longer established: " + path);
            }
    }
    private void Save()
    {
        var temporary = _journal + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new { AttemptId = Id, TargetKeys = _targetKeys, ContentRoot = _contentRoot, InheritedMarkers = _inheritedMarkers, RequiresFullRedeploy, RuntimeCompletionWithoutHttp = _runtimeCompletionWithoutHttp, MinimalRecoveryCompletionWithoutHttp = _minimalRecoveryCompletionWithoutHttp, UpdatedUtc = DateTime.UtcNow, MutationStarted, FilesChanged, Resolved, Recovery, Stages = _states, TimingSchemaVersion = 2, DurationMs = _durations, StageTimings = CaptureStageTimingsForPerformance(), Observations = _observations });
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _journal, overwrite: true);
    }
    public void Dispose()
    {
        if (IsDisposed) return;
        try
        {
            foreach (var stage in _states.Keys.ToArray())
            {
                if (_states[stage] is not ("PENDING" or "RUNNING")) continue;
                try { Stage(stage, _states[stage] == "RUNNING" ? "FAILED" : "SKIPPED"); }
                catch (Exception ex) { RecordDisposeFailure(ex); }
            }
        }
        finally
        {
            IsDisposed = true;
            foreach (var item in _locks)
            {
                try { item.Dispose(); }
                catch (Exception ex) { RecordDisposeFailure(ex); }
            }
        }
    }
    private static void RecordDisposeFailure(Exception error)
    {
        // Journal/diagnostic failures during stack unwinding must never replace
        // the primary deployment exception, nor prevent other leases closing.
        try { InternalDiagnostics.Record(error, "Dispose IIS attempt; recovery markers retained"); }
        catch { }
    }
}

