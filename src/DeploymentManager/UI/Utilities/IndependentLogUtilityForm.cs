using System.Diagnostics;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

// Log viewing is independent of every management/deployment mutation gate.
// Existing bounded UTF-8 reader and exact-length snapshot exporter are reused.
internal sealed class IndependentLogUtilityForm : Form
{
    private readonly string _directory;
    private readonly Func<string> _activePath;
    private readonly ComboBox _sessions = new() { Width = 310, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _filter = new() { Width = 130, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _search = new() { Width = 210, PlaceholderText = "Filter text…" };
    private readonly CheckBox _live = new() { Text = "Live tail", Checked = true, AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
    private readonly RichTextBox _view = new() { Dock = DockStyle.Fill, ReadOnly = true, WordWrap = false, DetectUrls = false, Font = GwdUi.MonoReading };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Padding = new Padding(8) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 750 };
    private readonly Button _export = UtilityWindowUi.Action("Export full log", "save");
    private string _path = "", _buffer = "";
    private long _offset;
    private int _generation;
    private bool _reading, _exporting, _readRequested;
    internal bool HasPendingExport => _exporting;
    private sealed record Choice(string Name, string? Path) { public override string ToString() => Name; }

    internal IndependentLogUtilityForm(string directory, Func<string> activePath)
    {
        _directory = directory; _activePath = activePath;
        Text = "GWD | Log Utility"; Width = 1200; Height = 770; MinimumSize = new Size(800, 500);
        StartPosition = FormStartPosition.CenterParent; GwdUi.ConfigureForm(this); Icon = SystemIcons.Information;
        var root = UtilityWindowUi.Stack(4);
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54)); root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); root.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        root.Controls.Add(new Label { Text = "Log Utility — live & historical sessions", Font = GwdUi.Heading, Dock = DockStyle.Fill, Padding = new Padding(12, 8, 0, 0) }, 0, 0);
        var bar = UtilityWindowUi.Toolbar();
        var refresh = UtilityWindowUi.Action("Sessions", "refresh");
        var find = UtilityWindowUi.Action("Find next", "search");
        var folder = UtilityWindowUi.Action("Log folder", "folder");
        var latest = UtilityWindowUi.Action("Jump to latest", "run");
        _filter.Items.AddRange(["All", "Errors", "Warnings", "Success", "IIS", "SQL", "Build"]); _filter.SelectedIndex = 0;
        bar.Controls.AddRange([_sessions, refresh, _filter, _search, find, _live, latest, _export, folder]);
        root.Controls.Add(bar, 0, 1); root.Controls.Add(_view, 0, 2); root.Controls.Add(_status, 0, 3); Controls.Add(root);
        _sessions.SelectedIndexChanged += (_, _) => Reset();
        refresh.Click += (_, _) => LoadSessions();
        _filter.SelectedIndexChanged += (_, _) => Render();
        _search.TextChanged += (_, _) => Render();
        _live.CheckedChanged += (_, _) => { if (_live.Checked) _ = ReadAsync(); };
        latest.Click += (_, _) => { Reset(); _live.Checked = true; _ = ReadAsync(); };
        find.Click += (_, _) =>
        {
            if (_search.TextLength == 0) return;
            var start = Math.Min(_view.TextLength, _view.SelectionStart + Math.Max(1, _view.SelectionLength));
            var index = _view.Find(_search.Text, start, RichTextBoxFinds.None);
            if (index < 0) index = _view.Find(_search.Text, 0, RichTextBoxFinds.None);
            if (index >= 0) { _view.Select(index, _search.TextLength); _view.ScrollToCaret(); }
        };
        folder.Click += (_, _) =>
        {
            try { if (Directory.Exists(_directory)) Process.Start(new ProcessStartInfo(_directory) { UseShellExecute = true }); }
            catch (Exception ex) { _status.Text = SecretRedactor.Redact(ex.Message); }
        };
        _export.Click += async (_, _) => await ExportAsync();
        _timer.Tick += async (_, _) => { if (_live.Checked) await ReadAsync(); };
        Shown += async (_, _) => { LoadSessions(); _timer.Start(); await ReadAsync(); };
        Disposed += (_, _) => { _generation++; _timer.Stop(); _timer.Dispose(); };
        GwdUi.StyleTree(this);
    }

    private string SelectedPath() => (_sessions.SelectedItem as Choice)?.Path ?? _activePath();
    private void LoadSessions()
    {
        try
        {
            var selected = (_sessions.SelectedItem as Choice)?.Path;
            _sessions.Items.Clear(); _sessions.Items.Add(new Choice("Current live session", null));
            if (Directory.Exists(_directory))
                foreach (var file in Directory.EnumerateFiles(_directory, "*.log", SearchOption.TopDirectoryOnly).OrderByDescending(Path.GetFileName).Take(100))
                    _sessions.Items.Add(new Choice(Path.GetFileName(file), file));
            _sessions.SelectedItem = _sessions.Items.Cast<Choice>().FirstOrDefault(x => x.Path == selected) ?? _sessions.Items[0];
        }
        catch (Exception ex) { _status.Text = SecretRedactor.Redact(ex.Message); }
    }
    private void Reset()
    {
        _generation++; _offset = 0; _path = ""; _buffer = ""; _view.Clear();
        _ = ReadAsync();
    }
    private async Task ReadAsync()
    {
        if (IsDisposed || Disposing) return;
        if (_reading) { _readRequested = true; return; }
        _reading = true;
        _readRequested = false;
        var selected = SelectedPath();
        if (!string.Equals(selected, _path, StringComparison.OrdinalIgnoreCase))
        { _generation++; _path = selected; _offset = 0; _buffer = ""; }
        var generation = _generation; var offset = _offset;
        var initial = offset == 0 && _buffer.Length == 0;
        try
        {
            var batch = await Task.Run(() => LogPreviewReader.ReadBatch(selected, offset, initial));
            if (IsDisposed || Disposing || generation != _generation || selected != SelectedPath()) return;
            if (batch.Reset) _buffer = batch.OlderBytesHidden ? "[Earlier bytes are retained in the original file]\r\n" : "";
            _offset = batch.NextOffset;
            if (batch.Text.Length > 0 || batch.Reset)
            {
                _buffer += batch.Text;
                if (_buffer.Length > 500_000) _buffer = "[Earlier preview omitted]\r\n" + _buffer[^350_000..];
                Render();
            }
            _status.Text = (batch.Exists ? Path.GetFileName(selected) : "No log yet") + " • bounded preview • original evidence unchanged";
        }
        catch (Exception ex) { if (!IsDisposed && !Disposing) _status.Text = SecretRedactor.Redact(ex.Message); }
        finally
        {
            _reading = false;
            if (_readRequested && !IsDisposed && !Disposing) _ = ReadAsync();
        }
    }
    private void Render()
    {
        var filter = _filter.SelectedItem as string ?? "All";
        var query = _search.Text;
        bool Match(string line)
        {
            bool Has(string term) => line.Contains(term, StringComparison.OrdinalIgnoreCase);
            if (query.Length > 0 && !Has(query)) return false;
            return filter switch { "Errors" => Has("error") || Has("failed"), "Warnings" => Has("warn") || Has("[cancel]"),
                "Success" => Has("success") || Has("PASS"), "IIS" => Has("[IIS]") || Has("IIS"), "SQL" => Has("[SQL") || Has("SQL"),
                "Build" => Has("build") || Has("publish"), _ => true };
        }
        _view.Text = string.Join("\n", _buffer.Split('\n').Where(Match));
        if (_live.Checked) { _view.SelectionStart = _view.TextLength; _view.ScrollToCaret(); }
    }
    private async Task ExportAsync()
    {
        if (_exporting) return;
        var path = SelectedPath();
        using var picker = new SaveFileDialog { Filter = "Log files (*.log)|*.log|Text (*.txt)|*.txt", FileName = Path.GetFileName(path), OverwritePrompt = true };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        _exporting = true; _export.Enabled = false;
        try
        {
            var target = Path.GetFullPath(picker.FileName);
            if (DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(_directory), DeploymentPathSafety.Normalize(target)))
                throw new IOException("Export outside the managed log directory; original evidence must not be overwritten.");
            await Task.Run(() => LogPreviewReader.CopySnapshotAsync(path, target));
            if (!IsDisposed) _status.Text = "Complete original log snapshot exported.";
        }
        catch (Exception ex) { if (!IsDisposed) _status.Text = SecretRedactor.Redact(ex.Message); }
        finally { _exporting = false; if (!IsDisposed) _export.Enabled = true; }
    }
}
