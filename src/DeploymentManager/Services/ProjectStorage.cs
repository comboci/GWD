using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public static class ProjectStorage
{
    public static string Data(DeploymentProfile p) => string.IsNullOrWhiteSpace(p.PersistentDataRoot)
        ? Path.Combine(p.DeploymentRoot, "Data") : p.PersistentDataRoot;
    public static string ApplicationBase(DeploymentProfile p) => SelectBase(p.ApplicationBackupRoot, p);
    public static string RecoveryBase(DeploymentProfile p) => SelectBase(p.RecoveryBackupRoot, p);
    public static string DatabaseBase(DeploymentProfile p) => SelectBase(p.DatabaseBackupRoot, p);
    private static string SelectBase(string selected, DeploymentProfile p) =>
        string.IsNullOrWhiteSpace(selected) ? p.BackupRoot : selected;

    // Legacy profiles share a backup volume. Compare their separate owned subtrees.
    // Explicit locations reserve the entire selected directory for that purpose.
    internal static IEnumerable<string> BackupLocations(DeploymentProfile p)
    {
        // An unset optional destination has no owned subtree. Never turn a
        // blank legacy base into a relative backup path in the working directory.
        if (!string.IsNullOrWhiteSpace(p.ApplicationBackupRoot))
            yield return p.ApplicationBackupRoot;
        else if (!string.IsNullOrWhiteSpace(p.BackupRoot))
            yield return DeploymentService.ApplicationBackupPath(p);
        if (!string.IsNullOrWhiteSpace(p.RecoveryBackupRoot))
            yield return p.RecoveryBackupRoot;
        else if (!string.IsNullOrWhiteSpace(p.BackupRoot))
        {
            yield return Path.Combine(p.BackupRoot, "GWD-RecoveryPoints");
            yield return Path.Combine(p.BackupRoot, "GWD-RestoreDrills");
        }
        if (!string.IsNullOrWhiteSpace(p.DatabaseBackupRoot))
            yield return p.DatabaseBackupRoot;
        else if (!string.IsNullOrWhiteSpace(p.BackupRoot))
        {
            yield return Path.Combine(p.BackupRoot, "GWD-SQLiteOnlineBackups");
            yield return Path.Combine(p.BackupRoot, "GWD-SQLiteOnlineDrills");
        }
    }

    public static void Validate(DeploymentProfile p)
    {
        if (string.IsNullOrWhiteSpace(p.DeploymentRoot) || string.IsNullOrWhiteSpace(p.DeploymentRepositoryFolder) ||
            string.IsNullOrWhiteSpace(p.WorkspaceRoot))
            throw new IOException("Choose a deployment work root, dependency repository and stable workspace.");
        // Only requested backups require a configured destination. Existing
        // configured paths stay reserved below, even when automatic backup is OFF.
        if (p.CreateBackupBeforeDeployment && string.IsNullOrWhiteSpace(ApplicationBase(p)))
            throw new IOException("Choose an application backup root before enabling application backup.");
        var roots = new List<string>();
        void Reserve(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = DeploymentPathSafety.RequireApplicationDirectory(path);
            foreach (var other in roots)
                if (DeploymentPathSafety.Contains(other, full) || DeploymentPathSafety.Contains(full, other))
                    throw new IOException($"Storage folders overlap: {full} and {other}. Choose separate directories in Project Settings.");
            roots.Add(full);
        }
        Reserve(p.SourceFolder);
        Reserve(p.HostingRoot);
        Reserve(p.DeploymentRepositoryFolder);
        Reserve(p.WorkspaceRoot);
        Reserve(Data(p));
        foreach (var path in BackupLocations(p)) Reserve(path);
        var packages = Path.Combine(p.DeploymentRoot, "BuildPackages");
        var ready = p.ReadyPublishFolder;
        if (!string.IsNullOrWhiteSpace(ready))
        {
            foreach (var root in roots)
            {
                if (!string.IsNullOrWhiteSpace(p.SourceFolder) &&
                    root.Equals(DeploymentPathSafety.Normalize(p.SourceFolder), StringComparison.OrdinalIgnoreCase)) continue;
                DeploymentPathSafety.RequireSeparate(root, ready);
            }
            DeploymentPathSafety.RequireSeparate(Path.Combine(p.DeploymentRoot, "Staging"), ready);
            DeploymentPathSafety.RequireSeparate(Path.Combine(p.DeploymentRoot, "Backups"), ready);
        }
        Reserve(Path.Combine(p.DeploymentRoot, "Staging"));
        Reserve(packages);
        Reserve(Path.Combine(p.DeploymentRoot, "PreviousDeployments"));
        Reserve(Path.Combine(p.DeploymentRoot, "Backups"));
        if (!string.IsNullOrWhiteSpace(p.InstallerCacheFolder))
        {
            var cache = DeploymentPathSafety.RequireApplicationDirectory(p.InstallerCacheFolder);
            var repo = string.IsNullOrWhiteSpace(p.DeploymentRepositoryFolder) ? null : DeploymentPathSafety.Normalize(p.DeploymentRepositoryFolder);
            foreach (var root in roots)
                if (!root.Equals(repo, StringComparison.OrdinalIgnoreCase) || !DeploymentPathSafety.Contains(root, cache))
                    DeploymentPathSafety.RequireSeparate(root, cache);
        }
        foreach (var backup in BackupLocations(p))
            foreach (var path in new[] { p.DatabaseFilePath, p.DatabaseCreationDirectory, p.DataProtectionKeyRingPath, p.InstallerCacheFolder })
                if (!string.IsNullOrWhiteSpace(path)) DeploymentPathSafety.RequireSeparate(backup, path);
    }
}
