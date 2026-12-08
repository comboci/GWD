using GenericWeb.DeploymentManager.Models;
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
    private readonly PictureBox _technologyLogo;
    private readonly PictureBox _databaseLogo;
    private readonly Label _technologyName;
    private readonly ToolTip _databaseDetail = new();
    internal ComboBox StartupProject { get; }
    internal Button CompileEntry { get; }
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
        _technologyLogo = new SourceTechnologyLogo("Technology logo");
        _databaseLogo = new SourceTechnologyLogo("Database technology logo");
        _technologyName = new Label { AutoSize = true, Text = "Technology not detected", MaximumSize = new Size(460, 0),
            Margin = new Padding(5, 5, 3, 3), AccessibleName = "Detected technology" };
        Database = new TextBox { Text = databaseName, Width = 190, ReadOnly = true, TabStop = false, AccessibleName = "Database name or file" };
        DatabaseSettings = new Button { Text = "Database Utility...", AutoSize = true, Visible = false };
        DatabaseStatus = new Label { Text = databaseMode, AutoSize = true, MaximumSize = new Size(800, 0), Margin = new Padding(3, 7, 3, 3) };
        Disposed += (_, _) => { _databaseDetail.Dispose(); _technologyLogo.Image?.Dispose(); _databaseLogo.Image?.Dispose(); };
        BuildMode = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300, FormattingEnabled = true };
        BuildMode.Format += (_, e) => { if (e.ListItem is string mode) e.Value = BuildDependencyModes.DisplayMode(mode); };
        BuildMode.Items.AddRange(new object[] { "Fast Local Test", "Direct IIS Publish", "Fast IIS Update", "Full IIS Deploy", "Prepared IIS Publish", "Publish Only" });
        // Retired/unknown saved modes require an explicit choice, not a hidden fallback.
        BuildMode.SelectedItem = BuildMode.Items.Cast<object>().FirstOrDefault(x => string.Equals(x.ToString(), selectedBuildMode, StringComparison.OrdinalIgnoreCase));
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
        CompileEntry = new Button { Text = "Choose build entry…", AutoSize = true, Visible = selectedBuildMode == "Fast Local Test" };
        var startupRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        startupRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        startupRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        startupRow.Controls.Add(StartupProject, 0, 0);
        startupRow.Controls.Add(CompileEntry, 1, 0);
        AddRow(form, "Project or solution", startupRow);
        AddRow(form, "Application name", Wrap(App, _technologyLogo, _technologyMark, _technologyName));
        AddRow(form, "Database (name / type / status)", Wrap(Database, _databaseLogo, DatabaseStatus, DatabaseSettings));
        AddRow(form, "Deployment target", TargetMode);
        var modeRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        modeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ModeMeaning.Margin = new Padding(10, 5, 3, 3);
        modeRow.Controls.Add(BuildMode, 0, 0);
        modeRow.Controls.Add(ModeMeaning, 1, 0);
        modeRow.ClientSizeChanged += (_, _) =>
        {
            var width = Math.Max(80, modeRow.ClientSize.Width - BuildMode.Width - BuildMode.Margin.Horizontal - ModeMeaning.Margin.Horizontal - 8);
            var limit = new Size(width, 0);
            if (ModeMeaning.MaximumSize != limit) ModeMeaning.MaximumSize = limit;
        };
        AddRow(form, "Build / deployment mode", modeRow);
        _preparedFolderRow = form.RowCount;
        AddRow(form, "Prepared publish folder", preparedPublishRow);
        _preparedValidationRow = form.RowCount;
        AddRow(form, "Prepared publish validation", PreparedValidation);
        AddRow(form, "Dependency policy", Wrap(DependencyPolicy, DependencySummary, OpenDependencies));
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
        var logo = kind == WebTechnologyKind.AspNetCore ? "aspnetcore" : kind == WebTechnologyKind.BlazorWebAssembly ? "blazor" :
            kind == WebTechnologyKind.StaticWeb ? "html" : kind is WebTechnologyKind.JavaScriptFrontend or WebTechnologyKind.JavaScriptServer ? "javascript" : kind == WebTechnologyKind.PhpExcluded ? "php" : null;
        SetLogo(_technologyLogo, checking ? null : logo, _technologyName.Text);
        _technologyMark.Visible = _technologyLogo.Image is null;
    }

    internal void SetDatabaseTechnology(string technology)
    {
        var logo = technology switch
        {
            "SQL Server" => "sqlserver",
            "SQLite" => "sqlite",
            "Access" => "access",
            "Npgsql" or "PostgreSQL" => "postgresql",
            "MySqlConnector" or "MySql.Data.MySqlClient" => "mysql",
            _ => null
        };
        SetLogo(_databaseLogo, logo, technology);
    }

    private static void SetLogo(PictureBox box, string? key, string name)
    {
        if (!Equals(box.Tag, key) || box.Image is null)
        {
            var old = box.Image;
            box.Image = null;
            old?.Dispose();
            if (key is not null)
            {
                using var stream = typeof(DeploymentSourceView).Assembly.GetManifestResourceStream("Gwd.TechnologyLogos." + key + ".png");
                if (stream is not null)
                {
                    using var image = Image.FromStream(stream);
                    using var bitmap = new Bitmap(image);
                    // The embedded artwork has transparent margins, especially the square ASP.NET Core graphic.
                    var artwork = key switch
                    {
                        "aspnetcore" when bitmap.Size == new Size(591, 591) => new Rectangle(114, 131, 363, 320),
                        "sqlserver" when bitmap.Size == new Size(288, 288) => new Rectangle(1, 27, 287, 233),
                        "sqlite" when bitmap.Size == new Size(288, 288) => new Rectangle(16, 2, 256, 284),
                        _ => new Rectangle(Point.Empty, bitmap.Size)
                    };
                    box.Image = bitmap.Clone(artwork, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                }
            }
            box.Tag = key;
        }
        box.Visible = box.Image is not null;
        box.AccessibleName = name + " logo";
    }

    private sealed class SourceTechnologyLogo : PictureBox
    {
        internal SourceTechnologyLogo(string accessibleName)
        {
            AccessibleName = accessibleName;
            Size = new Size(68, 48);
            SizeMode = PictureBoxSizeMode.Zoom;
            Margin = new Padding(4, 1, 4, 1);
            Visible = false;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            e.Graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            base.OnPaint(e);
        }
    }

    internal void SetSourceIssue(string detail)
    {
        if (string.IsNullOrWhiteSpace(detail)) return;
        // Keep blocking discovery feedback next to the detected technology, without a second preflight section.
        _technologyName.Text += " — " + detail;
        _technologyName.AccessibleDescription = detail;
    }

    internal void SetDatabaseDetail(string detail)
    {
        DatabaseStatus.AccessibleDescription = detail;
        _databaseDetail.SetToolTip(DatabaseStatus, detail);
        _databaseDetail.SetToolTip(Database, detail);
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
