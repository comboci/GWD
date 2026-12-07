using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private void WriteSelectedPublishEvidence(DeploymentProfile profile, string output,
        string? frontendOutput = null, bool projectOwnsFrontend = false)
    {
        var application = PublishedWebApplication.Inspect(output);
        var operation = RequirePublishOperationId();
        var sourceVersion = ExtendedReleaseEnabled ? TryReadSourceVersion(profile) : "unknown";
        var evidence = new Dictionary<string, object?>
        {
            ["schemaVersion"] = 1, ["operationId"] = operation,
            ["identityKind"] = "GwdOperation", ["sourceRoot"] = Path.GetFullPath(profile.SourceFolder),
            ["apiProject"] = Path.GetRelativePath(profile.SourceFolder, profile.ApiProjectPath),
            ["applicationBinary"] = application.ApplicationBinary, ["sourceVersion"] = sourceVersion,
            ["sha256Verification"] = FullSha256Enabled ? "PERFORMED" : "NOT_PERFORMED",
            ["releaseVerification"] = ExtendedReleaseEnabled ? "ENABLED" : "NOT_PERFORMED",
            ["uiVersionVerified"] = false, ["verifiedAtUtc"] = DateTime.UtcNow
        };
        // This is a separate artifact-only observation, never a substitute
        // for full-source provenance or optional live release verification.
        if (LastPerformanceSnapshot?.ArtifactEvidence is { } artifact)
            evidence["artifactIdentity"] = artifact;
        var wwwroot = Path.Combine(output, "wwwroot");
        if (profile.RequiresNode)
        {
            if (frontendOutput is null || !Directory.Exists(wwwroot) || !Directory.EnumerateFiles(wwwroot, "*", SearchOption.AllDirectories).Any())
                throw new IOException("Fresh frontend publish output is missing.");
            evidence["frontend"] = Path.GetRelativePath(profile.SourceFolder,
                FindClientFolder(profile) ?? throw new IOException("Associated frontend source is missing."));
            if (FullSha256Enabled && !projectOwnsFrontend && HashDirectory(wwwroot) != HashDirectory(frontendOutput))
                throw new IOException("Staged frontend differs from the current frontend build.");
            if (ExtendedReleaseEnabled)
            {
                var versionFile = Path.Combine(wwwroot, "gwd-ui-version.json");
                var available = SourceMetadata.OptionalFile(versionFile);
                if (!available && IsStrictUiVersionMode(profile)) throw new IOException("Strict UI verification requires an application-owned version file.");
                if (available)
                {
                    using var version = JsonDocument.Parse(SourceMetadata.ReadText(versionFile, 65536));
                    if (!version.RootElement.TryGetProperty("version", out var declared) || declared.ValueKind != JsonValueKind.String ||
                        string.IsNullOrWhiteSpace(declared.GetString())) throw new IOException("Application-owned UI version is invalid.");
                    var known = !string.IsNullOrWhiteSpace(sourceVersion) && sourceVersion != "unknown";
                    if (known && !ReleaseVersionContract.Matches(sourceVersion, declared.GetString()!))
                        throw new IOException("Published UI version does not match the declared source version.");
                    if (!known && IsStrictUiVersionMode(profile)) throw new IOException("Strict release verification requires an application-owned source version.");
                    evidence["uiVersionVerified"] = known;
                }
            }
            if (Protection.AdvancedHealthCheck && ExtendedReleaseEnabled)
                File.WriteAllText(Path.Combine(wwwroot, "gwd-frontend-release.json"), JsonSerializer.Serialize(new
                { schemaVersion = 1, operationId = operation, identityKind = "GwdOperation", sourceVersion }));
        }
        else evidence["frontendMode"] = ServerHostedFrontendMode;
        if (FullSha256Enabled)
        {
            evidence["frontendSha256"] = HashDirectory(wwwroot);
            evidence["apiPayloadSha256"] = HashPublishedApiPayload(output);
            if (!profile.RequiresNode) evidence["serverContentSha256"] = HashServerHostedPayload(output);
        }
        File.WriteAllText(Path.Combine(output, "gwd-release-integrity.json"),
            JsonSerializer.Serialize(evidence, new JsonSerializerOptions { WriteIndented = true }));
        _runner.Report("[PROTECTION] Full SHA256=" + (FullSha256Enabled ? "ON" : "OFF") +
            "; Extended Release Verification=" + (ExtendedReleaseEnabled ? "ON" : "OFF") + ". Ownership receipt identifies the current GWD operation.");
    }
}
