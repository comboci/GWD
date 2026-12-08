using System.Reflection;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static class UtilityStatusFixture
{
    const string Namespace = "GenericWeb.DeploymentManager.UI.Utilities.";
    const BindingFlags Members = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

    internal static void Check()
    {
        var assembly = typeof(CommandRunner).Assembly;
        var readiness = assembly.GetType(Namespace + "UtilityReadiness", true)!;
        var describe = assembly.GetType(Namespace + "UtilityWorkspaceStatus", true)!
            .GetMethod("Describe", BindingFlags.Static | BindingFlags.NonPublic)!;
        string Text(string state, string? phase = null, bool mayRequestChanges = true, bool cancelling = false) =>
            (string)describe.Invoke(null, [Enum.Parse(readiness, state), phase, mayRequestChanges, cancelling])!;
        foreach (var (state, label) in new[] { ("SqlDisconnected", "SQL not connected"), ("SqlVerified", "SQL connection verified"),
            ("IisNotScanned", "IIS not scanned"), ("IisNeedsScan", "IIS inventory unverified"), ("IisLoaded", "IIS inventory loaded") })
        {
            Require(Text(state) == label && Text(state, mayRequestChanges: false).Contains(label + "  ·  Read-only"), state);
        }
        Require(Text("IisNeedsScan", "Scanning IIS").Contains("unverified  ·  Scanning IIS"), "scan activity");
        var busy = Text("IisNeedsScan", "Cleaning IIS", false);
        Require(busy.Contains("Cleaning IIS") && busy.Contains("New changes paused") && !busy.Contains("Read-only"), "own active change");
        Require(Text("SqlDisconnected", "Connecting to SQL", true, true).Contains("Cancellation requested"), "cancelled connection");
        Console.WriteLine("PASS SQL/IIS readiness, active operations, cancellation and independent GWD change gate.");
    }

    internal static void CheckForms()
    {
        bool changesAllowed = true;
        Form Open(string name, bool sql)
        {
            var ctor = typeof(CommandRunner).Assembly.GetType(Namespace + name, true)!.GetConstructors(Members).Single();
            var reject = typeof(UtilityStatusFixture).GetMethod(nameof(RejectMutation), BindingFlags.Static | BindingFlags.NonPublic)!
                .CreateDelegate(ctor.GetParameters()[sql ? 2 : 3].ParameterType);
            Func<bool> allowed = () => changesAllowed;
            return (Form)ctor.Invoke(sql ? [new CommandRunner(), allowed, reject, null] : [new CommandRunner(), Path.GetTempPath(), allowed, reject]);
        }
        // Keep both forms unshown so their automatic SQL/IIS discovery never starts.
        using var sql = Open("IndependentSqlUtilityForm", true);
        using var iis = Open("IndependentIisUtilityForm", false);
        var workspace = sql.GetType().BaseType!;
        string Mode(Form form) => ((Label)workspace.GetField("Mode", Members)!.GetValue(form)!).Text;
        void Refresh(Form form) => workspace.GetMethod("RefreshState", Members)!.Invoke(form, null);
        Require(Mode(sql) == "SQL not connected" && Mode(iis) == "IIS not scanned", "initial forms");
        var connect = (Button)sql.GetType().GetField("_connect", Members)!.GetValue(sql)!;
        Require(!connect.Enabled, "empty server cannot connect");
        ((ComboBox)sql.GetType().GetField("_instance", Members)!.GetValue(sql)!).Text = "Fixture";
        changesAllowed = false;
        Refresh(sql); Refresh(iis);
        Require(Mode(sql).Contains("Read-only") && Mode(iis).Contains("Read-only"), "external change gate");
        Require(((Button)iis.GetType().GetField("_scan", Members)!.GetValue(iis)!).Enabled &&
            connect.Enabled, "independent read-only entry points");
        changesAllowed = true;
        var spec = IisBindingFixture.Model("SqlUtilityConnectionSpec", "Fixture", true, "", "", false);
        var server = IisBindingFixture.Model("SqlUtilityServer", "Fixture", "fixture", "16", "Test");
        var empty = Array.CreateInstance(IisBindingFixture.Service("SqlUtilityDatabase"), 0);
        var inventory = IisBindingFixture.Model("SqlUtilityInventory", server, empty);
        sql.GetType().GetMethod("PublishCatalog", Members)!.Invoke(sql, [spec, inventory, null]);
        Refresh(sql);
        Require(Mode(sql) == "SQL connection verified", "verified SQL session");
        sql.GetType().GetMethod("InvalidateConnection", Members)!.Invoke(sql, null);
        Require(Mode(sql) == "SQL not connected", "invalidated SQL refresh");
        var snapshot = IisBindingFixture.Model("IisUtilityManagementEngine+Snapshot", IisBindingFixture.Inventory(), "fixture");
        iis.GetType().GetField("_snapshot", Members)!.SetValue(iis, snapshot);
        iis.GetType().GetField("_inventoryValid", Members)!.SetValue(iis, true);
        Refresh(iis);
        Require(Mode(iis) == "IIS inventory loaded", "verified IIS inventory");
        string? reviewing = null, applying = null;
        Func<CancellationToken, Task> work = _ =>
        {
            reviewing = Mode(iis);
            changesAllowed = false;
            workspace.GetMethod("SetWorkPhase", Members)!.Invoke(iis, ["Cleaning IIS"]);
            iis.GetType().GetMethod("InvalidateInventory", Members)!.Invoke(iis, null);
            applying = Mode(iis);
            return Task.CompletedTask;
        };
        var result = (Task<bool>)workspace.GetMethod("WorkAsync", Members)!.Invoke(iis, ["Reviewing IIS cleanup", work, false])!;
        Require(reviewing?.Contains("Reviewing IIS cleanup") == true, "review before approval");
        Require(applying?.Contains("unverified") == true && applying.Contains("Cleaning IIS") && !applying.Contains("Read-only"), "in-flight IIS change");
        Require(result.GetAwaiter().GetResult() && Mode(iis).Contains("unverified") && Mode(iis).Contains("Read-only") &&
            !Mode(iis).Contains("Cleaning"), "completed IIS change awaiting a new scan");
        Console.WriteLine("PASS native utility status and command availability (fixture data only).");
    }

    private static Task RejectMutation(Func<CancellationToken, Task> work, CancellationToken token, bool ownsLease) =>
        throw new InvalidOperationException("The status fixture attempted an administrative operation.");
    private static void Require(bool condition, string check)
    {
        if (!condition) throw new InvalidOperationException("Workspace status regression: " + check);
    }
}
