namespace GenericWeb.DeploymentManager.UI.Utilities;

internal enum UtilityReadiness { SqlDisconnected, SqlVerified, IisNotScanned, IisNeedsScan, IisLoaded }

internal static class UtilityWorkspaceStatus
{
    internal static string Describe(UtilityReadiness readiness, string? activity, bool changesAllowed, bool cancelling)
    {
        var text = readiness switch
        {
            UtilityReadiness.SqlDisconnected => "SQL not connected",
            UtilityReadiness.SqlVerified => "SQL connection verified",
            UtilityReadiness.IisNotScanned => "IIS not scanned",
            UtilityReadiness.IisNeedsScan => "IIS inventory unverified",
            UtilityReadiness.IisLoaded => "IIS inventory loaded",
            _ => throw new ArgumentOutOfRangeException(nameof(readiness))
        };
        if (activity is not null) text += "  ·  " + activity;
        if (cancelling) text += "  ·  Cancellation requested";
        // The gate can be held by this very operation. Read-only describes
        // an idle window blocked by GWD, not the outcome of a permissions test.
        if (!changesAllowed) text += activity is null ? "  ·  Read-only while GWD is busy" : "  ·  New changes paused";
        return text;
    }
}
