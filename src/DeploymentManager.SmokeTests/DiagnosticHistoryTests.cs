using System.IO.Compression;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class DiagnosticHistoryTests
{
    public static void Run(string root)
    {
        SecretRedactor.Register("1");
        SecretRedactor.Register("SyntheticDiagnosticSecret");
        var history = new DeploymentHistoryService();
        var record = new DeploymentHistoryRecord
        {
            AttemptId = "11111111111111111111111111111111",
            ProjectId = "11111111111111111111",
            ApplicationName = "test SyntheticDiagnosticSecret",
            StartedAtUtc = new DateTime(2026, 11, 25, 11, 11, 11, DateTimeKind.Utc),
            EventAtUtc = new DateTime(2026, 11, 25, 11, 11, 11, DateTimeKind.Utc),
            ElapsedSeconds = 111.1,
            BuildPerformance = new BuildPerformanceHistory
            {
                StartedAt = new DateTime(2026, 11, 25, 11, 11, 11, DateTimeKind.Utc),
                TotalMilliseconds = 111.1,
                TimingSchemaVersion = 2,
                BuildCommandMilliseconds = 9,
                DotNetPublishMilliseconds = 8,
                DotNetBuildMilliseconds = 1,
                NpmBuildMilliseconds = 0,
                IisStageTimings = new() { new("PREFLIGHT", "PASS", null, null, 2), new("PREFLIGHT", "PASS", null, null, 3) },
                IisStageMilliseconds = new() { ["PREFLIGHT"] = 5 },
                Stages = new() { new() { Detail = "password=SyntheticDiagnosticSecret" } }
            }
        };
        var artifact = new ArtifactReleaseEvidence("897.0.0.0", "11111111-2222-3333-4444-555555555555",
            new string('1', 64), new string('a', 40), "897.0.0", "HOSTED_MATCH");
        record.ArtifactEvidence = artifact;
        record.RuntimeVerificationDetail = "HTTP=PASS_200; API=NOT_VERIFIED; FRONTEND=NOT_VERIFIED";
        record.BackupVerificationDetail = "APPLICATION_BACKUP_RECEIPT=OFF; RESTORE_DRILL=NOT_PERFORMED";
        var json = DeploymentHistoryService.SerializeRedactedRecord(record);
        var read = DeploymentHistoryService.ReadHistoryRecord(json);
        if (read.StartedAtUtc != record.StartedAtUtc || read.AttemptId != record.AttemptId ||
            read.ElapsedSeconds != record.ElapsedSeconds || read.BuildPerformance!.TotalMilliseconds != 111.1 ||
            read.BuildPerformance.TimingSchemaVersion != 2 || read.BuildPerformance.DotNetPublishMilliseconds != 8 ||
            read.BuildPerformance.BuildCommandMilliseconds != 9 || read.BuildPerformance.CompileMilliseconds is not null ||
            read.BuildPerformance.IisStageTimings.Count != 2 || read.BuildPerformance.IisStageMilliseconds["PREFLIGHT"] != 5 ||
            read.ArtifactEvidence != artifact || read.ApplicationVersion != "897.0.0" ||
            read.RuntimeVerificationDetail is null || !read.RuntimeVerificationDetail.Contains("API=NOT_VERIFIED") ||
            read.BackupVerificationDetail is null || !read.BackupVerificationDetail.Contains("APPLICATION_BACKUP_RECEIPT=OFF") ||
            read.ApplicationVersionEvidence != "ARTIFACT_ASSEMBLY" ||
            json.Contains("SyntheticDiagnosticSecret", StringComparison.Ordinal))
            throw new InvalidOperationException("History structured redaction regression.");

        var path = Path.Combine(history.Root, record.ProjectId + ".jsonl");
        var original = json + Environment.NewLine + "{\"StartedAtUtc\":\"[REDACTED]\"}" + Environment.NewLine;
        File.WriteAllText(path, original);
        if (history.GetAttempts(record.ProjectId).Count != 1)
            throw new InvalidOperationException("Malformed row must not hide valid history.");

        var appData = new AppDataService();
        var log = new LogService(appData);
        try
        {
            log.Write("Active log SyntheticDiagnosticSecret");
            var service = new DiagnosticBundleService();
            var zip = Path.Combine(root, "diagnostics.zip");
            service.ExportSectionToFile(zip, DiagnosticExportSection.CurrentLog,
                new DeploymentProfile(), history, log.LogFile, null, null);
            using (var archive = ZipFile.OpenRead(zip))
            {
                var entry = archive.GetEntry("logs/current-session.log") ?? throw new InvalidOperationException("Open log not exported.");
                using var reader = new StreamReader(entry.Open());
                var text = reader.ReadToEnd();
                if (!text.Contains("Active log") || text.Contains("SyntheticDiagnosticSecret", StringComparison.Ordinal))
                    throw new InvalidOperationException("Open log export or redaction regression.");
            }
            var historyZip = Path.Combine(root, "history.zip");
            service.ExportSectionToFile(historyZip, DiagnosticExportSection.DeploymentHistory,
                new DeploymentProfile(), history, log.LogFile, null, null);
            using (var archive = ZipFile.OpenRead(historyZip))
            {
                var name = "history/" + record.ProjectId + ".jsonl";
                var entry = archive.GetEntry(name) ?? throw new InvalidOperationException("History not exported.");
                using var reader = new StreamReader(entry.Open());
                var exported = DeploymentHistoryService.ReadHistoryRecord(reader.ReadLine()!);
                if (exported.StartedAtUtc != record.StartedAtUtc || exported.ElapsedSeconds != record.ElapsedSeconds ||
                    reader.ReadLine() is not null || archive.GetEntry(name + ".rejected.txt") is null)
                    throw new InvalidOperationException("History export structure or rejected evidence regression.");
            }
            if (File.ReadAllText(path) != original) throw new InvalidOperationException("Export changed original history.");
        }
        finally { log.CloseSession(); }
        var compileProfile = new DeploymentProfile { ApplicationName = "Compile fixture", BuildMode = "Compile Only", HostingRoot = "" };
        var started = history.BeginAttempt(compileProfile, log.LogFile);
        history.CompleteAttempt(started, compileProfile, "Successful", TimeSpan.FromSeconds(3), "", null);
        var compiled = history.GetAttempts(started.ProjectId).Single();
        if (compiled.BuildMode != "Compile Only" || compiled.Result != "Successful" || compiled.DeploymentTargetPath != "")
            throw new InvalidOperationException("Compile Only history must record a non-hosted completed attempt.");
        ArtifactEvidenceTests.Run(root);
        Console.WriteLine("PASS: history JSON, damaged row isolation, active log export, redaction and Compile Only history.");
    }
}
