namespace GenericWeb.DeploymentManager.Services;

// Replacing an existing database is deliberately narrower than restore-as-new.
// Exact catalog name, family and file identity/layout must agree. Original paths
// embedded in a backup are never used as restore destinations.
internal static class SqlUtilityRestoreLayout
{
    internal sealed record MediaFile(long Id, string Logical, string Kind, long Bytes);
    internal sealed record CurrentFile(int Id, string Logical, string Kind, string Path, long Bytes);

    internal static CurrentFile[] Match(string selectedName, Guid selectedFamily, string mediaName, Guid mediaFamily,
        IReadOnlyList<MediaFile> media, IReadOnlyList<CurrentFile> current)
    {
        if (selectedFamily == Guid.Empty || selectedFamily != mediaFamily ||
            !string.Equals(selectedName, mediaName, StringComparison.Ordinal))
            throw new IOException("Backup must belong to the exact selected database name and family.");
        if (media.Count == 0 || media.Count != current.Count ||
            media.Select(f => f.Id).Distinct().Count() != media.Count ||
            current.Select(f => f.Id).Distinct().Count() != current.Count ||
            current.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != current.Count)
            throw new IOException("Existing restore requires an exact, unambiguous file layout.");
        return media.Select(m =>
        {
            var match = current.SingleOrDefault(f => f.Id == m.Id && f.Logical == m.Logical &&
                (f.Kind == "ROWS" && m.Kind == "D" || f.Kind == "LOG" && m.Kind == "L"));
            if (match is null || match.Bytes <= 0 || m.Bytes <= 0 || string.IsNullOrWhiteSpace(match.Path))
                throw new IOException("Backup file IDs, logical names or data/log types differ from the selected database.");
            return match;
        }).ToArray();
    }
}
