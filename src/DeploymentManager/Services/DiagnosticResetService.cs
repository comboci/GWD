using System.Diagnostics;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed record DiagnosticResetResult(int RemovedFiles, long RemovedBytes, IReadOnlyList<string> Failures)
{
    public bool Complete => Failures.Count == 0;
}

/// <summary>Clear GWD-owned diagnostic stores only. Deployment journals are
/// operational recovery evidence, not disposable diagnostics.</summary>
public static class DiagnosticResetService
{
    internal static void RequireNoOtherManagerProcesses()
    {
        using var current = Process.GetCurrentProcess();
        static string NormalizeName(string name) => name.Replace(".", "").Replace("-", "").Replace("_", "");
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == current.Id) continue;
                try
                {
                    var name = NormalizeName(process.ProcessName);
                    if (name.StartsWith("GenericWebDeploymentManager", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("DeploymentManager", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("DeploymentManagerV", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals(NormalizeName(current.ProcessName), StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Close the other GWD/CLI process before clearing shared diagnostics.");
                }
                catch (InvalidOperationException) { } // Process exited while enumerating.
            }
        }
    }

    public static DiagnosticResetResult Reset(AppDataService data, DeploymentHistoryService history,
        LogService log, DeploymentProfile profile, Action onRotated)
    {
        // Explicit allowlist. Do not enumerate the AppData root, projects,
        // workspace, deployment folders, repository, backups, or IisAttempts.
        var roots = new[]
        {
            data.Logs, data.ErrorReports, data.CrashReports, data.InternalDiagnosticsFolder,
            Path.Combine(data.Root, "CodeQuality"), history.Root
        }.Select(DeploymentPathSafety.RequireApplicationDirectory).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        // Refuse an unusual profile that places operational data inside a
        // diagnostic store. Include saved project profiles and global paths.
        IEnumerable<string?> ProtectedPaths(DeploymentProfile p) =>
            [p.SourceFolder, p.ReadyPublishFolder, p.HostingRoot, p.DeploymentRoot, p.BackupRoot,
             p.PersistentDataRoot, p.RecoveryBackupRoot, p.DatabaseBackupRoot, p.ApplicationBackupRoot,
             p.WorkspaceRoot, p.DeploymentRepositoryFolder, p.InstallerCacheFolder, p.DataProtectionKeyRingPath,
             p.DatabaseFilePath, p.DatabaseCreationDirectory, p.PortfolioAssetRoot];
        // A destructive diagnostic reset must not use the UI's filtered profile list.
        var savedProfiles = new RecentProjectStore(data).ReadDiagnosticProtectionProfiles();
        var protectedPaths = new[]
        {
            data.SettingsFile, data.StateFile, data.Projects, data.Cache,
            data.LegacyProjects, data.Profiles, Path.Combine(data.Root,"ProfileArchive"), Path.Combine(data.Root,"ProfileUsage"),
            Path.Combine(data.Root, "IisAttempts"),
            data.GetDeploymentRepositoryFolder(), data.GetWorkspaceRoot(), data.GetManagerReleaseRoot()
        }.Concat(ProtectedPaths(profile)).Concat(savedProfiles.SelectMany(ProtectedPaths))
         .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (var root in roots)
            foreach (var path in protectedPaths)
                DeploymentPathSafety.RequireSeparate(root, path!);

        var freshLog = DeploymentPathSafety.Normalize(log.RotateForDiagnosticReset(onRotated));
        var failures = new List<string>();
        int removed = 0;
        long bytes = 0;

        void ClearRoot(string root)
        {
            try
            {
                var files = new List<string>();
                var directories = new List<string>();
                void Inspect(string directory)
                {
                    var safe = DeploymentPathSafety.Normalize(directory);
                    if (!DeploymentPathSafety.Contains(root, safe)) throw new IOException("Diagnostic path escaped its approved root.");
                    foreach (var entry in Directory.EnumerateFileSystemEntries(safe))
                    {
                        var path = DeploymentPathSafety.Normalize(entry);
                        if (!DeploymentPathSafety.Contains(root, path)) throw new IOException("Diagnostic entry escaped its approved root.");
                        var attrs = File.GetAttributes(path);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("Linked diagnostic entry was not traversed: " + path);
                        if ((attrs & FileAttributes.Directory) != 0)
                        {
                            Inspect(path);
                            directories.Add(path);
                        }
                        else
                        {
                            // Even misplaced recovery markers must never be treated as logs.
                            var name = Path.GetFileName(path);
                            if (name.Equals(".deployment-incomplete", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals(".deployment-success", StringComparison.OrdinalIgnoreCase) ||
                                name.EndsWith(".unresolved", StringComparison.OrdinalIgnoreCase) ||
                                name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                                throw new IOException("Recovery/lock evidence found in diagnostic store: " + path);
                            if (!string.Equals(path, freshLog, StringComparison.OrdinalIgnoreCase)) files.Add(path);
                        }
                    }
                }

                try
                {
                    var attrs = File.GetAttributes(root);
                    if ((attrs & FileAttributes.Directory) == 0 || (attrs & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Diagnostic root is not a plain directory.");
                }
                catch (FileNotFoundException) { return; }
                catch (DirectoryNotFoundException) { return; }

                // Inspect the entire store before removing anything from it.
                Inspect(root);
                foreach (var path in files)
                {
                    try
                    {
                        var safe = DeploymentPathSafety.Normalize(path);
                        if (!DeploymentPathSafety.Contains(root, safe) ||
                            string.Equals(safe, freshLog, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("Unexpected diagnostic file identity.");
                        var info = new FileInfo(safe);
                        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                            throw new IOException("Diagnostic file changed to a directory/link.");
                        var length = info.Length;
                        File.Delete(safe);
                        removed++;
                        bytes += length;
                    }
                    catch (FileNotFoundException) { } // Already removed.
                    catch (DirectoryNotFoundException) { }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { failures.Add(SecretRedactor.Redact(path + ": " + ex.Message)); }
                }

                // Post-order, nonrecursive deletion of empty diagnostic subfolders
                // only. A concurrently created new log is never recursively erased.
                foreach (var directory in directories)
                {
                    try
                    {
                        var safe = DeploymentPathSafety.Normalize(directory);
                        if (!DeploymentPathSafety.Contains(root, safe)) throw new IOException("Unexpected diagnostic directory identity.");
                        if (Directory.Exists(safe) && !Directory.EnumerateFileSystemEntries(safe).Any())
                            Directory.Delete(safe, recursive: false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    { failures.Add(SecretRedactor.Redact(directory + ": " + ex.Message)); }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { failures.Add(SecretRedactor.Redact(root + ": " + ex.Message)); }
        }

        foreach (var root in roots)
        {
            if (string.Equals(root, history.Root, StringComparison.OrdinalIgnoreCase))
                history.ClearDiagnosticHistory(() => ClearRoot(root));
            else if (string.Equals(root, data.InternalDiagnosticsFolder, StringComparison.OrdinalIgnoreCase))
                InternalDiagnostics.ClearStoredLogs(() => ClearRoot(root));
            else ClearRoot(root);
        }
        return new(removed, bytes, failures.ToArray());
    }
}
