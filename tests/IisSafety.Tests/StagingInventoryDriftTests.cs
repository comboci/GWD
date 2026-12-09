using GenericWeb.DeploymentManager.Services;

internal static class StagingInventoryDriftTests
{
    internal static int Run()
    {
        int passed=0;
        void Check(bool ok,string label)
        {
            if(!ok)throw new InvalidOperationException(label);
            Console.WriteLine("PASS "+label);passed++;
        }
        void Reject(Action action,string label)
        {
            try{action();}
            catch(IOException){Check(true,label);return;}
            throw new InvalidOperationException(label);
        }
        var root=Path.Combine(Path.GetTempPath(),"gwd-perf13-"+Guid.NewGuid().ToString("N"));
        var nested=Path.Combine(root,"nested");
        Directory.CreateDirectory(nested);
        var app=Path.Combine(nested,"app.dll");
        var extra=Path.Combine(root,"extra.dll");
        var expected=new[]{Path.Combine("nested","app.dll")};
        var directories=new[]{"nested"};
        bool Skip(string relative)=>relative==".deployment-incomplete";
        void Verify(bool snapshot=true)=>MinimalStagingSnapshot.RequireInventory(root,expected,
            snapshot?directories:null,Skip,CancellationToken.None);
        try
        {
            File.WriteAllText(app,"fixture");
            File.WriteAllText(Path.Combine(root,".deployment-incomplete"),"metadata");
            Verify();Verify(false);Check(true,"PERF-13 exact planned inventory in locked and fallback modes");
            File.WriteAllText(extra,"new");
            Reject(()=>Verify(),"PERF-13 additional file rejected");
            Reject(()=>Verify(false),"PERF-13 additional fallback file rejected");
            File.Delete(extra);
            var newDir=Path.Combine(nested,"newdir");
            Directory.CreateDirectory(newDir);
            Reject(()=>Verify(),"PERF-13 added empty directory rejected by locked inventory");
            Directory.Delete(newDir);
            File.Move(app,extra);
            Reject(()=>Verify(),"PERF-13 renamed source rejected");
            File.Move(extra,app);
            File.Delete(app);
            Reject(()=>Verify(false),"PERF-13 missing planned source rejected");
            Directory.CreateDirectory(app);
            Reject(()=>Verify(),"PERF-13 file-to-directory change rejected");
            Directory.Delete(app);File.WriteAllText(app,"fixture");
            var link=Path.Combine(root,"link.dll");
            bool linked=false;
            try{File.CreateSymbolicLink(link,app);linked=true;}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {Console.WriteLine("SKIP PERF-13 symbolic link creation unavailable");}
            if(linked)
            {
                Reject(()=>Verify(false),"PERF-13 reparse entry rejected before use");
                File.Delete(link);
            }
            using var cancellation=new CancellationTokenSource();
            cancellation.Cancel();
            try
            {
                MinimalStagingSnapshot.RequireInventory(root,expected,directories,Skip,cancellation.Token);
                throw new InvalidOperationException("Cancellation not observed");
            }
            catch(OperationCanceledException){Check(true,"PERF-13 cancelled inventory cannot authorize transfer");}
            Verify();Check(true,"PERF-13 no cross-observation cache");
            return passed;
        }
        finally{Directory.Delete(root,true);}
    }
}
