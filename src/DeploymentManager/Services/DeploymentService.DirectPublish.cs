using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // In-memory authority for this exact freshly published release. Never
    // persist a placeholder SmartDeployState or authorize artifact reuse.
    private sealed record DirectSourcePublishProof(string AttemptId, string Stage, string Target,
        string Source, string Project, bool RequiresNode, string ManifestDigest);
    private DirectSourcePublishProof? _directSourcePublishProof;

    private bool CanUseDirectSourcePublish(DeploymentProfile profile, bool directCheckout, DeploymentManagerSettings? protection) =>
        directCheckout && protection is { ExtendedSourceVerification: false, IsReadOnlyFallback: false } &&
        profile.TargetMode == "Local Server" && profile.DeploymentLayout == "Single Folder" &&
        profile.BuildMode is ("Full IIS Deploy" or "Fast IIS Update") &&
        !IsStrictUiVersionMode(profile) &&
        (!ExtendedReleaseEnabled || !string.Equals(profile.ApiVersionContractMode, "Strict", StringComparison.OrdinalIgnoreCase)) &&
        _authorizedInitialTarget is null &&
        _iisAttempt is { IsDisposed: false, Resolved: false, MutationStarted: false, RequiresFullRedeploy: false };

    private static string DirectReleaseManifestDigest(string json) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    private static string ReadDirectReleaseManifest(string folder) =>
        SourceMetadata.ReadText(Path.Combine(folder, "gwd-release-integrity.json"), 1024 * 1024);

    private static string ManifestString(JsonElement manifest, string property) =>
        manifest.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";

    private void RejectForeignDirectState(string folder, bool allowCurrentSmartState = false)
    {
        foreach (var name in new[] { ".smart-deploy-state.json", BrowserReleaseManifest, ClassicReleaseManifest, TechnologyPackageOnlyMarker })
        {
            var path = Path.Combine(folder, name);
            if (!SourceMetadata.OptionalFile(path)) continue;
            if (name == ".smart-deploy-state.json" && allowCurrentSmartState && _lastPreparedState is not null)
            {
                var recorded = JsonSerializer.Deserialize<SmartDeployState>(SourceMetadata.ReadText(path, 1024 * 1024));
                if (recorded == _lastPreparedState) continue;
            }
            throw new IOException("Direct publish contains foreign or incompatible GWD release state: " + name);
        }
        if (allowCurrentSmartState && (_lastPreparedState is null ||
            !SourceMetadata.OptionalFile(Path.Combine(folder, ".smart-deploy-state.json"))))
            throw new IOException("Current extended source state is missing from the produced release.");
    }

    private string SealDirectSourcePublish(DeploymentProfile selection, DeploymentProfile compiled, string stage)
    {
        if (_iisAttempt is not { IsDisposed: false, Resolved: false, MutationStarted: false, RequiresFullRedeploy: false } ||
            _v345CreatedStage is null || !PathsEqual(_v345CreatedStage, stage) || !HasIncompletePayload(stage))
            throw new IOException("Direct publish receipt requires current owned fresh staging.");
        _iisAttempt.AssertTarget(selection.SiteName, selection.AppPoolName, selection.HostingRoot);
        RejectForeignDirectState(stage);
        var json = ReadDirectReleaseManifest(stage);
        using var doc = JsonDocument.Parse(json);
        var manifest = doc.RootElement;
        if (ReadOperationId(manifest) != _iisAttempt.Id ||
            !manifest.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var version) || version != 1 ||
            !PathsEqual(ManifestString(manifest, "sourceRoot"), compiled.SourceFolder) ||
            ManifestString(manifest, "apiProject") != Path.GetRelativePath(compiled.SourceFolder, compiled.ApiProjectPath))
            throw new IOException("Direct publish release metadata does not identify the actual compiled project.");
        // Both attempt receipts must identify the same freshly read and
        // validated manifest; do not independently hash an earlier read.
        var digest = DirectReleaseManifestDigest(json);
        _directSourcePublishProof = new(_iisAttempt.Id, DeploymentPathSafety.Normalize(stage),
            DeploymentPathSafety.Normalize(selection.HostingRoot), DeploymentPathSafety.Normalize(selection.SourceFolder),
            DeploymentPathSafety.Normalize(selection.ApiProjectPath), selection.RequiresNode, digest);
        _iisAttempt.Observe("DIRECT_PUBLISH_SUCCEEDED / EXTENDED_SOURCE_VERIFICATION_NOT_PERFORMED / FAST_ARTIFACT_REUSE_DISABLED");
        _runner.Report("[SOURCE] Extended source fingerprint OFF. Fresh publish receipt recorded; full source provenance is not asserted.");
        return digest;
    }

    private void ValidateDirectPublishDisk(string folder, bool requiresNode, string expectedManifestDigest,
        bool allowCurrentSmartState = false)
        => ValidateDirectPublishDiskCore(folder, requiresNode, expectedManifestDigest, allowCurrentSmartState, null);

    private void ValidateDirectPublishDiskCore(string folder, bool requiresNode, string expectedManifestDigest,
        bool allowCurrentSmartState, string? expectedOperationId)
    {
        RejectForeignDirectState(folder, allowCurrentSmartState);
        var json = ReadDirectReleaseManifest(folder);
        if (!string.Equals(DirectReleaseManifestDigest(json), expectedManifestDigest, StringComparison.Ordinal))
            throw new IOException("Direct publish release manifest differs from the current attempt.");
        using var doc = JsonDocument.Parse(json);
        var manifest = doc.RootElement;
        // The operation and digest checks refer to exactly the same disk
        // observation. Each new validation boundary still reads it afresh.
        if (expectedOperationId is not null &&
            (ManifestString(manifest, "identityKind") != "GwdOperation" ||
             ManifestString(manifest, "operationId") != expectedOperationId))
            throw new IOException("Release receipt does not identify the current publish operation.");
        if (!requiresNode)
        {
            // RequireServerHostedIntegrity performs its own complete startup
            // and plain-tree inspection; a second inspection adds no evidence.
            RequireServerHostedIntegrity(folder, manifest);
            return;
        }
        _ = PublishedWebApplication.Inspect(folder);
        var wwwroot = Path.Combine(folder, "wwwroot");
        if (IsServerHostedRelease(manifest) || !Directory.Exists(wwwroot) ||
            !Directory.EnumerateFiles(wwwroot, "*", SearchOption.AllDirectories).Any() ||
            FullSha256Enabled && (!string.Equals(ManifestString(manifest, "frontendSha256"), HashDirectory(wwwroot), StringComparison.Ordinal) ||
            !string.Equals(ManifestString(manifest, "apiPayloadSha256"), HashPublishedApiPayload(folder), StringComparison.Ordinal)))
            throw new IOException("Direct published API or frontend payload differs from the produced release.");
    }

    // The operation receipt is also needed when source fingerprinting is ON
    // but optional release-byte hashing is OFF. Accept only the exact smart
    // state produced by this invocation, not an arbitrary historical file.
    private void VerifyCurrentOperationPublishDisk(DeploymentProfile profile, string folder)
    {
        if (_operationManifestDigest is not { } digest)
            throw new IOException("Current publish operation receipt is missing.");
        var operation = RequirePublishOperationId();
        ValidateDirectPublishDiskCore(folder, profile.RequiresNode, digest,
            allowCurrentSmartState: Protection.ExtendedSourceVerification, expectedOperationId: operation);
    }

    private void VerifyDirectSourcePublishedPayload(DeploymentProfile profile, string folder, bool intermediate = false)
    {
        if (_directSourcePublishProof is not { } proof ||
            _iisAttempt is not { IsDisposed: false, Resolved: false, RequiresFullRedeploy: false } ||
            proof.AttemptId != _iisAttempt.Id || !PathsEqual(proof.Target, profile.HostingRoot) ||
            !PathsEqual(proof.Source, profile.SourceFolder) || !PathsEqual(proof.Project, profile.ApiProjectPath) ||
            proof.RequiresNode != profile.RequiresNode)
            throw new IOException("Direct published payload is not bound to the current source, target and attempt.");
        _iisAttempt.AssertTarget(profile.SiteName, profile.AppPoolName, profile.HostingRoot);
        var candidate = DeploymentPathSafety.Normalize(folder);
        if (!intermediate && !PathsEqual(candidate, proof.Stage) && !PathsEqual(candidate, proof.Target))
            throw new IOException("Unowned direct publish payload path.");
        if (intermediate)
        {
            var parent = Path.GetDirectoryName(proof.Target);
            if (parent is null || !PathsEqual(Path.GetDirectoryName(candidate)!, parent) ||
                !Path.GetFileName(candidate).StartsWith(Path.GetFileName(proof.Target) + ".gwd-new-", StringComparison.OrdinalIgnoreCase) ||
                !Guid.TryParseExact(Path.GetFileName(candidate)[(Path.GetFileName(proof.Target).Length + ".gwd-new-".Length)..], "N", out _))
                throw new IOException("Intermediate direct publish path is not a current GWD sibling.");
            DeploymentPathSafety.RequireSeparate(candidate, proof.Target);
            DeploymentPathSafety.RequireSeparate(candidate, proof.Stage);
        }
        ValidateDirectPublishDisk(candidate, proof.RequiresNode, proof.ManifestDigest);
    }
}
