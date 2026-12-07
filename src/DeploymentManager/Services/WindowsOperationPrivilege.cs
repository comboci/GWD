using System.Security.Principal;

namespace GenericWeb.DeploymentManager.Services;

internal static class WindowsOperationPrivilege
{
    internal const string StandardBuildRequired =
        "Compile Only and folder Publish run without Administrator rights. Close this window and launch GWD normally, or use a regular terminal.";

    internal static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    // Fail closed on identity inspection failure. Do not start a build under
    // an unknown token, and never add a bypass based on profile properties.
    internal static void RequireStandardBuildToken()
    {
        if (IsElevated()) throw new UnauthorizedAccessException(StandardBuildRequired);
    }
}
