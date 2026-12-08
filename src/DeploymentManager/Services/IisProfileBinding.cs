using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Immutable presentation/persistence identity, containing no credentials.
// The existing flat JSON fields remain the only persisted binding contract.
internal sealed record IisProfileBinding(string Application, string TargetMode, string TargetHost,
    string Site, string Pool, string Root, bool DefaultSite, string SiteSelection,
    string Ip, int Port, string Host)
{
    internal static IisProfileBinding From(DeploymentProfile profile) =>
        new(profile.ApplicationName, profile.TargetMode, profile.TargetHost,
            profile.SiteName, profile.AppPoolName, profile.HostingRoot,
            profile.UseDefaultIisWebsite, profile.IisSiteSelection,
            NormalizeIp(profile.IisBindingIp),
            profile.HttpPort, profile.HostHeader);

    private static string NormalizeIp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim() == "*") return "*";
        var text = value.Trim();
        if (!System.Net.IPAddress.TryParse(text.Trim('[', ']'), out var address)) return text;
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{address}]" : address.ToString();
    }

    internal static bool Equal(string? a, string? b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    internal static bool SameRoot(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            var first = Environment.ExpandEnvironmentVariables(a);
            var second = Environment.ExpandEnvironmentVariables(b);
            if (!Path.IsPathFullyQualified(first) || !Path.IsPathFullyQualified(second)) return false;
            return Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        { return false; }
    }

    internal bool SameTarget(IisProfileBinding other) =>
        Equal(Application, other.Application) && Equal(TargetMode, other.TargetMode) &&
        Equal(TargetHost, other.TargetHost) && Equal(Site, other.Site) &&
        Equal(Pool, other.Pool) && SameRoot(Root, other.Root) && DefaultSite == other.DefaultSite &&
        (SiteSelection == "New") == (other.SiteSelection == "New");

    internal bool MatchesSite(IisSiteInfo site) =>
        !string.IsNullOrWhiteSpace(Site) && !string.IsNullOrWhiteSpace(Pool) &&
        Equal(Site, site.Name) && Equal(Pool, site.AppPool) && SameRoot(Root, site.PhysicalPath);

    internal bool MatchesEndpoint(IisProfileBinding other) =>
        Port == other.Port && Equal(Ip, other.Ip) && Equal(Host, other.Host);

    internal bool MatchesEndpoint(IisPortSafety.Binding binding) =>
        Equal(Site, binding.Site) && Equal(binding.Protocol, "http") &&
        Port == binding.Port && Equal(Ip, NormalizeIp(binding.Ip)) && Equal(Host, binding.Host);

    internal static string DescribeEndpoint(string ip, int port, string host) =>
        $"HTTP {ip}:{port}:{host}";

    internal string Endpoint => DescribeEndpoint(Ip, Port, Host);

    internal static string DescribeEndpoint(IisPortSafety.Binding binding) =>
        DescribeEndpoint(binding.Ip, binding.Port, binding.Host);

    internal static IisPortSafety.Binding[] HttpBindings(IisSiteInfo site) =>
        IisPortSafety.ParseBindings(new[] { site }).Where(b => b.Protocol == "http").ToArray();

    // Prefer the exact current binding, not the first binding or an arbitrary
    // "free" port. A missing saved binding may be replaced by one unambiguous
    // observed binding, only after explicit user approval.
    internal static IisPortSafety.Binding? ChooseObserved(IisProfileBinding saved,
        IisProfileBinding pending, IEnumerable<IisSiteInfo> inventory)
    {
        if (!saved.SameTarget(pending) || saved.DefaultSite || saved.SiteSelection == "New") return null;
        var sites = inventory.Where(s => Equal(s.Name, saved.Site)).ToArray();
        if (sites.Length != 1 || !saved.MatchesSite(sites[0])) return null;
        var bindings = HttpBindings(sites[0]);
        var exact = bindings.Where(pending.MatchesEndpoint).ToArray();
        if (exact.Length == 1) return exact[0];
        // Never overwrite an explicitly edited, currently non-live pending endpoint.
        if (!saved.MatchesEndpoint(pending)) return null;
        return bindings.Length == 1 ? bindings[0] : null;
    }
}
