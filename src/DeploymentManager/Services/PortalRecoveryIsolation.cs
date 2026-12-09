using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// Proof of a different target is NOT proof that its deployment recovered.
// This policy is exclusive to a portal operation which changes no other site.
internal static class PortalRecoveryIsolation
{
    internal sealed record Target(string Site, string Pool, string Root)
    {
        internal string[] Keys => new[] { Key("site:" + Site), Key("pool:" + Pool), PathKey(Root) }
            .Order(StringComparer.Ordinal).ToArray();
    }

    internal static string Key(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.ToUpperInvariant())));

    internal static string PathKey(string root) =>
        Key("path:" + Path.GetFullPath(root).TrimEnd('\\', '/'));

    internal static bool ValidKey(string key) => Regex.IsMatch(key, @"\A[0-9A-Fa-f]{64}\z");
    internal static bool ValidOwner(string owner) => Regex.IsMatch(owner, @"\A[A-Za-z0-9_-]{1,80}\z");

    internal static bool ExactKeys(IEnumerable<string> first, IEnumerable<string> second)
    {
        var a = first.ToArray();
        var b = second.ToArray();
        return a.Length == 3 && b.Length == 3 && a.All(ValidKey) && b.All(ValidKey) &&
            a.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3 &&
            b.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3 &&
            a.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b);
    }

    internal static Target? MatchMissingJournal(IEnumerable<string> markerKeys, IEnumerable<Target> candidates)
    {
        var keys = markerKeys.ToArray();
        var matches = candidates.Where(t => ExactKeys(keys, t.Keys))
            .GroupBy(t => string.Join("|", t.Keys), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First()).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    internal static void RequireIndependentGroup(string[] keys, string root, string portalSite,
        string portalPool, string portalRoot, string privateRoot, bool relocation, Action<string, string> separate)
    {
        if (relocation)
            throw new IOException("An existing website's port cannot be relocated while IIS recovery evidence remains.");
        var forbidden = new[] { Key("site:" + portalSite), Key("pool:" + portalPool),
            PathKey(portalRoot), PathKey(privateRoot) };
        if (!ExactKeys(keys, keys) || !keys.Contains(PathKey(root), StringComparer.OrdinalIgnoreCase) ||
            keys.Intersect(forbidden, StringComparer.OrdinalIgnoreCase).Any())
            throw new IOException("Recovery target identity is incomplete or intersects Website Portal.");
        // Production caller compares actual fixed-volume identities and rejects reparse paths.
        separate(root, portalRoot);
        separate(root, privateRoot);
    }
}
