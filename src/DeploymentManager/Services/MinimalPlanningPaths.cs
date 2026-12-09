namespace GenericWeb.DeploymentManager.Services;

// One read-only policy projection per planning or stopped-transfer phase.
// Only the fixed directory names are normalized once. This is not a cache of
// target file identities, permissions, bytes or an authorization to mutate.
internal sealed class MinimalPlanningPaths
{
    private readonly string _root;
    private readonly string[] _protectedDirectories;
    internal int DirectoryCount => _protectedDirectories.Length;

    internal MinimalPlanningPaths(string root, IEnumerable<string> relativeDirectories)
    {
        _root = DeploymentPathSafety.Normalize(root);
        _protectedDirectories = relativeDirectories.Where(x => !string.IsNullOrWhiteSpace(x))
            // Different case spellings must each receive path validation;
            // Windows can host case-sensitive directories. Deduplicate only
            // identical configured strings.
            .Distinct(StringComparer.Ordinal)
            .Select(x => DeploymentPathSafety.RelativeFile(_root, x)).ToArray();
    }

    internal (string Path, bool ProtectedDirectory) Resolve(string relative)
    {
        // Fresh normalization, containment and reparse-point checks for EVERY
        // destination. Never reuse a previous path check as live evidence.
        var path = DeploymentPathSafety.RelativeFile(_root, relative);
        return (path, _protectedDirectories.Any(dir => DeploymentPathSafety.Contains(dir, path)));
    }
}
