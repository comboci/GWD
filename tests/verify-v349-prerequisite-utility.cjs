'use strict';
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.join(__dirname,'..','src','DeploymentManager');
const read = p => fs.readFileSync(path.join(root,p),'utf8');
const wizard=read('WizardForm.cs'), nav=read('WizardForm.Navigation.cs'), utility=read('WizardForm.PrerequisiteUtility.cs'),
    installers=read('WizardForm.InstallersAndSql.cs'), env=read('Services/EnvironmentService.cs'),
    cache=read('Services/MachineToolchainReadiness.cs'), compile=read('Services/DeploymentService.StandardDotNet.cs'),
    entry=read('Services/DeploymentService.CompileOnly.cs');
assert(utility.includes('UsesModernDotNet && ReuseSavedIisTarget') && nav.includes('!(index is 2 or 4)'));
assert(wizard.includes('if (SkipRoutinePrerequisites)') && wizard.includes('Prerequisite Utility...'));
assert(wizard.includes('if (PrerequisiteUtilityOpen) { ReturnFromPrerequisiteUtility(); return; }') &&
    wizard.includes('!IndependentUtilityOpen && CanNavigateInteractively() && CanAutoDeployStart()'));
assert(installers.includes('RefreshPrerequisiteUtilityAsync(force: true)') && utility.includes('_environment.InvalidateToolchainReadiness()'));
assert(env.includes('MachineToolchainReadiness.SdkKey(executable, major)') &&
    env.includes('MachineToolchainReadiness.NodeKey(node, npm)') && cache.includes('if (!result.Installed) Forget()'));
assert(cache.includes('if (key is null) return await probe()') && cache.includes('LastWriteTimeUtc') &&
    cache.includes('Directory.EnumerateDirectories(sdkRoot)'));
assert(entry.includes('RunStandardDotNetAsync(profile, output: null,') &&
    compile.includes('BuildRestoreProperties(profile)') && compile.includes('dotnet build') &&
    !compile.includes('CheckDotNetSdkAsync') && !compile.includes('CheckNodeAsync'));
console.log('Prerequisite utility source guards only; Windows runtime and timing not tested.');
