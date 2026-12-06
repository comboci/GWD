'use strict';
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'..','src','DeploymentManager');
const read=p=>fs.readFileSync(path.join(root,p),'utf8');
const engine=read('Services/DeploymentService.StandardDotNet.cs'), compile=read('Services/DeploymentService.CompileOnly.cs');
const restore=read('Services/DeploymentService.Restore.cs'), cli=read('../DeploymentManager.Cli/Program.cs');
assert(compile.includes('await RunStandardDotNetAsync(profile, output: null,'));
assert(engine.split('_runner.RunAsync(').length===2 && compile.split('_runner.RunAsync(').length===2 && engine.includes('RunOwnedCompileCommandAsync(compileRecoveryMarker') && engine.includes('if (result.ExitCode != 0) throw new StandardDotNetCommandException'));
assert(engine.includes('BuildRestoreProperties(profile)') && restore.includes('if (mode == "Neutral") return "";'));
assert(engine.includes('AcquireDirectCheckoutLease(profile)') && engine.includes('IsExplicitAspNetCoreProject(project)'));
for(const prohibited of ['PublishCoreAsync(', 'ActivateStagingAsync(', 'ValidateIisPreflightAsync(', 'PrepareDatabaseForActivationAsync(', 'ProjectStorage.Validate(', 'RemoveStaleStaticWebAssetMetadata(', 'SkipClientBuild=true', '--no-incremental', 'npm run build','StandardPublishStore'])
    assert(!engine.includes(prohibited), prohibited);
assert(engine.includes('string destination, StandardDotNetOptions? options') && engine.includes('Choose a new Publish Folder'));
assert(cli.indexOf('return await RunStandardArtifactCommandAsync(appData, args)') < cli.indexOf('var projectName = RequireProject(args);'));
const independent=cli.slice(cli.indexOf('private static async Task<CliResult> RunStandardArtifactCommandAsync'),cli.indexOf('private static async Task<CliResult> RunStandardCopyCommandAsync'));
assert(independent.includes('PublishStandardDotNetAsync') && independent.includes('CompileOnlyAsync') &&
    independent.includes('ex.ExitCode') && !independent.includes('ValidateAsync(') && !independent.includes('ResolveProject('));
console.log('AUD-20 source guard only; build/runtime/benchmark NOT_RUN.');
