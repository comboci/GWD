using GenericWeb.DeploymentManager.Services;

internal static class CapacitySingleWalkTests
{
    internal static int Run()
    {
        int passed = 0;
        void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            Console.WriteLine("PASS " + description); passed++;
        }
        void Reject(Action action, string description)
        {
            try { action(); }
            catch (IOException) { Check(true, description); return; }
            throw new InvalidOperationException(description);
        }
        const long overhead = 64 * 1024;
        var root = Path.Combine(Path.GetTempPath(), "gwd-perf08-capacity-" + Guid.NewGuid().ToString("N"));
        var outside = root + "-outside";
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string? link = null;
        try
        {
            Check(DeploymentCapacityGuard.EstimateCopyBytes(root, CancellationToken.None) == overhead, "PERF-08 empty directory overhead");
            Check(DeploymentCapacityGuard.EstimateCopyBytes(Path.Combine(root, "missing"), CancellationToken.None) == 0, "PERF-08 missing tree is zero");
            Directory.CreateDirectory(Path.Combine(root, "nested", "empty"));
            File.WriteAllBytes(Path.Combine(root, "a.bin"), new byte[13]);
            File.WriteAllBytes(Path.Combine(root, "nested", "b.bin"), new byte[29]);
            Check(DeploymentCapacityGuard.EstimateCopyBytes(root, CancellationToken.None) == 5 * overhead + 42, "PERF-08 exact directory and file accounting");
            Check(DeploymentCapacityGuard.EstimateFileCopyBytes(Path.Combine(root, "a.bin")) == overhead + 13, "PERF-08 single-file estimate unchanged");
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            try
            {
                DeploymentCapacityGuard.EstimateCopyBytes(root, cancel.Token);
                throw new InvalidOperationException("PERF-08 cancelled estimate returned");
            }
            catch (OperationCanceledException) { Check(true, "PERF-08 cancellation retained"); }
            Reject(() => DeploymentCapacityGuard.EstimateCopyBytes("relative", CancellationToken.None), "PERF-08 relative root rejected");
            Reject(() => DeploymentCapacityGuard.RequireAvailable(1, 64UL * 1024 * 1024, "fixture"), "PERF-08 reserve still mandatory");
            DeploymentCapacityGuard.RequireAvailable(1, 64UL * 1024 * 1024 + 1, "fixture");
            Check(true, "PERF-08 exact reserve boundary");
            var candidate = Path.Combine(root, "nested", "link");
            try { Directory.CreateSymbolicLink(candidate, outside); link = candidate; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            { Console.WriteLine("SKIP PERF-08 reparse fixture unavailable: " + ex.GetType().Name); }
            if (link is not null)
            {
                Reject(() => DeploymentCapacityGuard.EstimateCopyBytes(root, CancellationToken.None), "PERF-08 nested reparse point blocked");
                Reject(() => DeploymentCapacityGuard.EstimateCopyBytes(link, CancellationToken.None), "PERF-08 linked root blocked");
            }
        }
        finally
        {
            if (link is not null) Directory.Delete(link);
            Directory.Delete(root, true);
            Directory.Delete(outside, true);
        }
        return passed;
    }
}
