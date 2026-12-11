using System.Text;

namespace GenericWeb.DeploymentManager.Services;

public sealed record LogPreviewBatch(long NextOffset, string Text, bool Reset, bool Exists, bool OlderBytesHidden);

/// <summary>Bounded, read-only UTF-8 view of an append-only session log.</summary>
public static class LogPreviewReader
{
    public const int MaxBatchBytes = 64 * 1024;
    public const int InitialTailBytes = 200_000;
    // Large sessions remain fully exportable even if too large for safe clipboard use.
    public const int MaxClipboardSnapshotBytes = 32 * 1024 * 1024;

    public static LogPreviewBatch ReadBatch(string path, long offset, bool initial)
    {
        using var stream = OpenPreview(path);
        if (stream is null) return new(0, "", true, false, false);
        var length = stream.Length;
        var reset = initial || offset < 0 || offset > length;
        var start = reset ? Math.Max(0, length - InitialTailBytes) : offset;
        stream.Position = start;
        var buffer = new byte[(int)Math.Min(MaxBatchBytes, length - start)];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = stream.Read(buffer, count, buffer.Length - count);
            if (read == 0) break;
            count += read;
        }

        // Initial tail may start inside a UTF-8 codepoint. Skip only its orphan
        // continuation bytes, not a full line or a valid leading character.
        var first = 0;
        if (reset && start > 0)
            while (first < count && (buffer[first] & 0xC0) == 0x80) first++;
        if (start == 0 && count >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            first = 3;

        // Do not consume an incomplete trailing UTF-8 codepoint. The next poll
        // rereads those bytes together with their continuation, even across EOF.
        var complete = CompleteUtf8Prefix(buffer, first, count);
        return new(start + complete, Encoding.UTF8.GetString(buffer, first, complete - first),
            reset, true, reset && start > 0);
    }

    private static FileStream? OpenPreview(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 16 * 1024, FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            // A new session may not have written its first line yet.
            // Permission, sharing and directory failures are not empty sessions.
            return null;
        }
    }

    private static int CompleteUtf8Prefix(byte[] bytes, int first, int count)
    {
        if (count <= first) return count;
        var lead = count - 1;
        while (lead > first && (bytes[lead] & 0xC0) == 0x80 && count - lead < 4) lead--;
        var value = bytes[lead];
        var expected = value is >= 0xC2 and <= 0xDF ? 2 :
            value is >= 0xE0 and <= 0xEF ? 3 :
            value is >= 0xF0 and <= 0xF4 ? 4 : 1;
        return expected > count - lead ? lead : count;
    }

    // The full textual snapshot uses the same fixed-length append-only boundary
    // as export. A partial UTF-8 character, NUL or oversize log is rejected rather
    // than silently putting truncated or corrupted evidence on the clipboard.
    public static async Task<string> ReadSnapshotTextAsync(string source, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, MaxBatchBytes, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = input.Length;
        if (length > MaxClipboardSnapshotBytes)
            throw new IOException("Log exceeds the 32 MiB clipboard limit. Use Export full log instead.");
        var bytes = new byte[checked((int)length)];
        await input.ReadExactlyAsync(bytes.AsMemory(), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var first = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var text = new UTF8Encoding(false, true).GetString(bytes, first, bytes.Length - first);
        if (text.Contains('\0')) throw new IOException("Log contains NUL characters. Use Export full log instead.");
        return text;
    }

    // A full, exact-length snapshot of the original file at open time. Appends
    // after that point remain in the original log. Never replace a good export
    // until its complete successor has been written.
    public static async Task CopySnapshotAsync(string source, string destination, CancellationToken ct = default, bool overwrite = true)
    {
        ct.ThrowIfCancellationRequested();
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Log snapshot destination must differ from the original evidence file.");
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, "." + Guid.NewGuid().ToString("N") + ".tmp");
        var ownsTemporary = false;
        try
        {
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, MaxBatchBytes, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, MaxBatchBytes, FileOptions.Asynchronous))
            {
                // CreateNew succeeded; only this operation owns the temporary file.
                ownsTemporary = true;
                var remaining = input.Length;
                var buffer = new byte[MaxBatchBytes];
                while (remaining > 0)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct).ConfigureAwait(false);
                    if (read == 0) throw new IOException("The original log was shortened during export.");
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    remaining -= read;
                }
                await output.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: overwrite);
            ownsTemporary = false;
        }
        finally
        {
            if (ownsTemporary)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) { InternalDiagnostics.Record(ex, "Log snapshot temporary cleanup"); }
            }
        }
    }
}
