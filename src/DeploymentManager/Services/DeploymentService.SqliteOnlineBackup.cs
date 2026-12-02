using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // Use the same physical/site/pool leases as deployment, but never start a
    // mutation, adopt an unresolved attempt, or reset the deployment recovery state.
    private IisDeploymentAttempt BeginSqliteDatabaseOnlyLease(DeploymentProfile profile)
    {
        if(_iisAttempt is {IsDisposed:false})throw new IOException("Another deployment attempt is active.");
        PortfolioDeployment.RequireGenericTarget(profile);
        if(profile.TargetMode!="Local Server"||!new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost)||profile.UseDefaultIisWebsite)
            throw new IOException("SQLite online backup requires a dedicated local IIS project.");
        ValidateDeploymentPaths(profile);
        var target=DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        return new IisDeploymentAttempt(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"GenericWeb.DeploymentManager","TargetLocks"),
            Path.Combine(_appData.Root,"IisAttempts"),
            new[]{"site:"+profile.SiteName,"pool:"+profile.AppPoolName,"path:"+target},
            Guid.NewGuid().ToString("N"),_runner.Report,target,allowFullRedeployRecovery:false);
    }

    private async Task<(string Path,long Id,string Site,string Pool)> ObserveSqliteBackupTargetAsync(DeploymentProfile profile,CancellationToken ct)
    {
        var id=await Iis().SiteIdAsync(profile.SiteName,ct);
        var state=await Iis().ValidateAsync(profile.SiteName,profile.AppPoolName,ct);
        await Iis().RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,ct);
        var actual=await GetSitePhysicalPathAsync(profile,ct);
        if(string.IsNullOrWhiteSpace(actual))throw new IOException("Selected IIS application is absent.");
        var path=DeploymentPathSafety.RequireExclusiveLocalTarget(Environment.ExpandEnvironmentVariables(actual));
        var hosting=DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
        if(!DeploymentPathSafety.Contains(hosting,path)||profile.DeploymentLayout=="Single Folder"&&!PathsEqual(hosting,path))
            throw new IOException("Selected IIS application path differs from its project profile.");
        if(await Iis().SiteIdAsync(profile.SiteName,ct)!=id)
            throw new IOException("IIS site identity changed during online backup observation.");
        return (path,id,state.Site,state.Pool);
    }

    private static string NewPrivateOnlineFolder(string root)
    {
        Directory.CreateDirectory(root);
        RequirePrivateRecoveryDirectory(root);
        var folder=DeploymentPathSafety.RelativeFile(root,Guid.NewGuid().ToString("N"));
        try{_=File.GetAttributes(folder);throw new IOException("SQLite backup/drill directory already exists.");}
        catch(FileNotFoundException){}
        catch(DirectoryNotFoundException){}
        Directory.CreateDirectory(folder);
        RequirePrivateRecoveryDirectory(folder);
        return folder;
    }

    private sealed record OnlineSnapshotRequest(string Source,string Destination);

    // Database-only snapshot of the explicitly selected profile file. It does
    // not infer the application's effective runtime connection or copy assets.
    public async Task<string> CreateSqliteOnlineBackupAsync(DeploymentProfile selection,CancellationToken ct=default)
    {
        var profile=selection.SnapshotForHealth();
        var source=SqliteOnlineBackupContract.RequireSelection(profile);
        _=DatabaseContract.RequireExistingLocalFile(profile);
        using var lease=BeginSqliteDatabaseOnlyLease(profile);
        var before=await ObserveSqliteBackupTargetAsync(profile,ct);
        var root=SqliteOnlineBackupContract.Root(profile);
        await RequireRecoveryRootOutsideIisAsync(root,ct);
        ct.ThrowIfCancellationRequested();
        // Keep the main file identity stable; allow normal SQLite writes.
        // No source hash comparison is required: online writes are expected.
        using var sourceLease=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        long estimated=sourceLease.Length;
        foreach(var suffix in new[]{"-wal","-shm","-journal"})
        {
            var sidecar=DeploymentPathSafety.Normalize(source+suffix);
            try
            {
                var attrs=File.GetAttributes(sidecar);
                if((attrs&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
                    throw new IOException("Unsafe SQLite transaction sidecar.");
                estimated=checked(estimated+new FileInfo(sidecar).Length);
            }
            catch(FileNotFoundException){}
        }
        DeploymentCapacityGuard.Check(root,estimated,null,0);
        var folder=NewPrivateOnlineFolder(root);
        var snapshot=DeploymentPathSafety.RelativeFile(folder,SqliteOnlineBackupContract.SnapshotName);
        lease.Observe("SQLITE_DATABASE_ONLY_ONLINE_INTENT "+folder);
        // Same trusted, product-independent native Backup API used by Portfolio.
        // The script receives only paths; no arbitrary script, SQL or user command.
        await TrustedContractScriptRunner.RunAsync(new OnlineSnapshotRequest(source,snapshot),true,
            new InlineOnlineProgress(_runner.Report),typeof(DeploymentService).Assembly,"Gwd.Portfolio.",
            new[]{"Invoke-GwdSqliteOnlineBackup.ps1","Gwd.SQLiteBackup.ps1"},"Invoke-GwdSqliteOnlineBackup.ps1",
            "GWD_SQLITE_ONLINE_SNAPSHOT_OK");
        ct.ThrowIfCancellationRequested();
        SqliteOnlineBackupContract.RequireOnlyFiles(folder,completed:false);
        var verified=SqliteOnlineBackupContract.VerifySnapshot(snapshot,ct);
        lease.AssertOwnership();
        var after=await ObserveSqliteBackupTargetAsync(profile,ct);
        if(!PathsEqual(before.Path,after.Path)||before.Id!=after.Id||before.Site!=after.Site||before.Pool!=after.Pool)
            throw new IOException("IIS target identity/state changed during snapshot. Partial files retained without completion receipt.");
        await RequireRecoveryRootOutsideIisAsync(root,ct);
        RequirePrivateRecoveryDirectory(folder);
        SqliteOnlineBackupContract.RequireOnlyFiles(folder,completed:false);
        // Hold the final snapshot against writes through receipt publication.
        using var snapshotLease=new FileStream(snapshot,FileMode.Open,FileAccess.Read,FileShare.Read);
        var final=SqliteOnlineBackupContract.VerifySnapshot(snapshot,ct);
        if(verified!=final)throw new IOException("SQLite snapshot changed after verification.");
        var manifest=new SqliteOnlineBackupManifest(1,SqliteOnlineBackupContract.Kind,Path.GetFileName(folder),
            DateTimeOffset.UtcNow,profile.ApplicationName,profile.SiteName,profile.AppPoolName,
            RecoveryPointContract.DatabaseBinding(profile),source,SqliteOnlineBackupContract.SnapshotName,final.Bytes,final.Sha256);
        SqliteOnlineBackupContract.VerifyIdentity(profile,folder,manifest);
        ct.ThrowIfCancellationRequested();
        RecoveryPointContract.WriteComplete(Path.Combine(folder,SqliteOnlineBackupContract.ManifestName),manifest);
        _runner.Report("[SQLITE ONLINE] Database-only snapshot complete; no application/asset backup or deployment rollback authority: "+folder);
        return folder;
    }

    public SqliteOnlineBackupInspection InspectSqliteOnlineBackup(DeploymentProfile selection,string folder,CancellationToken ct=default)
    {
        var profile=selection.SnapshotForHealth();
        PortfolioDeployment.RequireGenericTarget(profile);
        folder=SqliteOnlineBackupContract.RequireFolder(profile,folder);
        RequirePrivateRecoveryDirectory(folder);
        using var receipt=RecoveryReceiptLease<SqliteOnlineBackupManifest>.Open(
            DeploymentPathSafety.RelativeFile(folder,SqliteOnlineBackupContract.ManifestName));
        SqliteOnlineBackupContract.VerifyPayload(profile,folder,receipt.Value,ct);
        return new(receipt.Value,receipt.Sha256);
    }

    // Explicit isolated restore drill: never opens/replaces the live database,
    // never starts/stops IIS, and consumes the exact user-approved manifest.
    public async Task<string> RestoreSqliteOnlineBackupAsync(DeploymentProfile selection,string folder,string expectedManifestSha,CancellationToken ct=default)
    {
        if(string.IsNullOrWhiteSpace(expectedManifestSha))throw new IOException("Inspect and approve the database-only backup before restore.");
        var profile=selection.SnapshotForHealth();
        using var lease=BeginSqliteDatabaseOnlyLease(profile);
        folder=SqliteOnlineBackupContract.RequireFolder(profile,folder);
        await RequireRecoveryRootOutsideIisAsync(folder,ct);
        RequirePrivateRecoveryDirectory(folder);
        using var receipt=RecoveryReceiptLease<SqliteOnlineBackupManifest>.Open(
            DeploymentPathSafety.RelativeFile(folder,SqliteOnlineBackupContract.ManifestName),expectedManifestSha);
        var manifest=receipt.Value;
        SqliteOnlineBackupContract.VerifyPayload(profile,folder,manifest,ct);
        var root=SqliteOnlineBackupContract.DrillRoot(profile);
        DeploymentPathSafety.RequireSeparate(root,SqliteOnlineBackupContract.Root(profile));
        await RequireRecoveryRootOutsideIisAsync(root,ct);
        DeploymentCapacityGuard.Check(root,manifest.Bytes,null,0);
        var drill=NewPrivateOnlineFolder(root);
        var original=DeploymentPathSafety.RelativeFile(folder,SqliteOnlineBackupContract.SnapshotName);
        var copy=DeploymentPathSafety.RelativeFile(drill,SqliteOnlineBackupContract.SnapshotName);
        lease.Observe("SQLITE_DATABASE_ONLY_DRILL_INTENT "+drill);
        RecoveryPointContract.CopyExclusiveFileDatabase(original,copy,"SQLite",ct);
        var verified=SqliteOnlineBackupContract.VerifySnapshot(copy,ct);
        if(verified.Bytes!=manifest.Bytes||!string.Equals(verified.Sha256,manifest.Sha256,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Restored database differs from approved snapshot.");
        SqliteOnlineBackupContract.VerifyPayload(profile,folder,manifest,ct);
        lease.AssertOwnership();
        await RequireRecoveryRootOutsideIisAsync(root,ct);
        RequirePrivateRecoveryDirectory(drill);
        SqliteOnlineBackupContract.RequireOnlyFiles(drill,completed:false);
        using var copyLease=new FileStream(copy,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(SqliteOnlineBackupContract.VerifySnapshot(copy,ct)!=verified)
            throw new IOException("Restored snapshot changed after verification.");
        ct.ThrowIfCancellationRequested();
        RecoveryPointContract.WriteComplete(Path.Combine(drill,SqliteOnlineBackupContract.DrillReceiptName),new
        {
            schemaVersion=1,state="SQLITE_DATABASE_ONLY_DRILL_COMPLETE_NOT_ACTIVATED",
            backup=manifest.Id,sourceManifestSha256=receipt.Sha256,createdUtc=DateTimeOffset.UtcNow,
            database=SqliteOnlineBackupContract.SnapshotName,bytes=verified.Bytes,sha256=verified.Sha256
        });
        _runner.Report("[SQLITE ONLINE][DRILL] Verified isolated database copy, no production replacement: "+drill);
        return drill;
    }

    private sealed class InlineOnlineProgress(Action<string> report):IProgress<string>
    { public void Report(string value)=>report(value); }
}
