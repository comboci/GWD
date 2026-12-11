internal static class BackupSelection
{
    // Enumeration already supplies newest-first order for the legacy "latest"
    // option. A named restore must instead resolve to one distinct directory.
    internal static (string? Path, bool Ambiguous) Select(IEnumerable<string> candidates, string requested)
    {
        if (requested.Equals("latest", StringComparison.OrdinalIgnoreCase))
            return (candidates.FirstOrDefault(), false);

        string? match = null;
        string? identity = null;
        foreach (var candidate in candidates)
        {
            if (!System.IO.Path.GetFileName(candidate).Equals(requested, StringComparison.OrdinalIgnoreCase))
                continue;
            var normalized = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(candidate));
            if (identity is not null && !identity.Equals(normalized, StringComparison.OrdinalIgnoreCase))
                return (null, true);
            match ??= candidate;
            identity = normalized;
        }
        return (match, false);
    }
}
