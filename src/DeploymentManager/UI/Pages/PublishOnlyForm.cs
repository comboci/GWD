using System.Diagnostics;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Pages;

internal sealed class PublishOnlyForm : GwdForm
{
    private readonly TextBox _source = new(), _project = new(), _framework = new(), _runtime = new(), _output = new();
    private readonly ComboBox _configuration = Choice("Release", "Debug");
    private readonly ComboBox _policy = Choice("Neutral", "Hybrid", "Online", "Offline Only");
    private readonly ComboBox _selfContained = Choice("Project default", "Yes", "No");
    private readonly Button _publish = new() { Text = "Publish", AutoSize = true };
    private readonly Button _cancel = new() { Text = "Cancel", AutoSize = true };
    private readonly Button _open = new() { Text = "Open Output Folder", AutoSize = true, Enabled = false };
    private readonly Label _status = new() { AutoSize = true, Text = "Ready" };
    private readonly Label _elapsed = new() { AutoSize = true, Text = "00:00:00" };
    private readonly TableLayoutPanel _inputs = new() { Dock = DockStyle.Fill, ColumnCount = 3, AutoSize = true };
    private readonly Func<DeploymentProfile, string, StandardDotNetOptions?, CancellationToken, Task<StandardDotNetResult>> _run;
    private readonly DeploymentProfile _protectedPaths;
    private CancellationTokenSource? _active;
    private string? _publishedPath;

    public PublishOnlyForm(DeploymentProfile defaults,
        Func<DeploymentProfile, string, StandardDotNetOptions?, CancellationToken, Task<StandardDotNetResult>> run)
    {
        _run = run;
        _protectedPaths = defaults;
        Text = "Publish Only";
        Icon = GwdUi.WindowIcon;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(800, 475);
        MinimumSize = new Size(560, 420);
        _source.Text = defaults.SourceFolder;
        _project.Text = defaults.ApiProjectPath;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label { Text = "Publish a local .NET web project to a folder. No deployment.", AutoSize = true }, 0, 0);
        _inputs.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _inputs.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        _inputs.Dock = DockStyle.Top;
        scroll.Controls.Add(_inputs);
        layout.Controls.Add(scroll, 0, 1);
        Add("Source", _source, () => BrowseFolder(_source));
        Add("Startup project", _project, BrowseProject);
        Add("Configuration", _configuration);
        Add("Dependency policy", _policy);
        Add("Target framework (optional)", _framework);
        Add("Runtime identifier (optional)", _runtime);
        Add("Self-contained", _selfContained);
        Add("Output folder", _output, () => BrowseFolder(_output));
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        actions.Controls.AddRange([_publish, _cancel, _open, _elapsed]);
        layout.Controls.Add(actions, 0, 2);
        _status.MaximumSize = new Size(710, 0);
        layout.Controls.Add(_status, 0, 3);
        Controls.Add(layout);
        AcceptButton = _publish;
        CancelButton = _cancel;
        _cancel.DialogResult = DialogResult.None;
        _publish.Click += async (_, _) => await PublishAsync();
        _cancel.Click += (_, _) => { if (_active is { } active) active.Cancel(); else Close(); };
        _open.Click += (_, _) =>
        {
            try
            {
                if (_publishedPath is { } path && Directory.Exists(DeploymentPathSafety.Normalize(path)))
                    Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            catch (Exception ex) { _status.Text = SecretRedactor.Redact(ex.Message); }
        };
        foreach (var input in new Control[] { _source, _project, _framework, _runtime, _output, _configuration, _policy, _selfContained })
            input.TextChanged += (_, _) => { if (_active is null) { _publishedPath = null; _open.Enabled = false; _status.Text = "Ready"; } };
        FormClosing += (_, e) =>
        {
            if (_active is not { } active) return;
            e.Cancel = true;
            active.Cancel();
        };
    }

    private static ComboBox Choice(params string[] values)
    {
        var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
        box.Items.AddRange(values);
        box.SelectedIndex = 0;
        return box;
    }

    private void Add(string name, Control input, Action? browse = null)
    {
        var row = _inputs.RowCount++;
        _inputs.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _inputs.Controls.Add(new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left }, 0, row);
        input.Dock = DockStyle.Fill;
        _inputs.Controls.Add(input, 1, row);
        if (browse is null) return;
        var button = new Button { Text = "Browse…", AutoSize = true };
        button.Click += (_, _) => browse();
        _inputs.Controls.Add(button, 2, row);
    }

    private void BrowseFolder(TextBox field)
    {
        using var picker = new FolderBrowserDialog();
        if (Directory.Exists(field.Text)) picker.SelectedPath = field.Text;
        if (picker.ShowDialog(this) == DialogResult.OK) field.Text = picker.SelectedPath;
    }

    private void BrowseProject()
    {
        using var picker = new OpenFileDialog { Filter = "C# project (*.csproj)|*.csproj" };
        if (Directory.Exists(_source.Text)) picker.InitialDirectory = _source.Text;
        if (picker.ShowDialog(this) == DialogResult.OK) _project.Text = picker.FileName;
    }

    private async Task PublishAsync()
    {
        if (_active is not null) return;
        using var request = new CancellationTokenSource();
        _active = request;
        _publishedPath = null;
        var clock = Stopwatch.StartNew();
        using var timer = new System.Windows.Forms.Timer { Interval = 250 };
        timer.Tick += (_, _) => _elapsed.Text = clock.Elapsed.ToString(@"hh\:mm\:ss");
        timer.Start();
        _inputs.Enabled = _publish.Enabled = _open.Enabled = false;
        _status.Text = "Publishing…";
        try
        {
            var profile = _protectedPaths.SnapshotForHealth();
            profile.SourceFolder = _source.Text.Trim();
            profile.ApiProjectPath = _project.Text.Trim();
            var options = new StandardDotNetOptions(_policy.Text, _configuration.Text,
                string.IsNullOrWhiteSpace(_framework.Text) ? null : _framework.Text.Trim(),
                string.IsNullOrWhiteSpace(_runtime.Text) ? null : _runtime.Text.Trim(),
                _selfContained.SelectedIndex switch { 1 => true, 2 => false, _ => null });
            var output = _output.Text.Trim();
            var result = await Task.Run(() => _run(profile, output, options, request.Token));
            _publishedPath = result.PublishPath;
            _status.Text = "SUCCESS: " + _publishedPath;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { _status.Text = "CANCELLED"; }
        catch (PublishRecoveryRequiredException ex) { _status.Text = SecretRedactor.Redact(ex.Message); }
        catch (Exception ex) { _status.Text = "FAILED: " + SecretRedactor.Redact(ex.Message); }
        finally
        {
            timer.Stop();
            _elapsed.Text = clock.Elapsed.ToString(@"hh\:mm\:ss");
            _active = null;
            _inputs.Enabled = _publish.Enabled = true;
            _open.Enabled = _publishedPath is not null;
        }
    }
}
