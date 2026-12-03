using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// A null route means the existing generic ASP.NET / prepared-publish path.
// A claimed but invalid or unsupported contract is never a generic fallback.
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
    private static readonly IProjectDeploymentAdapter[] Adapters = [new PortfolioHttpContractAdapter()];
    private const string Descriptor = "gwd-deployment.json";

    internal static ProjectDeploymentRoute? Detect(string? folder, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(folder)) return null;
        var root = folder;
        ProjectDeploymentRoute Block(string id, string detail) => new(id, root, null, null, null, detail, true);
        try
        {
            root=DeploymentPathSafety.Normalize(Path.GetFullPath(folder));
            FileAttributes attributes;
            try{attributes=File.GetAttributes(root);}
            catch(FileNotFoundException){return null;}
            catch(DirectoryNotFoundException){return null;}
            if((attributes&FileAttributes.Directory)==0)return Block("unknown","Selected source is not a directory.");
            var descriptor = Path.Combine(root, Descriptor);
            string? claimed = null;
            if (SourceMetadata.OptionalFile(descriptor))
            {
                using var doc = JsonDocument.Parse(SourceMetadata.ReadText(descriptor,32768), new JsonDocumentOptions { MaxDepth = 8 });
                var value = doc.RootElement;
                if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
                    !value.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var n) || n != 1 ||
                    !value.TryGetProperty("adapter", out var adapter) || adapter.ValueKind != JsonValueKind.String)
                    return Block("unknown", "Invalid deployment contract descriptor.");
                claimed = adapter.GetString();
                if (!Adapters.Any(a => a.Id == claimed))
                    return Block(claimed ?? "unknown", "Unsupported declared deployment adapter; generic deployment is blocked.");
            }
            var matches = new List<ProjectDeploymentRoute>();
            foreach (var adapter in Adapters)
            {
                ct.ThrowIfCancellationRequested();
                var route = adapter.Probe(root, adapter.Id == claimed, ct);
                if (route is not null) matches.Add(route);
            }
            if (matches.Count > 1 || (claimed is not null && (matches.Count != 1 || matches[0].AdapterId != claimed)))
                return Block(claimed ?? "ambiguous", "Ambiguous or incomplete deployment contract.");
            return matches.SingleOrDefault();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            return Block("unknown", "Deployment contract inspection failed: " + SecretRedactor.Redact(ex.Message));
        }
    }

    internal static void RequireGenericSource(DeploymentProfile profile)
    {
        // Re-evaluate current filesystem evidence at the engine boundary, not a
        // stale UI preview, user-editable profile name, or a remembered result.
        var selected = profile.BuildMode == "Prepared IIS Publish" ? profile.ReadyPublishFolder : profile.SourceFolder;
        if (Detect(selected) is { } route)
            throw new InvalidOperationException("SOURCE_CONTRACT_ROUTE_REQUIRED: " + route.Detail + ". Use the detected contract in the standard deployment stages.");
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
