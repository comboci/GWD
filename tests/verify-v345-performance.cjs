'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const d=app('Services/DeploymentService.cs'),v=app('Services/DeploymentService.V345.cs');
const f=app('Services/DeploymentService.FastIncremental.cs'),q=app('Services/PostSuccessArtifactCleanup.cs');
const w=app('WizardForm.cs'),c=read('src/DeploymentManager.Cli/Program.cs');
const p=app('Services/PortfolioSourceBuilder.cs'),m=app('Models/DeploymentProfile.cs');
const t=app('Services/BuildPerformanceTrace.cs');
const publish=section(d,'public async Task<string> PublishAsync','private static bool IsStaleStaticWebAssetFailure');
const local=section(d,'private async Task BuildFastLocalTestAsync','private static (bool Ok, string Detail) CheckFrontendDependenciesFast');
const checks=[
 ['local before staging',ordered(publish,'var localRoot = Path.Combine(_appData.Root, "LocalTestResults")','await BuildFastLocalTestAsync','return localOutput','var stagingRoot =')],
 ['one shared application backup owner; CLI consumes verified result',ordered(c,'deployment.ValidatePreviousPayloadBackupPolicy(profile, previousSitePath)','target = await deployment.ActivateStagingAsync(profile, stage)','backup = deployment.CurrentVerifiedBackup ?? backup')&&!c.includes('CreateBackup(profile)')&&ordered(d,'public async Task<string> ActivateStagingAsync','if (profile.CreateBackupBeforeDeployment && string.Equals(profile.DeploymentLayout, "Single Folder"','BackupIntegrity.CopyNewTree(target, rollback, ct, RequirePrivateBackupDirectory)','_activeRollbackFolder = rollback')],
 ['staging not deleted during activation',!d.includes('else Directory.Delete(stagingFolder, recursive: true);')],
 ['local invocation is not marked skipped',!local.includes('trace.AddSkipped("dotnet incremental build"')],
 ['defaults explicit and conservative',m.includes('CreateBackupBeforeDeployment { get; set; } = false')&&m.includes('KeepPreviousDeploymentForRollback { get; set; } = false')&&m.includes('TestArtifactRetentionDays { get; set; } = 2')&&m.includes('BackgroundCleanupAfterSuccess { get; set; } = true')],
 ['direct checkout is default for generic local ASP.NET Core (V346 supersedes V345 default)',publish.includes('!protection.StableWorkspaceSync')&&publish.includes('directCheckout ? AcquireDirectCheckoutLease(profile) : null')&&publish.includes('directCheckout ? null : AcquireWorkspaceLease(profile)')],
 ['local compiler never skips merely by fingerprint',ordered(local,'// Always invoke MSBuild.','if (!restoredThisInvocation)','-c {profile.LocalBuildConfiguration} --no-restore','RequiresForcedLocalBuild','_runner.RunAsync(dotnet, buildArguments')],
 ['optional local verified inventory independent of source control',!local.includes('ReadLocalGitEvidenceAsync')&&local.includes('CaptureLocalInputs')&&local.includes('ComputeSmartStateFromInventory')&&v.includes('RequireUnchangedLocalInputs')],
 ['separate local state',d.includes('"LocalBuildState", profile.LocalBuildConfiguration')&&d.includes('if (profile.BuildMode == "Fast Local Test") return null;')],
 ['owned stable workspace',publish.includes('PrepareStableWorkspaceCore(profile, ct, lockedWorkspace)')&&v.includes('.gwd-workspace-owner.json')],
 ['actual locked dependency proof',v.includes('InstalledNpmPackagesPresent(client, packages)')&&v.includes('InstalledNpmPackagesPresent(client, present)')&&v.includes('NpmDependencyKey(profile, client, toolchain)')&&v.includes('if (installedThisInvocation)')],
 ['single frontend owner',local.includes('run build --loglevel=error')&&local.includes('-p:SkipClientBuild=true')],
 ['artifact eligibility independent of backup flags',f.includes('profile.RequiresNode && IsOfflineOnly(profile);')&&!f.includes('backup is disabled')&&!f.includes('rollback retention is disabled')],
 ['persistent protection refusal before deployment',d.includes('PERSISTENT_DATA_BACKUP_REQUIRED')&&d.includes('RECOVERY_BACKUP_REQUIRED')&&c.includes('ValidatePreviousPayloadBackupPolicy')],
 ['backup retained, no automatic displaced deletion',!section(d,'public void CleanupCommittedAttempt','private static void RequireExplicitBackupForPersistentData').includes('Directory.Delete(')],
 ['durable ownership and operation lease',q.includes('.gwd-v345-cleanup-owner')&&q.includes('stream.Flush(true)')&&q.includes('operation.lock')&&q.includes('worker.lock')],
 ['cleanup fails closed on unknown data',q.includes('Unrecorded content; cleanup refused:')&&q.includes('ValidateInventory(job, ct)')&&q.includes('CheckRecovery(job)')],
 ['only inventory files and nonrecursive folders deleted',q.includes('Directory.Delete(path, false)')&&q.includes('Directory.Delete(job.Folder, false)')&&!q.includes('recursive: true')],
 ['GUI modeless success starts cleanup',ordered(w,'dialog.Shown += (_, _) => StartV345Cleanup();','dialog.Show(this);')],
 ['CLI emits result before launching worker',ordered(c,'Console.Out.Flush();','StartDetachedCleanupWorker();')],
 ['Portfolio exact workspace reuse rechecked',ordered(p,'committed = CaptureCommittedWorkspace(work, expected, ct);','var final = CaptureCommittedWorkspace(work, expected, ct);')&&p.includes('PostSuccessArtifactCleanup.Enqueue')],
 ['stage timestamps and result classification',t.includes('DateTimeOffset.UtcNow')&&t.includes('AddMeasuredResult(name, sw.Elapsed, detail, result, startedAt);')],
 ['release consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; runtime/Windows performance NOT_RUN.');
