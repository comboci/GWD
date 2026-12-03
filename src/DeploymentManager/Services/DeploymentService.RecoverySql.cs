using Microsoft.Data.SqlClient;
using System.Globalization;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private sealed record RecoverySqlIdentity(string Server,string DatabaseGuid,long Bytes,bool Exists);
    private sealed record RecoverySqlFile(string Logical,string Kind,long Bytes);
    private static string SqlRecoveryIdentifier(string name)
    {
        if(string.IsNullOrWhiteSpace(name)||name.Length>128||name.Any(char.IsControl)||
            new[]{"master","model","msdb","tempdb","distribution"}.Contains(name,StringComparer.OrdinalIgnoreCase))
            throw new IOException("Recovery requires a named non-system SQL database.");
        return "["+name.Replace("]","]]")+"]";
    }

    private static string RecoverySqlLiteral(string text)=>"N'"+text.Replace("'","''")+"'";

    private async Task<SqlConnection> OpenRecoveryMasterAsync(DeploymentProfile p,CancellationToken ct)
    {
        if(SqlServerService.LocalSaRecoveryInstance(p.SqlInstance) is null)
            throw new IOException("Database snapshot/restore currently requires a literal local SQL Server instance. Remote backup paths are not inferred.");
        _=SqlRecoveryIdentifier(p.DatabaseName);
        var connection=await _sql.Connections.OpenAsync(p,"master",ct);
        try
        {
            await using var q=connection.CreateCommand();
            q.CommandText="SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ComputerNamePhysicalNetBIOS')),CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName'));";
            await using var r=await q.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)||r.IsDBNull(0)||r.IsDBNull(1)||
                !string.Equals(r.GetString(0),Environment.MachineName,StringComparison.OrdinalIgnoreCase)||
                !string.Equals(r.IsDBNull(2)?"MSSQLSERVER":r.GetString(2),SqlServerService.LocalSaRecoveryInstance(p.SqlInstance),StringComparison.OrdinalIgnoreCase))
                throw new IOException("SQL Server physical host or instance identity is not local and exact.");
            return connection;
        }
        catch{await connection.DisposeAsync();throw;}
    }

    private static async Task<RecoverySqlIdentity> InspectRecoverySqlAsync(SqlConnection c,string name,string backupRoot,CancellationToken ct,DeploymentProfile? profile=null)
    {
        _=SqlRecoveryIdentifier(name);
        string server;string guid="";bool exists;long bytes=0;
        await using(var q=c.CreateCommand())
        {
            q.CommandText="""
SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),d.database_id,d.state_desc,r.database_guid,
       CASE WHEN IS_SRVROLEMEMBER('sysadmin')=1 OR HAS_PERMS_BY_NAME(NULL,NULL,'ALTER ANY DATABASE')=1 THEN 1 ELSE 0 END
FROM (SELECT 1 AS x) anchor
LEFT JOIN sys.databases d ON d.name=@db
LEFT JOIN sys.database_recovery_status r ON r.database_id=d.database_id;
""";
            q.Parameters.AddWithValue("@db",name);
            await using var reader=await q.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct)||reader.IsDBNull(0))throw new IOException("SQL recovery identity unavailable.");
            server=reader.GetString(0);exists=!reader.IsDBNull(1);
            if(!exists&&reader.GetInt32(4)!=1)throw new IOException("SQL database absence is not proven.");
            if(exists)
            {
                if(reader.GetInt32(1)<=4||reader.IsDBNull(2)||reader.GetString(2)!="ONLINE"||reader.IsDBNull(3))
                    throw new IOException("SQL snapshot requires an online user database with a verified identity.");
                guid=reader.GetGuid(3).ToString("D");
            }
        }
        if(exists)
        {
            await using var q=c.CreateCommand();
            q.CommandText="SELECT physical_name,CONVERT(bigint,size)*8192,type FROM sys.master_files WHERE database_id=DB_ID(@db);";
            q.Parameters.AddWithValue("@db",name);
            await using var r=await q.ExecuteReaderAsync(ct);
            int files=0;
            while(await r.ReadAsync(ct))
            {
                if(r.GetByte(2) is not (0 or 1))throw new IOException("SQL backup/restore drill currently accepts ordinary data/log files only.");
                var physical=DeploymentPathSafety.Normalize(r.GetString(0));
                DeploymentPathSafety.RequireSeparate(backupRoot,physical);
                if(profile is not null)
                    foreach(var protectedTree in new[]{profile.HostingRoot,profile.SourceFolder,profile.ReadyPublishFolder,profile.WorkspaceRoot,
                        profile.DeploymentRepositoryFolder,Path.Combine(profile.DeploymentRoot,"Staging"),
                        Path.Combine(profile.DeploymentRoot,"BuildPackages"),Path.Combine(profile.DeploymentRoot,"Backups"),
                        profile.ApplicationBackupRoot,profile.DatabaseBackupRoot,profile.RecoveryBackupRoot,
                        RecoveryPointContract.Root(profile),RecoveryPointContract.DrillRoot(profile)}
                        .Where(x=>!string.IsNullOrWhiteSpace(x)))
                        DeploymentPathSafety.RequireSeparate(protectedTree,physical);
                bytes=checked(bytes+r.GetInt64(1));files++;
            }
            if(files==0||bytes<=0)throw new IOException("SQL physical file inventory unavailable.");
        }
        return new(server,guid,bytes,exists);
    }

    private static async Task<string> VerifyRecoverySqlBackupAsync(SqlConnection c,string path,string database,string server,string? expectedId,CancellationToken ct)
    {
        string id;
        await using(var q=c.CreateCommand())
        {
            q.CommandTimeout=600;q.CommandText="RESTORE HEADERONLY FROM DISK=@path;";
            q.Parameters.AddWithValue("@path",path);
            await using var r=await q.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)||Convert.ToInt32(r["BackupType"],CultureInfo.InvariantCulture)!=1||
                Convert.ToInt32(r["Position"],CultureInfo.InvariantCulture)!=1||
                !Convert.ToBoolean(r["HasBackupChecksums"],CultureInfo.InvariantCulture)||
                !Convert.ToBoolean(r["IsCopyOnly"],CultureInfo.InvariantCulture)||
                !string.Equals(Convert.ToString(r["DatabaseName"],CultureInfo.InvariantCulture),database,StringComparison.OrdinalIgnoreCase)||
                !string.Equals(Convert.ToString(r["ServerName"],CultureInfo.InvariantCulture),server,StringComparison.OrdinalIgnoreCase)||
                !Guid.TryParse(Convert.ToString(r["BackupSetGUID"],CultureInfo.InvariantCulture),out var backupId))
                throw new IOException("SQL backup header does not match the expected single full COPY_ONLY checksummed backup.");
            id=backupId.ToString("D");
            if(await r.ReadAsync(ct)||expectedId is not null&&!string.Equals(id,expectedId,StringComparison.OrdinalIgnoreCase))
                throw new IOException("SQL backup has multiple sets or unexpected backup identity.");
        }
        await using(var q=c.CreateCommand())
        {
            q.CommandTimeout=1800;q.CommandText="RESTORE VERIFYONLY FROM DISK=@path WITH FILE=1, CHECKSUM;";
            q.Parameters.AddWithValue("@path",path);
            await q.ExecuteNonQueryAsync(ct);
        }
        return id;
    }

    private async Task<RecoveryDatabaseSnapshot> CaptureSqlRecoveryAsync(DeploymentProfile p,string payload,CancellationToken ct)
    {
        await using var c=await OpenRecoveryMasterAsync(p,ct);
        var prior=await InspectRecoverySqlAsync(c,p.DatabaseName,payload,ct,p);
        if(!prior.Exists)
        {
            SqlServerService.RequireCreationSelection(p);
            return new("Absent","SqlServer","",prior.Server,p.DatabaseName,"","");
        }
        var dir=Path.Combine(payload,"database");Directory.CreateDirectory(dir);
        var path=DeploymentPathSafety.RelativeFile(payload,"database/database.bak");
        if(File.Exists(path)||Directory.Exists(path))throw new IOException("SQL backup destination already exists.");
        DeploymentCapacityGuard.Check(dir,prior.Bytes,null,0);
        await using(var q=c.CreateCommand())
        {
            q.CommandTimeout=1800;
            // Unique new file; no INIT, FORMAT, REPLACE or change to normal backup chain.
            q.CommandText="BACKUP DATABASE "+SqlRecoveryIdentifier(p.DatabaseName)+" TO DISK=@path WITH COPY_ONLY, CHECKSUM, STOP_ON_ERROR;";
            q.Parameters.AddWithValue("@path",path);
            await q.ExecuteNonQueryAsync(ct);
        }
        DeploymentPathSafety.Normalize(path);
        if(!File.Exists(path)||new FileInfo(path).Length==0)throw new IOException("SQL service backup file is not locally readable.");
        var id=await VerifyRecoverySqlBackupAsync(c,path,p.DatabaseName,prior.Server,null,ct);
        var after=await InspectRecoverySqlAsync(c,p.DatabaseName,payload,ct,p);
        if(!after.Exists||after.DatabaseGuid!=prior.DatabaseGuid||after.Server!=prior.Server)
            throw new IOException("SQL database identity changed during backup; artifact retained but not completed.");
        return new("SqlServer","SqlServer","database/database.bak",prior.Server,p.DatabaseName,id,prior.DatabaseGuid);
    }

    private async Task RequireRecoverySqlIdentityAsync(DeploymentProfile p,RecoveryDatabaseSnapshot snapshot,string payload,CancellationToken ct)
    {
        await using var c=await OpenRecoveryMasterAsync(p,ct);
        var actual=await InspectRecoverySqlAsync(c,p.DatabaseName,payload,ct,p);
        if(actual.Server!=snapshot.SqlServer||actual.Exists!=(snapshot.State=="SqlServer")||
            actual.Exists&&actual.DatabaseGuid!=snapshot.DatabaseGuid)
            throw new IOException("SQL database identity/absence changed after the recovery point. Do not adopt a newly created or replaced database.");
    }

    private async Task<string> RestoreSqlDrillAsync(DeploymentProfile p,RecoveryDatabaseSnapshot snapshot,string payload,string drill,string expectedBackupSha,CancellationToken ct)
    {
        await using var c=await OpenRecoveryMasterAsync(p,ct);
        await using(var q=c.CreateCommand())
        {
            q.CommandText="SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),IS_SRVROLEMEMBER('sysadmin');";
            await using var r=await q.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct)||r.IsDBNull(0)||!string.Equals(r.GetString(0),snapshot.SqlServer,StringComparison.OrdinalIgnoreCase)||
                r.IsDBNull(1)||r.GetInt32(1)!=1)
                throw new IOException("SQL restore drill requires sysadmin on the same verified local instance. No production database is replaced.");
        }
        var backup=DeploymentPathSafety.RelativeFile(payload,snapshot.File);
        // Share read only with the verified local SQL instance; no concurrent
        // write, rename or replacement of this backup file during RESTORE.
        using var backupLease=new FileStream(backup,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(backupLease))!=expectedBackupSha)
            throw new IOException("SQL backup changed after recovery receipt inspection.");
        _=await VerifyRecoverySqlBackupAsync(c,backup,snapshot.Database,snapshot.SqlServer,snapshot.BackupSetId,ct);
        var files=new List<RecoverySqlFile>();
        await using(var q=c.CreateCommand())
        {
            q.CommandTimeout=600;q.CommandText="RESTORE FILELISTONLY FROM DISK=@path WITH FILE=1;";
            q.Parameters.AddWithValue("@path",backup);
            await using var r=await q.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))
            {
                var kind=Convert.ToString(r["Type"],CultureInfo.InvariantCulture)??"";
                if(kind is not ("D" or "L")||!Convert.ToBoolean(r["IsPresent"],CultureInfo.InvariantCulture)||
                    r["TDEThumbprint"] is not DBNull||files.Count>=128)
                    throw new IOException("Restore drill does not support absent, encrypted or special SQL files.");
                var logical=Convert.ToString(r["LogicalName"],CultureInfo.InvariantCulture)??"";
                var size=Convert.ToInt64(r["Size"],CultureInfo.InvariantCulture);
                if(string.IsNullOrWhiteSpace(logical)||logical.Length>128||logical.Any(char.IsControl)||size<=0||
                    files.Any(x=>x.Logical.Equals(logical,StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("Invalid SQL backup logical file inventory.");
                files.Add(new(logical,kind,size));
            }
        }
        if(!files.Any(x=>x.Kind=="D")||!files.Any(x=>x.Kind=="L"))throw new IOException("SQL backup data/log file inventory incomplete.");
        var sqlDir=Path.Combine(drill,"sql-files");Directory.CreateDirectory(sqlDir);
        DeploymentCapacityGuard.Check(sqlDir,files.Aggregate(0L,(sum,x)=>checked(sum+x.Bytes)),null,0);
        var name="GWD_Restore_"+Guid.NewGuid().ToString("N");
        var paths=new List<string>();
        var moves=new List<string>();
        foreach(var file in files)
        {
            var physical=DeploymentPathSafety.RelativeFile(sqlDir,"file-"+paths.Count.ToString(CultureInfo.InvariantCulture)+(file.Kind=="L"?".ldf":paths.Count==0?".mdf":".ndf"));
            if(File.Exists(physical)||Directory.Exists(physical))throw new IOException("SQL drill file path is already occupied.");
            paths.Add(physical);
            moves.Add("MOVE "+RecoverySqlLiteral(file.Logical)+" TO "+RecoverySqlLiteral(physical));
        }
        if((await InspectRecoverySqlAsync(c,name,sqlDir,ct)).Exists)throw new IOException("Generated restore database already exists.");
        _runner.Report("[RECOVERY][DRILL] Creating NEW restricted SQL database "+name+"; no production overwrite or automatic cleanup.");
        await using(var q=c.CreateCommand())
        {
            q.CommandTimeout=1800;
            q.CommandText="RESTORE DATABASE "+SqlRecoveryIdentifier(name)+" FROM DISK=@path WITH FILE=1, CHECKSUM, RECOVERY, RESTRICTED_USER, "+string.Join(", ",moves)+";";
            q.Parameters.AddWithValue("@path",backup);
            await q.ExecuteNonQueryAsync(ct);
        }
        // Check the fresh database and exact relocated files, never run app code.
        await using(var q=c.CreateCommand())
        {
            q.CommandText="SELECT d.state_desc,d.user_access_desc,f.physical_name FROM sys.databases d JOIN sys.master_files f ON d.database_id=f.database_id WHERE d.name=@db;";
            q.Parameters.AddWithValue("@db",name);
            await using var r=await q.ExecuteReaderAsync(ct);
            var actual=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while(await r.ReadAsync(ct))
            {
                if(r.GetString(0)!="ONLINE"||r.GetString(1)!="RESTRICTED_USER")throw new IOException("Restored database is not ONLINE and RESTRICTED_USER.");
                actual.Add(DeploymentPathSafety.Normalize(r.GetString(2)));
            }
            if(!actual.SetEquals(paths))throw new IOException("Restored database file identity mismatch.");
        }
        await using(var q=c.CreateCommand())
        {
            q.CommandTimeout=1800;q.CommandText="DBCC CHECKDB ("+SqlRecoveryIdentifier(name)+") WITH NO_INFOMSGS, ALL_ERRORMSGS;";
            await q.ExecuteNonQueryAsync(ct);
        }
        return name;
    }
}
