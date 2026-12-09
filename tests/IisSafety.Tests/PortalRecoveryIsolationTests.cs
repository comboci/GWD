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
            throw new InvalidOperationException("Expected portal recovery block: " + name);
        }
        var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "gwd-portal-policy-fixture"));
        var portal = Path.Combine(parent, "portal");
        var state = Path.Combine(parent, "state");
        var old = new PortalRecoveryIsolation.Target("OldSite", "OldPool", Path.Combine(parent, "old"));
        var other = new PortalRecoveryIsolation.Target("Other", "OtherPool", Path.Combine(parent, "other"));
        const string site = "GWD Website Portal";
        const string pool = "GWDWebsitePortalPool";
        // The Windows production adapter uses actual volume/device identities.
        // This fixture isolates the policy from host filesystem/IIS execution.
        void Separate(string a, string b)
        {
            a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(a));
            b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
            if (a.Equals(b, StringComparison.OrdinalIgnoreCase) ||
                a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new IOException("overlap");
        }
        void Require(string[] keys, string path, bool relocation = false) =>
            PortalRecoveryIsolation.RequireIndependentGroup(keys, path, site, pool, portal, state, relocation, Separate);

        Check(PortalRecoveryIsolation.MatchMissingJournal(old.Keys, new[] { other, old }) == old,
            "missing journal exact three-key target match");
        Check(PortalRecoveryIsolation.MatchMissingJournal(old.Keys.Take(2), new[] { old }) is null,
            "incomplete orphan marker group blocks");
        Check(PortalRecoveryIsolation.MatchMissingJournal(old.Keys, new[] { other }) is null,
            "unknown missing journal does not authorize isolation");
        Check(PortalRecoveryIsolation.MatchMissingJournal(old.Keys, new[] { old, old }) == old,
            "duplicate identical saved/live target is deduplicated");
        Check(PortalRecoveryIsolation.ExactKeys(old.Keys, old.Keys.Reverse()), "marker order independent");
        Check(!PortalRecoveryIsolation.ExactKeys(old.Keys, new[] { old.Keys[0], old.Keys[0], old.Keys[1] }),
            "duplicate keys do not establish identity");
        Check(!PortalRecoveryIsolation.ValidKey("not-a-hash") &&
            !PortalRecoveryIsolation.ValidOwner("../other") && PortalRecoveryIsolation.ValidOwner("attempt-01"),
            "marker identities strictly bounded and validated");
        Require(old.Keys, old.Root);
        Check(true, "separate portal-only scope permits unrelated exact recovery group");
        Block(() => Require(old.Keys, old.Root, relocation: true), "port relocation retains full recovery barrier");
        Block(() => Require(old.Keys, other.Root), "journal path must match marker hash");
        var sameSite = old with { Site = site };
        Block(() => Require(sameSite.Keys, sameSite.Root), "portal site marker blocks");
        var samePool = old with { Pool = pool };
        Block(() => Require(samePool.Keys, samePool.Root), "portal pool marker blocks");
        foreach (var root in new[] { portal, state, parent, Path.Combine(portal, "nested"), Path.Combine(state, "nested") })
        {
            var overlap = old with { Root = root };
            Block(() => Require(overlap.Keys, overlap.Root), "overlapping portal or state path blocks " + root);
        }
        return passed;
    }
}
