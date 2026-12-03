'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const sync=app('Services/WorkspaceSynchronizer.cs'), d=app('Services/DeploymentService.cs'), w=app('WizardForm.cs');
const p=app('Services/SourceInventoryPrefetch.cs'), projects=app('WizardForm.Projects.cs'), deps=app('WizardForm.Dependencies.cs'), source=app('WizardForm.SourceAndTarget.cs');
const capture=section(sync,'internal static SourceInventory CaptureSourceInventory(','private static Dictionary<string, string>? TryUseSourceInventory(');
const adopt=section(sync,'private static Dictionary<string, string>? TryUseSourceInventory(','private static bool IsSameOrNested(');
const prep=section(d,'private WorkspaceSyncResult PrepareStableWorkspace(','public static string ResolveCanonicalSourceRoot(');
const worker=section(p,'private async Task<WorkspaceSynchronizer.SourceInventory?> CaptureAsync(','internal WorkspaceSynchronizer.SourceInventory? Take(');
const smoke=read('src/DeploymentManager.SmokeTests/WorkspaceSyncTests.cs');
const checks=[
 ['accepted fast-mode source starts advisory worker',ordered(w,'private void StartBackgroundVerificationIfReady','!_navigationSourceReady','_profile.BuildMode == "Fast IIS Update"','!_profile.DirectCheckoutBuild','StartSourceInventoryPrefetch','var key = CurrentLaterKey()')],
 ['coalescing, single slot, local drive restriction',p.includes('_current?.Matches(source, api) == true')&&p.includes('SemaphoreSlim _slot = new(1, 1)')&&worker.includes('DriveType.Fixed')&&p.includes('CancelAfter(TimeSpan.FromMinutes(3))')],
 ['read-only capture, immutable maps',capture.includes('Scan(source, ct, _ => { }, "Read-only source prefetch"')&&capture.includes('ReadOnlyDictionary<string, string>')&&capture.includes('ReadOnlyDictionary<string, FileStamp>')&&!capture.includes('File.Write')&&!worker.includes('Directory.CreateDirectory')&&!worker.includes('RunAsync(')],
 ['consume only completed matching task and cancel unfinished',ordered(p,'internal WorkspaceSynchronizer.SourceInventory? Take(','_current = null;','if (!request.Finished)','request.Cancellation.Cancel();','request.Matches(source, api)','IsCompletedSuccessfully: true')],
 ['scope and age validation',adopt.includes('StringComparison.OrdinalIgnoreCase')&&adopt.includes('age > MaxPrefetchAgeMs')&&adopt.includes('prefetched: inventory')],
 ['metadata filter before workspace mutation with full fallback',sync.includes('stamp != ReadStamp(entry)')&&sync.includes('files.Count != prefetched.Hashes.Count')&&ordered(sync,'var expected = TryUseSourceInventory','?? Scan(source, ct, log, "Incoming source scan"','Directory.CreateDirectory(workspace)','Scan(workspace, ct, log, "Existing workspace scan"')],
 ['full final byte verification and atomic manifest gate',ordered(sync,'var verified = Verify(','ct.ThrowIfCancellationRequested();','File.Move(manifestPath')&&sync.includes('Scan(source, ct, log, "Verify incoming source"')&&sync.includes('Scan(workspace, ct, log, "Verify synchronized workspace"')&&sync.includes('original == sourceHash')&&sync.includes('Build/Publish blocked.')],
 ['workspace lease precedes actual sync',ordered(d,'using var workspaceLease = directCheckout ? AcquireDirectCheckoutLease(profile) : AcquireWorkspaceLease(profile)','PrepareStableWorkspaceCore(profile, ct, lockedWorkspace)')&&ordered(prep,'_sourceInventoryPrefetch.Take','WorkspaceSynchronizer.SyncWithSourceInventory')],
 ['cancellation wired to project, mode, target, readiness and shutdown',projects.includes('_deployment.CancelSourceInventoryPrefetch();')&&deps.includes('_deployment.CancelSourceInventoryPrefetch();')&&source.includes('_deployment.CancelSourceInventoryPrefetch();')&&w.includes('if (!ready) _deployment.CancelSourceInventoryPrefetch();')&&ordered(w,'private void ReleaseOwnedResources()','_deployment.CancelSourceInventoryPrefetch();')],
 ['diagnostic differentiates metadata from byte scan',sync.includes('Validate prefetched source metadata')&&sync.includes('Prefetch adopted:')&&sync.includes('hashBytes={hashedBytes}')&&sync.includes('final incoming/workspace SHA256 remains mandatory')],
 ['runtime cases authored',smoke.includes('Same-size same-timestamp mutation after capture fails final byte verification')&&smoke.includes('Changed file inventory rejects prefetch')&&smoke.includes('Different source root cannot consume speculative evidence')],
 ['release consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows benchmark NOT_RUN.');
