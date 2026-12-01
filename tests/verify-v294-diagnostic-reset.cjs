const assert = require('node:assert/strict');
const { app, read } = require('./source-contract-r03.cjs');
const service=app('Services/DiagnosticResetService.cs'), ui=app('WizardForm.DiagnosticReset.cs');
const wizard=app('WizardForm.cs'), log=app('Services/LogService.cs');
const checks=[
 ['single global operator action',wizard.includes('Clear All Logs && Diagnostics...')&&wizard.includes('await ResetDiagnosticHistoryAsync()')],
 ['explicit destructive confirmation and idle guard',ui.includes('MessageBoxDefaultButton.Button2')&&ui.includes('answer != DialogResult.Yes || !CanNavigateInteractively()')],
 ['six allowlisted stores',service.includes('data.Logs, data.ErrorReports, data.CrashReports, data.InternalDiagnosticsFolder')&&service.includes('Path.Combine(data.Root, "CodeQuality"), history.Root')],
 ['protect recovery and profile data',service.includes('Path.Combine(data.Root, "IisAttempts")')&&service.includes('p.DataProtectionKeyRingPath')&&service.includes('DeploymentPathSafety.RequireSeparate(root, path!)')],
 ['no recursive directory deletion',!service.includes('recursive: true')&&service.includes('recursive: false')&&service.includes('FileAttributes.ReparsePoint')],
 ['rotation precedes disk cleanup',service.indexOf('log.RotateForDiagnosticReset(onRotated)')<service.indexOf('foreach (var root in roots)\n        {')&&log.includes('var next = StartNewSession();\n            onRotated();')],
 ['fresh log and recovery evidence excluded',service.includes('string.Equals(path, freshLog')&&service.includes('name.EndsWith(".unresolved"')],
 ['worker and atomic pending queue reset',ui.includes('await Task.Run(() =>')&&ui.includes('lock (_pendingUiLogSync)')&&ui.includes('_pendingUiLogLines.Clear();')],
 ['clear session diagnostic memory',['_uiLogLines.Clear();','_notices.Clear();','_pendingNotices.Clear();','_runtimeMetrics.ClearHistory();','_deployment.ResetPerformanceSnapshot();','_lastErrorReportPath = null;'].every(x=>ui.includes(x))],
 ['partial failure visible and no state rewrite',ui.includes('result.Failures.Count')&&ui.includes('Diagnostic reset partial')&&!ui.includes('_persistentState.LastResult =')&&!ui.includes('ResetWizard(')],
 ['history and internal writers serialized',service.includes('history.ClearDiagnosticHistory')&&service.includes('InternalDiagnostics.ClearStoredLogs')],
 ['release metadata coherent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows runtime NOT_RUN.');
