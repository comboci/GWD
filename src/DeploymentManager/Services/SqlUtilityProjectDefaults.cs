using GenericWeb.DeploymentManager.Models;
using Microsoft.Data.SqlClient;

namespace GenericWeb.DeploymentManager.Services;

// Transient, non-serialized UI defaults, not a SQL session or an authorization
// to connect. Deliberately not a record (no generated secret-bearing ToString).
internal sealed class SqlUtilityProjectDefaults
{
    internal string Project { get; }
    internal string Server { get; }
    internal bool Integrated { get; }
    internal string User { get; }
    internal string Password { get; }
    internal bool TrustCertificate { get; }
    internal string Database { get; }

    internal string ConnectionString { get; }

    private SqlUtilityProjectDefaults(string project, SqlConnectionStringBuilder connection)
    {
        Project = project;
        Server = connection.DataSource;
        Integrated = connection.IntegratedSecurity;
        User = Integrated ? "" : connection.UserID;
        Password = Integrated ? "" : connection.Password;
        TrustCertificate = connection.TrustServerCertificate;
        Database = connection.InitialCatalog;
        // The session supplies the password from its masked input at Connect.
        // Keep every provider transport option without a second saved credential.
        connection.Remove("Password");
        ConnectionString = connection.ConnectionString;
    }

    internal static SqlUtilityProjectDefaults? TryCreate(DeploymentProfile profile)
    {
        if (!DatabaseContract.NeedsSql(profile) || string.IsNullOrWhiteSpace(profile.ConnectionStringName))
            return null;
        var folder = profile.BuildMode == "Prepared IIS Publish" ? profile.ReadyPublishFolder : profile.SourceFolder;
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            return FromDeclared(profile, DatabaseContract.SelectedConnection(profile));
        }
        catch (Exception)
        {
            // Invalid or incomplete selection leaves the independent utility
            // usable. Never display an exception that may include a credential.
            return null;
        }
    }

    internal static SqlUtilityProjectDefaults? FromDeclared(DeploymentProfile profile, string declared)
    {
        if (!DatabaseContract.NeedsSql(profile)) return null;
        // Reuse the deployment resolver: Production takes precedence, an
        // explicit session credential wins, and a source password is allowed
        // only for the exact selected endpoint, login and catalog.
        var effective = SqlDatabaseAdvisoryProbe.BuildConnection(profile, declared, forProbe: false, allowMissingPassword: true);
        return new(string.IsNullOrWhiteSpace(profile.ApplicationName) ? "selected project" : profile.ApplicationName,
            effective);
    }
}
