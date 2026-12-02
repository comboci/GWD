namespace GenericWeb.DeploymentManager.Services;

// Adapter-neutral field and operation descriptors. No Form, control, or
// product-specific branching is required by the ordinary wizard shell.
internal sealed record ContractStageField(string Label,string Value,Action<string>? Write=null,
    bool Folder=false,string[]? Choices=null,bool Rebuild=false,Func<string>? RefreshValue=null);
internal sealed record ContractOperationChoice(string Name,bool RequiresPackage,bool CanApply,string Detail);
internal sealed record ContractOperationInput(string Operation="Validate",string ReleaseId="",string BackupFolder="",string RestoreRoot="");
internal sealed record ContractOperationPlan(string Fingerprint,string Operation,bool CanApply,string Detail,
    Func<bool,string,IProgress<string>,Task<string>> Execute);
