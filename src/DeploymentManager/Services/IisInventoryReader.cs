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
        => LocalEmptyFailure(kind, config, redirection) is null;

    // Fixed, non-sensitive diagnostics: never log configuration content, paths or credentials.
    internal static string? LocalEmptyFailure(string kind, XDocument config, XDocument redirection)
    {
        static XElement? One(XContainer parent, XName name)
        {
            var nodes = parent.Elements(name).Take(2).ToArray();
            return nodes.Length == 1 ? nodes[0] : null;
        }
        static bool External(XElement e) => e.Attributes().Any(a =>
            a.Name.LocalName.Equals("configSource", StringComparison.OrdinalIgnoreCase) ||
            a.Name.LocalName.Equals("file", StringComparison.OrdinalIgnoreCase));
        static bool UnexpectedText(XContainer e) => e.Nodes().Any(n =>
            n is XText t && !string.IsNullOrWhiteSpace(t.Value) || n is XProcessingInstruction);
        if (kind is not ("site" or "app" or "vdir" or "apppool"))
            return "Unsupported inventory collection.";
        var redirectRoot = redirection.Root;
        if (redirectRoot is null || redirectRoot.Name != "configuration" ||
            redirectRoot.HasAttributes || UnexpectedText(redirectRoot))
            return "Unsupported redirection.config root.";
        // IIS includes section declarations and encryption-provider metadata even when
        // shared configuration is disabled. They are not active redirection settings.
        // Allow only these documented siblings, at most once each; no external sources.
        var redirectElements = redirectRoot.Elements().ToArray();
        if (redirectElements.Any(e => e.Name != "configurationRedirection" &&
                e.Name != "configSections" && e.Name != "configProtectedData") ||
            redirectElements.GroupBy(e => e.Name).Any(g => g.Count() != 1) ||
            redirectRoot.Descendants().Any(External))
            return "Unsupported or duplicate redirection.config sections.";
        var redirect = One(redirectRoot, "configurationRedirection");
        if (redirect is null || redirect.HasElements || UnexpectedText(redirect) ||
            redirectRoot.Descendants("configurationRedirection").Count() != 1)
            return "Missing or ambiguous configurationRedirection element.";
        var allowedAttributes = new[] { "enabled", "path", "userName", "password", "enableUncPolling", "pollingPeriod" };
        if (redirect.Attributes().Any(a => a.Name.NamespaceName.Length != 0 ||
                !allowedAttributes.Contains(a.Name.LocalName, StringComparer.Ordinal)))
            return "Unsupported configurationRedirection attribute.";
        var enabled = (string?)redirect.Attribute("enabled");
        // IIS schema defaults enabled to false when the attribute is absent.
        if (enabled is not null)
        {
            if (!bool.TryParse(enabled, out var shared)) return "Invalid shared configuration enabled value.";
            if (shared) return "Shared IIS configuration is enabled; local proof is not authoritative.";
        }

        var root = config.Root;
        if (root is null || root.Name != "configuration" || External(root) || UnexpectedText(root))
            return "Unsupported applicationHost.config root.";
        if (root.Descendants("location").Any(l => l.Descendants("system.applicationHost").Any()))
            return "IIS location overrides make local proof ambiguous.";
        var host = One(root, "system.applicationHost");
        if (host is null || External(host) || UnexpectedText(host))
            return "Missing, duplicate or external system.applicationHost section.";
        var section = One(host, kind == "apppool" ? "applicationPools" : "sites");
        if (section is null || External(section) || UnexpectedText(section))
            return "Missing, duplicate or external IIS collection.";
        // For app/vdir, prove the stronger condition that there are no sites.
        if (section.Elements(kind == "apppool" ? "add" : "site").Any())
            return "Local IIS collection is not empty.";
        var permitted = kind == "apppool"
            ? new[] { "applicationPoolDefaults" }
            : new[] { "siteDefaults", "applicationDefaults", "virtualDirectoryDefaults" };
        if (section.Elements().Any(e => e.Name.NamespaceName.Length != 0 ||
                !permitted.Contains(e.Name.LocalName, StringComparer.Ordinal) ||
                e.DescendantsAndSelf().Any(External)) ||
            section.Elements().GroupBy(e => e.Name).Any(g => g.Count() != 1))
            return "Unsupported IIS collection content or defaults.";
        return null;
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
            var failure = LocalEmptyFailure(kind, Parse(config), Parse(redirect));
            ct.ThrowIfCancellationRequested();
            if (failure is not null)
                return new CommandResult(1, "", failure);
            if (!config.AsSpan().SequenceEqual(Capture(configPath)) ||
                !redirect.AsSpan().SequenceEqual(Capture(redirectPath)))
                return new CommandResult(1, "", "Local IIS configuration changed during independent proof.");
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
