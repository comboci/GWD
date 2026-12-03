'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const w=app('WizardForm.cs'), d=app('Services/DeploymentService.cs'), q=app('Services/CodeQualitySession.cs'), sync=app('Services/WorkspaceSynchronizer.cs');
const view=app('UI/Pages/ReviewStageView.cs'), collector=read('src/DeploymentManager.CodeQuality/Diagnostics.cs');
const policy=app('WizardForm.Dependencies.cs'), source=app('WizardForm.SourceAndTarget.cs'), review=app('WizardForm.ReviewAndLocation.cs'), settings=app('Services/AppDataService.cs'), model=app('Models/DeploymentProfile.cs'), trace=app('Services/BuildPerformanceTrace.cs');
const deploy=section(w,'private async Task DeployAsync()','private async Task NotifyDeploymentOutcomeAsync');
const start=section(q,'public void Start(','internal void BindVerifiedSourceFingerprint');
const checks=[
 ['elapsed starts before optional preparation',ordered(deploy,'elapsedTimer.Tick +=','elapsedTimer.Start();','_deploymentStatus = "DEPLOYMENT IN PROGRESS"','RequireSavedProjectProfile();','_history.BeginAttempt','codeQuality.Start(')],
 ['no duplicated pre-deploy source scan',!start.includes('Directory.')&&!start.includes('File.')&&!start.includes('Fingerprint(root)')&&!q.includes('EnumerateSource(')&&start.includes('initializeStore: false')],
 ['no initial store writes on fast collector',collector.includes('if (initializeStore) { _store.Retain(); _store.Save(Build); }')&&collector.includes('if (_deferredStoreInitialization) _store.Retain(50, Build.BuildId);')],
 ['fingerprint from required verified inventory only',ordered(d,'PrepareStableWorkspaceCore(profile, ct, lockedWorkspace)','verifiedFastInputs = sync.VerifiedSourceFiles','BindVerifiedSourceFingerprint(sync.VerifiedSourceFiles)')&&q.includes('SHA256-InventoryV1:')&&q.includes('SourceFingerprint = "Unavailable"')],
 ['preflight visible',deploy.includes('[PREPARE] Recording deployment history')&&deploy.includes('[PREFLIGHT] Acquiring exclusive IIS target lease')&&deploy.includes('[BUILD] Entering source preparation and build-plan selection')],
 ['workspace progress and cancellation',sync.includes('Incoming source scan')&&sync.includes('Verify synchronized workspace')&&sync.includes('still running.')&&sync.includes('Hash(entry, ct, buffer, hash, out var bytesRead)')&&sync.includes('hash.AppendData(buffer.AsSpan(0, read))')&&sync.includes('Workspace SHA256 verification failed')],
 ['review explains actual fast eligibility',view.includes('Verified Fast IIS Update: reuse requires Offline Only')&&!view.includes('fingerprint-based build skips are disabled')],
 ['normal default Hybrid; Fast defaults Offline',model.includes('DependencyResolutionMode { get; set; } = "Hybrid"')&&settings.includes('DependencyResolutionMode { get; set; } = "Hybrid"')&&app('Models/BuildDependencyModes.cs').includes('string FastIisUpdate = "Offline Only"')&&policy.includes('ApplyCurrentDependencyMode(_dependencyModes.ForBuild(selected))')],
 ['both build-mode selectors apply policy',source.includes('SelectBuildMode(buildMode.SelectedItem?.ToString()')&&review.includes('SelectBuildMode(index switch')],
 ['manual Fast choice does not overwrite ordinary preference',policy.includes('RememberExplicitDependencyMode(string selected) => ApplyCurrentDependencyMode(selected)')&&policy.includes('_appData.SaveBuildDependencyModes(selected)')],
 ['live stage progress uses measured counts',trace.includes('public int? Percent => Total is > 0')&&sync.includes('reportProgress?.Invoke("Workspace SHA256 comparison", verified + mismatch, paths.Length)')&&d.includes('LastPerformanceSnapshot?.UpdateWork(phase, done, total)')],
 ['unknown work uses marquee; known work uses measured percent',w.includes('if (work.Percent is int percent)')&&w.includes('_progress.Style = ProgressBarStyle.Marquee')&&w.includes('Current stage item completion (not total deployment completion)')&&view.includes('ShowWorkProgress(')],
 ['timer tracks actual stage and log age',deploy.includes('RenderDeploymentWork();')&&w.includes('Last log {quiet:0}s ago')&&w.includes('Interlocked.Exchange(ref _lastDeploymentLogStamp')],
 ['version consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows startup timing NOT_RUN.');
