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
            report("[IIS] Empty inventory not independently confirmed: " + kind);
            return result;
        }
        report("[IIS] Verified empty inventory: " + kind + "; AppCmd exit=1; independent IIS configuration count=0.");
        return result with { ExitCode = 0 };
    }

    // Fixed expressions, never profile data. ServerManager is disposed without
    // calling CommitChanges; neither IIS state nor configuration is modified.
    internal static string CountScript(string kind)
    {
        var count = kind switch
        {
            "site" => "$count = $manager.Sites.Count",
            "apppool" => "$count = $manager.ApplicationPools.Count",
            "app" => "$count = 0; foreach ($site in $manager.Sites) { $count += $site.Applications.Count }",
            "vdir" => "$count = 0; foreach ($site in $manager.Sites) { foreach ($app in $site.Applications) { $count += $app.VirtualDirectories.Count } }",
            _ => throw new ArgumentException("Unsupported IIS inventory kind.", nameof(kind))
        };
        return "$ErrorActionPreference = 'Stop'; " +
            "Add-Type -Path (Join-Path $env:windir 'System32\\inetsrv\\Microsoft.Web.Administration.dll'); " +
            "$manager = New-Object Microsoft.Web.Administration.ServerManager; " +
            "try { " + count + "; [Console]::WriteLine('GWD_IIS_COUNT=' + $count.ToString([System.Globalization.CultureInfo]::InvariantCulture)) } " +
            "finally { $manager.Dispose() }";
    }
}
