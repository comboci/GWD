using GenericWeb.DeploymentManager.Services;
using GenericWeb.DeploymentManager.UI.Pages;

namespace GenericWeb.DeploymentManager;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Avoid native SNI deployment failures (Microsoft.Data.SqlClient.SNI.dll / 0x8007007E)
        // in the deployment tool itself. The manager primarily connects to local SQL Server instances,
        // so managed networking is a safer deployment-time dependency profile.
        AppContext.SetSwitch("Switch.Microsoft.Data.SqlClient.UseManagedNetworkingOnWindows", true);
        // Generated initialization uses ApplicationHighDpiMode=PerMonitorV2.
        // Configure DPI once before creating any WinForms controls.
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => SaveCrash(e.Exception, "UI thread");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => SaveCrash(e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString()), "AppDomain");
        if (!WindowsOperationPrivilege.IsElevated())
        {
            using var standard = new StandardToolsLauncher();
            standard.MakePrimary();
            Application.Run(standard);
            return;
        }

        // The existing deployment wizard is reached only from an already
        // elevated process; it never auto-elevates a compiler request.
        var appData = new Services.AppDataService();
        using var liveIis = new IisLiveInventory(appData.Root);
        liveIis.Start();
        using var start = new StartWindow(appData);
        start.MakePrimary();
        if (start.ShowDialog() != DialogResult.OK) return;
        using var main = new WizardForm(liveIis);
        main.MakePrimary();
        main.InitializeStartupProject(start.SelectedProfile);
        Application.Run(main);
    }

    private static void SaveCrash(Exception exception, string source)
    {
        try
        {
            var appData = new Services.AppDataService();
            var path = Path.Combine(appData.CrashReports, $"Crash-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
            File.WriteAllText(path, Services.SecretRedactor.Redact($"Generic Web Deployment Manager crash\r\nVersion: {Application.ProductVersion}\r\nTime: {DateTimeOffset.Now:O}\r\nSource: {source}\r\nOS: {Environment.OSVersion}\r\nRuntime: {Environment.Version}\r\n\r\n{exception}"));
            MessageBox.Show($"An application error was captured.\r\n\r\n{GenericWeb.DeploymentManager.Services.SecretRedactor.Redact(exception.Message)}\r\n\r\nCrash report:\r\n{path}", "Deployment Manager error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch (Exception ex) { Services.InternalDiagnostics.Record(ex, "Save crash report"); }
    }
}
