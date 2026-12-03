namespace GenericWeb.DeploymentManager.Services;

// Adapter-neutral field and operation descriptors. No Form, control, or
// product-specific branching is required by the ordinary wizard shell.
internal sealed record ContractStageField(string Label,string Value,Action<string>? Write=null,
    bool Folder=false,string[]? Choices=null,bool Rebuild=false,Func<string>? RefreshValue=null);
internal sealed record ContractOperationChoice(string Name,bool RequiresPackage,bool CanApply,string Detail);
internal sealed record ContractOperationInput(string Operation="Validate",string ReleaseId="",string BackupFolder="",string RestoreRoot="");
internal sealed record ContractOperationPlan(string Fingerprint,string Operation,bool CanApply,string Detail,
    Func<bool,string,IProgress<string>,Task<string>> Execute);

// Shared execution boundary: adapters supply their own proof format and work.
// The wizard and other adapters can use the same fail-closed plan/apply rules.
internal static class ContractOperationExecution
{
    internal static async Task<string> RunAsync(bool canApply,bool apply,string proof,string prefix,
        Func<string?,bool>? validateProof,IProgress<string> progress,Func<IProgress<string>,Task> execute)
    {
        if(apply&&!canApply)throw new InvalidOperationException("This operation is read-only or the build mode does not permit Apply.");
        if(apply&&validateProof is not null&&!validateProof(proof))
            throw new IOException("Apply requires the observed target proof from Check / Plan.");
        if(!apply&&!string.IsNullOrEmpty(proof))
            throw new IOException("Check / Plan must not consume an Apply proof.");
        var collector=new EvidenceProgress(prefix,progress);
        await execute(collector);
        if(!apply&&validateProof is not null)
        {
            var found=collector.Proofs.ToArray();
            if(found.Length!=1||!validateProof(found[0]))
                throw new IOException("No unique valid target proof was produced by Check / Plan.");
            return found[0];
        }
        return "";
    }

    private sealed class EvidenceProgress(string prefix,IProgress<string> progress):IProgress<string>
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Proofs=new();
        public void Report(string value)
        {
            if(value.StartsWith(prefix,StringComparison.Ordinal))Proofs.Enqueue(value[prefix.Length..]);
            progress.Report(value);
        }
    }
}
