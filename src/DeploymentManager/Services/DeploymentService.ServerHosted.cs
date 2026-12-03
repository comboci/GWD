using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private const string ServerHostedFrontendMode="ServerHosted";

    // Protect server-served resources outside wwwroot as well as binaries.
    // Persistent data and runtime logs for this contract belong outside the publish tree.
    private static string HashServerHostedPayload(string root)
    {
        DeploymentPathSafety.RequirePlainTree(root);
        var mutable=new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "appsettings.json","appsettings.Production.json",
            "gwd-release-integrity.json",".smart-deploy-state.json",
            ".deployment-incomplete",".deployment-success"
        };
        return HashFiles(Directory.EnumerateFiles(root,"*",SearchOption.AllDirectories)
            .Where(file=>!mutable.Contains(Path.GetRelativePath(root,file))),root);
    }

    private static bool IsServerHostedRelease(JsonElement manifest)=>
        manifest.TryGetProperty("frontendMode",out var mode)&&mode.ValueKind==JsonValueKind.String&&
        mode.GetString()==ServerHostedFrontendMode;

    private void WriteServerHostedReleaseManifest(DeploymentProfile profile,string output) => WriteSelectedPublishEvidence(profile, output);

    private void RequireServerHostedIntegrity(string folder,JsonElement manifest)
    {
        string Read(string name)=>manifest.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
        var entry=PublishedWebApplication.Inspect(folder);
        if (!FullSha256Enabled)
        {
            if (!IsServerHostedRelease(manifest) || string.IsNullOrWhiteSpace(Read("releaseId")) ||
                !string.Equals(Read("applicationBinary"), entry.ApplicationBinary, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Published application startup declaration is invalid.");
            return; // optional full payload SHA256 scan is genuinely OFF
        }
        if(!IsServerHostedRelease(manifest)||string.IsNullOrWhiteSpace(Read("releaseId"))||
            !string.Equals(Read("applicationBinary"),entry.ApplicationBinary,StringComparison.OrdinalIgnoreCase)||
            !string.Equals(Read("frontendSha256"),HashDirectory(Path.Combine(folder,"wwwroot")),StringComparison.Ordinal)||
            !string.Equals(Read("apiPayloadSha256"),HashPublishedApiPayload(folder),StringComparison.Ordinal)||
            !string.Equals(Read("serverContentSha256"),HashServerHostedPayload(folder),StringComparison.Ordinal))
            throw new IOException("SERVER_HOSTED_INTEGRITY: Published startup entry or immutable server content does not match the release manifest.");
    }

    private void VerifyServerHostedStagingIfDeclared(string folder,DeploymentProfile profile)
    {
        var file=Path.Combine(folder,"gwd-release-integrity.json");
        if(!File.Exists(file))return;
        using var doc=JsonDocument.Parse(File.ReadAllText(file));
        if(!IsServerHostedRelease(doc.RootElement))return;
        if(profile.RequiresNode||IsStrictUiVersionMode(profile))
            throw new IOException("Server-hosted release conflicts with independent frontend requirements.");
        RequireServerHostedIntegrity(folder,doc.RootElement);
    }
}
