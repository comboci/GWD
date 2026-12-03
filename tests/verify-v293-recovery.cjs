// Static contracts for the full-redeploy recovery path; not IIS runtime evidence.
'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const engine=app('Services/DeploymentService.cs'), lease=app('Services/IisDeploymentAttempt.cs');
const policy=app('Services/DeploymentService.PersistentData.cs'), wizard=app('WizardForm.cs');
const cli=read('src/DeploymentManager.Cli/Program.cs'), sql=app('Services/SqlServerService.cs');
const begin=section(engine,'public IDisposable BeginIisAttempt(','public async Task ReviewResolvedDeploymentAsync(');
const preflight=section(engine,'public async Task ValidateIisPreflightAsync(','public BuildPerformanceTrace? LastPerformanceSnapshot');
const activate=section(engine,'public async Task<string> ActivateStagingAsync','private async Task RestoreHostedFolderSafelyAsync');
const rollback=section(engine,'public async Task CleanupFailedDeploymentAsync','public void MarkDeploymentSuccessful');
const mark=section(engine,'public void MarkDeploymentSuccessful','private static bool PathsEqual');
const health=section(engine,'public async Task<HealthCheckResult> HealthCheckAsync','public async Task<string> CollectStartupDiagnosticsAsync');
const checks=[
 ['recovery requires explicit owned lease',begin.includes('allowFullRedeployRecovery')&&lease.includes('RequireMatchingRecoveryJournal(owner, lockRoot, journalRoot)')],
 ['full fallback and backup mandatory',ordered(begin,'if (!profile.CreateBackupBeforeDeployment || !profile.KeepPreviousDeploymentForRollback)','RECOVERY_BACKUP_REQUIRED','_iisAttempt.RequireFullRedeploy()','profile.BuildMode = "Full IIS Deploy"')&&!begin.includes('profile.CreateBackupBeforeDeployment = true;')&&!begin.includes('profile.KeepPreviousDeploymentForRollback = true;')],
 ['legacy exact marker identities',lease.includes('_targetKeys.All(key => _inheritedMarkers.TryGetValue')&&lease.includes('ContentRoot = _contentRoot')],
 ['old markers retained until verified success',lease.includes('continue; // Preserve original marker')&&lease.includes('if (RequiresFullRedeploy && !_verifiedRedeploy)')&&lease.includes('health != "PASS"')&&lease.includes('commit != "PASS"')],
 ['scope and pool verified',preflight.includes('RequireExclusivePoolAsync')&&preflight.includes('RequireExclusivePhysicalTargetAsync')&&policy.includes('ParseVirtualDirectories')],
 ['complete staging before stop',ordered(activate,'VerifyActivatedDeployment(profile, stagingFolder)','ValidatePersistentKeyring(profile, target, stagingFolder)','await StopSiteForDeploymentAsync')],
 ['verified backup before replacement',ordered(activate,'CaptureRecoveryInventory(target, ct)','VerifyRecoveryInventory(rollback, inventory, ct)','Directory.Move(fullTarget, displacedRelease)')],
 ['persistent data verified before swap',ordered(activate,'PreservePersistentDirectories(profile, fullTarget, preparedRelease, ct)','HashPublishedApiPayload(preparedRelease)','Directory.Move(fullTarget, displacedRelease)')&&policy.includes('VerifyRecoveryInventory(previous, inventory, ct)')],
 ['preserve data on rollback',rollback.includes('PreserveRollbackPersistentData(profile, target, prepared, recoveryToken)')&&policy.includes('Rollback would resurrect historical-only persistent entries')&&rollback.includes('RevokeVerifiedRedeploy()')],
 ['full deployment retains prior payload',engine.includes('Previous payload and backup retained')&&!section(engine,'public void CleanupCommittedAttempt','private static void RequireExplicitBackupForPersistentData').includes('Directory.Delete(')],
 ['markers only after real success',ordered(mark,'ConfirmVerifiedRedeploy()','File.Move(pending, success, overwrite: true)','File.Delete(marker)')&&ordered(wizard,'VerifyRunningApiReleaseAsync(_profile, publish, ct)','VerifyRunningFrontendReleaseAsync(_profile, publish, ct)','MarkDeploymentSuccessful(publish)','ResolveIisAttempt()')],
 ['HTTP actual binding and no HTTPS redirect',preflight.includes('RequireSelectedHttpBindingAsync')&&health.includes('AllowAutoRedirect = false')&&health.includes('HTTP_PROTOCOL_MISMATCH')&&policy.includes('HTTPS_REQUIRED')],
 ['keyring external, scoped ACL and profile loading',policy.includes('NormalizeKeyringPath')&&policy.includes('DeploymentPathSafety.RequireSeparate(root, keyring)')&&policy.includes('ApplicationPoolIdentity')&&policy.includes('RequirePoolModify')&&policy.includes('processModel.loadUserProfile:true')],
 ['no broad grants',policy.includes('WellKnownSidType.WorldSid')&&policy.includes('WellKnownSidType.BuiltinUsersSid')&&policy.includes('Keyring has a broad public/group access rule')&&!policy.includes('File.Delete(path)')],
 ['CLI and GUI use same recovery engine',cli.includes('allowFullRedeployRecovery: true')&&wizard.includes('allowFullRedeployRecovery: true')&&cli.includes('ValidatePreviousPayloadBackupPolicy')&&wizard.includes('ValidatePreviousPayloadBackupPolicy')&&cli.includes('target = await deployment.ActivateStagingAsync(profile, stage)')&&cli.includes('backup = deployment.CurrentVerifiedBackup ?? backup')&&!cli.includes('CreateBackup(profile)')],
 ['database create only if absent',sql.includes('IF DB_ID(N')&&sql.includes('IS NULL CREATE DATABASE')&&!/DROP\s+DATABASE|TRUNCATE\s+TABLE/i.test(sql)],
 ['no destructive IIS recreation',!engine.includes('delete site ')&&!engine.includes('add site ')&&!engine.includes('iisreset')],
 ['release metadata coherent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows/IIS runtime NOT_RUN here.');
