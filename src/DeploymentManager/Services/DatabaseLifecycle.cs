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
        if(profile.DatabaseMode==DatabaseContract.External || profile.DatabaseProvider=="Access")
            return new(true,await DatabaseProviderProbe.VerifyAsync(profile,ct:ct));
        if(profile.DatabaseMode==DatabaseContract.Local)
        {
            var path=DatabaseContract.RequireLocalFile(profile);
            var startup=SqliteStartupInitialization.ReadRelativeFile(SqliteStartupInitialization.SourceFolder(profile),profile);
            if(startup is not null) SqliteStartupInitialization.ValidatePlacement(profile,path,startup);
            if (!File.Exists(path)) return new(false,startup is null
                ? "New SQLite location confirmed; application initializes the database."
                : "Declared one-time SQLite startup initialization; requires a new exclusive IIS target and explicit consent.");
            await Task.Run(()=>SqliteSnapshotIntegrity.OpenExistingReadOnly(path),ct);
            return new(true,"Existing SQLite database opened read-only; schema metadata was readable.");
        }
        if(!DatabaseContract.NeedsSql(profile))
            throw new InvalidOperationException("No supported database lifecycle for the selected provider.");
        var placement=await sql.InspectDatabasePlacementAsync(profile,ct);
        ct.ThrowIfCancellationRequested();
        if(placement.Exists)return new(true,"Existing SQL database; physical file locations retained.");
        SqlServerService.RequireCreationSelection(profile);
        return new(false,SqlServerService.HasCreationSelection(profile) && profile.DatabaseCreationPolicy=="Custom directory"
            ? "SQL database absent; selected custom directory validated. Database will be created at deploy."
            : "SQL database absent; SQL Server default storage will be used at deploy.");
    }

    // The ordinary SQL provisioning service retains its existing SQL semantics.
    // File DBs are app-owned: GWD validates the location, never creates a dummy
    // file or fabricates a schema. Declared one-time startup authorization is
    // handled by the activation owner, not by this placement service.
    internal static async Task PrepareAsync(DeploymentProfile profile,SqlServerService sql,CancellationToken ct,bool requireExistingSqlDatabase=false)
    {
        if(profile.DatabaseMode==DatabaseContract.External || profile.DatabaseProvider=="Access")return; // The selected published connection was checked at activation.
        if (!requireExistingSqlDatabase || !DatabaseContract.NeedsSql(profile)) await RequirePlacementAsync(profile,sql,ct);
        if(profile.BuildMode=="Fast Local Test"||profile.DatabaseMode==DatabaseContract.None)return;
        if(DatabaseContract.NeedsSql(profile))
            await sql.CreateDatabaseAndAppPoolLoginAsync(profile,ct,allowCreate:!requireExistingSqlDatabase);
        else if(profile.DatabaseMode==DatabaseContract.Local)
            _=DatabaseContract.RequireLocalFile(profile);
        else throw new InvalidOperationException("Unsupported database lifecycle.");
    }

    public static async Task<string> VerifyAfterStartupAsync(DeploymentProfile profile,SqlServerService sql,CancellationToken ct=default,string? publishedFolder=null)
    {
        ct.ThrowIfCancellationRequested();
        DatabaseContract.RequireSelection(profile);
        if(profile.BuildMode=="Fast Local Test"||profile.DatabaseMode==DatabaseContract.None)
            return "Not applicable; no database required for this operation.";
        if(profile.DatabaseMode==DatabaseContract.External || profile.DatabaseProvider=="Access")
            return await DatabaseProviderProbe.VerifyAsync(profile,publishedFolder,ct,verifyPublished:publishedFolder is not null);
        if(profile.DatabaseMode==DatabaseContract.Local)
        {
            var file=DatabaseContract.RequireExistingLocalFile(profile);
            await Task.Run(()=>SqliteSnapshotIntegrity.OpenExistingReadOnly(file),ct);
            return "Existing SQLite database opened read-only.";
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
