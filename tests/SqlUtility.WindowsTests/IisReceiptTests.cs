using System.Reflection;
using System.Text.Json;
using GenericWeb.DeploymentManager.Services;
using static GenericWeb.DeploymentManager.SqlUtility.WindowsTests.IisBindingFixture;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static class IisReceiptTests
{
    private static readonly Type Receipt = typeof(CommandRunner).Assembly.GetType(
        "GenericWeb.DeploymentManager.UI.Utilities.IisOperationReceipt", true)!;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;

    internal static void Run()
    {
        object? last = null;
        void RunOperation(Func<Task<string?>> run, bool cleanup = false)
        {
            Action<object> publish = receipt => last = receipt;
            var pending = (Task)Receipt.GetMethod("RecordAsync", Static)!.Invoke(null,
                ["Change HTTP binding for Alpha", "Old endpoint 8080; new endpoint 8181", run, cleanup, CancellationToken.None, publish])!;
            pending.GetAwaiter().GetResult();
        }
        var before = DateTimeOffset.Now;
        RunOperation(() => Task.FromResult<string?>("backup-fixture"));
        Require(last is not null && Property<string>(last, "Outcome") == "Verified" &&
            Property<string>(last, "Details").Contains("backup-fixture") &&
            Property<string>(last, "Details").Contains("8181") && Property<string>(last, "Summary").Contains("Alpha") &&
            Property<DateTimeOffset>(last, "Recorded") >= before, "Verified receipt did not retain backup, scope and time.");
        RunOperation(() => Task.FromResult<string?>(null));
        Require(Property<string>(last!, "Outcome") == "Verified", "A verified runtime action was classified as empty cleanup.");
        RunOperation(() => Task.FromResult<string?>(null), cleanup: true);
        Require(Property<string>(last!, "Outcome") == "No change", "An already-empty server was recorded as changed.");
        try { RunOperation(() => Task.FromException<string?>(new IOException("Failed to verify Alpha."))); }
        catch (IOException) { }
        Require(Property<string>(last!, "Outcome") == "Failed / unverified" &&
            Property<string>(last!, "Details").Contains("Failed to verify Alpha."), "Missing unverified outcome or error.");
        try { RunOperation(() => Task.FromCanceled<string?>(new CancellationToken(true))); }
        catch (OperationCanceledException) { }
        Require(Property<string>(last!, "Outcome") == "Cancelled", "Cancelled mutation was recorded as verified.");
        try { RunOperation(() => Task.FromException<string?>(new OperationCanceledException("Provider timed out."))); }
        catch (OperationCanceledException) { }
        Require(Property<string>(last!, "Outcome") == "Failed / unverified",
            "An unsignalled provider failure was attributed to cancellation.");

        string Describe(object fixture, bool all = false)
        {
            var change = JsonSerializer.Deserialize(JsonSerializer.Serialize(fixture), Service("IisUtilityManagementEngine+Change"))!;
            return (string)Receipt.GetMethod("Describe", Static)!.Invoke(null, [change, all])!;
        }
        var endpoint = Describe(new { Action = "edit-binding", Site = "Alpha", SiteId = 21, Ip = "[::1]", Port = 8181, Host = "local.test" });
        Require(endpoint.Contains("Alpha (ID 21)") && endpoint.Contains("[::1]:8181:local.test"), "HTTP receipt omitted exact endpoint or site identity.");
        var group = new { Action = "delete-bindings", Bindings = new[] { new { Site = "Alpha", SiteId = 21, Protocol = "http", Information = "*:80:" } } };
        Require(Describe(group).Contains("Alpha") && Describe(group, true).Contains("all 1 HTTP(S) bindings"),
            "Server-wide and selected endpoint receipts have ambiguous scopes.");
        Console.WriteLine("PASS — IIS receipt scope, timestamp, backup, verified/no-change/cancelled/unverified outcomes.");
    }

    internal static void CheckForm(Form form)
    {
        var type = form.GetType();
        var receipt = Receipt.GetMethod("Create", Static)!.Invoke(null, ["Start website Alpha (ID 21)", "Verified", "Fixture confirmation"]);
        type.GetMethod("PublishOperation", Instance)!.Invoke(form, [receipt]);
        var text = (TextBox)type.GetField("_operationSummary", Instance)!.GetValue(form)!;
        var details = (Button)type.GetField("_operationDetails", Instance)!.GetValue(form)!;
        var saved = text.Text;
        var tabs = (TabControl)type.GetField("_tabs", Instance)!.GetValue(form)!;
        tabs.SelectedIndex = 0;
        type.GetMethod("InvalidateInventory", Instance)!.Invoke(form, []);
        type.GetMethod("RefreshCommands", Instance)!.Invoke(form, []);
        Require(saved.Contains("Alpha (ID 21)") && text.Text == saved && details.Enabled,
            "An inventory invalidation or tab switch erased the previous verified receipt.");
        type.GetField("_snapshot", Instance)!.SetValue(form, Model("IisUtilityManagementEngine+Snapshot", Inventory(), "fixture"));
        type.GetField("_inventoryValid", Instance)!.SetValue(form, true);
        const string title = "Review fixture scope";
        using var dismiss = new System.Windows.Forms.Timer { Interval = 25 };
        var sawReview = false;
        dismiss.Tick += (_, _) =>
        {
            var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.Text == title);
            if (dialog is null) return;
            dismiss.Stop();
            sawReview = true;
            dialog.DialogResult = DialogResult.Cancel;
        };
        dismiss.Start();
        var proposed = JsonSerializer.Deserialize("""{"Action":"backup"}""", Service("IisUtilityManagementEngine+Change"))!;
        ((Task)type.GetMethod("ExecuteAsync", Instance)!.Invoke(form, [proposed, "Fixture preview", title])!).GetAwaiter().GetResult();
        Require(sawReview && text.Text == saved, "Dismissing the review overwrote the previous operation.");
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
