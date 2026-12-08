namespace GenericWeb.DeploymentManager.Services;

// UI eligibility reflects the last verified inventory. The management engine
// independently checks the current IIS state and application references at execution.
internal sealed class IisRuntimeActionPolicy(IisGlobalCleanup.Inventory inventory)
{
    internal readonly record struct Availability(string Hint, bool Start = false, bool Stop = false, bool Edit = false, bool Delete = false);
    private readonly Dictionary<string, IisGlobalCleanup.Site> _sites = inventory.Sites.ToDictionary(site => site.Name, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pools = new(inventory.Pools, StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string>? _references = inventory.ReferencedPools is { } names && !names.Any(string.IsNullOrWhiteSpace)
        ? new(names, StringComparer.OrdinalIgnoreCase) : null;

    internal Availability Site(string name, long id, string? state)
    {
        if (!_sites.TryGetValue(name, out var site) || site.Id != id)
            return new("Website identity has changed. Scan again.");
        if (string.Equals(state, "Started", StringComparison.OrdinalIgnoreCase))
            return new(site.HasSingleRoot ? "Started. Stop the website before changing its path or deleting it." :
                "Started. Stop before deletion. Path changes require one root application and one root virtual directory.", Stop: true);
        if (string.Equals(state, "Stopped", StringComparison.OrdinalIgnoreCase))
            return new(site.HasSingleRoot ? "Stopped. Start the website to enable Restart." :
                "Stopped. Start to enable Restart. Path changes require one root application and one root virtual directory.",
                Start: true, Edit: site.HasSingleRoot, Delete: true);
        return Unstable(state);
    }

    internal Availability Pool(string name, string? state, bool runtimeKnown)
    {
        if (!_pools.Contains(name)) return new("Pool is missing from the approved inventory. Scan again.");
        if (string.Equals(state, "Started", StringComparison.OrdinalIgnoreCase))
            return new(_references?.Contains(name) == true ?
                "Started. Referenced by an application. Runtime changes and deletion require a stopped, unused pool." :
                "Started. Stop the pool before changing its runtime or deleting it.", Stop: true);
        if (!string.Equals(state, "Stopped", StringComparison.OrdinalIgnoreCase)) return Unstable(state);
        if (_references is null) return new("Stopped. Start to enable Recycle. Scan again to verify application references before editing or deleting.", Start: true);
        if (_references.Contains(name))
            return new("Stopped. Start to enable Recycle. Referenced by an application, so runtime changes and deletion are unavailable.", Start: true);
        return new(runtimeKnown ? "Stopped and unused. Start the pool to enable Recycle." :
            "Stopped and unused. Start to enable Recycle. Scan again to read the runtime before editing.", Start: true, Edit: runtimeKnown, Delete: true);
    }

    private static Availability Unstable(string? state) =>
        new("State: " + (string.IsNullOrWhiteSpace(state) ? "Unknown" : state) + ". Scan again for Started or Stopped.");

    internal static Availability Multiple(bool pools, int count, bool allDeletable)
    {
        var noun = pools ? "pools" : "websites";
        var requirement = pools ? "every selected pool must be stopped and unused" : "every selected website must be stopped";
        return new(allDeletable ? $"{count} {noun} selected for deletion. Select one for individual controls." :
            $"{count} {noun} selected. To delete, {requirement}. Select one for individual controls.", Delete: allDeletable);
    }
}
