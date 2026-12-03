'use strict';
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.join(__dirname, '..', 'src', 'DeploymentManager');
const read = p => fs.readFileSync(path.join(root,p),'utf8');
const engine=read('Services/DeploymentService.StandardDotNet.cs');
const compile=read('Services/DeploymentService.CompileOnly.cs'), restore=read('Services/DeploymentService.Restore.cs');
const gui=read('WizardForm.StandardFolderPublish.cs'), cli=read('../DeploymentManager.Cli/Program.cs');
assert(compile.includes('await CompileStandardDotNetAsync(selected,'));
assert(engine.split('_runner.RunAsync(').length===2 && engine.includes('if (result.ExitCode != 0) throw new StandardDotNetCommandException'));
assert(engine.includes('BuildRestoreProperties(profile)') && restore.includes('if (mode == "Neutral") return "";'));
assert(engine.includes('AcquireDirectCheckoutLease(profile)') && engine.includes('IsExplicitAspNetCoreProject(project)'));
for(const prohibited of ['PublishCoreAsync(', 'ActivateStagingAsync(', 'ValidateIisPreflightAsync(', 'PrepareDatabaseForActivationAsync(', 'ProjectStorage.Validate(', 'RemoveStaleStaticWebAssetMetadata(', 'SkipClientBuild=true', '--no-incremental', 'npm run build', 'Directory.Delete('])
    assert(!engine.includes(prohibited), prohibited);
const store=read('Services/StandardPublishStore.cs');
assert(engine.includes('StandardPublishStore.Begin(_appData.Root, profile, scope, ct)') &&
    store.includes('StandardPublishOutputs') && store.includes('DeploymentPathSafety.RequireSeparate(source, store)') &&
    store.includes('RejectConfiguredOverlap'));
assert(engine.includes('generation!.Complete(settings.FullSha256Verification, ct)') &&
    store.includes('Publish returned success but produced no root files'));
assert(gui.includes('_pageIndex == 0 && DirectDotNetCompile') && gui.includes('PublishStandardDotNetAsync'));
assert(cli.indexOf('return await RunStandardArtifactCommandAsync(appData, args)') < cli.indexOf('var projectName = RequireProject(args);'));
const independent=cli.slice(cli.indexOf('private static async Task<CliResult> RunStandardArtifactCommandAsync'), cli.indexOf('private static async Task<CliResult> ValidateResultAsync'));
assert(independent.includes('PublishStandardDotNetAsync') && independent.includes('CompileStandardDotNetAsync') &&
    independent.includes('ex.ExitCode') && !independent.includes('ValidateAsync(') && !independent.includes('ResolveProject('));
console.log('AUD-20 source guard only; build/runtime/benchmark NOT_RUN.');
