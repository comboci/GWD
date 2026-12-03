'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const w=app('Services/DeploymentService.cs'), f=app('Services/DeploymentService.FastIncremental.cs');
const sync=app('Services/WorkspaceSynchronizer.cs');
const publish=section(w,'public async Task<string> PublishAsync','private static bool IsStaleStaticWebAssetFailure');
const reuse=section(f,'private async Task<bool> TryPrepareFastArtifactAsync','private void RememberFastArtifactCandidate');
const commit=f.slice(f.indexOf('private void CommitFastArtifactReceipt'));
const checks=[
 ['fast candidate uses verified source inventory',publish.includes('verifiedFastInputs = sync.VerifiedSourceFiles')&&sync.includes('VerifiedSourceFiles = expected')&&f.includes('verifiedInputs.Select')],
 ['legacy hosted reuse remains disabled',publish.includes('if (false && profile.BuildMode == "Fast IIS Update"')],
 ['full fallback actually executes full build',ordered(publish,'TryPrepareFastArtifactAsync','_fastFullFallback = true;','profile.BuildMode = "Full IIS Deploy";')],
 ['no reuse during unresolved recovery',f.includes('RequiresFullRedeploy: false')&&w.includes('allowFullRedeployRecovery')],
 ['exact source/toolchain and explicit independent frontend decision',f.includes('previous.CompleteHash == next.CompleteHash')&&f.includes('previous.BackendHash == next.BackendHash')&&f.includes('previous.FrontendDependenciesHash == next.FrontendDependenciesHash')&&f.includes('next.IndependentOutput == previous.IndependentOutput')],
 ['same release version and target required',f.includes('previous.Version == next.Version')&&f.includes('previous.ScopeHash == next.ScopeHash')&&f.includes('previous.ToolchainHash == next.ToolchainHash')],
 ['strict live provenance before copying cached artifact',ordered(reuse,'RequireExclusivePhysicalTargetAsync','RequireHostedBaselineProvenanceAsync(strictProbe, prior, ct)','var cached = OwnedFastStage','CopyDirectory(cached, output, ct)')&&!reuse.includes('CopyDirectory(hosted,')],
 ['cache source and copied bytes verified',ordered(reuse,'InventoryDigest(inventory) != receipt.InventoryHash','CopyDirectory(cached, output, ct)','VerifyRecoveryInventory(output, inventory, ct)','VerifyRecoveryInventory(cached, inventory, ct)')],
 ['only declared generated frontend output rebuilt',reuse.includes('BuildNpmInstallArguments("Offline Only", cache, "ci", false)')&&reuse.includes('Frontend build changed non-cache workspace inputs')&&f.includes('return name is "dist" or "out" ? name : null')],
 ['new release identity and unchanged API bytes before success',ordered(reuse,'ReissueReusedReleaseEvidence(profile, output, ct)','HashPublishedApiPayload(output), apiHash','WriteSmartState(output, current)','VerifyActivatedDeployment(profile, output)')],
 ['failed cache cannot overlay full staging',publish.includes('Fallback staging path already exists.')&&publish.includes('Directory.EnumerateFileSystemEntries(output).Any')],
 ['cache only retained after successful commit',w.includes('ShouldRetainFastArtifact(stagingFolder)')&&commit.includes('Resolved: true')&&commit.includes('RecoveryMarkersClearedForCleanup()')&&ordered(commit,'candidate.InventoryHash != InventoryDigest','File.Move(temp, path, overwrite: true)')],
 ['recovery protection retained for fallback/reuse',w.includes('Previous payload and backup retained')&&!section(w,'public void CleanupCommittedAttempt(','private static void RequireExplicitBackupForPersistentData').includes('Directory.Delete(')],
 ['release consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; runtime/Windows performance NOT_RUN.');
