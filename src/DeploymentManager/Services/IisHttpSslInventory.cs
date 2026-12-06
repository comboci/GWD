using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

internal sealed record SslEntry(string Kind, string Endpoint, int Port, string Thumbprint, string Store, Guid ApplicationId, string Raw)
{
    internal bool IisOwned => ApplicationId == IisHttpSslInventory.IisApplicationId;
}
internal sealed record SslInventory(string Raw, SslEntry[] Entries);

// Read-only netsh parser. Unrecognized or incomplete layouts never mean empty.
internal static class IisHttpSslInventory
{
    internal static readonly Guid IisApplicationId = new("4dc3e181-e14b-4a21-b022-59fc669b0914");
    internal static SslInventory Parse(string raw)
    {
        var lines = raw.Split('\n').Select(x => x.Trim()).Where(x => x.Length != 0).ToArray();
        if (lines.Length < 2 || !lines[0].Equals("SSL Certificate bindings:", StringComparison.OrdinalIgnoreCase) ||
            !lines[1].All(x => x == '-'))
            throw new IOException("Unrecognized HTTP.sys SSL inventory language or format; TLS changes blocked.");
        var entries = new List<SslEntry>();
        string kind = "", endpoint = "";
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var block = new List<string>();
        void Finish()
        {
            if (kind.Length == 0) return;
            var colon = endpoint.LastIndexOf(':');
            if (colon < 1 || !int.TryParse(endpoint[(colon + 1)..], out var port) || port is < 1 or > 65535 ||
                !fields.TryGetValue("Certificate Hash", out var hash) || !Regex.IsMatch(hash, @"\A[0-9A-Fa-f]{40}\z") ||
                !fields.TryGetValue("Certificate Store Name", out var store) || string.IsNullOrWhiteSpace(store) ||
                !fields.TryGetValue("Application ID", out var application) || !Guid.TryParse(application, out var owner))
                throw new IOException("Incomplete or unsupported HTTP.sys certificate mapping.");
            entries.Add(new(kind, endpoint, port, hash.ToUpperInvariant(), store, owner, string.Join("\n", block)));
        }
        foreach (var line in lines.Skip(2))
        {
            var match = Regex.Match(line, @"\A(?<key>.+?)\s+:\s*(?<value>.*)\z");
            if (!match.Success) throw new IOException("Unsupported HTTP.sys SSL inventory entry.");
            var key = match.Groups["key"].Value.Trim();
            var value = match.Groups["value"].Value.Trim();
            if (key.Equals("IP:port", StringComparison.OrdinalIgnoreCase) || key.Equals("Hostname:port", StringComparison.OrdinalIgnoreCase))
            {
                Finish(); fields.Clear(); block.Clear();
                kind = key.ToLowerInvariant(); endpoint = value; block.Add(line);
            }
            else
            {
                if (kind.Length == 0 || key.Contains("port", StringComparison.OrdinalIgnoreCase) ||
                    key.Contains("Central Certificate Store", StringComparison.OrdinalIgnoreCase) ||
                    !fields.TryAdd(key, value))
                    throw new IOException("Unsupported or ambiguous HTTP.sys SSL/CCS configuration.");
                block.Add(line);
            }
        }
        Finish();
        if (entries.Select(x => x.Kind + "|" + x.Endpoint).Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Count)
            throw new IOException("Duplicate HTTP.sys certificate endpoints.");
        return new(raw, entries.ToArray());
    }

}
