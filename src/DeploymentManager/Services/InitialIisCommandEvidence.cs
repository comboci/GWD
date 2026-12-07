using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

// Windows PowerShell -EncodedCommand can serialize the progress stream to
// stderr even on success. Admit only complete, explicitly progress-typed
// CLIXML, never arbitrary stderr, warnings, errors or truncated XML.
internal static class InitialIisCommandEvidence
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/powershell/2004/04";
    private const string IdPrefix = "GWD_IIS_SITE_ID=";
    private const string Truncated = "[... earlier process output omitted";

    private static bool Container(XElement element) => element.Nodes().All(node =>
        node is XElement || node is XText text && string.IsNullOrWhiteSpace(text.Value));

    private static bool Leaf(XElement element) => element.Nodes().All(node => node is XText);

    private static bool Attributes(XElement element, params string[] names)
        => element.Attributes().All(a => !a.IsNamespaceDeclaration && a.Name.Namespace == XNamespace.None &&
            names.Contains(a.Name.LocalName, StringComparer.Ordinal)) &&
            element.Attributes().Count() == names.Length;

    private static bool Numeric(string? value) => long.TryParse(value, NumberStyles.AllowLeadingSign,
        CultureInfo.InvariantCulture, out _);

    internal static bool IsProgressOnly(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr) || stderr.Length > 256_000 ||
            stderr.Contains(Truncated, StringComparison.Ordinal)) return false;
        var text = stderr.TrimStart('\uFEFF').Trim();
        var end = text.IndexOf('\n');
        if (end < 0 || text[..end].TrimEnd('\r') != "#< CLIXML") return false;
        try
        {
            using var input = new StringReader(text[(end + 1)..]);
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 256_000
            });
            var doc = XDocument.Load(reader);
            var root = doc.Root;
            if (root is null || root.Name != Ns + "Objs" ||
                (string?)root.Attribute("Version") != "1.1.0.1" ||
                root.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name != "Version") ||
                !Container(root) || !root.Elements().Any() ||
                doc.Nodes().Any(n => n != root && !(n is XText t && string.IsNullOrWhiteSpace(t.Value))))
                return false;

            var typeRefs = new HashSet<string>(StringComparer.Ordinal);
            var objectRefs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var obj in root.Elements())
            {
                var objectRef = (string?)obj.Attribute("RefId");
                if (obj.Name != Ns + "Obj" || !Attributes(obj, "S", "RefId") ||
                    (string?)obj.Attribute("S") != "progress" ||
                    !Numeric(objectRef) || !objectRefs.Add(objectRef!) || !Container(obj))
                    return false;
                var fields = obj.Elements().ToArray();
                if (fields.Length != 2 || fields[1].Name != Ns + "MS" ||
                    !Attributes(fields[1]) || !Container(fields[1])) return false;

                var type = fields[0];
                var typeRef = (string?)type.Attribute("RefId");
                if (!Attributes(type, "RefId") || !Numeric(typeRef)) return false;
                if (type.Name == Ns + "TN")
                {
                    if (!Container(type) || !typeRefs.Add(typeRef!)) return false;
                    var names = type.Elements().ToArray();
                    if (names.Length != 2 || names.Any(n => n.Name != Ns + "T" || !Attributes(n) || !Leaf(n)) ||
                        names[0].Value != "System.Management.Automation.PSCustomObject" ||
                        names[1].Value != "System.Object") return false;
                }
                else if (type.Name != Ns + "TNRef" || !typeRefs.Contains(typeRef!) ||
                    !Leaf(type) || !string.IsNullOrWhiteSpace(type.Value)) return false;

                var members = fields[1].Elements().ToArray();
                if (members.Length != 2 || members[0].Name != Ns + "I64" ||
                    !Attributes(members[0], "N") || (string?)members[0].Attribute("N") != "SourceId" ||
                    !Leaf(members[0]) || !Numeric(members[0].Value) ||
                    members[1].Name != Ns + "PR" || !Attributes(members[1], "N") ||
                    (string?)members[1].Attribute("N") != "Record" || !Container(members[1])) return false;

                var progress = members[1].Elements().ToArray();
                if (progress.Length != 8 || progress.Any(n => !Attributes(n) || !Leaf(n)) ||
                    progress[0].Name != Ns + "AV" || progress[1].Name != Ns + "AI" ||
                    (progress[2].Name != Ns + "Nil" && progress[2].Name != Ns + "S") ||
                    progress[3].Name != Ns + "PI" || progress[4].Name != Ns + "PC" ||
                    progress[5].Name != Ns + "T" || progress[6].Name != Ns + "SR" ||
                    progress[7].Name != Ns + "SD" ||
                    !Numeric(progress[1].Value) || !Numeric(progress[3].Value) ||
                    !Numeric(progress[4].Value) || !Numeric(progress[6].Value) ||
                    progress[5].Value is not ("Processing" or "Completed") ||
                    (progress[2].Name == Ns + "Nil" && !string.IsNullOrWhiteSpace(progress[2].Value)))
                    return false;
            }
            return true;
        }
        catch (XmlException) { return false; }
    }

    // Require a separate positive marker from the newly opened configuration
    // session. The caller must first qualify exit, stderr and the site ID.
    internal static void RequireAutostartReadback(CommandResult result, string operation)
    {
        var expected = operation switch { "enable" => "enabled", "disable" => "disabled",
            _ => throw new ArgumentException("Expected an autostart mutation.") };
        const string prefix = "GWD_IIS_AUTOSTART_VERIFIED=";
        var markers = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (markers.Length != 1 || markers[0] != prefix + expected)
            throw new IOException("Initial IIS autostart mutation lacks one matching fresh readback receipt.");
    }

    internal static (long SiteId, bool ProgressOnly) RequireVerifiedResult(CommandResult result, long expectedId)
    {
        if (result.ExitCode != 0)
            throw new IOException("Initial IIS configuration operation failed or is uncertain (exit " +
                result.ExitCode + "). See the command output in the deployment log.");
        var progressOnly = IsProgressOnly(result.Error);
        if (!string.IsNullOrWhiteSpace(result.Error) && !progressOnly)
            throw new IOException("Initial IIS configuration operation reported a non-progress or unrecognized diagnostic. See the command output in the deployment log.");
        if (result.Output.Contains(Truncated, StringComparison.Ordinal))
            throw new IOException("Initial IIS configuration output is incomplete.");
        var ids = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.StartsWith(IdPrefix, StringComparison.Ordinal)).ToArray();
        if (ids.Length != 1 || !long.TryParse(ids[0][IdPrefix.Length..], NumberStyles.None,
            CultureInfo.InvariantCulture, out var id) || id <= 0 ||
            (expectedId > 0 && id != expectedId))
            throw new IOException("Initial IIS operation did not return one verified matching site ID.");
        return (id, progressOnly);
    }
}
