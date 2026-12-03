using GenericWeb.DeploymentManager.Models;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // An administrative receipt is written only after a healthy deployment's
    // journal resolves. Fast Local Test and failed builds never publish receipts.
    private sealed record FastInputEntry(string Path, string Sha256);
    private sealed record FastProof(string IncomingRoot, string CompleteHash, string BackendHash,
        string FrontendDependenciesHash, string ScopeHash, string ToolchainHash, string Version,
        string FrontendRelativePath, string? IndependentOutput);
    private sealed record FastReceipt(int Schema, string StageName, string ScopeHash, FastProof Proof,
        string InventoryHash, string StateHash, string ManifestHash, string SuccessHash);
    private sealed record PendingFastArtifact(string Folder, FastProof Proof, string InventoryHash);
    private PendingFastArtifact? _pendingFastArtifact;
    private bool _fastArtifactReused;
    private bool _fastFullFallback;

    private static string FastDigest<T>(T value) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));

    private static FastInputEntry[] ReadFastInputs(string root, CancellationToken ct)
    {
        var entries = new List<FastInputEntry>();
        foreach (var file in EnumerateFingerprintInputs(root))
        {
            ct.ThrowIfCancellationRequested();
            entries.Add(new(Path.GetRelativePath(root, file).Replace('\\', '/'), HashSingleFile(file)));
        }
        return entries.OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
    }

    private static string FastScope(DeploymentProfile profile) => FastDigest(new
    {
        schema = 1, profile.ApplicationName, profile.ApiProjectPath, profile.SourceFolder,
        profile.SiteName, profile.AppPoolName, profile.HostingRoot, profile.DeploymentLayout,
        profile.TargetMode, profile.TargetHost, profile.HttpPort, profile.HostHeader, profile.IisBindingIp, profile.IisAuthenticationMode, profile.HealthPath,
        profile.TargetFrameworkMajor, profile.RequiresNode, profile.DependencyResolutionMode,
        profile.WorkspaceRoot, profile.DeploymentRepositoryFolder, profile.DeploymentRoot, profile.BackupRoot, profile.PersistentDataRoot, profile.ApplicationBackupRoot,
        profile.RecoveryBackupRoot, profile.DatabaseBackupRoot,
        profile.DatabaseName, profile.SqlInstance, profile.UseWindowsAuthentication, profile.SqlUserName,
        profile.DatabaseMode, profile.DatabaseProvider, profile.ConnectionStringName, profile.ExternalConnectionTarget, profile.DatabaseFilePath,
        profile.DatabaseCreationDirectory, profile.DatabaseCreationPolicy,
        profile.PreserveProductionFiles, profile.PreserveProductionDirectories,
        profile.DataProtectionKeyRingPath, profile.DataProtectionRequiresUserProfile,
        profile.ApiVersionContractMode, profile.UiVersionContractMode, profile.GitSourceVerificationMode
    });

    private static bool CanUseFastArtifact(DeploymentProfile profile) =>
        (profile.BuildMode is "Fast IIS Update" or "Full IIS Deploy") &&
        profile.TargetMode == "Local Server" && profile.DeploymentLayout == "Single Folder" &&
        profile.RequiresNode && IsOfflineOnly(profile);

    // This opt-in is a source-controlled declaration by the application's
    // maintainer. Generic GWD cannot infer that arbitrary MSBuild targets,
    // generators or static-web-assets manifests are independent of frontend code.
    private static string? ReadIndependentOutput(string source, string frontendRelative)
    {
        var path = Path.Combine(source, "gwd-fast-update.json");
        if (!File.Exists(path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (!root.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() != 1 ||
            !root.TryGetProperty("backendIndependentOfFrontend", out var independent) ||
            independent.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("frontendPath", out var frontend) ||
            !string.Equals(frontend.GetString()?.Replace('\\', '/'), frontendRelative, StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty("outputDirectory", out var output)) return null;
        var name = output.GetString();
        // Only generated directories that the existing workspace synchronizer
        // excludes may be cleaned. Never delete authored wwwroot/build paths.
        return name is "dist" or "out" ? name : null;
    }

    private async Task<string> FastToolchainHashAsync(DeploymentProfile profile, string client, CancellationToken ct)
    {
        var dotnet = EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");
        var node = EnvironmentService.ResolveExecutable("node.exe", @"C:\Program Files\nodejs\node.exe");
        var npm = EnvironmentService.ResolveExecutable("npm.cmd", @"C:\Program Files\nodejs\npm.cmd");
        async Task<string> Version(string executable, string directory)
        {
            var result = await _runner.RunAsync(executable, "--version", directory, ct, TimeSpan.FromSeconds(20));
            if (result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.Output))
                throw new IOException("Could not establish build tool version: " + executable);
            return result.Output.Trim();
        }
        var sdk = await Version(dotnet, profile.SourceFolder);
        var nodeVersion = await Version(node, client);
        var npmVersion = await Version(npm, client);
        // Hash, rather than persist or log, environment values. Any difference
        // is conservative: fall back rather than assuming equivalent inputs.
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .Select(x => new { Name = x.Key.ToString(), Value = x.Value?.ToString() })
            .OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
        return FastDigest(new { sdk, nodeVersion, npmVersion, dotnet, node, npm,
            os = Environment.OSVersion.VersionString, architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture,
            environment });
    }

    private async Task<FastProof?> TryCaptureFastProofAsync(DeploymentProfile incoming,
        DeploymentProfile workspace, IReadOnlyDictionary<string, string>? verifiedInputs, CancellationToken ct)
    {
        if (!CanUseFastArtifact(workspace) || verifiedInputs is null || verifiedInputs.Count == 0 ||
            _iisAttempt is not { IsDisposed: false, MutationStarted: false, Resolved: false, RequiresFullRedeploy: false })
        {
            if (workspace.BuildMode == "Fast IIS Update")
            {
                var reasons = new List<string>();
                if (workspace.TargetMode != "Local Server") reasons.Add("target is not Local Server");
                if (workspace.DeploymentLayout != "Single Folder") reasons.Add("layout is not Single Folder");
                if (!workspace.RequiresNode) reasons.Add("Node frontend is not declared");
                if (!IsOfflineOnly(workspace)) reasons.Add("dependency mode is not Offline Only");
                if (verifiedInputs is null || verifiedInputs.Count == 0) reasons.Add("verified source inventory is unavailable");
                if (_iisAttempt is not { IsDisposed: false, MutationStarted: false, Resolved: false, RequiresFullRedeploy: false })
                    reasons.Add("normal owned IIS attempt is unavailable");
                _runner.Report("[FAST][BASELINE] Verified reuse ineligible: " + string.Join("; ", reasons) + ".");
            }
            return null;
        }
        try
        {
            _iisAttempt.AssertOwnership();
            var client = FindClientFolder(workspace) ?? throw new IOException("Expected ClientApp is missing.");
            var frontend = Path.GetRelativePath(workspace.SourceFolder, client).Replace('\\', '/');
            var source = ResolveCanonicalSourceRoot(incoming.SourceFolder, incoming.ApiProjectPath);
            // Sync already hashed both trees and verified the complete source
            // snapshot against the workspace. Reuse that in-memory evidence
            // instead of walking both trees again.
            var inputs = verifiedInputs.Select(x => new FastInputEntry(x.Key, x.Value))
                .OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();
            var version = TryReadSourceVersionFromInventory(workspace,
                inputs.Select(x => Path.Combine(workspace.SourceFolder, x.Path)));
            if (string.IsNullOrWhiteSpace(version) || version.Equals("unknown", StringComparison.OrdinalIgnoreCase))
            {
                _runner.Report("[FAST][FALLBACK] Source release metadata missing, invalid or inconsistent; verified artifact reuse prohibited.");
                return null;
            }
            if (!File.Exists(Path.Combine(client, "package-lock.json")))
            {
                _runner.Report("[FAST][FALLBACK] Required frontend package-lock.json is missing.");
                return null;
            }
            var independent = ReadIndependentOutput(source, frontend);
            bool InFrontend(FastInputEntry x) => x.Path.StartsWith(frontend + "/", StringComparison.OrdinalIgnoreCase);
            bool Dependency(FastInputEntry x) => new[] { "package.json", "package-lock.json", "npm-shrinkwrap.json",
                "pnpm-lock.yaml", "yarn.lock", ".npmrc" }.Contains(Path.GetFileName(x.Path), StringComparer.OrdinalIgnoreCase);
            return new(source, FastDigest(inputs), FastDigest(inputs.Where(x => !InFrontend(x)).ToArray()),
                FastDigest(inputs.Where(x => InFrontend(x) && Dependency(x)).ToArray()), FastScope(workspace),
                await FastToolchainHashAsync(workspace, client, ct), version, frontend, independent);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _runner.Report("[FAST][FALLBACK] Input/toolchain proof unavailable: " + SecretRedactor.Redact(ex.Message));
            return null;
        }
    }

    private string FastReceiptPath(string scope)
    {
        if (!Regex.IsMatch(scope, @"\A[0-9A-F]{64}\z")) throw new IOException("Invalid fast artifact scope.");
        var root = Path.Combine(_appData.Root, "FastBuildBaselines");
        DeploymentPathSafety.Normalize(root);
        return Path.Combine(root, scope + ".json");
    }

    private static string InventoryDigest(Dictionary<string, string> inventory) =>
        FastDigest(inventory.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => new FastInputEntry(x.Key, x.Value)).ToArray());

    private static string OwnedFastStage(DeploymentProfile profile, string name)
    {
        if (!Regex.IsMatch(name, @"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{32}\z", RegexOptions.CultureInvariant))
            throw new IOException("Invalid manager staging identity.");
        var root = DeploymentPathSafety.RequireApplicationDirectory(Path.Combine(profile.DeploymentRoot, "Staging"));
        var result = DeploymentPathSafety.Normalize(Path.Combine(root, name));
        DeploymentPathSafety.RequireSeparate(result, profile.HostingRoot);
        return result;
    }

    private static bool SameFastScope(FastProof previous, FastProof next) =>
        previous.ScopeHash == next.ScopeHash && previous.ToolchainHash == next.ToolchainHash &&
        previous.Version == next.Version &&
        previous.FrontendRelativePath == next.FrontendRelativePath;

    // Pure decision: 0 full, 1 exact artifact, 2 explicit frontend-only.
    private static int ChooseFastPlan(FastProof previous, FastProof next)
    {
        if (!SameFastScope(previous, next)) return 0;
        if (previous.CompleteHash == next.CompleteHash) return 1;
        return previous.BackendHash == next.BackendHash &&
            previous.FrontendDependenciesHash == next.FrontendDependenciesHash &&
            next.IndependentOutput is not null && next.IndependentOutput == previous.IndependentOutput ? 2 : 0;
    }

    private async Task<bool> TryPrepareFastArtifactAsync(DeploymentProfile profile, FastProof proof,
        string output, BuildPerformanceTrace trace, CancellationToken ct)
    {
        try
        {
            var path = FastReceiptPath(proof.ScopeHash);
            if (!File.Exists(path)) { _runner.Report("[FAST][BASELINE] First run: no verified successful artifact receipt."); return false; }
            var info = new FileInfo(DeploymentPathSafety.Normalize(path));
            if (info.Length is < 2 or > 1048576)
            {
                _runner.Report("[FAST][FALLBACK] Artifact receipt size is invalid.");
                return false;
            }
            var receipt = JsonSerializer.Deserialize<FastReceipt>(File.ReadAllText(path));
            if (receipt is null || receipt.Schema != 1 || receipt.ScopeHash != proof.ScopeHash)
            {
                _runner.Report("[FAST][FALLBACK] Artifact receipt schema or scope is invalid.");
                return false;
            }
            var plan = ChooseFastPlan(receipt.Proof, proof);
            if (plan == 0) { _runner.Report("[FAST][PLAN] Backend, dependencies, version, configuration, toolchain or independence proof changed; full publish required."); return false; }
            RequireFastHostedReusePreMutationLease(profile);
            await RequireExclusivePhysicalTargetAsync(profile, ct);
            var hosted = profile.HostingRoot;
            var statePath = Path.Combine(hosted, ".smart-deploy-state.json");
            var manifestPath = Path.Combine(hosted, "gwd-release-integrity.json");
            var successPath = Path.Combine(hosted, ".deployment-success");
            if (!ExistsRegularFile(statePath) || !ExistsRegularFile(manifestPath) || !ExistsRegularFile(successPath) ||
                HashSingleFile(statePath) != receipt.StateHash || HashSingleFile(manifestPath) != receipt.ManifestHash ||
                HashSingleFile(successPath) != receipt.SuccessHash)
                throw new IOException("Last hosted success differs from the verified artifact receipt.");
            var prior = JsonSerializer.Deserialize<SmartDeployState>(File.ReadAllText(statePath))
                ?? throw new IOException("Hosted build state is invalid.");
            if (!prior.DependenciesValidated) throw new IOException("Prior dependency evidence is missing.");
            // The user's compatible-mode setting is not modified: this
            // additional read-only baseline probe always demands strict evidence.
            var strictProbe = profile.SnapshotForHealth();
            strictProbe.ApiVersionContractMode = "Strict";
            strictProbe.UiVersionContractMode = "Strict";
            await RequireHostedBaselineProvenanceAsync(strictProbe, prior, ct);
            var cached = OwnedFastStage(profile, receipt.StageName);
            if (!HasIncompletePayload(cached) || ExistsRegularFile(Path.Combine(cached, ".deployment-success")))
                throw new IOException("Cache is not an isolated staging artifact.");
            var inventory = CaptureRecoveryInventory(cached, ct);
            if (InventoryDigest(inventory) != receipt.InventoryHash ||
                HashSingleFile(Path.Combine(cached, ".smart-deploy-state.json")) != receipt.StateHash ||
                HashSingleFile(Path.Combine(cached, "gwd-release-integrity.json")) != receipt.ManifestHash)
                throw new IOException("Cached artifact bytes differ from successful receipt.");
            var apiHash = HashPublishedApiPayload(cached);
            CopyDirectory(cached, output, ct);
            VerifyRecoveryInventory(output, inventory, ct);
            VerifyRecoveryInventory(cached, inventory, ct);
            File.WriteAllText(Path.Combine(output, ".deployment-incomplete"), DateTime.Now.ToString("O"));

            if (plan == 2)
            {
                var client = FindClientFolder(profile) ?? throw new IOException("Frontend source unavailable.");
                if (FastDigest(ReadFastInputs(profile.SourceFolder, ct)) != proof.CompleteHash)
                    throw new IOException("Verified workspace inputs changed before frontend build.");
                var generated = DeploymentPathSafety.RelativeFile(client, proof.IndependentOutput!);
                DeploymentPathSafety.RequireSeparate(generated, proof.IncomingRoot);
                if (Directory.Exists(generated))
                {
                    DeploymentPathSafety.RequirePlainTree(generated);
                    Directory.Delete(generated, recursive: true); // Declared excluded generated output only.
                }
                var npm = EnvironmentService.ResolveExecutable("npm.cmd", @"C:\Program Files\nodejs\npm.cmd");
                var cache = GetFastCachePaths(profile).NpmCache;
                // Lockfile did not change; still restore the exact declared
                // frontend dependencies from the offline cache, not stale modules.
                await trace.MeasureAsync("Fast frontend dependency verification",
                    () => _runner.RunCheckedAsync(npm, BuildNpmInstallArguments("Offline Only", cache, "ci", false), client, ct),
                    "Exact lockfile restore; backend restore/publish is skipped only under the explicit independence contract.");
                var built = await trace.MeasureAsync("Fast frontend-only build",
                    () => _runner.RunAsync(npm, "run build --loglevel=error", client, ct), "Builds only the independently declared frontend.");
                if (built.ExitCode != 0) ThrowBuildFailure(npm, built);
                if (!Directory.Exists(generated) || !Directory.EnumerateFiles(generated, "*", SearchOption.AllDirectories).Any())
                    throw new IOException("Declared generated frontend output is missing.");
                DeploymentPathSafety.RequirePlainTree(generated);
                // Reject scripts that unexpectedly mutate authored inputs.
                if (FastDigest(ReadFastInputs(profile.SourceFolder, ct)) != proof.CompleteHash)
                    throw new IOException("Frontend build changed non-cache workspace inputs.");
                var wwwroot = Path.Combine(output, "wwwroot");
                DeploymentPathSafety.RequirePlainTree(wwwroot);
                if (Directory.Exists(wwwroot)) Directory.Delete(wwwroot, recursive: true);
                CopyDirectory(generated, wwwroot, ct);
                trace.AddSkipped("dotnet publish", "Independent frontend-only change; verified API payload reused.");
                _runner.Report("[FAST][PLAN] FRONTEND_ONLY");
            }
            else
            {
                trace.AddSkipped("Frontend build", "All synchronized source and toolchain inputs match the last successful artifact.");
                trace.AddSkipped("dotnet restore", "Verified previous publish reused; no compiler invoked.");
                trace.AddSkipped("dotnet publish", "Verified previous publish reused.");
                _runner.Report("[FAST][PLAN] VERIFIED_ARTIFACT_REUSE");
            }

            ct.ThrowIfCancellationRequested();
            if (FastDigest(ReadFastInputs(proof.IncomingRoot, ct)) != proof.CompleteHash)
                throw new IOException("Incoming source changed during fast staging.");
            // Build input evidence and the baseline must still match at the
            // point of sealing the candidate; no changes to the hosted tree.
            await RequireHostedBaselineProvenanceAsync(strictProbe, prior, ct);
            WriteConnectionString(output, profile);
            ReissueReusedReleaseEvidence(profile, output, ct);
            if (!string.Equals(HashPublishedApiPayload(output), apiHash, StringComparison.Ordinal))
                throw new IOException("Reused API bytes changed during staging.");
            var current = ComputeSmartState(profile, HashDirectory(Path.Combine(output, "wwwroot"))) with
            { DependenciesValidated = prior.DependenciesValidated };
            WriteSmartState(output, current);
            var verification = VerifyActivatedDeployment(profile, output);
            if (!verification.Ok) throw new IOException(verification.Detail);
            RequireFastHostedReusePreMutationLease(profile);
            _fastArtifactReused = true;
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _lastPreparedState = null;
            _runner.Report("[FAST][FALLBACK] Verified reuse refused: " + SecretRedactor.Redact(ex.Message));
            return false;
        }
    }

    private void RememberFastArtifactCandidate(DeploymentProfile profile, FastProof proof, string output, CancellationToken ct)
    {
        try
        {
            if (_iisAttempt is not { IsDisposed: false, MutationStarted: false, Resolved: false,
                RequiresFullRedeploy: false } || !CanUseFastArtifact(profile)) return;
            if (FastDigest(ReadFastInputs(proof.IncomingRoot, ct)) != proof.CompleteHash)
                throw new IOException("Incoming source changed during build.");
            var owned = OwnedFastStage(profile, Path.GetFileName(output));
            if (!PathsEqual(owned, output) || !HasIncompletePayload(owned) ||
                !ExistsRegularFile(Path.Combine(owned, "gwd-release-integrity.json")) ||
                !ExistsRegularFile(Path.Combine(owned, ".smart-deploy-state.json"))) return;
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(owned, "gwd-release-integrity.json")));
            if (!manifest.RootElement.TryGetProperty("uiVersionVerified", out var evidence) || evidence.ValueKind != JsonValueKind.True)
            {
                _runner.Report("[FAST][CACHE] Candidate not retained: app-owned gwd-ui-version.json did not establish the matching source release. Compatible mode is not verified reuse evidence.");
                return;
            }
            var state = JsonSerializer.Deserialize<SmartDeployState>(File.ReadAllText(Path.Combine(owned, ".smart-deploy-state.json")));
            if (state is null || !state.DependenciesValidated)
            {
                _runner.Report("[FAST][CACHE] Candidate not retained: successful dependency readiness evidence is missing.");
                return;
            }
            var verified = VerifyActivatedDeployment(profile, owned);
            if (!verified.Ok) return;
            _pendingFastArtifact = new(owned, proof, InventoryDigest(CaptureRecoveryInventory(owned, ct)));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _runner.Report("[FAST][CACHE] Candidate not retained: " + SecretRedactor.Redact(ex.Message));
        }
    }

    private bool ShouldRetainFastArtifact(string staging) =>
        _pendingFastArtifact is { } candidate && PathsEqual(candidate.Folder, staging);

    private void CommitFastArtifactReceipt(DeploymentProfile profile, string hosted)
    {
        var candidate = _pendingFastArtifact;
        _pendingFastArtifact = null;
        if (candidate is null || _iisAttempt is not { IsDisposed: false, Resolved: true } ||
            !_iisAttempt.RecoveryMarkersClearedForCleanup()) return;
        try
        {
            if (!PathsEqual(profile.HostingRoot, hosted) || HasIncompletePayload(hosted)) return;
            var state = Path.Combine(hosted, ".smart-deploy-state.json");
            var manifest = Path.Combine(hosted, "gwd-release-integrity.json");
            var success = Path.Combine(hosted, ".deployment-success");
            if (!ExistsRegularFile(state) || !ExistsRegularFile(manifest) || !ExistsRegularFile(success)) return;
            var stateHash = HashSingleFile(state);
            var manifestHash = HashSingleFile(manifest);
            if (stateHash != HashSingleFile(Path.Combine(candidate.Folder, ".smart-deploy-state.json")) ||
                manifestHash != HashSingleFile(Path.Combine(candidate.Folder, "gwd-release-integrity.json")) ||
                candidate.InventoryHash != InventoryDigest(CaptureRecoveryInventory(candidate.Folder, CancellationToken.None))) return;
            var receipt = new FastReceipt(1, Path.GetFileName(candidate.Folder), candidate.Proof.ScopeHash, candidate.Proof,
                candidate.InventoryHash, stateHash, manifestHash, HashSingleFile(success));
            var path = DeploymentPathSafety.Normalize(FastReceiptPath(receipt.ScopeHash));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            // Replace only our small receipt, never delete an older staging
            // payload automatically in this first version.
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(receipt));
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            _runner.Report("[FAST][CACHE] Baseline committed after verified deployment: " + candidate.Folder +
                "; previous staging candidates retained for explicit reviewed cleanup.");
        }
        catch (Exception ex) { _runner.Report("[FAST][CACHE] Receipt not committed: " + SecretRedactor.Redact(ex.Message)); }
    }
}
