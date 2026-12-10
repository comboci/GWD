using System.Diagnostics;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Utilities;

// Log viewing is independent of every management/deployment mutation gate.
// Existing bounded UTF-8 reader and exact-length snapshot exporter are reused.
internal sealed class IndependentLogUtilityForm : GwdForm
{
    private readonly string _directory;
    private readonly Func<string> _activePath;
    private readonly LogUtilityPreview _preview = new();
    private readonly ComboBox _sessions = new() { Width = 310, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _filter = new() { Width = 130, DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox _search = new() { Width = 210, PlaceholderText = "Find or filter text…" };
    private readonly CheckBox _filterText = new() { Text = "Filter text", AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
    private readonly CheckBox _live = new() { Text = "Live tail", Checked = true, AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
    private readonly DataGridView _view = UtilityWindowUi.Grid("Mark", "Level", "Log line");
    private readonly RichTextBox _detail = new() { Dock = DockStyle.Fill, ReadOnly = true, WordWrap = false, DetectUrls = false, Font = GwdUi.MonoReading };
    private readonly Label _status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, Padding = new Padding(8) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 750 };
    private readonly Button _export = UtilityWindowUi.Action("Export full log", "save");
    private readonly Button _cancelExport = UtilityWindowUi.Action("Cancel transfer", "stop");
    private readonly Button _bookmark = UtilityWindowUi.Action("Toggle bookmark", "bookmark");
    private readonly Button _nextBookmark = UtilityWindowUi.Action("Next bookmark", "bookmark");
    private readonly Button _copy = UtilityWindowUi.Action("Copy line", "copy");
    private readonly Button _copyFull = UtilityWindowUi.Action("Copy full log", "copy", primary: true);
    private LogUtilityPreview.Entry[] _visible = [];
    private CancellationTokenSource? _exportRequest;
    private string _path = "";
    private long _offset;
    private int _generation;
    private bool _reading, _exporting, _readRequested, _manualRequested, _initial = true, _loadingSessions, _rendering;
    private string? _exportMessage;
    private string? _sessionListError;
    internal bool HasPendingExport => _exporting;
    private sealed record Choice(string Name, string? Path) { public override string ToString() => Name; }

    internal IndependentLogUtilityForm(string directory, Func<string> activePath)
    {
        _directory = directory; _activePath = activePath;
        Text = "GWD | Log Utility"; Width = 1200; Height = 820; MinimumSize = new Size(800, 560);
        StartPosition = FormStartPosition.CenterParent; GwdUi.ConfigureForm(this); Icon = GwdUi.WindowIcon;
        var root = UtilityWindowUi.Stack(4);
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54)); root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); root.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        root.Controls.Add(new Label { Text = "Log Utility — live & historical sessions", Font = GwdUi.Heading, Dock = DockStyle.Fill, Padding = new Padding(12, 8, 0, 0) }, 0, 0);
        var bar = UtilityWindowUi.Toolbar();
        var refresh = UtilityWindowUi.Action("Sessions", "refresh");
        var find = UtilityWindowUi.Action("Find next", "search");
        var folder = UtilityWindowUi.Action("Log folder", "folder");
        var latest = UtilityWindowUi.Action("Jump to latest", "run");
        _filter.Items.AddRange(["All", "Errors", "Warnings", "Success", "IIS", "SQL", "Build", "Bookmarks"]); _filter.SelectedIndex = 0;
        bar.Controls.AddRange([_sessions, refresh, _copyFull, _export, _filter, _search, _filterText, find, _bookmark, _nextBookmark, _copy, _live, latest, _cancelExport, folder]);

        // Virtual rows avoid rebuilding a large rich-text document on every poll.
        // Selection detail is selectable text; original snapshot export stays exact.
        _view.VirtualMode = true;
        _view.MultiSelect = false;
        _view.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        _view.Columns[0].Width = 64; _view.Columns[1].Width = 100;
        _view.Columns[2].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        _view.DefaultCellStyle.WrapMode = DataGridViewTriState.False;
        foreach (DataGridViewColumn column in _view.Columns) column.SortMode = DataGridViewColumnSortMode.NotSortable;
        _view.CellValueNeeded += (_, e) =>
        {
            if (e.RowIndex < 0 || e.RowIndex >= _visible.Length) return;
            var line = _visible[e.RowIndex];
            e.Value = e.ColumnIndex switch
            {
                0 => _preview.IsBookmarked(line.Id) ? "★" : "",
                1 => line.Level,
                _ => line.Text
            };
        };
        _view.CellFormatting += (_, e) =>
        {
            if (GwdUi.HighContrast || e.RowIndex < 0 || e.RowIndex >= _visible.Length) return;
            var line = _visible[e.RowIndex];
            if (e.CellStyle is not { } style) return;
            style.ForeColor = line.Level switch
            {
                "Error" => GwdUi.Danger, "Warning" => GwdUi.Warning, "Success" => GwdUi.Success, "Stage" => GwdUi.Accent, _ => GwdUi.Ink
            };
            if (_search.TextLength > 0 && line.Text.Contains(_search.Text, StringComparison.OrdinalIgnoreCase))
                style.BackColor = Color.FromArgb(255, 246, 205);
        };
        var body = UtilityWindowUi.Stack(2);
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 78));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 22));
        body.Controls.Add(_view, 0, 0); body.Controls.Add(_detail, 0, 1);
        root.Controls.Add(bar, 0, 1); root.Controls.Add(body, 0, 2); root.Controls.Add(_status, 0, 3); Controls.Add(root);
        _sessions.SelectedIndexChanged += (_, _) => { if (!_loadingSessions) Reset(); };
        refresh.Click += (_, _) => LoadSessions();
        _filter.SelectedIndexChanged += (_, _) => Render();
        _search.TextChanged += (_, _) => Render();
        _filterText.CheckedChanged += (_, _) => Render();
        _live.CheckedChanged += (_, _) =>
        {
            if (_live.Checked) _ = ReadAsync(manual: true);
            else
            {
                // In-flight tail results cannot publish after Pause. Resume
                // rereads from the last committed offset, without losing bytes.
                _generation++; _readRequested = _manualRequested = false;
                UpdateStatus();
            }
        };
        latest.Click += (_, _) => { _live.Checked = true; _ = ReadAsync(manual: true); Render(); };
        find.Click += (_, _) => FindNext(false);
        _bookmark.Click += (_, _) => ToggleSelectedBookmark();
        _nextBookmark.Click += (_, _) => FindNext(true);
        _copy.Click += (_, _) => CopyLine();
        _copyFull.Click += async (_, _) => await CopyFullLogAsync();
        _view.SelectionChanged += (_, _) => { if (!_rendering) ShowSelection(); };
        _view.CellDoubleClick += (_, e) => { if (e.RowIndex >= 0) { _live.Checked = false; ShowSelection(); } };
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.F3) { e.SuppressKeyPress = true; FindNext(false); }
            if (e.Control && e.KeyCode == Keys.B) { e.SuppressKeyPress = true; ToggleSelectedBookmark(); }
            if (e.Control && e.Shift && e.KeyCode == Keys.C)
            {
                e.SuppressKeyPress = true;
                if (_copyFull.Enabled) _copyFull.PerformClick();
            }
        };
        folder.Click += (_, _) =>
        {
            try { if (Directory.Exists(_directory)) Process.Start(new ProcessStartInfo(_directory) { UseShellExecute = true }); }
            catch (Exception ex) { _status.Text = SecretRedactor.Redact(ex.Message); }
        };
        _export.Click += async (_, _) => await ExportAsync();
        _cancelExport.Click += (_, _) => _exportRequest?.Cancel();
        _timer.Tick += async (_, _) => { if (_live.Checked) await ReadAsync(); };
        Shown += (_, _) => { LoadSessions(); _timer.Start(); };
        FormClosing += (_, e) =>
        {
            if (_exporting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                _exportRequest?.Cancel();
                _status.Text = "Log transfer cancellation requested; close after it completes.";
            }
        };
        Disposed += (_, _) => { _generation++; _timer.Stop(); _timer.Dispose(); _exportRequest?.Cancel(); };
        GwdUi.StyleTree(this);
        ShowSelection();
    }

    private bool ClosingOrDisposed => IsDisposed || Disposing;
    private string SelectedPath() => (_sessions.SelectedItem as Choice)?.Path ?? _activePath();

    internal void ShowCurrentSession(string area)
    {
        if (_sessions.Items.Count == 0) LoadSessions();
        if (_sessions.Items.Count == 0) return;
        // The first choice follows the active log even after the writer rotates.
        _sessions.SelectedIndex = 0;
        if (_path.Length > 0 && !string.Equals(_path, SelectedPath(), StringComparison.OrdinalIgnoreCase))
            Reset();
        _filter.SelectedItem = area;
        _filterText.Checked = false;
        _search.Clear();
        if (_live.Checked) _ = ReadAsync(manual: true);
        else _live.Checked = true;
    }

    private void LoadSessions()
    {
        try
        {
            var previous = SelectedPath();
            var selected = (_sessions.SelectedItem as Choice)?.Path;
            // Do not replace the existing list or selection until enumeration succeeds.
            var choices = new List<Choice> { new("Current live session", null) };
            foreach (var file in Directory.EnumerateFiles(_directory, "*.log", SearchOption.TopDirectoryOnly).OrderByDescending(Path.GetFileName).Take(100))
                choices.Add(new Choice(Path.GetFileName(file), file));
            _loadingSessions = true;
            try
            {
                _sessions.Items.Clear();
                _sessions.Items.AddRange(choices.ToArray());
                _sessions.SelectedItem = choices.FirstOrDefault(x => string.Equals(x.Path, selected, StringComparison.OrdinalIgnoreCase)) ?? choices[0];
                _sessionListError = null;
            }
            finally { _loadingSessions = false; }
            // Refreshing session names alone must not erase the preview bookmarks.
            if (!string.Equals(previous, SelectedPath(), StringComparison.OrdinalIgnoreCase) || _path.Length == 0) Reset();
            else _ = ReadAsync(manual: true);
        }
        catch (Exception ex)
        {
            _sessionListError = SecretRedactor.Redact(ex.Message);
            UpdateStatus();
        }
    }

    private void Reset()
    {
        if (ClosingOrDisposed) return;
        _generation++; _offset = 0; _path = ""; _initial = true; _exportMessage = null;
        _preview.Reset();
        Render();
        _ = ReadAsync(manual: true);
    }

    private async Task ReadAsync(bool manual = false)
    {
        if (ClosingOrDisposed || !manual && !_live.Checked) return;
        if (_reading)
        {
            _readRequested = true;
            _manualRequested |= manual;
            return;
        }
        _reading = true;
        _readRequested = _manualRequested = false;
        var selected = SelectedPath();
        if (!string.Equals(selected, _path, StringComparison.OrdinalIgnoreCase))
        {
            _generation++; _path = selected; _offset = 0; _initial = true;
            _preview.Reset(); _exportMessage = null;
            Render();
        }
        var generation = _generation; var offset = _offset; var initial = _initial;
        try
        {
            var batch = await Task.Run(() => LogPreviewReader.ReadBatch(selected, offset, initial));
            if (ClosingOrDisposed || generation != _generation || !string.Equals(selected, SelectedPath(), StringComparison.OrdinalIgnoreCase)) return;
            if (batch.Reset) _preview.Reset(batch.OlderBytesHidden);
            _offset = batch.NextOffset;
            _initial = !batch.Exists;
            if (batch.Text.Length > 0) _preview.Append(batch.Text);
            if (batch.Text.Length > 0 || batch.Reset) Render();
            else UpdateStatus();
        }
        catch (Exception ex)
        {
            if (!ClosingOrDisposed && generation == _generation) _status.Text = SecretRedactor.Redact(ex.Message);
        }
        finally
        {
            _reading = false;
            var requested = _readRequested; var requestedManual = _manualRequested;
            _readRequested = _manualRequested = false;
            if (requested && !ClosingOrDisposed && (requestedManual || _live.Checked)) _ = ReadAsync(requestedManual);
        }
    }

    private long? SelectedId() => _view.CurrentCell is { RowIndex: >= 0 } cell && cell.RowIndex < _visible.Length
        ? _visible[cell.RowIndex].Id : null;

    private void SelectRow(int index)
    {
        if (index < 0 || index >= _visible.Length || _view.RowCount <= index) return;
        _view.CurrentCell = _view.Rows[index].Cells[2];
        _view.Rows[index].Selected = true;
        if (!_view.Rows[index].Displayed) _view.FirstDisplayedScrollingRowIndex = index;
    }

    private void Render()
    {
        if (ClosingOrDisposed) return;
        var oldId = SelectedId();
        _visible = _preview.Filter(_filter.SelectedItem as string ?? "All", _search.Text, _filterText.Checked);
        _rendering = true;
        try
        {
            _view.RowCount = _visible.Length;
            _view.ClearSelection();
            var index = _live.Checked ? _visible.Length - 1 : oldId.HasValue ? Array.FindIndex(_visible, x => x.Id == oldId.Value) : -1;
            if (index < 0 && _visible.Length > 0) index = 0;
            SelectRow(index);
            _view.Invalidate();
        }
        finally { _rendering = false; }
        ShowSelection();
        UpdateStatus();
    }

    private void ShowSelection()
    {
        if (ClosingOrDisposed) return;
        var index = _view.CurrentCell?.RowIndex ?? -1;
        var line = index >= 0 && index < _visible.Length ? _visible[index] : null;
        _detail.Text = line?.Text ?? "";
        _bookmark.Enabled = line is { Complete: true };
        _copy.Enabled = line is not null;
        _copyFull.Enabled = !_exporting;
        _nextBookmark.Enabled = _visible.Any(x => _preview.IsBookmarked(x.Id));
        _cancelExport.Enabled = _exporting && _exportRequest?.IsCancellationRequested == false;
    }

    private void ToggleSelectedBookmark()
    {
        if (SelectedId() is not long id || !_bookmark.Enabled) return;
        _live.Checked = false;
        _preview.ToggleBookmark(id);
        Render();
    }

    private void FindNext(bool bookmarks)
    {
        if (_visible.Length == 0 || !bookmarks && _search.TextLength == 0) return;
        _live.Checked = false;
        var start = _view.CurrentCell?.RowIndex ?? -1;
        for (var i = 1; i <= _visible.Length; i++)
        {
            var index = (start + i + _visible.Length) % _visible.Length;
            var line = _visible[index];
            if (bookmarks ? _preview.IsBookmarked(line.Id) : line.Text.Contains(_search.Text, StringComparison.OrdinalIgnoreCase))
            { SelectRow(index); ShowSelection(); return; }
        }
        _status.Text = bookmarks ? "No bookmark in the current filtered view." : "No match in the retained preview.";
    }

    private void CopyLine()
    {
        if (_detail.TextLength == 0) return;
        try { Clipboard.SetText(_detail.Text); }
        catch (Exception ex) { _status.Text = SecretRedactor.Redact(ex.Message); }
    }

    private async Task CopyFullLogAsync()
    {
        if (_exporting || ClosingOrDisposed) return;
        var path = SelectedPath();
        using var request = new CancellationTokenSource();
        _exportRequest = request; _exporting = true; _export.Enabled = false; _copyFull.Enabled = false; _cancelExport.Enabled = true;
        _exportMessage = "Reading complete log snapshot…"; UpdateStatus();
        try
        {
            var source = DeploymentPathSafety.RequireExclusiveLocalTarget(path);
            var managed = DeploymentPathSafety.RequireExclusiveLocalTarget(_directory);
            if (!DeploymentPathSafety.Contains(managed, source))
                throw new IOException("Log source is outside the managed log directory.");
            // Read the original session, not the filtered or bounded preview.
            // Resume on the STA UI thread for the clipboard operation.
            var text = await Task.Run(() => LogPreviewReader.ReadSnapshotTextAsync(source, request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
            if (ClosingOrDisposed) return;
            if (text.Length == 0) { _exportMessage = "Log is empty; clipboard unchanged."; return; }
            var data = new DataObject();
            data.SetText(text, TextDataFormat.UnicodeText);
            Clipboard.SetDataObject(data, true, 5, 100);
            _exportMessage = $"Full log snapshot copied: {Path.GetFileName(source)} ({text.Length:N0} characters).";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        { if (!ClosingOrDisposed) _exportMessage = "Log copy cancelled."; }
        catch (Exception ex) { if (!ClosingOrDisposed) _exportMessage = SecretRedactor.Redact(ex.Message); }
        finally
        {
            _exporting = false; _exportRequest = null;
            if (!ClosingOrDisposed) { _export.Enabled = true; ShowSelection(); UpdateStatus(); }
        }
    }

    private void UpdateStatus()
    {
        if (ClosingOrDisposed) return;
        _status.Text = (_path.Length == 0 ? "No session" : Path.GetFileName(_path)) +
            (_live.Checked ? " • Live" : " • Paused") + $" • {_visible.Length:N0} shown • {_preview.BookmarkCount} bookmarks" +
            (_preview.OlderLinesHidden ? " • Earlier preview omitted" : "") +
            " • Original evidence unchanged" + (_exportMessage is null ? "" : " • " + _exportMessage) +
            (_sessionListError is null ? "" : " • Session list unavailable: " + _sessionListError);
    }

    private async Task ExportAsync()
    {
        if (_exporting || ClosingOrDisposed) return;
        var path = SelectedPath();
        using var picker = new SaveFileDialog { Filter = "Log files (*.log)|*.log|Text (*.txt)|*.txt",
            FileName = Path.GetFileNameWithoutExtension(path) + "-export.log", OverwritePrompt = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        using var request = new CancellationTokenSource();
        _exportRequest = request; _exporting = true; _export.Enabled = false; _copyFull.Enabled = false; _cancelExport.Enabled = true;
        _exportMessage = "Exporting original snapshot…"; UpdateStatus();
        try
        {
            var target = DeploymentPathSafety.RequireExclusiveLocalTarget(picker.FileName);
            var source = DeploymentPathSafety.RequireExclusiveLocalTarget(path);
            var managed = DeploymentPathSafety.RequireExclusiveLocalTarget(_directory);
            if (!DeploymentPathSafety.Contains(managed, source) ||
                DeploymentPathSafety.Contains(managed, target))
                throw new IOException("Export outside the managed log directory; original evidence must not be overwritten.");
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(managed, target);
            // New output only; no replacement even if another process creates
            // the destination between the Save dialog and final publication.
            await Task.Run(() => LogPreviewReader.CopySnapshotAsync(source, target, request.Token, overwrite: false), request.Token);
            if (!ClosingOrDisposed) _exportMessage = "Complete original log snapshot exported.";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        { if (!ClosingOrDisposed) _exportMessage = "Export cancelled."; }
        catch (Exception ex) { if (!ClosingOrDisposed) _exportMessage = SecretRedactor.Redact(ex.Message); }
        finally
        {
            _exporting = false; _exportRequest = null;
            if (!ClosingOrDisposed) { _export.Enabled = true; ShowSelection(); UpdateStatus(); }
        }
    }
}
