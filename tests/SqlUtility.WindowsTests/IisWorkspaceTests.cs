using System.Reflection;
using GenericWeb.DeploymentManager.Services;
using static GenericWeb.DeploymentManager.SqlUtility.WindowsTests.IisBindingFixture;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static class IisWorkspaceTests
{
    private static readonly Type IisForm = typeof(CommandRunner).Assembly.GetType(
        "GenericWeb.DeploymentManager.UI.Utilities.IndependentIisUtilityForm", true)!;

    internal static void Run()
    {
        var ctor = IisForm.GetConstructors(Instance).Single();
        var rejectMutation = typeof(IisWorkspaceTests).GetMethod(nameof(RejectMutation), BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate(ctor.GetParameters()[3].ParameterType);
        var canMutate = false;
        using var form = (Form)ctor.Invoke([new CommandRunner(), Path.GetTempPath(), (Func<bool>)(() => canMutate), rejectMutation]);
        SessionLogTests.CheckShortcut(form);
        canMutate = true;
        // Shown starts an actual IIS scan. Create only native handles used by the fixture.
        _ = form.Handle;
        var inventory = Inventory();
        Field("_inventoryValid").SetValue(form, true);
        Field("_snapshot").SetValue(form, Model("IisUtilityManagementEngine+Snapshot", inventory, "fixture"));
        CheckWebsiteBindings(form, inventory, allowed => canMutate = allowed);
        CheckStateControls(form, allowed => canMutate = allowed);
        CheckPortEvidence(form);
        CheckMaintenance(form);
        IisReceiptTests.CheckForm(form);
        Console.WriteLine("PASS — scoped website bindings, stale port evidence and global maintenance placement.");
    }

    private static void CheckStateControls(Form form, Action<bool> setGate)
    {
        var inventory = Inventory();
        var sites = Get<DataGridView>(form, "_sites");
        var pools = Get<DataGridView>(form, "_pools");
        var tabs = Get<TabControl>(form, "_tabs");
        var poolNames = new[] { "Idle", "InUse", "Unobserved" };
        inventory.GetType().GetProperty("Pools")!.SetValue(inventory, poolNames);
        inventory.GetType().GetProperty("ReferencedPools")!.SetValue(inventory, new[] { "InUse" });
        inventory.GetType().GetProperty("PoolRuntimes")!.SetValue(inventory, new Dictionary<string, string?> { ["Idle"] = "v4.0", ["InUse"] = "" });
        var site = Property<Array>(inventory, "Sites").GetValue(0)!;
        site.GetType().GetProperty("HasSingleRoot")!.SetValue(site, true);
        Field("_snapshot").SetValue(form, Model("IisUtilityManagementEngine+Snapshot", inventory, "fixture"));
        DataGridViewRow Add(DataGridView grid, string name, string state, object target)
        {
            var index = grid.Rows.Add(name, state);
            var row = grid.Rows[index]; row.Tag = target;
            return row;
        }
        void Select(DataGridView grid, params DataGridViewRow[] rows)
        {
            grid.ClearSelection();
            foreach (var row in rows) row.Selected = true;
            Call(form, "RefreshCommands");
        }
        bool Enabled(string tab, string caption) =>
            Buttons(tabs.TabPages.Cast<TabPage>().Single(page => page.Text == tab)).Single(b => b.Text == caption).Enabled;
        bool Site(string name) => Enabled("Websites", name);
        bool Pool(string name) => Enabled("Application pools", name);
        var alpha = Add(sites, First, "Stopped", Model("IisUtilityManagementEngine+SiteTarget", First, 21L));
        var archive = Add(sites, Second, "Started", Model("IisUtilityManagementEngine+SiteTarget", Second, 22L));
        Select(sites, alpha);
        Check(Site("Start") && Site("Physical path...") && !Site("Stop") && !Site("Restart"), "Actions for a stopped website do not match its observed state.");
        Select(sites, archive);
        Check(!Site("Start") && !Site("Physical path...") && Site("Stop") && Site("Restart"), "Actions for a running website do not match its observed state.");
        Select(sites, alpha, archive);
        Check(!Site("Start") && !Site("Stop") && !Site("Delete selected"), "A mixed-state selection offered a single-site operation or delete.");
        Check(Get<TextBox>(form, "_siteActionHint").Text.Contains("stopped", StringComparison.OrdinalIgnoreCase),
            "The site selection hint did not explain the required state.");
        archive.Cells[1].Value = "Stopped";
        Select(sites, alpha, archive);
        Check(Site("Delete selected") && !Site("Physical path..."), "A multi-site stopped selection offered incorrect actions.");
        var idle = Add(pools, "Idle", "Stopped", "Idle");
        var used = Add(pools, "InUse", "Stopped", "InUse");
        var unknown = Add(pools, "Unobserved", "Stopped", "Unobserved");
        Select(pools, idle);
        Check(Pool("Edit runtime") && Pool("Delete selected") && Pool("Start") && !Pool("Recycle"), "A stopped, unused pool cannot be managed as expected.");
        var initialRuntime = "";
        using (var closeDialog = new System.Windows.Forms.Timer { Interval = 50 })
        {
            closeDialog.Tick += (_, _) =>
            {
                var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(open => open.Modal);
                if (dialog is null) return;
                closeDialog.Stop();
                var selector = dialog.Controls.OfType<TableLayoutPanel>().SelectMany(panel => panel.Controls.OfType<ComboBox>()).SingleOrDefault();
                initialRuntime = selector?.Text ?? "";
                dialog.DialogResult = DialogResult.Cancel;
            };
            closeDialog.Start();
            ((Task)Call(form, "PoolSettingsAsync", true)!).GetAwaiter().GetResult();
        }
        Check(initialRuntime == "CLR v4.0", "The runtime editor did not preselect this pool's verified CLR version.");
        Select(pools, used);
        Check(!Pool("Delete selected") && !Pool("Edit runtime"), "The UI offered removal or a runtime edit for a referenced pool.");
        var explanation = Get<TextBox>(form, "_poolActionHint");
        Check(explanation.TabStop && explanation.ReadOnly && explanation.Text.Contains("referenced", StringComparison.OrdinalIgnoreCase),
            "The referenced-pool restriction was not explained in a keyboard-accessible control.");
        Select(pools, unknown);
        Check(!Pool("Edit runtime"), "Missing runtime evidence enabled editing.");
        idle.Cells[1].Value = "Starting";
        Select(pools, idle);
        Check(!Pool("Start") && !Pool("Stop") && !Pool("Recycle") && !Pool("Edit runtime"), "An indeterminate pool state enabled management.");
        idle.Cells[1].Value = "Started";
        Select(pools, idle);
        Check(Pool("Recycle") && Pool("Stop") && !Pool("Start"), "A running pool did not offer the correct actions.");
        setGate(false);
        Call(form, "RefreshCommands");
        Check(!Pool("Recycle") && !Pool("Stop"), "A closed mutation gate allowed a state transition.");
        setGate(true);
        Field("_inventoryValid").SetValue(form, false);
        Call(form, "RefreshCommands");
        Check(!Pool("Stop") && !Site("Delete selected"), "A stale inventory allowed management.");
        Field("_inventoryValid").SetValue(form, true);
        Call(form, "RefreshCommands");
    }

    private static void CheckWebsiteBindings(Form form, object inventory, Action<bool> setMutationGate)
    {
        var global = Get<DataGridView>(form, "_bindings");
        _ = global.Handle;
        foreach (var target in Targets(inventory))
        {
            var name = Property<string>(target, "Site");
            var protocol = Property<string>(target, "Protocol");
            var row = global.Rows.Add(name, "Stopped", protocol, "*", 8081, "");
            global.Rows[row].Tag = target;
            if (name == First && protocol == "https")
                global.Rows[row].Cells[4].Value = 443;
        }
        object Site(string name, long id) => Model("IisUtilityManagementEngine+SiteTarget", name, id);
        Form Open(string name, long id) => (Form)Call(form, "CreateSiteBindingsDialog", Site(name, id))!;
        using var scoped = Open(First, 21);
        var grid = (DataGridView)scoped.Controls.Find("WebsiteBindingRows", true).Single();
        _ = grid.Handle;
        typeof(Form).GetMethod("OnShown", Instance)!.Invoke(scoped, [EventArgs.Empty]);
        var edit = (Button)scoped.Controls.Find("EditWebsiteHttpBinding", true).Single();
        Check(grid.Rows.Count == 2 && grid.Rows.Cast<DataGridViewRow>().All(r =>
            Property<string>(r.Tag!, "Site") == First && Property<long>(r.Tag!, "SiteId") == 21),
            "The site view must contain only the chosen site's HTTP(S) rows.");
        Check(!edit.Enabled && grid.SelectedRows.Count == 0, "The site view approved an implicit binding selection.");
        void Select(string protocol)
        {
            var row = grid.Rows.Cast<DataGridViewRow>().Single(r => Property<string>(r.Tag!, "Protocol") == protocol);
            grid.ClearSelection();
            grid.CurrentCell = row.Cells[0];
            row.Selected = true;
        }
        Select("http");
        Check(edit.Enabled, "A single selected HTTP binding cannot be edited.");
        Select("https");
        Check(!edit.Enabled, "An HTTPS certificate binding enabled the HTTP editor.");
        setMutationGate(false);
        Select("http");
        Check(!edit.Enabled, "A closed mutation gate allowed editing the scoped binding.");
        setMutationGate(true);
        Select("https");
        Select("http");
        typeof(Button).GetMethod("OnClick", Instance)!.Invoke(edit, [EventArgs.Empty]);
        Check(scoped.DialogResult == DialogResult.OK && scoped.Tag is not null &&
            Property<long>(scoped.Tag, "SiteId") == 21 && Property<string>(scoped.Tag, "Information") == "*:08081:",
            "The site picker passed a reconstructed binding or a target belonging to a different site.");
        Check(global.Rows.Count == 3, "Opening a website view filtered the server inventory.");

        using var empty = Open("Empty", 23);
        var none = (DataGridView)empty.Controls.Find("WebsiteBindingRows", true).Single();
        Check(none.Rows.Count == 0, "An empty site inherited a binding from a different site.");
        using var differentIdentity = Open(First, 22);
        var mismatched = (DataGridView)differentIdentity.Controls.Find("WebsiteBindingRows", true).Single();
        Check(mismatched.Rows.Count == 0, "A recycled site name or ID alone matched a different website.");
    }

    private static void CheckPortEvidence(Form form)
    {
        var entry = Get<NumericUpDown>(form, "_port");
        var detail = Get<TextBox>(form, "_detail");
        entry.Value = 8081;
        long Revision() => Get<long>(form, "_portInspectionRevision");
        var started = DateTimeOffset.Now;
        const string evidence = "Fixture listener evidence for A";
        bool Publish(long ticket, int port, CancellationToken token = default) =>
            (bool)Call(form, "PublishPortInspection", ticket, port, started, new IisPortSafety.Result(false, false, false, evidence), token)!;
        var first = Revision();
        Check(Publish(first, 8081) && detail.Text.Contains(evidence) && detail.Text.Contains("8081"),
            "A successful check did not identify the inspected port and detail.");
        Check(detail.Text.Contains(started.ToString("yyyy-MM-dd HH:mm:ss zzz")), "A successful result omitted its local check time.");
        entry.Value = 8082;
        Check(!detail.Text.Contains(evidence) && !Publish(first, 8081) && !detail.Text.Contains(evidence),
            "An old completion or a prior result survived a port change.");
        entry.Value = 8081;
        Check(!Publish(first, 8081), "Changing A to B and back republished an obsolete inspection of A.");
        var active = Revision();
        Check(!Publish(active, 8081, new CancellationToken(canceled: true)), "A cancelled probe published new evidence.");
        Check(!Publish(active, 8081), "A late completion overwrote a cancelled inspection.");
        var fresh = Revision();
        Check(Publish(fresh, 8081), "A fresh result was rejected.");
        var edit = entry.Controls.OfType<TextBox>().Single();
        edit.Text = "";
        Check(!detail.Text.Contains(evidence) && !Publish(fresh, 8081) && !Get<Button>(form, "_inspectPort").Enabled,
            "An incomplete numeric edit retained old evidence or allowed inspection.");
        var ports = Get<DataGridView>(form, "_ports");
        var index = ports.Rows.Add("127.0.0.1", 8090, "");
        typeof(DataGridView).GetMethod("OnCellDoubleClick", Instance)!.Invoke(ports, [new DataGridViewCellEventArgs(1, index)]);
        Check(entry.Value == 8090 && !detail.Text.Contains(evidence) && detail.Text.Contains("8090"),
            "Choosing a listener row displayed the previous port's evidence.");
        var selected = Revision();
        Check(Publish(selected, 8090), "A fresh result for the selected listener was rejected.");
        Call(form, "InvalidateInventory");
        Check(!detail.Text.Contains(evidence) && !Publish(selected, 8090), "Refresh or inventory invalidation left stale evidence visible.");
    }

    private static void CheckMaintenance(Form form)
    {
        var tabs = Get<TabControl>(form, "_tabs");
        var maintenance = tabs.TabPages.Cast<TabPage>().Single(p => p.Text == "Server maintenance");
        var bindings = tabs.TabPages.Cast<TabPage>().Single(p => p.Text == "Bindings");
        var clean = Get<Button>(form, "_clean");
        var globalDelete = Buttons(form).Single(b => b.Text.Contains("Delete all HTTP(S)", StringComparison.Ordinal));
        Check(maintenance.Contains(clean) && maintenance.Contains(globalDelete),
            "Global maintenance commands escaped the dedicated maintenance tab.");
        Check(Buttons(bindings).Any(b => b.Text == "Delete selected") && tabs.SelectedTab != maintenance,
            "The bindings tab lost its scoped deletion or opens directly into maintenance.");
        Call(form, "ShowServerMaintenance");
        Check(tabs.SelectedTab == maintenance, "The maintenance shortcut did not open the global controls.");
    }

    private static IEnumerable<Button> Buttons(Control root) => root.Controls.Cast<Control>().SelectMany(c =>
        c is Button button ? new[] { button } : Buttons(c));

    private static FieldInfo Field(string name) => IisForm.GetField(name, Instance)!;
    private static T Get<T>(Form form, string name) => (T)Field(name).GetValue(form)!;
    private static object? Call(Form form, string method, params object[] args) => IisForm.GetMethod(method, Instance)!.Invoke(form, args);
    private static void Check(bool valid, string message) { if (!valid) throw new InvalidOperationException(message); }
    private static Task RejectMutation(Func<CancellationToken, Task> work, CancellationToken ct, bool ownsLease) =>
        throw new InvalidOperationException("The isolated fixture attempted to start a management operation.");
}
