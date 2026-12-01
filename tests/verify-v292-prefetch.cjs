// Source contracts for proactive, nonmutating wizard checks.
'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const w=app('WizardForm.cs'),s=app('WizardForm.SourceAndTarget.cs'),n=app('WizardForm.Navigation.cs'),p=app('SourcePreviewInspector.cs');
const sql=app('Services/SqlConnectionStrategy.cs');
const start=section(w,'private void StartBackgroundVerificationIfReady()','private async Task RunBackgroundAutoVerificationAsync(');
const run=section(w,'private async Task RunBackgroundAutoVerificationAsync(','private void BuildScanPage()');
const scan=section(w,'private async Task ScanEnvironmentAsync(','private static string NormalizeAutoHostingRoot');
const validate=section(w,'private async Task ValidateTargetPage(','private void InvalidateEnvironmentEvidence()');
const dispose=n.slice(n.indexOf('private void DisposeContentControls()'));
const tests=[
 ['source selection starts background prefetch without navigating',s.includes('followWithEnvironment = true')&&s.includes('StartBackgroundVerificationIfReady();')&&start.includes('_ = RunBackgroundAutoVerificationAsync(request);')],
 ['initial watch creation off UI and before preview',s.includes('var pair = await Task.Run(')&&ordered(s,'await InstallWatcherAsync(input, prepared, request.Token);','var result = await InspectSourcePreviewAsync(prepared, input, request.Token);')&&!s.includes('RunSourcePreflight(preserveIdentity, followWithEnvironment);')],
 ['manifest-only source preview early exit',p.includes('Directory.EnumerateFiles(current, "*.csproj", SearchOption.TopDirectoryOnly)')&&p.includes('if (api is not null && frontendRoot is not null) break;')],
 ['navigation does not cancel wizard-owned checks',!dispose.includes('CancelBackgroundVerification()')&&!dispose.includes('CancelEnvironmentScan()')],
 ['single-flight matching key and bounded worker',scan.includes('_environmentScanKey == key && _environmentScanTask is { IsCompleted: false } existing')&&scan.includes('await existing.WaitAsync(ct);')&&scan.includes('await _environmentScanSlots.WaitAsync(ct);')],
 ['fresh cached result reused',scan.includes('Environment.TickCount64 - _environmentCheckedAt < 120000')],
 ['all independent checks off UI',scan.includes('await Task.WhenAll(iisTask, hostingTask, sdkTask, nodeTask, sqlTask);')&&scan.includes('Task.Run(() => _sql.DetectInstancesAsync(ct), ct)')],
 ['stale results never publish',ordered(scan,'await Task.WhenAll','ct.ThrowIfCancellationRequested()','key != CurrentEnvironmentKey()','_iisState = iisState')],
 ['authoritative target validation off UI',validate.includes('await Task.Run(')&&validate.includes('_environment.DetectApiProject(source)')&&validate.includes('DeploymentService.ValidatePreparedPublish(publish)')],
 ['background uses only read-only verification',!run.includes('ValidateTargetPage(')&&!run.includes('ValidateDeploymentLocationPage(')&&!run.includes('InstallIisAsync(')&&run.includes('SnapshotForHealth()')],
 ['SQL evidence scoped and not newer than explicit evidence',run.includes('TryAdoptSuccessfulVerification(_profile, probe, fingerprint, previousEvidence)')&&sql.includes('!ReferenceEquals(current, previousEvidence)')&&sql.includes('!session.Gate.Wait(0)')],
 ['remote not certified from local observations',start.includes('_profile.TargetMode == "Remote IIS Server"')&&scan.includes('key.TargetMode != "Remote IIS Server"')],
 ['source invalidation and shutdown cancel outstanding inventory',w.includes('CancelBackgroundVerification();\n        CancelEnvironmentScan();')&&s.includes('InvalidateEnvironmentEvidence();')],
 ['release metadata',read('Directory.Build.props').includes('<DeploymentManagerVersion>292.0.0</DeploymentManagerVersion>')&&JSON.parse(read('deployment-manager.version.json')).version==='292.0.0']
];
for(const [name,ok] of tests){assert(ok,name);console.log('PASS: '+name);}
console.log(tests.length+' V292 source checks; runtime and Windows timing NOT_RUN.');
