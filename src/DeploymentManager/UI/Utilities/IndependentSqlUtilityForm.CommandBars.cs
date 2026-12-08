namespace GenericWeb.DeploymentManager.UI.Utilities;

internal sealed partial class IndependentSqlUtilityForm
{
    private static ToolStrip SqlCommandBar(string name, params ToolStripItem[] items)
    {
        var bar = new ToolStrip
        {
            AccessibleName = name, Dock = DockStyle.Fill, TabStop = true, Font = GwdUi.Body,
            GripStyle = ToolStripGripStyle.Hidden, LayoutStyle = ToolStripLayoutStyle.HorizontalStackWithOverflow
        };
        bar.Items.AddRange(items);
        return bar;
    }

    private static ToolStripDropDownButton SqlCommandMenu(string caption, params ToolStripItem[] items)
    {
        var menu = new ToolStripDropDownButton(caption) { AccessibleName = caption, DisplayStyle = ToolStripItemDisplayStyle.Text };
        menu.DropDownItems.AddRange(items);
        return menu;
    }
}
