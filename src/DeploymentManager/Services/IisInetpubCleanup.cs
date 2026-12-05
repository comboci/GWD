namespace GenericWeb.DeploymentManager.Services;

// The only physical cleanup root is inetpub on the Windows system volume.
// Site-configured paths, arbitrary user input and other volumes are not used.
internal static class IisInetpubCleanup
{
    internal sealed record Inventory(string Root, int Files, int Directories)
    {
        internal int Pending => checked(Files + Directories);
    }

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
        ".sqlite-journal", ".sqlite3-journal"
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
            foreach (var item in Directory.EnumerateFileSystemEntries(parent))
            {
                var path = RequireDescendant(root, item);
                var attributes = File.GetAttributes(path);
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

    internal static Inventory Inspect()
    {
        var root = Root();
        var entries = Capture(root);
        return new(root, entries.Count(e => !e.IsDirectory), entries.Count(e => e.IsDirectory && !e.RetainShell));
    }

    internal static void Clear(string approvedRoot, IProgress<(int Percent, string Detail)> progress, Action? ensureStopped = null)
    {
        var root = Root();
        if (!root.Equals(approvedRoot, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Inetpub root changed after confirmation.");
        var entries = Capture(root);
        // Children before parents. Never use recursive Directory.Delete, and never
        // change file attributes that could affect another hard link to a file.
        var plan = entries.Where(e => !e.RetainShell)
            .OrderByDescending(e => e.Path.Length).ToArray();
        var completed = 0;
        var lastPercent = -1;
        var failures = new List<string>();
        var failureCount = 0;
        foreach (var item in plan)
        {
            var path = RequireDescendant(root, item.Path);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { completed++; continue; }
            catch (DirectoryNotFoundException) { completed++; continue; }
            var directory = (attributes & FileAttributes.Directory) != 0;
            if ((attributes & FileAttributes.ReparsePoint) != 0 || directory != item.IsDirectory)
                throw new IOException("Inetpub entry changed during cleanup: " + path);
            RequireUnprotected(path, directory);
            // Revalidate the parent chain immediately before the individual delete.
            RequireDescendant(root, path);
            ensureStopped?.Invoke();
            Exception? deletionFailure = null;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                // Recheck path and type on every attempt; only retry sharing/lock violations.
                RequireDescendant(root, path);
                ensureStopped?.Invoke();
                FileAttributes currentAttributes;
                try { currentAttributes = File.GetAttributes(path); }
                catch (FileNotFoundException) { deletionFailure = null; break; }
                catch (DirectoryNotFoundException) { deletionFailure = null; break; }
                if ((currentAttributes & FileAttributes.ReparsePoint) != 0 ||
                    ((currentAttributes & FileAttributes.Directory) != 0) != directory)
                    throw new IOException("Inetpub entry changed during cleanup: " + path);
                RequireUnprotected(path, directory);
                try
                {
                    if (directory) Directory.Delete(path, recursive: false);
                    else File.Delete(path);
                    deletionFailure = null;
                    break;
                }
                catch (IOException ex) when (!directory && (ex.HResult & 0xffff) is 32 or 33 && attempt < 3)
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
                // Continue with unrelated approved paths; never report partial deletion as success.
            }
            completed++;
            var percent = 80 + 17 * completed / Math.Max(1, plan.Length);
            if (percent != lastPercent)
            {
                progress.Report((percent, $"Clearing inetpub: {completed} / {plan.Length} entries"));
                lastPercent = percent;
            }
        }
        var remaining = Inspect();
        if (!remaining.Root.Equals(root, StringComparison.OrdinalIgnoreCase) || remaining.Pending != 0 || failureCount != 0)
            throw new IOException($"Inetpub cleanup incomplete: {remaining.Files} files and {remaining.Directories} non-standard directories remain; {failureCount} deletion errors. " +
                string.Join(" | ", failures));
    }
}
