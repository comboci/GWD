using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

/// <summary>
/// Read-only default AppCmd XML inventory. Unknown/incomplete schemas trigger
/// legacy queries. Root objects are joined by exact case-insensitive identity.
/// </summary>
public static partial class IisInventoryParser
{
    public static IReadOnlyList<IisSiteInfo> ParseSites(string siteXml, string appXml, string vdirXml)
    {
        var sites = Index(Rows(siteXml, "SITE"), "SITE.NAME");
        var apps = Index(Rows(appXml, "APP"), "APP.NAME");
        var vdirs = Index(Rows(vdirXml, "VDIR"), "VDIR.NAME");
        var result = new List<IisSiteInfo>(sites.Count);
        foreach (var (name, row) in sites)
        {
            var rootName = name + "/";
            if (!apps.TryGetValue(rootName, out var app) || !vdirs.TryGetValue(rootName, out var vdir))
                throw new FormatException("Root application or virtual directory missing from inventory.");
            var path = Attribute(vdir, "physicalPath").Trim('"');
            var pool = Attribute(app, "APPPOOL.NAME").Trim('"');
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(pool))
                throw new FormatException("Incomplete root application inventory.");
            result.Add(new IisSiteInfo(name, State(row), Attribute(row, "bindings"), path, pool));
        }
        return result;
    }

    // Port-only projection deliberately does not pretend to establish a
    // site's root application or physical-directory ownership.
    public static IisPortSafety.Binding[] ParseSiteBindings(string xml) =>
        IisPortSafety.ParseBindingRows(Index(Rows(xml, "SITE"), "SITE.NAME")
            .Select(pair => (pair.Key, State(pair.Value), Attribute(pair.Value, "bindings"))));

    public static IReadOnlyList<string> ParseSiteNames(string xml)
        => Index(Rows(xml,"SITE"),"SITE.NAME").Keys.ToArray();

    public static IReadOnlyDictionary<string, string> ParseVirtualDirectories(string xml)
        => Index(Rows(xml, "VDIR"), "VDIR.NAME").ToDictionary(pair => pair.Key,
            pair => Attribute(pair.Value, "physicalPath").Trim('"'), StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<IisAppPoolInfo> ParsePools(string xml)
        => Index(Rows(xml, "APPPOOL"), "APPPOOL.NAME")
            .Select(pair => new IisAppPoolInfo(pair.Key, State(pair.Value))).ToArray();
}
