using GenericWeb.DeploymentManager.Services;

internal static class MinimalPlanningPathsTests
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
        var root = Path.Combine(Path.GetTempPath(), "gwd-perf07-" + Guid.NewGuid().ToString("N"));
        var outside = root + "-outside";
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        string? link = null;
        try
        {
            var names = new[] { "Data", "Data", "data", " ", Path.Combine("wwwroot", "Uploads"), "Custom" };
            var policy = new MinimalPlanningPaths(root, names);
            Check(policy.DirectoryCount == 4, "PERF-07 identical protection roots deduplicated; case aliases checked");
            Check(policy.Resolve(Path.Combine("DATA", "record.bin")).ProtectedDirectory, "PERF-07 protected case-insensitive child");
            Check(policy.Resolve("Custom").ProtectedDirectory, "PERF-07 protected directory identity");
            Check(policy.Resolve(Path.Combine("wwwroot", "Uploads", "image.bin")).ProtectedDirectory, "PERF-07 nested protected directory");
            Check(!policy.Resolve(Path.Combine("DatabaseUi", "app.js")).ProtectedDirectory, "PERF-07 unrelated prefix is not protected");
            Check(!policy.Resolve(Path.Combine("wwwroot", "index.html")).ProtectedDirectory, "PERF-07 normal static content allowed");
            Check(policy.Resolve("app.dll").Path == DeploymentPathSafety.RelativeFile(root, "app.dll"), "PERF-07 exact fresh destination resolution");
            Reject(() => policy.Resolve(Path.Combine("..", "escape.dll")), "PERF-07 relative escape blocked");
            Reject(() => policy.Resolve(Path.Combine(outside, "file.dll")), "PERF-07 absolute input blocked");
            Reject(() => new MinimalPlanningPaths(root, new[] { Path.Combine("..", "other") }), "PERF-07 invalid protection root blocked");
            var fresh = new MinimalPlanningPaths(root, names.Append("NewData"));
            Check(fresh.Resolve(Path.Combine("NewData", "file.bin")).ProtectedDirectory, "PERF-07 new phase refreshes protection policy");
            // If platform permissions allow a link fixture, insert it AFTER
            // creating the planning policy: every Resolve must still reject it.
            var candidateLink = Path.Combine(root, "late-link");
            try { Directory.CreateSymbolicLink(candidateLink, outside); link = candidateLink; }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            { Console.WriteLine("SKIP PERF-07 link fixture unavailable: " + ex.GetType().Name); }
            if (link is not null)
            {
                Reject(() => policy.Resolve(Path.Combine("late-link", "app.dll")), "PERF-07 late reparse point rejected without a cached destination");
                Reject(() => new MinimalPlanningPaths(root, new[] { "late-link" }), "PERF-07 fresh phase rejects linked protection root");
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
