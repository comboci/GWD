using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Services;

internal static class SourceMetadataSnapshotTests
{
    internal static int Run()
    {
        int passed=0;
        void Check(bool ok,string name)
        {
            if(!ok)throw new InvalidOperationException(name);
            Console.WriteLine("PASS "+name);passed++;
        }
        void Reject(Action action,string name)
        {
            try{action();}
            catch(IOException){Check(true,name);return;}
            catch(DecoderFallbackException){Check(true,name);return;}
            throw new InvalidOperationException(name);
        }
        var root=Path.Combine(Path.GetTempPath(),"gwd-perf10-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path=Path.Combine(root,".package-lock.json");
            const string first="{\"packages\":{\"node_modules/x\":{\"version\":\"1\"}}}";
            const string second="{\"packages\":{\"node_modules/x\":{\"version\":\"2\"}}}";
            byte[] Raw(string text)=>new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray();
            var bytes=Raw(first);
            File.WriteAllBytes(path,bytes);
            var snapshot=SourceMetadata.ReadTextWithSha256(path,bytes.Length);
            Check(snapshot.Sha256==Convert.ToHexString(SHA256.HashData(bytes)),"PERF-10 exact raw SHA256 including BOM");
            Check(snapshot.Text==first&&snapshot.Text==SourceMetadata.ReadText(path,bytes.Length),"PERF-10 same strict text decoding");
            using(var doc=JsonDocument.Parse(snapshot.Text))
                Check(doc.RootElement.GetProperty("packages").GetProperty("node_modules/x").GetProperty("version").GetString()=="1","PERF-10 JSON uses hashed observation");
            var stamp=File.GetLastWriteTimeUtc(path);
            File.WriteAllBytes(path,Raw(second));File.SetLastWriteTimeUtc(path,stamp);
            var updated=SourceMetadata.ReadTextWithSha256(path,bytes.Length);
            Check(updated.Text==second&&updated.Sha256!=snapshot.Sha256,"PERF-10 same-length/same-timestamp edit is re-read");
            Check(snapshot.Text==first,"PERF-10 previous observation immutable");
            Reject(()=>SourceMetadata.ReadTextWithSha256(path,bytes.Length-1),"PERF-10 actual byte bound");
            Reject(()=>SourceMetadata.ReadTextWithSha256(root,bytes.Length),"PERF-10 directory rejected");
            File.WriteAllBytes(path,new byte[]{0xC3,0x28});
            Reject(()=>SourceMetadata.ReadTextWithSha256(path,bytes.Length),"PERF-10 invalid UTF8 rejected");
            File.Delete(path);
            Reject(()=>SourceMetadata.ReadTextWithSha256(path,bytes.Length),"PERF-10 missing file rejected");
            return passed;
        }
        finally{Directory.Delete(root,true);}
    }
}
