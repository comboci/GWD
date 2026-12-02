using System.Reflection;
using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

internal static class DeploymentStartupTests
{
    internal static void Run(string root)
    {
        var data = new AppDataService();
        var quality = new CodeQualitySession();
        var store = CodeQualitySession.Store(data);
        var profile = new DeploymentProfile { SourceFolder = Path.Combine(root, "unavailable-source"), BuildMode = "Fast IIS Update" };
        void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            Console.WriteLine("PASS: " + description);
        }

        // Even a source that is not available cannot hold up the optional
        // collector or trigger a diagnostic-store write before preflight.
        quality.Start(data, profile, "startup-fixture", "attempt-one");
        Check(!Directory.Exists(store.Root), "collector startup performs no diagnostic store I/O");
        var bind = typeof(CodeQualitySession).GetMethod("BindVerifiedSourceFingerprint", BindingFlags.Instance | BindingFlags.NonPublic)!;
        bind.Invoke(quality, new object[] { new Dictionary<string, string> { ["a.cs"] = new string('A', 64) } });
        Check(!Directory.Exists(store.Root), "verified inventory binding performs no diagnostic store I/O");
        quality.Finish("Successful");
        var record = store.Read().Single();
        Check(record.SourceFingerprint.StartsWith("SHA256-InventoryV1:", StringComparison.Ordinal) &&
            record.DeploymentResult == "Successful", "existing inventory evidence persisted with diagnostics");

        var second = new CodeQualitySession();
        second.Start(data, profile, "startup-fixture", "attempt-two");
        second.Finish("Cancelled");
        Check(store.Read().Single(x => x.AttemptId == "attempt-two").SourceFingerprint == "Unavailable",
            "cancelled before workspace verification does not fabricate a source fingerprint");

        var incoming = Path.Combine(root, "incoming-startup");
        var workspace = Path.Combine(root, "workspace-startup");
        Directory.CreateDirectory(incoming);
        File.WriteAllText(Path.Combine(incoming, "fixture.cs"), "fixture");
        var log = new List<string>();
        var progress = new List<(string Stage, int Completed, int? Total)>();
        var result = WorkspaceSynchronizer.Sync(incoming, workspace, log.Add, reportProgress:
            (stage, done, total) => progress.Add((stage, done, total)));
        Check(result.Verified == 1 && log.Any(x => x.Contains("Incoming source scan started")) &&
            log.Any(x => x.Contains("Verify synchronized workspace completed")), "workspace phases are reported without changing verification");
        Check(progress.Any(x => x.Stage == "Incoming source scan" && x.Total is null),
            "unknown scan length has no invented percentage");
        Check(progress.Any(x => x.Stage == "Workspace sync" && x.Completed == 1 && x.Total == 1) &&
            progress.Any(x => x.Stage == "Workspace SHA256 comparison" && x.Completed == 1 && x.Total == 1),
            "known workspace progress counts completed items");
        var stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        Check(new DeploymentWorkProgress("unknown", stamp).Percent is null &&
            new DeploymentWorkProgress("known", stamp, 3, 4).Percent == 75 &&
            new DeploymentWorkProgress("done", stamp, 4, 4).Percent == 100,
            "stage percentage only when total is known");
        Check(new DeploymentProfile().DependencyResolutionMode == "Hybrid" &&
            !new DeploymentProfile().OfflineBuild &&
            new DeploymentManagerSettings().DependencyResolutionMode == "Hybrid",
            "ordinary dependency defaults are Hybrid");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try
        {
            WorkspaceSynchronizer.Sync(incoming, workspace, _ => { }, stop.Token);
            throw new InvalidOperationException("Cancelled scan continued.");
        }
        catch (OperationCanceledException) { Check(true, "workspace cancellation honored"); }
    }
}
