using System.Runtime.InteropServices;

namespace GenericWeb.DeploymentManager.Services;

/// <summary>Read-only conservative capacity estimate. It cannot reserve disk space
/// or guarantee against concurrent writers, quotas changing, or later disk failure.</summary>
public static class DeploymentCapacityGuard
{
    private const long ReserveBytes = 64L * 1024 * 1024;
    private const long EntryOverheadBytes = 64L * 1024;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);

    public static long EstimateCopyBytes(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // This estimate already validates every enumerated entry. Do not
        // first walk the entire tree again solely to check reparse points.
        // Normalize the root (including its ancestors) at this boundary;
        // retain the absolute root spelling when it ends in a separator.
        _ = DeploymentPathSafety.Normalize(path);
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full)) return 0;
        long total = EntryOverheadBytes;
        var directories = new Stack<string>();
        directories.Push(full);
        while (directories.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = directories.Pop();
            // A directory might have changed since it was queued. Recheck
            // before enumerating it. The estimate cannot authorize a copy.
            var directoryAttributes = File.GetAttributes(directory);
            if ((directoryAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Expected a plain directory for capacity check: " + directory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                ct.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Reparse point blocks capacity check: " + entry);
                total = checked(total + EntryOverheadBytes);
                if ((attributes & FileAttributes.Directory) != 0) directories.Push(entry);
                else total = checked(total + new FileInfo(entry).Length);
            }
        }
        ct.ThrowIfCancellationRequested();
        return total;
    }

    internal static long EstimateFileCopyBytes(string path)
    {
        path = DeploymentPathSafety.Normalize(path);
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Expected a regular file for capacity check: " + path);
        return checked(EntryOverheadBytes + new FileInfo(path).Length);
    }

    public static void RequireAvailable(long copyBytes, ulong available, string label)
    {
        if (copyBytes < 0) throw new ArgumentOutOfRangeException(nameof(copyBytes));
        var required = checked(copyBytes + ReserveBytes);
        if (available < (ulong)required)
            throw new IOException($"Insufficient disk space for {label}: estimated required {required:N0} bytes including safety margin, available {available:N0} bytes. Free space manually; no backup or hosted files will be deleted automatically.");
    }

    public static void Check(string target, long targetBytes, string? backup, long backupBytes)
    {
        var targetRoot = Path.GetPathRoot(DeploymentPathSafety.Normalize(target)) ?? throw new IOException("Cannot identify target volume.");
        var backupRoot = backup is null ? null : Path.GetPathRoot(DeploymentPathSafety.Normalize(backup));
        if (backup is not null && backupRoot is null) throw new IOException("Cannot identify backup volume.");
        if (backupRoot is not null && string.Equals(targetRoot, backupRoot, StringComparison.OrdinalIgnoreCase))
            RequireAvailable(checked(targetBytes + backupBytes), Available(target), "deployment and backup on " + targetRoot);
        else
        {
            RequireAvailable(targetBytes, Available(target), "deployment target " + targetRoot);
            if (backupRoot is not null && backupBytes > 0)
                RequireAvailable(backupBytes, Available(backup!), "backup destination " + backupRoot);
        }
    }

    private static ulong Available(string path)
    {
        var directory = DeploymentPathSafety.Normalize(path);
        while (!Directory.Exists(directory))
            directory = Path.GetDirectoryName(directory) ?? throw new IOException("Cannot find existing directory for disk-space check.");
        if (!GetDiskFreeSpaceEx(directory, out var available, out _, out _))
            throw new IOException("Cannot verify available disk space for " + directory,
                new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        return available;
    }
}
