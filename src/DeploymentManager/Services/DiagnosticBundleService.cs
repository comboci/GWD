using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public enum DiagnosticExportSection
{
    All,
    CurrentLog,
    DeploymentHistory,
    CrashReports,
    ErrorReports,
    BuildPerformance,
    InternalDiagnostics,
    RuntimeResources,
    CodeQuality
}

public sealed class DiagnosticBundleService
{
    public static string GetSuggestedFileName(DiagnosticExportSection section)
    {
        var suffix = section == DiagnosticExportSection.All ? "Diagnostic-Bundle" : "Diagnostic-" + section;
        return $"GWD-{suffix}-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
    }

    internal static string GetAutomaticFileName(DiagnosticExportSection section)
        => Path.GetFileNameWithoutExtension(GetSuggestedFileName(section)) + "-" + Guid.NewGuid().ToString("N") + ".zip";

    public string Export(string destinationFolder, DeploymentProfile profile, DeploymentHistoryService history, string currentLog)
        => ExportSection(destinationFolder, DiagnosticExportSection.All, profile, history, currentLog, null, null);

    public string ExportSection(string destinationFolder, DiagnosticExportSection section, DeploymentProfile profile, DeploymentHistoryService history, string currentLog, BuildPerformanceTrace? performance, RuntimeMetricsService? runtimeMetrics)
    {
        Directory.CreateDirectory(destinationFolder);
        return ExportSectionToFile(Path.Combine(destinationFolder, GetAutomaticFileName(section)), section, profile, history, currentLog, performance, runtimeMetrics, overwriteDestination: false);
    }

