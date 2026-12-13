using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private string? _currentRecoveryPoint;
    private string? _currentRecoveryPointManifestSha;
    private bool _recoveryPointRequired;
    public string? CurrentRecoveryPoint=>_currentRecoveryPoint;

    private void ResetRecoveryPoint()
    { _currentRecoveryPoint=null;_currentRecoveryPointManifestSha=null;_recoveryPointRequired=false; }

    // No implicit ACL grants: a recovery point may contain production settings,
    // uploaded files and database contents. Reject obvious public/web identities.
    private static void RequirePrivateRecoveryDirectory(string path, SecurityIdentifier? pool = null)
    {
        DeploymentPathSafety.Normalize(path);
        var acl=new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
        var broad=new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {"S-1-1-0","S-1-5-11","S-1-5-32-545","S-1-5-32-568","S-1-5-17"};
        foreach(FileSystemAccessRule rule in acl.GetAccessRules(true,true,typeof(SecurityIdentifier)))
        {
            if(rule.IdentityReference is not SecurityIdentifier sid||rule.AccessControlType!=AccessControlType.Allow)continue;
            if(((pool is not null && sid.Equals(pool))||broad.Contains(sid.Value)||sid.Value.StartsWith("S-1-5-82-",StringComparison.Ordinal))&&
               (rule.FileSystemRights&(FileSystemRights.ReadData|FileSystemRights.WriteData|FileSystemRights.AppendData|
                 FileSystemRights.Delete|FileSystemRights.ChangePermissions|FileSystemRights.TakeOwnership))!=0)
                throw new IOException("Recovery directory has broad public or IIS application-pool access. Choose a private backup root and review ACLs independently.");
        }
    }

    // Legacy CLI backups must meet the same location and privacy rules.
    public async Task PrepareLegacyFileBackupRootAsync(DeploymentProfile profile,string root,CancellationToken ct=default)
    {
        RequireOwnedIisTarget(profile,requireMutation:false);
        root=DeploymentPathSafety.RequireExclusiveLocalTarget(root);
        RecoveryPointContract.RequireSeparateFromProject(profile,root);
        await RequireRecoveryRootOutsideIisAsync(root,ct);
        Directory.CreateDirectory(root);
        RequirePrivateRecoveryDirectory(root, await ResolvePoolSidAsync(profile, ct));
    }

    public static void RequirePrivateBackupDirectory(string path)=>RequirePrivateRecoveryDirectory(path);

    private async Task RequireRecoveryRootOutsideIisAsync(string root,CancellationToken ct)
    {
        var result=await Iis().CheckedAsync("list vdir /xml",ct);
        if(result.Output.Contains("[... earlier process output omitted",StringComparison.Ordinal))
            throw new IOException("IIS inventory truncated; recovery root location cannot be verified.");
        foreach(var path in IisInventoryParser.ParseVirtualDirectories(result.Output).Values)
            DeploymentPathSafety.RequireSeparate(root,DeploymentPathSafety.Normalize(Environment.ExpandEnvironmentVariables(path)));
    }

    private async Task<string> RequireRecoveryPhysicalSourceAsync(DeploymentProfile profile,CancellationToken ct)
    {
        RequireOwnedIisTarget(profile,requireMutation:true);
        // One new observation establishes the same owned identity, both
        // stopped states and exclusive pool. The separate physical-path
        // corroboration below remains, including its second inventory.
        await ObserveOwnedIisTargetAsync(profile, ct, "Stopped");
        var actual=await GetSitePhysicalPathAsync(profile,ct);
        if(string.IsNullOrWhiteSpace(actual))throw new IOException("Previous IIS physical path is unavailable.");
        var source=DeploymentPathSafety.RequireExclusiveLocalTarget(actual);
        var hosting=DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        if(!DeploymentPathSafety.Contains(hosting,source)||
            profile.DeploymentLayout=="Single Folder"&&!PathsEqual(hosting,source))
            throw new IOException("Previous IIS payload is outside the selected hosting target.");
        var result=await Iis().CheckedAsync("list vdir /xml",ct);
        if(result.Output.Contains("[... earlier process output omitted",StringComparison.Ordinal))
            throw new IOException("IIS inventory truncated; recovery source ownership cannot be verified.");
        var dirs=IisInventoryParser.ParseVirtualDirectories(result.Output);
        var selected=profile.SiteName+"/";
        if(!dirs.TryGetValue(selected,out var path)||
            !PathsEqual(DeploymentPathSafety.Normalize(Environment.ExpandEnvironmentVariables(path)),source))
            throw new IOException("Recovery point source is not the selected IIS root virtual directory.");
        foreach(var (name,other) in dirs)
        {
            if(string.Equals(name,selected,StringComparison.OrdinalIgnoreCase))continue;
            var full=DeploymentPathSafety.Normalize(Environment.ExpandEnvironmentVariables(other));
            if(DeploymentPathSafety.Contains(source,full)||DeploymentPathSafety.Contains(full,source))
                throw new IOException("Recovery point source overlaps another IIS application/virtual directory.");
        }
        DeploymentPathSafety.RequirePlainTree(source);
        if(!Directory.Exists(source))throw new IOException("Previous physical payload is missing.");
        return source;
    }

    private async Task<RecoveryDatabaseSnapshot> CaptureRecoveryDatabaseAsync(DeploymentProfile profile,string payload,CancellationToken ct)
    {
        if(profile.DatabaseMode==DatabaseContract.None)return new("NoDatabase","","","","","","");
        if(DatabaseContract.NeedsSql(profile))return await CaptureSqlRecoveryAsync(profile,payload,ct);
        if(profile.DatabaseMode!=DatabaseContract.Local)throw new IOException("Unsupported recovery provider.");
        var file=DatabaseContract.RequireLocalFile(profile);
        RecoveryPointContract.RequireNoFileDatabaseSidecars(file,profile.DatabaseProvider);
        try{_=File.GetAttributes(file);}
        catch(IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            if(profile.DatabaseProvider!="SQLite"||profile.DatabaseCreationPolicy!="Application initializes")throw;
            return new("Absent","SQLite","","","","","");
        }
        file=DatabaseContract.RequireExistingLocalFile(profile);
        var relative="database/database"+Path.GetExtension(file).ToLowerInvariant();
        var destination=DeploymentPathSafety.RelativeFile(payload,relative);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        DeploymentCapacityGuard.Check(Path.GetDirectoryName(destination)!,new FileInfo(file).Length,null,0);
        RecoveryPointContract.CopyExclusiveFileDatabase(file,destination,profile.DatabaseProvider,ct);
        return new("File",profile.DatabaseProvider,relative,"","","","");
    }

    private async Task CaptureDeploymentRecoveryPointAsync(DeploymentProfile profile,CancellationToken ct,bool explicitlyRequested=false)
    {
        _recoveryPointRequired=explicitlyRequested||_automaticRecoveryBackupForAttempt;
        if(!_recoveryPointRequired)
        {
            _runner.Report("[RECOVERY POINT] SKIPPED: Automatic Recovery Backup is OFF. Application backup does not enable database recovery.");
            return;
        }
        if(_currentRecoveryPoint is not null)throw new IOException("Current attempt already has a recovery point.");
        var source=await RequireRecoveryPhysicalSourceAsync(profile,ct);
        DatabaseContract.RequireSelection(profile);
        var root=RecoveryPointContract.Root(profile);
        RecoveryPointContract.RequireSeparateFromProject(profile,root);
        DeploymentPathSafety.RequireSeparate(root,source);
        await RequireRecoveryRootOutsideIisAsync(root,ct);
        var poolSid = await ResolvePoolSidAsync(profile,ct);
        // Create the scoped root without copying sensitive content; then check ACLs.
        Directory.CreateDirectory(root);
        RequirePrivateRecoveryDirectory(root,poolSid);
        var id=Guid.NewGuid().ToString("N");
        var folder=Path.Combine(root,id);
        DeploymentPathSafety.Normalize(folder);
        if(Directory.Exists(folder)||File.Exists(folder))throw new IOException("Recovery point directory collision.");
        Directory.CreateDirectory(folder);
        RequirePrivateRecoveryDirectory(folder,poolSid);
        var payload=Path.Combine(folder,RecoveryPointContract.PayloadName);
        Directory.CreateDirectory(payload);
        RequirePrivateRecoveryDirectory(payload,poolSid);
        var app=Path.Combine(payload,"application");
        _iisAttempt!.Observe("RECOVERY_POINT_INTENT "+folder);
        DeploymentCapacityGuard.Check(folder,DeploymentCapacityGuard.EstimateCopyBytes(source,ct),null,0);
        var original=CaptureRecoveryInventory(source,ct);
        BackupIntegrity.CopyNewTree(source,app,ct);
        VerifyRecoveryInventory(app,original,ct);
        VerifyRecoveryInventory(source,original,ct);
        var splitDatabase = !string.IsNullOrWhiteSpace(profile.DatabaseBackupRoot) && profile.DatabaseMode != DatabaseContract.None;
        var dbPayload = payload;
        if (splitDatabase)
        {
            dbPayload = RecoveryPointContract.ExternalDatabaseFolder(profile, id);
            RecoveryPointContract.RequireSeparateFromProject(profile, dbPayload);
            DeploymentPathSafety.RequireSeparate(root, dbPayload);
            await RequireRecoveryRootOutsideIisAsync(dbPayload, ct);
            if (Directory.Exists(dbPayload) || File.Exists(dbPayload)) throw new IOException("Database backup directory collision.");
            Directory.CreateDirectory(dbPayload);
            RequirePrivateRecoveryDirectory(dbPayload,poolSid);
        }
        var database=await CaptureRecoveryDatabaseAsync(profile,dbPayload,ct);
        // Same IIS attempt and same stopped previous application. SQL backups
        // are transactionally consistent on SQL Server, not a distributed
        // snapshot across arbitrary external writers and web files.
        var after=await RequireRecoveryPhysicalSourceAsync(profile,ct);
        if(!PathsEqual(after,source))throw new IOException("Previous IIS physical path changed during backup.");
        VerifyRecoveryInventory(source,original,ct);
        VerifyRecoveryInventory(app,original,ct);
        var inventory=CaptureRecoveryInventory(payload,ct);
        var manifest=new RecoveryPointManifest(splitDatabase ? 2 : 1,id,_iisAttempt.Id,DateTimeOffset.UtcNow,profile.ApplicationName,profile.SiteName,
            profile.AppPoolName,DeploymentPathSafety.Normalize(profile.HostingRoot),source,RecoveryPointContract.DatabaseBinding(profile),database,inventory)
        {
            DatabaseInventory = splitDatabase ? CaptureRecoveryInventory(dbPayload, ct) : null
        };
        var receipt=Path.Combine(folder,RecoveryPointContract.ManifestName);
        RecoveryPointContract.VerifyIdentity(profile,folder,manifest);
        ct.ThrowIfCancellationRequested();
        _currentRecoveryPointManifestSha=RecoveryPointContract.WriteComplete(receipt,manifest);
        _currentRecoveryPoint=folder;
        _iisAttempt.Observe("RECOVERY_POINT_COMPLETE "+folder+"; DATABASE_STATE="+database.State+"; DATA_RESTORE_NOT_AUTOMATIC");
        ReportCompletedRecovery("[RECOVERY POINT] Complete application + "+database.State+" database snapshot: "+folder);
    }

    // The receipt and any required journal observation are already durable.
    private void ReportCompletedRecovery(string message)
    {
        try { _runner.Report(message); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            try { InternalDiagnostics.Record(ex, "Report completed recovery"); } catch { }
        }
    }

    public RecoveryPointManifest InspectRecoveryPoint(DeploymentProfile profile,string folder,CancellationToken ct=default)
        =>InspectRecoveryPointEvidence(profile,folder,ct).Manifest;

    public RecoveryPointInspection InspectRecoveryPointEvidence(DeploymentProfile profile,string folder,CancellationToken ct=default)
    {
        using var receipt=OpenRecoveryPoint(profile,folder);
        VerifyRecoveryPointPayload(profile,folder,receipt.Value,ct);
        return new(receipt.Value,receipt.Sha256);
    }

    private static RecoveryReceiptLease<RecoveryPointManifest> OpenRecoveryPoint(DeploymentProfile profile,string folder,string? expectedSha=null)
    {
        RecoveryPointContract.RequireSeparateFromProject(profile,RecoveryPointContract.Root(profile));
        folder=RecoveryPointContract.RequirePointFolder(profile,folder);
        DeploymentPathSafety.RequirePlainTree(folder);
        RequirePrivateRecoveryDirectory(folder);
        return RecoveryReceiptLease<RecoveryPointManifest>.Open(
            DeploymentPathSafety.RelativeFile(folder,RecoveryPointContract.ManifestName),expectedSha);
    }

    private static void VerifyRecoveryPointPayload(DeploymentProfile profile,string folder,RecoveryPointManifest manifest,CancellationToken ct)
    {
        RecoveryPointContract.VerifyIdentity(profile,folder,manifest);
        var payload=DeploymentPathSafety.RelativeFile(folder,RecoveryPointContract.PayloadName);
        RequirePrivateRecoveryDirectory(payload);
        VerifyRecoveryInventory(payload,manifest.Inventory,ct);
        if (manifest.DatabaseInventory is { } dbInventory)
        {
            var databaseFolder = RecoveryPointContract.ExternalDatabaseFolder(profile, manifest.Id);
            RequirePrivateRecoveryDirectory(databaseFolder);
            VerifyRecoveryInventory(databaseFolder, dbInventory, ct);
        }
    }

    private async Task RequireDeploymentRecoveryPointAsync(DeploymentProfile profile,CancellationToken ct)
    {
        if(!_recoveryPointRequired)return;
        if(_currentRecoveryPoint is null||_currentRecoveryPointManifestSha is null||_iisAttempt is not {IsDisposed:false,Resolved:false})
            throw new IOException("Required recovery point missing; database preparation is blocked.");
        var point=_currentRecoveryPoint;
        using var receipt=OpenRecoveryPoint(profile,point,_currentRecoveryPointManifestSha);
        var manifest=receipt.Value;
        if(manifest.Attempt!=_iisAttempt.Id)
            throw new IOException("Current attempt recovery point identity changed.");
        VerifyRecoveryPointPayload(profile,point,manifest,ct);
        var payload=RecoveryPointContract.DatabasePayload(profile,point,manifest);
        if(DatabaseContract.NeedsSql(profile))await RequireRecoverySqlIdentityAsync(profile,manifest.Database,payload,ct);
        else if(profile.DatabaseMode==DatabaseContract.Local)
        {
            var file=DatabaseContract.RequireLocalFile(profile);
            RecoveryPointContract.RequireNoFileDatabaseSidecars(file,profile.DatabaseProvider);
            bool exists;
            try
            {
                var attributes=File.GetAttributes(file);
                if((attributes&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
                    throw new IOException("Recovery database path is not a regular file.");
                exists=true;
            }
            catch(IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException){exists=false;}
            if(exists!=(manifest.Database.State=="File"))
                throw new IOException("File database appeared or disappeared after the recovery point; no new database is adopted.");
            if(manifest.Database.State=="File")
            {
                using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.None);
                RecoveryPointContract.RequireNoFileDatabaseSidecars(file,profile.DatabaseProvider);
                var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
                RecoveryPointContract.RequireNoFileDatabaseSidecars(file,profile.DatabaseProvider);
                if(hash!=RecoveryPointContract.DatabaseArtifactHash(manifest))
                    throw new IOException("File database changed since the recovery point. No automatic data overwrite or adoption is permitted.");
            }
        }
    }

    private void ReportDataRecoveryBoundary()
    {
        if(_currentRecoveryPoint is not null)
        {
            _iisAttempt?.Observe("DATABASE_DATA_NOT_RESTORED / RECOVERY_POINT_RETAINED "+_currentRecoveryPoint);
            _runner.Report("[ROLLBACK] Database data NOT restored automatically. Verified recovery point retained: "+_currentRecoveryPoint);
        }
        else if(_recoveryPointRequired)
            _runner.Report("[ROLLBACK] Required recovery point did not complete. No database restoration attempted.");
        else
            _runner.Report("[ROLLBACK] No coordinated database recovery point was requested. Database data NOT restored.");
    }

    // A standalone backup is an explicitly requested brief IIS outage, using
    // the same attempt lease and snapshot implementation as deployment.
    public async Task<string> CreateRecoveryPointNowAsync(DeploymentProfile selection,CancellationToken ct=default)
    {
        if(selection.DatabaseMode==DatabaseContract.External)throw new IOException("Coordinated backup has no snapshot adapter for this external database provider.");
        if(_iisAttempt is {IsDisposed:false})throw new IOException("Recovery point cannot run during another deployment.");
        var profile=selection.SnapshotForHealth();
        profile.BuildMode="Full IIS Deploy";
        DatabaseContract.RequireSelection(profile);
        if(profile.TargetMode!="Local Server"||!new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost)||profile.UseDefaultIisWebsite)
            throw new IOException("Standalone backup requires a dedicated local IIS target.");
        using var lease=BeginIisAttempt(profile,allowFullRedeployRecovery:false);
        if(await GetSitePhysicalPathAsync(profile,ct) is null)
            throw new IOException("Standalone backup requires an existing IIS site; it never creates a target.");
        await ValidateIisPreflightAsync(profile,ct);
        var root=RecoveryPointContract.Root(profile);
        RecoveryPointContract.RequireSeparateFromProject(profile,root);
        await RequireRecoveryRootOutsideIisAsync(root,ct);
        Directory.CreateDirectory(root);
        RequirePrivateRecoveryDirectory(root);
        try
        {
            await StopSiteForDeploymentAsync(profile,ct);
            await CaptureDeploymentRecoveryPointAsync(profile,ct, explicitlyRequested:true);
        }
        catch(Exception backupError)
        {
            try
            {
                if(_initialIisStates is not null)
                {
                    await RestoreOriginalIisStatesAsync(profile);
                    _iisAttempt!.RecordRecovery("BACKUP_INCOMPLETE / FILES_UNCHANGED / ORIGINAL_IIS_STATES_VERIFIED");
                    ResolveIisAttempt();
                }
            }
            catch(Exception recoveryError)
            {throw new AggregateException("Backup failed and original IIS state recovery also failed. Recovery evidence retained.",backupError,recoveryError);}
            throw;
        }
        await RestoreOriginalIisStatesAsync(profile);
        _iisAttempt!.RecordRecovery("RECOVERY_POINT_COMPLETE / FILES_UNCHANGED / ORIGINAL_IIS_STATES_VERIFIED / HTTP_NOT_CHECKED");
        ResolveIisAttempt();
        return _currentRecoveryPoint??throw new IOException("Recovery point completion missing.");
    }

    public async Task<RecoveryDrillResult> RestoreRecoveryPointAsync(DeploymentProfile selection,string folder,CancellationToken ct=default,string? expectedManifestSha=null)
    {
        if(_iisAttempt is {IsDisposed:false})throw new IOException("Restore drill cannot run during IIS deployment.");
        var profile=selection.SnapshotForHealth();
        if(profile.TargetMode!="Local Server"||!new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost))
            throw new IOException("Recovery drill requires a local project target.");
        ProjectStorage.Validate(profile);
        folder=RecoveryPointContract.RequirePointFolder(profile,folder);
        await RequireRecoveryRootOutsideIisAsync(folder,ct);
        using var receipt=OpenRecoveryPoint(profile,folder,expectedManifestSha);
        var manifest=receipt.Value;
        VerifyRecoveryPointPayload(profile,folder,manifest,ct);
        var payload=DeploymentPathSafety.RelativeFile(folder,RecoveryPointContract.PayloadName);
        var dbPayload = RecoveryPointContract.DatabasePayload(profile,folder,manifest);
        if (manifest.SchemaVersion == 2) await RequireRecoveryRootOutsideIisAsync(dbPayload,ct);
        var root=RecoveryPointContract.DrillRoot(profile);
        RecoveryPointContract.RequireSeparateFromProject(profile,root);
        DeploymentPathSafety.RequireSeparate(root,RecoveryPointContract.Root(profile));
        await RequireRecoveryRootOutsideIisAsync(root,ct);
        Directory.CreateDirectory(root);
        RequirePrivateRecoveryDirectory(root);
        var drill=Path.Combine(root,Guid.NewGuid().ToString("N"));
        DeploymentPathSafety.Normalize(drill);
        if(Directory.Exists(drill)||File.Exists(drill))throw new IOException("Restore drill directory collision.");
        Directory.CreateDirectory(drill);
        RequirePrivateRecoveryDirectory(drill);
        // The original backup and live target are read-only for this operation.
        // Partial drill artifacts/new SQL DBs are retained on uncertainty.
        var app=Path.Combine(drill,"application");
        DeploymentCapacityGuard.Check(drill,DeploymentCapacityGuard.EstimateCopyBytes(payload,ct),null,0);
        var originalApp=DeploymentPathSafety.RelativeFile(payload,"application");
        var appInventory=RecoveryPointContract.ApplicationInventory(manifest);
        VerifyRecoveryInventory(originalApp,appInventory,ct);
        BackupIntegrity.CopyNewTree(originalApp,app,ct);
        VerifyRecoveryInventory(app,appInventory,ct);
        string databaseFile="",sqlDatabase="";
        if(manifest.Database.State=="File")
        {
            var original=DeploymentPathSafety.RelativeFile(dbPayload,manifest.Database.File);
            DeploymentCapacityGuard.Check(drill,new FileInfo(original).Length,null,0);
            var target=Path.Combine(drill,"database");Directory.CreateDirectory(target);
            databaseFile=Path.Combine(target,Path.GetFileName(original));
            RecoveryPointContract.CopyExclusiveFileDatabase(original,databaseFile,manifest.Database.Provider,ct);
            if(WorkspaceSynchronizer.Hash(databaseFile)!=RecoveryPointContract.DatabaseArtifactHash(manifest))
                throw new IOException("Restored file database differs from completed recovery point.");
        }
        else if(manifest.Database.State=="SqlServer")
            sqlDatabase=await RestoreSqlDrillAsync(profile,manifest.Database,dbPayload,drill,RecoveryPointContract.DatabaseArtifactHash(manifest),ct);
        VerifyRecoveryPointPayload(profile,folder,manifest,ct);
        VerifyRecoveryInventory(app,appInventory,ct);
        await RequireRecoveryRootOutsideIisAsync(folder,ct);
        await RequireRecoveryRootOutsideIisAsync(root,ct);
        RequirePrivateRecoveryDirectory(drill);
        // File-based restore has one final byte proof held across receipt
        // publication, after asynchronous root/IIS rechecks are complete.
        using var restoredFileLease=databaseFile.Length==0?null:
            new FileStream(databaseFile,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(restoredFileLease is not null)
        {
            if(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(restoredFileLease))!=RecoveryPointContract.DatabaseArtifactHash(manifest))
                throw new IOException("Restored file database changed before final receipt.");
            RecoveryPointContract.RequireNoFileDatabaseSidecars(databaseFile,manifest.Database.Provider);
        }
        VerifyRecoveryInventory(app,appInventory,ct);
        ct.ThrowIfCancellationRequested();
        var detail=manifest.Database.State switch
        {
            "SqlServer"=>"Application files and NEW restricted SQL database restored; DBCC CHECKDB completed. No IIS or production DB replacement.",
            "File"=>manifest.Database.Provider=="SQLite"
                ?"Application files and SQLite database restored to new folder; SHA256 and native structural integrity verified. Application schema/behavior test still required."
                :"Application files and database file restored to new folder; SHA256 verified. Application/provider schema test still required.",
            "Absent"=>"Application files restored; prior database was absent. No database dropped or created.",
            _=>"Application files restored; No Database selected."
        };
        RecoveryPointContract.WriteComplete(Path.Combine(drill,RecoveryPointContract.DrillReceiptName),new
        {
            schemaVersion=1,recoveryPoint=manifest.Id,attempt=manifest.Attempt,sourceManifestSha256=receipt.Sha256,createdUtc=DateTimeOffset.UtcNow,
            state="RESTORE_DRILL_COMPLETE_NOT_ACTIVATED",application=app,databaseFile,sqlDatabase,detail
        });
        ReportCompletedRecovery("[RECOVERY][DRILL] "+detail+" "+drill);
        return new(drill,app,databaseFile,sqlDatabase,detail);
    }
}
