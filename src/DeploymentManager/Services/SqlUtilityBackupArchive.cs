using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GenericWeb.DeploymentManager.Services;

// Standalone, bounded ZIP envelope. Adapted from the general verified-manifest
// pattern in NSPOffice's backup workflow, without Office-specific data or code.
internal static class SqlUtilityBackupArchive
{
    internal const long MaxMediaBytes = 128L * 1024 * 1024 * 1024;
    internal const int MaxManifestBytes = 16 * 1024;
    internal sealed record Manifest(int Schema, string Database, string Server, Guid BackupSetId,
        long Length, string Sha256, DateTimeOffset CreatedUtc);
    private static readonly JsonSerializerOptions JsonOptions = new()
    { WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal static void RequireManifest(Manifest value)
    {
        if (value.Schema != 1 || string.IsNullOrWhiteSpace(value.Database) || value.Database.Length > 128 ||
            string.IsNullOrWhiteSpace(value.Server) || value.Server.Length > 128 ||
            value.BackupSetId == Guid.Empty || value.Length is <= 0 or > MaxMediaBytes ||
            value.Sha256 is null || value.Sha256.Length != 64 || !value.Sha256.All(Uri.IsHexDigit) ||
            value.CreatedUtc == default)
            throw new InvalidDataException("Backup archive manifest is invalid or unsupported.");
    }

    private static async Task<string> CopyAndHashAsync(Stream input, Stream? output, long expected, CancellationToken ct)
    {
        if (expected is <= 0 or > MaxMediaBytes) throw new InvalidDataException("Backup media size exceeds the archive limit.");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long readTotal = 0;
        while (true)
        {
            var n = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected - readTotal + 1)), ct);
            if (n == 0) break;
            readTotal += n;
            if (readTotal > expected) throw new InvalidDataException("Archive entry expanded beyond the declared media length.");
            sha.AppendData(buffer, 0, n);
            if (output is not null) await output.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        if (readTotal != expected) throw new InvalidDataException("Archive media length differs from its manifest.");
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static async Task<Manifest> InspectArchiveAsync(ZipArchive zip, CancellationToken ct)
    {
        // No arbitrary extraction: exactly these two literal, regular files.
        if (zip.Entries.Count != 2 || zip.Entries.Count(x => x.FullName == "database.bak") != 1 ||
            zip.Entries.Count(x => x.FullName == "manifest.json") != 1 ||
            zip.Entries.Any(e => ((e.ExternalAttributes >> 16) & 0xF000) == 0xA000 ||
                ((FileAttributes)e.ExternalAttributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0))
            throw new InvalidDataException("Archive must contain exactly database.bak and manifest.json; links or additional entries are not supported.");
        var metadata = zip.GetEntry("manifest.json")!;
        if (metadata.Length is <= 0 or > MaxManifestBytes) throw new InvalidDataException("Manifest exceeds the read limit.");
        var bytes = new byte[checked((int)metadata.Length)];
        await using (var stream = metadata.Open())
        {
            await stream.ReadExactlyAsync(bytes, ct);
            var extra = new byte[1];
            if (await stream.ReadAsync(extra.AsMemory(), ct) != 0) throw new InvalidDataException("Manifest length is inconsistent.");
        }
        using (var parsed = JsonDocument.Parse(bytes))
        {
            if (parsed.RootElement.ValueKind != JsonValueKind.Object ||
                parsed.RootElement.EnumerateObject().GroupBy(p => p.Name, StringComparer.Ordinal).Any(g => g.Count() != 1))
                throw new InvalidDataException("Ambiguous backup manifest.");
        }
        var manifest = JsonSerializer.Deserialize<Manifest>(bytes, JsonOptions) ?? throw new InvalidDataException("Missing backup manifest.");
        RequireManifest(manifest);
        var media = zip.GetEntry("database.bak")!;
        if (media.Length != manifest.Length) throw new InvalidDataException("ZIP media length differs from manifest.");
        return manifest;
    }

    internal static async Task<Manifest> InspectAsync(Stream zipStream, CancellationToken ct)
    {
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        return await InspectArchiveAsync(zip, ct);
    }

    internal static async Task<Manifest> ReadAsync(Stream zipStream, Stream? extracted, CancellationToken ct)
    {
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        var manifest = await InspectArchiveAsync(zip, ct);
        await using var input = zip.GetEntry("database.bak")!.Open();
        var digest = await CopyAndHashAsync(input, extracted, manifest.Length, ct);
        if (!digest.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("ZIP database SHA-256 verification failed.");
        return manifest;
    }

    internal static async Task WriteAsync(Stream media, Stream zipStream, Manifest manifest, CancellationToken ct)
    {
        RequireManifest(manifest);
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true);
        var entry = zip.CreateEntry("database.bak", CompressionLevel.Fastest);
        await using (var output = entry.Open())
        {
            var digest = await CopyAndHashAsync(media, output, manifest.Length, ct);
            if (!digest.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SQL backup changed while creating ZIP.");
        }
        var metadata = zip.CreateEntry("manifest.json", CompressionLevel.NoCompression);
        await using var manifestStream = metadata.Open();
        await JsonSerializer.SerializeAsync(manifestStream, manifest, JsonOptions, ct);
    }
}
