using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

// This session belongs to the utility, not DeploymentProfile. It never uses
// the deploy strategy's credential fallback, cached evidence or SA recovery.
internal sealed class SqlUtilityConnectionSpec(string server, bool integrated, string user, string password, bool trustCertificate)
{
    internal string Server { get; } = server.Trim();
    // Session-only transport template, supplied only for the unchanged project identity.
    internal string? DeclaredConnection { get; init; }
    internal SqlUtilityConnectionSpec ForSqlLogin(string login, string candidatePassword) =>
        new(Server, false, login, candidatePassword, trustCertificate);
    internal SqlConnectionStringBuilder BuildConnection(string database)
    {
        if (string.IsNullOrWhiteSpace(Server) || (!integrated && (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password))))
            throw new InvalidOperationException("Select an instance and enter the required credentials.");
        SecretRedactor.Register(password);
        var builder = DeclaredConnection is null ? new SqlConnectionStringBuilder() : new SqlConnectionStringBuilder(DeclaredConnection);
        if (DeclaredConnection is null) builder["Encrypt"] = "True";
        builder.DataSource = Server;
        builder.InitialCatalog = database;
        builder.IntegratedSecurity = integrated;
        builder.TrustServerCertificate = trustCertificate;
        builder.ConnectTimeout = Math.Max(8, Math.Min(builder.ConnectTimeout, 30));
        builder.ConnectRetryCount = 0;
        builder.Pooling = false;
        builder.PersistSecurityInfo = false;
        builder.ApplicationName = "GWD SQL Utility";
        builder.UserID = integrated ? "" : user.Trim();
        builder.Password = integrated ? "" : password;
        return builder;
    }

    internal async Task<SqlConnection> OpenAsync(string database, CancellationToken ct)
    {
        var connection = new SqlConnection(BuildConnection(database).ConnectionString);
        try { await connection.OpenAsync(ct); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }
}

internal sealed record SqlUtilityServer(string Name, string Machine, string Version, string Edition);
internal sealed record SqlUtilityDatabase(string Name, string State, string Recovery, bool ReadOnly, bool Accessible, double Megabytes, int Id, DateTime Created);
internal sealed record SqlUtilityFile(string LogicalName, string Kind, string Path, double Megabytes);
internal sealed record SqlUtilityObject(int Id, string Schema, string Name, string Kind);
internal sealed record SqlUtilityInventory(SqlUtilityServer Server, SqlUtilityDatabase[] Databases);
internal sealed record SqlUtilityDetails(SqlUtilityFile[] Files, SqlUtilityObject[] Objects, string[] Principals, bool Truncated);
internal sealed record SqlUtilityScriptResult(DataTable[] Results, string Messages, bool Completed, bool Cancelled);

