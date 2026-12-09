using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GenericWeb.DeploymentManager.Services;

internal sealed class MinimalStagingSnapshot : IDisposable
{
    internal sealed record FileEntry(string Path, string RelativePath);
    private sealed class HeldFile(FileStream stream, string? hash)
    {
        internal FileStream Stream { get; } = stream;
        internal string? Hash { get; } = hash;
        internal bool CopyOpened { get; set; }
    }

    private readonly Dictionary<string,HeldFile> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileEntry> _entries = [];
    private readonly List<SafeFileHandle> _directories = [];
    private bool _disposed;
    private int _hashedFileCount;
    private long _hashedBytes;

    private MinimalStagingSnapshot() { }
    internal IReadOnlyList<FileEntry> Files => _entries;
    internal int DirectoryCount => _directories.Count;
    internal int LockedFileCount => _files.Count;
    internal int HashedFileCount => _hashedFileCount;
    internal long HashedBytes => _hashedBytes;

    internal string Hash(string relative)
    {
        ThrowIfDisposed();
        if (!_files.TryGetValue(relative, out var file) || file.Hash is null)
            throw new IOException("Staging snapshot has no content digest for: " + relative);
        return file.Hash;
    }

    internal Stream OpenReadForCopy(string relative)
    {
        ThrowIfDisposed();
        if (!_files.TryGetValue(relative, out var file) || file.Hash is null || file.CopyOpened)
            throw new IOException("Staging snapshot stream is unavailable or already consumed: " + relative);
        file.CopyOpened = true;
        file.Stream.Position = 0;
        return file.Stream;
    }

    internal static MinimalStagingSnapshot? TryCapture(
        string root, Func<string,bool> skipHash, Func<FileStream,string> hash, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var snapshot = new MinimalStagingSnapshot();
        try
        {
            root = DeploymentPathSafety.Normalize(root);
            var files = new List<FileEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Visit(string directory, string relativeDirectory)
            {
                ct.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(directory);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Staging snapshot encountered a non-plain directory: " + directory);
                var directoryHandle = MinimalFileHandleApi.TryOpenDirectory(directory);
                if (directoryHandle is null) throw new SnapshotUnavailableException();
                snapshot._directories.Add(directoryHandle);
                if (!MinimalFileHandleApi.IsPlainDirectory(directoryHandle))
                    throw new IOException("Staging snapshot directory identity is unsafe: " + directory);

                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    ct.ThrowIfCancellationRequested();
                    var entryAttributes = File.GetAttributes(entry);
                    if ((entryAttributes & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Staging snapshot refuses a reparse point: " + entry);
                    var name = Path.GetFileName(entry);
                    var relative = relativeDirectory.Length == 0 ? name : Path.Combine(relativeDirectory, name);
                    if (!seen.Add(relative))
                        throw new IOException("Staging snapshot contains case-aliased paths: " + relative);
                    if ((entryAttributes & FileAttributes.Directory) != 0)
                    {
                        Visit(entry, relative);
                        continue;
                    }
                    files.Add(new(entry, relative));
                }
            }

            // Lock the complete directory tree before opening or hashing files.
            try { Visit(root, ""); }
            catch (SnapshotUnavailableException)
            {
                snapshot.Dispose();
                return null;
            }

            // Open every non-metadata file before reading any content. If a
            // handle cannot be obtained, the caller can safely fall back with
            // no partial hash work and no stale expected digest.
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                snapshot._entries.Add(file);
                if (skipHash(file.RelativePath)) continue;
                var attributes = File.GetAttributes(file.Path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Staging snapshot refuses a non-regular file: " + file.RelativePath);
                var stream = MinimalFileHandleApi.TryOpenRegularRead(file.Path);
                if (stream is null) throw new SnapshotUnavailableException();
                snapshot._files.Add(file.RelativePath, new(stream, null));
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (skipHash(file.RelativePath)) continue;
                var held = snapshot._files[file.RelativePath];
                var bytes = held.Stream.Length;
                var digest = hash(held.Stream);
                snapshot._files[file.RelativePath] = new(held.Stream, digest);
                snapshot._hashedFileCount++;
                snapshot._hashedBytes = checked(snapshot._hashedBytes + bytes);
            }
            return snapshot;
        }
        catch (SnapshotUnavailableException)
        {
            snapshot.Dispose();
            return null;
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(MinimalStagingSnapshot));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var file in _files.Values)
        {
            try { file.Stream.Dispose(); } catch { }
        }
        _files.Clear();
        for (var i = _directories.Count - 1; i >= 0; i--)
        {
            try { _directories[i].Dispose(); } catch { }
        }
        _directories.Clear();
    }

    private sealed class SnapshotUnavailableException : Exception { }

    private static class MinimalFileHandleApi
    {
        private const uint FileListDirectory = 0x0001;
        private const uint FileReadAttributes = 0x0080;
        private const uint GenericRead = 0x80000000;
        private const uint ShareRead = 0x00000001;
        private const uint OpenExisting = 3;
        private const uint BackupSemantics = 0x02000000;
        private const uint OpenReparsePoint = 0x00200000;
        private const uint SequentialScan = 0x08000000;

        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true, EntryPoint="CreateFileW")]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError=true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation info);

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            internal FileAttributes Attributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            internal System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            internal System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            internal uint VolumeSerialNumber;
            internal uint FileSizeHigh;
            internal uint FileSizeLow;
            internal uint NumberOfLinks;
            internal uint FileIndexHigh;
            internal uint FileIndexLow;
        }

        internal static SafeFileHandle? TryOpenDirectory(string path)
        {
            var handle = CreateFile(path, FileListDirectory | FileReadAttributes, ShareRead,
                IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); return null; }
            return handle;
        }

        internal static FileStream? TryOpenRegularRead(string path)
        {
            var handle = CreateFile(path, GenericRead, ShareRead, IntPtr.Zero,
                OpenExisting, OpenReparsePoint | SequentialScan, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); return null; }
            try
            {
                if (!GetFileInformationByHandle(handle, out var info) ||
                    (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new IOException("Staging file handle is not a plain regular file: " + path);
                return new FileStream(handle, FileAccess.Read, 128 * 1024, isAsync:false);
            }
            catch { handle.Dispose(); throw; }
        }

        internal static bool IsPlainDirectory(SafeFileHandle handle)
        {
            return GetFileInformationByHandle(handle, out var info) &&
                (info.Attributes & FileAttributes.Directory) != 0 &&
                (info.Attributes & FileAttributes.ReparsePoint) == 0;
        }
    }
}
