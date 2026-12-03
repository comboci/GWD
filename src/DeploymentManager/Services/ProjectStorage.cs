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
        if (string.IsNullOrWhiteSpace(p.ApplicationBackupRoot))
            yield return DeploymentService.ApplicationBackupPath(p);
        else yield return p.ApplicationBackupRoot;
        if (string.IsNullOrWhiteSpace(p.RecoveryBackupRoot))
        {
            yield return Path.Combine(p.BackupRoot, "GWD-RecoveryPoints");
            yield return Path.Combine(p.BackupRoot, "GWD-RestoreDrills");
        }
        else yield return p.RecoveryBackupRoot;
        if (string.IsNullOrWhiteSpace(p.DatabaseBackupRoot))
        {
            yield return Path.Combine(p.BackupRoot, "GWD-SQLiteOnlineBackups");
            yield return Path.Combine(p.BackupRoot, "GWD-SQLiteOnlineDrills");
        }
        else yield return p.DatabaseBackupRoot;
    }

    public static void Validate(DeploymentProfile p)
    {
        if (string.IsNullOrWhiteSpace(p.DeploymentRoot) || string.IsNullOrWhiteSpace(p.DeploymentRepositoryFolder) ||
            string.IsNullOrWhiteSpace(p.WorkspaceRoot))
            throw new IOException("Choose a deployment work root, dependency repository and stable workspace.");
        if (new[] { ApplicationBase(p), RecoveryBase(p), DatabaseBase(p) }.Any(string.IsNullOrWhiteSpace))
            throw new IOException("Choose a backup root for each category or supply the legacy backup base.");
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
