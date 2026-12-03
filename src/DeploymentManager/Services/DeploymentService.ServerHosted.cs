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

    private void WriteServerHostedReleaseManifest(DeploymentProfile profile,string output)
    {
        if(profile.RequiresNode)throw new InvalidOperationException("Independent frontend cannot use the server-hosted integrity contract.");
        if(IsStrictUiVersionMode(profile))
            throw new InvalidOperationException("Strict independent UI identity requires an app-owned independent frontend contract.");
        var published=PublishedWebApplication.Inspect(output);
        var version=TryReadSourceVersion(profile);
        var operationId=RequirePublishOperationId();
        var manifest=new
        {
            schemaVersion=1,releaseId=operationId,operationId,identityKind="GwdOperation",frontendMode=ServerHostedFrontendMode,
            sourceRoot=Path.GetFullPath(profile.SourceFolder),apiProject=Path.GetRelativePath(profile.SourceFolder,profile.ApiProjectPath),
            sourceVersion=version,applicationBinary=published.ApplicationBinary,
            frontendSha256=HashDirectory(Path.Combine(output,"wwwroot")),apiPayloadSha256=HashPublishedApiPayload(output),
            serverContentSha256=HashServerHostedPayload(output),uiVersionVerified=false,verifiedAtUtc=DateTime.UtcNow
        };
        File.WriteAllText(Path.Combine(output,"gwd-release-integrity.json"),
            JsonSerializer.Serialize(manifest,new JsonSerializerOptions{WriteIndented=true}));
    }

    private static void RequireServerHostedIntegrity(string folder,JsonElement manifest)
    {
        string Read(string name)=>manifest.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
        var entry=PublishedWebApplication.Inspect(folder);
        if(!IsServerHostedRelease(manifest)||string.IsNullOrWhiteSpace(Read("releaseId"))||
            !string.Equals(Read("applicationBinary"),entry.ApplicationBinary,StringComparison.OrdinalIgnoreCase)||
            !string.Equals(Read("frontendSha256"),HashDirectory(Path.Combine(folder,"wwwroot")),StringComparison.Ordinal)||
            !string.Equals(Read("apiPayloadSha256"),HashPublishedApiPayload(folder),StringComparison.Ordinal)||
            !string.Equals(Read("serverContentSha256"),HashServerHostedPayload(folder),StringComparison.Ordinal))
            throw new IOException("SERVER_HOSTED_INTEGRITY: Published startup entry or immutable server content does not match the release manifest.");
    }

    private static void VerifyServerHostedStagingIfDeclared(string folder,DeploymentProfile profile)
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
