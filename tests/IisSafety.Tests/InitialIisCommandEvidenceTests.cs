using GenericWeb.DeploymentManager.Services;

internal static class InitialIisCommandEvidenceTests
{
    // Synthetic reproduction of the Windows PowerShell first-use progress
    // envelope shown in the owner screenshot. Not an actual IIS invocation.
    private const string FirstUse = """
#< CLIXML
<Objs Version="1.1.0.1" xmlns="http://schemas.microsoft.com/powershell/2004/04"><Obj S="progress" RefId="0"><TN RefId="0"><T>System.Management.Automation.PSCustomObject</T><T>System.Object</T></TN><MS><I64 N="SourceId">1</I64><PR N="Record"><AV>Preparing modules for first use.</AV><AI>0</AI><Nil /><PI>-1</PI><PC>-1</PC><T>Completed</T><SR>-1</SR><SD> </SD></PR></MS></Obj><Obj S="progress" RefId="1"><TNRef RefId="0" /><MS><I64 N="SourceId">1</I64><PR N="Record"><AV>Preparing modules for first use.</AV><AI>0</AI><Nil /><PI>-1</PI><PC>-1</PC><T>Completed</T><SR>-1</SR><SD> </SD></PR></MS></Obj></Objs>
""";

    internal static int Run()
    {
        int passed=0;
        void Check(bool yes,string description)
        {
            if(!yes)throw new InvalidOperationException(description);
            Console.WriteLine("PASS "+description);passed++;
        }
        void Reject(CommandResult result,long expected,string description)
        {
            try { _=InitialIisCommandEvidence.RequireVerifiedResult(result,expected); }
            catch(IOException) { Check(true,description);return; }
            throw new InvalidOperationException(description);
        }
        const string output="GWD_IIS_SITE_ID=42\r\n";
        var first=InitialIisCommandEvidence.RequireVerifiedResult(new(0,output,FirstUse),0);
        Check(first.SiteId==42&&first.ProgressOnly,"PowerShell first-use progress only plus successful exit and ID admitted");
        var silent=InitialIisCommandEvidence.RequireVerifiedResult(new(0,output,""),42);
        Check(silent.SiteId==42&&!silent.ProgressOnly,"normal silent PowerShell result admitted");
        Check(InitialIisCommandEvidence.IsProgressOnly("\uFEFF"+FirstUse.Replace("\n","\r\n")),"BOM and Windows line endings admitted");
        Check(InitialIisCommandEvidence.IsProgressOnly(FirstUse.Replace("Completed","Processing")),"typed processing progress admitted");
        Reject(new(1,output,FirstUse),0,"nonzero exit not masked by progress");
        Reject(new(0,"",FirstUse),0,"missing site ID not masked");
        Reject(new(0,output+output,FirstUse),0,"duplicate site ID not masked");
        Reject(new(0,output,FirstUse),41,"mismatched expected site ID not masked");
        Reject(new(0,"[... earlier process output omitted\n"+output,FirstUse),0,"truncated stdout rejected");
        Reject(new(0,output,"Access denied"),0,"plain stderr rejected");
        Reject(new(0,output,FirstUse.Replace("</Objs>","<S S=\"Error\">Access denied</S></Objs>")),0,"mixed CLIXML error rejected");
        Reject(new(0,output,FirstUse.Replace("S=\"progress\"","S=\"warning\"")),0,"warning stream rejected");
        Reject(new(0,output,FirstUse.Replace("<AV>","<AV S=\"Error\">")),0,"nested foreign stream rejected");
        Reject(new(0,output,FirstUse.Replace("Preparing modules for first use.","Preparing modules for first use.</AV><S>extra</S><AV>")),0,"unrecognized progress payload rejected");
        Reject(new(0,output,FirstUse[..^7]),0,"incomplete XML rejected");
        Reject(new(0,output,FirstUse+"\nAccess denied"),0,"trailing non-XML stderr rejected");
        Reject(new(0,output,FirstUse.Replace("<Objs","<!DOCTYPE Objs [<!ENTITY x SYSTEM 'file:///no-access'>]><Objs")),0,"DTD rejected");
        Reject(new(0,output,FirstUse.Replace("TNRef RefId=\"0\"","TNRef RefId=\"999\"")),0,"unknown type reference rejected");
        Reject(new(0,output,FirstUse.Replace("http://schemas.microsoft.com/powershell/2004/04","urn:unknown")),0,"foreign XML namespace rejected");
        Reject(new(0,output,FirstUse.Replace("#< CLIXML","[... earlier process output omitted\n#< CLIXML")),0,"truncated stderr rejected");
        return passed;
    }
}
