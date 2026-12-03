using System.Reflection;
using System.Text.Json.Nodes;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class V345PerformanceTests
{
    internal static async Task Run(string testRoot)
    {
        static void Check(bool value, string name)
        {
            if (!value) throw new InvalidOperationException(name);
            Console.WriteLine("PASS: " + name);
        }
        var root = Path.Combine(testRoot, "v345-performance");
        Directory.CreateDirectory(root);
        var profile = new DeploymentProfile();
        Check(!profile.CreateBackupBeforeDeployment && !profile.KeepPreviousDeploymentForRollback
            && !profile.DirectCheckoutBuild && profile.LocalBuildConfiguration == "Debug"
            && profile.AutomaticallyCleanOldTestArtifacts && profile.BackgroundCleanupAfterSuccess
            && profile.TestArtifactRetentionDays == 2
            && profile.ApplicationBackupRetentionDays == 7 && profile.AutomaticallyCleanExpiredApplicationBackups,
            "Conservative defaults and seven-day application backup retention");
        var type = typeof(DeploymentService);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        profile.BuildMode = "Fast IIS Update";
        profile.TargetMode = "Local Server";
        profile.DeploymentLayout = "Single Folder";
        profile.RequiresNode = true;
        profile.OfflineBuild = true;
        profile.DependencyResolutionMode = "Offline Only";
        Check((bool)type.GetMethod("CanUseFastArtifact", flags)!.Invoke(null, [profile])!,
            "Fast artifact eligibility independent of both backup options");
        try
        {
            type.GetMethod("RequireExplicitBackupForPersistentData", flags)!.Invoke(null, [profile]);
            throw new InvalidOperationException("Persistent backup refusal missing");
        }
        catch (TargetInvocationException ex) when (ex.InnerException is IOException)
        {
            Check(!profile.CreateBackupBeforeDeployment && !profile.KeepPreviousDeploymentForRollback,
                "Persistent backup refusal never changes selected policy");
        }
        profile.BuildMode = "Fast Local Test";
        profile.LocalBuildConfiguration = "Release";
        profile.ApiProjectPath = Path.Combine(root, "Example.csproj");
        var args = (string)type.GetMethod("BuildSourceRestoreArguments", flags)!
            .Invoke(null, [profile, Path.Combine(root, "packages"), null, false])!;
        Check(args.Contains("-p:Configuration=Release") && args.Contains("-p:SkipClientBuild=true"),
            "Local Release restore matches build configuration");

        var backup = Path.Combine(root, "Backups");
        Directory.CreateDirectory(backup);
        var protectedFile = Path.Combine(backup, "retain.txt");
        File.WriteAllText(protectedFile, "never delete");
        // Synthetic backup only: retirement is visible before a worker deletes bytes.
        var fixtureBackup = Path.Combine(root, "fixture-backup");
        var fixtureTarget = Path.Combine(root, "fixture-target");
        var fixtureRestore = Path.Combine(root, "fixture-restore");
        Directory.CreateDirectory(fixtureBackup);
        File.WriteAllText(Path.Combine(fixtureBackup, "app.dll"), "synthetic payload");
        BackupIntegrity.Complete(fixtureBackup, "Fixture", fixtureTarget, BackupIntegrity.Capture(fixtureBackup));
        Check(!BackupIntegrity.IsRetiring(fixtureBackup) &&
            BackupIntegrity.Require(fixtureBackup, "Fixture", fixtureTarget).Project == "Fixture",
            "Complete backup is selectable before retirement");
        var retirementMarker = fixtureBackup + ".retiring.json";
        File.WriteAllText(retirementMarker, "{}");
        Check(BackupIntegrity.IsRetiring(fixtureBackup), "Unresolved retirement marker excludes backup selection");
        try
        {
            BackupIntegrity.PrepareVerifiedCopy(fixtureBackup, fixtureRestore, "Fixture", fixtureTarget);
            throw new InvalidOperationException("Retiring backup was selectable");
        }
        catch (IOException)
        {
            Check(!Directory.Exists(fixtureRestore) && File.Exists(Path.Combine(fixtureBackup, "app.dll")),
                "Retiring backup cannot create a restore copy or change the payload");
        }
        try
        {
            BackupIntegrity.Require(fixtureBackup, "Fixture", fixtureTarget);
            throw new InvalidOperationException("Retiring backup verified as restorable");
        }
        catch (IOException) { Check(true, "Retiring backup cannot pass ordinary verification"); }
        var cleanup = typeof(PostSuccessArtifactCleanup);
        var describe = cleanup.GetMethod("Describe", flags)!;
        var enqueue = cleanup.GetMethod("Enqueue", flags)!;
        var entryType = cleanup.GetNestedType("Entry", BindingFlags.NonPublic)!;
        var approved = Path.Combine(root, "LocalTestResults");
        Directory.CreateDirectory(approved);
        string Register(bool extra)
        {
            var folder = Path.Combine(approved, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, ".smart-deploy-state.json");
            File.WriteAllText(file, "{}");
            var entries = Array.CreateInstance(entryType, 1);
            entries.SetValue(describe.Invoke(null, [folder, file, false]), 0);
            enqueue.Invoke(null, [root, approved, folder, "LocalTest", entries, new[] { backup }, "", 2, null]);
            if (extra) File.WriteAllText(Path.Combine(folder, "unknown.txt"), "preserve");
            return folder;
        }
        var eligible = Register(false);
        var refused = Register(true);
        var queue = Path.Combine(root, "PostSuccessCleanup");
        foreach (var receipt in Directory.EnumerateFiles(queue, "*.json"))
        {
            var doc = JsonNode.Parse(File.ReadAllText(receipt))!.AsObject();
            doc["DueUtc"] = DateTime.UtcNow.AddDays(-1).ToString("O");
            File.WriteAllText(receipt, doc.ToJsonString());
        }
        using (await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(root, CancellationToken.None))
        {
            await PostSuccessArtifactCleanup.RunAsync(root, Console.WriteLine, CancellationToken.None);
            Check(Directory.Exists(eligible), "Cleanup yields to operation lease");
        }
        await PostSuccessArtifactCleanup.RunAsync(root, Console.WriteLine, CancellationToken.None);
        Check(!Directory.Exists(eligible), "Expired owned report deleted");
        Check(File.Exists(Path.Combine(refused, "unknown.txt")) &&
            File.Exists(Path.Combine(refused, ".smart-deploy-state.json")), "Unknown contents prevent cleanup");
        Check(File.ReadAllText(protectedFile) == "never delete", "Backup stays untouched");
        var status = PostSuccessArtifactCleanup.ReadStatus(root);
        Check(status.Contains("Completed") && status.Contains("Skipped"), "Durable cleanup result visible");
    }
}
