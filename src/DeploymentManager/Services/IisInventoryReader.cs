using System.Xml;
using System.Xml.Linq;

namespace GenericWeb.DeploymentManager.Services;

// Only complete, unfiltered read-only inventories may use the empty-list
// exception. An independent IIS configuration read must establish emptiness.
internal static class IisInventoryReader
{
    private static string? XmlKind(string command) => command switch
    {
        "list site /xml" => "site",
        "list app /xml" => "app",
        "list vdir /xml" => "vdir",
        "list apppool /xml" => "apppool",
        _ => null
    };

    internal static bool IsEmptyEnvelope(string xml)
    {
        try
        {
            using var input = new StringReader(xml.TrimStart('\uFEFF'));
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            });
            var doc = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            var root = doc.Root;
            return root is not null && root.Name == "appcmd" && !root.HasAttributes
                && root.Nodes().All(n => n is XText t && string.IsNullOrWhiteSpace(t.Value))
                && doc.Nodes().All(n => ReferenceEquals(n, root) ||
                    n is XText t && string.IsNullOrWhiteSpace(t.Value));
        }
        catch (XmlException) { return false; }
    }

    internal static async Task<CommandResult> ReadAsync(string command,
        Func<string, CancellationToken, Task<CommandResult>> run,
        Func<string, CancellationToken, Task<CommandResult>> confirmCount,
        Action<string> report, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await run(command, ct);
        if (result.ExitCode != 1 || !string.IsNullOrWhiteSpace(result.Error))
            return result;
        var kind = XmlKind(command);
        if (kind is not null)
        {
            if (!IsEmptyEnvelope(result.Output)) return result;
        }
        else
        {
            kind = command switch
            {
                "list site /text:name" => "site",
                "list apppool /text:name" => "apppool",
                _ => null
            };
            if (kind is null || !string.IsNullOrWhiteSpace(result.Output))
                return result;
            var xml = await run("list " + kind + " /xml", ct);
            if (xml.ExitCode is not (0 or 1) || !string.IsNullOrWhiteSpace(xml.Error)
                || !IsEmptyEnvelope(xml.Output)) return result;
        }
        ct.ThrowIfCancellationRequested();
        var proof = await confirmCount(kind, ct);
        ct.ThrowIfCancellationRequested();
        if (proof.ExitCode != 0 || !string.IsNullOrWhiteSpace(proof.Error)
            || proof.Output.Trim() != "GWD_IIS_COUNT=0")
        {
            report("[IIS] Empty inventory not independently confirmed: " + kind + "; " + (string.IsNullOrWhiteSpace(proof.Error) ? "independent count was not zero or was invalid" : proof.Error));
            return result;
        }
        report("[IIS] Verified empty inventory: " + kind + "; AppCmd exit=1; independent IIS configuration count=0.");
        return result with { ExitCode = 0 };
    }

    // AppCmd remains authoritative for nonempty/live inventories. Only corroborate
    // a complete empty response using the local configuration, not another process.
    // Do not accept redirected/external sections or incomplete configuration.
    internal static bool IsLocallyEmpty(string kind, XDocument config, XDocument redirection)
    {
        static XElement? One(XContainer parent, XName name)
        {
            var nodes = parent.Elements(name).Take(2).ToArray();
            return nodes.Length == 1 ? nodes[0] : null;
        }
        static bool External(XElement e) => e.Attributes().Any(a =>
            a.Name.LocalName.Equals("configSource", StringComparison.OrdinalIgnoreCase) ||
            a.Name.LocalName.Equals("file", StringComparison.OrdinalIgnoreCase));
        var redirectRoot = redirection.Root;
        if (redirectRoot is null || redirectRoot.Name != "configuration" || redirectRoot.HasAttributes ||
            redirectRoot.Elements().Count() != 1) return false;
        var redirect = One(redirectRoot, "configurationRedirection");
        if (redirect is null || External(redirect) || redirect.HasElements) return false;
        var enabled = (string?)redirect.Attribute("enabled");
        if (enabled is not null && (!bool.TryParse(enabled, out var shared) || shared)) return false;

        var root = config.Root;
        if (root is null || root.Name != "configuration" || External(root)) return false;
        // A location override or separate applicationHost section is ambiguous.
        if (root.Descendants("location").Any(l => l.Descendants("system.applicationHost").Any())) return false;
        var host = One(root, "system.applicationHost");
        if (host is null || External(host)) return false;
        if (kind is not ("site" or "app" or "vdir" or "apppool")) return false;
        var section = One(host, kind == "apppool" ? "applicationPools" : "sites");
        if (section is null || External(section)) return false;
        if (section.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value))) return false;
        // Reject collection directives, unexpected objects and external defaults.
        // For app/vdir, prove the stronger condition that there are no sites.
        var permitted = kind == "apppool"
            ? new[] { "applicationPoolDefaults" }
            : new[] { "siteDefaults", "applicationDefaults", "virtualDirectoryDefaults" };
        return section.Elements().All(e => e.Name.NamespaceName.Length == 0 &&
            permitted.Contains(e.Name.LocalName, StringComparer.Ordinal) &&
            !e.DescendantsAndSelf().Any(External));
    }

    internal static CommandResult ConfirmLocalEmpty(string kind, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var root = Path.Combine(Environment.SystemDirectory, "inetsrv", "config");
            var configPath = Path.Combine(root, "applicationHost.config");
            var redirectPath = Path.Combine(root, "redirection.config");
            static byte[] Capture(string path)
            {
                const int maxBytes = 32 * 1024 * 1024;
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked IIS configuration is unsupported.");
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > maxBytes) throw new IOException("IIS configuration exceeded the read limit.");
                var bytes = new byte[checked((int)stream.Length)];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1) throw new IOException("IIS configuration changed during read.");
                return bytes;
            }
            static XDocument Parse(byte[] bytes)
            {
                using var stream = new MemoryStream(bytes, writable: false);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = 32 * 1024 * 1024
                });
                return XDocument.Load(reader);
            }
            var redirect = Capture(redirectPath);
            var config = Capture(configPath);
            var empty = IsLocallyEmpty(kind, Parse(config), Parse(redirect));
            ct.ThrowIfCancellationRequested();
            if (!empty || !config.AsSpan().SequenceEqual(Capture(configPath)) ||
                !redirect.AsSpan().SequenceEqual(Capture(redirectPath)))
                return new CommandResult(1, "", "Local IIS configuration is nonempty, changed or unsupported.");
            ct.ThrowIfCancellationRequested();
            return new CommandResult(0, "GWD_IIS_COUNT=0", "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException or System.Security.SecurityException)
        {
            // Do not expose applicationHost.config content (may contain credentials).
            return new CommandResult(1, "", "Local IIS configuration proof failed: " + ex.GetType().Name);
        }
    }
}
