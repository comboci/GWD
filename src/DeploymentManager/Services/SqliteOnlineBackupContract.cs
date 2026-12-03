using System.Security.Cryptography;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Database-only backup. Deliberately incompatible with RecoveryPointManifest:
// no application/asset snapshot, no automatic deployment rollback authority.
public sealed record SqliteOnlineBackupManifest(int SchemaVersion,string Kind,string Id,DateTimeOffset CreatedUtc,
    string Project,string Site,string Pool,string DatabaseBinding,string SourceFile,string File,long Bytes,string Sha256);
public sealed record SqliteOnlineBackupInspection(SqliteOnlineBackupManifest Manifest,string ManifestSha256);

public static class SqliteOnlineBackupContract
{
    public const string ManifestName="sqlite-online-backup.json";
    public const string SnapshotName="snapshot.db";
    public const string Kind="SQLITE_DATABASE_ONLY_ONLINE_V1";
    public const string DrillReceiptName="sqlite-online-restore-drill.json";
    private static readonly StringComparer Paths=StringComparer.OrdinalIgnoreCase;

    public static string RequireSelection(DeploymentProfile profile)
    {
        if(profile.DatabaseMode!=DatabaseContract.Local||profile.DatabaseProvider!="SQLite")
            throw new IOException("Online database-only backup is available only for an explicitly selected local SQLite database.");
        return DatabaseContract.ValidateLocalFileSelection(profile);
    }

    private static string ScopedRoot(DeploymentProfile profile,string kind)
    {
        _=RequireSelection(profile);
        var key=RecoveryPointContract.ProjectKey(profile);
        var root=DeploymentPathSafety.RequireExclusiveLocalTarget(Path.Combine(ProjectStorage.DatabaseBase(profile),kind,key));
        RecoveryPointContract.RequireSeparateFromProject(profile,root);
        DeploymentPathSafety.RequireSeparate(root,RecoveryPointContract.Root(profile));
        DeploymentPathSafety.RequireSeparate(root,RecoveryPointContract.DrillRoot(profile));
        return root;
    }

    public static string Root(DeploymentProfile profile)=>ScopedRoot(profile,"GWD-SQLiteOnlineBackups");
    public static string DrillRoot(DeploymentProfile profile)=>ScopedRoot(profile,"GWD-SQLiteOnlineDrills");

    public static string RequireFolder(DeploymentProfile profile,string folder)
    {
        var full=DeploymentPathSafety.Normalize(folder);
        if(!Paths.Equals(Path.GetDirectoryName(full),Root(profile))||!Guid.TryParseExact(Path.GetFileName(full),"N",out _))
            throw new IOException("Select a database-only backup directly inside this project's SQLite online backup folder.");
        return full;
    }

    internal static void VerifyIdentity(DeploymentProfile profile,string folder,SqliteOnlineBackupManifest manifest)
    {
        var source=RequireSelection(profile);
        if(manifest.SchemaVersion!=1||manifest.Kind!=Kind||manifest.Id!=Path.GetFileName(RequireFolder(profile,folder))||
            !Paths.Equals(manifest.Project,profile.ApplicationName)||!Paths.Equals(manifest.Site,profile.SiteName)||
            !Paths.Equals(manifest.Pool,profile.AppPoolName)||manifest.DatabaseBinding!=RecoveryPointContract.DatabaseBinding(profile)||
            !Paths.Equals(manifest.SourceFile,source)||manifest.File!=SnapshotName||manifest.Bytes<100||
            manifest.Sha256 is null||manifest.Sha256.Length!=64||!manifest.Sha256.All(Uri.IsHexDigit))
            throw new IOException("SQLite online backup identity or project/database binding mismatch.");
    }

    internal static void RequireOnlyFiles(string folder,bool completed)
    {
        DeploymentPathSafety.RequirePlainTree(folder);
        var expected=completed?new[]{SnapshotName,ManifestName}:new[]{SnapshotName};
        var actual=Directory.EnumerateFileSystemEntries(folder).Select(p=>
        {
            if((File.GetAttributes(p)&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
                throw new IOException("Unexpected entry in SQLite online backup.");
            return Path.GetFileName(p);
        }).ToArray();
        if(actual.Length!=expected.Length||!actual.ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            throw new IOException("SQLite online backup file inventory mismatch; incomplete or unexpected files.");
    }

    internal static (long Bytes,string Sha256) VerifySnapshot(string path,CancellationToken ct)
    {
        path=DeploymentPathSafety.Normalize(path);
        using var lease=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        SqliteSnapshotIntegrity.Verify(path,ct);
        return (lease.Length,Convert.ToHexString(SHA256.HashData(lease)));
    }

    internal static void VerifyPayload(DeploymentProfile profile,string folder,SqliteOnlineBackupManifest manifest,CancellationToken ct)
    {
        VerifyIdentity(profile,folder,manifest);
        RequireOnlyFiles(folder,completed:true);
        var actual=VerifySnapshot(DeploymentPathSafety.RelativeFile(folder,SnapshotName),ct);
        if(actual.Bytes!=manifest.Bytes||!Paths.Equals(actual.Sha256,manifest.Sha256))
            throw new IOException("SQLite online backup SHA256 or length differs from its completed receipt.");
    }
}
