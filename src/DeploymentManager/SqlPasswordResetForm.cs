using System.Diagnostics;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

internal sealed class SqlPasswordResetForm : Form
{
    private const int AutoSeconds = 10;
    private readonly TextBox _password = new() { UseSystemPasswordChar = true, Width = 340, MaxLength = 128 };
    private readonly Label _countdown = new() { AutoSize = true, MaximumSize = new Size(640, 0) };
    private readonly Button _reset = new() { AutoSize = true, Text = "Reset now" };
    private readonly Button _pause = new() { AutoSize = true, Text = "Pause countdown" };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 200 };
    private readonly Stopwatch _clock = new();
    private readonly CancellationToken _ct;
    private readonly Func<string> _generate;
    private readonly string _oldPassword;
    private bool _changing;
    private bool _paused;
    private bool _accepted;

    internal string SelectedPassword => _accepted ? _password.Text : string.Empty;
    internal bool AcceptedByTimeout { get; private set; }

    internal SqlPasswordResetForm(string instance, string database, Func<string> generate, string oldPassword,
        CancellationToken ct)
    {
        _ct = ct; _generate = generate; _oldPassword = oldPassword;
        GwdUi.ConfigureForm(this);
        Text = "SQL Server — reset selected SA password";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Padding = new Padding(18);
        var root = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill };
        var body = new Label
        {
            AutoSize = true, MaximumSize = new Size(640, 0),
            Text = "SQL Authentication failed. GWD verified local Windows sysadmin access and the exact Mixed Mode instance.\r\n\r\n" +
                "Instance: " + instance + "\r\nLogin: sa\r\nDatabase: " + database +
                "\r\n\r\nThe generated password will be applied in 10 seconds unless paused or cancelled. " +
                "Other applications using this shared login may lose access. SQL Server will not be restarted. " +
                "The selected password is retained only in this GWD session; it is never included in logs."
        };
        var fields = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        var generateButton = new Button { AutoSize = true, Text = "Generate" };
        var show = new CheckBox { AutoSize = true, Text = "Show password" };
        var copy = new Button { AutoSize = true, Text = "Copy" };
        fields.Controls.AddRange(new Control[] { _password, generateButton, show, copy });
        var cancel = new Button { AutoSize = true, Text = "Cancel", DialogResult = DialogResult.Cancel };
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        actions.Controls.AddRange(new Control[] { _reset, _pause, cancel });
        root.Controls.Add(body);
        root.Controls.Add(fields);
        root.Controls.Add(_countdown);
        root.Controls.Add(actions);
        Controls.Add(root);
        GwdUi.StyleTree(this);
        GwdUi.ButtonStyle(cancel, primary: true);
        CancelButton = cancel;
        // Enter is not a hidden default reset; only the named button/countdown can apply.
        _password.Text = _generate();
        _password.TextChanged += (_, _) =>
        {
            if (_changing) return;
            _paused = true; _clock.Stop(); RefreshCountdown();
        };
        generateButton.Click += (_, _) =>
        {
            _changing = true;
            try { _password.Text = _generate(); } finally { _changing = false; }
            _paused = false; _clock.Restart(); RefreshCountdown();
        };
        show.CheckedChanged += (_, _) => _password.UseSystemPasswordChar = !show.Checked;
        copy.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(_password.Text)) return;
            try { Clipboard.SetText(_password.Text); } catch { _countdown.Text = "Clipboard unavailable; password was not copied."; }
        };
        _pause.Click += (_, _) =>
        {
            if (_paused)
            {
                if (!ValidPassword()) return;
                _paused = false; _clock.Restart();
            }
            else { _paused = true; _clock.Stop(); }
            RefreshCountdown();
        };
        _reset.Click += (_, _) => AcceptReset(timed: false);
        _timer.Tick += (_, _) =>
        {
            if (_ct.IsCancellationRequested) { DialogResult = DialogResult.Cancel; Close(); return; }
            if (!_paused && _clock.Elapsed >= TimeSpan.FromSeconds(AutoSeconds)) AcceptReset(timed: true);
            else RefreshCountdown();
        };
        Shown += (_, _) =>
        {
            if (_ct.IsCancellationRequested) { DialogResult = DialogResult.Cancel; Close(); return; }
            _clock.Restart(); RefreshCountdown(); _timer.Start(); cancel.Focus();
        };
        FormClosing += (_, _) => { _timer.Stop(); if (!_accepted) DialogResult = DialogResult.Cancel; };
        Disposed += (_, _) => _timer.Dispose();
    }

    private bool ValidPassword() => !string.IsNullOrWhiteSpace(_password.Text) &&
        _password.Text.Length is >= 10 and <= 128 &&
        !string.Equals(_password.Text, _oldPassword, StringComparison.Ordinal);

    private void RefreshCountdown()
    {
        var valid = ValidPassword();
        _reset.Enabled = valid;
        _pause.Enabled = !_paused || valid;
        _pause.Text = _paused ? "Resume 10-second countdown" : "Pause countdown";
        var seconds = Math.Max(0, (int)Math.Ceiling(AutoSeconds - _clock.Elapsed.TotalSeconds));
        _countdown.Text = !valid ? "Enter a different password (10–128 characters). Automatic reset paused."
            : _paused ? "Countdown paused while editing. Reset now or resume the countdown."
            : $"Automatic reset in {seconds} second(s). Cancel to prevent the change.";
        _reset.Text = _paused ? "Reset now" : $"Reset now ({seconds})";
    }

    private void AcceptReset(bool timed)
    {
        if (_accepted) return;
        if (_ct.IsCancellationRequested) { DialogResult = DialogResult.Cancel; Close(); return; }
        if (!ValidPassword()) { _paused = true; _clock.Stop(); RefreshCountdown(); return; }
        AcceptedByTimeout = timed;
        _accepted = true;
        _timer.Stop();
        DialogResult = DialogResult.OK;
        Close();
    }
}
