using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

internal sealed class SqlPasswordResetForm : GwdForm
{
    private readonly TextBox _password = new() { UseSystemPasswordChar = true, Width = 340, MaxLength = 128 };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(640, 0) };
    private readonly Button _reset = new() { AutoSize = true, Text = "Reset now" };
    private readonly CancellationToken _ct;
    private readonly Func<string> _generate;
    private readonly string _oldPassword;
    private readonly bool _preferConfiguredPassword;
    private bool _accepted;

    internal string SelectedPassword => _accepted ? _password.Text : string.Empty;

    internal SqlPasswordResetForm(string instance, string database, Func<string> generate, string oldPassword,
        CancellationToken ct, bool preferConfiguredPassword = false)
    {
        _ct = ct; _generate = generate; _oldPassword = oldPassword;
        _preferConfiguredPassword = preferConfiguredPassword;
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
                "\r\n\r\nChoose Reset now to apply the selected password. " +
                "Other applications using this shared login may lose access. SQL Server will not be restarted. " +
                (preferConfiguredPassword ? "After successful verification, the selected password will be used in the published application connection. It is never included in logs." :
                "The selected password is retained only in this GWD session; it is never included in logs.")
        };
        var fields = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        var generateButton = new Button { AutoSize = true, Text = "Generate New Password" };
        var show = new CheckBox { AutoSize = true, Text = "Show password" };
        var copy = new Button { AutoSize = true, Text = "Copy" };
        fields.Controls.AddRange(new Control[] { _password, generateButton, show, copy });
        var cancel = new Button { AutoSize = true, Text = "Cancel", DialogResult = DialogResult.Cancel };
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
        actions.Controls.AddRange(new Control[] { _reset, cancel });
        root.Controls.Add(body);
        root.Controls.Add(fields);
        root.Controls.Add(_status);
        root.Controls.Add(actions);
        Controls.Add(root);
        GwdUi.StyleTree(this);
        GwdUi.ButtonStyle(cancel, primary: true);
        CancelButton = cancel;
        _password.Text = _preferConfiguredPassword && !string.IsNullOrEmpty(_oldPassword) ? _oldPassword : _generate();
        _password.TextChanged += (_, _) => RefreshPassword();
        generateButton.Click += (_, _) => _password.Text = _generate();
        show.CheckedChanged += (_, _) => _password.UseSystemPasswordChar = !show.Checked;
        copy.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(_password.Text)) return;
            try { Clipboard.SetText(_password.Text); } catch { _status.Text = "Clipboard unavailable; password was not copied."; }
        };
        _reset.Click += (_, _) =>
        {
            if (_ct.IsCancellationRequested || !ValidPassword()) return;
            _accepted = true;
            DialogResult = DialogResult.OK;
            Close();
        };
        CancellationTokenRegistration cancellation = default;
        Shown += (_, _) =>
        {
            cancellation = _ct.Register(() =>
            {
                if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(Close));
            });
            RefreshPassword(); cancel.Focus();
        };
        FormClosing += (_, _) => { if (!_accepted) DialogResult = DialogResult.Cancel; };
        Disposed += (_, _) => cancellation.Dispose();
    }

    private bool ValidPassword() => !string.IsNullOrWhiteSpace(_password.Text) &&
        _password.Text.Length is >= 10 and <= 128 &&
        (_preferConfiguredPassword || !string.Equals(_password.Text, _oldPassword, StringComparison.Ordinal));

    private void RefreshPassword()
    {
        _reset.Enabled = ValidPassword() && !_ct.IsCancellationRequested;
        _status.Text = _reset.Enabled ? "Reset requires explicit confirmation." :
            _preferConfiguredPassword ? "Enter a password (10–128 characters)." : "Enter a different password (10–128 characters).";
    }
}
