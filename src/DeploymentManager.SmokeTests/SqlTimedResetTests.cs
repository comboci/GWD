using System.Reflection;
using GenericWeb.DeploymentManager;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;
using System.Windows.Forms;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class SqlTimedResetTests
{
    internal static void Run()
    {
        int count = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            Console.WriteLine("PASS: " + name); count++;
        }

        Check(SqlConnectionStrategy.IsPasswordRejection(18456, 1) &&
            SqlConnectionStrategy.IsPasswordRejection(18456, 8) &&
            SqlConnectionStrategy.IsPasswordRejection(18487, 1) &&
            SqlConnectionStrategy.IsPasswordRejection(18488, 1),
            "Provider-confirmed SA password rejection candidates");
        Check(new[] { 2, 5, 6, 7, 11, 12, 18, 38, 58 }.All(s => !SqlConnectionStrategy.IsPasswordRejection(18456, (byte)s)) &&
            !SqlConnectionStrategy.IsPasswordRejection(18452, 1) &&
            !SqlConnectionStrategy.IsPasswordRejection(4060, 1) &&
            !SqlConnectionStrategy.IsPasswordRejection(-2, 0), "Nonpassword states and network/database failures rejected");
        Check(SqlServerService.LocalSaRecoveryInstance(".") == "MSSQLSERVER" &&
            SqlServerService.LocalSaRecoveryInstance(@".\SQLEXPRESS") == "SQLEXPRESS" &&
            SqlServerService.LocalSaRecoveryInstance(Environment.MachineName + @"\DEV") == "DEV",
            "Local default/named identity recognized");
        Check(new[] { "other-host", @"server\SQLEXPRESS", "tcp:127.0.0.1,1433", "localhost,1433", @"localhost\bad\name", "localhost;User ID=sa" }
            .All(s => SqlServerService.LocalSaRecoveryInstance(s) is null), "Remote, aliased or malformed identity rejected");

        var profile = new DeploymentProfile
        {
            SqlInstance = @".\SQLEXPRESS", DatabaseName = "TestOnly",
            SqlUserName = "sa", SqlPassword = "Synthetic-old-123!", UseWindowsAuthentication = false
        };
        var strategy = new SqlConnectionStrategy(_ => { }, s => [s], (_, _) =>
            throw new InvalidOperationException("Login failed for user 'sa' (synthetic text only)"));
        try
        {
            using var unexpected = strategy.OpenAsync(profile, "master").GetAwaiter().GetResult();
            throw new Exception("Expected rejected synthetic login");
        }
        catch (SqlConnectionVerificationException error)
        {
            Check(!error.SaPasswordResetEligible && error.ProviderNumber is null &&
                !strategy.State(profile).Verified, "Untrusted error text cannot trigger automatic reset");
        }

        // Real WinForms modal timer on the isolated smoke-test process; no SQL
        // connection, login changes, service manipulation or actual credentials.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var formType = typeof(WizardForm).Assembly.GetType("GenericWeb.DeploymentManager.SqlPasswordResetForm")
            ?? throw new InvalidOperationException("Missing reset dialog");
        const string candidate = "Synthetic-New-Only123!";
        Form NewDialog(CancellationToken ct = default) =>
            (Form)Activator.CreateInstance(formType, BindingFlags.Instance | BindingFlags.NonPublic, null,
                new object[] { @".\SQLEXPRESS", "TestOnly", (Func<string>)(() => candidate), "Synthetic-old-123!", ct }, null)!;
        bool ByTimeout(Form form) => (bool)formType.GetProperty("AcceptedByTimeout", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
        string Chosen(Form form) => (string)formType.GetProperty("SelectedPassword", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(form)!;
        using (var dialog = NewDialog())
        using (var watchdog = new System.Windows.Forms.Timer { Interval = 20000 })
        {
            watchdog.Tick += (_, _) => { watchdog.Stop(); dialog.DialogResult = DialogResult.Cancel; dialog.Close(); };
            dialog.Shown += (_, _) => watchdog.Start();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var result = dialog.ShowDialog();
            watchdog.Stop();
            Check(result == DialogResult.OK && ByTimeout(dialog) && Chosen(dialog) == candidate &&
                clock.Elapsed >= TimeSpan.FromSeconds(10), "Unattended dialog accepts generated candidate after ten seconds");
        }
        using (var cancel = new CancellationTokenSource())
        using (var dialog = NewDialog(cancel.Token))
        using (var timer = new System.Windows.Forms.Timer { Interval = 250 })
        {
            timer.Tick += (_, _) => { timer.Stop(); cancel.Cancel(); };
            dialog.Shown += (_, _) => timer.Start();
            Check(dialog.ShowDialog() == DialogResult.Cancel && !ByTimeout(dialog) && Chosen(dialog) == "",
                "Cancellation prevents reset before deadline");
        }
        using (var dialog = NewDialog())
        using (var timer = new System.Windows.Forms.Timer { Interval = 250 })
        {
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                var reset = (Button)formType.GetField("_reset", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
                reset.PerformClick();
            };
            dialog.Shown += (_, _) => timer.Start();
            Check(dialog.ShowDialog() == DialogResult.OK && !ByTimeout(dialog) && Chosen(dialog) == candidate,
                "Reset now accepts selected candidate without timer");
        }
        using (var dialog = NewDialog())
        using (var timer = new System.Windows.Forms.Timer { Interval = 250 })
        {
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                var password = (TextBox)formType.GetField("_password", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
                password.Text = "Edited-Password-123!";
                var paused = (bool)formType.GetField("_paused", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog)!;
                Check(paused, "Editing a password pauses automatic reset");
                dialog.DialogResult = DialogResult.Cancel;
                dialog.Close();
            };
            dialog.Shown += (_, _) => timer.Start();
            Check(dialog.ShowDialog() == DialogResult.Cancel && Chosen(dialog) == "", "Edited password not applied after cancel");
        }
        Console.WriteLine($"{count} synthetic SQL timed-reset checks; no real SQL connection or password change.");
    }
}
