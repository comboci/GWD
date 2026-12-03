using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    internal static string BuildProjectRestoreArguments(DeploymentProfile profile, bool? offlineOnly = null)
    {
        var mode = NormalizeDependencyMode(profile.DependencyResolutionMode);
        var offline = offlineOnly ?? IsOfflineOnly(profile);
        var paths = GetOfflinePaths(profile);
        var config = offline || mode == "Hybrid" ? WriteNugetConfig(profile, offline) : null;
        return BuildSourceRestoreArguments(profile, paths.NugetPackages, config, offline);
    }

    // Build/publish owns NuGet's incremental restore graph, including referenced projects.
    private static string BuildRestoreProperties(DeploymentProfile profile)
    {
        var mode = NormalizeDependencyMode(profile.DependencyResolutionMode);
        if (mode == "Neutral") return "";
        var paths = GetOfflinePaths(profile);
        Directory.CreateDirectory(paths.NugetPackages);
        var properties = $" \"-p:RestorePackagesPath={paths.NugetPackages}\"";
        if (mode is "Offline Only" or "Hybrid")
        {
            var offline = mode == "Offline Only";
            var config = WriteNugetConfig(profile, offline);
            properties += $" \"-p:RestoreConfigFile={config}\"";
            if (offline)
                properties += $" \"-p:RestoreSources={paths.NugetFeed}\" -p:RestoreAdditionalProjectSources= -p:NuGetAudit=false";
        }
        return properties;
    }
}
