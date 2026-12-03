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

    private static bool IsSeparateWorkspaceInRepository(string repository, string workspace)
    {
        if (string.Equals(repository, workspace, StringComparison.OrdinalIgnoreCase) ||
            !DeploymentPathSafety.Contains(repository, workspace)) return false;
        var first = Path.GetRelativePath(repository, workspace).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        // Keep in sync with AppDataService repository layout and build/dependency cache writers.
        if (new[] { "NuGet", "DotNet", "Node", "Tools", "Installers", "Cache", "Scripts", "Config", "Projects", "BuildState" }
            .Contains(first, StringComparer.OrdinalIgnoreCase)) return false;
        return !first.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            !first.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) &&
            !first.StartsWith(".gwd-download-", StringComparison.OrdinalIgnoreCase);
    }

    public static void Validate(DeploymentProfile p)
    {
        if (string.IsNullOrWhiteSpace(p.DeploymentRoot) || string.IsNullOrWhiteSpace(p.DeploymentRepositoryFolder))
            throw new IOException("Choose a deployment work root and dependency repository.");
        // A workspace is required by the workspace lease only when synchronization is actually selected.
        // Only requested backups require a configured destination. Existing
        // configured paths stay reserved below, even when automatic backup is OFF.
        if (p.BuildMode != "Fast Local Test" && p.CreateBackupBeforeDeployment && string.IsNullOrWhiteSpace(ApplicationBase(p)))
            throw new IOException("Choose an application backup root before enabling application backup.");
        var roots = new List<(string Role, string Path)>();
        void Reserve(string path, string role)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var full = DeploymentPathSafety.RequireApplicationDirectory(path);
            foreach (var other in roots)
            {
                if (!DeploymentPathSafety.Contains(other.Path, full) && !DeploymentPathSafety.Contains(full, other.Path)) continue;
                // The repository is a container for independent owned cache subtrees.
                // A dedicated workspace below it is allowed only outside all reserved cache folders.
                if (role == "Stable workspace" && other.Role == "Dependency repository" &&
                    IsSeparateWorkspaceInRepository(other.Path, full)) continue;
                throw new IOException($"Storage folders overlap: {role} ({full}) and {other.Role} ({other.Path}). Choose separate directories in Project Settings.");
            }
            roots.Add((role, full));
        }
        Reserve(p.SourceFolder, "Source");
        Reserve(p.HostingRoot, "Hosting");
        Reserve(p.DeploymentRepositoryFolder, "Dependency repository");
        Reserve(p.WorkspaceRoot, "Stable workspace");
        Reserve(Data(p), "Persistent data");
        foreach (var path in BackupLocations(p)) Reserve(path, "Backup storage");
        var packages = Path.Combine(p.DeploymentRoot, "BuildPackages");
        var ready = p.ReadyPublishFolder;
        if (!string.IsNullOrWhiteSpace(ready))
        {
            foreach (var root in roots)
            {
                if (root.Role == "Source") continue;
                DeploymentPathSafety.RequireSeparate(root.Path, ready);
            }
            DeploymentPathSafety.RequireSeparate(Path.Combine(p.DeploymentRoot, "Staging"), ready);
            DeploymentPathSafety.RequireSeparate(Path.Combine(p.DeploymentRoot, "Backups"), ready);
        }
        Reserve(Path.Combine(p.DeploymentRoot, "Staging"), "Staging");
        Reserve(packages, "Build packages");
        Reserve(Path.Combine(p.DeploymentRoot, "PreviousDeployments"), "Previous deployments");
        Reserve(Path.Combine(p.DeploymentRoot, "Backups"), "Deployment backups");
        if (!string.IsNullOrWhiteSpace(p.InstallerCacheFolder))
        {
            var cache = DeploymentPathSafety.RequireApplicationDirectory(p.InstallerCacheFolder);
            var repo = string.IsNullOrWhiteSpace(p.DeploymentRepositoryFolder) ? null : DeploymentPathSafety.Normalize(p.DeploymentRepositoryFolder);
            foreach (var root in roots)
            {
                if (root.Role == "Dependency repository" && DeploymentPathSafety.Contains(root.Path, cache)) continue;
                // Legacy installer cache at the repository root writes named top-level installer files,
                // not workspace subdirectories; the dedicated-workspace predicate excludes those names.
                if (root.Role == "Stable workspace" && string.Equals(cache, repo, StringComparison.OrdinalIgnoreCase) &&
                    IsSeparateWorkspaceInRepository(cache, root.Path)) continue;
                DeploymentPathSafety.RequireSeparate(root.Path, cache);
            }
        }
        foreach (var backup in BackupLocations(p))
            foreach (var path in new[] { p.DatabaseFilePath, p.DatabaseCreationDirectory, p.DataProtectionKeyRingPath, p.InstallerCacheFolder })
                if (!string.IsNullOrWhiteSpace(path)) DeploymentPathSafety.RequireSeparate(backup, path);
    }
}
