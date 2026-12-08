using System.Diagnostics;
using System.Reflection;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static class SessionLogTests
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static void CheckSnapshot()
    {
        var path = Path.GetTempFileName();
        try
        {
            const string sql = "[UTILITY][SQL] catalog ready";
            const string iis = "[UTILITY][IIS] website ready";
            var original = string.Join("\r\n", sql, iis, "Session complete", "");
            File.WriteAllText(path, original);
            var previewType = typeof(LogPreviewReader).Assembly.GetType("GenericWeb.DeploymentManager.Services.LogUtilityPreview", true)!;
            var preview = Activator.CreateInstance(previewType, nonPublic: true)!;
            var batch = LogPreviewReader.ReadBatch(path, 0, initial: true);
            previewType.GetMethod("Append", Members)!.Invoke(preview, [batch.Text]);
            string[] Lines(string category) => ((Array)previewType.GetMethod("Filter", Members)!.Invoke(preview, [category, "", false])!)
                .Cast<object>().Select(entry => (string)entry.GetType().GetProperty("Text")!.GetValue(entry)!).ToArray();
            Check(Lines("SQL").SequenceEqual([sql]) && Lines("IIS").SequenceEqual([iis]), "SQL and IIS filters did not isolate their sample lines.");
            Check(LogPreviewReader.ReadSnapshotTextAsync(path).GetAwaiter().GetResult() == original, "The full log source lost unfiltered session lines.");
            Console.WriteLine("PASS — SQL/IIS previews filter independently, and the full-copy reader returns the complete original session.");
        }
        finally { File.Delete(path); }
    }

    internal static void CheckShortcut(Form utility)
    {
        var button = utility.Controls.Find("SessionLogButton", true).OfType<Button>().Single();
        Check(button.Enabled && button.TabStop && !string.IsNullOrWhiteSpace(button.AccessibleName) &&
            button.Text == "Session log", "Session log must be keyboard-accessible and available during read-only work.");
        for (var parent = button.Parent; parent is not null; parent = parent.Parent)
            Check(parent is not TabPage, "The log shortcut is hidden inside a particular workspace tab.");

        var fired = 0;
        EventHandler handler = (_, _) => fired++;
        var request = utility.GetType().BaseType!.GetEvent("SessionLogRequested", Members)!;
        request.GetAddMethod(nonPublic: true)!.Invoke(utility, [handler]);
        try { typeof(Button).GetMethod("OnClick", Members)!.Invoke(button, [EventArgs.Empty]); }
        finally { request.GetRemoveMethod(nonPublic: true)!.Invoke(utility, [handler]); }
        Check(fired == 1, "Clicking the shortcut must request the session viewer exactly once.");
    }

    internal static void RunViewer()
    {
        var previous = Environment.GetEnvironmentVariable("GWDM_APPDATA_ROOT");
        var folder = Directory.CreateTempSubdirectory("GWD-UtilityLogTest-");
        try
        {
            Environment.SetEnvironmentVariable("GWDM_APPDATA_ROOT", folder.FullName);
            using var wizard = (Form)Activator.CreateInstance(typeof(WizardForm), Members, null, [false], null)!;
            // This owner stays hidden. Only the synthetic log viewer is opened.
            _ = wizard.Handle;
            var owner = wizard.GetType();
            var service = (LogService)owner.GetField("_logService", Members)!.GetValue(wizard)!;
            var archive = Path.Combine(folder.FullName, "Logs", "Fixture-Archived.log");
            File.WriteAllText(archive, "[UTILITY][SQL] Archived entry");
            service.Write("[UTILITY][SQL] Current SQL fixture");
            service.Write("[UTILITY][IIS] Current IIS fixture");

            var open = owner.GetMethod("OpenIndependentLogUtility", Members, null, [typeof(string)], null)!;
            Form Open(string area)
            {
                open.Invoke(wizard, [area]);
                return (Form)owner.GetField("_logUtilityWindow", Members)!.GetValue(wizard)!;
            }

            using var viewer = Open("SQL");
            var type = viewer.GetType();
            T Field<T>(string name) => (T)type.GetField(name, Members)!.GetValue(viewer)!;
            var sessions = Field<ComboBox>("_sessions");
            var filter = Field<ComboBox>("_filter");
            var live = Field<CheckBox>("_live");
            var useText = Field<CheckBox>("_filterText");
            var search = Field<TextBox>("_search");
            string SelectedPath() => (string)type.GetMethod("SelectedPath", Members)!.Invoke(viewer, null)!;
            PumpUntil(() => sessions.Items.Cast<object>().Any(item => item.ToString() == Path.GetFileName(archive)) &&
                !Field<bool>("_reading"));
            Check(SelectedPath() == service.LogFile && Equals(filter.SelectedItem, "SQL") && live.Checked,
                "Opening from SQL did not show the current session's SQL lines.");

            sessions.SelectedItem = sessions.Items.Cast<object>().Single(item => item.ToString() == Path.GetFileName(archive));
            live.Checked = false;
            search.Text = "fixture archive only";
            useText.Checked = true;
            Check(SelectedPath() == archive, "The historical file was not selected for this fixture.");
            owner.GetMethod("OpenIndependentLogUtility", Members, null, Type.EmptyTypes, null)!.Invoke(wizard, null);
            Check(SelectedPath() == archive && !live.Checked && useText.Checked, "Ordinary log navigation discarded a historical view.");
            Check(ReferenceEquals(viewer, Open("IIS")), "Opening from IIS created a second log viewer.");
            Check(SelectedPath() == service.LogFile && Equals(filter.SelectedItem, "IIS") && live.Checked &&
                !useText.Checked && search.Text.Length == 0,
                "Opening from IIS retained an archived file, paused tail, or text filter.");
            var former = service.LogFile;
            var current = service.StartNewSession();
            service.Write("[UTILITY][SQL] Rotated SQL fixture");
            service.Write("[UTILITY][IIS] Rotated IIS fixture");
            Check(current != former && SelectedPath() == current && ReferenceEquals(viewer, Open("SQL")) &&
                SelectedPath() == current && Equals(filter.SelectedItem, "SQL"), "The reused viewer pinned the previous log after rotation.");
            PumpUntil(() => Field<string>("_path") == current && !Field<bool>("_reading"));
            var visible = Field<Array>("_visible").Cast<object>()
                .Select(row => (string)row.GetType().GetProperty("Text")!.GetValue(row)!).ToArray();
            Check(visible.Any(line => line.Contains("Rotated SQL fixture")) &&
                visible.All(line => !line.Contains("Rotated IIS fixture") && !line.Contains("Archived entry")),
                "The rendered SQL preview retained rows from another area or session.");
            Console.WriteLine("PASS — SQL/IIS reuse the same active log viewer across archived selections, filters and session rotation.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GWDM_APPDATA_ROOT", previous);
            folder.Delete(recursive: true);
        }
    }

    private static void PumpUntil(Func<bool> done)
    {
        var elapsed = Stopwatch.StartNew();
        while (!done())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("The isolated log viewer did not finish reading its fixture.");
            Application.DoEvents();
            Thread.Sleep(10);
        }
    }

    private static void Check(bool valid, string detail)
    {
        if (!valid) throw new InvalidOperationException(detail);
    }
}
