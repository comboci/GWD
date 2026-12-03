using System.IO.Compression;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

internal static class SourceArchive
{
    internal static string Import(DeploymentProfile profile, string archivePath, string destination)
    {
        archivePath = DeploymentPathSafety.Normalize(archivePath);
        destination = DeploymentPathSafety.RequireApplicationDirectory(destination);
        var parent = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(parent) || Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("Choose a new source folder under an existing directory.");
        var storage = profile.SnapshotForHealth();
        storage.SourceFolder = destination;
        ProjectStorage.Validate(storage);
        foreach (var other in new[] { profile.SourceFolder, profile.ReadyPublishFolder, profile.DataProtectionKeyRingPath,
            profile.DatabaseFilePath, profile.DatabaseCreationDirectory })
            if (!string.IsNullOrWhiteSpace(other)) DeploymentPathSafety.RequireSeparate(other, destination);

        using var archive = ZipFile.OpenRead(archivePath);
        if (archive.Entries.Count is 0 or > 250000)
            throw new InvalidDataException("The ZIP is empty or exceeds the source discovery entry limit.");
        var bytes = archive.Entries.Sum(entry => checked(entry.Length + 4096L));
        DeploymentCapacityGuard.Check(destination, bytes, null, 0);
        var temp = DeploymentPathSafety.Normalize(Path.Combine(parent, ".gwd-import-" + Guid.NewGuid().ToString("N")));
        if (Directory.Exists(temp) || File.Exists(temp)) throw new IOException("Import folder already exists.");
        Directory.CreateDirectory(temp);
        try
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var buffer = new byte[81920];
            var files = 0;
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                bool directory = name.EndsWith('/');
                var parts = (directory ? name[..^1] : name).Split('/');
                if (parts.Any(InvalidSegment)) throw new InvalidDataException("Unsafe source ZIP path: " + name);
                // A source archive supplies working files only. Repository configuration is local to a checkout.
                if (parts.Contains(".git", StringComparer.OrdinalIgnoreCase)) continue;
                int kind = (entry.ExternalAttributes >> 16) & 0xF000;
                if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                    kind != 0 && kind != (directory ? 0x4000 : 0x8000))
                    throw new InvalidDataException("Expected a regular ZIP file or directory: " + name);
                var path = DeploymentPathSafety.RelativeFile(temp, Path.Combine(parts));
                if (!names.Add(path)) throw new InvalidDataException("Duplicate source ZIP path: " + name);
                if (directory)
                {
                    if (entry.Length != 0) throw new InvalidDataException("Unexpected ZIP directory content.");
                    Directory.CreateDirectory(path);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var input = entry.Open();
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                long remaining = entry.Length;
                while (remaining > 0)
                {
                    var count = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (count == 0) throw new InvalidDataException("Truncated source ZIP entry: " + name);
                    output.Write(buffer, 0, count);
                    remaining -= count;
                }
                if (input.ReadByte() != -1) throw new InvalidDataException("Oversized source ZIP entry: " + name);
                files++;
            }
            if (files == 0) throw new InvalidDataException("The ZIP contains no source files.");
            var top = Directory.GetFileSystemEntries(temp);
            var root = top.Length == 1 && Directory.Exists(top[0])
                ? Path.Combine(destination, Path.GetFileName(top[0])) : destination;
            Directory.Move(temp, destination);
            return root;
        }
        catch
        {
            if (Directory.Exists(temp))
            {
                DeploymentPathSafety.RequirePlainTree(temp);
                Directory.Delete(temp, recursive: true);
            }
            throw;
        }
    }

    private static bool InvalidSegment(string part)
    {
        if (string.IsNullOrEmpty(part) || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return true;
        var stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            "0123456789¹²³".Contains(stem[3]);
    }
}
