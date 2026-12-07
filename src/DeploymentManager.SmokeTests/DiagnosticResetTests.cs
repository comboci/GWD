using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class DiagnosticResetTests
{
    internal static void Run(string root)
    {
        void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            Console.WriteLine("PASS: " + description);
        }
        var data = new AppDataService();
        var history = new DeploymentHistoryService();
        var log = new LogService(data);
        var fixture = Path.Combine(root, "fixture");
        Directory.CreateDirectory(fixture);
        var profile = new DeploymentProfile
        {
            ApplicationName = "Diagnostic reset fixture",
            SourceFolder = Path.Combine(fixture, "source"),
            HostingRoot = Path.Combine(fixture, "hosted"),
            DeploymentRoot = Path.Combine(fixture, "deployments"),
            BackupRoot = Path.Combine(fixture, "backups"),
            DeploymentRepositoryFolder = Path.Combine(fixture, "repo"),
            WorkspaceRoot = Path.Combine(fixture, "workspace"),
            InstallerCacheFolder = Path.Combine(fixture, "repo", "Installers"),
            DataProtectionKeyRingPath = Path.Combine(fixture, "keys")
        };

        string Write(string path, string value = "fixture")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
            return path;
        }

        var old = new[]
        {
            Write(Path.Combine(data.Logs, "old.log")),
            Write(Path.Combine(data.ErrorReports, "error.txt")),
            Write(Path.Combine(data.CrashReports, "crash.txt")),
            Write(Path.Combine(data.InternalDiagnosticsFolder, "internal.log")),
            Write(Path.Combine(data.Root, "CodeQuality", "build.json")),
            Write(Path.Combine(data.Root, "CodeQuality", "build", "stage.log")),
            Write(Path.Combine(history.Root, "project.jsonl")),
            Write(Path.Combine(history.Root, ".index-v2", "project.jsonl.index.json")),
            Write(Path.Combine(history.Root, ".index-v3", "project.jsonl.index.json"))
        };
        var retained = new[]
        {
            Write(Path.Combine(data.Root, "IisAttempts", "attempt.json")),
            Write(Path.Combine(data.Projects, "fixture.json"), System.Text.Json.JsonSerializer.Serialize(profile)),
            Write(Path.Combine(data.Cache, "package.bin")),
            Write(Path.Combine(data.Root, "Profiles", "saved.json")),
            Write(Path.Combine(profile.HostingRoot, ".deployment-incomplete")),
            Write(Path.Combine(profile.BackupRoot, "backup.bin")),
            Write(Path.Combine(profile.DataProtectionKeyRingPath, "key.xml")),
            Write(Path.Combine(fixture, "exported-diagnostics.zip"))
        };
        log.Write("previous live line");
        var priorLog = log.LogFile;
        var rotated = false;
        var result = DiagnosticResetService.Reset(data, history, log, profile, () => rotated = true);
        Check(result.Complete && rotated && result.RemovedFiles >= old.Length + 1, "all diagnostic stores cleared and current writer rotated");
        Check(old.All(path => !File.Exists(path)) && !File.Exists(priorLog), "old reports, live session and index removed");
        Check(retained.All(File.Exists), "recovery, settings scope, cache, hosted files, backups, keys and exported copy retained");
        log.Write("new live line");
        log.CloseSession(); // Release the writer before reading its file on Windows.
        Check(log.LogFile != priorLog && File.ReadAllText(log.LogFile).Contains("new live line") &&
            !File.ReadAllText(log.LogFile).Contains("previous live line"), "new session never reopens old log");
        var blocked = Write(Path.Combine(data.Logs, "locked.log"));
        using (var locked = new FileStream(blocked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var partial = DiagnosticResetService.Reset(data, history, log, profile, () => { });
            Check(!partial.Complete && File.Exists(blocked), "locked diagnostic file reported as partial, never forced open");
        }
        Check(DiagnosticResetService.Reset(data, history, log, profile, () => { }).Complete, "retry clears previously locked file");
        var sentinel = Write(Path.Combine(data.Logs, "sentinel.log"));
        profile.HostingRoot = data.Logs;
        try
        {
            DiagnosticResetService.Reset(data, history, log, profile, () => { });
            throw new InvalidOperationException("Protected path overlap was accepted.");
        }
        catch (IOException) { Check(File.Exists(sentinel), "overlapping protected path blocks before deletion"); }
        log.CloseSession();
    }
}
