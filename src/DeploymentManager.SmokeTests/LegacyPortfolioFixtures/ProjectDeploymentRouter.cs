using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Retained route DTOs allow older profile/UI integrations to load. Product
// descriptors no longer select executable adapters.
internal sealed record ProjectDeploymentRoute(string AdapterId, string Root,
    string? ProjectFile, string? PackageFolder, string? Version, string Detail, bool Blocked = false, bool SupportsSQLite = false);

// A UI-neutral, immutable snapshot of the inputs needed for a verified package build.
// No product identity, modal form, IIS mutation or database creation is implied.
internal sealed record ProjectPackagePreparation(string WorkspaceRoot, string RepositoryRoot, string DependencyMode,
    string HostingRoot, string PersistentDataRoot, string BackupRoot, string DatabaseProvider,
    bool BackgroundCleanupAfterSuccess = true, bool GitVerification = false);

internal interface IProjectDeploymentAdapter
{
    string Id { get; }
    ProjectDeploymentRoute? Probe(string root, bool explicitlyClaimed, CancellationToken ct);
    string ApplySourceDefaults(ProjectDeploymentRoute route, DeploymentProfile profile, string selection);
    ProjectPackagePreparation CapturePackagePreparation(DeploymentProfile profile);
    Task<string> PreparePackageAsync(ProjectDeploymentRoute route, ProjectPackagePreparation request, IProgress<string> progress, CancellationToken ct);
    ContractStageField[] DescribeFields(ProjectDeploymentRoute route,DeploymentProfile profile,int stage);
    string DescribeStage(ProjectDeploymentRoute route,int stage);
    void ValidateStage(ProjectDeploymentRoute route,DeploymentProfile profile,int stage);
    ContractOperationChoice[] Operations(ProjectDeploymentRoute route,DeploymentProfile profile);
    ContractOperationPlan CaptureOperation(ProjectDeploymentRoute route,DeploymentProfile profile,ContractOperationInput input,CancellationToken ct);
}

internal static class ProjectDeploymentRouter
{
    // Product-owned release descriptors do not select a GWD execution engine.
    // Technology discovery and the standard publish pipeline own every project.
    private static readonly IProjectDeploymentAdapter[] Adapters = [];

    internal static ProjectDeploymentRoute? Detect(string? folder, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return null;
    }

    internal static void RequireGenericSource(DeploymentProfile profile)
    {
        // Product manifests and Git identity are application concerns.
    }
    private static IProjectDeploymentAdapter RequireAdapter(ProjectDeploymentRoute route)
    {
        if (route.Blocked) throw new InvalidOperationException(route.Detail);
        return Adapters.Single(a => a.Id == route.AdapterId);
    }

    internal static string ApplySourceDefaults(ProjectDeploymentRoute route, DeploymentProfile profile, string selection) =>
        RequireAdapter(route).ApplySourceDefaults(route, profile, selection);

    internal static ProjectPackagePreparation CapturePackagePreparation(ProjectDeploymentRoute route, DeploymentProfile profile) =>
        RequireAdapter(route).CapturePackagePreparation(profile);

    internal static Task<string> PreparePackageAsync(ProjectDeploymentRoute route, ProjectPackagePreparation request,
        IProgress<string> progress, CancellationToken ct = default)
    {
        var adapter = RequireAdapter(route);
        ct.ThrowIfCancellationRequested();
        if (route.ProjectFile is null) throw new InvalidOperationException("Select validated project source, not a prepared package.");
        if (!BuildDependencyModes.Choices.Contains(request.DependencyMode))
            throw new InvalidOperationException("Select a supported dependency policy.");
        return adapter.PreparePackageAsync(route, request, progress, ct);
    }

    // Common stage/operation interface: the shell never interprets a product name.
    internal static ContractStageField[] DescribeFields(ProjectDeploymentRoute route,DeploymentProfile profile,int stage)
        => RequireAdapter(route).DescribeFields(route,profile,stage);
    internal static string DescribeStage(ProjectDeploymentRoute route,int stage)
        => RequireAdapter(route).DescribeStage(route,stage);
    internal static ContractOperationChoice[] Operations(ProjectDeploymentRoute route,DeploymentProfile profile)
        => RequireAdapter(route).Operations(route,profile);
    internal static ProjectDeploymentRoute RequireCurrent(ProjectDeploymentRoute expected,DeploymentProfile profile,CancellationToken ct=default)
    {
        var selection=profile.BuildMode=="Prepared IIS Publish"?profile.ReadyPublishFolder:profile.SourceFolder;
        var actual=Detect(selection,ct);
        if(actual is null||actual.Blocked||actual!=expected)
            throw new InvalidOperationException("Deployment contract changed or is no longer valid. Return to Project Source and recheck.");
        return actual;
    }
    internal static void ValidateStage(ProjectDeploymentRoute route,DeploymentProfile profile,int stage,CancellationToken ct=default)
        => RequireAdapter(route).ValidateStage(RequireCurrent(route,profile,ct),profile,stage);
    internal static ContractOperationPlan CaptureOperation(ProjectDeploymentRoute route,DeploymentProfile profile,ContractOperationInput input,CancellationToken ct=default)
        => RequireAdapter(route).CaptureOperation(RequireCurrent(route,profile,ct),profile,input,ct);
}
