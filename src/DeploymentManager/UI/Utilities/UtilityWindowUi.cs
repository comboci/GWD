using System.Drawing.Drawing2D;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

internal delegate Task UtilityMutation(Func<CancellationToken, Task> action, CancellationToken ct, bool operationOwnsLease);

internal static class UtilityWindowUi
{
    // Process-lifetime, original vector icons; no external assets, fonts or
    // dependencies. Buttons always retain a descriptive text label.
    private static readonly Dictionary<(string, bool, bool), Bitmap> Images = new();
    internal static Bitmap Image(string key, bool primary = false)
    {
        var highContrast = GwdUi.HighContrast;
        if (Images.TryGetValue((key, highContrast, primary), out var cached)) return cached;
        var image = new Bitmap(20, 20);
        using var graphics = Graphics.FromImage(image);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(highContrast ? SystemColors.ControlText : primary ? Color.White : GwdUi.Accent, 1.65f)
        { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        switch (key)
        {
            case "server":
                graphics.DrawRectangle(pen, 2, 3, 16, 6);
                graphics.DrawRectangle(pen, 2, 11, 16, 6);
                graphics.DrawLine(pen, 5, 6, 6, 6);
                graphics.DrawLine(pen, 5, 14, 6, 14);
                break;
            case "database":
                graphics.DrawEllipse(pen, 3, 2, 14, 5);
                graphics.DrawLine(pen, 3, 4, 3, 15);
                graphics.DrawLine(pen, 17, 4, 17, 15);
                graphics.DrawArc(pen, 3, 12, 14, 6, 0, 180);
                graphics.DrawArc(pen, 3, 7, 14, 5, 0, 180);
                break;
            case "run":
                graphics.DrawPolygon(pen, new Point[] { new(5, 3), new(16, 10), new(5, 17) });
                break;
            case "stop":
                graphics.DrawRectangle(pen, 5, 5, 10, 10);
                break;
            case "folder":
                graphics.DrawPolygon(pen, new Point[] { new(2, 5), new(8, 5), new(10, 8), new(18, 8), new(18, 17), new(2, 17) });
                break;
            case "search":
                graphics.DrawEllipse(pen, 2, 2, 11, 11);
                graphics.DrawLine(pen, 12, 12, 18, 18);
                break;
            case "refresh":
                graphics.DrawArc(pen, 3, 3, 14, 14, 20, 300);
                graphics.DrawLines(pen, new Point[] { new(16, 3), new(16, 8), new(11, 7) });
                break;
            case "trash":
                graphics.DrawLine(pen, 3, 5, 17, 5);
                graphics.DrawRectangle(pen, 5, 5, 10, 13);
                graphics.DrawRectangle(pen, 8, 2, 4, 3);
                break;
            case "binding":
                graphics.DrawEllipse(pen, 2, 6, 8, 8);
                graphics.DrawEllipse(pen, 10, 6, 8, 8);
                graphics.DrawLine(pen, 7, 10, 13, 10);
                break;
            case "add":
                graphics.DrawEllipse(pen, 2, 2, 16, 16);
                graphics.DrawLine(pen, 6, 10, 14, 10);
                graphics.DrawLine(pen, 10, 6, 10, 14);
                break;
            case "edit":
                graphics.DrawPolygon(pen, new Point[] { new(3, 17), new(5, 11), new(14, 2), new(18, 6), new(9, 15) });
                graphics.DrawLine(pen, 12, 4, 16, 8);
                break;
            case "bookmark":
                graphics.DrawPolygon(pen, new Point[] { new(5, 2), new(15, 2), new(15, 18), new(10, 14), new(5, 18) });
                break;
            case "copy":
                graphics.DrawRectangle(pen, 6, 6, 11, 12);
                graphics.DrawLines(pen, new Point[] { new(13, 4), new(13, 2), new(3, 2), new(3, 14), new(4, 14) });
                break;
            case "save":
                graphics.DrawRectangle(pen, 3, 2, 14, 16);
                graphics.DrawRectangle(pen, 6, 3, 8, 5);
                graphics.DrawRectangle(pen, 6, 12, 8, 6);
                break;
            default:
                graphics.DrawRectangle(pen, 4, 2, 12, 16);
                for (var y = 6; y <= 14; y += 4) graphics.DrawLine(pen, 7, y, 13, y);
                break;
        }
        Images[(key, highContrast, primary)] = image;
        return image;
    }

    internal static Button Action(string caption, string icon, bool primary = false, bool danger = false)
    {
        var button = new Button
        {
            Text = caption, AutoSize = true, Image = Image(icon, primary),
            TextImageRelation = TextImageRelation.ImageBeforeText,
            ImageAlign = ContentAlignment.MiddleLeft, Padding = new Padding(6, 3, 6, 3),
            MinimumSize = new Size(0, 34), AccessibleName = caption
        };
        GwdUi.ButtonStyle(button, primary, danger);
        return button;
    }

    internal static FlowLayoutPanel Toolbar() => new()
    {
        Dock = DockStyle.Fill, AutoSize = true, WrapContents = true,
        Padding = new Padding(8, 5, 8, 5), Margin = new Padding(0)
    };

    internal static Label Caption(string text) => new()
    { Text = text, AutoSize = true, ForeColor = GwdUi.Muted, Padding = new Padding(4, 9, 0, 0) };

    internal static DataGridView Grid(params string[] columns)
    {
        var grid = new DataGridView
        {
            Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false,
            AllowUserToDeleteRows = false, RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
            BackgroundColor = GwdUi.Surface, MultiSelect = true,
            AllowUserToOrderColumns = true, ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText
        };
        for (var i = 0; i < columns.Length; i++)
            grid.Columns.Add("c" + i, columns[i]);
        return grid;
    }

    internal static TabPage Tab(TabControl tabs, string name, Control content)
    {
        var page = new TabPage(name) { Padding = new Padding(8) };
        page.Controls.Add(content);
        tabs.TabPages.Add(page);
        return page;
    }

    internal static TableLayoutPanel Stack(int rows)
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows, Margin = new Padding(0) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return layout;
    }
}

