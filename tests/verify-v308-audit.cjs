'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const s=read('src/DeploymentManager.SmokeTests/WorkspaceSyncTests.cs');
const p=read('src/DeploymentManager.SmokeTests/Program.cs');
const b=read('src/DeploymentManager.SmokeTests/WorkspaceBenchmarkTests.cs');
const t=app('Services/BuildPerformanceTrace.cs'),f=app('Services/DeploymentService.FastIncremental.cs');
const w=read('.github/workflows/portfolio-http.yml'),doc=read('docs/V308-ACCEPTANCE.md');
const checks=[
 ['archive discovery asserts normalized actual path, not a bypass',s.includes('detectedApi is not null')&&s.includes('Path.GetFullPath(detectedApi), Path.GetFullPath(profile.ApiProjectPath), StringComparison.OrdinalIgnoreCase')&&s.includes('Stale archive project selection cannot change canonical source root')],
 ['independent digest fixture uses normalized paths',s.includes('paths.Select(p => Path.GetFullPath(Path.Combine(fpRoot, p)))')],
 ['both measured result paths classify negative outcomes',t.split('AddMeasuredResult(name, sw.Elapsed, detail, result, startedAt);').length===3&&t.includes('result is DeploymentService.OfflinePackageValidation offline && !offline.Ok')&&t.includes('result is ValueTuple<bool, string> probe && !probe.Item1')&&t.includes('command.ExitCode != 0')],
 ['result regression asserts failure and skipped distinction',s.includes('Performance reports distinguish negative dependency results')&&s.includes('"FAILED", "FAILED", "DONE", "FAILED", "SKIPPED"')],
 ['Fast fallback reasons do not weaken actual eligibility',f.includes('dependency mode is not Offline Only')&&!f.includes('backup is disabled')&&!f.includes('rollback retention is disabled')&&f.includes('profile.RequiresNode && IsOfflineOnly(profile);')&&f.includes('normal owned IIS attempt is unavailable')],
 ['missing real UI contract explicitly blocks baseline retention',ordered(f,'!manifest.RootElement.TryGetProperty("uiVersionVerified"','app-owned gwd-ui-version.json did not establish','return;','!state.DependenciesValidated','return;','_pendingFastArtifact = new')],
 ['benchmark matches historical file counts and includes safety case',b.includes('included = 1960, bytesPerFile = 4096')&&b.includes('(".closeout", 2849), (".recovery", 1395), ("TestResults", 1355)')&&b.includes('same_length_timestamp_changed_input')&&b.includes('result.Mismatch != 0')],
 ['benchmark asserts real pass bytes and excluded archive names',b.includes('passes.Sum(pass => pass.bytes) != expectedBytes')&&b.includes('Verify incoming source')&&b.includes('Verify synchronized workspace')&&b.includes('excluded.Any(item => Directory.Exists')],
 ['prefetch cost and limitations explicit',b.includes('serialTotalMs')&&b.includes('prefetchedHashBytes')&&b.includes('synthetic_workspace_only')&&b.includes('real deployment benchmark NOT_RUN')],
 ['CI runs audit and stores synthetic evidence',p.includes('--workspace-benchmark')&&w.includes('--workspace-benchmark')&&w.includes('--deployment-startup')&&w.includes('verify-v308-audit.cjs')&&w.includes('GWD-synthetic-workspace-benchmark')],
 ['actual deployment target not fabricated',doc.includes('1,106 s (18:26)')&&doc.includes('<=300 s')&&doc.includes('NOT_RUN here')],
 ['release consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; owner-machine benchmark NOT_RUN.');
