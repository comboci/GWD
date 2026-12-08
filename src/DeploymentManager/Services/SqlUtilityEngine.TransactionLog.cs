using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

internal static partial class SqlUtilityEngine
{
    internal enum LogOperation { Clear, Shrink, Backup }

    internal sealed record LogFile(int Id, string Name, long Bytes)
    {
        public override string ToString() => $"{Name} ({Bytes / 1048576d:N1} MiB)";
    }

    internal sealed record LogSpace(SqlUtilityDatabase Database, CatalogStamp Stamp, string RecoveryModel, string ReuseWait,
        long TotalBytes, long UsedBytes, LogFile[] Files)
    {
        internal string Description =>
            $"{Database.Name} — {RecoveryModel}\r\nPhysical log files: {Files.Sum(f => f.Bytes) / 1048576d:N1} MiB\r\n" +
            $"Used log space: {UsedBytes / 1048576d:N1} of {TotalBytes / 1048576d:N1} MiB ({(TotalBytes > 0 ? 100d * UsedBytes / TotalBytes : 0):N1}%)\r\n" +
            $"Log reuse wait: {ReuseWait}\r\n" + string.Join("\r\n", Files.Select(f => f.ToString()));
    }

    internal static bool RequiresLogBackup(LogOperation operation, string model) => (operation, model) switch
    {
        (LogOperation.Clear, "SIMPLE") or (LogOperation.Shrink, "SIMPLE" or "FULL" or "BULK_LOGGED") => false,
        (LogOperation.Clear or LogOperation.Backup, "FULL" or "BULK_LOGGED") => true,
        (LogOperation.Backup, "SIMPLE") => throw new IOException("SQL Server supports transaction log backup under FULL and BULK_LOGGED recovery."),
        _ => throw new IOException("Unknown log operation or recovery model. Refresh the database inventory.")
    };