    public string ExportSectionToFile(string destinationFile, DiagnosticExportSection section, DeploymentProfile profile, DeploymentHistoryService history, string currentLog, BuildPerformanceTrace? performance, RuntimeMetricsService? runtimeMetrics, CancellationToken ct = default, IProgress<string>? progress = null, bool overwriteDestination = true)
    {
        ct.ThrowIfCancellationRequested();
        progress?.Report("Preparing diagnostics ZIP...");
        if (string.IsNullOrWhiteSpace(destinationFile)) throw new ArgumentException("A destination file is required.", nameof(destinationFile));
        if (!destinationFile.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) destinationFile += ".zip";
        var destinationFolder = Path.GetDirectoryName(destinationFile);
        if (string.IsNullOrWhiteSpace(destinationFolder)) throw new InvalidOperationException("The diagnostic destination folder could not be resolved.");
        Directory.CreateDirectory(destinationFolder);
        // Write beside the destination so a failed export cannot destroy an existing bundle.
        var temporaryFile = Path.Combine(destinationFolder, ".gwd-diagnostic-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool ownsTemporaryFile = false;
        try
        {
            using (var stream = new FileStream(temporaryFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporaryFile = true;
                using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
                ct.ThrowIfCancellationRequested();
                var appData = new AppDataService();

        if (section is DiagnosticExportSection.All)
        {
            progress?.Report("Collecting runtime information...");
            ct.ThrowIfCancellationRequested();
            AddText(archive, "runtime.json", JsonSerializer.Serialize(new
            {
                Product = "Generic Web Deployment Manager",
                Version = GenericWeb.DeploymentManager.ProductInfo.Version,
                ExportedAt = DateTimeOffset.Now,
                OS = Environment.OSVersion.VersionString,
                Runtime = Environment.Version.ToString(),
                Machine = Environment.MachineName,
                ProcessArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                profile.BuildMode,
                profile.DependencyResolutionMode,
                profile.OfflineBuild,
                profile.TargetMode,
                profile.WorkspaceRoot,
                profile.TargetFrameworkMajor,
                profile.RequiresNode
            }, new JsonSerializerOptions { WriteIndented = true }));
        }

        if (section is DiagnosticExportSection.All or DiagnosticExportSection.DeploymentHistory)
        {
            progress?.Report("Collecting IIS attempt journals...");
            AddDirectoryTextFiles(archive, Path.Combine(appData.Root, "IisAttempts"), "iis-attempts", "*.json", ct);
        }

        if (section is DiagnosticExportSection.All or DiagnosticExportSection.CodeQuality)
        {
            progress?.Report("Collecting Code Quality reports...");
            ct.ThrowIfCancellationRequested();
            var qualityRoot = CodeQualitySession.Store(appData).Root;
            foreach (var build in CodeQualitySession.Store(appData).Read())
            {
                ct.ThrowIfCancellationRequested();
                AddText(archive, "code-quality/" + build.BuildId + ".json", GenericWeb.DeploymentManager.CodeQuality.DiagnosticExport.Json(build));
            }
            if (Directory.Exists(qualityRoot))
                foreach (var file in Directory.EnumerateFiles(qualityRoot, "*.log", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry("code-quality/" + Path.GetRelativePath(qualityRoot, file).Replace('\\', '/'), CompressionLevel.Optimal);
                    using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                    using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(source);
                    string? line;
                    while ((line = reader.ReadLine()) is not null)
                    {
                        ct.ThrowIfCancellationRequested();
                        writer.WriteLine(SecretRedactor.Redact(line));
                    }
                }
        }

        if (section is DiagnosticExportSection.All or DiagnosticExportSection.DeploymentHistory)
        {
            progress?.Report("Collecting deployment history...");
            AddDirectoryTextFiles(archive, history.Root, "history", "*.jsonl", ct);
        }

        if (section is DiagnosticExportSection.All or DiagnosticExportSection.CurrentLog)
        {
            progress?.Report("Collecting current session log...");
            ct.ThrowIfCancellationRequested();
            const string entryName = "logs/current-session.log";
            if (string.IsNullOrWhiteSpace(currentLog))
                AddText(archive, entryName + ".unavailable.txt", "No current session log path was supplied.");
            else
                AddSanitizedFile(archive, currentLog, entryName, ct);
        }

        if (section is DiagnosticExportSection.All or DiagnosticExportSection.CrashReports)
        {
            progress?.Report("Collecting crash reports...");
            AddDirectoryTextFiles(archive, appData.CrashReports, "crash-reports", "*.txt", ct);
        }

        if (section is DiagnosticExportSection.All or DiagnosticExportSection.ErrorReports)
        {
            progress?.Report("Collecting error reports...");
            AddDirectoryTextFiles(archive, appData.ErrorReports, "error-reports", "*.txt", ct);
        }

        if (section is DiagnosticExportSection.All or DiagnosticExportSection.InternalDiagnostics)
        {
            progress?.Report("Collecting internal diagnostics...");
            AddDirectoryTextFiles(archive, appData.InternalDiagnosticsFolder, "internal-diagnostics", "*.log", ct);
        }

        if (section is DiagnosticExportSection.All or DiagnosticExportSection.BuildPerformance)
        {
            progress?.Report("Collecting build performance...");
            ct.ThrowIfCancellationRequested();
            if (performance is not null)
            {
                AddText(archive, "performance/latest-build-performance.json", JsonSerializer.Serialize(performance, new JsonSerializerOptions { WriteIndented = true }));
                AddText(archive, "performance/latest-build-performance.txt", performance.ToPlainText());
            }
            else
                AddText(archive, "performance/README.txt", "No in-memory build performance snapshot is available in this session.");
        }

        if (section is DiagnosticExportSection.All or DiagnosticExportSection.RuntimeResources)
        {
            progress?.Report("Collecting CPU and memory metrics...");
            ct.ThrowIfCancellationRequested();
            if (runtimeMetrics is not null)
            {
                AddText(archive, "runtime-resources/history.json", runtimeMetrics.ToJson());
                AddText(archive, "runtime-resources/history.txt", runtimeMetrics.ToPlainText());
            }
            else AddText(archive, "runtime-resources/README.txt", "No in-memory CPU/memory history is available in this session.");
        }

        if (section is DiagnosticExportSection.All)
        {
            progress?.Report("Collecting dependency and workspace state...");
            ct.ThrowIfCancellationRequested();
            var repository = string.IsNullOrWhiteSpace(profile.DeploymentRepositoryFolder) ? profile.InstallerCacheFolder : profile.DeploymentRepositoryFolder;
            var buildState = Path.Combine(repository, "BuildState");
            AddDirectoryTextFiles(archive, buildState, "fingerprints", "*.json", ct);
            if (Directory.Exists(profile.WorkspaceRoot))
                AddDirectoryTextFiles(archive, profile.WorkspaceRoot, "workspace", ".gwd-workspace-manifest.json", ct);
            AddText(archive, "dependency-state.txt", BuildDependencyState(repository));
        }

        ct.ThrowIfCancellationRequested();
        AddText(archive, "README.txt", $"Diagnostic export generated by {GenericWeb.DeploymentManager.ProductInfo.DisplayVersion}. Scope: {section}. Passwords, tokens, connection strings, and credentials are redacted.");
            }
            // Publish only a completed and still-authorized archive; cancellation
            // never replaces an existing destination or leaves a partial ZIP there.
            progress?.Report("Finalizing diagnostics ZIP...");
            ct.ThrowIfCancellationRequested();
            File.Move(temporaryFile, destinationFile, overwrite: overwriteDestination);
            ownsTemporaryFile = false;
            return destinationFile;
        }
        finally
        {
            try { if (ownsTemporaryFile) File.Delete(temporaryFile); }
            catch (IOException) { /* Retain a failed temporary export for manual cleanup. */ }
            catch (UnauthorizedAccessException) { /* Preserve the original export exception. */ }
        }
    }

    private static string BuildDependencyState(string repository)
    {
        var paths = new[]
        {
            ("Repository", repository),
            ("NuGet packages", Path.Combine(repository, "NuGet", "packages")),
            ("NuGet feed", Path.Combine(repository, "NuGet", "feed")),
            ("npm cache", Path.Combine(repository, "Node", "npm-cache")),
            ("Build state", Path.Combine(repository, "BuildState"))
        };
        return string.Join(Environment.NewLine, paths.Select(x => $"{x.Item1}: {DescribeDirectory(x.Item2)} | {x.Item2}"));
    }

    private static string DescribeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "NOT_CONFIGURED";
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) != 0
                ? "PRESENT"
                : "NOT_A_DIRECTORY";
        }
        catch (FileNotFoundException) { return "MISSING"; }
        catch (DirectoryNotFoundException) { return "MISSING"; }
        catch (IOException) { return "UNAVAILABLE"; }
        catch (UnauthorizedAccessException) { return "UNAVAILABLE"; }
        catch (System.Security.SecurityException) { return "UNAVAILABLE"; }
        catch (ArgumentException) { return "INVALID_PATH"; }
        catch (NotSupportedException) { return "INVALID_PATH"; }
    }

