'use strict';
const fs=require('node:fs');const path=require('node:path');const assert=require('node:assert/strict');
const root=path.resolve(__dirname,'..');const read=p=>fs.readFileSync(path.join(root,p),'utf8').replace(/\r\n/g,'\n');
const app='src/DeploymentManager/', svc=app+'Services/', ps=app+'PortfolioDeployment/';
const router=read(svc+'ProjectDeploymentRouter.cs'),adapter=read(svc+'PortfolioHttpContractAdapter.cs'),builder=read(svc+'PortfolioSourceBuilder.cs');
const view=read(app+'WizardForm.ContractRouting.cs'),pre=read(app+'SourcePreviewInspector.cs'),wizard=read(app+'WizardForm.cs'),form=read(app+'WizardForm.ContractStages.cs');
const deploy=read(svc+'DeploymentService.cs'),remote=read(svc+'RemoteDeploymentService.cs'),engine=read(svc+'PortfolioDeployment.cs');
const invoke=read(ps+'Invoke-PortfolioOperation.ps1'),activate=read(ps+'Activate-NSPPortfolioRelease.ps1'),install=read(ps+'Install-NSPPortfolioIis.ps1'),common=read(ps+'NSPPortfolio.Common.ps1');
const test=read('src/DeploymentManager.SmokeTests/PortfolioSqlIisAcceptance.cs');
const stages=read(svc+'PortfolioHttpContractAdapter.Stages.cs'),sqlite=read(ps+'NSPPortfolio.SQLite.ps1'),recovery=read(ps+'Invoke-NSPPortfolioSqliteRecovery.ps1');
const ordered=(s,...a)=>{let i=-1;for(const x of a){i=s.indexOf(x,i+1);if(i<0)return false;}return true;};
const checks=[
 ['registry dispatches on contract, not selected folder name',router.includes('IProjectDeploymentAdapter')&&router.includes('Adapters.Single(a => a.Id == route.AdapterId)')&&!router.includes('NSP-Portfolio-Builder')],
 ['claimed invalid/unknown contracts fail closed',router.includes('Unsupported declared deployment adapter')&&adapter.includes('HTTP Schema 3 contract rejected')],
 ['source manifest, editor inputs, release ABI and embedded migrations checked',adapter.includes('ValidateSource(')&&adapter.includes('Microsoft.NET.Sdk.Web')&&adapter.includes('Editor publish layout mismatch')&&adapter.includes('SQL migration differs')],
 ['package SHA256 and binary identity checked',adapter.includes('Release SHA256 inventory mismatch')&&adapter.includes('Published binary version differs')],
 ['contract uses standard stages and requires explicit operation, not automatic mutation',pre.includes('ProjectDeploymentRouter.Detect(folder, ct)')&&view.includes('NextContractStageAsync')&&view.includes('AutoPlanContractAsync')&&wizard.includes('!BlocksGenericWorkflow && CanNavigateInteractively() && CanAutoDeployStart()')&&!router.includes('Form CreateWorkflow')&&!view.includes('dialog.ShowDialog(this)')],
 ['generic engine rechecks before build and remote bootstrap',ordered(deploy,'public async Task<string> PublishAsync','PortfolioDeployment.RequireGenericTarget(profile);')&&remote.includes('PortfolioDeployment.RequireGenericTarget(profile);')&&engine.includes('ProjectDeploymentRouter.RequireGenericSource(profile)')],
 ['source preparation explicit, Git scope verified, no npm command',view.includes('Confirm source build')&&builder.includes('RequireCleanHeadAsync')&&builder.includes('ExtractVerifiedArchive')&&builder.includes('Archive differs from committed Git blob')&&!/Run(?:Checked)?Async\(npm/i.test(builder)],
 ['existing restore policy reused, single explicit restore then publish no restore',ordered(builder,'PortfolioRestoreArguments(profile)','await runner.RunCheckedAsync(dotnet, restore','-c Release --no-restore')&&builder.includes('BuildSourceRestoreArguments(profile, paths.NugetPackages, config, offline)')],
 ['workspace SHA256 verification and embedded package validation retained',ordered(builder,'WorkspaceSynchronizer.Sync(snapshot, work','WorkspaceSynchronizer.Verify(snapshot, work','PortfolioHttpContractAdapter.ValidatePackage(output','Operation = "Validate", Apply = false')],
 ['read-only Health and dedicated FastUpdate dispatcher',invoke.includes("$op -in @('Update','FastUpdate')")&&invoke.includes("$op -eq 'Health'")&&engine.includes('Validate and Health are read-only')],
 ['active plan proof checked under adapter mutex before any release switch',ordered(activate,'$lock.WaitOne(0)','$activeProof=','if($ExpectedActiveProof','GWD_ACTIVE_PROOF=','Stop-NspOnly')&&engine.includes('ValidActiveProof')&&view.includes('prior.Proof')],
 ['same-release fast no-op requires verified inventory and live HTTP before any stop',ordered(activate,'if($Fast -and','Assert-NspInventory $previous $new.files','Test-NspHttpHealth','Assert-NspActiveRelease','FAST_NOOP','Stop-NspOnly')],
 ['HTTP 5088 and exact health location retained',common.includes("$script:NspPort = 5088")&&install.includes("@('/api/health','/api/v1/health')")&&install.includes("$healthAnonymous.SetAttributeValue('userName','')")&&!install.includes(".Add($script:NspSite,'https'")],
 ['real SQL/IIS harness refuses non-disposable or occupied database',test.includes('GWD_ISOLATED_SQL_IIS_CONFIRM')&&test.includes('database_id > 4')&&test.includes('TrustServerCertificate"]=false')&&test.includes('InitializeSql",true')&&test.includes('RestoreDrill",true')],
 ['SQLite recovery is routed separately from SQL initialization',stages.includes('x!="InitializeSql"')&&engine.includes('request.Operation=="InitializeSql"')&&invoke.includes('Invoke-NSPPortfolioSqliteRecovery.ps1')&&invoke.includes('Backup-NSPPortfolio.ps1')],
 ['SQLite cold backup excludes sidecars, uses exclusive source and CreateNew destination',ordered(sqlite,'Assert-NspSqliteColdFile $Source','[IO.FileShare]::None','[IO.FileMode]::CreateNew')&&sqlite.includes("@('-wal','-shm','-journal')")],
 ['SQLite backup verifies integrity before completing manifest',ordered(recovery,'$lock.WaitOne(0)','Copy-NspSqliteColdFile $source','Assert-NspSqliteIntegrity','Copy-NspSqliteAssets','Assert-NspInventory $dest','[IO.File]::Move($pending')],
 ['SQLite restore isolated and verified without cutover',recovery.includes('Assert-SeparatePaths @($HostingRoot,$DataRoot,$BackupRoot,$RestoreRoot)')&&ordered(recovery,'$manifest=Read-NspSqliteBackup','if(-not $Apply)','New-Item -ItemType Directory -Path $RestoreRoot','Assert-NspInventory $RestoreRoot','Assert-NspSqliteIntegrity')&&!recovery.includes('Stop-NspOnly')&&!recovery.includes('Set-NspReleasePath')],
 ['restore proof propagated and native verification read-only',stages.includes('ExpectedBackupManifestHash=apply&&request.Operation=="RestoreDrill"?recoveryProof:""')&&sqlite.includes('Approved SQLite backup manifest changed')&&sqlite.includes('mode=ro&immutable=1')&&sqlite.includes('PRAGMA integrity_check')&&sqlite.includes('PRAGMA foreign_key_check')],
 ['successor candidate retains explicit acceptance status',Number(JSON.parse(read('deployment-manager.version.json')).version.split('.')[0])>=309&&read('deployment-manager.version.json').includes('NOT ACCEPTED')]
];
for(const [name,ok] of checks){assert.ok(ok,name);console.log('PASS: '+name)}
console.log(checks.length+' source guards; runtime/Windows acceptance NOT_RUN by source guard.');
