using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed record IisOperationReceipt(DateTimeOffset Recorded, string Scope, string Outcome, string Details)
{
    internal string Summary => $"{Outcome}  •  {Recorded:yyyy-MM-dd HH:mm:ss zzz}  •  {Scope}";
    internal string FullText => Summary + "\r\nServer: " + Environment.MachineName + "\r\n\r\n" + Details;

    internal static IisOperationReceipt Create(string scope, string outcome, string details) =>
        new(DateTimeOffset.Now, SecretRedactor.Redact(scope), outcome, SecretRedactor.Redact(details));

    internal static string Describe(IisUtilityManagementEngine.Change change, bool allBindings)
    {
        string site = $"{change.Site} (ID {change.SiteId})";
        return change.Action switch
        {
            "new-site" => $"Create website {change.Site} and pool {change.Pool}",
            "start-site" => "Start website " + site,
            "stop-site" => "Stop website " + site,
            "restart-site" => "Restart website " + site,
            "edit-root" => "Change physical path for " + site,
            "new-pool" => "Create application pool " + change.Pool,
            "start-pool" => "Start application pool " + change.Pool,
            "stop-pool" => "Stop application pool " + change.Pool,
            "recycle-pool" => "Recycle application pool " + change.Pool,
            "edit-pool" => "Change runtime for " + change.Pool,
            "add-binding" => $"Add HTTP binding for {site} • {change.Ip}:{change.Port}:{change.Host}",
            "edit-binding" => $"Edit HTTP binding for {site} • {change.Ip}:{change.Port}:{change.Host}",
            "delete-sites" => change.Sites is [var only] ? $"Delete website {only.Name} (ID {only.Id})" : $"Delete {change.Sites?.Length} selected websites",
            "delete-pools" => change.Pools is [var pool] ? "Delete application pool " + pool : $"Delete {change.Pools?.Length} selected pools",
            "delete-bindings" when allBindings => $"Delete all {change.Bindings?.Length} HTTP(S) bindings on {Environment.MachineName}",
            "delete-bindings" => change.Bindings is [var binding] ? $"Delete {binding.Site} • {binding.Protocol}/{binding.Information}" : $"Delete {change.Bindings?.Length} selected bindings",
            "backup" => "Back up IIS configuration on " + Environment.MachineName,
            _ => change.Action
        };
    }

    internal static async Task RecordAsync(string scope, string reviewed, Func<Task<string?>> run, bool cleanup, CancellationToken ct,
        Action<IisOperationReceipt> publish)
    {
        string? backup;
        try { backup = await run(); }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || ex.CancellationToken.IsCancellationRequested)
        {
            publish(Create(scope, "Cancelled", reviewed + "\r\n\r\nCompletion was not verified. Inspect the current IIS state."));
            throw;
        }
        catch (Exception ex)
        {
            publish(Create(scope, "Failed / unverified", reviewed + "\r\n\r\n" + ex.Message));
            throw;
        }
        var alreadyEmpty = cleanup && backup is null;
        var evidence = alreadyEmpty ? "IIS and the eligible physical tree were already empty." :
            backup is null ? "" : "Verified IIS configuration backup: " + backup + " (see operation scope; review restore eligibility separately).";
        publish(Create(scope, alreadyEmpty ? "No change" : "Verified", reviewed + (evidence.Length == 0 ? "" : "\r\n\r\n" + evidence)));
    }
}
