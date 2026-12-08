using GenericWeb.DeploymentManager.Models;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

internal enum SqlDatabaseAdvisoryState { NotConfigured, Reachable, Absent, ServerReachableDatabaseUnverified, ConnectionFailed }

internal sealed record SqlDatabaseAdvisoryResult(SqlDatabaseAdvisoryState State, string Detail);

// Independent read-only target check, not an administrative/deploy check.
internal static class SqlDatabaseAdvisoryProbe
{
    internal static SqlConnectionStringBuilder BuildConnection(DeploymentProfile profile, string declared, bool forProbe = true)
        => BuildConnection(profile, declared, forProbe, allowMissingPassword: false);

    internal static SqlConnectionStringBuilder BuildConnection(DeploymentProfile profile, string declared, bool forProbe, bool allowMissingPassword)
    {
        DatabaseContract.RequireSelection(profile);
        if (!DatabaseContract.NeedsSql(profile) || string.IsNullOrWhiteSpace(profile.SqlInstance))
            throw new InvalidOperationException("Select the SQL Server instance and application database.");
        var builder = new SqlConnectionStringBuilder(declared);
        if (!string.IsNullOrWhiteSpace(builder.AttachDBFilename) || builder.UserInstance ||
            builder.Authentication != SqlAuthenticationMethod.NotSpecified)
            throw new InvalidOperationException("This connection requires a provider-specific check.");
        // Preserve declared transport settings. Never send a source password
        // to an explicitly different target or silently switch authentication.
        var sameEndpoint = string.Equals(builder.DataSource, profile.SqlInstance, StringComparison.OrdinalIgnoreCase);
        var sameSourceCredential = sameEndpoint &&
            string.Equals(builder.InitialCatalog, profile.DatabaseName, StringComparison.OrdinalIgnoreCase) &&
            !builder.IntegratedSecurity && !profile.UseWindowsAuthentication &&
            string.Equals(builder.UserID, profile.SqlUserName, StringComparison.Ordinal);
        var password = profile.SqlCredentialConfigured ? profile.SqlPassword : sameSourceCredential ? builder.Password : "";
        if (!profile.UseWindowsAuthentication && !allowMissingPassword &&
            (string.IsNullOrWhiteSpace(profile.SqlUserName) || string.IsNullOrEmpty(password)))
            throw new InvalidOperationException("SQL credentials are not configured for this exact target.");
        SecretRedactor.Register(password);
        if (!sameEndpoint) builder.FailoverPartner = "";
        builder.DataSource = profile.SqlInstance;
        builder.InitialCatalog = profile.DatabaseName;
        builder.IntegratedSecurity = profile.UseWindowsAuthentication;
        builder.UserID = profile.UseWindowsAuthentication ? "" : profile.SqlUserName;
        builder.Password = profile.UseWindowsAuthentication ? "" : password;
        if (forProbe)
        {
            builder.ConnectTimeout = Math.Max(8, Math.Min(builder.ConnectTimeout, 30));
            builder.ConnectRetryCount = 0;
            builder.Pooling = false;
            builder.PersistSecurityInfo = false;
            builder.ApplicationName = "GWD SQL Database Utility";
        }
        return builder;
    }

    internal static SqlConnectionStringBuilder BuildConnection(DeploymentProfile profile) =>
        BuildConnection(profile, DatabaseContract.SelectedConnection(profile));

    internal static string DescribeFailure(SqlException error)
    {
        var hint = error.Number switch
        {
            18456 or 18452 => "Check the selected authentication method and login permissions.",
            4060 or 911 or 916 => "Check the catalog name and the selected login's access.",
            0 or -2 or 2 or 26 or 40 or 53 or 10060 or 10061 =>
                "Check the SQL instance, running service, connection route and TLS settings.",
            _ => ""
        };
        return $"SQL error {error.Number}: {SecretRedactor.Redact(error.Message)}" +
            (hint.Length == 0 ? "" : "\r\n" + hint);
    }

    internal static async Task<SqlDatabaseAdvisoryResult> CheckAsync(DeploymentProfile profile, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SqlConnectionStringBuilder builder;
        try { builder = BuildConnection(profile); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException)
        { return new(SqlDatabaseAdvisoryState.NotConfigured, SecretRedactor.Redact(ex.Message)); }
        catch (Exception)
        { return new(SqlDatabaseAdvisoryState.NotConfigured, "Selected connection or credentials are incomplete. Check the declared connection key and exact target."); }

        try
        {
            await using var target = new SqlConnection(builder.ConnectionString);
            await target.OpenAsync(ct);
            return new(SqlDatabaseAdvisoryState.Reachable, "Server reachable; selected database opened using the effective application connection. Schema and IIS identity are not verified.");
        }
        catch (OperationCanceledException) { throw; }
        catch (SqlException ex)
        {
            // A login/catalog error does not prove a missing database.
            // Only a privileged metadata read may distinguish absence.
            try
            {
                var catalog = builder.InitialCatalog;
                builder.InitialCatalog = "master";
                await using var master = new SqlConnection(builder.ConnectionString);
                await master.OpenAsync(ct);
                await using var query = master.CreateCommand();
                query.CommandTimeout = 5;
                query.CommandText = """
SELECT CASE WHEN DB_ID(@db) IS NOT NULL THEN 1
 WHEN IS_SRVROLEMEMBER('sysadmin')=1 OR HAS_PERMS_BY_NAME(NULL,NULL,'ALTER ANY DATABASE')=1 THEN 0
 ELSE -1 END;
""";
                query.Parameters.AddWithValue("@db", catalog);
                var state = Convert.ToInt32(await query.ExecuteScalarAsync(ct));
                return state == 0 && (ex.Number is 4060 or 911 or 916)
                    ? new(SqlDatabaseAdvisoryState.Absent, "Server reached; selected database does not exist. Create it explicitly in SQL Database Utility.")
                    : new(SqlDatabaseAdvisoryState.ServerReachableDatabaseUnverified, "Server reachable; selected database connection failed. " + DescribeFailure(ex));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            { return new(SqlDatabaseAdvisoryState.ConnectionFailed, "Server access not verified. " + DescribeFailure(ex)); }
        }
        catch (Exception)
        { return new(SqlDatabaseAdvisoryState.ConnectionFailed, "Selected database connection failed. Check SQL Database Utility."); }
    }
}
