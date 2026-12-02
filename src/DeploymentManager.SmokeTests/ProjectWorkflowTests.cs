using System.Reflection;
using System.Text.Json;
using GenericWeb.DeploymentManager;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class ProjectWorkflowTests
{
    internal static void Run(string root)
    {
        const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        var type = typeof(WizardForm);
        MethodInfo Method(string name, BindingFlags flags) =>
            type.GetMethod(name, flags) ?? throw new MissingMethodException(name);
        FieldInfo Field(string name) =>
            type.GetField(name, Instance) ?? throw new MissingFieldException(name);
        int passed = 0;
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            Console.WriteLine("PASS: " + name); passed++;
        }

        var policies = new BuildDependencyModes("Hybrid", "Offline Only", "Online", "Offline Only");
        Check(policies.ForBuild("Fast Local Test") == "Hybrid" &&
              policies.ForBuild("Fast IIS Update") == "Offline Only" &&
              policies.ForBuild("Full IIS Deploy") == "Online" &&
              policies.ForBuild("Visual Studio prepared") == "Offline Only",
            "each build mode has its own dependency policy");
        var neutral=new BuildDependencyModes("Neutral","Offline Only","Neutral","Hybrid").Normalized();
        Check(neutral.ForBuild("Fast Local Test")=="Neutral" && neutral.ForBuild("Full IIS Deploy")=="Neutral","Neutral survives policy normalization and per-mode selection");
        var restore=typeof(DeploymentService).GetMethod("BuildSourceRestoreArguments",BindingFlags.Static|BindingFlags.NonPublic)!;
        var neutralProfile=new DeploymentProfile{ApiProjectPath=Path.Combine(root,"Test.csproj"),BuildMode="Full IIS Deploy",DependencyResolutionMode="Neutral"};
        var args=(string)restore.Invoke(null,[neutralProfile,Path.Combine(root,"cache"),null,false])!;
        Check(!args.Contains("--packages")&&!args.Contains("--configfile")&&!args.Contains("--no-http-cache")&&args.Contains("-p:Configuration=Release"),"Neutral uses native NuGet configuration, no forced GWD cache or feed");
        var data = new AppDataService();
        data.SaveBuildDependencyModes(policies);
        Check(new AppDataService().GetBuildDependencyModes() == policies, "independent policies persist across service instances");
        var blank = (DeploymentProfile)Method("CreateBlankProject", Static).Invoke(null,
            [Path.Combine(root, "repo"), Path.Combine(root, "workspace"), policies])!;
        Check(blank.ApplicationName == "" && blank.SiteName == "" && blank.DatabaseName == "" &&
            blank.HostingRoot == "" && blank.SourceFolder == "" && blank.SqlInstance == "" &&
            blank.TargetMode == "Local Server" && blank.SqlPassword == "" && blank.RemotePassword == "" &&
            blank.DependencyResolutionMode == "Hybrid", "new project has blank identity and fresh configuration");

        var profile = new DeploymentProfile
        {
            ApplicationName = "Fixture", SiteName = "FixtureSite", AppPoolName = "FixturePool",
            DatabaseName = "FixtureDB", SourceFolder = Path.Combine(root, "source"),
            HostingRoot = Path.Combine(root, "hosted"), DeploymentRoot = Path.Combine(root, "deployments"),
            BackupRoot = Path.Combine(root, "backups"), TargetMode = "Remote IIS Server", TargetHost = "192.0.2.1",
            RemoteWinRmPort = 5986, RemoteUseSsl = true, RemoteUserName = "fixture-user",
            RemotePassword = "synthetic-remote-secret", SqlPassword = "synthetic-sql-secret",
            BuildMode = "Fast IIS Update", DependencyResolutionMode = "Offline Only", OfflineBuild = true,
            CreateBackupBeforeDeployment = true, KeepPreviousDeploymentForRollback = true,
            PreviousDeploymentRetentionCount = 3, PreserveProductionDirectories = ["Attachments"],
            DataProtectionKeyRingPath = Path.Combine(root, "keys")
        };
        var file = Path.Combine(root, "fixture-profile.json");
        Method("WriteProjectProfileFile", Static).Invoke(null, [file, profile, true]);
        var read = Method("ReadProjectProfileFile", Static);
        var loaded = ((DeploymentProfile Profile, bool SourceLocked))read.Invoke(null, [file])!;
        Check(loaded.SourceLocked && JsonSerializer.Serialize(loaded.Profile) == JsonSerializer.Serialize(profile),
            "complete serializable profile round trips");
        Check(loaded.Profile.SqlPassword == "" && loaded.Profile.RemotePassword == "" &&
            !File.ReadAllText(file).Contains("synthetic-"), "credentials excluded");
        var malformed = Path.Combine(root, "malformed-profile.json");
        File.WriteAllText(malformed, "{\"SchemaVersion\":2,\"SourceLocked\":false}");
        try { read.Invoke(null, [malformed]); throw new InvalidOperationException("Incomplete profile accepted"); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException)
        { Check(true, "incomplete new-schema profile rejected"); }

        using var form = (WizardForm)Activator.CreateInstance(type, Instance, null, [false], null)!;
        var current = (DeploymentProfile)Field("_profile").GetValue(form)!;
        current.TargetMode = "Local Server";
        Check((int)Method("AdjacentStage", Instance).Invoke(form, [0, 1])! == 2 &&
            (int)Method("AdjacentStage", Instance).Invoke(form, [2, -1])! == 0 &&
            !(bool)Method("StageApplicable", Instance).Invoke(form, [1])!,
            "Local skips Remote in both directions");
        current.TargetMode = "Remote IIS Server";
        Check((int)Method("AdjacentStage", Instance).Invoke(form, [0, 1])! == 1 &&
            (bool)Method("StageApplicable", Instance).Invoke(form, [1])!, "Remote retains its own stage");
        current.TargetMode = "Local Server";
        current.BuildMode = "Full IIS Deploy";
        foreach (var provider in new[] { "SQLite", "Access" })
        {
            current.DatabaseMode = DatabaseContract.Local;
            current.DatabaseProvider = provider;
            Check((bool)Method("StageApplicable", Instance).Invoke(form, [5])! &&
                  (int)Method("AdjacentStage", Instance).Invoke(form, [4, 1])! == 5 &&
                  (int)Method("AdjacentStage", Instance).Invoke(form, [6, -1])! == 5 &&
                  !(bool)Method("CanSkipVerifiedStage", Instance).Invoke(form, [5])!,
                provider + " retains the normal database stage in both directions and cannot auto-skip placement");
        }
        current.DatabaseMode = DatabaseContract.None;
        Check(!(bool)Method("StageApplicable", Instance).Invoke(form, [5])! &&
              (int)Method("AdjacentStage", Instance).Invoke(form, [4, 1])! == 6,
              "explicit no-database profile skips database stage");
        current.DatabaseMode = DatabaseContract.SqlServer;
        Check((bool)Method("StageApplicable", Instance).Invoke(form, [5])!,
              "SQL Server retains the existing database stage");
        current.SqlPassword = "synthetic-retired-secret";
        Field("_scanCompleted").SetValue(form, true);
        Method("ResetProjectSession", Instance).Invoke(form, [blank, false]);
        Check(ReferenceEquals(Field("_profile").GetValue(form), blank) && current.SqlPassword == "" &&
            !(bool)Field("_scanCompleted").GetValue(form)! && (int)Field("_pageIndex").GetValue(form)! == 0,
            "new session retires old credentials, scan state and navigation");
        Check((string)type.GetProperty("CurrentProjectResult", Instance)!.GetValue(form)! == "NotStarted",
            "new project does not inherit prior success");
        Console.WriteLine($"{passed} project workflow smoke checks; no IIS deployment or SQL password change.");
    }
}
