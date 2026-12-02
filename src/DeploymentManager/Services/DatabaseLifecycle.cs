using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// One database lifecycle for the ordinary wizard and CLI. Dispatch is by
// provider capability, never application name. Legacy specialized deployment
// remains fail-closed until its stronger contracts are represented here.
public static class DatabaseLifecycle
{
    public sealed record Placement(bool Existing,string Detail);

    public static async Task<Placement> RequirePlacementAsync(DeploymentProfile profile,SqlServerService sql,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        DatabaseContract.RequireSelection(profile);
        if(profile.BuildMode=="Fast Local Test"||profile.DatabaseMode==DatabaseContract.None)
            return new(false,"Database preparation not applicable.");
        if(profile.DatabaseMode==DatabaseContract.Local)
        {
            var path=DatabaseContract.RequireLocalFile(profile);
            return new(File.Exists(path),"Local database placement checked; no file created.");
        }
        if(!DatabaseContract.NeedsSql(profile))
            throw new InvalidOperationException("No supported database lifecycle for the selected provider.");
        var placement=await sql.InspectDatabasePlacementAsync(profile,ct);
        ct.ThrowIfCancellationRequested();
        if(placement.Exists)return new(true,"Existing SQL database; physical file locations retained.");
        SqlServerService.RequireCreationSelection(profile);
        return new(false,"SQL database absent; explicit first-install placement confirmed.");
    }

    // The ordinary SQL provisioning service retains its existing SQL semantics.
    // File DBs are app-owned: GWD validates the location, never creates a dummy
    // file or fabricates a schema. Explicit separate initializer hooks, app
    // authentication and coordinated database snapshots are not yet enabled.
    internal static async Task PrepareAsync(DeploymentProfile profile,SqlServerService sql,CancellationToken ct)
    {
        await RequirePlacementAsync(profile,sql,ct);
        if(profile.BuildMode=="Fast Local Test"||profile.DatabaseMode==DatabaseContract.None)return;
        if(DatabaseContract.NeedsSql(profile))
            await sql.CreateDatabaseAndAppPoolLoginAsync(profile,ct);
        else if(profile.DatabaseMode==DatabaseContract.Local)
            _=DatabaseContract.RequireLocalFile(profile);
        else throw new InvalidOperationException("Unsupported database lifecycle.");
    }

    public static async Task<string> VerifyAfterStartupAsync(DeploymentProfile profile,SqlServerService sql,CancellationToken ct=default)
    {
        ct.ThrowIfCancellationRequested();
        DatabaseContract.RequireSelection(profile);
        if(profile.BuildMode=="Fast Local Test"||profile.DatabaseMode==DatabaseContract.None)
            return "Not applicable; no database required for this operation.";
        if(profile.DatabaseMode==DatabaseContract.Local)
        {
            _=DatabaseContract.RequireExistingLocalFile(profile);
            return profile.DatabaseProvider=="SQLite"
                ?"Selected SQLite file exists and its format header is readable. This is not a schema or integrity check."
                :"Selected Access file exists and is nonempty. Provider and schema acceptance remain separate.";
        }
        if(DatabaseContract.NeedsSql(profile))
        {
            if(!(await sql.InspectDatabasePlacementAsync(profile,ct)).Exists)
                throw new IOException("Selected SQL database was not found after application startup.");
            return "Selected SQL database exists. Application health and runtime identity are checked separately.";
        }
        throw new InvalidOperationException("Unsupported database lifecycle.");
    }
}
