namespace GenericWeb.DeploymentManager.Services;

// Data-only metadata boundary shared by generic discovery and adapters.
// Access denied, directories and reparse points are not proof of absence.
internal static class SourceMetadata
{
    internal static bool OptionalFile(string path)
    {
        path=DeploymentPathSafety.Normalize(path);
        FileAttributes attributes;
        try{attributes=File.GetAttributes(path);}
        catch(FileNotFoundException){return false;}
        catch(DirectoryNotFoundException){return false;}
        if((attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
            throw new IOException("Expected a regular source metadata file: "+Path.GetFileName(path));
        return true;
    }

    internal static string ReadText(string path,int maximum) =>
        DecodeText(ReadBytes(path,maximum));

    // Compute the digest over the very same bounded raw bytes used for JSON
    // decoding, including any BOM. Never cache a digest across observations.
    internal static (string Text, string Sha256) ReadTextWithSha256(string path,int maximum)
    {
        var bytes=ReadBytes(path,maximum);
        return (DecodeText(bytes),Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)));
    }

    // Preserve the stream JSON parser's UTF-8 contract and hash exactly
    // the bytes it sees, not a re-encoded text or a second disk observation.
    // Caller owns the returned document.
    internal static (System.Text.Json.JsonDocument Document, string Sha256) ReadJsonWithSha256(string path,int maximum)
    {
        var bytes=ReadBytes(path,maximum);
        var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        using var data=new MemoryStream(bytes,writable:false);
        return (System.Text.Json.JsonDocument.Parse(data),hash);
    }

    private static byte[] ReadBytes(string path,int maximum)
    {
        path=DeploymentPathSafety.Normalize(path);
        if(!OptionalFile(path))throw new FileNotFoundException("Required source metadata missing.",path);
        using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length>maximum)throw new IOException("Source metadata exceeds inspection limit: "+Path.GetFileName(path));
        // Bound the bytes actually consumed, not just a previous FileInfo observation.
        var bytes=new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if(stream.ReadByte()!=-1)throw new IOException("Source metadata changed while reading.");
        return bytes;
    }

    private static string DecodeText(byte[] bytes)
    {
        using var data=new MemoryStream(bytes,writable:false);
        using var reader=new StreamReader(data,new System.Text.UTF8Encoding(false,true),detectEncodingFromByteOrderMarks:true);
        return reader.ReadToEnd();
    }
}
