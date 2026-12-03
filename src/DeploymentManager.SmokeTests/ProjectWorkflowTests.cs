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
        Check(blank.BackupRoot == @"C:\WebDeploymentBackups" && !blank.CreateBackupBeforeDeployment,
            "new project has a generic backup destination and optional backup remains disabled");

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
        current.DatabaseMode = DatabaseContract.None;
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
                  (int)Method("AdjacentStage", Instance).Invoke(form, [0, 1])! == 5 &&
                  (int)Method("AdjacentStage", Instance).Invoke(form, [5, -1])! == 0 &&
                  (int)Method("AdjacentStage", Instance).Invoke(form, [5, 1])! == 2 &&
                  (int)Method("AdjacentStage", Instance).Invoke(form, [2, -1])! == 5 &&
                  !(bool)Method("CanSkipVerifiedStage", Instance).Invoke(form, [5])!,
                provider + " retains the normal database stage in both directions and cannot auto-skip placement");
        }
        current.DatabaseMode = DatabaseContract.None;
        Check(!(bool)Method("StageApplicable", Instance).Invoke(form, [5])! &&
              (int)Method("AdjacentStage", Instance).Invoke(form, [0, 1])! == 2,
              "explicit no-database profile skips database stage");
        current.DatabaseMode = DatabaseContract.SqlServer;
        Check((bool)Method("StageApplicable", Instance).Invoke(form, [5])!,
              "SQL Server retains the existing database stage");
        Check((int)Method("VisibleStageNumber", Instance).Invoke(form, [5])! == 2 && (int)Method("AdjacentStage", Instance).Invoke(form, [0, 1])! == 5, "SQL Server is visible page two with stable stage ID");
        current.TargetMode = "Remote IIS Server";
        Check((int)Method("AdjacentStage", Instance).Invoke(form, [5, 1])! == 1 && (int)Method("AdjacentStage", Instance).Invoke(form, [1, -1])! == 5, "remote configuration follows database settings");
        current.TargetMode = "Local Server";
        current.DatabaseMode = DatabaseContract.Unknown;
        Check((int)Method("AdjacentStage", Instance).Invoke(form, [0, 1])! == 5, "unknown provider can proceed to explicit correction");
        current.DatabaseMode = DatabaseContract.SqlServer;
        current.DatabaseProvider = "SqlServer"; current.DatabaseName = "OldDb"; current.SqlInstance = "OldServer"; current.SqlPassword = "old-test";
        // Render without a message pump or server operations, then inspect the preselected provider.
        Method("ShowPage", Instance).Invoke(form, [5]);
        static IEnumerable<Control> Descendants(Control root) => root.Controls.Cast<Control>().SelectMany(c => new[] { c }.Concat(Descendants(c)));
        var selector = Descendants(form).OfType<ComboBox>().Single(c=>c.Name=="DatabaseTypeOverride");
        var endpoint = Descendants(form).OfType<TextBox>().Single(c=>c.Name=="DatabaseServer");
        Check(selector.Text=="SQL Server" && endpoint.Text=="OldServer", "database page preselects provider and preserves detected non-local SQL endpoint");
        current.TargetMode = "Remote IIS Server";
        current.SqlInstance = ""; current.SqlPassword = "";
        Method("RebuildCurrentPage", Instance).Invoke(form, null);
        var remoteEndpoint = Descendants(form).OfType<TextBox>().Single(c=>c.Name=="DatabaseServer");
        var installRadio = Descendants(form).OfType<RadioButton>().Single(c=>c.Text=="Install SQL Server Express");
        Check(remoteEndpoint.Enabled && !installRadio.Enabled, "remote target with no discovered endpoint allows manual SQL server entry, not local installation");
        remoteEndpoint.Text = "sql.example.invalid";
        Check(current.SqlInstance == "sql.example.invalid", "remote endpoint entry updates selected profile without executing SQL");
        current.TargetMode = "Local Server";
        current.SqlInstance = "OldServer"; current.SqlPassword = "old-test";
        Method("ApplyDatabaseTypeOverride", Instance).Invoke(form, ["SQLite"]);
        Check(current.DatabaseMode == DatabaseContract.Local && current.DatabaseProvider == "SQLite" && current.SqlInstance == "" && current.DatabaseName == "" && current.SqlPassword == "" && !current.SqlCredentialConfigured, "provider override clears incompatible credentials and placement");
        Method("RebuildCurrentPage", Instance).Invoke(form, null);
        Check(Descendants(form).OfType<ComboBox>().Single(c=>c.Name=="DatabaseTypeOverride").Text=="SQLite" && !Descendants(form).OfType<TextBox>().Any(c=>c.Name=="DatabaseServer"), "SQLite shows only file database settings in same stage");
        Method("ApplyDatabaseTypeOverride", Instance).Invoke(form, ["No Database"]);
        Check(current.DatabaseMode == DatabaseContract.None && current.ConnectionStringName == "" && current.DatabaseFilePath == "", "explicit no database clears provider-specific selection");
        Method("RebuildCurrentPage", Instance).Invoke(form, null);
        Check((int)Method("AdjacentStage", Instance).Invoke(form, [5, 1])! == 2, "leaving explicit no-database page proceeds to environment");
        Method("ShowPage", Instance).Invoke(form, [2]);
        Check(!(bool)Method("StageApplicable", Instance).Invoke(form, [5])!, "no-database stage disappears after leaving");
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
