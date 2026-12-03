using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// A completed recovery point is not permission to overwrite production. The
// manifest has no credentials; protect the backup tree with appropriate ACLs.
public sealed record RecoveryDatabaseSnapshot(string State,string Provider,string File,string SqlServer,string Database,string BackupSetId,string DatabaseGuid);
public sealed record RecoveryPointManifest(int SchemaVersion,string Id,string Attempt,DateTimeOffset CreatedUtc,
    string Project,string Site,string Pool,string HostingRoot,string PreviousPhysicalPath,string DatabaseBinding,
    RecoveryDatabaseSnapshot Database,Dictionary<string,string> Inventory)
{
    public Dictionary<string,string>? DatabaseInventory { get; init; }
}
public sealed record RecoveryDrillResult(string Folder,string ApplicationFolder,string DatabaseFile,string RestoredSqlDatabase,string Detail);
public sealed record RecoveryPointInspection(RecoveryPointManifest Manifest,string ManifestSha256);

public static class RecoveryPointContract
{
    public const string ManifestName="recovery-point.json";
    public const string PayloadName="payload";
    public const string DrillReceiptName="restore-drill.json";
    private static readonly StringComparer Paths=StringComparer.OrdinalIgnoreCase;

    private static string Digest(IEnumerable<string> values) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(values))));

    public static string DatabaseBinding(DeploymentProfile profile)
    {
        DatabaseContract.RequireSelection(profile);
        return Digest(new[]{profile.DatabaseMode,profile.DatabaseProvider,profile.ConnectionStringName,
            profile.SqlInstance,profile.DatabaseName,profile.DatabaseFilePath});
    }

    internal static string ProjectKey(DeploymentProfile p)=>Digest(new[]{p.ApplicationName,p.SiteName,p.AppPoolName,
        DeploymentPathSafety.Normalize(p.HostingRoot)}.Select(x=>x.ToUpperInvariant()));

    public static string Root(DeploymentProfile p)=>DeploymentPathSafety.Normalize(Path.Combine(
        DeploymentPathSafety.RequireExclusiveLocalTarget(ProjectStorage.RecoveryBase(p)),"GWD-RecoveryPoints",ProjectKey(p)));

    public static string DrillRoot(DeploymentProfile p)=>DeploymentPathSafety.Normalize(Path.Combine(
        DeploymentPathSafety.RequireExclusiveLocalTarget(ProjectStorage.RecoveryBase(p)),"GWD-RestoreDrills",ProjectKey(p)));

    internal static string ExternalDatabaseFolder(DeploymentProfile p, string id)
    {
        if (string.IsNullOrWhiteSpace(p.DatabaseBackupRoot) || !Guid.TryParseExact(id, "N", out _))
            throw new IOException("Select the database backup root for this recovery point.");
        return DeploymentPathSafety.Normalize(Path.Combine(DeploymentPathSafety.RequireExclusiveLocalTarget(p.DatabaseBackupRoot),
            "GWD-RecoveryDatabases", ProjectKey(p), id));
    }

    internal static string DatabasePayload(DeploymentProfile p, string point, RecoveryPointManifest manifest) =>
        manifest.SchemaVersion == 2 ? ExternalDatabaseFolder(p, manifest.Id) : DeploymentPathSafety.RelativeFile(point, PayloadName);

    public static void RequireSeparateFromProject(DeploymentProfile p,string root)
    {
        foreach(var path in new[]{p.HostingRoot,p.SourceFolder,p.ReadyPublishFolder,p.WorkspaceRoot,p.DeploymentRepositoryFolder,
            p.InstallerCacheFolder,p.DatabaseCreationDirectory,p.DataProtectionKeyRingPath,
            Path.Combine(p.DeploymentRoot,"Staging"),Path.Combine(p.DeploymentRoot,"BuildPackages"),
            Path.Combine(p.DeploymentRoot,"Backups"),ProjectStorage.Data(p)}
            .Where(x=>!string.IsNullOrWhiteSpace(x)))
            DeploymentPathSafety.RequireSeparate(root,path);
        if(p.DatabaseMode==DatabaseContract.Local&&!string.IsNullOrWhiteSpace(p.DatabaseFilePath))
            DeploymentPathSafety.RequireSeparate(root,Path.GetDirectoryName(Path.GetFullPath(p.DatabaseFilePath))!);
    }

    internal static string WriteComplete<T>(string path,T value)
    {
        path=DeploymentPathSafety.Normalize(path);
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        string hash;
        using(var stream=new FileStream(temporary,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
        {
            JsonSerializer.Serialize(stream,value,new JsonSerializerOptions{WriteIndented=true});
            if(stream.Length is <1 or >32*1024*1024)
                throw new IOException("Recovery receipt exceeds the supported reader size; incomplete files retained.");
            stream.Flush(true);
            stream.Position=0;
            hash=Convert.ToHexString(SHA256.HashData(stream));
        }
        // Never replace an existing completion receipt.
        File.Move(temporary,path);
        return hash;
    }

    public static string RequirePointFolder(DeploymentProfile p,string folder)
    {
        var root=Root(p);
        var full=DeploymentPathSafety.Normalize(folder);
        if(!Paths.Equals(Path.GetDirectoryName(full),root)||!Guid.TryParseExact(Path.GetFileName(full),"N",out _))
            throw new IOException("Select a recovery point directly inside the current project's recovery folder.");
        return full;
    }

    internal static void VerifyIdentity(DeploymentProfile p,string folder,RecoveryPointManifest m)
    {
        var full=RequirePointFolder(p,folder);
        if(m.SchemaVersion is not (1 or 2) || (m.SchemaVersion == 2) != (m.DatabaseInventory is not null) ||m.Id!=Path.GetFileName(full)||string.IsNullOrWhiteSpace(m.Attempt)||
            !Paths.Equals(m.Project,p.ApplicationName)||!Paths.Equals(m.Site,p.SiteName)||!Paths.Equals(m.Pool,p.AppPoolName)||
            !Paths.Equals(DeploymentPathSafety.Normalize(m.HostingRoot),DeploymentPathSafety.Normalize(p.HostingRoot))||
            m.DatabaseBinding!=DatabaseBinding(p)||m.Database is null||m.Inventory is null)
            throw new IOException("Recovery point ownership or database selection differs from the selected project.");
        var db=m.Database;
        var valid=db.State switch
        {
            "NoDatabase"=>p.DatabaseMode==DatabaseContract.None&&db.Provider==""&&db.File=="",
            "Absent"=>p.DatabaseMode!=DatabaseContract.None&&db.File==""&&
                db.Provider==(DatabaseContract.NeedsSql(p)?"SqlServer":p.DatabaseProvider),
            "SqlServer"=>DatabaseContract.NeedsSql(p)&&db.Provider=="SqlServer"&&db.File=="database/database.bak"&&
                !string.IsNullOrWhiteSpace(db.SqlServer)&&Paths.Equals(db.Database,p.DatabaseName)&&
                Guid.TryParse(db.BackupSetId,out _)&&Guid.TryParse(db.DatabaseGuid,out _),
            "File"=>p.DatabaseMode==DatabaseContract.Local&&db.Provider==p.DatabaseProvider&&
                db.File=="database/database"+Path.GetExtension(p.DatabaseFilePath).ToLowerInvariant(),
            _=>false
        };
        if(!valid)throw new IOException("Unsupported or mismatched database snapshot receipt.");
        var previous=DeploymentPathSafety.Normalize(m.PreviousPhysicalPath);
        if(!DeploymentPathSafety.Contains(DeploymentPathSafety.Normalize(p.HostingRoot),previous))
            throw new IOException("Recovery point previous payload is outside the project hosting root.");
        if(!m.Inventory.ContainsKey("D:application")||!m.Inventory.TryGetValue("D:.",out var rootHash)||rootHash!="")
            throw new IOException("Recovery point application inventory is missing.");
        if(db.File.Length>0&&!(m.DatabaseInventory ?? m.Inventory).Keys.Any(x=>Paths.Equals(x,"F:"+db.File.Replace('/',Path.DirectorySeparatorChar))))
            throw new IOException("Recovery point database artifact is missing.");
    }

    internal static Dictionary<string,string> ApplicationInventory(RecoveryPointManifest manifest)
    {
        var result=new Dictionary<string,string>(Paths){{"D:.",""}};
        var prefix="application"+Path.DirectorySeparatorChar;
        foreach(var (key,hash) in manifest.Inventory)
        {
            if(key.Length>2&&key[2..].StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                result.Add(key[..2]+key[(2+prefix.Length)..],hash);
        }
        return result;
    }

    internal static string DatabaseArtifactHash(RecoveryPointManifest manifest)
    {
        var key="F:"+manifest.Database.File.Replace('/',Path.DirectorySeparatorChar);
        var matches=(manifest.DatabaseInventory ?? manifest.Inventory).Where(x=>Paths.Equals(x.Key,key)).ToArray();
        if(matches.Length!=1)throw new IOException("Recovery database artifact SHA256 is missing or ambiguous.");
        return matches[0].Value;
    }

    // File DB copies require exclusive read access and no pending WAL, rollback
    // journal or Access lock file. No checkpoint, provider command or write is
    // performed on the original. This is physical-byte verification, not DBCC.
    public static void RequireNoFileDatabaseSidecars(string file,string provider)
    {
        var paths=provider switch
        {
            "SQLite"=>new[]{file+"-wal",file+"-shm",file+"-journal"},
            "Access"=>new[]{Path.ChangeExtension(file,".ldb"),Path.ChangeExtension(file,".laccdb")},
            _=>throw new IOException("Unsupported file database provider.")
        };
        foreach(var path in paths)
        {
            DeploymentPathSafety.Normalize(path);
            try{_=File.GetAttributes(path);}
            catch(FileNotFoundException){continue;}
            catch(DirectoryNotFoundException){continue;}
            throw new IOException("Database transaction/lock sidecar exists; clean shutdown or provider-specific backup required. No sidecar was removed.");
        }
    }

    public static void CopyExclusiveFileDatabase(string source,string destination,string provider,CancellationToken ct=default)
    {
        source=DeploymentPathSafety.Normalize(source);destination=DeploymentPathSafety.Normalize(destination);
        DeploymentPathSafety.RequireSeparate(source,destination);
        RequireNoFileDatabaseSidecars(source,provider);
        using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.None);
        RequireNoFileDatabaseSidecars(source,provider);
        if(input.Length==0)throw new IOException("Cannot snapshot an empty database file.");
        if(provider=="SQLite")
        {
            var header=new byte[16];
            if(input.Length<100)throw new IOException("Incomplete SQLite header.");
            input.ReadExactly(header);
            if(!header.SequenceEqual(Encoding.ASCII.GetBytes("SQLite format 3\0")))throw new IOException("Invalid SQLite file signature.");
            input.Position=0;
        }
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using(var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            var buffer=new byte[128*1024];long count=0;
            while(true)
            {
                ct.ThrowIfCancellationRequested();
                int n=input.Read(buffer,0,buffer.Length);if(n==0)break;
                count=checked(count+n);output.Write(buffer,0,n);hash.AppendData(buffer.AsSpan(0,n));
            }
            if(count!=input.Length)throw new IOException("Database file length changed during exclusive copy.");
            output.Flush(true);
        }
        RequireNoFileDatabaseSidecars(source,provider);
        if(Convert.ToHexString(hash.GetHashAndReset())!=WorkspaceSynchronizer.Hash(destination))
            throw new IOException("Database copy SHA256 mismatch.");
        // Verify only the new isolated copy. The source remains exclusively held;
        // SQLite application schema/FK policy is deliberately not inferred.
        if(provider=="SQLite")SqliteSnapshotIntegrity.Verify(destination,ct);
    }
}
