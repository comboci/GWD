using System.Reflection;
using System.Text.Json;
using GenericWeb.DeploymentManager;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class UiPerformancePhase06Tests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS: " + name);
    }

    public static void Run(string root)
    {
        // Use an isolated Windows VM/account. Wizard startup may access HKCU.
        var artifact = Path.Combine(root, "prepared");
        Directory.CreateDirectory(artifact);
        Directory.CreateDirectory(Path.Combine(artifact, "wwwroot"));
        File.WriteAllText(Path.Combine(artifact, "web.config"), "<configuration/>");
        File.WriteAllText(Path.Combine(artifact, "Example.dll"), "synthetic");
        using (var wizard = new WizardForm())
        {
            var type = typeof(WizardForm);
            FieldInfo Field(string name) => type.GetField(name, Private)!;
            MethodInfo Method(string name) => type.GetMethod(name, Private)!;
            var panel = (FlowLayoutPanel)Field("_stepPanel").GetValue(wizard)!;
            foreach (var name in new[] { "MainIisUtilityShortcut", "MainSqlUtilityShortcut", "MainLogUtilityShortcut" })
                Check(panel.Controls.Find(name, true).SingleOrDefault() is Button { TabStop: true }, "main utility shortcut: " + name);
            var p = (DeploymentProfile)Field("_profile").GetValue(wizard)!;
            p.ApplicationName = "Prepared custom application";
            p.SiteName = "Prepared custom site";
            p.DatabaseName = "Prepared custom database";
            p.BuildMode = "Prepared IIS Publish";
            p.SourceFolder = "";
            p.ReadyPublishFolder = artifact;
            Method("RebuildCurrentPage").Invoke(wizard, null);
            Check(p.ApplicationName == "Prepared custom application" && p.SiteName == "Prepared custom site" &&
                p.DatabaseName == "Prepared custom database", "prepared artifact does not erase identity without source");
            Field("_scanCompleted").SetValue(wizard, true);
            Field("_iisAutoVerified").SetValue(wizard, true);
            Method("InvalidateEnvironmentEvidence").Invoke(wizard, null);
            Check(!(bool)Field("_scanCompleted").GetValue(wizard)! &&
                !(bool)Field("_iisAutoVerified").GetValue(wizard)!, "old environment evidence invalidated");
            Field("_dependencySyncRunning").SetValue(wizard, true);
            Method("UpdateNavigationState").Invoke(wizard, null);
            Check(!((Panel)Field("_content").GetValue(wizard)!).Enabled, "profile inputs frozen during dependency work");
            Field("_dependencySyncRunning").SetValue(wizard, false);
            Method("UpdateNavigationState").Invoke(wizard, null);
            Check(((Panel)Field("_content").GetValue(wizard)!).Enabled, "profile inputs restored after work");
        }

        var layout = typeof(WizardForm).Assembly.GetType("GenericWeb.DeploymentManager.UI.Controls.ResponsiveLayout")!;
        var center = layout.GetMethod("CenteredBounds", BindingFlags.Static | BindingFlags.NonPublic)!;
        Rectangle Center(Rectangle parent, Size preferred, Rectangle area) =>
            (Rectangle)center.Invoke(null, new object[] { parent, preferred, area })!;
        Check(Center(new Rectangle(200, 100, 1000, 800), new Size(600, 400), new Rectangle(0, 0, 1920, 1040))
            == new Rectangle(400, 300, 600, 400), "utility centers within owner");
        Check(Center(new Rectangle(-1920, 0, 1920, 1080), new Size(2500, 1400), new Rectangle(-1920, 0, 1920, 1040))
            == new Rectangle(-1920, 0, 1920, 1040), "utility fits owner monitor with negative coordinates");
        Check(Center(new Rectangle(1800, 900, 500, 300), new Size(800, 600), new Rectangle(0, 0, 1920, 1040))
            == new Rectangle(1120, 440, 800, 600), "utility remains in working area near edge");
        Check(!IisPortSafety.Evaluate(80, "NSPOffice", "", [], false, false).BlocksDeployment,
            "unoccupied standard HTTP port is allowed");
        Check(IisPortSafety.Evaluate(80, "NSPOffice", "", [new("Other", "Started", "http", "*", 80, "")], true, false).BlocksDeployment,
            "standard HTTP port retains conflicting-site guard");
        Check(IisPortSafety.Evaluate(80, "NSPOffice", "", [], true, false).BlocksDeployment,
            "unexplained TCP listener on port 80 remains blocked");

        var record = new DeploymentHistoryRecord { StartedAtUtc = DateTime.UtcNow, BuildMode = null! };
        var rejected = false;
        try { DeploymentHistoryService.ReadHistoryRecord(JsonSerializer.Serialize(record)); }
        catch (JsonException) { rejected = true; }
        Check(rejected, "explicit null build mode is isolated as malformed history");
        record.BuildMode = "Fast Local Test";
        record.BuildPerformance = new BuildPerformanceHistory { Stages = null! };
        rejected = false;
        try { DeploymentHistoryService.ReadHistoryRecord(JsonSerializer.Serialize(record)); }
        catch (JsonException) { rejected = true; }
        Check(rejected, "null performance stages are isolated as malformed history");
        var log = Path.Combine(root, "same-path.log");
        File.WriteAllText(log, "original evidence");
        rejected = false;
        try { LogPreviewReader.CopySnapshotAsync(log, log).GetAwaiter().GetResult(); }
        catch (IOException) { rejected = true; }
        Check(rejected && File.ReadAllText(log) == "original evidence", "self-copy cannot replace original log");
        var fullText = "FIRST — آغاز\r\n" + new string('x', LogPreviewReader.InitialTailBytes + 100) + "\r\nLAST — پایان\r\n";
        File.WriteAllText(log, fullText, new System.Text.UTF8Encoding(true));
        Check(LogPreviewReader.ReadSnapshotTextAsync(log).GetAwaiter().GetResult() == fullText &&
            File.ReadAllText(log) == fullText, "complete clipboard text includes omitted preview, Unicode and original line endings");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            rejected = false;
            try { LogPreviewReader.ReadSnapshotTextAsync(log, cancelled.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { rejected = true; }
            Check(rejected, "cancelled full log copy fails without returning a partial snapshot");
        }
        using (var large = new FileStream(log, FileMode.Open, FileAccess.Write))
            large.SetLength(LogPreviewReader.MaxClipboardSnapshotBytes + 1L);
        rejected = false;
        try { LogPreviewReader.ReadSnapshotTextAsync(log).GetAwaiter().GetResult(); }
        catch (IOException) { rejected = true; }
        Check(rejected, "oversize full log copy is rejected, never truncated");
        File.WriteAllBytes(log, new byte[] { 0xE2, 0x82 });
        rejected = false;
        try { LogPreviewReader.ReadSnapshotTextAsync(log).GetAwaiter().GetResult(); }
        catch (System.Text.DecoderFallbackException) { rejected = true; }
        Check(rejected, "incomplete UTF-8 snapshot is rejected");
        File.WriteAllText(log, "before\0after");
        rejected = false;
        try { LogPreviewReader.ReadSnapshotTextAsync(log).GetAwaiter().GetResult(); }
        catch (IOException) { rejected = true; }
        Check(rejected, "embedded NUL is rejected rather than truncating clipboard text");
    }
}
