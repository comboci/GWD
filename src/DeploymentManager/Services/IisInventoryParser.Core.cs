using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

// Shared by the production parser and independent IIS safety regression project.
public static partial class IisInventoryParser
{
    private static XElement[] Rows(string xml, string rowName)
    {
        using var input = new StringReader(xml.TrimStart('\uFEFF'));
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        var root = XDocument.Load(reader).Root;
        if (root is null || root.Name.LocalName != "appcmd" || root.Elements().Any(x => x.Name.LocalName != rowName))
            throw new FormatException("Unrecognized AppCmd inventory schema.");
        return root.Elements().ToArray();
    }

    private static string Attribute(XElement row, string name)
    {
        var matches = row.Attributes().Where(x => x.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) throw new FormatException("Missing or ambiguous inventory attribute: " + name);
        return matches[0].Value;
    }

    private static Dictionary<string, XElement> Index(IEnumerable<XElement> rows, string keyName)
    {
        var index = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var name = Attribute(row, keyName);
            if (string.IsNullOrWhiteSpace(name) || !index.TryAdd(name, row))
                throw new FormatException("Missing or duplicate IIS object identity.");
        }
        return index;
    }

    private static string State(XElement row)
    {
        var value = Attribute(row, "state");
        return string.IsNullOrWhiteSpace(value) ? "Unknown" : value;
    }

    internal static (long Id, string State, string Bindings) ParseSiteObservation(string xml, string name)
    {
        var sites = Index(Rows(xml, "SITE"), "SITE.NAME");
        if (!sites.TryGetValue(name, out var row))
            throw new FormatException("Selected site missing from inventory.");
        if (!long.TryParse(Attribute(row, "SITE.ID"), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var id) || id <= 0)
            throw new FormatException("Invalid IIS site ID.");
        return (id, State(row), Attribute(row, "bindings"));
    }

}
