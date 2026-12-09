using GenericWeb.DeploymentManager.Services;

internal static class PortalRecoveryIsolationTests
{
    internal static int Run()
    {
        var passed = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            Console.WriteLine("PASS " + name);
            passed++;
        }
        void Block(Action action, string name)
        {
            try { action(); }
            catch (IOException) { Check(true, name); return; }
            throw new InvalidOperationException("Expected direct portal recovery block: " + name);
        }

        // The V419 orphan group reported by the operator. No journal exists
        // in either recorded location. Its keys must not be queried at all
        // by an independent portal unless one is a direct identity.
        var oldKeys = new[]
        {
            "4F84146AE83677E4D5D2DA9FDBA31C2B4A2C4E0D4868A8DC26BBAC36B202665B",
            "6E8E169E439418813BCC4E6EF185F967164D993A7FA8DB6E810EEDF5FEF08389",
            "79C6BAB396A0924B398BF7377B470A2E01CED8B09D0B2AD2E13E0B3F3BBDA39B"
        };
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "gwd-portal-policy-fixture"));
        var portal = Path.Combine(parent, "portal");
        var state = Path.Combine(parent, "state");
        var oldRoot = Path.Combine(parent, "old");
        var lockRoot = Path.Combine(parent, "locks");
        const string site = "GWD Website Portal";
        const string pool = "GWDWebsitePortalPool";
        string[] Scope(string[] sites, string[] pools, params string[] roots) =>
            PortalRecoveryIsolation.DirectKeys(sites, pools, roots.SelectMany(PortalRecoveryIsolation.PathAncestors));
        var direct = Scope([site], [pool], portal, state);

        Check(PortalRecoveryIsolation.Key("site:" + site) ==
            "3DF8514677EFD8ECF5E0DC5B4A469F50A071D34746AF05E4976F6F63B99D354D",
            "hash contract matches existing IIS deployment lock identity");
        Check(PortalRecoveryIsolation.Key("pool:" + pool) ==
            "0251BB686493BCF139BF7AD5188CB86EF9A51E12F31412E34157420F4FC45FA5",
            "portal pool hash contract");
        Check(!direct.Intersect(oldKeys, StringComparer.OrdinalIgnoreCase).Any(), "orphan group outside direct scope");
        Check(direct.Contains(PortalRecoveryIsolation.PathKey(parent), StringComparer.OrdinalIgnoreCase),
            "parent recovery identity included");
        Check(!PortalRecoveryIsolation.PathAncestors(portal).Contains(Path.GetPathRoot(portal)!,
            StringComparer.OrdinalIgnoreCase), "volume-root marker not treated as portal identity");

        var queried = new List<string>();
        var fakeMarkers = oldKeys.Select(k => Path.Combine(lockRoot, k + ".unresolved"))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Exists(string path) { queried.Add(path); return fakeMarkers.Contains(path); }
        PortalRecoveryIsolation.RequireNoDirectMarkers(lockRoot, direct, Exists);
        Check(queried.Count == direct.Length && !queried.Any(fakeMarkers.Contains),
            "three unrelated missing-journal markers never read");
        var otherKeys = Scope(["OldSite"], ["OldPool"], oldRoot)
            .Except(direct, StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var key in otherKeys) fakeMarkers.Add(Path.Combine(lockRoot, key + ".unresolved"));
        // Unrelated live-site keys can be held as configuration locks but must
        // not enter the set of checked historical marker paths.
        queried.Clear();
        PortalRecoveryIsolation.RequireNoDirectMarkers(lockRoot, direct, Exists);
        Check(!queried.Any(fakeMarkers.Contains), "unrelated existing site markers also ignored");

        foreach (var key in direct)
        {
            var marker = Path.Combine(lockRoot, key + ".unresolved");
            fakeMarkers.Add(marker);
            Block(() => PortalRecoveryIsolation.RequireNoDirectMarkers(lockRoot, direct, Exists),
                "direct site/pool/path or ancestor marker blocks " + key);
            fakeMarkers.Remove(marker);
        }

        var relocation = Scope([site, "OldSite"], [pool, "OldPool"], portal, state, oldRoot);
        Block(() => PortalRecoveryIsolation.RequireNoDirectMarkers(lockRoot, relocation, Exists),
            "approved relocation checks affected site/pool/path markers");
        foreach (var key in otherKeys) fakeMarkers.Remove(Path.Combine(lockRoot, key + ".unresolved"));
        PortalRecoveryIsolation.RequireNoDirectMarkers(lockRoot, relocation, Exists);
        Check(true, "relocation ignores unrelated orphan group after direct markers absent");
        Block(() => PortalRecoveryIsolation.RequireNoDirectMarkers(lockRoot, ["not-a-hash"], _ => false),
            "invalid direct key rejected");
        Block(() => PortalRecoveryIsolation.RequireNoDirectMarkers(lockRoot, direct,
            _ => throw new IOException("unreadable direct marker")), "direct read failure blocks");

        if (OperatingSystem.IsWindows())
        {
            var exact = Scope([site], [pool], @"C:\GWDWebsitePortal",
                @"C:\ProgramData\NSP\DeploymentManager\WebsitePortal");
            Check(!exact.Intersect(oldKeys, StringComparer.OrdinalIgnoreCase).Any(),
                "reported Windows portal scope does not contain orphan keys");
        }
        return passed;
    }
}
