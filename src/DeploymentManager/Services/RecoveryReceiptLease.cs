using System.Security.Cryptography;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

// Product-independent, bounded, byte-exact receipt reader. The same bytes
// supply the SHA256 and parsed model; the lease denies writes/deletes until
// the caller has finished consuming the evidence.
internal sealed class RecoveryReceiptLease<T> : IDisposable where T:class
{
    private readonly FileStream _stream;
    internal T Value { get; }
    internal string Sha256 { get; }
    private RecoveryReceiptLease(FileStream stream,T value,string sha)
    { _stream=stream;Value=value;Sha256=sha; }

    internal static RecoveryReceiptLease<T> Open(string path,string? expectedSha=null)
    {
        path=DeploymentPathSafety.Normalize(path);
        if(expectedSha is not null&&(expectedSha.Length!=64||!expectedSha.All(Uri.IsHexDigit)))
            throw new IOException("Invalid recovery receipt SHA256.");
        if((File.GetAttributes(path)&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new IOException("Recovery receipt is not a regular file.");
        var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            if(stream.Length is <1 or >32*1024*1024)throw new IOException("Recovery receipt missing or oversized.");
            var bytes=new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if(stream.ReadByte()!=-1)throw new IOException("Recovery receipt changed while reading.");
            var hash=Convert.ToHexString(SHA256.HashData(bytes));
            if(expectedSha is not null&&!string.Equals(hash,expectedSha,StringComparison.OrdinalIgnoreCase))
                throw new IOException("Approved recovery receipt changed. Inspect and approve it again.");
            // Legacy receipts written with UTF-8 BOM remain readable.
            var json=(ReadOnlyMemory<byte>)bytes;
            if(bytes.Length>=3&&bytes[0]==0xef&&bytes[1]==0xbb&&bytes[2]==0xbf)json=json[3..];
            using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=32});
            RequireUniqueProperties(doc.RootElement);
            var value=JsonSerializer.Deserialize<T>(json.Span,new JsonSerializerOptions{MaxDepth=32})
                ??throw new IOException("Recovery receipt is empty.");
            return new(stream,value,hash);
        }
        catch(JsonException ex){stream.Dispose();throw new IOException("Invalid recovery receipt JSON.",ex);}
        catch{stream.Dispose();throw;}
    }

    private static void RequireUniqueProperties(JsonElement element)
    {
        if(element.ValueKind==JsonValueKind.Object)
        {
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var p in element.EnumerateObject())
            {
                if(!names.Add(p.Name))throw new IOException("Ambiguous duplicate recovery receipt property.");
                RequireUniqueProperties(p.Value);
            }
        }
        else if(element.ValueKind==JsonValueKind.Array)
            foreach(var item in element.EnumerateArray())RequireUniqueProperties(item);
    }
    public void Dispose()=>_stream.Dispose();
}
