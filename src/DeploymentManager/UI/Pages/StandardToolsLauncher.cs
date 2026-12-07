using System.ComponentModel;
using System.Diagnostics;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.UI.Pages;

// This regular-user host never initializes the deployment wizard or any
// IIS/SQL monitor. Opening the admin GUI is an explicit separate OS launch.
internal sealed class StandardToolsLauncher : Form
{
    private readonly Label _detail = new() { AutoSize = true, MaximumSize = new Size(540, 0) };
    private const string Headline = "Build tools • standard user";

    internal StandardToolsLauncher()
    {
        Text = "GWD " + ProductInfo.DisplayVersion + " — " + Headline;
        Icon = SystemIcons.Application;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(600, 275);
        MinimumSize = new Size(470, 235);
        GwdUi.ConfigureForm(this);
        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(18), AutoScroll = true };
        actions.Controls.Add(new Label { Text = Headline, AutoSize = true });
        Add("Compile Only…", () => OpenStandardTool(publish: false));
        Add("Publish Only…", () => OpenStandardTool(publish: true));
        Add("Open deployment tools as Administrator…", OpenAdministrativeGui);
        _detail.Text = "Compile and folder Publish do not require IIS, SQL or a saved deployment profile.";
        actions.Controls.Add(_detail);
        Controls.Add(actions);

        void Add(string caption, Action open)
        {
            var button = new Button { Text = caption, AutoSize = true };
            button.Click += (_, _) => open();
            actions.Controls.Add(button);
        }
    }

    private void OpenStandardTool(bool publish)
    {
        LogService? log = null;
        try
        {
            WindowsOperationPrivilege.RequireStandardBuildToken();
            var app = new AppDataService();
            log = new LogService(app);
            var activeLog = log;
            var runner = new CommandRunner();
            runner.Output += line =>
            {
                try { activeLog.Write(line); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Debug.WriteLine("Unable to persist standard tool output: " + ex.GetType().Name);
                }
            };
            var deployment = new DeploymentService(runner, new SqlServerService(runner, new PrerequisiteService(runner)), app);
            var selection = new DeploymentProfile();
            _detail.Text = "Current Log: " + log.LogFile;
            using Form dialog = publish
                ? new PublishOnlyForm(selection, deployment.PublishOnlyAsync)
                : new CompileOnlyForm(selection, deployment, runner);
            dialog.ShowDialog(this);
        }
        catch (Exception ex)
        {
            _detail.Text = "Could not open the standard tool: " + SecretRedactor.Redact(ex.Message);
        }
        finally { log?.CloseSession(); }
    }

    private void OpenAdministrativeGui()
    {
        try
        {
            var executable = Application.ExecutablePath;
            if (!File.Exists(executable) || !executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Start the published GWD executable to open the deployment tools.");
            using var process = Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" });
            _detail.Text = "The deployment tools open in a separate window. No operation was started automatically.";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { _detail.Text = "Administrator request cancelled."; }
        catch (Exception ex) { _detail.Text = SecretRedactor.Redact(ex.Message); }
    }
}