    private static void AddDirectoryTextFiles(ZipArchive archive, string root, string targetRoot, string pattern, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            AddSanitizedFile(archive, file, targetRoot + "/" + relative, ct);
        }
    }

    private static void AddSanitizedFile(ZipArchive archive, string source, string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (name.StartsWith("history/", StringComparison.Ordinal) && name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            // Keep structured redaction record-by-record. If a history read or
            // archive write fails, fail the entire temporary export rather than
            // publish a partial history as a complete entry.
            AddHistoryFile(archive, source, name, ct);
            return;
        }
        string contents;
        try
        {
            using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            contents = reader.ReadToEnd();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            InternalDiagnostics.Record(ex, "Diagnostic export file: " + source);
            AddText(archive, name + ".unavailable.txt", ex.Message);
            return;
        }

        ct.ThrowIfCancellationRequested();
        // Keep full-text redaction. An output failure must abort the temporary
        // archive rather than be mistaken for an unreadable source file.
        AddText(archive, name, contents);
    }

    private static void AddHistoryFile(ZipArchive archive, string source, string name, CancellationToken ct)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        // ZipArchive in Create mode permits only one open entry. Spool only
        // already-redacted rejected lines to a delete-on-close temporary file.
        var spoolPath = Path.Combine(Path.GetTempPath(), "gwd-history-" + Guid.NewGuid().ToString("N") + ".tmp");
        using var spool = new FileStream(spoolPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            16 * 1024, FileOptions.DeleteOnClose);
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using (var valid = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
        using (var rejected = new StreamWriter(spool, new UTF8Encoding(false), 16 * 1024, leaveOpen: true))
        {
            int lineNumber = 0;
            while (reader.ReadLine() is string line)
            {
                ct.ThrowIfCancellationRequested();
                lineNumber++;
                if (string.IsNullOrWhiteSpace(line)) continue;
                string serialized;
                try
                {
                    var record = DeploymentHistoryService.ReadHistoryRecord(line);
                    serialized = DeploymentHistoryService.SerializeRedactedRecord(record);
                }
                catch (JsonException)
                {
                    rejected.WriteLine("Invalid history line " + lineNumber + ": " + SecretRedactor.Redact(line));
                    continue;
                }
                valid.WriteLine(serialized);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (spool.Length > 0)
        {
            spool.Position = 0;
            var rejectedEntry = archive.CreateEntry(name + ".rejected.txt", CompressionLevel.Optimal);
            using var output = rejectedEntry.Open();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = spool.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
            }
        }
    }

    private static void AddText(ZipArchive archive, string name, string text)
    {
        AddAlreadyRedactedText(archive, name, SecretRedactor.Redact(text));
    }

    private static void AddAlreadyRedactedText(ZipArchive archive, string name, string text)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

}
