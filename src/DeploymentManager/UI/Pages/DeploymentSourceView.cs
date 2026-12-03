using GenericWeb.DeploymentManager.Services;
using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager.UI.Pages;

internal sealed class DeploymentSourceView : UserControl
{
    internal TextBox Source { get; }
    internal Button Browse { get; }
    internal Button ImportZip { get; }
    internal CheckBox LockSource { get; }
    private readonly Label _technologyMark;
    private readonly Label _technologyName;
    private readonly ToolTip _databaseDetail = new();
    internal ComboBox StartupProject { get; }
    internal TextBox App { get; }
    internal TextBox Database { get; }
    internal Button DatabaseSettings { get; }
    internal Label DatabaseStatus { get; }
    internal ComboBox BuildMode { get; }
    internal ComboBox TargetMode { get; }
    internal Label ModeMeaning { get; }
    internal TextBox PreparedPublish { get; }
    internal Button BrowsePreparedPublish { get; }
    internal Label PreparedValidation { get; }
    internal Label DependencySummary { get; }
    internal ComboBox DependencyPolicy { get; }
    internal Button OpenDependencies { get; }
    private readonly TableLayoutPanel _form;
    private readonly int _preparedFolderRow;
    private readonly int _preparedValidationRow;
    private bool? _preparedModeVisible;
    internal Label SourceTestResult { get; }
    internal Button RecheckSource { get; }
    internal Button PrepareVerifiedPackage { get; }

