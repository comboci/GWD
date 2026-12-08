using System.Reflection;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static class IisBindingFixture
{
    internal const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    internal const string First = "Alpha";
    internal const string Second = "Alpha-Archive";
    internal static Type Service(string name) =>
        typeof(CommandRunner).Assembly.GetType("GenericWeb.DeploymentManager.Services." + name, true)!;
    internal static object Model(string name, params object[] values) =>
        Activator.CreateInstance(Service(name), Instance, null, values, null)!;
    internal static T Property<T>(object instance, string name) =>
        (T)instance.GetType().GetProperty(name, Instance)!.GetValue(instance)!;

    internal static object Inventory()
    {
        object Site(string name, long id, params string[] endpoints) =>
            Model("IisGlobalCleanup+Site", name, id, endpoints, Array.Empty<string>());
        var sites = Array.CreateInstance(Service("IisGlobalCleanup+Site"), 3);
        sites.SetValue(Site(First, 21, "HTTP/*:08081:", "https/[::1]:443:alpha.local", "ftp/*:21:"), 0);
        sites.SetValue(Site(Second, 22, "http/127.0.0.1:8081:archive.local"), 1);
        sites.SetValue(Site("Empty", 23), 2);
        return Model("IisGlobalCleanup+Inventory", "fixture", sites, Array.Empty<string>());
    }

    internal static object[] Targets(object inventory) =>
        ((Array)Service("IisUtilityManagementEngine").GetMethod("HttpBindingTargets",
            BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [inventory])!).Cast<object>().ToArray();

    internal static void CheckProjection()
    {
        var targets = Targets(Inventory());
        var identities = targets.Select(x => (Property<string>(x, "Site"), Property<long>(x, "SiteId"),
            Property<string>(x, "Protocol"), Property<string>(x, "Information"))).ToHashSet();
        if (targets.Length != 3 || !identities.SetEquals([(First, 21L, "http", "*:08081:"),
            (First, 21L, "https", "[::1]:443:alpha.local"), (Second, 22L, "http", "127.0.0.1:8081:archive.local")]))
            throw new InvalidOperationException("HTTP(S) server scope lost, mixed or reconstructed binding identities.");

        var parse = typeof(IisPortSafety).GetMethod("ParseBinding", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        IisPortSafety.Binding? Parse(string raw) => (IisPortSafety.Binding?)parse.Invoke(null, [First, "Stopped", raw]);
        var ipv6 = Parse("https/[::1]:8443:alpha.local");
        if (ipv6 != new IisPortSafety.Binding(First, "Stopped", "https", "[::1]", 8443, "alpha.local") ||
            Parse("ftp/*:21:") is not null)
            throw new InvalidOperationException("Site view lost endpoint fields or included a non-HTTP protocol.");
        try { Parse("http/*:70000:"); }
        catch (TargetInvocationException ex) when (ex.InnerException is FormatException)
        {
            Console.WriteLine("PASS — HTTP(S) server projection preserves raw identities across sites, IPv6 parsing, FTP exclusion and invalid-port rejection.");
            return;
        }
        throw new InvalidOperationException("An invalid HTTP binding was accepted.");
    }
}
