using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    // One preparation entry for GUI and CLI, after activation/configure and
    // before START. Require the current engine attempt and stopped exclusive
    // IIS target before invoking any provider mutation.
    public async Task PrepareDatabaseForActivationAsync(DeploymentProfile profile,string publishFolder,CancellationToken ct=default,bool requireExistingSqlDatabase=false)
    {
        RequireOwnedIisTarget(profile,requireMutation:true);
        await RequireObservedSiteIdentityAsync(profile,ct);
        var states=await Iis().ValidateAsync(profile.SiteName,profile.AppPoolName,ct);
        if(states.Site!="Stopped"||states.Pool!="Stopped")
            throw new IOException("Database preparation requires the selected site and pool to be stopped.");
        await Iis().RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,ct);
        var actual=await GetSitePhysicalPathAsync(profile,ct);
        if(string.IsNullOrWhiteSpace(actual)||!PathsEqual(actual,publishFolder))
            throw new IOException("Database preparation target path differs from configured IIS path.");
        await RequireDeploymentRecoveryPointAsync(profile,ct);
        RequireOwnedIisTarget(profile,requireMutation:true);
        await RequireObservedSiteIdentityAsync(profile,ct);
        if(await Iis().ValidateAsync(profile.SiteName,profile.AppPoolName,ct)!=("Stopped","Stopped"))
            throw new IOException("IIS state changed during recovery verification; database preparation blocked.");
        await Iis().RequireExclusivePoolAsync(profile.SiteName,profile.AppPoolName,ct);
        var rechecked=await GetSitePhysicalPathAsync(profile,ct);
        if(_configuredPublishFolder is null||!PathsEqual(_configuredPublishFolder,publishFolder)||
            string.IsNullOrWhiteSpace(rechecked)||!PathsEqual(rechecked,publishFolder))
            throw new IOException("IIS physical path changed during recovery verification; database preparation blocked.");
        if(_classicActivation is not null||File.Exists(Path.Combine(publishFolder,ClassicReleaseManifest)))
        {
            RequireCurrentClassicRelease(profile,publishFolder,staging:false,ct);
            await RequireClassicDatabaseAsync(profile,ct,_configuredPublishFolder);
            _runner.Report("[DATABASE] Classic web.config already bound in verified staging; existing database checked without creation, grants or schema mutation.");
            return;
        }
        // Validate the complete published configuration pair before SQL
        // creation/grants. Do not write unverified runtime credentials.
        _=InspectPublishedConnectionSettings(publishFolder,profile);
        if(profile.DatabaseMode==DatabaseContract.External || profile.DatabaseProvider=="Access")
            await DatabaseProviderProbe.VerifyAsync(profile,publishFolder,ct);
        if(!DatabaseContract.NeedsSql(profile))WriteConnectionString(publishFolder,profile);
        await DatabaseLifecycle.PrepareAsync(profile,_sql,ct,requireExistingSqlDatabase);
        if(DatabaseContract.NeedsSql(profile))WriteConnectionString(publishFolder,profile);
        if(profile.DatabaseMode==DatabaseContract.Local && profile.DatabaseProvider=="SQLite")
        {
            var declared=SqliteStartupInitialization.ReadRelativeFile(SqliteStartupInitialization.SourceFolder(profile),profile);
            var published=SqliteStartupInitialization.ReadRelativeFile(publishFolder,profile);
            var declaredHealth=SqliteStartupInitialization.ReadHealthPath(SqliteStartupInitialization.SourceFolder(profile),profile);
            var publishedHealth=SqliteStartupInitialization.ReadHealthPath(publishFolder,profile);
            if(!string.Equals(declared,published,StringComparison.Ordinal)||
               !string.Equals(declaredHealth,publishedHealth,StringComparison.Ordinal))
                throw new IOException("Published SQLite startup declaration differs from the selected application contract.");
            SqliteStartupInitialization.RequireHealthPath(profile,publishedHealth);
            if(published is not null)
            {
                var file=DatabaseContract.RequireLocalFile(profile);
                SqliteStartupInitialization.ValidatePlacement(profile,file,published);
                if(!File.Exists(file))
                {
                    if(requireExistingSqlDatabase || _initialProvisionPending is not { } plan ||
                        !_initialProvisionVerified || _initialProvisionSiteId is not long id)
                        throw new IOException("Declared SQLite initialization is only allowed on a newly created verified IIS target; existing or retried targets require the application's explicit initializer.");
                    await VerifyOwnedInitialTargetAsync(profile,plan,id,autostart:false,requireStopped:true,ct);
                    await RequireRecoveryRootOutsideIisAsync(ProjectStorage.Data(profile),ct);
                    ct.ThrowIfCancellationRequested();
                    SqliteStartupInitialization.Authorize(profile,file,published,freshTarget:true);
                    _sqliteStartupAuthorizationIssued=true;
                    _iisAttempt!.Observe("SQLITE_STARTUP_ONCE_AUTHORIZED");
                    _runner.Report("[DATABASE] One-time SQLite startup authorization written; application must initialize under its own IIS identity and pass HTTP/database checks.");
                }
            }
        }
        _runner.Report("[DATABASE] Preparation completed for selected database mode; schema and live health verification remain separate.");
    }

    public async Task VerifyDatabaseAfterStartupAsync(DeploymentProfile profile,CancellationToken ct=default)
    {
        if(_classicActivation is not null||File.Exists(Path.Combine(profile.HostingRoot,ClassicReleaseManifest)))
        {
            RequireCurrentClassicRelease(profile,profile.HostingRoot,staging:false,ct);
            await RequireClassicDatabaseAsync(profile,ct,_configuredPublishFolder);
            _runner.Report("[DATABASE][POST-START] Existing classic database selection verified; application schema and data rollback are not asserted.");
            return;
        }
        var detail=await DatabaseLifecycle.VerifyAfterStartupAsync(profile,_sql,ct,_configuredPublishFolder);
        if(_sqliteStartupAuthorizationIssued)
        {
            SqliteStartupInitialization.VerifyConsumed(profile.DatabaseFilePath);
            _runner.Report("[DATABASE][POST-START] One-time SQLite authorization consumed and claim retained.");
        }
        _runner.Report("[DATABASE][POST-START] "+detail);
    }
}