    internal static async Task<LogSpace> InspectLogAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        SqlUtilityDatabase selected, CancellationToken ct)
    {
        await using var connection = await OpenVerifiedAsync(spec, server, selected.Name, ct);
        return await ReadLogSpaceAsync(connection, selected, ct);
    }

    private static async Task<LogSpace> ReadLogSpaceAsync(SqlConnection connection, SqlUtilityDatabase selected, CancellationToken ct)
    {
        var stamp = await RequireBackupCatalogAsync(connection, selected, ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = """
SELECT d.recovery_model_desc,d.log_reuse_wait_desc,s.total_log_size_in_bytes,s.used_log_space_in_bytes
FROM sys.databases d CROSS JOIN sys.dm_db_log_space_usage s
WHERE d.database_id=DB_ID() AND s.database_id=d.database_id AND d.database_id=@id;
SELECT file_id,name,CONVERT(bigint,size)*8192 FROM sys.database_files WHERE type=1 ORDER BY file_id;
""";
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = stamp.Id;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new IOException("Selected database log usage is unavailable.");
        var model = reader.GetString(0);
        var wait = reader.GetString(1);
        var total = reader.GetInt64(2);
        var used = reader.GetInt64(3);
        var files = new List<LogFile>();
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct)) files.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2)));
        if (files.Count == 0) throw new IOException("Selected database has no visible transaction log files.");
        return new(selected, stamp, model, wait, total, used, files.ToArray());
    }

    private const string LogIdentityGuard = """
IF NOT EXISTS (SELECT 1 FROM sys.databases d JOIN sys.database_recovery_status r ON d.database_id=r.database_id
    WHERE d.database_id=DB_ID() AND d.database_id=@id AND d.name=@database AND d.is_read_only=0
    AND d.state_desc=N'ONLINE' AND d.source_database_id IS NULL AND d.is_distributor=0
    AND r.database_guid=@guid AND r.family_guid=@family AND d.recovery_model_desc=@model)
    THROW 51000, 'The reviewed database identity, recovery model or writable state changed.', 1;
""";

    private static void BindLogIdentity(SqlCommand cmd, LogSpace approved)
    {
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = approved.Stamp.Id;
        cmd.Parameters.Add("@database", SqlDbType.NVarChar, 128).Value = approved.Database.Name;
        cmd.Parameters.Add("@guid", SqlDbType.UniqueIdentifier).Value = approved.Stamp.Guid;
        cmd.Parameters.Add("@family", SqlDbType.UniqueIdentifier).Value = approved.Stamp.FamilyGuid;
        cmd.Parameters.Add("@model", SqlDbType.NVarChar, 60).Value = approved.RecoveryModel;
    }

    private static async Task BackupLogMediaAsync(SqlConnection connection, LogSpace approved,
        string outputPath, bool checkpoint, IProgress<string> progress, CancellationToken ct)
    {
        var output = DeploymentPathSafety.RequireExclusiveLocalTarget(outputPath);
        if (!Path.GetExtension(output).Equals(".trn", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a new .trn file for this transaction log backup.");
        RequireAbsentPath(output);
        var workspace = CreateOwnedWorkspace(Path.GetDirectoryName(output)!);
        var media = Path.Combine(workspace, "transaction.trn");
        try
        {
            RequireAbsentPath(media);
            await using (var cmd = MediaCommand(connection, LogIdentityGuard + (checkpoint ? "\nCHECKPOINT;" : "") + "\nBACKUP LOG " + QuoteIdentifier(approved.Database.Name) +
                " TO DISK=@media WITH NOINIT, CHECKSUM, STOP_ON_ERROR, STATS=5;", media))
            {
                BindLogIdentity(cmd, approved);
                await ExecuteWithProgressAsync(connection, cmd, progress, ct);
            }

            await using (var guard = OpenMediaRead(media))
            {
                await using var header = MediaCommand(connection, "RESTORE HEADERONLY FROM DISK=@media;", media);
                await using (var reader = await header.ExecuteReaderAsync(ct))
                {
                    if (!await reader.ReadAsync(ct) || Convert.ToInt32(reader["Position"], CultureInfo.InvariantCulture) != 1 ||
                        Convert.ToInt32(reader["BackupType"], CultureInfo.InvariantCulture) != 2 ||
                        !Equals(reader["DatabaseName"], approved.Database.Name) || !Equals(reader["BindingID"], approved.Stamp.Guid) ||
                        !Equals(reader["FamilyGUID"], approved.Stamp.FamilyGuid) || reader["IsCopyOnly"] is not false ||
                        reader["HasBackupChecksums"] is not true || reader["IsDamaged"] is not false ||
                        reader["BackupFinishDate"] is not DateTime || await reader.ReadAsync(ct))
                        throw new IOException("SQL backup header did not verify a single completed log backup of the selected database.");
                }
                await VerifyMediaAsync(connection, media, [], ct);
            }
            RequireAbsentPath(output);
            File.Move(media, output, overwrite: false);
        }
        catch (Exception ex)
        {
            throw new IOException("Log backup did not reach verified delivery. Retain media for the restore chain. Inspect " +
                media + " and " + output + ". " + SecretRedactor.Redact(ex.Message), ex);
        }
        if (CleanupWorkspace(workspace) is { } warning) progress.Report(warning);
    }

    internal static async Task<LifecycleReceipt> MaintainLogAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        LogSpace approved, LogOperation operation, LogFile? requestedFile, int targetMiB, string? outputPath,
        IProgress<string> progress, CancellationToken ct)
    {
        var selected = approved.Database;
        if (selected.Id <= 4 || selected.ReadOnly || !selected.Accessible)
            throw new IOException("Choose an accessible, writable user database.");
        await using var connection = await OpenLocalAdminAsync(spec, server, ct);
        await connection.ChangeDatabaseAsync(selected.Name, ct);
        var before = await ReadLogSpaceAsync(connection, selected, ct);
        if (approved.Stamp != before.Stamp || approved.RecoveryModel != before.RecoveryModel)
            throw new IOException("Database or recovery model changed after review. Refresh before continuing.");

        var backup = RequiresLogBackup(operation, before.RecoveryModel);
        ct.ThrowIfCancellationRequested();
        if (backup)
        {
            if (outputPath is null) throw new IOException("Choose a log backup destination.");
            await BackupLogMediaAsync(connection, before, outputPath, operation == LogOperation.Clear, progress, CancellationToken.None);
        }
        else
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandTimeout = 600;
            BindLogIdentity(cmd, before);
            cmd.CommandText = LogIdentityGuard + "\n";
            if (operation == LogOperation.Clear) cmd.CommandText += "CHECKPOINT;";
            else
            {
                var file = before.Files.SingleOrDefault(f => f.Id == requestedFile?.Id && f.Name == requestedFile?.Name);
                if (file is null || targetMiB < 1 || targetMiB * 1048576L >= file.Bytes)
                    throw new IOException("Select a current log file and a positive target smaller than its size.");
                cmd.Parameters.Add("@fileId", SqlDbType.Int).Value = file.Id;
                cmd.Parameters.Add("@fileName", SqlDbType.NVarChar, 128).Value = file.Name;
                cmd.CommandText += """
IF NOT EXISTS (SELECT 1 FROM sys.database_files WHERE type=1 AND file_id=@fileId AND name=@fileName)
    THROW 51001, 'Selected transaction log file changed after review.', 1;
""" + FormattableString.Invariant($"\nDBCC SHRINKFILE ({file.Id}, {targetMiB}) WITH NO_INFOMSGS;");
            }
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }

        try
        {
            var after = await ReadLogSpaceAsync(connection, selected, CancellationToken.None);
            if (after.Stamp != before.Stamp) throw new IOException("Database identity changed during measurement.");
            return new($"Before\r\n{before.Description}\r\n\r\nAfter\r\n{after.Description}" +
                (backup ? "\r\n\r\nVerified transaction log backup: " + outputPath : ""));
        }
        catch (Exception ex)
        {
            throw new IOException("SQL completed the operation; final measurement failed. " +
                (backup ? "Verified log backup: " + outputPath + ". " : "") + SecretRedactor.Redact(ex.Message), ex);
        }
    }
}
