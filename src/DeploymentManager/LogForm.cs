using System.Text;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed class LogForm : GwdForm
{
    private const int MaxUiChars = 500_000;
    private readonly TextBoxBase _box;
    private readonly Font _boldLogFont;
    private readonly string _logFile;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 750 };
    private readonly Button _pause = new() { Text = "Pause live view", AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(8, 6, 0, 0) };
    private readonly CancellationTokenSource _lifetime = new();
    private long _offset;
    private int _generation;
    private bool _initial = true;
    private bool _reading;
    private bool _paused;
    private bool _closing;
    private Task? _copyPending;
    private bool _lifetimeDisposed;

    private readonly bool _cliMonitor;
    public LogForm(string logFile, bool cliMonitor = false)
    {
        GwdUi.ConfigureForm(this);
        _logFile = logFile;
        _cliMonitor = cliMonitor;
        // A native multiline edit control avoids invisible RichEdit formatting in the CLI observer.
        // Set explicit contrast and wrap long command lines so a short log never scrolls horizontally off screen.
        _box = cliMonitor
            ? new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                WordWrap = true, Dock = DockStyle.Fill, Font = GwdUi.MonoReading,
                ForeColor = Color.Black, BackColor = Color.White, HideSelection = false }
            : new RichTextBox { ReadOnly = true, ScrollBars = RichTextBoxScrollBars.Both,
                WordWrap = false, Dock = DockStyle.Fill, Font = GwdUi.MonoReading, BackColor = Color.White };
        _boldLogFont = new Font(_box.Font, FontStyle.Bold);
        Text = cliMonitor ? $"GWD {ProductInfo.DisplayVersion} - CLI live operation log (read-only)" : "Deployment Manager - View Log"; Width = 1100; Height = 720; StartPosition = FormStartPosition.CenterParent;
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { DialogResult = DialogResult.Cancel; Close(); } };
        // Explicit rows prevent the toolbar/banner from covering the first lines of a short log.
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1,
            RowCount = cliMonitor ? 3 : 2, GrowStyle = TableLayoutPanelGrowStyle.FixedSize,
            Margin = Padding.Empty, Padding = Padding.Empty };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44F));
        if (cliMonitor) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32F));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        Controls.Add(layout);
        var top = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty,
            Padding = new Padding(8), AutoScroll = true, WrapContents = false };
        var refresh = new Button { Text = "Refresh", AutoSize = true };
        var open = new Button { Text = "Open log folder", AutoSize = true };
        var dump = new Button { Text = "Dump current log to Desktop", AutoSize = true };
        var latest = new Button { Text = "Jump to Latest", AutoSize = true };
        top.Controls.AddRange(new Control[] { refresh, latest, _pause, open, dump, _status });
        layout.Controls.Add(top, 0, 0);
        if (cliMonitor)
        {
            var banner = new Label { Dock = DockStyle.Fill, Margin = Padding.Empty,
                Text = "Command prompt operation | Read-only monitor | Closing this window does not cancel deployment.",
                Padding = new Padding(8, 7, 0, 0), ForeColor = Color.RoyalBlue };
            layout.Controls.Add(banner, 0, 1);
        }
        _box.Margin = Padding.Empty;
        layout.Controls.Add(_box, 0, cliMonitor ? 2 : 1);
        GwdUi.StyleTree(this);
        refresh.Click += (_, _) => ResetTail();
        latest.Click += (_, _) => ResetTail();
        _pause.Click += (_, _) =>
        {
            _paused = !_paused;
            _generation++; // Do not publish a read already queued before Pause.
            _pause.Text = _paused ? "Resume live view" : "Pause live view";
            _status.Text = _paused ? "Paused — original log continues on disk" : "Live";
            if (!_paused) _ = ReadNextAsync();
        };
        open.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.GetDirectoryName(logFile)!) { UseShellExecute = true });
        dump.Click += async (_, _) =>
        {
            dump.Enabled = false;
            try { await DumpCurrentLogAsync(); }
            finally { if (!dump.IsDisposed) dump.Enabled = true; }
        };
        _timer.Tick += async (_, _) => await ReadNextAsync();
        Shown += async (_, _) => { _timer.Start(); await ReadNextAsync(); };
        FormClosed += (_, _) => StopReading();
    }

    private void ResetTail()
    {
        _generation++;
        _initial = true;
        _offset = 0;
        _paused = false;
        _pause.Text = "Pause live view";
        _box.Clear();
        _ = ReadNextAsync();
    }

    private void StopReading()
    {
        if (_closing) return;
        _closing = true;
        _generation++;
        _timer.Stop();
        _lifetime.Cancel();
    }

    private static (Color Color, bool Bold) Classify(string text)
    {
        bool Has(string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("[stage-start]")) return (Color.RoyalBlue, true);
        if (Has("[stage-end]")) return (Color.ForestGreen, true);
        if (Has("[stage-separator]")) return (Color.SteelBlue, false);
        if (Has("error") || Has("failed") || Has("unsuccessful")) return (Color.Firebrick, true);
        if (Has("warning") || Has("warn") || Has("[cancel]")) return (Color.DarkOrange, false);
        if (Has("successful") || Has("success") || Has("exit code 0")) return (Color.ForestGreen, false);
        return (Color.DimGray, false);
    }

    // Append one run per adjacent style, not one native RichTextBox call per line.
    private void AppendColorized(string text)
    {
        if (_box is not RichTextBox rich)
        {
            _box.AppendText(text);
            return;
        }
        var run = new StringBuilder();
        var style = (Color: Color.DimGray, Bold: false);
        void Flush()
        {
            if (run.Length == 0) return;
            _box.SelectionStart = _box.TextLength;
            _box.SelectionLength = 0;
            rich.SelectionColor = style.Color;
            rich.SelectionFont = style.Bold ? _boldLogFont : _box.Font;
            _box.AppendText(run.ToString());
            run.Clear();
        }
        for (var start = 0; start < text.Length;)
        {
            var newline = text.IndexOf('\n', start);
            var end = newline < 0 ? text.Length : newline + 1;
            var line = text.Substring(start, end - start);
            var next = Classify(line);
            if (next != style) { Flush(); style = next; }
            run.Append(line);
            start = end;
        }
        Flush();
        rich.SelectionColor = _box.ForeColor;
        rich.SelectionFont = _box.Font;
    }

    private async Task ReadNextAsync()
    {
        if (_reading || _paused || _closing || IsDisposed || Disposing) return;
        _reading = true;
        var generation = _generation;
        var offset = _offset;
        var initial = _initial;
        try
        {
            var batch = await Task.Run(() => LogPreviewReader.ReadBatch(_logFile, offset, initial));
            if (_closing || IsDisposed || Disposing || generation != _generation) return;
            if (!batch.Exists)
            {
                _status.Text = "No log entries yet.";
                _initial = true; _offset = 0; _box.Clear();
                return;
            }
            if (batch.Reset)
            {
                _box.Clear();
                if (batch.OlderBytesHidden)
                    AppendColorized("[... latest log preview; original file contains all earlier bytes ...]\r\n");
            }
            _initial = false;
            _offset = batch.NextOffset;
            if (batch.Text.Length == 0) return;
            AppendColorized(batch.Text);
            if (_box.TextLength > MaxUiChars)
            {
                _box.Select(0, _box.TextLength - MaxUiChars / 2);
                _box.SelectedText = "[... older preview hidden; original log is unchanged ...]\r\n";
            }
            // Keep a short monitor log at the top. Only follow the tail after it exceeds the viewport.
            var visibleLines = Math.Max(1, _box.ClientSize.Height / Math.Max(1, _box.Font.Height) - 1);
            _box.SelectionStart = _cliMonitor && _box.GetLineFromCharIndex(_box.TextLength) < visibleLines
                ? 0 : _box.TextLength;
            _box.SelectionLength = 0;
            _box.ScrollToCaret();
            _box.Invalidate();
            _box.Update();
            _status.Text = _cliMonitor ? "CLI log - final result appears at the end" : "Live - bounded preview; full log on disk";
        }
        catch (Exception ex)
        {
            if (!_closing && !IsDisposed && generation == _generation)
                _status.Text = "Read failed: " + SecretRedactor.Redact(ex.Message);
        }
        finally { _reading = false; }
    }

    private async Task DumpCurrentLogAsync()
    {
        try
        {
            if (!File.Exists(_logFile)) { MessageBox.Show(this, "There is no current log file yet.", "Log dump", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var destination = Path.Combine(desktop, $"NSP-Deployment-Log-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.txt");
            var token = _lifetime.Token;
            var copy = Task.Run(() => LogPreviewReader.CopySnapshotAsync(_logFile, destination, token, overwrite: false));
            _copyPending = copy;
            try { await copy; }
            finally { _copyPending = null; }
            if (!_closing && !IsDisposed)
                MessageBox.Show(this, "Complete log snapshot copied to Desktop:\r\n" + destination, "Log dump created", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex)
        {
            if (!_closing && !IsDisposed) MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Unable to create log dump", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) StopReading();
        try { base.Dispose(disposing); }
        finally
        {
            if (disposing) { _timer.Dispose(); _boldLogFont?.Dispose(); }
            if (disposing && !_lifetimeDisposed)
            {
                _lifetimeDisposed = true;
                var pending = _copyPending;
                if (pending is null || pending.IsCompleted) _lifetime.Dispose();
                else _ = pending.ContinueWith(_ => _lifetime.Dispose(), TaskScheduler.Default);
            }
        }
    }
}
