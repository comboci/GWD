using System.Diagnostics;
using System.Reflection;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

// Product-independent runner for code-owned, allowlisted embedded contracts.
// Not a public runner for downloaded or user-selected scripts.
internal static class TrustedContractScriptRunner
{
    internal static string WriteResources(string directory,Assembly assembly,string prefix,
        IReadOnlyList<string> files,string entryPoint)
    {
        if(files.Count==0||!files.Contains(entryPoint,StringComparer.Ordinal)||
            files.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=files.Count)
            throw new InvalidOperationException("Invalid trusted contract resource list.");
        directory=Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        foreach(var file in files)
        {
            var target=DeploymentPathSafety.RelativeFile(directory,file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input=assembly.GetManifestResourceStream(prefix+file)
                ??throw new IOException("Missing embedded contract component: "+file);
            using var output=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            input.CopyTo(output);
        }
        return DeploymentPathSafety.RelativeFile(directory,entryPoint);
    }

    internal static void RequireSuccessReceipt(int exitCode,int count)
    {
        if(exitCode!=0||count!=1)
            throw new IOException("Contract operation failed or lacked a unique completion receipt (exit "+exitCode+", receipts "+count+"). Inspect the output; do not retry an incomplete operation blindly.");
    }

    internal static async Task RunAsync<T>(T request,bool apply,IProgress<string> progress,
        Assembly assembly,string prefix,IReadOnlyList<string> files,string entryPoint,string expectedReceipt)
    {
        if(string.IsNullOrWhiteSpace(expectedReceipt)||expectedReceipt.Contains('\r')||expectedReceipt.Contains('\n'))
            throw new ArgumentException("Expected receipt must be one exact output line.");
        if(apply)
        {
            using var identity=WindowsIdentity.GetCurrent();
            if(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("Run GWD as administrator for Apply.");
        }
        var directory=Path.Combine(Path.GetTempPath(),"GwdContract-"+Guid.NewGuid().ToString("N"));
        if(Directory.Exists(directory)||File.Exists(directory))throw new IOException("Contract scratch path already exists.");
        Directory.CreateDirectory(directory);
        var readLeases=new List<FileStream>();
        void ReportSafely(string value)
        {
            try{progress.Report(value);}
            catch(Exception ex)
            {
                // A failed log/UI observer must not stop pipe draining and
                // strand a live deployment child process.
                try{InternalDiagnostics.Record(ex,"Trusted contract progress observer");}catch{}
            }
        }
        try
        {
            var script=WriteResources(directory,assembly,prefix,files,entryPoint);
            var input=Path.Combine(directory,"request.json");
            var encoding=new UTF8Encoding(true);
            var requestBytes=encoding.GetPreamble().Concat(encoding.GetBytes(JsonSerializer.Serialize(request))).ToArray();
            using(var output=new FileStream(input,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                await output.WriteAsync(requestBytes);
                output.Flush(true);
            }
            // Verify and retain read-only handles until the child has exited.
            // This prevents a second cooperating process replacing trusted
            // scripts or changing the approved JSON after extraction.
            foreach(var file in files)
            {
                var extracted=DeploymentPathSafety.RelativeFile(directory,file);
                var held=new FileStream(extracted,FileMode.Open,FileAccess.Read,FileShare.Read);
                readLeases.Add(held);
                using var embedded=assembly.GetManifestResourceStream(prefix+file)
                    ??throw new IOException("Missing embedded contract resource: "+file);
                if(!SHA256.HashData(held).SequenceEqual(SHA256.HashData(embedded)))
                    throw new IOException("Extracted contract component changed before execution.");
            }
            var inputLease=new FileStream(input,FileMode.Open,FileAccess.Read,FileShare.Read);
            readLeases.Add(inputLease);
            if(!SHA256.HashData(inputLease).SequenceEqual(SHA256.HashData(requestBytes)))
                throw new IOException("Contract request changed before execution.");
            var exe=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                @"System32\WindowsPowerShell\v1.0\powershell.exe");
            if(!File.Exists(exe))throw new FileNotFoundException("Windows PowerShell is required.",exe);
            var info=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true,WorkingDirectory=directory};
            var systemModules=Path.Combine(Path.GetDirectoryName(exe)!,"Modules");
            var installedModules=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"WindowsPowerShell","Modules");
            info.Environment["PSModulePath"]=systemModules+";"+installedModules;
            // Literal argument list. Only code-owned resources can select the entry point.
            foreach(var arg in new[]{"-NoLogo","-NoProfile","-NonInteractive","-ExecutionPolicy","Bypass","-File",script,"-RequestPath",input})
                info.ArgumentList.Add(arg);
            using var process=new Process{StartInfo=info};
            if(!process.Start())throw new IOException("Could not start trusted contract operation.");
            int receipts=0;
            async Task ReadAsync(StreamReader reader,bool stdout)
            {
                while(await reader.ReadLineAsync() is { } line)
                {
                    if(stdout&&string.Equals(line,expectedReceipt,StringComparison.Ordinal))receipts++;
                    ReportSafely(SecretRedactor.Redact(line));
                }
            }
            await Task.WhenAll(ReadAsync(process.StandardOutput,true),ReadAsync(process.StandardError,false),process.WaitForExitAsync());
            RequireSuccessReceipt(process.ExitCode,receipts);
        }
        finally
        {
            foreach(var held in readLeases)
            {
                try{held.Dispose();}
                catch(Exception e){ReportSafely("Temporary script lease cleanup warning: "+e.Message);}
            }
            try{if(Directory.Exists(directory))Directory.Delete(directory,true);}
            catch(Exception e){ReportSafely("Temporary script cleanup warning: "+e.Message);}
        }
    }
}
