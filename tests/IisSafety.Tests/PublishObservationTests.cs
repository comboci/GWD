using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Services;

internal static class PublishObservationTests
{
    internal static int Run()
    {
        int passed=0;
        void Check(bool ok,string name)
        {
            if(!ok)throw new InvalidOperationException(name);
            Console.WriteLine("PASS "+name);passed++;
        }
        void Reject<T>(Action action,string name) where T:Exception
        {
            try{action();}
            catch(Exception ex) when(ex is T){Check(true,name);return;}
            throw new InvalidOperationException(name);
        }
        var root=Path.Combine(Path.GetTempPath(),"gwd-perf12-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root,"nested","empty"));
        try
        {
            var a=Path.Combine(root,"a.dll");
            var b=Path.Combine(root,"nested","asset.js");
            var hidden=Path.Combine(root,".metadata");
            File.WriteAllText(a,"a");File.WriteAllText(b,"b");File.WriteAllText(hidden,"hidden");
            var seen=new List<string>();
            DeploymentPathSafety.RequirePlainTree(root,seen.Add);
            Check(seen.Count==3 && seen.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(new[]{a,b,hidden}),
                "PERF-12 full tree visitor sees every regular file once");
            var php=Path.Combine(root,"nested","unsupported.php");
            File.WriteAllText(php,"fixture");
            Reject<InvalidDataException>(()=>DeploymentPathSafety.RequirePlainTree(root,file=>
            {
                if(Path.GetExtension(file)==".php")throw new InvalidDataException("fixture rejection");
            }),"PERF-12 visitor rejects newly added nested unsupported entry");
            File.Delete(php);
            seen.Clear();DeploymentPathSafety.RequirePlainTree(root,seen.Add);
            Check(seen.Count==3,"PERF-12 subsequent observation is fresh");
            var link=Path.Combine(root,"nested","linked.dll");
            bool linkCreated=false;
            try{File.CreateSymbolicLink(link,a);linkCreated=true;}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {Console.WriteLine("SKIP PERF-12 symlink creation unavailable; verify on authorized Windows fixture");}
            if(linkCreated)
            {
                bool inspectedLink=false;
                Reject<IOException>(()=>DeploymentPathSafety.RequirePlainTree(root,file=>inspectedLink|=file==link),
                    "PERF-12 reparse point rejected before visitor");
                Check(!inspectedLink,"PERF-12 linked entry never reaches visitor");
                File.Delete(link);
            }
            var manifest=Path.Combine(root,"deployment.manifest.json");
            var bytes=Encoding.UTF8.GetBytes("{\"version\":\"1\"}\n");
            File.WriteAllBytes(manifest,bytes);
            var first=SourceMetadata.ReadJsonWithSha256(manifest,bytes.Length);
            using var firstDocument=first.Document;
            Check(first.Sha256==Convert.ToHexString(SHA256.HashData(bytes)) &&
                firstDocument.RootElement.GetProperty("version").GetString()=="1",
                "PERF-12 raw manifest hash and JSON refer to identical bytes");
            var stamp=File.GetLastWriteTimeUtc(manifest);
            File.WriteAllBytes(manifest,Encoding.UTF8.GetBytes("{\"version\":\"2\"}\n"));
            File.SetLastWriteTimeUtc(manifest,stamp);
            var second=SourceMetadata.ReadJsonWithSha256(manifest,bytes.Length);
            using var secondDocument=second.Document;
            Check(second.Sha256!=first.Sha256 && secondDocument.RootElement.GetProperty("version").GetString()=="2" &&
                firstDocument.RootElement.GetProperty("version").GetString()=="1",
                "PERF-12 same-size timestamp-preserved change yields fresh evidence");
            Reject<IOException>(()=>{using var doc=SourceMetadata.ReadJsonWithSha256(manifest,bytes.Length-1).Document;},
                "PERF-12 manifest byte cap retained");
            File.WriteAllText(manifest,"{");
            Reject<JsonException>(()=>{using var doc=SourceMetadata.ReadJsonWithSha256(manifest,bytes.Length).Document;},
                "PERF-12 invalid JSON cannot produce receipt");
            File.Delete(manifest);
            Reject<IOException>(()=>{using var doc=SourceMetadata.ReadJsonWithSha256(manifest,bytes.Length).Document;},
                "PERF-12 missing manifest rejected");
            return passed;
        }
        finally{Directory.Delete(root,true);}
    }
}
