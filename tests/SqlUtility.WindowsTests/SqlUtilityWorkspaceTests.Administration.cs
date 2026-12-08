namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static partial class SqlUtilityWorkspaceTests
{
    internal static void RunAdministration()
    {
        CheckLogRecoveryPolicy();
        var canMutate = false;
        using var form = OpenUnshown(() => canMutate);
        var workspace = Field<TabControl>(form, "_workspace");
        var services = Field<DataGridView>(form, "_sqlServices");
        var logins = Field<DataGridView>(form, "_securityLogins");
        var users = Field<DataGridView>(form, "_securityUsers");
        _ = form.Handle;
        _ = workspace.Handle;
        ToolStripItem Item(string name) => Field<ToolStripItem>(form, name);
        void CheckGroup(DataGridView grid, string menu, params string[] fields)
        {
            foreach (var field in fields)
            {
                var group = Item(field).OwnerItem as ToolStripDropDownButton;
                Check(group?.Text == menu && group.AccessibleName == menu &&
                    group.Owner is { TabStop: true, CanOverflow: true } bar && !string.IsNullOrWhiteSpace(bar.AccessibleName) &&
                    ReferenceEquals(bar.Parent, grid.Parent), field + " is missing from its keyboard-accessible command group.");
            }
        }

        var scan = Field<ToolStripButton>(form, "_scanServices");
        var use = Field<ToolStripButton>(form, "_useInstance");
        Check(scan.Owner == use.Owner && scan.Owner?.Parent == services.Parent &&
            scan.DisplayStyle == ToolStripItemDisplayStyle.ImageAndText && use.DisplayStyle == ToolStripItemDisplayStyle.ImageAndText,
            "The direct service scan and instance selection commands lost their shared labelled toolbar.");
        CheckGroup(services, "Service controls", "_startService", "_stopService", "_restartService");
        CheckGroup(services, "Authentication", "_mixedMode", "_resetSa");
        CheckGroup(services, "SQL Express setup", "_downloadExpress", "_installExpress");
        CheckGroup(logins, "Accounts", "_newLogin", "_resetLogin");
        CheckGroup(logins, "Database access", "_newScopedLogin", "_mapUser");
        CheckGroup(users, "Direct roles", "_grantRole", "_revokeRole");

        workspace.SelectedTab = workspace.TabPages.Cast<TabPage>().Single(tab => tab.Text == "Instances & services");
        _ = services.Handle;
        var registration = Model("SqlUtilityInstanceService+Registration", "UIFIX", "TestId", "Express", "16");
        var running = Model("SqlUtilityInstanceService+ServiceRow", registration, "MSSQL$UIFIX", "Database Engine",
            "Running", 42u, 3, "fixture.exe");
        var index = services.Rows.Add(@".\UIFIX", "MSSQL$UIFIX", "Database Engine", "Running");
        services.Rows[index].Tag = running;
        services.ClearSelection();
        Call(form, "RefreshCommands");
        Check(scan.Enabled && !use.Enabled && !Item("_stopService").Enabled, "An unselected service became actionable.");
        services.Rows[index].Selected = true;
        Call(form, "RefreshCommands");
        Check(use.Enabled && !Item("_stopService").Enabled && !Item("_installExpress").Enabled,
            "A selected service bypassed the application mutation gate.");
        canMutate = true;
        Call(form, "RefreshCommands");
        Check(!Item("_startService").Enabled && Item("_stopService").Enabled && Item("_restartService").Enabled &&
            Item("_mixedMode").Enabled && Item("_resetSa").Enabled, "Running service actions lost their state checks.");
        use.PerformClick();
        Check(workspace.SelectedIndex == 0 && Field<ComboBox>(form, "_instance").Text == @".\UIFIX",
            "Use instance did not set the selected endpoint and return to the connection page.");

        var refresh = Field<Button>(form, "_scanSecurity");
        Check(!refresh.Enabled && !Item("_newLogin").Enabled, "Security commands were enabled before connecting.");
        var db = Database("ScopeA", 5);
        var server = Model("SqlUtilityServer", "FixtureServer", Environment.MachineName, "16", "Express");
        var spec = Model("SqlUtilityConnectionSpec", @".\UIFIX", true, "", "", false);
        Call(form, "PublishCatalog", spec, Inventory(server, db), null);
        var tree = Field<TreeView>(form, "_tree");
        _ = tree.Handle;
        tree.SelectedNode = (TreeNode)Call(form, "FindDatabaseNode", "ScopeA")!;
        workspace.SelectedTab = Field<TabPage>(form, "_securityPage");
        _ = logins.Handle;
        _ = users.Handle;
        var login = Model("SqlUtilityEngine+SecurityLogin", 10, "TestLogin", "AA", "SQL_LOGIN", false, "ScopeA", Created, true, false, "");
        var user = Model("SqlUtilityEngine+SecurityUser", 12, "TestUser", "AA", "SQL_USER", "INSTANCE", Created, "");
        var stamp = Model("SqlUtilityEngine+CatalogStamp", 5, Created, Guid.NewGuid(), Guid.NewGuid(), "ONLINE", false);
        var snapshot = Model("SqlUtilityEngine+SecuritySnapshot", server, db, stamp, true, true, Singleton(login), Singleton(user));
        SqlForm.GetField("_securityInventory", Instance)!.SetValue(form, snapshot);
        var loginRow = logins.Rows[logins.Rows.Add("TestLogin")];
        var userRow = users.Rows[users.Rows.Add("TestUser")];
        loginRow.Tag = login;
        userRow.Tag = user;
        loginRow.Selected = userRow.Selected = true;
        Call(form, "RefreshCommands");
        string[] securityCommands = ["_newLogin", "_resetLogin", "_newScopedLogin", "_mapUser", "_grantRole", "_revokeRole"];
        Check(refresh.Enabled && securityCommands.All(name => Item(name).Enabled),
            "Fresh local administrator inventory did not enable the selected login and user workflows.");
        users.ClearSelection();
        Call(form, "RefreshCommands");
        Check(!Item("_grantRole").Enabled && !Item("_revokeRole").Enabled && Item("_resetLogin").Enabled,
            "Clearing a user selection did not isolate its role commands from login actions.");
        Call(form, "InvalidateSecurityInventory");
        Call(form, "RefreshCommands");
        Check(refresh.Enabled && securityCommands.All(name => !Item(name).Enabled),
            "Stale security inventory allowed a change or prevented a read-only refresh.");
        Console.WriteLine("PASS — SQL instances, service and security command placement, navigation and eligibility.");
    }

    private static void CheckLogRecoveryPolicy()
    {
        var engine = Product.GetType("GenericWeb.DeploymentManager.Services.SqlUtilityEngine", true)!;
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var policy = engine.GetMethod("RequiresLogBackup", flags)!;
        var action = engine.GetNestedType("LogOperation", System.Reflection.BindingFlags.NonPublic)!;
        bool RequiresBackup(string operation, string model) =>
            (bool)policy.Invoke(null, [Enum.Parse(action, operation), model])!;
        foreach (var model in new[] { "FULL", "BULK_LOGGED" })
        {
            Check(RequiresBackup("Clear", model) && RequiresBackup("Backup", model), "Log recovery chain lost its required backup.");
            Check(!RequiresBackup("Shrink", model), "Shrinking a log should only resize its selected file.");
        }
        Check(!RequiresBackup("Clear", "SIMPLE") && !RequiresBackup("Shrink", "SIMPLE"), "Unexpected log backup in SIMPLE recovery.");
        foreach (var (operation, model) in new[] { ("Backup", "SIMPLE"), ("Clear", "UNKNOWN") })
        {
            try { RequiresBackup(operation, model); }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is IOException) { continue; }
            throw new InvalidOperationException("Unsupported log operation was accepted: " + operation + " / " + model);
        }
    }

    private static Array Singleton(object value)
    {
        var items = Array.CreateInstance(value.GetType(), 1);
        items.SetValue(value, 0);
        return items;
    }
}
