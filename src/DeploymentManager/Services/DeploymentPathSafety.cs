namespace GenericWeb.DeploymentManager.Services;

// Deployment paths are literal filesystem identities, never shell patterns.
public static class DeploymentPathSafety
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string deviceName, System.Text.StringBuilder targetPath, int maximumLength);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, System.Text.StringBuilder volumeName, int capacity);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetVolumePathNamesForVolumeName(string volumeName,
        [System.Runtime.InteropServices.Out] char[] paths, uint capacity, out uint required);

    private static string RequireFixedVolumeIdentity(string root)
    {
        if (!OperatingSystem.IsWindows() || root.Length != 3 || root[1] != ':' ||
            new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new IOException("Exclusive deployment requires a local fixed-volume path; UNC and mapped targets require a verified coordination mechanism.");

        // The DOS-device namespace is not readable from every standard token.
        // If readable, retain the original alias rejection. If access is denied,
        // require independent mount-manager proof, never trust the drive letter.
        var device = new System.Text.StringBuilder(4096);
        if (QueryDosDevice(root[..2], device, device.Capacity) != 0)
        {
            if (!device.ToString().StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Deployment drive alias cannot establish stable volume-root ownership: " + root);
        }
        else if (System.Runtime.InteropServices.Marshal.GetLastWin32Error() != 5)
            throw new IOException("The local drive identity could not be established: " + root);

        // Both GUI and CLI use the same canonical GUID identity. Requiring the
        // drive root to appear among the actual mount points rejects SUBST and
        // other path aliases even when QueryDosDevice is inaccessible.
        var name = new System.Text.StringBuilder(1024);
        if (!GetVolumeNameForVolumeMountPoint(root, name, name.Capacity))
            throw new IOException("The local volume GUID could not be established: " + root);
        var volume = name.ToString();
        const string prefix = @"\\?\Volume{";
        if (!volume.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !volume.EndsWith(@"}\", StringComparison.Ordinal) ||
            !Guid.TryParseExact(volume.Substring(prefix.Length, volume.Length - prefix.Length - 2), "D", out _))
            throw new IOException("Unexpected local volume identity: " + root);
        var paths = new char[4096];
        if (!GetVolumePathNamesForVolumeName(volume, paths, (uint)paths.Length, out var required))
        {
            if (System.Runtime.InteropServices.Marshal.GetLastWin32Error() != 234 || required <= paths.Length || required > 1024 * 1024)
                throw new IOException("The volume mount points could not be established: " + root);
            paths = new char[required];
            if (!GetVolumePathNamesForVolumeName(volume, paths, (uint)paths.Length, out _))
                throw new IOException("The volume mount points could not be established: " + root);
        }
        if (!new string(paths).Split('\0', StringSplitOptions.RemoveEmptyEntries).Contains(root, StringComparer.OrdinalIgnoreCase))
            throw new IOException("The drive is not an actual mount point for its volume: " + root);
        return volume;
    }

    public static string RequireExclusiveLocalTarget(string path)
    {
        var full = RequireApplicationDirectory(path);
        _ = RequireFixedVolumeIdentity(Path.GetPathRoot(Path.GetFullPath(full))!);
        return full;
    }

    // Compare canonical volume identities as well as relative paths. Distinct
    // drive letters mounted to one physical volume are not independent.
    internal static void RequireSeparateLocalVolumePaths(string first, string second)
    {
        static (string Device, string Relative) Identity(string path)
        {
            var full = Normalize(path);
            var root = Path.GetPathRoot(Path.GetFullPath(path))!;
            var volume = RequireFixedVolumeIdentity(root);
            var relative = full.Length <= 2 ? "" : full[2..].Trim('\\', '/');
            return (volume, relative);
        }
        var a = Identity(first);
        var b = Identity(second);
        static bool Within(string parent, string child) => parent.Length == 0 ||
            parent.Equals(child, StringComparison.OrdinalIgnoreCase) ||
            child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        if (a.Device.Equals(b.Device, StringComparison.OrdinalIgnoreCase) &&
            (Within(a.Relative, b.Relative) || Within(b.Relative, a.Relative)))
            throw new IOException("Publish paths overlap on the same physical volume.");
    }

    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\"))
            throw new IOException("An absolute, non-device deployment path is required: " + path);
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        foreach (var segment in full[root.Length..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
            if (segment.EndsWith('.') || segment.EndsWith(' ') || segment.Contains(':') || segment.Contains('~'))
                throw new IOException("Ambiguous deployment path segment: " + segment);
        var current = full;
        while (!string.IsNullOrEmpty(current))
        {
            // GetAttributes also detects links whose target no longer exists.
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Deployment path traverses a reparse point: " + current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            current = Path.GetDirectoryName(current);
        }
        return full.TrimEnd('\\', '/');
    }

    public static bool Contains(string parent, string child)
        => string.Equals(parent, child, StringComparison.OrdinalIgnoreCase)
           || child.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static void RequireSeparate(string first, string second)
    {
        var a = Normalize(first);
        var b = Normalize(second);
        if (Contains(a, b) || Contains(b, a))
            throw new IOException($"Deployment trees overlap: {a}; {b}");
    }

    public static string RequireApplicationDirectory(string path)
    {
        var full = Normalize(path);
        var root = Path.GetPathRoot(Path.GetFullPath(path))!.TrimEnd('\\', '/');
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Drive and share roots cannot be deployment targets.");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windows) && Contains(Normalize(windows), full))
            throw new IOException("Windows directories cannot be deployment targets.");
        // Protect actual system container identities and their ancestors, allowing app subfolders.
        foreach (var special in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.CommonApplicationData,
                     Environment.SpecialFolder.UserProfile })
        {
            var value = Environment.GetFolderPath(special);
            if (!string.IsNullOrWhiteSpace(value) && Contains(full, Normalize(value)))
                throw new IOException("Deployment target contains a protected system container: " + full);
        }
        return full;
    }

    public static void RequirePlainTree(string path) => RequirePlainTree(path, null);

    // Inspect regular entries during the same reparse-checked traversal.
    // A visitor must be read-only and may reject, but never authorize a skip.
    internal static void RequirePlainTree(string path, Action<string>? inspectFile)
    {
        var full = Normalize(path);
        if (!Directory.Exists(full)) return;
        void Visit(string directory)
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(item);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Deployment tree contains a reparse point: " + item);
                if ((attributes & FileAttributes.Directory) != 0) Visit(item);
                else inspectFile?.Invoke(item);
            }
        }
        Visit(full);
    }

    public static string RelativeFile(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.IndexOfAny(new[] { '*', '?', ':' }) >= 0)
            throw new IOException("Preserved production file must be a literal relative path: " + relative);
        var parent = Normalize(root);
        var full = Normalize(Path.Combine(parent, relative));
        if (!Contains(parent, full) || string.Equals(parent, full, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Preserved production file escapes its deployment root: " + relative);
        return full;
    }
}
