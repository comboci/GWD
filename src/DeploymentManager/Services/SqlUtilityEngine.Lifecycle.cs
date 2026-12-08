using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

internal static partial class SqlUtilityEngine
{
    internal sealed record LifecycleFile(int Id, string Logical, string Kind, string Path, long Bytes);
    internal sealed record LifecycleTarget(SqlUtilityDatabase Selected, CatalogStamp Stamp, LifecycleFile[] Files)
    {
        internal string Description => $"Database: {Selected.Name} (ID {Stamp.Id})\r\nDatabase GUID: {Stamp.Guid}\r\n" +
            string.Join("\r\n", Files.Select(f => $"{f.Kind} {f.Logical} — {f.Bytes / 1048576d:N1} MiB\r\n  {f.Path}"));
    }
    internal sealed record LifecycleReceipt(string Detail, string? SafetyBackup = null);

    private static string RequireSqlFilePath(string path)
    {
        var full = DeploymentPathSafety.RequireExclusiveLocalTarget(path);
        _ = RequireSqlDirectory(Path.GetDirectoryName(full)!);
        if (Path.GetExtension(full).ToLowerInvariant() is not (".mdf" or ".ndf" or ".ldf"))
            throw new IOException("Only ordinary local MDF/NDF/LDF files are supported.");
        return full;
    }

    private static async Task<LifecycleFile[]> ReadLifecycleFilesAsync(SqlConnection connection, int id, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = """
SELECT file_id,name,type_desc,physical_name,CONVERT(bigint,size)*8192,state_desc
FROM sys.master_files WHERE database_id=@id ORDER BY file_id;
""";
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = id;
        var files = new List<LifecycleFile>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var fileId = reader.GetInt32(0);
            var kind = reader.GetString(2);
            var path = RequireSqlFilePath(reader.GetString(3));
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (kind is not ("ROWS" or "LOG") || reader.GetString(5) != "ONLINE" ||
                fileId <= 0 || reader.GetInt64(4) <= 0 || files.Count >= 128 ||
                (kind == "LOG" ? ext != ".ldf" : fileId == 1 ? ext != ".mdf" : ext is not (".mdf" or ".ndf")))
                throw new IOException("Unsupported filegroup, file state or file extension. Only ordinary online data/log files qualify.");
            files.Add(new(fileId, reader.GetString(1), kind, path, reader.GetInt64(4)));
        }
        if (!files.Any(f => f.Id == 1 && f.Kind == "ROWS") || !files.Any(f => f.Kind == "LOG") ||
            files.Select(f => f.Id).Distinct().Count() != files.Count ||
            files.Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
            throw new IOException("Database physical file inventory is incomplete or ambiguous.");
        return files.ToArray();
    }

