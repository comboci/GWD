namespace GenericWeb.DeploymentManager.Services;

// The only physical cleanup root is inetpub on the Windows system volume.
// Site-configured paths, arbitrary user input and other volumes are not used.
internal static class IisInetpubCleanup
{
    internal sealed record Inventory(string Root, int Files, int Directories, string Breakdown, string[] RemainingPaths)
    {
        internal int Pending => checked(Files + Directories);
        internal string Detail => Breakdown + (RemainingPaths.Length == 0 ? "" : " | Residual paths: " + string.Join("; ", RemainingPaths));
    }

    private static readonly string[] Areas = ["wwwroot", "custerr", "history", "logs", "temp", "adminscripts", "ftproot", "mailroot", "other"];

    private sealed record Entry(string Path, bool IsDirectory, bool RetainShell);

    // Retain the actual standard directory objects and their ACLs, not their contents.
    private static readonly HashSet<string> StandardShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "wwwroot", "logs", "temp", "history", "custerr", "adminscripts", "ftproot", "mailroot",
        @"logs\LogFiles", @"logs\FailedReqLogFiles", @"temp\appPools", @"temp\IIS Temporary Compressed Files"
    };

    private static readonly HashSet<string> DatabaseExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mdf", ".ndf", ".ldf", ".mdb", ".accdb", ".sdf", ".sqlite", ".sqlite3", ".db", ".db3",
        ".sqlite-wal", ".sqlite-shm", ".sqlite3-wal", ".sqlite3-shm", ".db-wal", ".db-shm", ".db-journal",
        ".sqlite-journal", ".sqlite3-journal", ".bak", ".trn", ".bkp"
    };

    internal static string Root()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (string.IsNullOrWhiteSpace(windows) || !Path.IsPathFullyQualified(windows))
            throw new IOException("Cannot establish the Windows system drive for inetpub cleanup.");
        var volume = Path.GetPathRoot(windows) ?? throw new IOException("Windows volume is unknown.");
        return DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(volume, "inetpub"));
    }

    private static string RequireDescendant(string root, string path)
    {
        var full = DeploymentPathSafety.Normalize(path);
        if (full.Equals(root, StringComparison.OrdinalIgnoreCase) || !DeploymentPathSafety.Contains(root, full))
            throw new IOException("Inetpub cleanup path escaped the authorized directory.");
        return full;
    }

    private static bool RetainDirectory(string root, string path) =>
        StandardShells.Contains(Path.GetRelativePath(root, path));

    private static void RequireUnprotected(string path, bool directory)
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith(".gwd.unresolved", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(".gwd-content.unresolved", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Existing GWD recovery evidence must be resolved separately before inetpub cleanup: " + path);
        if (!directory && DatabaseExtensions.Contains(Path.GetExtension(path)))
            throw new IOException("Possible database file inside inetpub. Move or protect it before cleanup: " + path);
    }

    private static List<Entry> Capture(string root)
    {
        // Re-evaluate the fixed-volume and no-reparse-point requirements.
        if (!Root().Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Inetpub root changed.");
        FileAttributes rootAttributes;
        try { rootAttributes = File.GetAttributes(root); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        if ((rootAttributes & FileAttributes.Directory) == 0 ||
            (rootAttributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Inetpub must be an ordinary local directory.");

        var entries = new List<Entry>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var parent = pending.Pop();
            DeploymentPathSafety.Normalize(parent);
            string[] children;
            // Live IIS may rotate a transient history/log/temp directory between
            // enumeration and attribute reads. Missing entries are not failures;
            // access errors, reparse points and protected files still block.
            try { children = Directory.GetFileSystemEntries(parent); }
            catch (DirectoryNotFoundException) { continue; }
            foreach (var item in children)
            {
                var path = RequireDescendant(root, item);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(path); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Inetpub contains a junction or symbolic link; no traversal is allowed: " + path);
                var directory = (attributes & FileAttributes.Directory) != 0;
                RequireUnprotected(path, directory);
                entries.Add(new(path, directory, directory && RetainDirectory(root, path)));
                if (directory) pending.Push(path);
            }
        }
        return entries;
    }

    private static string Area(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return Areas.FirstOrDefault(x => x.Equals(first, StringComparison.OrdinalIgnoreCase)) ?? "other";
    }

    internal static Inventory Inspect()
    {
        var root = Root();
        var entries = Capture(root).Where(e => !e.RetainShell).ToArray();
        var groups = entries.GroupBy(e => Area(root, e.Path)).ToDictionary(g => g.Key, g => g.ToArray());
        var breakdown = string.Join(" | ", Areas.Select(area =>
        {
            var items = groups.GetValueOrDefault(area) ?? [];
            return $"{area}: {items.Count(e => !e.IsDirectory)} files, {items.Count(e => e.IsDirectory)} folders";
        }));
        return new(root, entries.Count(e => !e.IsDirectory), entries.Count(e => e.IsDirectory),
            breakdown, entries.Select(e => Path.GetRelativePath(root, e.Path)).Take(20).ToArray());
    }

    internal static void Clear(string approvedRoot, IProgress<(int Percent, string Detail)> progress, Action? ensureStopped = null)
    {
        var root = Root();
        if (!root.Equals(approvedRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Inetpub root changed after confirmation.");
        // A single snapshot is insufficient if a temporary writer or directory
        // rotation adds children. Sweep again only while WAS/W3SVC remain stopped,
        // always using the fixed root and the same protection checks.
        var failures = new List<string>();
        var failureCount = 0;
        for (var pass = 1; pass <= 3; pass++)
        {
            ensureStopped?.Invoke();
            var entries = Capture(root);
            // Clean website payloads first; children before parents within every
            // area. A locked log must not prevent unrelated wwwroot cleanup.
            var plan = entries.Where(e => !e.RetainShell)
                .OrderBy(e => Area(root, e.Path) == "wwwroot" ? 0 : 1)
                .ThenByDescending(e => e.Path.Length).ToArray();
            failures.Clear();
            failureCount = 0;
            var completed = 0;
            var lastPercent = -1;
            foreach (var item in plan)
            {
                var path = RequireDescendant(root, item.Path);
                Exception? deletionFailure = null;
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    RequireDescendant(root, path);
                    ensureStopped?.Invoke();
                    FileAttributes currentAttributes;
                    try { currentAttributes = File.GetAttributes(path); }
                    catch (FileNotFoundException) { deletionFailure = null; break; }
                    catch (DirectoryNotFoundException) { deletionFailure = null; break; }
                    if ((currentAttributes & FileAttributes.ReparsePoint) != 0 ||
                        ((currentAttributes & FileAttributes.Directory) != 0) != item.IsDirectory)
                        throw new IOException("Inetpub entry changed during cleanup: " + path);
                    RequireUnprotected(path, item.IsDirectory);
                    try
                    {
                        if (item.IsDirectory) Directory.Delete(path, recursive: false);
                        else File.Delete(path);
                        deletionFailure = null;
                        break;
                    }
                    catch (IOException ex) when (((ex.HResult & 0xffff) is 32 or 33 or 145) && attempt < 3)
                    {
                        deletionFailure = ex;
                        Thread.Sleep(150 * (attempt + 1));
                    }
                    catch (IOException ex) { deletionFailure = ex; break; }
                    catch (UnauthorizedAccessException ex) { deletionFailure = ex; break; }
                }
                if (deletionFailure is not null)
                {
                    failureCount++;
                    if (failures.Count < 20) failures.Add(path + ": " + deletionFailure.Message);
                }
                completed++;
                var percent = 80 + 17 * completed / Math.Max(1, plan.Length);
                if (pass > 1) percent = 97;
                if (percent != lastPercent)
                {
                    progress.Report((percent, $"Clearing inetpub, pass {pass}: {completed} / {plan.Length} entries"));
                    lastPercent = percent;
                }
            }
            ensureStopped?.Invoke();
            var remaining = Inspect();
            if (!remaining.Root.Equals(root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Inetpub root changed during cleanup.");
            if (remaining.Pending == 0)
            {
                progress.Report((97, "All eligible inetpub contents removed. " + remaining.Breakdown));
                return;
            }
            progress.Report((97, $"Pass {pass}: {remaining.Pending} residual entries. " + remaining.Breakdown));
        }
        var final = Inspect();
        if (final.Pending != 0)
            throw new IOException($"Inetpub cleanup incomplete after three passes: {final.Files} files and {final.Directories} non-standard directories remain; {failureCount} deletion errors in final pass. " +
                final.Detail + " | " + string.Join(" | ", failures));
    }
}
