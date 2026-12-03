using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SmokeTests;

/// <summary>Synthetic isolated I/O benchmark; never deploys, builds, or contacts a server.</summary>
internal static class WorkspaceBenchmarkTests
{
    internal static void Run(string root)
    {
        const int included = 1960, bytesPerFile = 4096;
        var excluded = new (string Name, int Count)[] { (".closeout", 2849), (".recovery", 1395), ("TestResults", 1355) };
        var source = Path.Combine(root, "benchmark-incoming");
        var workspace = Path.Combine(root, "benchmark-workspace");
        var data = Enumerable.Range(0, bytesPerFile).Select(i => (byte)(i % 251)).ToArray();
        for (var i = 0; i < included; i++)
        {
            var folder = Path.Combine(source, "src", $"group-{i / 100:D3}");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"input-{i:D4}.bin"), data);
        }
        foreach (var (name, count) in excluded)
        {
            var folder = Path.Combine(source, name, "old-output");
            Directory.CreateDirectory(folder);
            for (var i = 0; i < count; i++) File.WriteAllText(Path.Combine(folder, $"archived-{i:D4}.txt"), "synthetic");
        }
        var capture = typeof(WorkspaceSynchronizer).GetMethod("CaptureSourceInventory", BindingFlags.Static | BindingFlags.NonPublic)!;
        var sync = typeof(WorkspaceSynchronizer).GetMethod("SyncWithSourceInventory", BindingFlags.Static | BindingFlags.NonPublic)!;
        var results = new List<object>();
        const long onePassBytes = (long)included * bytesPerFile;

        void RunCase(string name, bool prefetch, int expectedAdded, int expectedUpdated)
        {
            var logs = new List<string>();
            var captureTimer = Stopwatch.StartNew();
            var inventory = prefetch ? capture.Invoke(null, new object[] { source, CancellationToken.None }) : null;
            captureTimer.Stop();
            var elapsed = Stopwatch.StartNew();
            var result = prefetch
                ? (WorkspaceSynchronizer.Result)sync.Invoke(null, new object?[] { source, workspace,
                    (Action<string>)logs.Add, CancellationToken.None, null, inventory })!
                : WorkspaceSynchronizer.Sync(source, workspace, logs.Add);
            elapsed.Stop();
            var passes = logs.Select(line => Regex.Match(line, @"^\[WORKSPACE\] (?<phase>.+) completed: .*? files\. hashBytes=(?<bytes>\d+); elapsedMs=(?<ms>\d+)(?:; utc=.+)?$"))
                .Where(match => match.Success)
                .Select(match => new { phase = match.Groups["phase"].Value,
                    bytes = long.Parse(match.Groups["bytes"].Value, CultureInfo.InvariantCulture),
                    elapsedMs = long.Parse(match.Groups["ms"].Value, CultureInfo.InvariantCulture) }).ToArray();
            if (result.Verified != included || result.Mismatch != 0 || result.Added != expectedAdded ||
                result.Updated != expectedUpdated || result.Removed != 0 ||
                result.Unchanged != included - expectedAdded - expectedUpdated ||
                excluded.Any(item => Directory.Exists(Path.Combine(workspace, item.Name))))
                throw new InvalidOperationException("Synthetic benchmark verification/count/exclusion failure: " + name);
            // Cold first sync has no existing bytes; repeat reads all four
            // byte inventories; warm prefetch shifts one pass before Deploy.
            var expectedBytes = (expectedAdded == included || prefetch ? 3L : 4L) * onePassBytes;
            if (passes.Length != 4 || passes.Sum(pass => pass.bytes) != expectedBytes ||
                !passes.Any(pass => pass.phase == "Verify incoming source" && pass.bytes == onePassBytes) ||
                !passes.Any(pass => pass.phase == "Verify synchronized workspace" && pass.bytes == onePassBytes) ||
                (prefetch && (!logs.Any(line => line.Contains("Prefetch adopted:")) ||
                    !passes.Any(pass => pass.phase == "Validate prefetched source metadata" && pass.bytes == 0))))
                throw new InvalidOperationException("Synthetic benchmark SHA256 pass accounting failure: " + name);
            results.Add(new { name, prefetchMs = prefetch ? captureTimer.ElapsedMilliseconds : 0L,
                syncMs = elapsed.ElapsedMilliseconds, serialTotalMs = elapsed.ElapsedMilliseconds + (prefetch ? captureTimer.ElapsedMilliseconds : 0L),
                timedHashBytes = passes.Sum(pass => pass.bytes), prefetchedHashBytes = prefetch ? onePassBytes : 0L,
                result.Added, result.Updated, result.Removed, result.Unchanged, result.Verified, result.Mismatch, passes });
        }

        RunCase("cold_workspace", false, included, 0);
        RunCase("unchanged_repeat", false, 0, 0);
        RunCase("completed_prefetch_repeat", true, 0, 0);
        var changed = Path.Combine(source, "src", "group-000", "input-0000.bin");
        var oldStamp = File.GetLastWriteTimeUtc(changed);
        data[0] ^= 0x7f;
        File.WriteAllBytes(changed, data);
        File.SetLastWriteTimeUtc(changed, oldStamp);
        RunCase("same_length_timestamp_changed_input", false, 0, 1);
        var report = new { schema = 1, kind = "synthetic_workspace_only", includedFiles = included,
            excludedFiles = excluded.Sum(item => item.Count), bytesPerFile, cases = results,
            limitations = "Not NSPOffice source, production disks, npm, compiler, IIS or deployment latency; do not compare synthetic milliseconds directly to V298." };
        Console.WriteLine("GWD_WORKSPACE_BENCHMARK_JSON " + JsonSerializer.Serialize(report));
        Console.WriteLine("PASS: synthetic workspace benchmark coverage and byte accounting; real deployment benchmark NOT_RUN.");
    }
}
