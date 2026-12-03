'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const d=app('Services/DeploymentService.cs'),s=app('Services/AppDataService.cs'),v=app('Services/DeploymentService.V346.cs');
const w=app('WizardForm.cs'),form=app('SettingsForm.cs'),q=app('Services/PostSuccessArtifactCleanup.cs');
const publish=section(d,'public async Task<string> PublishAsync','private static bool IsStaleStaticWebAssetFailure');
const local=section(d,'private async Task BuildFastLocalTestAsync','private static (bool Ok, string Detail) CheckFrontendDependenciesFast');
const checks=[
 ['software opt-ins default OFF',['GitVerification','StableWorkspaceSync','ExtendedSourceVerification'].every(k=>s.includes(k+' { get; set; } = false'))],
 ['revision guarded settings persisted',['current.GitVerification = gitVerification.Value','current.StableWorkspaceSync = stableWorkspaceSync.Value','current.ExtendedSourceVerification = extendedSourceVerification.Value','current.AutomaticRecoveryBackup = automaticRecoveryBackup.Value','current.AdvancedHealthCheck = advancedHealthCheck.Value'].every(k=>s.includes(k))&&form.includes('SaveManagerPaths(_settings.Revision, release, repository, workspace, git, sync, extended, recovery, health)')],
 ['direct generic path and Git policy',publish.includes('!protection.StableWorkspaceSync')&&publish.includes('protection?.GitVerification')],
 ['preserve credentials/session',ordered(publish,'clone.SqlPassword = profile.SqlPassword','clone.SqlCredentialConfigured = profile.SqlCredentialConfigured','_sql.Connections.ShareSession(profile, clone)')],
 ['skip workspace proof',publish.includes('if (directCheckout) _sourceInventoryPrefetch.Cancel();')&&publish.includes('var fastProof = directCheckout ? null :')],
 ['optional full local inventory bypassed',ordered(local,'if (minimalDirect)','await BuildMinimalLocalTestAsync','return;','CaptureLocalInputs')],
 ['legacy direct Git opt-in',local.includes('var verifyLocalGit = profile.DirectCheckoutBuild && string.Equals(profile.GitSourceVerificationMode, "Strict"')&&local.includes('var finalGit = verifyLocalGit')],
 ['minimal local avoids whole-source hashes and Git commands',!/CaptureLocalInputs|ComputeSmartState|ReadLocalGitEvidenceAsync|GitAsync|WorkspaceSynchronizer/.test(v)],
 ['one explicit frontend owner',v.includes('var gwdOwnsFrontend = client is not null && !projectOwnsFrontend')&&v.includes('gwdOwnsFrontend ? " -p:SkipClientBuild=true"')],
 ['Neutral implicit restore; explicit policy prevents duplicate restore',v.includes('profile.DependencyResolutionMode != "Neutral"')&&v.includes('restoreArgument = " --no-restore"')],
 ['actual compiler success and distinct local receipt',ordered(v,'if (result.ExitCode != 0) ThrowBuildFailure','File.WriteAllText(Path.Combine(output, ".gwd-local-build.json")')&&!v.includes('WriteSmartState(')&&q.includes('".smart-deploy-state.json" or ".gwd-local-build.json"')],
 ['prefetch requires opt-in',w.includes('UsesModernDotNet && _appData.GetSettings().StableWorkspaceSync')],
 ['version consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows build and acceptance NOT_RUN.');
