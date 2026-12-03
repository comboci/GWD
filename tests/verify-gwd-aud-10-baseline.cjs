'use strict';
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.join(__dirname, '..', 'src', 'DeploymentManager');
const read = p => fs.readFileSync(path.join(root,p),'utf8');
const baseline=read('Services/OperationPerformanceBaseline.cs'), runner=read('Services/CommandRunner.cs'),
    wizard=read('WizardForm.cs'), gui=read('WizardForm.PerformanceBaseline.cs'),
    compile=read('WizardForm.CompileOnly.cs'), cli=read('../DeploymentManager.Cli/Program.cs');
assert(baseline.includes('AsyncLocal<OperationPerformanceBaseline?>'));
assert(baseline.includes('right - Math.Max(left, end)') && baseline.includes('c.ProcessStarted && c.Tool == tool'));
assert(!/Process\.Start\(|RunAsync\(|Directory\.Enumerate|File\.Write/.test(baseline.replace('CommandRunner.RunAsync calls','CommandRunner calls')));
assert(baseline.includes('RequestedConfiguration') && baseline.includes('NOT_MEASURED:'));
assert(runner.includes('processStarted = true;') && runner.includes('baseline.RecordCommand('));
assert(gui.includes('!_capturePerformanceBaseline ? null') && gui.includes('Capture performance baseline (session only)'));
assert(wizard.includes('BeginSelectedPerformanceBaseline("GUI " + _profile.BuildMode)') &&
    compile.includes('BeginSelectedPerformanceBaseline("GUI Compile Only")'));
assert(cli.includes('parsed.Has("performance-baseline")') && cli.includes('result.Data["performanceBaseline"]'));
console.log('AUD-10 source guard only; no runtime or benchmark evidence.');
