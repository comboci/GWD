namespace GenericWeb.DeploymentManager.Services;

// Only a generated run id is accepted by the GUI, not an arbitrary path or command.
public static class CliRunLog
{
    public static string PathFor(AppDataService appData, Guid runId)
        => Path.Combine(appData.Logs, $"cli-run-{runId:N}.log");
}
