using static GenericWeb.DeploymentManager.UI.Controls.WizardLayout;

namespace GenericWeb.DeploymentManager.UI.Pages;

// Only applicable to a remote target. Project identity and detected source
// details have a single editable owner on DeploymentSourceView.
internal sealed class DeploymentTargetView : UserControl
{
    internal Ipv4AddressControl Host { get; }
    internal TextBox RemoteUser { get; }
    internal TextBox RemotePassword { get; }
    internal NumericUpDown RemotePort { get; }
    internal CheckBox RemoteSsl { get; }
    internal CheckBox RememberRemote { get; }
    internal Button TestRemote { get; }
    internal Label RemoteState { get; }

    internal DeploymentTargetView(string targetHost, string remoteUserName, string remotePasswordValue,
        int remoteWinRmPort, bool remoteUseSsl, bool rememberCredential)
    {
        Dock = DockStyle.Top;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        TabStop = false;
        var form = FormGrid();
        Host = new Ipv4AddressControl { Text = targetHost };
        RemoteUser = new TextBox { Text = remoteUserName, Width = 240 };
        RemotePassword = new TextBox { Text = remotePasswordValue, Width = 240, UseSystemPasswordChar = true };
        RemotePort = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = Math.Clamp(remoteWinRmPort, 1, 65535), Width = 100 };
        RemoteSsl = new CheckBox { Text = "HTTPS / SSL", Checked = remoteUseSsl, AutoSize = true };
        RememberRemote = new CheckBox { Text = "Save securely", Checked = rememberCredential, AutoSize = true };
        TestRemote = new Button { Text = "Test / Bootstrap Remote", AutoSize = true };
        RemoteState = new Label { AutoSize = true, ForeColor = Color.DimGray, MaximumSize = new Size(690, 0), Text = "Remote readiness not tested." };
        AddRow(form, "Host / IP", Host);
        AddRow(form, "Remote user", RemoteUser);
        AddRow(form, "Remote password", Wrap(RemotePassword, RememberRemote));
        AddRow(form, "WinRM", Wrap(RemotePort, RemoteSsl));
        AddRow(form, "Remote readiness", Wrap(TestRemote, RemoteState));
        Controls.Add(form);
    }
}