    internal DeploymentSourceView(string sourceFolder, bool sourceLocked, string applicationName,
        string databaseName, string selectedBuildMode, string selectedDependencyMode,
        string readyPublishFolder, string targetModeValue = "Local Server", string databaseMode = "Unknown")
    {
        Dock = DockStyle.Top;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        TabStop = false;
        var form = _form = FormGrid();
        Source = new TextBox { Text = sourceFolder, Dock = DockStyle.Fill, ReadOnly = true, TabStop = false, BackColor = SystemColors.Window };
        Browse = new Button { Text = "Browse source...", AutoSize = true };
        LockSource = new CheckBox { Text = sourceLocked ? "Source locked" : "Lock source", AutoSize = true, Checked = sourceLocked, Margin = new Padding(8, 7, 3, 3) };
        ImportZip = new Button { Text = "Import ZIP...", AutoSize = true };
        ImportZip.Enabled = Browse.Enabled = !sourceLocked;
        var sourceRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 4 };
        sourceRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); sourceRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); sourceRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        sourceRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        sourceRow.Controls.Add(Source, 0, 0); sourceRow.Controls.Add(Browse, 1, 0); sourceRow.Controls.Add(ImportZip, 2, 0); sourceRow.Controls.Add(LockSource, 3, 0);

        StartupProject = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, Enabled = false, FormattingEnabled = true };
        App = new TextBox { Text = applicationName, Width = 260 };
        _technologyMark = new Label { AutoSize = true, Text = "?", TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = Color.White, BackColor = Color.DimGray, Padding = new Padding(6, 3, 6, 3), AccessibleName = "Technology icon" };
        _technologyName = new Label { AutoSize = true, Text = "Technology not detected", MaximumSize = new Size(460, 0),
            Margin = new Padding(5, 5, 3, 3), AccessibleName = "Detected technology" };
        Database = new TextBox { Text = databaseName, Width = 190, ReadOnly = true, TabStop = false, AccessibleName = "Database name or file" };
        DatabaseSettings = new Button { Text = "Review database settings", AutoSize = true, Visible = false };
        DatabaseStatus = new Label { Text = databaseMode, AutoSize = true, MaximumSize = new Size(800, 0), Margin = new Padding(3, 7, 3, 3) };
        Disposed += (_, _) => _databaseDetail.Dispose();
        BuildMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
        BuildMode.Items.AddRange(new object[] { "Fast Local Test", "Fast IIS Update", "Full IIS Deploy", "Visual Studio prepared", "Prepared IIS Publish" });
        BuildMode.SelectedItem = BuildMode.Items.Cast<object>().FirstOrDefault(x => string.Equals(x.ToString(), selectedBuildMode, StringComparison.OrdinalIgnoreCase)) ?? BuildMode.Items[0];
        TargetMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
        TargetMode.Items.AddRange(new object[] { "Local Server", "Remote IIS Server" });
        TargetMode.SelectedItem = targetModeValue == "Remote IIS Server" ? "Remote IIS Server" : "Local Server";
        ModeMeaning = new Label { AutoSize = true, MaximumSize = new Size(800, 0), ForeColor = Color.DarkOrange };
        PreparedPublish = new TextBox { Text = readyPublishFolder, Dock = DockStyle.Fill };
        BrowsePreparedPublish = new Button { Text = "Browse prepared publish...", AutoSize = true };
        var preparedPublishRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        preparedPublishRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); preparedPublishRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        preparedPublishRow.Controls.Add(PreparedPublish, 0, 0); preparedPublishRow.Controls.Add(BrowsePreparedPublish, 1, 0);
        PreparedValidation = new Label { AutoSize = true, MaximumSize = new Size(800, 0), ForeColor = Color.DimGray, Text = "Select Prepared IIS Publish mode to validate a prebuilt IIS artifact." };

        DependencySummary = new Label { AutoSize = true, MaximumSize = new Size(720, 0), Text = selectedDependencyMode };
        DependencyPolicy = new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList,Width=180};
        DependencyPolicy.Items.AddRange(GenericWeb.DeploymentManager.Models.BuildDependencyModes.Choices.Cast<object>().ToArray());
        DependencyPolicy.SelectedItem=selectedDependencyMode;
        OpenDependencies = new Button { Text = "Dependency settings...", AutoSize = true };

        AddRow(form, "Source folder", sourceRow);
        AddRow(form, "Startup web project", StartupProject);
        AddRow(form, "Application name", Wrap(App, _technologyMark, _technologyName));
        AddRow(form, "Database (name / type / status)", Wrap(Database, DatabaseStatus, DatabaseSettings));
        AddRow(form, "Deployment target", TargetMode);
        AddRow(form, "Build / deployment mode", BuildMode);
        AddRow(form, "Selected behavior", ModeMeaning);
        _preparedFolderRow = form.RowCount;
        AddRow(form, "Prepared publish folder", preparedPublishRow);
        _preparedValidationRow = form.RowCount;
        AddRow(form, "Prepared publish validation", PreparedValidation);
        AddRow(form, "Dependency policy", Wrap(DependencyPolicy, DependencySummary, OpenDependencies));
        SourceTestResult = new Label { AutoSize = true, MaximumSize = new Size(800, 0), ForeColor = Color.DimGray, Text = "Automatic source preflight starts as soon as a valid source folder is selected." };
        RecheckSource = new Button { Text = "Re-check source / publish", AutoSize = true };
        var preflightPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        PrepareVerifiedPackage = new Button { Text = "Prepare technology package", AutoSize = true, Enabled = false };
        preflightPanel.Controls.Add(RecheckSource);
        preflightPanel.Controls.Add(PrepareVerifiedPackage);
        preflightPanel.Controls.Add(SourceTestResult);
        AddRow(form, "Automatic source preflight", preflightPanel);
        Controls.Add(form);
        SetPreparedMode(string.Equals(selectedBuildMode, "Prepared IIS Publish", StringComparison.OrdinalIgnoreCase));
    }

    // Local technology symbols require no external image assets or network access.
    internal void SetTechnology(WebTechnologyEvidence? evidence, bool prepared = false, bool checking = false)
    {
        var kind = evidence?.Kind ?? (prepared && !checking ? WebTechnologyKind.AspNetCore : WebTechnologyKind.Unknown);
        var (symbol, color) = kind switch
        {
            WebTechnologyKind.AspNetCore or WebTechnologyKind.AspNetFramework or WebTechnologyKind.AspNetWebsite => (".NET", Color.FromArgb(81, 43, 212)),
            WebTechnologyKind.BlazorWebAssembly => ("WASM", Color.FromArgb(81, 43, 212)),
            WebTechnologyKind.StaticWeb => ("HTML", Color.FromArgb(179, 66, 26)),
            WebTechnologyKind.JavaScriptFrontend or WebTechnologyKind.JavaScriptServer => ("JS", Color.FromArgb(116, 86, 0)),
            WebTechnologyKind.PhpExcluded => ("PHP", Color.DimGray),
            _ => ("?", Color.DimGray)
        };
        _technologyMark.Text = symbol;
        _technologyMark.BackColor = GwdUi.HighContrast ? SystemColors.Window : color;
        _technologyMark.ForeColor = GwdUi.HighContrast ? SystemColors.WindowText : Color.White;
        _technologyName.Text = checking ? "Detecting technology..." :
            evidence is not null ? evidence.Name + (evidence.Frameworks.Length == 0 ? "" : " — " + string.Join(", ", evidence.Frameworks)) :
            (prepared ? "ASP.NET Core (prepared publish)" : "Technology not detected");
        _technologyMark.AccessibleName = _technologyName.Text;
    }

    internal void SetDatabaseDetail(string detail)
    {
        DatabaseStatus.AccessibleDescription = detail;
        _databaseDetail.SetToolTip(DatabaseStatus, detail);
        _databaseDetail.SetToolTip(Database, detail);
    }

    internal void AddBuildCleanupSettings(GenericWeb.DeploymentManager.Models.DeploymentProfile profile, Action changed, Func<Task> showStatus)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        void Toggle(string text, bool initial, Action<bool> set)
        {
            var check = new CheckBox { Text = text, AutoSize = true, Checked = initial };
            check.CheckedChanged += (_, _) => { set(check.Checked); changed(); };
            panel.Controls.Add(check);
        }
        var config = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
        config.Items.AddRange(new object[] { "Debug", "Release" });
        config.SelectedItem = profile.LocalBuildConfiguration;
        config.SelectedIndexChanged += (_, _) => { profile.LocalBuildConfiguration = (string)config.SelectedItem!; changed(); };
        panel.Controls.Add(Wrap(new Label { Text = "Local Build Configuration", AutoSize = true }, config));
        panel.Controls.Add(new Label { AutoSize = true, Text = "Generic local ASP.NET Core: direct build by default. Change Stable Workspace Sync in Software Settings." });
        Toggle("Automatically Clean Old Test Artifacts", profile.AutomaticallyCleanOldTestArtifacts, value => profile.AutomaticallyCleanOldTestArtifacts = value);
        var retention = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
        retention.Items.AddRange(new object[] { 2, 3, 7 });
        retention.SelectedItem = profile.TestArtifactRetentionDays;
        retention.SelectedIndexChanged += (_, _) => { profile.TestArtifactRetentionDays = (int)retention.SelectedItem!; changed(); };
        panel.Controls.Add(Wrap(new Label { Text = "Retention Period (days)", AutoSize = true }, retention));
        Toggle("Background Cleanup After Success", profile.BackgroundCleanupAfterSuccess, value => profile.BackgroundCleanupAfterSuccess = value);
        Toggle("Backup Previous Build", profile.CreateBackupBeforeDeployment, value => profile.CreateBackupBeforeDeployment = value);
        Toggle("Retain previous deployment for this project", profile.KeepPreviousDeploymentForRollback, value => profile.KeepPreviousDeploymentForRollback = value);
        panel.Controls.Add(new Label { AutoSize = true, Text = "Application backups are eligible for cleanup after seven days or the longer period selected on Review." });
        var status = new Button { AutoSize = true, Text = "Cleanup status..." };
        status.Click += async (_, _) => await showStatus();
        panel.Controls.Add(status);
        AddRow(_form, "Build & Cleanup Settings", panel);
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
