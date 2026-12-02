using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// A null route means the existing generic ASP.NET / prepared-publish path.
// A claimed but invalid or unsupported contract is never a generic fallback.
internal sealed record ProjectDeploymentRoute(string AdapterId, string Root,
    string? ProjectFile, string? PackageFolder, string? Version, string Detail, bool Blocked = false, bool SupportsSQLite = false);

internal interface IProjectDeploymentAdapter
{
    string Id { get; }
    ProjectDeploymentRoute? Probe(string root, bool explicitlyClaimed, CancellationToken ct);
    Form CreateWorkflow(ProjectDeploymentRoute route, string workspace, string repository, string dependencyMode);
}

internal static class ProjectDeploymentRouter
{
    private static readonly IProjectDeploymentAdapter[] Adapters = [new PortfolioHttpContractAdapter()];
    private const string Descriptor = "gwd-deployment.json";

    internal static ProjectDeploymentRoute? Detect(string? folder, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;
        var root = Path.GetFullPath(folder);
        ProjectDeploymentRoute Block(string id, string detail) => new(id, root, null, null, null, detail, true);
        try
        {
            var descriptor = Path.Combine(root, Descriptor);
            string? claimed = null;
            if (File.Exists(descriptor) || Directory.Exists(descriptor))
            {
                DeploymentPathSafety.Normalize(descriptor);
                var info = new FileInfo(descriptor);
                if (!info.Exists || info.Length is < 2 or > 32768)
                    return Block("unknown", "Invalid deployment contract descriptor.");
                using var doc = JsonDocument.Parse(File.ReadAllText(descriptor), new JsonDocumentOptions { MaxDepth = 8 });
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
            throw new InvalidOperationException("SOURCE_CONTRACT_ROUTE_REQUIRED: " + route.Detail + ". Use Project Source > Open deployment workflow.");
    }

    internal static Form CreateWorkflow(ProjectDeploymentRoute route, string workspace, string repository, string dependencyMode)
    {
        if (route.Blocked) throw new InvalidOperationException(route.Detail);
        return Adapters.Single(a => a.Id == route.AdapterId).CreateWorkflow(route, workspace, repository, dependencyMode);
    }
}