    // Only standalone, ordinary writable user databases. No snapshots, replication,
    // mirroring, availability groups, CDC, TDE, async stats or inherited access mode.
    private static async Task RequireOrdinaryDatabaseAsync(SqlConnection connection, CatalogStamp stamp, string access, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = """
SELECT COUNT(*) FROM sys.databases d
LEFT JOIN sys.database_mirroring m ON d.database_id=m.database_id
WHERE d.database_id=@id AND d.state_desc=N'ONLINE' AND d.user_access_desc=@access
AND d.is_read_only=0 AND d.source_database_id IS NULL AND d.is_encrypted=0
AND d.is_published=0 AND d.is_subscribed=0 AND d.is_merge_published=0 AND d.is_distributor=0
AND d.is_cdc_enabled=0 AND d.replica_id IS NULL AND d.group_database_id IS NULL
AND d.is_auto_update_stats_async_on=0 AND m.mirroring_guid IS NULL
AND NOT EXISTS(SELECT 1 FROM sys.databases s WHERE s.source_database_id=d.database_id);
""";
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = stamp.Id;
        cmd.Parameters.Add("@access", SqlDbType.NVarChar, 60).Value = access;
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 1)
            throw new IOException("Only ordinary writable standalone user databases with the expected access mode qualify. Replication, snapshots, CDC, AG, mirroring, TDE and async statistics are blocked.");
    }

    private static async Task RequireNoUserSessionsAsync(SqlConnection connection, int id, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 15;
        cmd.CommandText = """
SELECT COUNT(DISTINCT s.session_id)
FROM sys.dm_exec_sessions s
WHERE s.is_user_process=1 AND s.session_id<>@@SPID
AND (s.database_id=@id OR EXISTS(SELECT 1 FROM sys.dm_exec_requests r WHERE r.session_id=s.session_id AND r.database_id=@id)
OR EXISTS(SELECT 1 FROM sys.dm_tran_locks l WHERE l.request_session_id=s.session_id AND l.resource_database_id=@id));
""";
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = id;
        if (Convert.ToInt32(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 0)
            throw new IOException("Database has user sessions, requests or locks. Stop the application and disconnect clients; no forced disconnect.");
    }

    private static async Task<LifecycleTarget> ReadLifecycleTargetAsync(SqlConnection connection, SqlUtilityDatabase selected, string access, CancellationToken ct)
    {
        ValidateNewDatabaseName(selected.Name);
        var stamp = await RequireBackupCatalogAsync(connection, selected, ct);
        await RequireOrdinaryDatabaseAsync(connection, stamp, access, ct);
        var files = await ReadLifecycleFilesAsync(connection, stamp.Id, ct);
        foreach (var file in files)
        {
            var attributes = File.GetAttributes(file.Path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Registered SQL file is not an ordinary local file: " + file.Path);
        }
        await RequireUnregisteredPathsAsync(connection, files.Select(x => x.Path), ct, stamp.Id);
        if (await CatalogAsync(connection, selected.Name, ct) != stamp)
            throw new IOException("Database identity changed during inspection.");
        return new(selected, stamp, files);
    }

    private static bool SameTarget(LifecycleTarget a, LifecycleTarget b) =>
        a.Selected.Name == b.Selected.Name && a.Stamp == b.Stamp && a.Files.SequenceEqual(b.Files);

    private static async Task RequireTargetAsync(SqlConnection connection, LifecycleTarget approved, string access, CancellationToken ct)
    {
        if (!SameTarget(approved, await ReadLifecycleTargetAsync(connection, approved.Selected, access, ct)))
            throw new IOException("Database identity or file inventory changed since review; refresh the plan.");
    }

    internal static async Task<LifecycleTarget> PreviewLifecycleAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        SqlUtilityDatabase selected, CancellationToken ct)
    {
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        var target = await ReadLifecycleTargetAsync(connection, selected, "MULTI_USER", ct);
        await RequireNoUserSessionsAsync(connection, target.Stamp.Id, ct);
        return target;
    }

    internal static async Task<LifecycleReceipt> RenameDatabaseAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        LifecycleTarget approved, string newName, CancellationToken ct)
    {
        ValidateNewDatabaseName(newName);
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        await RequireTargetAsync(connection, approved, "MULTI_USER", ct);
        if (await CatalogAsync(connection, newName, ct) is not null)
            throw new IOException("The requested database name is already in use.");
        await ExecuteLifecycleCommandAsync(connection, IdentityGuard(approved, "MULTI_USER") +
            "ALTER DATABASE " + QuoteIdentifier(approved.Selected.Name) + " MODIFY NAME = " + QuoteIdentifier(newName) + ";", ct);
        var after = await CatalogAsync(connection, newName, ct);
        // SQL Server updates create_date when the name changes. The database ID and GUIDs persist.
        if (after is null || after.Id != approved.Stamp.Id || after.Guid != approved.Stamp.Guid ||
            after.FamilyGuid != approved.Stamp.FamilyGuid || after.State != "ONLINE")
            throw new IOException("Rename was issued; the database identity under the new name could not be verified.");
        return new("Renamed " + approved.Selected.Name + " to " + newName + ".");
    }

    private static async Task RequireUnregisteredPathsAsync(SqlConnection connection, IEnumerable<string> paths, CancellationToken ct, int? exceptDatabaseId = null)
    {
        var requested = paths.ToArray();
        if (requested.Length == 0 || requested.Distinct(StringComparer.OrdinalIgnoreCase).Count() != requested.Length)
            throw new IOException("Physical paths must be unique.");
        for (var i = 0; i < requested.Length; i++)
            for (var j = 0; j < i; j++)
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(requested[i], requested[j]);
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = "SELECT physical_name FROM sys.master_files WHERE @except IS NULL OR database_id<>@except;";
        cmd.Parameters.Add("@except", SqlDbType.Int).Value = exceptDatabaseId.HasValue ? (object)exceptDatabaseId.Value : DBNull.Value;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var registered = reader.GetString(0);
            foreach (var path in requested)
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(path, registered);
        }
    }

    private static async Task ExecuteLifecycleCommandAsync(SqlConnection connection, string sql, CancellationToken ct, int timeout = 300)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = timeout;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // Keep an exact identity check in the same SQL batch as the access-mode
    // change. SQL Server remains authoritative for exclusive access; do not kill sessions.
    private static string IdentityGuard(LifecycleTarget approved, string access = "SINGLE_USER") =>
        IdentityGuard(approved.Selected.Name, approved.Stamp, access);

    private static string IdentityGuard(string database, CatalogStamp stamp, string access)
    {
        if (access is not ("MULTI_USER" or "SINGLE_USER" or "RESTRICTED_USER"))
            throw new IOException("Unexpected database access mode.");
        var id = stamp.Id.ToString(CultureInfo.InvariantCulture);
        return "IF NOT EXISTS (SELECT 1 FROM sys.databases d JOIN sys.database_recovery_status r ON d.database_id=r.database_id " +
            "WHERE d.database_id=" + id + " AND d.name=" + Literal(database) + " AND r.database_guid=CONVERT(uniqueidentifier," +
            Literal(stamp.Guid.ToString("D")) + ") AND r.family_guid=CONVERT(uniqueidentifier," +
            Literal(stamp.FamilyGuid.ToString("D")) + ") AND d.state_desc=N'ONLINE' AND d.user_access_desc=" + Literal(access) + ") " +
            "THROW 51000, 'Confirmed database identity or access changed', 1;\r\n" +
            "IF EXISTS (SELECT 1 FROM sys.dm_exec_sessions s WHERE s.is_user_process=1 AND s.session_id<>@@SPID AND " +
            "(s.database_id=" + id + " OR EXISTS(SELECT 1 FROM sys.dm_exec_requests r WHERE r.session_id=s.session_id AND r.database_id=" + id +
            ") OR EXISTS(SELECT 1 FROM sys.dm_tran_locks l WHERE l.request_session_id=s.session_id AND l.resource_database_id=" + id +
            "))) THROW 51001, 'Database has user sessions or locks', 1;\r\n";
    }

    private static async Task EnterSingleUserAsync(SqlConnection connection, LifecycleTarget approved, Action markAttempt)
    {
        await RequireTargetAsync(connection, approved, "MULTI_USER", CancellationToken.None);
        await RequireNoUserSessionsAsync(connection, approved.Stamp.Id, CancellationToken.None);
        markAttempt();
        await ExecuteLifecycleCommandAsync(connection, IdentityGuard(approved, "MULTI_USER") + "ALTER DATABASE " +
            QuoteIdentifier(approved.Selected.Name) + " SET SINGLE_USER WITH NO_WAIT;", CancellationToken.None);
        await RequireTargetAsync(connection, approved, "SINGLE_USER", CancellationToken.None);
        await RequireNoUserSessionsAsync(connection, approved.Stamp.Id, CancellationToken.None);
    }

    private static async Task<string> RecoverAccessAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server, LifecycleTarget target)
    {
        // Compensate only an access-mode change on the exact original ONLINE
        // database. Never issue DROP, ATTACH, RESTORE or forced rollback here.
        try
        {
            await using var connection = await OpenLocalAdminAsync(spec, server, CancellationToken.None);
            var stamp = await CatalogAsync(connection, target.Selected.Name, CancellationToken.None);
            if (stamp is null || stamp != target.Stamp) return "Original catalog identity/state not established; no automatic recovery.";
            await using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 15;
            cmd.CommandText = "SELECT user_access_desc FROM sys.databases WHERE database_id=@id;";
            cmd.Parameters.Add("@id", SqlDbType.Int).Value = stamp.Id;
            var access = Convert.ToString(await cmd.ExecuteScalarAsync(CancellationToken.None), CultureInfo.InvariantCulture);
            if (access == "MULTI_USER") return "Original database remains MULTI_USER.";
            if (access != "SINGLE_USER") return "Access mode is not recognized; manual review required.";
            await RequireNoUserSessionsAsync(connection, stamp.Id, CancellationToken.None);
            await ExecuteLifecycleCommandAsync(connection, IdentityGuard(target) + "ALTER DATABASE " +
                QuoteIdentifier(target.Selected.Name) + " SET MULTI_USER WITH NO_WAIT;", CancellationToken.None);
            await RequireOrdinaryDatabaseAsync(connection, stamp, "MULTI_USER", CancellationToken.None);
            return "Original database access restored to MULTI_USER.";
        }
        catch (Exception ex) { return "Access recovery did not verify: " + SecretRedactor.Redact(ex.Message); }
    }

    private sealed class SafetyMedia(BackupReceipt receipt, FileStream guard) : IDisposable
    {
        internal BackupReceipt Receipt { get; } = receipt;
        public void Dispose() => guard.Dispose();
    }

    private static async Task<SafetyMedia> CreateLifecycleSafetyAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        LifecycleTarget approved, string output, IProgress<string> progress, CancellationToken ct)
    {
        var path = RequireNewMediaPath(output);
        if (!Path.GetExtension(path).Equals(".bak", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Destructive lifecycle operations require a fresh native .bak safety backup.");
        foreach (var file in approved.Files)
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(path, file.Path);
        await using var before = await OpenLocalAdminAsync(spec, server, ct);
        await RequireTargetAsync(before, approved, "MULTI_USER", ct);
        await RequireNoUserSessionsAsync(before, approved.Stamp.Id, ct);
        progress.Report("Creating mandatory verified safety backup before any lifecycle mutation.");
        var receipt = await BackupAsync(spec, server, approved.Selected, path, progress, ct);
        var guard = OpenMediaRead(receipt.Path);
        try
        {
            if (await MediaHashAsync(guard, ct) != receipt.Sha256) throw new IOException("Safety backup changed after verification.");
            var header = await ReadMediaAsync(before, receipt.Path, ct);
            if (header.BackupSetId != receipt.BackupSetId || header.BindingId != approved.Stamp.Guid ||
                header.FamilyGuid != approved.Stamp.FamilyGuid || header.Database != approved.Selected.Name)
                throw new IOException("Safety backup identity does not match approved database.");
            await RequireTargetAsync(before, approved, "MULTI_USER", ct);
            await RequireNoUserSessionsAsync(before, approved.Stamp.Id, ct);
            progress.Report("Verified safety backup retained: " + receipt.Path);
            return new(receipt, guard);
        }
        catch { guard.Dispose(); throw; }
    }

    private static async Task<CatalogStamp> VerifyRegisteredAsync(SqlConnection connection, string database, LifecycleFile[] expected,
        Guid? family, CancellationToken ct, CatalogStamp? requiredStamp = null)
    {
        var stamp = await CatalogAsync(connection, database, ct);
        if (stamp is null || stamp.Id <= 4 || stamp.State != "ONLINE" || stamp.Snapshot || stamp.Guid == Guid.Empty ||
            (family.HasValue && stamp.FamilyGuid != family.Value) || (requiredStamp is not null && stamp != requiredStamp))
            throw new IOException("Database did not verify ONLINE with the expected identity.");
        var actual = await ReadLifecycleFilesAsync(connection, stamp.Id, ct);
        if (actual.Length != expected.Length || expected.Any(f => !actual.Any(x =>
            (f.Id == 0 || x.Id == f.Id) && (f.Logical.Length == 0 || x.Logical == f.Logical) &&
            x.Kind == f.Kind && x.Path.Equals(f.Path, StringComparison.OrdinalIgnoreCase))))
            throw new IOException("Registered physical file set differs from approved plan.");
        if (await CatalogAsync(connection, database, ct) != stamp)
            throw new IOException("Database identity changed during postcondition verification.");
        return stamp;
    }

    private static async Task RequirePhysicalFilesAsync(IEnumerable<LifecycleFile> files, CancellationToken ct)
    {
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var full = RequireSqlFilePath(file.Path);
            await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            if (stream.Length <= 0 || (file.Bytes > 0 && stream.Length != file.Bytes))
                throw new IOException("Physical file is missing, empty, changed or inaccessible: " + full);
        }
    }

    internal static string[] NewDatabasePaths(string database, string directory)
    {
        ValidateNewDatabaseName(database);
        var root = RequireSqlDirectory(directory);
        return [RequireSqlFilePath(Path.Combine(root, database + ".mdf")), RequireSqlFilePath(Path.Combine(root, database + "_log.ldf"))];
    }

    internal static async Task<LifecycleReceipt> CreateDatabaseAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        string database, string directory, CancellationToken ct)
    {
        var paths = NewDatabasePaths(database, directory);
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        if (await CatalogAsync(connection, database, ct) is not null) throw new IOException("Database already exists.");
        foreach (var path in paths) RequireAbsentPath(path);
        await RequireUnregisteredPathsAsync(connection, paths, ct);
        ct.ThrowIfCancellationRequested();
        try
        {
            await ExecuteLifecycleCommandAsync(connection,
                "CREATE DATABASE " + QuoteIdentifier(database) + " ON PRIMARY (NAME=" + Literal(database + "_data") +
                ",FILENAME=" + Literal(paths[0]) + ") LOG ON (NAME=" + Literal(database + "_log") + ",FILENAME=" + Literal(paths[1]) + ");",
                CancellationToken.None);
            await using var verified = await OpenLocalAdminAsync(spec, server, CancellationToken.None);
            await VerifyRegisteredAsync(verified, database,
                [new(1, database + "_data", "ROWS", paths[0], 0), new(0, database + "_log", "LOG", paths[1], 0)], null, CancellationToken.None);
            return new("New database ONLINE; data and log paths verified.");
        }
        catch (Exception ex)
        {
            throw new IOException("CREATE outcome did not verify. A database or files may remain. Inspect catalog and paths; no automatic DROP. " + SecretRedactor.Redact(ex.Message), ex);
        }
    }

    internal sealed record AttachFile(string Path, string Kind, long Bytes, string Sha256);
    internal sealed record AttachPlan(string Database, AttachFile[] Files)
    {
        internal string Description => "New catalog: " + Database + "\r\n" +
            string.Join("\r\n", Files.Select(f => $"{f.Kind} — {f.Bytes / 1048576d:N1} MiB\r\n{f.Path}\r\nSHA-256: {f.Sha256}"));
    }

    private static async Task<AttachFile> InspectAttachFileAsync(string path, CancellationToken ct)
    {
        var full = RequireSqlFilePath(path);
        await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length <= 0) throw new IOException("Empty SQL file: " + full);
        var kind = Path.GetExtension(full).Equals(".ldf", StringComparison.OrdinalIgnoreCase) ? "LOG" : "ROWS";
        return new(full, kind, stream.Length, Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)));
    }

    internal static async Task<AttachPlan> PrepareAttachAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        string database, string[] paths, IProgress<string> progress, CancellationToken ct)
    {
        ValidateNewDatabaseName(database);
        if (paths.Length is < 2 or > 128 ||
            paths.Count(p => Path.GetExtension(p).Equals(".mdf", StringComparison.OrdinalIgnoreCase)) != 1 ||
            !paths.Any(p => Path.GetExtension(p).Equals(".ldf", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Select the complete detached file set: one primary MDF, all NDF and all original LDF files.");
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        if (await CatalogAsync(connection, database, ct) is not null) throw new IOException("Destination database already exists.");
        var full = paths.Select(RequireSqlFilePath).ToArray();
        await RequireUnregisteredPathsAsync(connection, full, ct);
        var files = new List<AttachFile>();
        foreach (var path in full.OrderBy(p => Path.GetExtension(p).Equals(".mdf", StringComparison.OrdinalIgnoreCase) ? 0 : 1))
        {
            progress.Report("Inspecting detached file: " + Path.GetFileName(path));
            files.Add(await InspectAttachFileAsync(path, ct));
        }
        return new(database, files.ToArray());
    }

    private static async Task AttachKnownFilesAsync(SqlConnection connection, string database, string[] paths, CancellationToken ct)
    {
        ValidateNewDatabaseName(database);
        if (await CatalogAsync(connection, database, ct) is not null) throw new IOException("Destination catalog already exists.");
        await RequireUnregisteredPathsAsync(connection, paths, ct);
        ct.ThrowIfCancellationRequested();
        var list = string.Join(", ", paths.Select(p => "(FILENAME=" + Literal(p) + ")"));
        await ExecuteLifecycleCommandAsync(connection, "CREATE DATABASE " + QuoteIdentifier(database) +
            " ON " + list + " FOR ATTACH;", CancellationToken.None, 7200);
    }

    internal static async Task<LifecycleReceipt> AttachDatabaseAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        AttachPlan plan, IProgress<string> progress, CancellationToken ct)
    {
        var refreshed = await PrepareAttachAsync(spec, server, plan.Database, plan.Files.Select(f => f.Path).ToArray(), progress, ct);
        if (!refreshed.Files.SequenceEqual(plan.Files)) throw new IOException("Detached file set changed since approval.");
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        try
        {
            progress.Report("Attaching explicitly selected file set. No log rebuild command.");
            await AttachKnownFilesAsync(connection, plan.Database, plan.Files.Select(f => f.Path).ToArray(), ct);
            await using var verified = await OpenLocalAdminAsync(spec, server, CancellationToken.None);
            await VerifyRegisteredAsync(verified, plan.Database, plan.Files.Select(f =>
                new LifecycleFile(0, "", f.Kind, f.Path, f.Bytes)).ToArray(), null, CancellationToken.None);
            return new("Database ONLINE; SQL registered exactly the selected physical files.");
        }
        catch (Exception ex)
        {
            throw new IOException("ATTACH did not verify. SQL may have changed the files or catalog; inspect before retrying. No automatic DROP or log rebuild requested. " + SecretRedactor.Redact(ex.Message), ex);
        }
    }

    private static async Task CheckIntegrityAsync(SqlConnection connection, LifecycleTarget target, IProgress<string> progress, CancellationToken ct)
    {
        progress.Report("Checking database integrity before detach/move.");
        await ExecuteLifecycleCommandAsync(connection, "DBCC CHECKDB (" + Literal(target.Selected.Name) +
            ") WITH NO_INFOMSGS, ALL_ERRORMSGS;", ct, 7200);
    }

    private static async Task VerifyDetachedAsync(SqlConnection connection, LifecycleTarget target)
    {
        if (await CatalogAsync(connection, target.Selected.Name, CancellationToken.None) is not null)
            throw new IOException("Database remains registered; detach did not verify.");
        await RequireUnregisteredPathsAsync(connection, target.Files.Select(f => f.Path), CancellationToken.None);
        await RequirePhysicalFilesAsync(target.Files, CancellationToken.None);
    }

    internal static async Task<LifecycleReceipt> DetachOrDropAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        LifecycleTarget approved, string safetyPath, bool drop, IProgress<string> progress, CancellationToken ct)
    {
        using var safety = await CreateLifecycleSafetyAsync(spec, server, approved, safetyPath, progress, ct);
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        if (!drop) await CheckIntegrityAsync(connection, approved, progress, ct);
        ct.ThrowIfCancellationRequested();
        bool accessAttempted = false;
        try
        {
            await EnterSingleUserAsync(connection, approved, () => accessAttempted = true);
            progress.Report(drop ? "Dropping the confirmed database (SQL Server deletes its physical files)." : "Detaching database without deleting its files.");
            var command = drop ? "DROP DATABASE " + QuoteIdentifier(approved.Selected.Name) + ";" :
                "EXEC master.dbo.sp_detach_db @dbname=" + Literal(approved.Selected.Name) + ", @skipchecks=N'false';";
            await ExecuteLifecycleCommandAsync(connection, IdentityGuard(approved) + command, CancellationToken.None, 7200);
            await using var verified = await OpenLocalAdminAsync(spec, server, CancellationToken.None);
            if (drop)
            {
                if (await CatalogAsync(verified, approved.Selected.Name, CancellationToken.None) is not null)
                    throw new IOException("Dropped database remains registered.");
                foreach (var file in approved.Files) RequireAbsentPath(file.Path);
            }
            else await VerifyDetachedAsync(verified, approved);
            return new(drop ? "Database and registered physical files removed." : "Database detached; original MDF/NDF/LDF files retained.", safety.Receipt.Path);
        }
        catch (Exception ex)
        {
            var recovery = accessAttempted ? await RecoverAccessAsync(spec, server, approved) : "No access-mode mutation attempted.";
            throw new IOException((drop ? "DROP" : "DETACH") + " did not verify. Safety backup: " + safety.Receipt.Path +
                ". " + recovery + " No retry or additional file deletion. " + SecretRedactor.Redact(ex.Message), ex);
        }
    }

    private static async Task ReturnToMultiUserAsync(SqlConnection connection, string database, CatalogStamp stamp, CancellationToken ct)
    {
        if (await CatalogAsync(connection, database, ct) != stamp)
            throw new IOException("Catalog identity changed before restoring access.");
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 15;
        cmd.CommandText = "SELECT user_access_desc FROM sys.databases WHERE database_id=@id;";
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = stamp.Id;
        var access = Convert.ToString(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        if (access == "MULTI_USER") return;
        if (access is not ("SINGLE_USER" or "RESTRICTED_USER"))
            throw new IOException("Restored database access state is not recognized.");
        await RequireNoUserSessionsAsync(connection, stamp.Id, ct);
        await ExecuteLifecycleCommandAsync(connection, IdentityGuard(database, stamp, access) + "ALTER DATABASE " +
            QuoteIdentifier(database) + " SET MULTI_USER WITH NO_WAIT;", ct);
        if (await CatalogAsync(connection, database, ct) != stamp)
            throw new IOException("Database changed while returning to MULTI_USER.");
    }

    internal sealed record MovePlan(LifecycleTarget Target, string Directory, LifecycleFile[] Destinations)
    {
        internal string Description => Target.Description + "\r\n\r\nNew paths:\r\n" +
            string.Join("\r\n", Destinations.Select(f => f.Logical + " → " + f.Path)) +
            "\r\nOriginal files and safety backup are retained.";
    }

    private static async Task RequireMoveDestinationsAsync(SqlConnection connection, MovePlan plan, CancellationToken ct)
    {
        var directory = RequireSqlDirectory(plan.Directory);
        foreach (var file in plan.Destinations)
        {
            if (!string.Equals(Path.GetDirectoryName(file.Path), directory, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Move destination escaped reviewed directory.");
            RequireAbsentPath(file.Path);
        }
        await RequireUnregisteredPathsAsync(connection, plan.Destinations.Select(f => f.Path), ct);
        if (new DriveInfo(Path.GetPathRoot(directory)!).AvailableFreeSpace < checked(plan.Destinations.Sum(f => f.Bytes) + 256L * 1024 * 1024))
            throw new IOException("Insufficient free space for verified copies.");
    }

    internal static async Task<MovePlan> PrepareMoveAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        SqlUtilityDatabase selected, string directory, CancellationToken ct)
    {
        var root = RequireSqlDirectory(directory);
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        var target = await ReadLifecycleTargetAsync(connection, selected, "MULTI_USER", ct);
        await RequireNoUserSessionsAsync(connection, target.Stamp.Id, ct);
        var files = target.Files.Select(f => f with { Path = RequireSqlFilePath(Path.Combine(root, Path.GetFileName(f.Path))) }).ToArray();
        var plan = new MovePlan(target, root, files);
        await RequireMoveDestinationsAsync(connection, plan, ct);
        return plan;
    }

    private static async Task CopyVerifiedFileAsync(LifecycleFile source, LifecycleFile destination, IProgress<string> progress)
    {
        var from = RequireSqlFilePath(source.Path);
        var to = RequireSqlFilePath(destination.Path);
        RequireAbsentPath(to);
        progress.Report("Copying and verifying " + source.Logical + ".");
        await using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
        if (input.Length != source.Bytes) throw new IOException("Detached file length changed: " + from);
        await using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true))
        {
            await input.CopyToAsync(output, CancellationToken.None);
            await output.FlushAsync(CancellationToken.None);
            output.Flush(flushToDisk: true);
        }
        input.Position = 0;
        var sourceHash = await SHA256.HashDataAsync(input, CancellationToken.None);
        await using var readback = new FileStream(to, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, true);
        if (readback.Length != input.Length)
            throw new IOException("Copied data/log file verification failed: " + to);
        // Complete the asynchronous hash before converting arrays to spans.
        var copiedHash = await SHA256.HashDataAsync(readback, CancellationToken.None);
        if (!CryptographicOperations.FixedTimeEquals(sourceHash, copiedHash))
            throw new IOException("Copied data/log file verification failed: " + to);
    }

    internal static async Task<LifecycleReceipt> MoveDatabaseAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        MovePlan plan, string safetyPath, IProgress<string> progress, CancellationToken ct)
    {
        var approved = plan.Target;
        using var safety = await CreateLifecycleSafetyAsync(spec, server, approved, safetyPath, progress, ct);
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        await CheckIntegrityAsync(connection, approved, progress, ct);
        await RequireMoveDestinationsAsync(connection, plan, ct);
        ct.ThrowIfCancellationRequested();
        bool accessAttempted = false;
        try
        {
            await EnterSingleUserAsync(connection, approved, () => accessAttempted = true);
            await ExecuteLifecycleCommandAsync(connection, IdentityGuard(approved) + "EXEC master.dbo.sp_detach_db @dbname=" +
                Literal(approved.Selected.Name) + ", @skipchecks=N'false';", CancellationToken.None, 7200);
            await VerifyDetachedAsync(connection, approved);
            await RequireMoveDestinationsAsync(connection, plan, CancellationToken.None);
            for (var i = 0; i < approved.Files.Length; i++)
                await CopyVerifiedFileAsync(approved.Files[i], plan.Destinations[i], progress);
            await RequirePhysicalFilesAsync(plan.Destinations, CancellationToken.None);
            progress.Report("Attaching verified copies; retaining originals.");
            await AttachKnownFilesAsync(connection, approved.Selected.Name, plan.Destinations.Select(f => f.Path).ToArray(), CancellationToken.None);
            await using var verified = await OpenLocalAdminAsync(spec, server, CancellationToken.None);
            // Keep the identity that was verified together with the file inventory.
            var stamp = await VerifyRegisteredAsync(verified, approved.Selected.Name, plan.Destinations, approved.Stamp.FamilyGuid, CancellationToken.None);
            await ReturnToMultiUserAsync(verified, approved.Selected.Name, stamp, CancellationToken.None);
            await RequireOrdinaryDatabaseAsync(verified, stamp, "MULTI_USER", CancellationToken.None);
            await VerifyRegisteredAsync(verified, approved.Selected.Name, plan.Destinations, approved.Stamp.FamilyGuid, CancellationToken.None, requiredStamp: stamp);
            return new("Moved database ONLINE at approved paths; original files retained.", safety.Receipt.Path);
        }
        catch (Exception ex)
        {
            var recovery = accessAttempted ? await RecoverAccessAsync(spec, server, approved) : "No access-mode mutation attempted.";
            throw new IOException("MOVE did not verify. Original files, any copies and safety backup retained. Backup: " + safety.Receipt.Path +
                ". " + recovery + " Inspect catalog and actual files before retrying; no automatic reattach or delete. " + SecretRedactor.Redact(ex.Message), ex);
        }
    }
}
