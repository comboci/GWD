using System.Reflection;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

// Owner-only isolated UI fixture. No actual source project, build, IIS or SQL
// operation is needed to exercise the session boundary and delayed runner output.
internal static class ProjectSessionFixture
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidOperationException(detail);
    }
    private static string ReadLog(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(input);
        return reader.ReadToEnd();
    }

    internal static void Run()
    {
        var prior = Environment.GetEnvironmentVariable("GWDM_APPDATA_ROOT");
        var temporary = Directory.CreateTempSubdirectory("GWD-ProjectSession-");
        try
        {
            Environment.SetEnvironmentVariable("GWDM_APPDATA_ROOT", Path.Combine(temporary.FullName, "settings"));
            using var wizard = (Form)Activator.CreateInstance(typeof(WizardForm), Instance, null, [false], null)!;
            T Field<T>(string name) => (T)typeof(WizardForm).GetField(name, Instance)!.GetValue(wizard)!;
            void Set(string name, object? value) => typeof(WizardForm).GetField(name, Instance)!.SetValue(wizard, value);
            object? Call(string name, params object?[] arguments) =>
                typeof(WizardForm).GetMethod(name, Instance)!.Invoke(wizard, arguments);
            object? StaticCall(string name, params object?[] arguments) =>
                typeof(WizardForm).GetMethod(name, Static)!.Invoke(null, arguments);
            Guid SessionId()
            {
                var session = Field<object>("_projectSession");
                return (Guid)session.GetType().GetProperty("Id", Instance)!.GetValue(session)!;
            }
            DeploymentProfile Profile(string name) => new()
            {
                ApplicationName = name, SiteName = name, AppPoolName = name,
                SourceFolder = "", ReadyPublishFolder = "", DatabaseMode = DatabaseContract.None,
                BuildMode = "Fast Local Test"
            };

            Call("InitializeStartupProject", (object?)null);
            _ = wizard.Handle;
            var appData = Field<AppDataService>("_appData");
            Directory.CreateDirectory(appData.Profiles);
            var history = Directory.CreateDirectory(Path.Combine(appData.Root, "IisAttempts"));
            var retainedEvidence = Path.Combine(history.FullName, "fixture-evidence.txt");
            File.WriteAllText(retainedEvidence, "historical evidence");
            var alphaFile = Path.Combine(appData.Profiles, "Alpha.json");
            var betaFile = Path.Combine(appData.Profiles, "Beta.json");
            StaticCall("WriteProjectProfileFile", alphaFile, Profile("Alpha"), true);
            StaticCall("WriteProjectProfileFile", betaFile, Profile("Beta"), false);
            object Snapshot(string path) => StaticCall("ReadProjectProfileSnapshot", path)!;
            Call("ApplyLoadedProject", alphaFile, Snapshot(alphaFile));

            var alpha = Field<DeploymentProfile>("_profile");
            var alphaSession = SessionId();
            var alphaRunner = Field<CommandRunner>("_runner");
            var alphaEngine = Field<DeploymentService>("_deployment");
            var alphaSql = Field<SqlServerService>("_sql");
            var alphaHealth = Field<BackgroundHealthMonitor>("_healthMonitor");
            var alphaLog = Field<LogService>("_logService").LogFile;
            alphaRunner.Report("ALPHA_BEFORE_SWITCH");
            alpha.SqlPassword = "synthetic-fixture-sql";
            alpha.RemotePassword = "synthetic-fixture-remote";
            typeof(DeploymentProfile).GetProperty("SqlFullDeployConnectionString", Instance)!
                .SetValue(alpha, "synthetic fixture exact connection");
            Set("_lastSuccessfulPublishPath", "old-publish");
            Set("_directCompileResultKey", "old-compile");
            Set("_directCompileResult", "old result");
            Set("_sqlInstances", new List<SqlInstanceInfo> { new("OldInstance", "", "") });
            Set("_iisAutoVerified", true);
            Set("_scanCompleted", true);
            Set("_offlineDependenciesReady", true);
            Set("_autoSelectedSqlInstance", true);

            // Active mutation gate must block even a direct call to the common reset.
            Set("_utilityMutationRunning", true);
            try
            {
                Call("ResetProjectSessionCore", Profile("Blocked"), false, true, true, false);
                throw new InvalidOperationException("Active operation was abandoned.");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidOperationException) { }
            finally { Set("_utilityMutationRunning", false); }
            Check(SessionId() == alphaSession && ReferenceEquals(alpha, Field<DeploymentProfile>("_profile")),
                "Active mutation gate did not preserve the current session.");

            // A profile replaced after parsing must fail BEFORE the old session is retired.
            var stale = Snapshot(betaFile);
            File.AppendAllText(betaFile, " ");
            try
            {
                Call("ApplyLoadedProject", betaFile, stale);
                throw new InvalidOperationException("Changed profile was incorrectly accepted.");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is IOException) { }
            Check(SessionId() == alphaSession && ReferenceEquals(alpha, Field<DeploymentProfile>("_profile")),
                "A rejected load replaced the active session.");

            Call("ApplyLoadedProject", betaFile, Snapshot(betaFile));
            var beta = Field<DeploymentProfile>("_profile");
            var betaSession = SessionId();
            var betaLog = Field<LogService>("_logService").LogFile;
            Check(beta.ApplicationName == "Beta" && !ReferenceEquals(alpha, beta) && betaSession != alphaSession,
                "Project identity did not change atomically.");
            Check(!ReferenceEquals(alphaRunner, Field<CommandRunner>("_runner")) &&
                !ReferenceEquals(alphaEngine, Field<DeploymentService>("_deployment")) &&
                !ReferenceEquals(alphaSql, Field<SqlServerService>("_sql")) &&
                !ReferenceEquals(alphaHealth, Field<BackgroundHealthMonitor>("_healthMonitor")),
                "A previous project's service instance survived.");
            Check(alpha.SqlPassword.Length == 0 && alpha.RemotePassword.Length == 0 &&
                !alpha.SqlCredentialConfigured && typeof(DeploymentProfile).GetProperty("SqlFullDeployConnectionString", Instance)!
                    .GetValue(alpha) is null, "Old profile credentials were not retired.");
            Check(beta.SqlPassword.Length == 0 && beta.RemotePassword.Length == 0 && !beta.SqlCredentialConfigured,
                "New profile inherited session credentials.");
            Check(Field<string?>("_lastSuccessfulPublishPath") is null && Field<string?>("_directCompileResultKey") is null &&
                Field<string>("_directCompileResult") == "Ready to compile" && Field<List<SqlInstanceInfo>>("_sqlInstances").Count == 0 &&
                !Field<bool>("_iisAutoVerified") && !Field<bool>("_scanCompleted") && !Field<bool>("_offlineDependenciesReady") &&
                !Field<bool>("_autoSelectedSqlInstance") && Field<int>("_pageIndex") == 0,
                "Previous project evidence or presenter state survived.");
            alphaRunner.Report("ALPHA_LATE_FIXTURE");
            Field<CommandRunner>("_runner").Report("BETA_ACTIVE_FIXTURE");
            Check(alphaLog != betaLog && ReadLog(alphaLog).Contains("ALPHA_LATE_FIXTURE") &&
                ReadLog(alphaLog).Contains("[RETIRED SESSION") && !ReadLog(betaLog).Contains("ALPHA_LATE_FIXTURE"),
                "Late output was not isolated on disk.");
            Check(!Field<Queue<(DateTime At, string Line)>>("_pendingUiLogLines").Any(x => x.Line.Contains("ALPHA_LATE_FIXTURE")),
                "Late retired output reached the active UI queue.");

            // Same-profile reload MUST also create a fresh epoch.
            Call("ApplyLoadedProject", betaFile, Snapshot(betaFile));
            Check(SessionId() != betaSession && !ReferenceEquals(beta, Field<DeploymentProfile>("_profile")),
                "Same-profile reload reused the old session.");
            var retainedPath = Field<string?>("_selectedProjectPath");
            var retainedLog = Field<LogService>("_logService").LogFile;
            var beforeStartOver = SessionId();
            var retiredRunner = Field<CommandRunner>("_runner");
            // Same central boundary called by the confirmed Start Over action.
            Call("ResetProjectSessionCore", Profile("Beta"), false, true, false, true);
            retiredRunner.Report("KEEP_LOG_RETIRED_FIXTURE");
            Check(SessionId() != beforeStartOver && Field<string?>("_selectedProjectPath") == retainedPath &&
                Field<LogService>("_logService").LogFile == retainedLog &&
                ReadLog(retainedLog).Contains("[RETIRED SESSION") &&
                !Field<Queue<(DateTime At, string Line)>>("_pendingUiLogLines").Any(x => x.Line.Contains("KEEP_LOG_RETIRED_FIXTURE")),
                "Start Over Keep Log did not preserve selection and isolate late UI output.");
            var keepSession = SessionId();
            Call("ResetProjectSessionCore", Profile("Beta"), false, true, true, true);
            Check(SessionId() != keepSession && Field<LogService>("_logService").LogFile != retainedLog &&
                Field<string?>("_selectedProjectPath") == retainedPath, "Start Over Clear Log did not rotate the session.");
            Check(File.Exists(alphaFile) && File.Exists(betaFile), "Switch deleted a saved project.");
            Check(File.ReadAllText(retainedEvidence) == "historical evidence", "Switch modified historical recovery evidence.");
            Console.WriteLine("PASS — Project Session reset, exact profile bytes, service ownership and retired log routing.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GWDM_APPDATA_ROOT", prior);
            temporary.Delete(recursive: true);
        }
    }
}