internal static partial class SqlUtilityEngine
{
    private static async Task<SqlUtilityServer> IdentityAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 15;
        cmd.CommandText = """
SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),
       CONVERT(nvarchar(128),SERVERPROPERTY('ComputerNamePhysicalNetBIOS')),
       CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')),
       CONVERT(nvarchar(128),SERVERPROPERTY('Edition'));
""";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.IsDBNull(0) || reader.IsDBNull(1))
            throw new IOException("SQL instance identity could not be established.");
        return new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2), reader.IsDBNull(3) ? "" : reader.GetString(3));
    }

    private static async Task<SqlConnection> OpenVerifiedAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer expected, string database, CancellationToken ct)
    {
        var connection = await spec.OpenAsync(database, ct);
        try
        {
            var actual = await IdentityAsync(connection, ct);
            if (!string.Equals(actual.Name, expected.Name, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(actual.Machine, expected.Machine, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(connection.Database, database, StringComparison.Ordinal))
                throw new IOException("SQL server or catalog changed since selection. Refresh the instance before continuing.");
            return connection;
        }
        catch { await connection.DisposeAsync(); throw; }
    }

    internal static async Task<SqlUtilityInventory> InventoryAsync(SqlUtilityConnectionSpec spec, CancellationToken ct)
    {
        await using var connection = await spec.OpenAsync("master", ct);
        var identity = await IdentityAsync(connection, ct);
        return await ReadInventoryAsync(connection, identity, ct);
    }

    internal static async Task<SqlUtilityInventory> InventoryVerifiedAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer expected, CancellationToken ct)
    {
        await using var connection = await OpenVerifiedAsync(spec, expected, "master", ct);
        var identity = await IdentityAsync(connection, ct);
        if (!identity.Name.Equals(expected.Name, StringComparison.OrdinalIgnoreCase) ||
            !identity.Machine.Equals(expected.Machine, StringComparison.OrdinalIgnoreCase))
            throw new IOException("SQL identity changed after script. Reconnect explicitly.");
        return await ReadInventoryAsync(connection, identity, ct);
    }

    private static async Task<SqlUtilityInventory> ReadInventoryAsync(SqlConnection connection, SqlUtilityServer identity, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = """
SELECT d.name,d.state_desc,d.recovery_model_desc,d.is_read_only,HAS_DBACCESS(d.name),
       COALESCE(SUM(CONVERT(bigint,f.size)),0),d.database_id,d.create_date
FROM sys.databases AS d LEFT JOIN sys.master_files AS f ON f.database_id=d.database_id
GROUP BY d.name,d.state_desc,d.recovery_model_desc,d.is_read_only,d.database_id,d.create_date
ORDER BY d.name;
""";
        var databases = new List<SqlUtilityDatabase>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            databases.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3),
                !reader.IsDBNull(4) && reader.GetInt32(4) == 1, reader.GetInt64(5) / 128d, reader.GetInt32(6), reader.GetDateTime(7)));
        return new(identity, databases.ToArray());
    }

    private const string DatabaseFilesSql =
        "SELECT name,type_desc,physical_name,CONVERT(bigint,size) FROM sys.database_files ORDER BY file_id;";

    private static async Task<SqlUtilityFile[]> ReadFilesAsync(SqlDataReader reader, CancellationToken ct)
    {
        var files = new List<SqlUtilityFile>();
        while (await reader.ReadAsync(ct))
            files.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3) / 128d));
        return files.ToArray();
    }

    internal static async Task<SqlUtilityFile[]> DatabaseFilesAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        string database, CancellationToken ct)
    {
        await using var connection = await OpenVerifiedAsync(spec, server, database, ct);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 20;
        command.CommandText = DatabaseFilesSql;
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await ReadFilesAsync(reader, ct);
    }

    internal static async Task<SqlUtilityDetails> DetailsAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server, string database, CancellationToken ct)
    {
        await using var connection = await OpenVerifiedAsync(spec, server, database, ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = DatabaseFilesSql + "\n" + """
SELECT TOP (5001) o.object_id,s.name,o.name,
 CASE WHEN o.type='U' THEN 'Tables' WHEN o.type='V' THEN 'Views'
      WHEN o.type IN ('P','PC') THEN 'Stored procedures'
      WHEN o.type='SN' THEN 'Synonyms' ELSE 'Functions' END
FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id
WHERE o.is_ms_shipped=0 AND o.type IN ('U','V','P','PC','SN','FN','IF','TF','FS','FT')
ORDER BY s.name,o.name;
SELECT TOP (2001) name,type_desc FROM sys.database_principals
WHERE principal_id>4 AND type IN ('S','U','G','R','E','X','A','C','K') ORDER BY name;
""";
        var objects = new List<SqlUtilityObject>();
        var users = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var files = await ReadFilesAsync(reader, ct);
        if (await reader.NextResultAsync(ct))
            while (await reader.ReadAsync(ct))
                objects.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        if (await reader.NextResultAsync(ct))
            while (await reader.ReadAsync(ct)) users.Add(reader.GetString(0) + " — " + reader.GetString(1));
        return new(files, objects.Take(5000).ToArray(), users.Take(2000).ToArray(), objects.Count > 5000 || users.Count > 2000);
    }

    internal static string QuoteIdentifier(string value) => "[" + value.Replace("]", "]]", StringComparison.Ordinal) + "]";

    // One session preserves variables/transactions according to ordinary SQL
    // batch semantics. Never log query text, credentials, or query result data.
    // Display limits bound memory; they do not add TOP or rewrite user SQL.
    internal static async Task<SqlUtilityScriptResult> ExecuteAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        string database, string[] batches, CancellationToken ct)
    {
        var results = new List<DataTable>();
        var messages = new StringBuilder();
        const int maxSets = 12, maxRows = 250, maxColumns = 64, maxCell = 1024;
        var charsLeft = 1_000_000;
        var omittedSets = false;
        void Note(string line)
        {
            lock (messages)
            {
                if (messages.Length < 64_000)
                {
                    var clean = SecretRedactor.Redact(line);
                    messages.AppendLine(clean.Length > 2000 ? clean[..2000] : clean);
                }
            }
        }
        try
        {
            await using var connection = await OpenVerifiedAsync(spec, server, database, ct);
            SqlInfoMessageEventHandler onMessage = (_, e) => Note(e.Message);
            connection.InfoMessage += onMessage;
            try
            {
                for (var b = 0; b < batches.Length; b++)
                {
                    ct.ThrowIfCancellationRequested();
                    Note("Batch " + (b + 1) + "/" + batches.Length + " started.");
                    await using var command = connection.CreateCommand();
                    command.CommandText = batches[b];
                    command.CommandTimeout = 120;
                    await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
                    do
                    {
                        if (reader.FieldCount == 0) continue;
                        if (results.Count >= maxSets || charsLeft <= 0) { omittedSets = true; continue; }
                        var table = new DataTable("Result " + (results.Count + 1)) { Locale = CultureInfo.InvariantCulture };
                        var columns = Math.Min(reader.FieldCount, maxColumns);
                        for (var i = 0; i < columns; i++)
                        {
                            var original = reader.GetName(i);
                            var name = string.IsNullOrEmpty(original) ? "Column " + (i + 1) : original;
                            var unique = name;
                            var suffix = 2;
                            while (table.Columns.Contains(unique)) unique = name + " (" + suffix++ + ")";
                            table.Columns.Add(unique, typeof(string));
                        }
                        var rows = 0;
                        while (rows < maxRows && charsLeft > 0 && await reader.ReadAsync(ct))
                        {
                            var row = new object[columns];
                            for (var i = 0; i < columns; i++)
                            {
                                string display;
                                if (await reader.IsDBNullAsync(i, ct)) display = "NULL";
                                else if (reader.GetFieldType(i) == typeof(string))
                                {
                                    using var text = reader.GetTextReader(i);
                                    var buffer = new char[maxCell + 1];
                                    var n = await text.ReadBlockAsync(buffer.AsMemory(), ct);
                                    display = new string(buffer, 0, Math.Min(n, maxCell)) + (n > maxCell ? "…" : "");
                                }
                                else if (reader.GetFieldType(i) == typeof(byte[]))
                                    display = "[binary — not displayed]";
                                else
                                {
                                    var value = reader.GetValue(i);
                                    display = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                                    if (display.Length > maxCell) display = display[..maxCell] + "…";
                                }
                                if (charsLeft <= 0) display = "[preview limit]";
                                else if (display.Length > charsLeft) display = display[..charsLeft] + "…";
                                charsLeft -= Math.Min(charsLeft, display.Length);
                                row[i] = display;
                            }
                            table.Rows.Add(row); rows++;
                        }
                        results.Add(table);
                        Note(table.TableName + ": " + rows + " displayed rows; preview limits " + maxRows + " rows / " + maxColumns + " columns.");
                    } while (await reader.NextResultAsync(ct));
                    Note("Batch " + (b + 1) + " completed; affected rows (provider): " + reader.RecordsAffected + ".");
                }
            }
            finally { connection.InfoMessage -= onMessage; }
            if (omittedSets) Note("Additional result sets were not displayed (preview bound).");
            Note("Execution completed. Check the script's intended transaction outcome.");
            return new(results.ToArray(), messages.ToString(), true, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Note("Execution cancelled. Previously committed batches may remain; inspect SQL state.");
            return new(results.ToArray(), messages.ToString(), false, true);
        }
        catch (Exception ex)
        {
            Note("Execution failed: " + ex.Message);
            Note("Previously committed statements may remain. No automatic retry or rollback is claimed.");
            return new(results.ToArray(), messages.ToString(), false, false);
        }
    }
}
