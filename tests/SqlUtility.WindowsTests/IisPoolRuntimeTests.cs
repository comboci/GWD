using System.Reflection;
using System.Text.Json;
using static GenericWeb.DeploymentManager.SqlUtility.WindowsTests.IisBindingFixture;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static class IisPoolRuntimeTests
{
    internal static void Run()
    {
        var inventory = JsonSerializer.Deserialize("""
            {"Fingerprint":"fixture","Sites":[],"Pools":["Managed","Unmanaged","Legacy","Unreadable","Missing"],
             "PoolRuntimes":{"Managed":"v4.0","Unmanaged":"","Legacy":"v2.0","Unreadable":null,"Orphan":"v4.0"}}
            """, Service("IisGlobalCleanup+Inventory"))!;
        var snapshot = Model("IisUtilityManagementEngine+Snapshot", inventory, "fixture");
        var observed = Property<IReadOnlyDictionary<string, string?>>(snapshot, "PoolRuntimes");
        Check(observed.GetValueOrDefault("managed") == "v4.0" && observed["Unmanaged"] == "" &&
            observed["Legacy"] == "v2.0" && observed["Unreadable"] is null && !observed.ContainsKey("Missing"),
            "Inventory lost the distinction between managed, legacy, unmanaged and unknown values.");

        const BindingFlags methods = BindingFlags.Static | BindingFlags.NonPublic;
        var options = inventory.GetType().Assembly.GetType("GenericWeb.DeploymentManager.UI.Utilities.IisPoolRuntimeOptions", true)!;
        string Display(string? value) => (string)options.GetMethod("Display", methods)!.Invoke(null, [value])!;
        string[] Choices(string current) => (string[])options.GetMethod("ForExisting", methods)!.Invoke(null, [current])!;
        Check(Display(null) == "Unknown" && Display("") == "No Managed Code" && Display("v4.0") == "CLR v4.0",
            "Unknown, unmanaged and CLR v4.0 must have distinct labels.");
        foreach (var current in new[] { "", "v4.0", "v2.0", "custom" })
            Check(Choices(current).Contains(Display(current)), "The dialog cannot preselect the observed runtime: " + current);

        var validate = Service("IisUtilityManagementEngine").GetMethod("RequireApprovedPoolRuntime", methods)!;
        void AssertChange(string pool, string? expected, string runtime, bool allowed)
        {
            var json = JsonSerializer.Serialize(new { Action = "edit-pool", Pool = pool, ExpectedRuntime = expected, Runtime = runtime });
            var change = JsonSerializer.Deserialize(json, Service("IisUtilityManagementEngine+Change"))!;
            try { validate.Invoke(null, [snapshot, change]); }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException && !allowed) { return; }
            Check(allowed, "A stale, unknown, absent or unchanged runtime was approved for " + pool);
        }
        AssertChange("MANAGED", "v4.0", "", true);
        AssertChange("Unmanaged", "", "v4.0", true);
        AssertChange("Legacy", "v2.0", "v4.0", true);
        AssertChange("Managed", "", "v4.0", false);
        AssertChange("Managed", "v4.0", "v4.0", false);
        AssertChange("Unreadable", null, "v4.0", false);
        AssertChange("Missing", "", "v4.0", false);
        AssertChange("Orphan", "v4.0", "", false);
        Console.WriteLine("PASS — pool runtime inventory, edit choices and exact before-value guard.");
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
