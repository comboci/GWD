using System.Security.Cryptography;
using GenericWeb.DeploymentManager.Services;

internal static class MinimalStagingSnapshotTests
{
    private static string Hash(Stream stream)
    {
        stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool Rejected(Action action)
    {
        try { action(); return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    internal static int Run()
    {
        int passed = 0;
        void Check(bool ok, string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            Console.WriteLine("PASS " + description); passed++;
        }

        var root = Path.Combine(Path.GetTempPath(), "gwd-perf09-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "nested"));
        var source = Path.Combine(root, "nested", "app.dll");
        var marker = Path.Combine(root, ".deployment-incomplete");
        File.WriteAllBytes(source, [1,2,3,4,5]);
        File.WriteAllText(marker, "metadata");
        try
        {
            var snapshot = MinimalStagingSnapshot.TryCapture(root,
                relative => relative.Equals(".deployment-incomplete", StringComparison.OrdinalIgnoreCase),
                Hash, CancellationToken.None);
            if (!OperatingSystem.IsWindows())
            {
                Check(snapshot is null, "PERF-09 non-Windows safely uses full re-hash fallback");
                return passed;
            }
            if (snapshot is null) throw new InvalidOperationException("PERF-09 Windows staging snapshot was not available.");
            using (snapshot)
            {
                Check(snapshot.Files.Count == 2 && snapshot.LockedFileCount == 1 && snapshot.DirectoryCount == 2,
                    "PERF-09 complete file inventory and root/nested directory leases");
                using var sourceRead = File.OpenRead(source);
                var expected = Hash(sourceRead);
                Check(snapshot.Hash(Path.Combine("nested", "app.dll")) == expected &&
                    snapshot.HashedFileCount == 1 && snapshot.HashedBytes == 5,
                    "PERF-09 exact source SHA-256 and logical bytes captured from the held file object");
                Check(Rejected(() => File.WriteAllBytes(source, [9,9,9,9,9])),
                    "PERF-09 source content cannot be modified while its read lease is held");
                Check(Rejected(() => File.Delete(source)),
                    "PERF-09 source file cannot be deleted while its read lease is held");
                var expectedFiles = new[] { Path.Combine("nested", "app.dll") };
                bool SkipMarker(string relative) => relative.Equals(".deployment-incomplete", StringComparison.OrdinalIgnoreCase);
                snapshot.RequireCurrentInventory(root, expectedFiles, SkipMarker, CancellationToken.None);
                var extra = Path.Combine(root, "new.txt");
                if (Rejected(() => File.WriteAllText(extra, "extra")))
                    Check(true, "PERF-13 native directory sharing rejected new entry");
                else
                    Check(Rejected(() => snapshot.RequireCurrentInventory(root, expectedFiles, SkipMarker, CancellationToken.None)),
                        "PERF-13 explicit inventory rejected newly added entry despite directory sharing");
                using var copy = snapshot.OpenReadForCopy(Path.Combine("nested", "app.dll"));
                Check(Hash(copy) == expected, "PERF-09 changed-file copy reuses the exact hashed source stream");
                Check(Rejected(() => snapshot.OpenReadForCopy(Path.Combine("nested", "app.dll")).Dispose()),
                    "PERF-09 a staged source stream cannot be consumed twice");
            }
            File.WriteAllBytes(source, [9,9,9,9,9]);
            File.WriteAllText(Path.Combine(root, "new.txt"), "extra");
            Check(true, "PERF-09 source handles and directory leases release at operation end");
            return passed;
        }
        finally { Directory.Delete(root, true); }
    }
}
