using System.ComponentModel;
using System.Data;
using System.Globalization;
using System.Reflection;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static class UtilityTestRunner
{
    [STAThread]
    private static void Main(string[] args)
    {
        switch (args)
        {
            case []:
                SqlUtilityWorkspaceTests.Run();
                SqlUtilityWorkspaceTests.RunAdministration();
                break;
            case ["--sql-administration"]: SqlUtilityWorkspaceTests.RunAdministration(); break;
            case ["--iis"]:
                IisReceiptTests.Run();
                UtilityStatusFixture.CheckForms();
                IisBindingFixture.CheckProjection();
                IisPoolRuntimeTests.Run();
                IisActionStateFixture.Check();
                IisWorkspaceTests.Run();
                break;
            case ["--iis-bindings-only"]: IisBindingFixture.CheckProjection(); break;
            case ["--iis-runtime-only"]: IisPoolRuntimeTests.Run(); break;
            case ["--iis-state-only"]: IisActionStateFixture.Check(); break;
            case ["--perf03-hash-retry"]: Perf03HashRetryFixture.Run(); break;
            case ["--utility-status-only"]: UtilityStatusFixture.Check(); break;
            case ["--utility-status"]: UtilityStatusFixture.Check(); UtilityStatusFixture.CheckForms(); break;
            case ["--session-log"]: SessionLogTests.RunViewer(); break;
            case ["--source-identity"]: SourceIdentityFixture.Run(); break;
            case ["--project-session"]: ProjectSessionFixture.Run(); break;
            case ["--portable"]:
                IisReceiptTests.Run();
                UtilityStatusFixture.Check();
                IisBindingFixture.CheckProjection();
                IisPoolRuntimeTests.Run();
                IisActionStateFixture.Check();
                SessionLogTests.CheckSnapshot();
                break;
            default: throw new ArgumentException("Unknown utility test selection.");
        }
    }
}

internal static partial class SqlUtilityWorkspaceTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Assembly Product = typeof(CommandRunner).Assembly;
    private static readonly Type SqlForm = Product.GetType("GenericWeb.DeploymentManager.UI.Utilities.IndependentSqlUtilityForm", true)!;
    private static readonly DateTime Created = new(2026, 3, 12);

    internal static void Run()
    {
        var canMutate = false;
        using var form = OpenUnshown(() => canMutate);
        SessionLogTests.CheckShortcut(form);
        VerifyProjectHandoff();
        canMutate = true;
        var grid = Field<DataGridView>(form, "_databases");
        var tree = Field<TreeView>(form, "_tree");
        var editor = Field<RichTextBox>(form, "_editor");
        // Native selection events need handles. Showing the form would start real discovery.
        _ = form.Handle;
        _ = grid.Handle;
        _ = tree.Handle;
        _ = editor.Handle;

        var a = Database("Catalog_A", 5);
        var b = Database("Catalog_B", 6);
        var locked = Database("Unavailable", 7, accessible: false);
        var spec = Model("SqlUtilityConnectionSpec", "FixtureServer", true, "", "", false);
        var server = Model("SqlUtilityServer", "FixtureServer", "FixtureMachine", "16", "Fixture");
        var master = Database("master", 1);
        var catalog = Inventory(server, a, b, locked, master);
        void Publish(object inventory, object? previous) => Call(form, "PublishCatalog", spec, inventory, previous);

        Publish(catalog, null);
        Check(Target(form) is null && grid.SelectedRows.Count == 0,
            "A newly populated catalog chose an implicit target.");
        grid.CurrentCell = grid.Rows[0].Cells[0];
        RaiseGridKeyUp(grid, Keys.Tab);
        Check(Target(form) is null, "Receiving focus and a Tab key release implicitly chose the first row.");

        var system = tree.Nodes[0].Nodes[0].Nodes.Cast<TreeNode>().Single(n => n.Text == "System Databases");
        Check(!system.IsExpanded && Equals(system.Nodes[0].Tag, master),
            "System databases are not grouped in their own collapsed branch.");
        tree.SelectedNode = (TreeNode)Call(form, "FindDatabaseNode", "Catalog_A")!;
        Check(ReferenceEquals(Target(form), a) && GridName(grid) == "Catalog_A" && Equals(tree.SelectedNode?.Tag, a),
            "The selected tree target and highlighted row disagree.");

        var rowB = grid.Rows.Cast<DataGridViewRow>().Single(r => ReferenceEquals(r.Tag, b));
        PreviewGridKey(grid, Keys.Down);
        grid.CurrentCell = rowB.Cells[0];
        RaiseGridKeyUp(grid, Keys.Down);
        Check(ReferenceEquals(Target(form), b) && Equals(tree.SelectedNode?.Tag, b),
            "Moving the grid's current row by keyboard did not move the operation target.");

        grid.Sort(grid.Columns[0], ListSortDirection.Descending);
        Check(ReferenceEquals(Target(form), b) && GridName(grid) == "Catalog_B",
            "Sorting the rows changed the active database or its highlight.");

        var nodeA = tree.Nodes[0].Nodes[0].Nodes.Cast<TreeNode>().Single(n => Equals(n.Tag, a));
        tree.SelectedNode = nodeA;
        Check(ReferenceEquals(Target(form), a) && GridName(grid) == "Catalog_A",
            "The tree selection did not update the grid and operation target.");

        var databaseMenu = Field<ContextMenuStrip>(form, "_databaseMenu");
        Check(nodeA.ContextMenuStrip == databaseMenu && grid.ContextMenuStrip == databaseMenu &&
            tree.Nodes[0].ContextMenuStrip == tree.Nodes[0].Nodes[0].ContextMenuStrip &&
            tree.Nodes[0].ContextMenuStrip != databaseMenu, "Menus must match their target scope.");
        var logMenu = databaseMenu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "Transaction Log");
        foreach (var name in new[] { "Clear Log...", "Shrink Log...", "Log Backup..." })
            Check(logMenu.DropDownItems.Cast<ToolStripItem>().Any(item => item.Text == name), "Missing log command " + name);
        editor.Clear();
        databaseMenu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == "New Query").PerformClick();
        Check(ReferenceEquals(Target(form), a) &&
            Field<TabControl>(form, "_workspace").SelectedTab == Field<TabPage>(form, "_queryPage"),
            "New Query opened outside the selected database editor.");

        var unavailable = grid.Rows.Cast<DataGridViewRow>().Single(r => ReferenceEquals(r.Tag, locked));
        PreviewGridKey(grid, Keys.End);
        grid.CurrentCell = unavailable.Cells[0];
        RaiseGridKeyUp(grid, Keys.End);
        Check(Target(form) is null && !Field<Button>(form, "_run").Enabled,
            "An inaccessible row retained the previous execution target.");

        Publish(catalog, b);
        Check(ReferenceEquals(Target(form), b) && GridName(grid) == "Catalog_B", "Catalog refresh lost the same database identity.");
        Publish(Inventory(server, a, Database("Catalog_B", 12), locked), b);
        Check(Target(form) is null, "Catalog refresh approved a different database with the same name.");
        Publish(Inventory(server, a, Database("Catalog_B", 6, created: Created.AddDays(1)), locked), b);
        Check(Target(form) is null, "Catalog refresh approved a recreated database with a reused ID.");
        Publish(catalog, null);

        var objectModel = Model("SqlUtilityObject", 17, "dbo", "Order]Lines", "Tables");
        var tagType = SqlForm.GetNestedType("ObjectTarget", BindingFlags.NonPublic)!;
        var objectNode = new TreeNode("dbo.Order]Lines") { Tag = Construct(tagType, "Catalog_A", objectModel) };
        nodeA = tree.Nodes[0].Nodes[0].Nodes.Cast<TreeNode>().Single(n => Equals(n.Tag, a));
        nodeA.Nodes.Clear();
        nodeA.Nodes.Add(objectNode);
        tree.SelectedNode = objectNode;
        const string original = "SELECT 41 AS OriginalSentinel;";
        editor.Text = original;
        Call(form, "PrepareSelect");
        var run = Field<Button>(form, "_run");
        Check(editor.Text.StartsWith(original, StringComparison.Ordinal) &&
            editor.SelectedText.Trim() == "SELECT TOP (100) * FROM [dbo].[Order]]Lines];" &&
            ReferenceEquals(Target(form), a), "Prepare SELECT must preserve existing text and select only the appended statement.");
        Check(run.Text == "Run selection" && run.AccessibleName == run.Text, "The execution action does not describe selected text.");
        editor.Select(0, 0);
        Check(run.Text == "Run entire script" && run.AccessibleName == run.Text, "Removing the selection did not relabel execution.");

        VerifyQueryHistory(form, tree);
        Console.WriteLine("PASS — SQL utility target, query output provenance and prepared selection (in-memory catalogs, no SQL connection).");
    }

    private static void VerifyProjectHandoff()
    {
        using var form = OpenUnshown(() => false);
        _ = form.Handle;
        var server = Field<ComboBox>(form, "_instance");
        var auth = Field<ComboBox>(form, "_auth");
        var user = Field<TextBox>(form, "_user");
        var password = Field<TextBox>(form, "_password");
        var connect = Field<Button>(form, "_connect");
        var editor = Field<RichTextBox>(form, "_editor");
        var header = (TableLayoutPanel)server.Parent!.Parent!;
        var originalScript = editor.Text = "SELECT 123;";
        var declared = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder
        {
            DataSource = "project-instance", InitialCatalog = "project-catalog", UserID = "fixture-login",
            Password = "fixture-value", TrustServerCertificate = true
        };
        var seed = Model("SqlUtilityProjectDefaults", "Fixture", declared);
        void Offer(bool requested) => Call(form, "OfferProjectDefaults", seed, requested);
        void CheckLayout()
        {
            form.PerformLayout();
            var root = (TableLayoutPanel)header.Parent!;
            root.PerformLayout();
            header.PerformLayout();
            var height = root.GetRowHeights()[1];
            Check(height > 0 && height < form.ClientSize.Height / 2 && header.Height <= height,
                "SQL connection toolbar leaves excessive space above the catalog.");
        }

        Offer(false);
        Check(server.Text == declared.DataSource && auth.SelectedIndex == 1 && user.Text == declared.UserID &&
            password.Text == declared.Password && connect.Enabled && Target(form) is null, "Idle window lost the project connection defaults.");
        CheckLayout();
        server.Text = "operator-instance";
        Check(password.TextLength == 0 && !Field<CheckBox>(form, "_trust").Checked && !connect.Enabled &&
            Field<string?>(form, "_projectConnectionTemplate") is null, "Changing the target retained credentials/TLS or enabled an incomplete login.");
        Offer(false);
        Check(server.Text == "operator-instance" && password.TextLength == 0, "Reactivating the window replaced an operator edit.");
        auth.SelectedIndex = 0;
        Check(connect.Enabled, "Windows authentication waited for SQL credentials.");
        CheckLayout();
        Offer(true);
        Check(server.Text == declared.DataSource && password.Text == declared.Password && editor.Text == originalScript,
            "Explicit project handoff discarded the editor or failed to apply the current credentials.");

        var inventory = Inventory(Model("SqlUtilityServer", "verified", "machine", "16", "fixture"), Database("catalog", 5));
        var spec = Model("SqlUtilityConnectionSpec", "verified", true, "", "", false);
        Call(form, "PublishCatalog", spec, inventory, null);
        Offer(false);
        Check(ReferenceEquals(Field<object>(form, "_session"), spec), "Activating an open workspace replaced a verified session.");
        Offer(true);
        Check(Field<object?>(form, "_session") is null && editor.Text == originalScript, "Explicit retargeting reused earlier verification.");
    }

    private static void VerifyQueryHistory(Form form, TreeView tree)
    {
        var origin = Field<Label>(form, "_resultContext");
        var tabs = Field<TabControl>(form, "_results");
        var started = new DateTime(2026, 3, 12, 11, 27, 19);
        using var rows = new DataTable("Probe");
        rows.Columns.Add("Marker", typeof(string));
        rows.Rows.Add("FromCatalogA");
        void Show(string database, DateTime time, bool selectionOnly, bool completed, bool cancelled, DataTable[] tables)
        {
            var result = Model("SqlUtilityScriptResult", tables, "Test message", completed, cancelled);
            Call(form, "ShowQueryOutput", "FixtureServer", database, time, selectionOnly, result);
        }
        Show("Catalog_A", started, true, true, false, [rows]);
        var first = origin.Text;
        Check(HasContext(first, "Catalog_A", started, "Selection", "Completed"), "Completed query output lacks its execution identity.");
        tree.SelectedNode = (TreeNode)Call(form, "FindDatabaseNode", "Catalog_B")!;
        Check(origin.Text == first &&
            tabs.TabPages.Count == 2 && ReferenceEquals(tabs.TabPages[1].Controls.OfType<DataGridView>().Single().DataSource, rows),
            "Changing targets discarded the old results or relabeled them as the current database.");
        Call(form, "InvalidateConnection");
        Check(origin.Text == first && tabs.TabPages.Count == 2, "Disconnecting relabeled or erased earlier query output.");

        var later = started.AddMinutes(1);
        Show("Catalog_B", later, false, false, true, []);
        Check(HasContext(origin.Text, "Catalog_B", later, "Entire script", "Cancelled"),
            "Cancelled output lost its execution identity or was shown as successful.");
        Show("Catalog_B", later.AddMinutes(1), false, false, false, []);
        Check(HasContext(origin.Text, "Catalog_B", later.AddMinutes(1), "Entire script", "Failed"),
            "Failed output lost its execution identity or was shown as successful.");
    }

    private static bool HasContext(string text, string database, DateTime started, string scope, string outcome) =>
        new[] { "FixtureServer", database, started.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture), scope, outcome }
            .All(part => text.Contains(part, StringComparison.OrdinalIgnoreCase));

    private static Form OpenUnshown(Func<bool> canMutate)
    {
        var ctor = SqlForm.GetConstructors(Instance).Single();
        var mutate = typeof(SqlUtilityWorkspaceTests).GetMethod(nameof(RejectMutation), BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate(ctor.GetParameters()[2].ParameterType);
        return (Form)ctor.Invoke([new CommandRunner(), canMutate, mutate, null]);
    }

    private static Task RejectMutation(Func<CancellationToken, Task> action, CancellationToken token, bool ownsLease) =>
        throw new InvalidOperationException("This fixture must never run an administrative operation.");

    private static object Database(string name, int id, bool accessible = true, DateTime? created = null) =>
        Model("SqlUtilityDatabase", name, accessible ? "ONLINE" : "OFFLINE", "SIMPLE", false, accessible, 1d, id, created ?? Created);

    private static object Inventory(object server, params object[] databases)
    {
        var typed = Array.CreateInstance(databases[0].GetType(), databases.Length);
        Array.Copy(databases, typed, databases.Length);
        return Model("SqlUtilityInventory", server, typed);
    }

    private static object Model(string name, params object[] args) =>
        Construct(Product.GetType("GenericWeb.DeploymentManager.Services." + name, true)!, args);

    private static object Construct(Type type, params object[] args) =>
        Activator.CreateInstance(type, Instance, binder: null, args: args, culture: null)!;

    private static object? Call(Form form, string member, params object?[] args) =>
        SqlForm.GetMethod(member, Instance)!.Invoke(form, args);
    private static T Field<T>(Form form, string name) => (T)SqlForm.GetField(name, Instance)!.GetValue(form)!;
    private static object? Target(Form form) => SqlForm.GetProperty("ActiveDatabase", Instance)!.GetValue(form);
    private static string? GridName(DataGridView grid) =>
        grid.SelectedRows.Count == 1 ? grid.SelectedRows[0].Cells[0].Value as string : null;

    private static void RaiseGridKeyUp(DataGridView grid, Keys key) =>
        typeof(DataGridView).GetMethod("OnKeyUp", Instance)!.Invoke(grid, [new KeyEventArgs(key)]);

    private static void PreviewGridKey(DataGridView grid, Keys key) =>
        typeof(Control).GetMethod("OnPreviewKeyDown", Instance)!.Invoke(grid, [new PreviewKeyDownEventArgs(key)]);

    private static void Check(bool condition, string failure)
    {
        if (!condition) throw new InvalidOperationException(failure);
    }
}
