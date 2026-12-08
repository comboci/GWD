using System.Reflection;
using System.Security.Cryptography;
using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager.SqlUtility.WindowsTests;

// Isolated temporary file only; no IIS or SQL operations.
internal static class Perf03HashRetryFixture
{
    internal static void Run()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows sharing violation fixture.");
        var root=Path.Combine(Path.GetTempPath(),"gwd-perf03-retry-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file=Path.Combine(root,"fixture.bin");
            byte[] bytes=[1,2,3,4];
            File.WriteAllBytes(file,bytes);
            var expected=Convert.ToHexString(SHA256.HashData(bytes));
            var readerType=typeof(WorkspaceSynchronizer).GetNestedType("SequentialHashReader",BindingFlags.NonPublic)!;
            using var reader=(IDisposable)Activator.CreateInstance(readerType,nonPublic:true)!;
            var flags=BindingFlags.Instance|BindingFlags.NonPublic;
            var read=readerType.GetMethod("Read",flags)!;
            var retry=readerType.GetMethod("ReadForReplacement",flags)!;
            string Invoke(MethodInfo method)=>(string)method.Invoke(reader,[file,CancellationToken.None])!;
            if (Invoke(read)!=expected) throw new InvalidOperationException("Initial digest differs.");
            using (var locked=new FileStream(file,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            {
                try { _=Invoke(retry); throw new InvalidOperationException("Sharing failure expected."); }
                catch (TargetInvocationException ex) when (ex.InnerException is IOException io && (io.HResult&0xFFFF) is 32 or 33) { }
            }
            if (Invoke(retry)!=expected || Invoke(read)!=expected)
                throw new InvalidOperationException("Failed sharing read poisoned the replacement reader.");
            var files=(long)readerType.GetProperty("FilesRead",flags)!.GetValue(reader)!;
            var total=(long)readerType.GetProperty("BytesRead",flags)!.GetValue(reader)!;
            if (files!=3 || total!=12) throw new InvalidOperationException("Successful full-read metrics differ.");
            Console.WriteLine("PASS — PERF-03 sharing failure resets partial digest; retry and subsequent byte proof valid.");
        }
        finally { Directory.Delete(root,true); }
    }
}
