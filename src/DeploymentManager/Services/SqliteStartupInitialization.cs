using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Optional, application-declared SQLite startup contract. GWD never executes
// application code as administrator and never constructs a database/schema.
// The application consumes a single-use authorization under its runtime identity.
internal static class SqliteStartupInitialization
{
    internal const string Mode = "GwdStartupOnceV1";
    internal const string MarkerSuffix = ".gwd-initialize";
    internal const string MarkerContents = "GWD-SQLITE-INITIALIZE-V1\n";

    internal static string SourceFolder(DeploymentProfile profile) =>
        profile.BuildMode == "Prepared IIS Publish" ? profile.ReadyPublishFolder : profile.SourceFolder;

    private sealed record Declaration(string RelativeFile,string? HealthPath);

    internal static string? ReadRelativeFile(string folder,DeploymentProfile profile) => Read(folder,profile)?.RelativeFile;
    internal static string? ReadHealthPath(string folder,DeploymentProfile profile) => Read(folder,profile)?.HealthPath;

    private static Declaration? Read(string folder, DeploymentProfile profile)
    {
        if (profile.DatabaseMode != DatabaseContract.Local || profile.DatabaseProvider != "SQLite" ||
            string.IsNullOrWhiteSpace(folder)) return null;
        var manifest = Path.Combine(folder, "deployment.manifest.json");
        if (!SourceMetadata.OptionalFile(manifest)) return null;
        using var doc = JsonDocument.Parse(SourceMetadata.ReadText(manifest, 2 * 1024 * 1024),
            new JsonDocumentOptions { MaxDepth = 32 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("database", out var database) ||
            database.ValueKind != JsonValueKind.Object || !database.TryGetProperty("initialization", out var init))
            return null;
        if (!root.TryGetProperty("schemaVersion", out var schema) || !schema.TryGetInt32(out var n) || n != 1 ||
            init.ValueKind != JsonValueKind.Object || !init.TryGetProperty("mode", out var mode) ||
            mode.ValueKind != JsonValueKind.String || mode.GetString() != Mode ||
            !database.TryGetProperty("provider", out var provider) || provider.ValueKind != JsonValueKind.String ||
            !string.Equals(provider.GetString(), "SQLite", StringComparison.OrdinalIgnoreCase) ||
            !database.TryGetProperty("connectionStringName", out var key) || key.ValueKind != JsonValueKind.String ||
            !string.Equals(key.GetString(), profile.ConnectionStringName, StringComparison.OrdinalIgnoreCase) ||
            !init.TryGetProperty("relativeFile", out var relative) || relative.ValueKind != JsonValueKind.String)
            throw new IOException("Invalid or incompatible SQLite startup initialization declaration.");
        var file = relative.GetString()!.Replace('\\', '/');
        if (file.Split('/').Any(s => s is "" or "." or "..") || file.IndexOfAny([':', '*', '?']) >= 0)
            throw new IOException("SQLite startup initialization requires a literal relative database file path.");
        string? healthPath=null;
        if(init.TryGetProperty("healthPath",out var health))
        {
            if(health.ValueKind!=JsonValueKind.String)throw new IOException("Invalid declared SQLite health path.");
            healthPath=health.GetString()!;
            if(!healthPath.StartsWith('/')||healthPath.StartsWith("//",StringComparison.Ordinal)||
               healthPath.IndexOfAny(['\\','?','#','\r','\n'])>=0||
               healthPath.Split('/').Any(s=>s is "." or ".."))
                throw new IOException("SQLite startup health path must be a local absolute HTTP path.");
        }
        return new(file,healthPath);
    }

    internal static void RequireHealthPath(DeploymentProfile profile,string? expected)
    {
        if(expected is not null&&!string.Equals(profile.HealthPath,expected,StringComparison.Ordinal))
            throw new IOException("Select the declared application Health path in IIS settings: "+expected);
    }

    internal static void VerifyConsumed(string file)
    {
        var marker=DeploymentPathSafety.Normalize(file+MarkerSuffix);
        try
        {
            _=File.GetAttributes(marker);
            throw new IOException("The application did not consume the one-time SQLite startup authorization.");
        }
        catch(FileNotFoundException){}
        var claimed=DeploymentPathSafety.Normalize(marker+".claimed");
        if(!SourceMetadata.OptionalFile(claimed)||
           SourceMetadata.ReadText(claimed,1024)!=MarkerContents)
            throw new IOException("The application did not retain the required SQLite initialization claim.");
    }

    internal static string ExpectedFile(DeploymentProfile profile, string relative) =>
        DeploymentPathSafety.RelativeFile(DeploymentPathSafety.RequireExclusiveLocalTarget(ProjectStorage.Data(profile)), relative);

    // A migrated database may live under a different persistent root. Accept it
    // only if the entire declared relative path matches, including its filename.
    internal static string RootForExistingFile(string file, string relative)
    {
        var full = DeploymentPathSafety.Normalize(file);
        var root = full;
        foreach (var part in relative.Split('/'))
            root = Path.GetDirectoryName(root) ?? throw new IOException("The selected file does not match " + relative);
        root = DeploymentPathSafety.RequireExclusiveLocalTarget(root);
        if (!string.Equals(full, DeploymentPathSafety.RelativeFile(root, relative), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Place the migrated database at its declared path under the persistent data folder: " + relative);
        return root;
    }

    // Inspection is read-only and permits missing directories in an otherwise
    // unused tree. Only Authorize may create them for a verified fresh target.
    internal static void ValidatePlacement(DeploymentProfile profile, string file, string relative)
    {
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(ProjectStorage.Data(profile));
        var expected = DeploymentPathSafety.RelativeFile(root, relative);
        if (!string.Equals(expected, DeploymentPathSafety.Normalize(file), StringComparison.OrdinalIgnoreCase))
            throw new IOException("SQLite path must match the declared file under Project Settings / Persistent data: " + expected);
        if (SourceMetadata.OptionalFile(file)) return;
        var parent = Path.GetDirectoryName(expected)!;
        var current = root;
        while (true)
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("Expected a plain directory at " + current);
            if (string.Equals(current, parent, StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.EnumerateFileSystemEntries(parent).Any())
                    throw new IOException("Database missing beside existing data or initialization records. Restore or select the previous database.");
                return;
            }
            var part = Path.GetRelativePath(current, parent).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            var next = DeploymentPathSafety.Normalize(Path.Combine(current, part));
            if (Directory.EnumerateFileSystemEntries(current).Any(item =>
                !string.Equals(DeploymentPathSafety.Normalize(item), next, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Database missing in a previously used persistent data root. Restore or select the previous database.");
            current = next;
        }
    }

    // The caller must prove a newly created exclusive IIS site/pool in the
    // current attempt before authorizing. The marker is never reissued for
    // an existing site or a missing database following a failed/retried start.
    internal static void Authorize(DeploymentProfile profile, string file, string relative, bool freshTarget)
    {
        if (!freshTarget || profile.DatabaseCreationPolicy != "Application initializes")
            throw new IOException("Missing SQLite database: one-time initialization requires explicit consent and a newly created IIS target. Use the application's reviewed initializer for recovery; no database was created.");
        ValidatePlacement(profile, file, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        ValidatePlacement(profile, file, relative);
        if (SourceMetadata.OptionalFile(file)) throw new IOException("SQLite database appeared before authorization; no initialization marker was written.");
        var marker = DeploymentPathSafety.Normalize(file + MarkerSuffix);
        using var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(MarkerContents));
        stream.Flush(true);
    }
}
