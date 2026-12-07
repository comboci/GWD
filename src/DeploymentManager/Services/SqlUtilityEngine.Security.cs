using System.Data;
using System.Globalization;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

internal static partial class SqlUtilityEngine
{
    internal sealed record SecurityLogin(int Id, string Name, string Sid, string Type, bool Disabled, string DefaultDatabase,
        DateTime Created, bool PasswordPolicy, bool Expiration, string Roles)
    {
        internal bool Ordinary => SqlUtilitySecurityPolicy.IsOrdinarySqlLogin(Id, Name, Sid, Type, Disabled, Roles);
    }
    internal sealed record SecurityUser(int Id, string Name, string Sid, string Type, string Authentication,
        DateTime Created, string Roles)
    {
        internal bool MappedSqlUser => Id > 4 && Type == "SQL_USER" && Authentication == "INSTANCE" && Sid.Length != 0;
    }
    internal sealed record SecuritySnapshot(SqlUtilityServer Server, SqlUtilityDatabase? Database, CatalogStamp? Stamp,
        bool Admin, bool MixedMode, SecurityLogin[] Logins, SecurityUser[] Users);
    internal sealed record SecurityReceipt(string Detail);

    private const int SecurityLimit = 4000;
    private static async Task<(bool Admin, bool Mixed)> SecurityModeAsync(SqlConnection connection, CancellationToken ct, SqlTransaction? transaction = null)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction; cmd.CommandTimeout = 15;
        cmd.CommandText = "SELECT IS_SRVROLEMEMBER('sysadmin'), CONVERT(int,SERVERPROPERTY('IsIntegratedSecurityOnly'));";
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct) || row.IsDBNull(0) || row.IsDBNull(1))
            throw new IOException("SQL administrator/authentication mode could not be established.");
        return (row.GetInt32(0) == 1, row.GetInt32(1) == 0);
    }

    private static async Task<Dictionary<int, string>> ReadRoleMembershipAsync(SqlConnection connection, bool server, CancellationToken ct,
        SqlTransaction? transaction = null)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction; cmd.CommandTimeout = 20;
        cmd.CommandText = server ? """
SELECT TOP (20001) m.member_principal_id,p.name FROM sys.server_role_members m
JOIN sys.server_principals p ON p.principal_id=m.role_principal_id ORDER BY m.member_principal_id,p.name;
""" : """
SELECT TOP (20001) m.member_principal_id,p.name FROM sys.database_role_members m
JOIN sys.database_principals p ON p.principal_id=m.role_principal_id ORDER BY m.member_principal_id,p.name;
""";
        var roles = new Dictionary<int, List<string>>();
        var count = 0;
        await using var row = await cmd.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
        {
            if (++count > 20000) throw new IOException("Security role inventory exceeds the supported limit; no partial mutation plan.");
            var id = row.GetInt32(0);
            if (!roles.TryGetValue(id, out var list)) roles.Add(id, list = new());
            var role = row.GetString(1);
            if (role.Contains('\u001F')) throw new IOException("Ambiguous role name; security inventory cannot be used for mutation.");
            list.Add(role);
        }
        // Use an internal unambiguous separator (new principal names cannot
        // contain control characters); role names are displayed separately.
        return roles.ToDictionary(x => x.Key, x => string.Join("\u001F", x.Value.Order(StringComparer.Ordinal)));
    }

    private static async Task<SecurityLogin[]> ReadSecurityLoginsAsync(SqlConnection connection, CancellationToken ct,
        SqlTransaction? transaction = null)
    {
        var roles = await ReadRoleMembershipAsync(connection, true, ct, transaction);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction; cmd.CommandTimeout = 20;
        cmd.CommandText = """
SELECT TOP (4001) p.principal_id,p.name,COALESCE(CONVERT(varchar(170),p.sid,2),''),
p.type_desc,p.is_disabled,COALESCE(p.default_database_name,N''),p.create_date,
COALESCE(l.is_policy_checked,CAST(0 AS bit)),COALESCE(l.is_expiration_checked,CAST(0 AS bit))
FROM sys.server_principals p LEFT JOIN sys.sql_logins l ON l.principal_id=p.principal_id
WHERE p.type IN ('S','U','G','E','X','C','K','R') ORDER BY p.name;
""";
        var logins = new List<SecurityLogin>();
        await using var row = await cmd.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
        {
            if (logins.Count >= SecurityLimit) throw new IOException("Security login inventory exceeds the supported limit.");
            logins.Add(new(row.GetInt32(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetBoolean(4),
                row.GetString(5), row.GetDateTime(6), row.GetBoolean(7), row.GetBoolean(8),
                roles.GetValueOrDefault(row.GetInt32(0), "")));
        }
        return logins.ToArray();
    }

    private static async Task<SecurityUser[]> ReadSecurityUsersAsync(SqlConnection connection, CancellationToken ct,
        SqlTransaction? transaction = null)
    {
        var roles = await ReadRoleMembershipAsync(connection, false, ct, transaction);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction; cmd.CommandTimeout = 20;
        cmd.CommandText = """
SELECT TOP (4001) principal_id,name,COALESCE(CONVERT(varchar(170),sid,2),''),
type_desc,COALESCE(authentication_type_desc,N''),create_date
FROM sys.database_principals ORDER BY name;
""";
        var users = new List<SecurityUser>();
        await using var row = await cmd.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
        {
            if (users.Count >= SecurityLimit) throw new IOException("Database principal inventory exceeds the supported limit.");
            users.Add(new(row.GetInt32(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
                row.GetDateTime(5), roles.GetValueOrDefault(row.GetInt32(0), "")));
        }
        return users.ToArray();
    }

    internal static async Task<SecuritySnapshot> ReadSecurityAsync(SqlUtilityConnectionSpec spec, SqlUtilityServer server,
        SqlUtilityDatabase? database, CancellationToken ct)
    {
        await using var master = await OpenVerifiedAsync(spec, server, "master", ct);
        var mode = await SecurityModeAsync(master, ct);
        var logins = await ReadSecurityLoginsAsync(master, ct);
        SecurityUser[] users = [];
        CatalogStamp? stamp = null;
        if (database is not null)
        {
            await using var db = await OpenVerifiedAsync(spec, server, database.Name, ct);
            if (mode.Admin && database.Id > 4 && database.State == "ONLINE" && !database.ReadOnly)
                stamp = await RequireBackupCatalogAsync(master, database, ct);
            users = await ReadSecurityUsersAsync(db, ct);
            if (stamp is not null && await CatalogAsync(master, database.Name, ct) != stamp)
                throw new IOException("Database identity changed while reading security.");
        }
        return new(server, database, stamp, mode.Admin, mode.Mixed, logins, users);
    }

    private static bool SameLogin(SecurityLogin a, SecurityLogin b) =>
        a.Id == b.Id && a.Name == b.Name && a.Sid == b.Sid && a.Type == b.Type && a.Created == b.Created;

    private static bool SameUser(SecurityUser a, SecurityUser b) =>
        a.Id == b.Id && a.Name == b.Name && a.Sid == b.Sid && a.Type == b.Type &&
        a.Authentication == b.Authentication && a.Created == b.Created;

    private static string[] DirectRoles(string value) =>
        value.Length == 0 ? [] : value.Split('\u001F', StringSplitOptions.RemoveEmptyEntries);

    private static async Task<SecurityLogin> RequireLoginAsync(SqlConnection connection, SecurityLogin approved,
        CancellationToken ct, SqlTransaction? transaction = null)
    {
        var current = (await ReadSecurityLoginsAsync(connection, ct, transaction)).SingleOrDefault(x => x.Id == approved.Id);
        if (current is null || current != approved || !current.Ordinary)
            throw new IOException("Selected login identity/role/enablement changed or is not an ordinary SQL login. Refresh security.");
        return current;
    }

    private static async Task RequireSecurityDatabaseAsync(SqlConnection connection, SecuritySnapshot approved,
        CancellationToken ct, SqlTransaction? transaction = null)
    {
        var database = approved.Database;
        var stamp = approved.Stamp;
        if (database is null || database.Id <= 4 || stamp is null || stamp.Id != database.Id || stamp.Snapshot ||
            stamp.State != "ONLINE" || stamp.Guid == Guid.Empty || database.ReadOnly ||
            await CatalogAsync(connection, database.Name, ct, transaction) != stamp)
            throw new IOException("Selected writable user database identity changed; refresh security.");
        await using var check = connection.CreateCommand();
        check.Transaction = transaction; check.CommandTimeout = 15;
        check.CommandText = "SELECT COUNT(*) FROM sys.databases WHERE database_id=@id AND state_desc=N'ONLINE' AND is_read_only=0 AND source_database_id IS NULL;";
        check.Parameters.Add("@id", SqlDbType.Int).Value = stamp.Id;
        if (Convert.ToInt32(await check.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) != 1)
            throw new IOException("Database is no longer an ordinary writable online user database.");
    }

    private static async Task SecurityCommandAsync(SqlConnection connection, string sql, CancellationToken ct,
        SqlTransaction? transaction = null, bool containsPassword = false)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction; cmd.CommandTimeout = 30; cmd.CommandText = sql;
        try { await cmd.ExecuteNonQueryAsync(ct); }
        catch (SqlException ex) when (containsPassword)
        {
            // SQL/provider error text could contain part of the DDL/password.
            // Report only the error number, never the command, error text or inner exception.
            throw new IOException("SQL password-bearing statement was not confirmed. SQL error number: " +
                ex.Number.ToString(CultureInfo.InvariantCulture) + ". Review SQL password policy and actual account state.");
        }
        catch (Exception) when (containsPassword)
        {
            throw new IOException("SQL password-bearing statement outcome is not confirmed. Inspect the selected login before retrying.");
        }
    }

    private static async Task UseSecurityDatabaseAsync(SqlConnection connection, SecuritySnapshot approved,
        CancellationToken ct, SqlTransaction? transaction = null)
    {
        await RequireSecurityDatabaseAsync(connection, approved, ct, transaction);
        await SecurityCommandAsync(connection, "USE " + QuoteIdentifier(approved.Database!.Name) + ";", ct, transaction);
        if (!string.Equals(connection.Database, approved.Database.Name, StringComparison.Ordinal))
            throw new IOException("Database context did not match the explicitly approved target.");
        await RequireSecurityDatabaseAsync(connection, approved, ct, transaction);
    }

    private static async Task<SecurityUser> CreateMappedUserAsync(SqlConnection connection, SecuritySnapshot approved,
        SecurityLogin login, string name, string[] roles, SqlTransaction transaction)
    {
        SqlUtilitySecurityPolicy.RequireNewPrincipalName(name);
        await UseSecurityDatabaseAsync(connection, approved, CancellationToken.None, transaction);
        var existing = await ReadSecurityUsersAsync(connection, CancellationToken.None, transaction);
        if (existing.Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || x.Sid.Equals(login.Sid, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The user name or this login SID is already mapped in the selected database.");
        await SecurityCommandAsync(connection, "CREATE USER " + QuoteIdentifier(name) + " FOR LOGIN " +
            QuoteIdentifier(login.Name) + " WITH DEFAULT_SCHEMA=[dbo];", CancellationToken.None, transaction);
        await SecurityCommandAsync(connection, "GRANT CONNECT TO " + QuoteIdentifier(name) + ";", CancellationToken.None, transaction);
        foreach (var role in roles)
            await SecurityCommandAsync(connection, "ALTER ROLE " + QuoteIdentifier(SqlUtilitySecurityPolicy.RequireRole(role)) +
                " ADD MEMBER " + QuoteIdentifier(name) + ";", CancellationToken.None, transaction);
        var mapped = (await ReadSecurityUsersAsync(connection, CancellationToken.None, transaction)).SingleOrDefault(x => x.Name == name);
        if (mapped is null || !mapped.MappedSqlUser || mapped.Sid != login.Sid ||
            !DirectRoles(mapped.Roles).SequenceEqual(roles.Order(StringComparer.Ordinal)))
            throw new IOException("Database user mapping or explicit role membership did not verify.");
        return mapped;
    }

    private static async Task VerifyMappedUserAsync(SqlUtilityConnectionSpec spec, SecuritySnapshot approved,
        SecurityUser expected, CancellationToken ct)
    {
        await using var connection = await OpenLocalAdminAsync(spec, approved.Server, ct);
        await UseSecurityDatabaseAsync(connection, approved, ct);
        var actual = (await ReadSecurityUsersAsync(connection, ct)).SingleOrDefault(x => x.Id == expected.Id);
        if (actual is null || actual != expected)
            throw new IOException("Committed database user/role readback differs from the approved change.");
    }

    private static async Task<string[]> OnlineUserCatalogsAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = "SELECT name FROM sys.databases WHERE database_id>4 AND state_desc=N'ONLINE' ORDER BY name;";
        var names = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (names.Count >= SecurityLimit) throw new IOException("Database access verification inventory exceeds supported limit.");
            names.Add(reader.GetString(0));
        }
        return names.ToArray();
    }

    private static async Task RequireFreshLoginIdentityAsync(SqlConnection connection, SecurityLogin login, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 15;
        cmd.CommandText = "SELECT CONVERT(varchar(170),SUSER_SID(),2),ORIGINAL_LOGIN(),IS_SRVROLEMEMBER('sysadmin');";
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct) || row.IsDBNull(0) || row.IsDBNull(1) || row.IsDBNull(2) ||
            row.GetString(0) != login.Sid || row.GetString(1) != login.Name || row.GetInt32(2) != 0)
            throw new IOException("Fresh SQL authentication did not prove the expected non-sysadmin login identity.");
    }

    private static async Task VerifyNewLoginAsync(SqlUtilityConnectionSpec spec, SecuritySnapshot approved, SecurityLogin login,
        SecurityUser? user, string password)
    {
        await using var master = await OpenLocalAdminAsync(spec, approved.Server, CancellationToken.None);
        await RequireLoginAsync(master, login, CancellationToken.None);
        var names = await OnlineUserCatalogsAsync(master, CancellationToken.None);
        var freshSpec = spec.ForSqlLogin(login.Name, password);
        await using var fresh = await OpenVerifiedAsync(freshSpec, approved.Server, "master", CancellationToken.None);
        await RequireFreshLoginIdentityAsync(fresh, login, CancellationToken.None);
        foreach (var name in names)
        {
            await using var cmd = fresh.CreateCommand();
            cmd.CommandTimeout = 10;
            cmd.CommandText = "SELECT HAS_DBACCESS(@db);";
            cmd.Parameters.Add("@db", SqlDbType.NVarChar, 128).Value = name;
            var access = await cmd.ExecuteScalarAsync(CancellationToken.None);
            var expected = user is not null && name == approved.Database?.Name ? 1 : 0;
            if (access is not int observed || observed != expected)
                throw new IOException("Fresh login access is broader than requested or cannot be proven on an online user database. Review guest/public permissions.");
        }
        if (user is not null)
        {
            if (!names.Contains(approved.Database!.Name, StringComparer.Ordinal))
                throw new IOException("Selected database is no longer online.");
            await using var db = await OpenVerifiedAsync(freshSpec, approved.Server, approved.Database.Name, CancellationToken.None);
            await RequireFreshLoginIdentityAsync(db, login, CancellationToken.None);
            await using var cmd = db.CreateCommand();
            cmd.CommandTimeout = 10; cmd.CommandText = "SELECT USER_NAME();";
            if (!string.Equals(Convert.ToString(await cmd.ExecuteScalarAsync(CancellationToken.None)), user.Name, StringComparison.Ordinal))
                throw new IOException("Fresh database authentication did not match the newly mapped user.");
            await VerifyMappedUserAsync(spec, approved, user, CancellationToken.None);
        }
        // Materialize the final catalog before the span-based comparison.
        var finalNames = await OnlineUserCatalogsAsync(master, CancellationToken.None);
        if (!names.SequenceEqual(finalNames))
            throw new IOException("Online database inventory changed during access verification.");
    }

    private static string LoginIdentityGuard(SecurityLogin login) =>
        "IF NOT EXISTS(SELECT 1 FROM sys.server_principals WHERE principal_id=" +
        login.Id.ToString(CultureInfo.InvariantCulture) + " AND name=" + Literal(login.Name) + " AND type=N'S' AND sid=0x" +
        RequireSidHex(login.Sid) + ") THROW 51000, 'SQL login identity changed', 1;\r\n";

    private static string RequireSidHex(string sid)
    {
        if (sid.Length is < 2 or > 170 || sid.Length % 2 != 0 || !sid.All(Uri.IsHexDigit))
            throw new IOException("SQL login SID is invalid.");
        return sid;
    }

    private static async Task<string> DisableNewLoginAsync(SqlUtilityConnectionSpec spec, SecuritySnapshot approved, SecurityLogin expected)
    {
        // Explicit creation preview authorizes disabling only the exact newly
        // created login if fresh access verification fails. Never drop it or
        // touch an existing login, database user, or role as compensation.
        try
        {
            await using var connection = await OpenLocalAdminAsync(spec, approved.Server, CancellationToken.None);
            var actual = (await ReadSecurityLoginsAsync(connection, CancellationToken.None)).SingleOrDefault(x => x.Id == expected.Id);
            if (actual is null)
                return "The newly created login ID is not present in the fresh inventory; no disable performed.";
            if (!SameLogin(actual, expected) || actual.Roles.Length != 0)
                return "New login identity changed; automatic disable blocked. Inspect security immediately.";
            if (!actual.Disabled)
                await SecurityCommandAsync(connection, LoginIdentityGuard(expected) + "ALTER LOGIN " +
                    QuoteIdentifier(expected.Name) + " DISABLE;", CancellationToken.None);
            var verified = (await ReadSecurityLoginsAsync(connection, CancellationToken.None)).SingleOrDefault(x => x.Id == expected.Id);
            return verified is not null && SameLogin(verified, expected) && verified.Disabled
                ? "The exact newly created login was disabled and verified; its mapping was retained for review."
                : "New login disabled state is not verified. Inspect security immediately.";
        }
        catch { return "New login disabled state could not be verified. Inspect security immediately."; }
    }

    internal static async Task<SecurityReceipt> CreateSecurityLoginAsync(SqlUtilityConnectionSpec spec, SecuritySnapshot approved,
        string name, string password, bool mapDatabase, string rolePreset, CancellationToken ct)
    {
        SqlUtilitySecurityPolicy.RequireNewPrincipalName(name);
        SqlUtilityInstanceService.ValidatePassword(password);
        SecretRedactor.Register(password);
        var roles = mapDatabase ? SqlUtilitySecurityPolicy.Roles(rolePreset) : Array.Empty<string>();
        await using var connection = await OpenLocalAdminAsync(spec, approved.Server, ct);
        var mode = await SecurityModeAsync(connection, ct);
        if (!mode.Mixed) throw new IOException("SQL Authentication requires Mixed Mode; this command does not change server authentication settings.");
        if ((await ReadSecurityLoginsAsync(connection, ct)).Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Login name already exists. No existing login will be changed.");
        if (mapDatabase) await RequireSecurityDatabaseAsync(connection, approved, ct);
        ct.ThrowIfCancellationRequested();

        SecurityLogin? created = null;
        SecurityUser? mapped = null;
        bool transactionFailed = false, commitAttempted = false;
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(CancellationToken.None))
        {
            try
            {
                if (mapDatabase) await RequireSecurityDatabaseAsync(connection, approved, CancellationToken.None, transaction);
                if ((await ReadSecurityLoginsAsync(connection, CancellationToken.None, transaction)).Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Login name now exists.");
                var defaultDb = mapDatabase ? approved.Database!.Name : "master";
                await SecurityCommandAsync(connection, "CREATE LOGIN " + QuoteIdentifier(name) +
                    " WITH PASSWORD=" + Literal(password) + ", DEFAULT_DATABASE=" + QuoteIdentifier(defaultDb) +
                    ", CHECK_POLICY=ON, CHECK_EXPIRATION=OFF;", CancellationToken.None, transaction, containsPassword: true);
                created = (await ReadSecurityLoginsAsync(connection, CancellationToken.None, transaction)).SingleOrDefault(x => x.Name == name);
                if (created is null || !created.Ordinary || !created.PasswordPolicy || created.Expiration || created.DefaultDatabase != defaultDb)
                    throw new IOException("Created login did not verify its requested identity, policy and lack of server roles.");
                if (mapDatabase) mapped = await CreateMappedUserAsync(connection, approved, created, name, roles, transaction);
                commitAttempted = true;
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch
            {
                transactionFailed = true;
                try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
            }
        }
        if (transactionFailed)
        {
            // Close the original transaction session before checking an
            // uncertain commit. Only the exact captured new SID/ID can be
            // disabled, as already authorized by the creation preview.
            await connection.DisposeAsync();
            var recovery = commitAttempted && created is not null
                ? await DisableNewLoginAsync(spec, approved, created)
                : "No committed login identity was established; review the catalog.";
            throw new IOException("Login/user transaction did not confirm. " + recovery + " No automatic retry or DROP.");
        }

        if (created is null) throw new IOException("Created login identity was not established.");
        try { await VerifyNewLoginAsync(spec, approved, created, mapped, password); }
        catch
        {
            var recovery = await DisableNewLoginAsync(spec, approved, created);
            throw new IOException("Login was created but fresh authentication or requested online database access did not verify. " + recovery);
        }
        return new(mapped is null
            ? "New SQL login verified. No explicit user database mapping; no access to other online user databases was observed."
            : "New SQL login and mapped database user verified. Only the selected online user database was accessible at verification. " +
                "System databases and public/guest policy remain governed by SQL Server.");
    }

    internal static async Task<SecurityReceipt> MapSecurityUserAsync(SqlUtilityConnectionSpec spec, SecuritySnapshot approved,
        SecurityLogin login, string user, string rolePreset, CancellationToken ct)
    {
        SqlUtilitySecurityPolicy.RequireNewPrincipalName(user);
        var roles = SqlUtilitySecurityPolicy.Roles(rolePreset);
        await using var connection = await OpenLocalAdminAsync(spec, approved.Server, ct);
        await RequireLoginAsync(connection, login, ct);
        await RequireSecurityDatabaseAsync(connection, approved, ct);
        ct.ThrowIfCancellationRequested();
        SecurityUser mapped;
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(CancellationToken.None))
        {
            try
            {
                await RequireLoginAsync(connection, login, CancellationToken.None, transaction);
                mapped = await CreateMappedUserAsync(connection, approved, login, user, roles, transaction);
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
                throw new IOException("User mapping transaction did not confirm; inspect actual security state. " + SecretRedactor.Redact(ex.Message), ex);
            }
        }
        await VerifyMappedUserAsync(spec, approved, mapped, CancellationToken.None);
        return new("Mapped user and explicit database roles verified. Other existing login permissions were not changed or claimed absent.");
    }

    internal static async Task<SecurityReceipt> ChangeDatabaseRoleAsync(SqlUtilityConnectionSpec spec, SecuritySnapshot approved,
        SecurityUser user, string role, bool grant, CancellationToken ct)
    {
        if (!user.MappedSqlUser) throw new IOException("Only an existing mapped SQL user qualifies.");
        var next = SqlUtilitySecurityPolicy.ApplyRole(DirectRoles(user.Roles), role, grant);
        var login = approved.Logins.SingleOrDefault(x => x.Sid == user.Sid && x.Ordinary)
            ?? throw new IOException("Selected user does not map to a verified ordinary SQL login.");
        await using var connection = await OpenLocalAdminAsync(spec, approved.Server, ct);
        await RequireLoginAsync(connection, login, ct);
        await RequireSecurityDatabaseAsync(connection, approved, ct);
        ct.ThrowIfCancellationRequested();
        SecurityUser changed;
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(CancellationToken.None))
        {
            try
            {
                await RequireLoginAsync(connection, login, CancellationToken.None, transaction);
                await UseSecurityDatabaseAsync(connection, approved, CancellationToken.None, transaction);
                var actual = (await ReadSecurityUsersAsync(connection, CancellationToken.None, transaction)).SingleOrDefault(x => x.Id == user.Id);
                if (actual is null || actual != user) throw new IOException("Selected database user or membership changed.");
                await SecurityCommandAsync(connection, "ALTER ROLE " + QuoteIdentifier(SqlUtilitySecurityPolicy.RequireRole(role)) +
                    (grant ? " ADD MEMBER " : " DROP MEMBER ") + QuoteIdentifier(user.Name) + ";",
                    CancellationToken.None, transaction);
                changed = (await ReadSecurityUsersAsync(connection, CancellationToken.None, transaction)).SingleOrDefault(x => x.Id == user.Id)
                    ?? throw new IOException("Database user disappeared.");
                if (!SameUser(changed, user) || !DirectRoles(changed.Roles).SequenceEqual(next))
                    throw new IOException("Direct role membership postcondition failed.");
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                try { await transaction.RollbackAsync(CancellationToken.None); } catch { }
                throw new IOException("Role change transaction did not confirm; inspect actual security state. " + SecretRedactor.Redact(ex.Message), ex);
            }
        }
        await VerifyMappedUserAsync(spec, approved, changed, CancellationToken.None);
        return new((grant ? "Granted " : "Revoked ") + role + " in " + approved.Database!.Name +
            ". Other direct/inherited permissions were not changed.");
    }

    internal static async Task<SecurityReceipt> ResetSecurityLoginAsync(SqlUtilityConnectionSpec spec, SecuritySnapshot approved,
        SecurityLogin login, string password, CancellationToken ct)
    {
        SqlUtilityInstanceService.ValidatePassword(password);
        SecretRedactor.Register(password);
        await using var connection = await OpenLocalAdminAsync(spec, approved.Server, ct);
        var mode = await SecurityModeAsync(connection, ct);
        if (!mode.Mixed) throw new IOException("SQL Authentication is not enabled on this instance.");
        await RequireLoginAsync(connection, login, ct);
        ct.ThrowIfCancellationRequested();
        try
        {
            await SecurityCommandAsync(connection, LoginIdentityGuard(login) + "ALTER LOGIN " + QuoteIdentifier(login.Name) +
                " WITH PASSWORD=" + Literal(password) + (login.PasswordPolicy ? " UNLOCK;" : ";"),
                CancellationToken.None, containsPassword: true);
            await using var fresh = await OpenVerifiedAsync(spec.ForSqlLogin(login.Name, password), approved.Server, "master", CancellationToken.None);
            await RequireFreshLoginIdentityAsync(fresh, login, CancellationToken.None);
            await using var admin = await OpenLocalAdminAsync(spec, approved.Server, CancellationToken.None);
            await RequireLoginAsync(admin, login, CancellationToken.None);
            return new("Login password changed; fresh nonpooled SQL authentication and login SID verified. Existing mappings and roles unchanged.");
        }
        catch
        {
            throw new IOException("Password reset did not fully verify. New password may already be active. Inspect the exact login before retrying.");
        }
    }
}
