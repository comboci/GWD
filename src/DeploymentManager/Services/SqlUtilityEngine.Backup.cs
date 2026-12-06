using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

internal static partial class SqlUtilityEngine
{
    internal sealed record CatalogStamp(int Id, DateTime Created, Guid Guid, Guid FamilyGuid, string State, bool Snapshot);
    internal sealed record BackupMedia(string Database, string SourceServer, Guid BackupSetId, Guid BindingId, Guid FamilyGuid,
        DateTime Finished, bool CopyOnly, BackupMediaFile[] Files);
    internal sealed record BackupMediaFile(long Id, string LogicalName, string OriginalPath, string Kind, long Bytes);
    internal sealed record RestoreFile(BackupMediaFile Source, string Destination);
    internal sealed record BackupReceipt(string Path, string Database, Guid BackupSetId, long Bytes, string Sha256, string? CleanupWarning);
    internal sealed record MediaVerification(string Database, string SourceServer, Guid BackupSetId, DateTime Finished,
        int FileCount, string Sha256, string? CleanupWarning);

    // Utility file operations are local only. A typed local alias alone is
    // insufficient: confirm the actual connected instance and physical host.
    private static async Task<SqlConnection> OpenLocalAdminAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server, CancellationToken ct)
    {
        var instance = SqlServerService.LocalSaRecoveryInstance(spec.Server);
        if (instance is null || !server.Machine.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Backup/archive/restore file workflows require a verified literal local SQL instance.");
        var connection = await OpenVerifiedAsync(spec, server, "master", ct);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 15;
            cmd.CommandText = """
SELECT COALESCE(CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName')),N'MSSQLSERVER'),
CONVERT(int,SERVERPROPERTY('IsClustered')),IS_SRVROLEMEMBER('sysadmin'),
CONVERT(nvarchar(128),SERVERPROPERTY('ComputerNamePhysicalNetBIOS'));
""";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct) || !reader.GetString(0).Equals(instance, StringComparison.OrdinalIgnoreCase) ||
                reader.IsDBNull(1) || reader.GetInt32(1) != 0 || reader.IsDBNull(2) || reader.GetInt32(2) != 1 ||
                reader.IsDBNull(3) || !reader.GetString(3).Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The exact local, nonclustered SQL instance and sysadmin permission could not be established.");
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static async Task<CatalogStamp?> CatalogAsync(SqlConnection connection, string database, CancellationToken ct, SqlTransaction? transaction = null)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandTimeout = 15;
        cmd.CommandText = """
SELECT d.database_id,d.create_date,r.database_guid,r.family_guid,d.state_desc,
CASE WHEN d.source_database_id IS NULL THEN CAST(0 AS bit) ELSE CAST(1 AS bit) END
FROM sys.databases d LEFT JOIN sys.database_recovery_status r ON d.database_id=r.database_id
WHERE d.name=@db;
""";
        cmd.Parameters.Add("@db", SqlDbType.NVarChar, 128).Value = database;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetInt32(0), reader.GetDateTime(1), reader.IsDBNull(2) ? Guid.Empty : reader.GetGuid(2),
            reader.IsDBNull(3) ? Guid.Empty : reader.GetGuid(3), reader.GetString(4), reader.GetBoolean(5));
    }

    private static async Task<CatalogStamp> RequireBackupCatalogAsync(SqlConnection connection, SqlUtilityDatabase selected, CancellationToken ct)
    {
        var stamp = await CatalogAsync(connection, selected.Name, ct);
        if (selected.Id <= 4 || stamp is null || stamp.Id != selected.Id || stamp.Created != selected.Created ||
            stamp.Guid == Guid.Empty || stamp.FamilyGuid == Guid.Empty || stamp.State != "ONLINE" || stamp.Snapshot)
            throw new IOException("Selected user database identity, online state or recovery GUID changed. Refresh database inventory.");
        return stamp;
    }

    private static string RequireSqlDirectory(string path)
    {
        var directory = DeploymentPathSafety.RequireExclusiveLocalTarget(path);
        if (!Directory.Exists(directory)) throw new IOException("Choose an existing local directory accessible to the SQL Server service account.");
        var volume = Path.GetPathRoot(directory)!;
        if (DeploymentPathSafety.Contains(Path.Combine(volume, "inetpub"), directory))
            throw new IOException("SQL backup and database files must not be stored in IIS content/infrastructure.");
        return directory;
    }

    private static string RequireNewMediaPath(string path)
    {
        var full = DeploymentPathSafety.RequireExclusiveLocalTarget(path);
        _ = RequireSqlDirectory(Path.GetDirectoryName(full)!);
        if (Path.GetExtension(full).ToLowerInvariant() is not (".bak" or ".zip"))
            throw new IOException("Choose a new .bak or .zip output file.");
        RequireAbsentPath(full);
        return full;
    }

    private static void RequireAbsentPath(string path)
    {
        DeploymentPathSafety.Normalize(path);
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new IOException("Destination already exists; no overwrite is authorized: " + path);
    }

    private static string CreateOwnedWorkspace(string parent)
    {
        var root = RequireSqlDirectory(parent);
        var path = Path.Combine(root, ".gwd-sql-" + Guid.NewGuid().ToString("N"));
        RequireAbsentPath(path);
        Directory.CreateDirectory(path);
        return DeploymentPathSafety.RequireExclusiveLocalTarget(path);
    }

    private static string? CleanupWorkspace(string path, params string[] ownedNames)
    {
        try
        {
            var root = DeploymentPathSafety.RequireExclusiveLocalTarget(path);
            foreach (var name in ownedNames)
            {
                var file = DeploymentPathSafety.RelativeFile(root, name);
                // Only operation-owned literal names, never recursive deletion.
                if (File.Exists(file)) File.Delete(file);
            }
            Directory.Delete(root, recursive: false);
            return null;
        }
        catch (Exception ex) { return "Temporary SQL workspace retained: " + path + ". " + SecretRedactor.Redact(ex.Message); }
    }

    private static FileStream OpenMediaRead(string path)
        => new(DeploymentPathSafety.RequireExclusiveLocalTarget(path), FileMode.Open, FileAccess.Read,
            FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async Task<string> MediaHashAsync(Stream stream, CancellationToken ct)
    {
        if (!stream.CanSeek || stream.Length is <= 0 or > SqlUtilityBackupArchive.MaxMediaBytes)
            throw new IOException("Backup media is empty or exceeds the supported 128 GiB limit.");
        stream.Position = 0;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        stream.Position = 0;
        return hash;
    }

    private static SqlCommand MediaCommand(SqlConnection connection, string text, string path)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 7200;
        cmd.CommandText = text;
        cmd.Parameters.Add("@media", SqlDbType.NVarChar, 4000).Value = path;
        return cmd;
    }

    private static async Task<BackupMedia> ReadMediaAsync(SqlConnection connection, string path, CancellationToken ct)
    {
        // Only a single-disk, single full backup set with SQL checksums is
        // admitted. Differential/log chains and multi-device media are separate.
        await using (var label = MediaCommand(connection, "RESTORE LABELONLY FROM DISK=@media;", path))
        await using (var reader = await label.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct) || Convert.ToInt32(reader["FamilyCount"], CultureInfo.InvariantCulture) != 1 ||
                await reader.ReadAsync(ct))
                throw new IOException("Only single-device native SQL backup media is supported.");
        }

        string database, sourceServer;
        Guid id, bindingId, familyGuid;
        DateTime finished;
        bool copyOnly;
        await using (var header = MediaCommand(connection, "RESTORE HEADERONLY FROM DISK=@media;", path))
        await using (var reader = await header.ExecuteReaderAsync(ct))
        {
            if (!await reader.ReadAsync(ct) || Convert.ToInt32(reader["Position"], CultureInfo.InvariantCulture) != 1 ||
                Convert.ToInt32(reader["BackupType"], CultureInfo.InvariantCulture) != 1 ||
                reader["HasBackupChecksums"] is not true || reader["IsDamaged"] is not false ||
                reader["IsSnapshot"] is not false || reader["EncryptorThumbprint"] is not DBNull ||
                reader["BindingID"] is not Guid binding || binding == Guid.Empty ||
                reader["FamilyGUID"] is not Guid family || family == Guid.Empty ||
                reader["BackupSetGUID"] is not Guid guid || guid == Guid.Empty ||
                reader["BackupFinishDate"] is not DateTime end)
                throw new IOException("Media must contain one completed, undamaged full SQL backup with checksums.");
            database = Convert.ToString(reader["DatabaseName"], CultureInfo.InvariantCulture) ?? "";
            sourceServer = Convert.ToString(reader["ServerName"], CultureInfo.InvariantCulture) ?? "";
            id = guid; bindingId = binding; familyGuid = family; finished = end; copyOnly = reader["IsCopyOnly"] is true;
            if (string.IsNullOrWhiteSpace(database) || string.IsNullOrWhiteSpace(sourceServer) ||
                new[] { "master", "model", "msdb", "tempdb", "distribution" }.Contains(database, StringComparer.OrdinalIgnoreCase) ||
                await reader.ReadAsync(ct))
                throw new IOException("Multiple or incomplete backup sets are not supported.");
        }

        var files = new List<BackupMediaFile>();
        await using (var filelist = MediaCommand(connection, "RESTORE FILELISTONLY FROM DISK=@media WITH FILE=1;", path))
        await using (var reader = await filelist.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var kind = Convert.ToString(reader["Type"], CultureInfo.InvariantCulture) ?? "";
                if (kind is not ("D" or "L") || reader["IsPresent"] is not true || reader["TDEThumbprint"] is not DBNull)
                    throw new IOException("FILESTREAM, special file groups, missing files and TDE-encrypted media are not qualified for this workflow.");
                var bytes = Convert.ToInt64(reader["Size"], CultureInfo.InvariantCulture);
                var fileId = Convert.ToInt64(reader["FileId"], CultureInfo.InvariantCulture);
                var logical = Convert.ToString(reader["LogicalName"], CultureInfo.InvariantCulture) ?? "";
                var physical = Convert.ToString(reader["PhysicalName"], CultureInfo.InvariantCulture) ?? "";
                if (bytes <= 0 || fileId <= 0 || string.IsNullOrWhiteSpace(logical) || string.IsNullOrWhiteSpace(physical) || files.Count >= 128)
                    throw new IOException("SQL backup file inventory is incomplete or exceeds the supported limit.");
                files.Add(new(fileId, logical, physical, kind, bytes));
            }
        }
        if (!files.Any(x => x.Kind == "D" && x.Id == 1) || !files.Any(x => x.Kind == "L") ||
            files.Select(x => x.Id).Distinct().Count() != files.Count ||
            files.Select(x => x.LogicalName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new IOException("SQL media file identities are ambiguous.");
        return new(database, sourceServer, id, bindingId, familyGuid, finished, copyOnly, files.OrderBy(x => x.Id).ToArray());
    }

    private static string Literal(string value) => "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    private static string MoveOptions(IEnumerable<RestoreFile> files) =>
        string.Concat(files.Select(f => ", MOVE " + Literal(f.Source.LogicalName) + " TO " + Literal(f.Destination)));

    private static async Task VerifyMediaAsync(SqlConnection connection, string path, RestoreFile[] files, CancellationToken ct)
    {
        await using var command = MediaCommand(connection, "RESTORE VERIFYONLY FROM DISK=@media WITH FILE=1, CHECKSUM, STOP_ON_ERROR" +
            MoveOptions(files) + ";", path);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecuteWithProgressAsync(SqlConnection connection, SqlCommand command, IProgress<string> progress, CancellationToken ct)
    {
        SqlInfoMessageEventHandler handler = (_, e) =>
        {
            // SQL emits STATS messages. Keep only a percentage, not server
            // messages or arbitrary query/data text.
            var match = Regex.Match(e.Message, @"(?<!\d)(?<percent>100|[0-9]{1,2})\s+percent\s+processed", RegexOptions.IgnoreCase);
            if (match.Success) progress.Report("SQL engine: " + match.Groups["percent"].Value + "% processed.");
        };
        connection.InfoMessage += handler;
        try { await command.ExecuteNonQueryAsync(ct); }
        finally { connection.InfoMessage -= handler; }
    }

    internal static async Task<BackupReceipt> BackupAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server, SqlUtilityDatabase selected,
        string outputPath, IProgress<string> progress, CancellationToken ct)
    {
        var output = RequireNewMediaPath(outputPath);
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        var before = await RequireBackupCatalogAsync(connection, selected, ct);
        var workspace = CreateOwnedWorkspace(Path.GetDirectoryName(output)!);
        var bak = Path.Combine(workspace, "database.bak");
        var zip = Path.Combine(workspace, "archive.zip");
        try
        {
            progress.Report("Creating SQL COPY_ONLY full backup with CHECKSUM.");
            RequireAbsentPath(bak);
            if (await RequireBackupCatalogAsync(connection, selected, ct) != before)
                throw new IOException("Database changed before backup.");
            await using (var command = MediaCommand(connection, "BACKUP DATABASE " + QuoteIdentifier(selected.Name) +
                " TO DISK=@media WITH COPY_ONLY, CHECKSUM, NOINIT, STOP_ON_ERROR, STATS=5;", bak))
                await ExecuteWithProgressAsync(connection, command, progress, ct);
            ct.ThrowIfCancellationRequested();

            BackupMedia media;
            string nativeHash;
            progress.Report("Checking backup header, file list, SQL checksums and SHA-256.");
            await using (var guard = OpenMediaRead(bak))
            {
                media = await ReadMediaAsync(connection, bak, ct);
                if (media.Database != selected.Name || !media.CopyOnly ||
                    media.BindingId != before.Guid || media.FamilyGuid != before.FamilyGuid ||
                    !media.SourceServer.Equals(server.Name, StringComparison.OrdinalIgnoreCase) ||
                    await RequireBackupCatalogAsync(connection, selected, ct) != before)
                    throw new IOException("Backup identity does not match the confirmed database and instance.");
                await VerifyMediaAsync(connection, bak, [], ct);
                nativeHash = await MediaHashAsync(guard, ct);
                if (Path.GetExtension(output).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    progress.Report("Writing ZIP with database.bak and manifest.json.");
                    var manifest = new SqlUtilityBackupArchive.Manifest(1, media.Database, media.SourceServer, media.BackupSetId,
                        guard.Length, nativeHash, DateTimeOffset.UtcNow);
                    await using (var archive = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true))
                        await SqlUtilityBackupArchive.WriteAsync(guard, archive, manifest, ct);
                    await using var verify = OpenMediaRead(zip);
                    if (await SqlUtilityBackupArchive.ReadAsync(verify, null, ct) != manifest)
                        throw new IOException("Created ZIP did not round-trip its verified manifest.");
                }
            }

            var staged = Path.GetExtension(output).Equals(".zip", StringComparison.OrdinalIgnoreCase) ? zip : bak;
            var stagedHash = nativeHash;
            if (staged == zip)
            {
                await using var stream = OpenMediaRead(staged);
                stagedHash = await MediaHashAsync(stream, ct);
            }
            ct.ThrowIfCancellationRequested();
            RequireAbsentPath(output);
            File.Move(staged, output, overwrite: false);
            // Do not report success until the published output itself matches.
            long size;
            await using (var final = OpenMediaRead(output))
            {
                size = final.Length;
                if (await MediaHashAsync(final, CancellationToken.None) != stagedHash)
                    throw new IOException("Final backup artifact hash differs from the verified staged media.");
                // The verified staged ZIP and final artifact have identical bytes;
                // do not decompress and hash the same archive a second time.
            }
            var warning = CleanupWorkspace(workspace, "database.bak", "archive.zip");
            return new(output, selected.Name, media.BackupSetId, size, stagedHash, warning);
        }
        catch (Exception ex)
        {
            // Never delete uncertain or incomplete SQL media automatically.
            // Report the workspace and output path; no retry or overwrite.
            throw new IOException("Backup did not reach verified completion. Inspect retained workspace: " + workspace +
                "; output (if present): " + output + ". " + SecretRedactor.Redact(ex.Message), ex);
        }
    }

    internal sealed class PreparedMedia : IDisposable
    {
        internal readonly string Path;
        internal readonly FileStream Guard;
        internal readonly string Digest;
        internal readonly SqlUtilityBackupArchive.Manifest? Manifest;
        private readonly string? _workspace;
        private bool _disposed, _retain;
        internal string? CleanupWarning { get; private set; }
        internal void RetainForReview() => _retain = true;
        internal PreparedMedia(string path, FileStream guard, string digest, SqlUtilityBackupArchive.Manifest? manifest, string? workspace)
        { Path = path; Guard = guard; Digest = digest; Manifest = manifest; _workspace = workspace; }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Guard.Dispose();
            if (_workspace is not null)
                CleanupWarning = _retain ? "Extracted SQL backup retained for recovery review: " + _workspace
                    : CleanupWorkspace(_workspace, "database.bak");
        }
    }

    private static async Task<PreparedMedia> PrepareMediaAsync(string input, string extractionDirectory, CancellationToken ct)
    {
        var source = DeploymentPathSafety.RequireExclusiveLocalTarget(input);
        if (Path.GetExtension(source).Equals(".bak", StringComparison.OrdinalIgnoreCase))
        {
            var guard = OpenMediaRead(source);
            try { return new(source, guard, await MediaHashAsync(guard, ct), null, null); }
            catch { guard.Dispose(); throw; }
        }
        if (!Path.GetExtension(source).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select a native .bak or a GWD verified .zip.");
        var workspace = CreateOwnedWorkspace(extractionDirectory);
        var media = Path.Combine(workspace, "database.bak");
        FileStream? retained = null;
        try
        {
            await using var archive = OpenMediaRead(source);
            SqlUtilityBackupArchive.Manifest manifest;
            // Inspect the bounded manifest/entry lengths before checking disk
            // space. Verify decompressed bytes while extracting, not twice.
            manifest = await SqlUtilityBackupArchive.InspectAsync(archive, ct);
            if (new DriveInfo(Path.GetPathRoot(workspace)!).AvailableFreeSpace < manifest.Length + 128L * 1024 * 1024)
                throw new IOException("Insufficient local disk space to extract the verified backup.");
            archive.Position = 0;
            await using (var output = new FileStream(media, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true))
            {
                if (await SqlUtilityBackupArchive.ReadAsync(archive, output, ct) != manifest)
                    throw new IOException("Archive manifest changed while extracting.");
                await output.FlushAsync(ct);
            }
            retained = OpenMediaRead(media);
            var digest = await MediaHashAsync(retained, ct);
            if (!digest.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Extracted SQL backup SHA-256 differs from manifest.");
            var result = new PreparedMedia(media, retained, digest, manifest, workspace);
            retained = null;
            return result;
        }
        catch (Exception ex)
        {
            retained?.Dispose();
            var warning = CleanupWorkspace(workspace, "database.bak");
            if (warning is not null) throw new IOException(warning, ex);
            throw;
        }
    }

    private static void RequireManifestMatches(PreparedMedia input, BackupMedia media)
    {
        if (input.Manifest is { } m && (m.Database != media.Database || m.Server != media.SourceServer ||
            m.BackupSetId != media.BackupSetId || m.Length != input.Guard.Length ||
            !m.Sha256.Equals(input.Digest, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Archive metadata does not match the SQL backup header.");
    }

    internal static async Task<MediaVerification> VerifyBackupAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        string input, string extractionDirectory, IProgress<string> progress, CancellationToken ct)
    {
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        progress.Report("Opening and hashing backup media.");
        using var prepared = await PrepareMediaAsync(input, extractionDirectory, ct);
        try
        {
            var media = await ReadMediaAsync(connection, prepared.Path, ct);
            RequireManifestMatches(prepared, media);
            progress.Report("Running SQL RESTORE VERIFYONLY WITH CHECKSUM.");
            await VerifyMediaAsync(connection, prepared.Path, [], ct);
            prepared.Dispose();
            return new(media.Database, media.SourceServer, media.BackupSetId, media.Finished, media.Files.Length, prepared.Digest, prepared.CleanupWarning);
        }
        catch (Exception ex)
        {
            prepared.Dispose();
            if (prepared.CleanupWarning is not null) throw new IOException(prepared.CleanupWarning, ex);
            throw;
        }
    }

    internal sealed class PreparedRestore : IDisposable
    {
        internal readonly PreparedMedia Input;
        internal readonly BackupMedia Media;
        internal readonly string Database;
        internal readonly string Directory;
        internal readonly RestoreFile[] Files;
        internal PreparedRestore(PreparedMedia input, BackupMedia media, string database, string directory, RestoreFile[] files)
        { Input = input; Media = media; Database = database; Directory = directory; Files = files; }
        internal string Description => $"Source database: {Media.Database}\r\nSource server: {Media.SourceServer}\r\nBackup completed: {Media.Finished:yyyy-MM-dd HH:mm:ss}\r\n" +
            $"Backup set: {Media.BackupSetId}\r\nSHA-256: {Input.Digest}\r\n\r\nNew database: {Database}\r\n" +
            string.Join("\r\n", Files.Select(f => $"{f.Source.LogicalName} ({f.Source.Bytes / 1048576d:N1} MiB)\r\n  → {f.Destination}")) +
            "\r\n\r\nNo existing database or files will be overwritten. SQL VERIFYONLY does not replace a real restore test or DBCC CHECKDB.";
        public void Dispose() => Input.Dispose();
    }

    private static void ValidateNewDatabaseName(string name)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,79}\z", RegexOptions.CultureInvariant) ||
            new[] { "master", "model", "msdb", "tempdb", "distribution" }.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new IOException("New database name must be 1–80 letters/digits/underscore/hyphen, not a system database.");
    }

    private static async Task RequireRestoreDestinationsAsync(SqlConnection connection, string database, string directory, RestoreFile[] files, CancellationToken ct)
    {
        ValidateNewDatabaseName(database);
        if (await CatalogAsync(connection, database, ct) is not null)
            throw new IOException("Destination database already exists. This workflow never replaces a database.");
        var root = RequireSqlDirectory(directory);
        foreach (var file in files)
        {
            if (!DeploymentPathSafety.Contains(root, file.Destination) ||
                !string.Equals(Path.GetDirectoryName(file.Destination), root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Restore file escaped the approved directory.");
            RequireAbsentPath(file.Destination);
        }
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 15;
        cmd.CommandText = "SELECT physical_name FROM sys.master_files;";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var registered = reader.GetString(0);
            if (files.Any(f => f.Destination.Equals(registered, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Restore destination overlaps a registered SQL file.");
        }
        var total = files.Sum(f => f.Source.Bytes);
        if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < checked(total + 256L * 1024 * 1024))
            throw new IOException("Insufficient local disk space for the restored data and log files.");
    }

    internal static async Task<PreparedRestore> PrepareRestoreAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        string input, string database, string directory, IProgress<string> progress, CancellationToken ct)
    {
        ValidateNewDatabaseName(database);
        var root = RequireSqlDirectory(directory);
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        if (await CatalogAsync(connection, database, ct) is not null)
            throw new IOException("Destination database already exists. Select a different name.");
        progress.Report("Reading, verifying and preparing restore media.");
        var prepared = await PrepareMediaAsync(input, root, ct);
        try
        {
            var media = await ReadMediaAsync(connection, prepared.Path, ct);
            RequireManifestMatches(prepared, media);
            // A distinct catalog name plus no REPLACE protects the original
            // database from accidental overwrite by this restore-as-new path.
            if (database.Equals(media.Database, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a different new database name from the source database.");
            var files = media.Files.Select(f => new RestoreFile(f, Path.Combine(root, database + "_" + f.Id.ToString(CultureInfo.InvariantCulture) +
                (f.Kind == "L" ? ".ldf" : f.Id == 1 ? ".mdf" : ".ndf")))).ToArray();
            await RequireRestoreDestinationsAsync(connection, database, root, files, ct);
            await VerifyMediaAsync(connection, prepared.Path, files, ct);
            return new(prepared, media, database, root, files);
        }
        catch (Exception ex)
        {
            prepared.Dispose();
            if (prepared.CleanupWarning is not null) throw new IOException(prepared.CleanupWarning, ex);
            throw;
        }
    }

    internal static async Task RestoreNewAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server, PreparedRestore plan,
        IProgress<string> progress, CancellationToken ct)
    {
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        var media = await ReadMediaAsync(connection, plan.Input.Path, ct);
        RequireManifestMatches(plan.Input, media);
        if (media.BackupSetId != plan.Media.BackupSetId || media.BindingId != plan.Media.BindingId ||
            media.FamilyGuid != plan.Media.FamilyGuid || media.Database != plan.Media.Database ||
            media.SourceServer != plan.Media.SourceServer || media.Finished != plan.Media.Finished ||
            media.CopyOnly != plan.Media.CopyOnly || !media.Files.SequenceEqual(plan.Media.Files) ||
            await MediaHashAsync(plan.Input.Guard, ct) != plan.Input.Digest)
            throw new IOException("Restore media changed after approval.");
        await RequireRestoreDestinationsAsync(connection, plan.Database, plan.Directory, plan.Files, ct);
        progress.Report("Rechecking SQL media and every MOVE destination.");
        await VerifyMediaAsync(connection, plan.Input.Path, plan.Files, ct);
        await RequireRestoreDestinationsAsync(connection, plan.Database, plan.Directory, plan.Files, ct);
        ct.ThrowIfCancellationRequested();
        progress.Report("Restoring a new database. No REPLACE and no automatic retry.");
        try
        {
            await using (var command = MediaCommand(connection, "RESTORE DATABASE " + QuoteIdentifier(plan.Database) +
                " FROM DISK=@media WITH FILE=1, CHECKSUM, STOP_ON_ERROR, RECOVERY, STATS=5" + MoveOptions(plan.Files) + ";", plan.Input.Path))
                await ExecuteWithProgressAsync(connection, command, progress, CancellationToken.None);
            await using var verified = await OpenLocalAdminAsync(spec, server, CancellationToken.None);
            var stamp = await CatalogAsync(verified, plan.Database, CancellationToken.None);
            if (stamp is null || stamp.Id <= 4 || stamp.State != "ONLINE" || stamp.Snapshot ||
                stamp.Guid == Guid.Empty || stamp.FamilyGuid != plan.Media.FamilyGuid)
                throw new IOException("Restored database did not verify ONLINE with the approved database family identity.");
            await using var read = verified.CreateCommand();
            read.CommandTimeout = 20;
            read.CommandText = "SELECT name,type_desc,physical_name FROM sys.master_files WHERE database_id=@id;";
            read.Parameters.Add("@id", SqlDbType.Int).Value = stamp.Id;
            var actual = new List<(string Logical, string Kind, string Path)>();
            await using var reader = await read.ExecuteReaderAsync(CancellationToken.None);
            while (await reader.ReadAsync(CancellationToken.None))
                actual.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
            if (actual.Count != plan.Files.Length || plan.Files.Any(f => !actual.Any(x =>
                x.Logical == f.Source.LogicalName && x.Kind == (f.Source.Kind == "L" ? "LOG" : "ROWS") &&
                x.Path.Equals(f.Destination, StringComparison.OrdinalIgnoreCase))))
                throw new IOException("Restored physical file inventory differs from the approved MOVE plan.");
        }
        catch (Exception ex)
        {
            plan.Input.RetainForReview();
            throw new IOException("Restore did not verify; a partially restored database/files may remain. Inspect " + plan.Database +
                " and the approved physical paths. No automatic DROP or retry was performed. " + SecretRedactor.Redact(ex.Message), ex);
        }
    }
}