internal abstract class UtilityWorkspaceForm : Form
{
    private readonly Func<bool> _canMutate;
    private readonly System.Windows.Forms.Timer _pulse = new() { Interval = 500 };
    private CancellationTokenSource? _request;
    private string? _activity;
    private bool _cancellable;
    protected bool Busy => _request is not null;
    internal bool HasPendingWork => Busy;
    internal event EventHandler? SessionLogRequested;
    protected bool MayMutate => !Busy && _canMutate();
    protected bool ClosingOrDisposed => IsDisposed || Disposing;
    protected readonly Label Status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Padding = new Padding(8, 8, 8, 6) };
    protected readonly Label Mode = new() { Dock = DockStyle.Fill, AutoEllipsis = true, UseMnemonic = false,
        AccessibleName = "Workspace status", Font = GwdUi.Small, Padding = new Padding(8, 4, 8, 2) };
    protected readonly Button CancelWork = UtilityWindowUi.Action("Cancel", "stop");

    protected UtilityWorkspaceForm(string title, string description, string icon, Func<bool> canMutate)
    {
        _canMutate = canMutate;
        Text = "GWD | " + title;
        Width = 1250; Height = 820;
        MinimumSize = new Size(820, 560);
        StartPosition = FormStartPosition.CenterParent;
        GwdUi.ConfigureForm(this);
        Icon = SystemIcons.Application;
        LayoutRoot = UtilityWindowUi.Stack(4);
        LayoutRoot.RowStyles.Add(new RowStyle(SizeType.Absolute, 72));
        LayoutRoot.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        LayoutRoot.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        LayoutRoot.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        var heading = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, Padding = new Padding(12, 6, 12, 4), BackColor = GwdUi.Surface };
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 36));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        heading.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        heading.RowStyles.Add(new RowStyle(SizeType.Percent, 56));
        heading.RowStyles.Add(new RowStyle(SizeType.Percent, 44));
        var picture = new PictureBox { Image = UtilityWindowUi.Image(icon), SizeMode = PictureBoxSizeMode.CenterImage, Dock = DockStyle.Fill };
        heading.Controls.Add(picture, 0, 0); heading.SetRowSpan(picture, 2);
        heading.Controls.Add(new Label { Text = title, Font = GwdUi.Heading, Dock = DockStyle.Fill }, 1, 0);
        heading.Controls.Add(new Label { Text = description, ForeColor = GwdUi.Muted, Dock = DockStyle.Fill, AutoEllipsis = true }, 1, 1);
        var sessionLog = UtilityWindowUi.Action("Session log", "log");
        sessionLog.Name = "SessionLogButton";
        sessionLog.Anchor = AnchorStyles.Right;
        sessionLog.Click += (_, _) => SessionLogRequested?.Invoke(this, EventArgs.Empty);
        heading.Controls.Add(sessionLog, 2, 0);
        heading.SetRowSpan(sessionLog, 2);
        LayoutRoot.Controls.Add(heading, 0, 0);
        LayoutRoot.Controls.Add(Status, 0, 3);
        Controls.Add(LayoutRoot);
        CancelWork.Click += (_, _) =>
        {
            if (_cancellable) _request?.Cancel();
            RefreshState();
        };
        _pulse.Tick += (_, _) => { if (!ClosingOrDisposed) RefreshState(); };
        Shown += (_, _) => { _pulse.Start(); RefreshState(); };
        FormClosing += (_, e) =>
        {
            if (Busy && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                if (_cancellable) _request?.Cancel();
                RefreshWorkspaceMode();
                SetStatus(_cancellable ? "Cancellation requested; close after the operation returns." : "Wait for the confirmed management operation to finish.", GwdUi.Feedback.Warning);
            }
        };
        Disposed += (_, _) => { _pulse.Stop(); _pulse.Dispose(); if (_cancellable) _request?.Cancel(); };
        SetStatus("Ready");
    }

    protected TableLayoutPanel LayoutRoot { get; }
    protected void SetStatus(string detail, GwdUi.Feedback level = GwdUi.Feedback.Info)
    {
        if (!ClosingOrDisposed) GwdUi.ShowFeedback(Status, level, detail);
    }
    protected void RefreshState()
    {
        if (ClosingOrDisposed) return;
        RefreshWorkspaceMode();
        CancelWork.Enabled = Busy && _cancellable && _request?.IsCancellationRequested == false;
        RefreshCommands();
    }
    protected abstract UtilityReadiness Readiness { get; }
    protected void RefreshWorkspaceMode()
    {
        if (ClosingOrDisposed) return;
        var changesAllowed = _canMutate();
        var cancelling = _request?.IsCancellationRequested == true;
        var description = UtilityWorkspaceStatus.Describe(Readiness, _activity, changesAllowed, cancelling);
        if (Mode.Text != description) Mode.AccessibleName = "Workspace status. " + description;
        GwdUi.ShowFeedback(Mode, cancelling || !changesAllowed ? GwdUi.Feedback.Warning :
            Busy ? GwdUi.Feedback.Loading : GwdUi.Feedback.Info, description);
    }
    protected void SetWorkPhase(string activity)
    {
        if (!Busy) return;
        _activity = activity;
        RefreshWorkspaceMode();
    }
    protected abstract void RefreshCommands();
    protected async Task<bool> WorkAsync(string activity, Func<CancellationToken, Task> action, bool cancellable = true)
    {
        if (Busy || ClosingOrDisposed) return false;
        using var request = new CancellationTokenSource();
        _request = request; _cancellable = cancellable; _activity = activity;
        try
        {
            RefreshState();
            await action(request.Token);
            return !request.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        { SetStatus("Cancelled. Earlier committed operations may remain; inspect the current state.", GwdUi.Feedback.Warning); return false; }
        catch (Exception ex)
        {
            var detail = SecretRedactor.Redact(ex.Message);
            SetStatus(detail, GwdUi.Feedback.Error);
            if (!ClosingOrDisposed) MessageBox.Show(this, detail, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        finally
        {
            _request = null; _cancellable = false; _activity = null;
            if (!ClosingOrDisposed) RefreshState();
        }
    }
}
