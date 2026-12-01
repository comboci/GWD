using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager.UI.Pages;

internal sealed class DeploymentSourceView : UserControl
{
    internal TextBox Source { get; }
    internal Button Browse { get; }
    internal CheckBox LockSource { get; }
    internal Button SaveProfile { get; }
    internal Button LoadProfile { get; }
    internal Button ExportSource { get; }
    internal Label DetectedRoot { get; }
    internal TextBox App { get; }
    internal TextBox SiteInput { get; }
    internal TextBox Database { get; }
    internal ComboBox BuildMode { get; }
    internal Label ModeMeaning { get; }
    internal TextBox PreparedPublish { get; }
    internal Button BrowsePreparedPublish { get; }
    internal Label PreparedValidation { get; }
    internal Label DependencySummary { get; }
    internal Button OpenDependencies { get; }
    private readonly TableLayoutPanel _form;
    private readonly int _preparedFolderRow;
    private readonly int _preparedValidationRow;
    private bool? _preparedModeVisible;
    internal Label SourceTestResult { get; }
    internal Button RecheckSource { get; }

    internal DeploymentSourceView(string sourceFolder, bool sourceLocked, string applicationName,
        string siteName, string databaseName, string selectedBuildMode, string selectedDependencyMode,
        string readyPublishFolder, string repositoryFolder, string workspaceRoot)
    {
        Dock = DockStyle.Top;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        TabStop = false;
        var form = _form = FormGrid();
        Source = new TextBox { Text = sourceFolder, Dock = DockStyle.Fill, ReadOnly = true, TabStop = false, BackColor = SystemColors.Window };
        Browse = new Button { Text = "Browse source...", AutoSize = true };
        LockSource = new CheckBox { Text = sourceLocked ? "Source locked" : "Lock source", AutoSize = true, Checked = sourceLocked, Margin = new Padding(8, 7, 3, 3) };
        Browse.Enabled = !sourceLocked;
        SaveProfile = new Button { Text = "Save Profile", AutoSize = true };
        LoadProfile = new Button { Text = "Load Profile", AutoSize = true };
        ExportSource = new Button { Text = "Export Clean Source ZIP", AutoSize = true };
        // The quick actions and menu commands invoke the same live controls.
        // Parenting them also gives them normal focus and disposal lifetimes.
        foreach (var action in new Control[] { SaveProfile, LoadProfile, LockSource, ExportSource })
            action.Margin = new Padding(2, 1, 3, 3);
        var profileActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = true, FlowDirection = FlowDirection.LeftToRight };
        profileActions.Controls.AddRange(new Control[] { SaveProfile, LoadProfile, LockSource, ExportSource });
        var sourceRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        sourceRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); sourceRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        sourceRow.Controls.Add(Source, 0, 0); sourceRow.Controls.Add(Browse, 1, 0);

        DetectedRoot = new Label { AutoSize = true, MaximumSize = new Size(850, 0), ForeColor = Color.DimGray };
        App = new TextBox { Text = applicationName, Width = 260 };
        SiteInput = new TextBox { Text = siteName, Width = 260 };
        Database = new TextBox { Text = databaseName, Width = 260 };
        BuildMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
        BuildMode.Items.AddRange(new object[] { "Fast Local Test", "Fast IIS Update", "Full IIS Deploy", "Visual Studio prepared", "Prepared IIS Publish" });
        BuildMode.SelectedItem = BuildMode.Items.Cast<object>().FirstOrDefault(x => string.Equals(x.ToString(), selectedBuildMode, StringComparison.OrdinalIgnoreCase)) ?? BuildMode.Items[0];
        ModeMeaning = new Label { AutoSize = true, MaximumSize = new Size(800, 0), ForeColor = Color.DarkOrange };
        PreparedPublish = new TextBox { Text = readyPublishFolder, Dock = DockStyle.Fill };
        BrowsePreparedPublish = new Button { Text = "Browse prepared publish...", AutoSize = true };
        var preparedPublishRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        preparedPublishRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); preparedPublishRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        preparedPublishRow.Controls.Add(PreparedPublish, 0, 0); preparedPublishRow.Controls.Add(BrowsePreparedPublish, 1, 0);
        PreparedValidation = new Label { AutoSize = true, MaximumSize = new Size(800, 0), ForeColor = Color.DimGray, Text = "Select Prepared IIS Publish mode to validate a prebuilt IIS artifact." };

        DependencySummary = new Label { AutoSize = true, MaximumSize = new Size(720, 0), Text = selectedDependencyMode };
        OpenDependencies = new Button { Text = "Dependency settings...", AutoSize = true };

        AddRow(form, "Profile actions", profileActions);
        AddRow(form, "Source folder", sourceRow);

        AddRow(form, "Detected source root", DetectedRoot);
        AddRow(form, "Application name", App);
        AddRow(form, "IIS site name", SiteInput);
        AddRow(form, "Database name", Database);
        AddRow(form, "Build / deployment mode", BuildMode);
        AddRow(form, "Selected behavior", ModeMeaning);
        _preparedFolderRow = form.RowCount;
        AddRow(form, "Prepared publish folder", preparedPublishRow);
        _preparedValidationRow = form.RowCount;
        AddRow(form, "Prepared publish validation", PreparedValidation);
        AddRow(form, "Dependencies", Wrap(DependencySummary, OpenDependencies));
        SourceTestResult = new Label { AutoSize = true, MaximumSize = new Size(800, 0), ForeColor = Color.DimGray, Text = "Automatic source preflight starts as soon as a valid source folder is selected." };
        RecheckSource = new Button { Text = "Re-check source / publish", AutoSize = true };
        var preflightPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        preflightPanel.Controls.Add(RecheckSource);
        preflightPanel.Controls.Add(SourceTestResult);
        AddRow(form, "Automatic source preflight", preflightPanel);
        Controls.Add(form);
        SetPreparedMode(string.Equals(selectedBuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase));
    }

    internal void SetPreparedMode(bool prepared)
    {
        if (_preparedModeVisible == prepared) return;
        _preparedModeVisible = prepared;
        _form.SuspendLayout();
        try
        {
            foreach (var row in new[] { _preparedFolderRow, _preparedValidationRow })
            {
                for (var column = 0; column < 2; column++)
                    if (_form.GetControlFromPosition(column, row) is { } control) control.Visible = prepared;
                _form.RowStyles[row].SizeType = prepared ? SizeType.AutoSize : SizeType.Absolute;
                _form.RowStyles[row].Height = 0;
            }
        }
        finally { _form.ResumeLayout(true); }
    }
}
