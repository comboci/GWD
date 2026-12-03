'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const e=app('Services/DeploymentService.cs'), c=app('Services/PostSuccessArtifactCleanup.cs'), local=section(e,'private async Task BuildFastLocalTestAsync','private static (bool Ok, string Detail) CheckFrontendDependenciesFast');
const pub=section(e,'public async Task<string> PublishAsync','private static bool IsStaleStaticWebAssetFailure');
const cli=read('src/DeploymentManager.Cli/Program.cs'), wizard=app('WizardForm.cs');
const checks=[
 ['local before staging',ordered(pub,'var localRoot = Path.Combine(_appData.Root, "LocalTestResults")','await BuildFastLocalTestAsync','return localOutput','var stagingRoot =')],
 ['real MSBuild on every local attempt',local.includes('Always invoke MSBuild.')&&!local.includes('trace.AddSkipped("dotnet incremental build"')],
 ['explicit local config',local.includes('-c {profile.LocalBuildConfiguration} --no-restore')],
 ['CLI backup gated',ordered(cli,'deployment.ValidatePreviousPayloadBackupPolicy(profile, previousSitePath)','if (profile.CreateBackupBeforeDeployment && !deployment.IsFullRedeployRecovery)','backup = CreateBackup(profile)')],
 ['recovery requires explicit policy',e.includes('RECOVERY_BACKUP_REQUIRED')&&e.includes('PERSISTENT_DATA_BACKUP_REQUIRED')&&!e.includes('profile.CreateBackupBeforeDeployment = true;')],
 ['staging not deleted during activation',!e.includes('else Directory.Delete(stagingFolder, recursive: true);')],
 ['backup/previous retention',!section(e,'public void CleanupCommittedAttempt(','private static void RequireExplicitBackupForPersistentData').includes('Directory.Delete(')],
 ['cleanup ownership and lease',c.includes('ValidateInventory(job, ct)')&&c.includes('CheckOwner(job); CheckRecovery(job)')&&c.includes('TryLease(operation)')],
 ['success starts deferred worker',ordered(wizard,'if (v345SuccessMessage is not null','BeginInvoke(new Action(StartV345Cleanup))','MessageBox.Show(this, v345SuccessMessage')],
 ['no recursive delete of cleanup paths',!c.includes('recursive: true')&&c.includes('Unrecorded content; cleanup refused')],
 ['version coherent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows runtime NOT_RUN.');
