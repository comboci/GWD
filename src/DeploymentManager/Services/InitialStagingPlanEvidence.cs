namespace GenericWeb.DeploymentManager.Services;

// A projection of the current attempt's complete initial-staging seal.
// Only expected hashes are reused. The caller must independently verify
// current staging bytes and exact tree before any hosted transfer begins.
internal sealed class InitialStagingPlanEvidence
{
    private readonly Dictionary<string,string> _remaining = new(StringComparer.OrdinalIgnoreCase);

    internal InitialStagingPlanEvidence(IReadOnlyDictionary<string,string> sealedInventory,
        Func<string,bool> excludedFile)
    {
        foreach (var (key, hash) in sealedInventory)
        {
            if (key.StartsWith("D:", StringComparison.Ordinal)) continue;
            if (!key.StartsWith("F:", StringComparison.Ordinal) || key.Length <= 2)
                throw new IOException("Invalid initial staging inventory entry.");
            var relative = key[2..];
            if (excludedFile(relative)) continue;
            if (hash.Length != 64 || !hash.All(Uri.IsHexDigit) || !_remaining.TryAdd(relative, hash))
                throw new IOException("Invalid or duplicate initial staging file evidence: " + relative);
        }
    }

    internal string TakeHash(string relative)
    {
        if (!_remaining.Remove(relative, out var hash))
            throw new IOException("Unexpected or duplicate staged file outside the initial seal: " + relative);
        return hash;
    }

    internal void RequireComplete()
    {
        if (_remaining.Count != 0)
            throw new IOException("Files from the initial staging seal are missing from the transfer plan.");
    }
}
