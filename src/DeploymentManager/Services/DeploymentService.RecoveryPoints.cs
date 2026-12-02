using System.Text.Json;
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

    private async Task<string> RequireRecoveryPhysicalSourceAsync(DeploymentProfile profile,CancellationToken ct)
    {
        if(_iisAttempt is not {IsDisposed:false,Resolved:false,MutationStarted:true})
            throw new IOException("Recovery point requires current locked stopped IIS attempt.");
        _iisAttempt.AssertOwnership();
        await WaitForAppPoolStoppedAsync(profile,ct);
        await Iis().RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,ct);
        var actual=await GetSitePhysicalPathAsync(profile,ct);
        if(string.IsNullOrWhiteSpace(actual))throw new IOException("Previous IIS physical path is unavailable.");
        var source=DeploymentPathSafety.RequireExclusiveLocalTarget(actual);
        var hosting=DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        if(!DeploymentPathSafety.Contains(hosting,source)||
            profile.DeploymentLayout=="Single Folder"&&!PathsEqual(hosting,source))
            throw new IOException("Previous IIS payload is outside the selected hosting target.");
        var dirs=IisInventoryParser.ParseVirtualDirectories((await Iis().CheckedAsync("list vdir /xml",ct)).Output);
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
        catch(FileNotFoundException)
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

    private async Task CaptureDeploymentRecoveryPointAsync(DeploymentProfile profile,CancellationToken ct)
    {
        _recoveryPointRequired=profile.CreateBackupBeforeDeployment;
        if(!_recoveryPointRequired)
        {
            _runner.Report("[RECOVERY POINT] SKIPPED by backup policy. File rollback, if enabled, does not restore database data.");
            return;
        }
        if(_currentRecoveryPoint is not null)throw new IOException("Current attempt already has a recovery point.");
        var source=await RequireRecoveryPhysicalSourceAsync(profile,ct);
        DatabaseContract.RequireSelection(profile);
        var root=RecoveryPointContract.Root(profile);
        RecoveryPointContract.RequireSeparateFromProject(profile,root);
        DeploymentPathSafety.RequireSeparate(root,source);
        var id=Guid.NewGuid().ToString("N");
        var folder=Path.Combine(root,id);
        DeploymentPathSafety.Normalize(folder);
        if(Directory.Exists(folder)||File.Exists(folder))throw new IOException("Recovery point directory collision.");
        Directory.CreateDirectory(folder);
        var payload=Path.Combine(folder,RecoveryPointContract.PayloadName);
        Directory.CreateDirectory(payload);
        var app=Path.Combine(payload,"application");
        _iisAttempt!.Observe("RECOVERY_POINT_INTENT "+folder);
        DeploymentCapacityGuard.Check(folder,DeploymentCapacityGuard.EstimateCopyBytes(source,ct),null,0);
        var original=CaptureRecoveryInventory(source,ct);
        CopyDirectory(source,app,ct);
        VerifyRecoveryInventory(app,original,ct);
        VerifyRecoveryInventory(source,original,ct);
        var database=await CaptureRecoveryDatabaseAsync(profile,payload,ct);
        // Same IIS attempt and same stopped previous application. SQL backups
        // are transactionally consistent on SQL Server, not a distributed
        // snapshot across arbitrary external writers and web files.
        var after=await RequireRecoveryPhysicalSourceAsync(profile,ct);
        if(!PathsEqual(after,source))throw new IOException("Previous IIS physical path changed during backup.");
        VerifyRecoveryInventory(source,original,ct);
        VerifyRecoveryInventory(app,original,ct);
        var inventory=CaptureRecoveryInventory(payload,ct);
        var manifest=new RecoveryPointManifest(1,id,_iisAttempt.Id,DateTimeOffset.UtcNow,profile.ApplicationName,profile.SiteName,
            profile.AppPoolName,DeploymentPathSafety.Normalize(profile.HostingRoot),source,RecoveryPointContract.DatabaseBinding(profile),database,inventory);
        var receipt=Path.Combine(folder,RecoveryPointContract.ManifestName);
        RecoveryPointContract.VerifyIdentity(profile,folder,manifest);
        ct.ThrowIfCancellationRequested();
        RecoveryPointContract.WriteComplete(receipt,manifest);
        _currentRecoveryPoint=folder;
        _currentRecoveryPointManifestSha=WorkspaceSynchronizer.Hash(receipt);
        _iisAttempt.Observe("RECOVERY_POINT_COMPLETE "+folder+"; DATABASE_STATE="+database.State+"; DATA_RESTORE_NOT_AUTOMATIC");
        _runner.Report("[RECOVERY POINT] Complete application + "+database.State+" database snapshot: "+folder);
    }

    public RecoveryPointManifest InspectRecoveryPoint(DeploymentProfile profile,string folder,CancellationToken ct=default)
    {
        RecoveryPointContract.RequireSeparateFromProject(profile,RecoveryPointContract.Root(profile));
        folder=DeploymentPathSafety.Normalize(folder);
        DeploymentPathSafety.RequirePlainTree(folder);
        var path=DeploymentPathSafety.RelativeFile(folder,RecoveryPointContract.ManifestName);
        if(!File.Exists(path)||new FileInfo(path).Length is <1 or >32*1024*1024)
            throw new IOException("Recovery point completion receipt missing or oversized.");
        var manifest=JsonSerializer.Deserialize<RecoveryPointManifest>(File.ReadAllText(path),new JsonSerializerOptions{MaxDepth=16})
            ??throw new IOException("Invalid recovery point completion receipt.");
        RecoveryPointContract.VerifyIdentity(profile,folder,manifest);
        var payload=DeploymentPathSafety.RelativeFile(folder,RecoveryPointContract.PayloadName);
        VerifyRecoveryInventory(payload,manifest.Inventory,ct);
        return manifest;
    }

    private async Task RequireDeploymentRecoveryPointAsync(DeploymentProfile profile,CancellationToken ct)
    {
        if(!_recoveryPointRequired)return;
        if(_currentRecoveryPoint is null||_currentRecoveryPointManifestSha is null||_iisAttempt is not {IsDisposed:false,Resolved:false})
            throw new IOException("Required recovery point missing; database preparation is blocked.");
        var point=_currentRecoveryPoint;
        var manifest=InspectRecoveryPoint(profile,point,ct);
        if(manifest.Attempt!=_iisAttempt.Id||
            WorkspaceSynchronizer.Hash(Path.Combine(point,RecoveryPointContract.ManifestName))!=_currentRecoveryPointManifestSha)
            throw new IOException("Current attempt recovery point identity changed.");
        var payload=Path.Combine(point,RecoveryPointContract.PayloadName);
        if(DatabaseContract.NeedsSql(profile))await RequireRecoverySqlIdentityAsync(profile,manifest.Database,payload,ct);
        else if(profile.DatabaseMode==DatabaseContract.Local)
        {
            var file=DatabaseContract.RequireLocalFile(profile);
            RecoveryPointContract.RequireNoFileDatabaseSidecars(file,profile.DatabaseProvider);
            if(File.Exists(file)!=(manifest.Database.State=="File"))
                throw new IOException("File database appeared or disappeared after the recovery point; no new database is adopted.");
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

    public async Task<RecoveryDrillResult> RestoreRecoveryPointAsync(DeploymentProfile selection,string folder,CancellationToken ct=default)
    {
        if(_iisAttempt is {IsDisposed:false})throw new IOException("Restore drill cannot run during IIS deployment.");
        var profile=selection.SnapshotForHealth();
        PortfolioDeployment.RequireGenericTarget(profile);
        if(profile.TargetMode!="Local Server"||!new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost))
            throw new IOException("Recovery drill requires a local project target.");
        var manifest=InspectRecoveryPoint(profile,folder,ct);
        var payload=DeploymentPathSafety.RelativeFile(folder,RecoveryPointContract.PayloadName);
        var root=RecoveryPointContract.DrillRoot(profile);
        RecoveryPointContract.RequireSeparateFromProject(profile,root);
        DeploymentPathSafety.RequireSeparate(root,RecoveryPointContract.Root(profile));
        var drill=Path.Combine(root,Guid.NewGuid().ToString("N"));
        DeploymentPathSafety.Normalize(drill);
        if(Directory.Exists(drill)||File.Exists(drill))throw new IOException("Restore drill directory collision.");
        Directory.CreateDirectory(drill);
        // The original backup and live target are read-only for this operation.
        // Partial drill artifacts/new SQL DBs are retained on uncertainty.
        var app=Path.Combine(drill,"application");
        DeploymentCapacityGuard.Check(drill,DeploymentCapacityGuard.EstimateCopyBytes(payload,ct),null,0);
        var originalApp=DeploymentPathSafety.RelativeFile(payload,"application");
        var appInventory=CaptureRecoveryInventory(originalApp,ct);
        CopyDirectory(originalApp,app,ct);
        VerifyRecoveryInventory(app,appInventory,ct);
        string databaseFile="",sqlDatabase="";
        if(manifest.Database.State=="File")
        {
            var original=DeploymentPathSafety.RelativeFile(payload,manifest.Database.File);
            var target=Path.Combine(drill,"database");Directory.CreateDirectory(target);
            databaseFile=Path.Combine(target,Path.GetFileName(original));
            RecoveryPointContract.CopyExclusiveFileDatabase(original,databaseFile,manifest.Database.Provider,ct);
        }
        else if(manifest.Database.State=="SqlServer")
            sqlDatabase=await RestoreSqlDrillAsync(profile,manifest.Database,payload,drill,ct);
        _=InspectRecoveryPoint(profile,folder,ct);
        VerifyRecoveryInventory(app,appInventory,ct);
        ct.ThrowIfCancellationRequested();
        var detail=manifest.Database.State switch
        {
            "SqlServer"=>"Application files and NEW restricted SQL database restored; DBCC CHECKDB completed. No IIS or production DB replacement.",
            "File"=>"Application files and database file restored to new folder; SHA256 verified. Application/provider schema test still required.",
            "Absent"=>"Application files restored; prior database was absent. No database dropped or created.",
            _=>"Application files restored; No Database selected."
        };
        RecoveryPointContract.WriteComplete(Path.Combine(drill,RecoveryPointContract.DrillReceiptName),new
        {
            schemaVersion=1,recoveryPoint=manifest.Id,attempt=manifest.Attempt,createdUtc=DateTimeOffset.UtcNow,
            state="RESTORE_DRILL_COMPLETE_NOT_ACTIVATED",application=app,databaseFile,sqlDatabase,detail
        });
        _runner.Report("[RECOVERY][DRILL] "+detail+" "+drill);
        return new(drill,app,databaseFile,sqlDatabase,detail);
    }
}
