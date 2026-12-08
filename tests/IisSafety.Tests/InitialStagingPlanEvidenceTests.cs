using System.Security.Cryptography;
using GenericWeb.DeploymentManager.Services;

internal static class InitialStagingPlanEvidenceTests
{
    internal static int Run()
    {
        int passed = 0;
        void Check(bool ok,string description)
        {
            if (!ok) throw new InvalidOperationException(description);
            Console.WriteLine("PASS " + description); passed++;
        }
        void Reject(Action run,string description)
        {
            try { run(); }
            catch (IOException) { Check(true,description); return; }
            throw new InvalidOperationException(description);
        }
        static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
        var original=Hash(new byte[] {1,2,3});
        var changed=Hash(new byte[] {1,2,4});
        var other=Hash(new byte[] {7,8});
        var inventory=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase)
        {
            ["D:."]="",
            ["D:wwwroot"]="",
            ["F:app.dll"]=original,
            ["F:wwwroot/index.html"]=other,
            ["F:.deployment-incomplete"]=other
        };
        bool Excluded(string relative) => relative.Equals(".deployment-incomplete",StringComparison.OrdinalIgnoreCase);
        InitialStagingPlanEvidence New() => new(inventory,Excluded);
        var plan=New();
        Check(plan.TakeHash("APP.DLL")==original,"PERF-03 exact case-insensitive sealed file digest");
        Check(plan.TakeHash("wwwroot/index.html")==other,"PERF-03 independent file digest");
        plan.RequireComplete();
        Check(true,"PERF-03 complete file coverage excludes only metadata");
        Reject(()=>plan.TakeHash("app.dll"),"PERF-03 duplicate planned file blocked");
        Reject(()=>New().TakeHash("extra.dll"),"PERF-03 newly added file blocked");
        Reject(()=>New().TakeHash(".deployment-incomplete"),"PERF-03 metadata cannot become an incoming application file");
        var missing=New();
        _=missing.TakeHash("app.dll");
        Reject(missing.RequireComplete,"PERF-03 missing sealed file blocks planning");
        var invalid=new Dictionary<string,string> {["F:app.dll"]="invalid"};
        Reject(()=>new InitialStagingPlanEvidence(invalid,Excluded),"PERF-03 invalid hash blocked");
        var duplicates=new Dictionary<string,string>(StringComparer.Ordinal) {["F:app.dll"]=original,["F:APP.DLL"]=other};
        Reject(()=>new InitialStagingPlanEvidence(duplicates,Excluded),"PERF-03 case-aliased sealed entries blocked");
        // Expected bytes are never refreshed from a changed live file.
        // Transfer must still independently compare actual bytes to this seal.
        var root=Path.Combine(Path.GetTempPath(),"gwd-perf03-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file=Path.Combine(root,"app.dll");
            File.WriteAllBytes(file,new byte[] {1,2,3});
            var ticks=File.GetLastWriteTimeUtc(file);
            File.WriteAllBytes(file,new byte[] {1,2,4});
            File.SetLastWriteTimeUtc(file,ticks);
            var expected=New().TakeHash("app.dll");
            Check(new FileInfo(file).Length==3 && expected==original &&
                Hash(File.ReadAllBytes(file))==changed && expected!=changed,
                "PERF-03 same-length/timestamp drift cannot replace sealed expected digest");
        }
        finally { Directory.Delete(root,true); }
        return passed;
    }
}
