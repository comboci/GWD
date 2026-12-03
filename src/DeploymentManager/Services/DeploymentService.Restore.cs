using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Standard technology command preparation; no product release contract.
    internal static string BuildProjectRestoreArguments(DeploymentProfile profile)
    {
        var paths = GetOfflinePaths(profile);
        Directory.CreateDirectory(paths.NugetPackages);
        var offline = IsOfflineOnly(profile);
        var config = offline ? WriteNugetConfig(profile, offlineOnly: true)
            : NormalizeDependencyMode(profile.DependencyResolutionMode) == "Hybrid" ? WriteNugetConfig(profile, offlineOnly: false) : null;
        return BuildSourceRestoreArguments(profile, paths.NugetPackages, config, offline);
    }
}
