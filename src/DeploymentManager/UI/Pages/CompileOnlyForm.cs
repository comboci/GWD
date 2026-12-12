using System.Collections.Concurrent;
using System.Diagnostics;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager.UI.Pages;

internal sealed class CompileOnlyForm : GwdForm
{
    private readonly TextBox _source = new(), _entry = new(), _framework = new(), _runtime = new(), _platform = new();
    private readonly ComboBox _configuration = Choice("Release", "Debug");
    private readonly ComboBox _policy = Choice("Neutral", "Hybrid", "Online", "Offline Only");
    private readonly NumericUpDown _timeout = new() { Minimum = 1, Maximum = 180, Value = 30 };
    private readonly Button _compile = new() { Text = "Compile", AutoSize = true };
    private readonly Button _cancel = new() { Text = "Cancel", AutoSize = true };
    private readonly Button _open = new() { Text = "Open build output", AutoSize = true, Enabled = false };
    private readonly Label _status = new() { Text = "Ready", AutoSize = true, MaximumSize = new Size(850, 0) };
    private readonly Label _elapsed = new() { Text = "00:00:00", AutoSize = true };
    private readonly TableLayoutPanel _inputs = FormGrid();
    private readonly TextBox _log = LogPane(), _errors = LogPane(), _warnings = LogPane(), _performance = LogPane();
    private readonly DeploymentProfile _defaults;
    private readonly DeploymentService _deployment;
    private readonly CommandRunner _runner;
    private CancellationTokenSource? _active;
    private string? _output;

