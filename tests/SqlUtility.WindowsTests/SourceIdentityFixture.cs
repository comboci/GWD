using System.Diagnostics;
using System.Reflection;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

internal static class SourceIdentityFixture
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    internal static void Run()
    {
        var previous = Environment.GetEnvironmentVariable("GWDM_APPDATA_ROOT");
        var temporary = Directory.CreateTempSubdirectory("GWD-SourceIdentity-");
        try
        {
            Environment.SetEnvironmentVariable("GWDM_APPDATA_ROOT", Path.Combine(temporary.FullName, "settings"));
            using var wizard = (Form)Activator.CreateInstance(typeof(WizardForm), Members, null, [false], null)!;
            typeof(WizardForm).GetMethod("InitializeStartupProject", Members)!.Invoke(wizard, [null]);
            _ = wizard.Handle;
            T Field<T>(string name) => (T)typeof(WizardForm).GetField(name, Members)!.GetValue(wizard)!;
            TextBox Box(string name)
            {
                var view = Field<Panel>("_content").Controls.Cast<Control>().Single(c => c.GetType().Name == "DeploymentSourceView");
                return (TextBox)view.GetType().GetProperty(name, Members)!.GetValue(view)!;
            }
            string Fixture(string name)
            {
                var folder = Directory.CreateDirectory(Path.Combine(temporary.FullName, name)).FullName;
                File.WriteAllText(Path.Combine(folder, name + ".Api.csproj"),
                    """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
                return folder;
            }
            var alpha = Fixture("Alpha");
            var beta = Fixture("Beta");
            // Missing credentials let the optional probe stop before any network connection.
            File.WriteAllText(Path.Combine(alpha, "appsettings.Production.json"),
                """{"ConnectionStrings":{"Alpha":"Server=alpha-test;Database=AlphaCatalog;User ID=fixture"}}""");
            var model = Field<DeploymentProfile>("_profile");
            void ExpectName(string name)
            {
                if (Box("App").Text != name || model.ApplicationName != name || Field<Label>("_dashboardProject").Text != name)
                    throw new InvalidOperationException("Application field, profile and dashboard must agree on " + name);
            }
            void WaitFor(string folder)
            {
                var timeout = Stopwatch.StartNew();
                while (!Field<Func<bool>>("_sourcePresenterFresh")() || Path.GetDirectoryName(model.ApiProjectPath) != folder)
                {
                    if (timeout.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Waiting for source preview: " + folder);
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
            }
            Box("Source").Text = alpha;
            WaitFor(alpha);
            ExpectName("Alpha");
            if (model.DatabaseName != "AlphaCatalog" || model.UseWindowsAuthentication)
                throw new InvalidOperationException("Expected the selected source's SQL login and catalog.");
            model.SqlPassword = "synthetic override";
            Box("Source").Text = beta;
            if (model.DatabaseName.Length != 0 || model.SqlInstance.Length != 0 || model.SqlCredentialConfigured ||
                model.ConnectionStringName.Length != 0 || model.SqlPassword.Length != 0)
                throw new InvalidOperationException("Previous SQL target or credentials survived a source change.");
            if (Box("App").Text.Length != 0 || Field<Label>("_dashboardProject").Text == "Alpha")
                throw new InvalidOperationException("Previous application remained visible while the new source was being checked.");
            WaitFor(beta);
            ExpectName("Beta");

            Box("Source").Text = alpha;
            Box("Source").Text = beta;
            Box("App").Text = "Custom display name";
            WaitFor(beta);
            ExpectName("Custom display name");
            typeof(WizardForm).GetMethod("RebuildCurrentPage", Members)!.Invoke(wizard, null);
            WaitFor(beta);
            ExpectName("Custom display name");
            Console.WriteLine("PASS — changing source updates project identity and same-source refresh preserves edits.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GWDM_APPDATA_ROOT", previous);
            temporary.Delete(recursive: true);
        }
    }
}
