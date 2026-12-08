using System.Reflection;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static class IisActionStateFixture
{
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

    internal static void Check()
    {
        var inventory = IisBindingFixture.Inventory();
        var sites = IisBindingFixture.Property<Array>(inventory, "Sites");
        var site = sites.GetValue(0)!;
        site.GetType().GetProperty("HasSingleRoot")!.SetValue(site, true);
        inventory.GetType().GetProperty("Pools")!.SetValue(inventory, new[] { "Used", "Free" });
        object Policy() => IisBindingFixture.Model("IisRuntimeActionPolicy", inventory);
        var missingReferences = Policy();
        inventory.GetType().GetProperty("ReferencedPools")!.SetValue(inventory, new[] { "uSED" });
        var policy = Policy();
        void Expect(object target, string method, object[] args, bool start = false, bool stop = false, bool edit = false, bool delete = false)
        {
            var actual = target.GetType().GetMethod(method, Instance)!.Invoke(target, args)!;
            var flags = new[] { "Start", "Stop", "Edit", "Delete" }.Select(p => IisBindingFixture.Property<bool>(actual, p));
            if (!flags.SequenceEqual(new[] { start, stop, edit, delete }) || string.IsNullOrWhiteSpace(IisBindingFixture.Property<string>(actual, "Hint")))
                throw new InvalidOperationException($"Wrong IIS eligibility for {method}({string.Join(", ", args)}).");
        }
        Expect(policy, "Site", [IisBindingFixture.First, 21L, "Started"], stop: true);
        Expect(policy, "Site", [IisBindingFixture.First, 21L, "Stopped"], start: true, edit: true, delete: true);
        Expect(policy, "Site", [IisBindingFixture.Second, 22L, "Stopped"], start: true, delete: true);
        Expect(policy, "Site", [IisBindingFixture.First, 22L, "Stopped"]);
        Expect(policy, "Pool", ["Free", "Started", true], stop: true);
        Expect(policy, "Pool", ["Free", "stopped", true], start: true, edit: true, delete: true);
        Expect(policy, "Pool", ["Free", "Stopped", false], start: true, delete: true);
        Expect(policy, "Pool", ["Used", "Stopped", true], start: true);
        Expect(policy, "Pool", ["Missing", "Stopped", true]);
        Expect(missingReferences, "Pool", ["Free", "Stopped", true], start: true);
        foreach (var state in new[] { "Starting", "Stopping", "Unknown", "" })
        {
            Expect(policy, "Pool", ["Free", state, true]);
            Expect(policy, "Site", [IisBindingFixture.First, 21L, state]);
        }
        Console.WriteLine("PASS IIS website and pool action eligibility, including transitional states and missing or referenced targets.");
    }
}