    internal CompileOnlyForm(DeploymentProfile defaults, DeploymentService deployment, CommandRunner runner)
    {
        _defaults = defaults;
        _deployment = deployment;
        _runner = runner;
        Text = "Compile Only";
        Icon = GwdUi.WindowIcon;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(900, 690);
        MinimumSize = new Size(550, 500);
        GwdUi.ConfigureForm(this);
        _source.Text = defaults.SourceFolder;
        _entry.Text = defaults.ApiProjectPath;

        void Browse(bool source)
        {
            if (source)
            {
                using var picker = new FolderBrowserDialog { SelectedPath = _source.Text, Description = "Select the original checkout" };
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                _source.Text = picker.SelectedPath;
                _entry.Clear();
            }
            else
            {
                using var picker = new OpenFileDialog
                {
                    InitialDirectory = Directory.Exists(_source.Text) ? _source.Text : string.Empty,
                    Filter = "Build entries|*.csproj;*.vbproj;*.fsproj;*.sln;*.slnx;package.json;index.html",
                    CheckFileExists = true
                };
                if (picker.ShowDialog(this) == DialogResult.OK) _entry.Text = picker.FileName;
            }
        }

        Button BrowseButton(bool source)
        {
            var button = new Button { Text = "Browse…", AutoSize = true };
            button.Click += (_, _) => Browse(source);
            return button;
        }
        foreach (var box in new[] { _source, _entry, _framework, _runtime, _platform }) box.Width = 380;
        AddRow(_inputs, "Source", Wrap(_source, BrowseButton(true)));
        AddRow(_inputs, "Project / solution (blank = detect)", Wrap(_entry, BrowseButton(false)));
        AddRow(_inputs, "Configuration", _configuration);
        AddRow(_inputs, "Dependency policy", _policy);
        AddRow(_inputs, "Framework (optional)", _framework);
        AddRow(_inputs, "Platform (optional)", _platform);
        AddRow(_inputs, "Runtime (optional)", _runtime);
        AddRow(_inputs, "Timeout (minutes)", _timeout);
        var tabs = new TabControl { Dock = DockStyle.Fill };
        foreach (var section in new[] { ("Live Log", _log), ("Error List", _errors), ("Warning List", _warnings), ("Performance", _performance) })
        {
            var page = new TabPage(section.Item1);
            page.Controls.Add(section.Item2);
            tabs.TabPages.Add(page);
        }
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        actions.Controls.AddRange([_compile, _cancel, _open, _elapsed]);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(_inputs, 0, 0);
        layout.Controls.Add(tabs, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        layout.Controls.Add(_status, 0, 3);
        Controls.Add(layout);

        AcceptButton = _compile;
        CancelButton = _cancel;
        _cancel.DialogResult = DialogResult.None;
        _compile.Click += async (_, _) => await CompileAsync();
        _cancel.Click += (_, _) =>
        {
            if (_active is { } active) { _status.Text = "Cancelling…"; active.Cancel(); }
            else Close();
        };
        _open.Click += (_, _) =>
        {
            try
            {
                if (_output is { } path && Directory.Exists(DeploymentPathSafety.Normalize(path)))
                    Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            catch (Exception ex) { _status.Text = SecretRedactor.Redact(ex.Message); }
        };
        FormClosing += (_, e) =>
        {
            if (_active is { } active) { e.Cancel = true; active.Cancel(); }
        };
        foreach (var input in new Control[] { _source, _entry, _framework, _runtime, _platform, _configuration, _policy, _timeout })
            input.TextChanged += (_, _) => { if (_active is null) { _open.Enabled = false; _output = null; _status.Text = "Ready"; } };
    }

    private async Task CompileAsync()
    {
        if (_active is not null) return;
        using var request = new CancellationTokenSource();
        _active = request;
        var stopwatch = Stopwatch.StartNew();
        using var timer = new System.Windows.Forms.Timer { Interval = 200 };
        var queue = new ConcurrentQueue<string>();
        var pending = 0;
        var dropped = 0;
        var outputEvidence = new HashSet<(string Producer, string File)>();
        var outputEvidenceOverflowed = false;
        void Observe(string line)
        {
            if (Interlocked.Increment(ref pending) <= 1200) queue.Enqueue(line);
            else { Interlocked.Decrement(ref pending); Interlocked.Increment(ref dropped); }
        }
        void Drain(int limit)
        {
            _elapsed.Text = stopwatch.Elapsed.ToString(@"hh\:mm\:ss");
            for (var i = 0; i < limit && queue.TryDequeue(out var line); i++)
            {
                Interlocked.Decrement(ref pending);
                AddBounded(_log, line);
                if (line.Contains(": error ", StringComparison.OrdinalIgnoreCase) || line.TrimStart().StartsWith("error ", StringComparison.OrdinalIgnoreCase))
                    AddBounded(_errors, line);
                if (line.Contains(": warning ", StringComparison.OrdinalIgnoreCase) || line.TrimStart().StartsWith("warning ", StringComparison.OrdinalIgnoreCase))
                    AddBounded(_warnings, line);
                var arrow = line.IndexOf(" -> ", StringComparison.Ordinal);
                if (arrow < 0) continue;
                var file = line[(arrow + 4)..].Trim();
                if (Path.IsPathFullyQualified(file) && Path.GetExtension(file).ToLowerInvariant() is (".dll" or ".exe"))
                {
                    var entry = (Producer: line[..arrow].Trim(), File: file);
                    // Repeated evidence is already represented and does not exhaust the distinct-entry budget.
                    if (outputEvidence.Contains(entry)) continue;
                    if (outputEvidence.Count < 256)
                        outputEvidence.Add(entry);
                    else outputEvidenceOverflowed = true;
                }
            }
        }
        foreach (var pane in new[] { _log, _errors, _warnings, _performance }) pane.Clear();
        _deployment.ResetPerformanceSnapshot();
        _output = null;
        _inputs.Enabled = _compile.Enabled = _open.Enabled = false;
        _status.Text = "Compiling…";
        _runner.Output += Observe;
        timer.Tick += (_, _) => Drain(250);
        timer.Start();
        try
        {
            var profile = _defaults.SnapshotForHealth();
            profile.SourceFolder = _source.Text.Trim();
            profile.ApiProjectPath = _entry.Text.Trim();
            static string? Optional(TextBox box) => string.IsNullOrWhiteSpace(box.Text) ? null : box.Text.Trim();
            var options = new StandardDotNetOptions(_policy.Text, _configuration.Text, Optional(_framework), Optional(_runtime),
                Platform: Optional(_platform), TimeoutMinutes: (int)_timeout.Value);
            var result = await Task.Run(() => _deployment.CompileOnlyAsync(profile, options, request.Token));
            Drain(int.MaxValue);
            // The console can mention dependency, architecture or framework
            // outputs in any order. Never guess based on the last printed line.
            if (!result.ValidationOnly && !outputEvidenceOverflowed && Volatile.Read(ref dropped) == 0)
                _output = TryGetUnambiguousOutput(result, outputEvidence);
            _status.Text = result.ValidationOnly ? "VALIDATION PASSED — no compiler invoked" :
                $"COMPILE PASSED — exit code {result.ExitCode}" + (_output is null ? "; no unambiguous project output path observed" : "");
        }
        catch (StandardDotNetCommandException ex) { _status.Text = $"FAILED — exit code {ex.ExitCode}; see Error List and Live Log."; }
        catch (CompileRecoveryRequiredException ex) { _status.Text = "RECOVERY_REQUIRED: " + SecretRedactor.Redact(ex.Message); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { _status.Text = "CANCELLED"; }
        catch (Exception ex) { _status.Text = "FAILED: " + SecretRedactor.Redact(ex.Message); AddBounded(_errors, _status.Text); }
        finally
        {
            _runner.Output -= Observe;
            timer.Stop();
            stopwatch.Stop();
            Drain(int.MaxValue);
            if (dropped > 0) AddBounded(_log, $"[PREVIEW] {dropped} lines omitted here; see Current Log.");
            if (_deployment.LastPerformanceSnapshot is { } trace)
            {
                AddBounded(_performance, $"Operation wall time: {stopwatch.Elapsed.TotalMilliseconds:N0} ms");
                foreach (var stage in trace.Stages)
                    AddBounded(_performance, $"{stage.Name}: {stage.Elapsed.TotalMilliseconds:N0} ms ({stage.Status})");
                foreach (var command in trace.Commands)
                    AddBounded(_performance, $"GWD direct: {Path.GetFileName(command.Executable)} / {command.Stage}; wall {command.ElapsedMilliseconds:N0} ms; exit {command.ExitCode?.ToString() ?? "NOT_OBSERVED"}");
                foreach (var summary in trace.MsBuildTimingSummaries)
                    AddBounded(_performance, "Native MSBuild evidence (overlapping):" + Environment.NewLine + summary);
            }
            AddBounded(_performance, "Restore, Backend/Csc, Frontend Fingerprint, npm ci, TypeScript and Vite are NOT_OBSERVED unless present above or in the native log. Overlapping timings are not summed.");
            _active = null;
            _inputs.Enabled = _compile.Enabled = true;
            _open.Enabled = _output is not null;
        }
    }

    private static string? TryGetUnambiguousOutput(StandardDotNetResult result,
        IEnumerable<(string Producer, string File)> evidence)
    {
        if (Path.GetExtension(result.ProjectPath).ToLowerInvariant() is not (".csproj" or ".vbproj" or ".fsproj"))
            return null; // A solution or package can have several independent outputs.
        var producer = Path.GetFileNameWithoutExtension(result.ProjectPath);
        try
        {
            var projectFolder = DeploymentPathSafety.Normalize(Path.GetDirectoryName(result.ProjectPath)!);
            var candidates = evidence.Where(item => item.Producer.Equals(producer, StringComparison.OrdinalIgnoreCase))
                .Select(item => DeploymentPathSafety.Normalize(item.File))
                .Where(path => DeploymentPathSafety.Contains(result.SourceRoot, path) &&
                    DeploymentPathSafety.Contains(projectFolder, path) && File.Exists(path))
                .Select(Path.GetDirectoryName)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
            return candidates.Length == 1 ? candidates[0] : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static ComboBox Choice(params string[] values)
    {
        var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        box.Items.AddRange(values);
        box.SelectedIndex = 0;
        return box;
    }

    private static TextBox LogPane() => new() { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
        ScrollBars = ScrollBars.Both, WordWrap = false, MaxLength = 400000 };

    private static void AddBounded(TextBox pane, string line)
    {
        if (pane.TextLength > 360000)
        {
            pane.Select(0, 80000);
            pane.SelectedText = "";
        }
        pane.AppendText((line.Length > 12000 ? line[..12000] : line) + Environment.NewLine);
    }
}
