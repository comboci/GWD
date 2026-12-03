using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private DeploymentManagerSettings? _attemptProtection;
    private DeploymentManagerSettings? _buildProtection;
    private DeploymentManagerSettings Protection => _iisAttempt is { IsDisposed: false } && _attemptProtection is not null
        ? _attemptProtection : _buildProtection ?? ReadProtection();
    public bool KeepPreviousDeploymentEnabled => Protection.KeepPreviousDeployment;
    private bool AutomaticRollbackEnabled => Protection.AutomaticRollback;
    private bool FullSha256Enabled => Protection.FullSha256Verification;
    private bool ExtendedReleaseEnabled => Protection.ExtendedReleaseVerification;

    private string PackageFileProof(string file) => FullSha256Enabled
        ? WorkspaceSynchronizer.Hash(file) : "SIZE:" + new FileInfo(file).Length.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private bool MatchesPackageFile(string file, string expected)
    {
        DeploymentPathSafety.Normalize(file);
        if (!ExistsRegularFile(file)) return false;
        if (expected.StartsWith("SIZE:", StringComparison.Ordinal))
            return long.TryParse(expected.AsSpan(5), out var length) && new FileInfo(file).Length == length;
        // A declared legacy hash must remain valid even if the current
        // operation chooses size-only receipts for newly generated packages.
        // OFF does not turn malformed or already-declared evidence into PASS.
        return expected.Length == 64 && expected.All(Uri.IsHexDigit) &&
            string.Equals(WorkspaceSynchronizer.Hash(file), expected, StringComparison.OrdinalIgnoreCase);
    }

    private void VerifyExtendedSourceInputs(string root, IReadOnlyDictionary<string, string>? expected, CancellationToken ct)
    {
        if (expected is null) return;
        var current = WorkspaceSynchronizer.Scan(root, ct, _runner.Report, "Extended source verification after build");
        if (current.Count != expected.Count || current.Any(x => !expected.TryGetValue(x.Key, out var hash) || hash != x.Value))
            throw new IOException("Selected source changed during the build; Extended Source Verification rejected the output.");
    }

    private DeploymentManagerSettings ReadProtection()
    {
        var saved = _appData.GetSettings();
        if (saved.IsReadOnlyFallback) throw new IOException("Protection settings are unreadable; operation was not started.");
        if (saved.SourceSnapshot && saved.StableWorkspaceSync)
            throw new IOException("Choose either Source Snapshot or Stable Workspace Sync in Software Settings.");
        return new()
        {
            GitVerification = saved.GitVerification, RemoteVersionCheck = saved.RemoteVersionCheck,
            ExtendedSourceVerification = saved.ExtendedSourceVerification, StableWorkspaceSync = saved.StableWorkspaceSync,
            SourceSnapshot = saved.SourceSnapshot, FullSha256Verification = saved.FullSha256Verification,
            ExtendedReleaseVerification = saved.ExtendedReleaseVerification, KeepPreviousDeployment = saved.KeepPreviousDeployment,
            AutomaticRollback = saved.AutomaticRollback, AdvancedHealthCheck = saved.AdvancedHealthCheck,
            AutomaticRecoveryBackup = saved.AutomaticRecoveryBackup
        };
    }

    private DeploymentProfile CreateSourceSnapshot(DeploymentProfile selected, CancellationToken ct)
    {
        var source = DeploymentPathSafety.Normalize(selected.SourceFolder);
        var root = DeploymentPathSafety.Normalize(Path.Combine(_appData.Root, "SourceSnapshots", Guid.NewGuid().ToString("N"), "source"));
        DeploymentPathSafety.RequireSeparate(source, root);
        foreach (var path in new[] { selected.HostingRoot, selected.DeploymentRepositoryFolder, selected.DatabaseFilePath, ProjectStorage.Data(selected),
            selected.ApplicationBackupRoot, selected.RecoveryBackupRoot, selected.DatabaseBackupRoot }
            .Where(x => !string.IsNullOrWhiteSpace(x))) DeploymentPathSafety.RequireSeparate(root, path);
        var container = Path.GetDirectoryName(root)!;
        if (Directory.Exists(container)) throw new IOException("Snapshot directory already exists.");
        Directory.CreateDirectory(container);
        var artifact = OwnBuildArtifact(selected, container, "SourceSnapshot");
        void Copy(string from, string to)
        {
            ct.ThrowIfCancellationRequested();
            DeploymentPathSafety.Normalize(from);
            Directory.CreateDirectory(to);
            RecordArtifactPath(artifact, to, true);
            foreach (var file in Directory.EnumerateFiles(from))
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(source, file);
                if (WorkspaceSynchronizer.IsExcluded(relative)) continue;
                DeploymentPathSafety.Normalize(file);
                var destination = DeploymentPathSafety.RelativeFile(root, relative);
                File.Copy(file, destination, overwrite: false);
                RecordArtifactPath(artifact, destination, false);
            }
            foreach (var child in Directory.EnumerateDirectories(from))
            {
                if (WorkspaceSynchronizer.IsExcludedDirectoryName(Path.GetFileName(child))) continue;
                Copy(child, DeploymentPathSafety.RelativeFile(root, Path.GetRelativePath(source, child)));
            }
        }
        var inputs = Protection.ExtendedSourceVerification
            ? WorkspaceSynchronizer.Scan(source, ct, _runner.Report, "Selected source before snapshot") : null;
        Copy(source, root);
        VerifyExtendedSourceInputs(source, inputs, ct);
        VerifyExtendedSourceInputs(root, inputs, ct);
        var copy = JsonSerializer.Deserialize<DeploymentProfile>(JsonSerializer.Serialize(selected))
            ?? throw new IOException("Could not capture source snapshot settings.");
        copy.SourceFolder = root;
        if (!string.IsNullOrWhiteSpace(selected.ApiProjectPath))
            copy.ApiProjectPath = DeploymentPathSafety.RelativeFile(root, Path.GetRelativePath(source, selected.ApiProjectPath));
        copy.GitSourceVerificationMode = "Off"; // optional Git verification applies to selected source before copying
        copy.SqlPassword = selected.SqlPassword;
        copy.SqlCredentialConfigured = selected.SqlCredentialConfigured;
        copy.RemotePassword = selected.RemotePassword;
        _sql.Connections.ShareSession(selected, copy);
        _runner.Report("[SOURCE SNAPSHOT] Explicitly enabled; isolated source retained at " + root);
        return copy;
    }

    private async Task CheckRemoteVersionAsync(DeploymentProfile profile, CancellationToken ct)
    {
        if (!Protection.RemoteVersionCheck) return;
        if (_authorizedInitialTarget is not null) { _runner.Report("[REMOTE VERSION] New target; no previous runtime version exists."); return; }
        var local = profile.TargetMode == "Local Server";
        var host = local ? IisEndpoint.LocalHost(profile) : string.IsNullOrWhiteSpace(profile.HostHeader) ? profile.TargetHost : profile.HostHeader;
        var path = "/" + (profile.HealthPath ?? "").TrimStart('/');
        var url = $"http://{host}:{profile.HttpPort}{path}";
        using var http = local ? IisEndpoint.LocalClient(profile, TimeSpan.FromSeconds(15)) :
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
        http.MaxResponseContentBufferSize = 65536;
        using var response = await http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct);
        if (json.Length > 65536) throw new IOException("Remote version response exceeds the supported size.");
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("version", out var observed) || observed.ValueKind != JsonValueKind.String)
            throw new IOException("Remote Version Check is enabled, but the selected endpoint declares no version.");
        var expected = TryReadSourceVersion(profile);
        var actual = observed.GetString() ?? "";
        static Version? NumericVersion(string label)
        {
            var number = label.Trim().TrimStart('v', 'V');
            if (int.TryParse(number, out var major) && major >= 0) return new Version(major, 0, 0, 0);
            return Version.TryParse(number, out var parsed)
                ? new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0)) : null;
        }
        if (!ReleaseVersionContract.Matches(expected, actual))
        {
            var remote = NumericVersion(actual);
            var incoming = NumericVersion(expected);
            if (remote is null || incoming is null)
                throw new IOException("Remote Version Check could not compare the selected source and installed application versions.");
            if (remote > incoming) throw new IOException("Remote Version Check blocked a downgrade from " + actual + " to " + expected + ".");
        }
        _runner.Report("[REMOTE VERSION] Observed " + actual + "; selected source " + expected + ". No source or server settings were changed.");
    }
}
