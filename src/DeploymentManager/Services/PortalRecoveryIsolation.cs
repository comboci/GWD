using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// V420: only exact site/pool/path markers in the operation's own scope
// can block it. Never enumerate global historical marker groups or journals.
internal static class PortalRecoveryIsolation
{
    internal static string Key(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));

    internal static string PathKey(string root) =>
        Key("path:" + Path.GetFullPath(root).TrimEnd('\\', '/'));

    internal static bool ValidKey(string key) => Regex.IsMatch(key, @"\A[0-9A-Fa-f]{64}\z");

    internal static string[] DirectKeys(IEnumerable<string> sites, IEnumerable<string> pools, IEnumerable<string> roots)
        => sites.Select(s => Key("site:" + s))
            .Concat(pools.Select(p => Key("pool:" + p)))
            .Concat(roots.Select(PathKey))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray();

    // Ancestor path markers are relevant too. The drive-wide unresolved marker
    // is not an identity of any particular target; the live volume lock still
    // coordinates active filesystem operations.
    internal static IEnumerable<string> PathAncestors(string root)
    {
        for (string? path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            path is not null && Path.GetDirectoryName(path) is not null;
            path = Path.GetDirectoryName(path))
            yield return path;
    }

    internal static void RequireNoDirectMarkers(string lockRoot, IEnumerable<string> keys, Func<string, bool> exists)
    {
        foreach (var key in keys.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!ValidKey(key)) throw new IOException("Invalid portal target lock key.");
            var path = Path.Combine(lockRoot, key + ".unresolved");
            if (exists(path)) throw new IOException("Recovery evidence belongs directly to the portal operation: " + path +
                ". Resolve that target separately; no markers were removed.");
        }
    }
}
