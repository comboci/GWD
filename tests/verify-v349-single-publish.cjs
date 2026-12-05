'use strict';
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.join(__dirname, '..', 'src', 'DeploymentManager', 'Services');
const engine = fs.readFileSync(path.join(root, 'DeploymentService.cs'), 'utf8');
const direct = fs.readFileSync(path.join(root, 'DeploymentService.CompileOnly.cs'), 'utf8');
const section = (start,end) => {
    const a=engine.indexOf(start), b=engine.indexOf(end,a+start.length);
    assert(a>=0 && b>a, start); return engine.slice(a,b);
};
const publish=section('private async Task<string> PublishCoreAsync', 'private static bool IsStaleStaticWebAssetFailure');
const repair=section('private static bool IsStaleStaticWebAssetFailure','private FileStream AcquireDirectCheckoutLease');
assert(publish.indexOf('if (profile.BuildMode == "Prepared IIS Publish")') < publish.indexOf('Static Web Assets cache preparation'));
assert(publish.indexOf('Static Web Assets cache preparation') < publish.indexOf('dotnet publish attempt 1'));
assert(publish.includes('if (profile.RequiresNode)') && publish.includes('RemoveStaleStaticWebAssetMetadata(profile, "Release", ct)'));
assert(publish.includes('if (first.ExitCode != 0)') && publish.includes('if (!IsStaleStaticWebAssetFailure(diagnostic))'));
assert(publish.includes('var first = await trace.MeasureAsync("dotnet publish",') && publish.includes('var retry = await trace.MeasureAsync("dotnet publish recovery attempt",'));
assert(publish.includes('if (removed == 0)') && publish.includes('Publish was not repeated.'));
assert(publish.includes('output = retryOutput;') && publish.includes('_v345CreatedStage = output;'));
assert(publish.includes('TrackTemporaryPublishFolder(retryOutput)') && !publish.includes('Directory.Delete(output, recursive: true)'));
assert(publish.split('dotnet publish attempt 2').length===2);
assert(publish.includes('profile.RequiresNode && !projectOwnsFrontend') && publish.includes('SkipClientBuild=true'));
assert(repair.includes('text.Contains("No file exists for the asset"') && !repair.includes('text.Contains("StaticWebAsset",'));
assert(repair.includes('Path.Combine(projectDirectory, "obj", configuration)'));
assert(repair.includes('StaticWebAssetsMetadataNames.Contains') && repair.includes('FileAttributes.ReparsePoint'));
assert(repair.includes('if (depth >= 2) return;') && repair.includes('File.Delete(safe);'));
assert(!repair.includes('SearchOption.AllDirectories') && !repair.includes('Directory.Delete('));
assert(!direct.includes('RemoveStaleStaticWebAssetMetadata') && !direct.includes(' --no-incremental') && !direct.includes('publishArguments'));
// V358: the same native Publish owns all targets. An eligible direct checkout
// may request the app-owned incremental contract, never skip an unknown target.
const args=publish.slice(publish.indexOf('var requestIncrementalFrontend ='),publish.indexOf('Static Web Assets cache preparation'));
assert(args.includes('projectOwnsFrontend && directCheckout && !snapshot'));
assert(args.includes('!protection.ExtendedSourceVerification && profile.BuildMode == "Full IIS Deploy"'));
assert(args.includes('(requestIncrementalFrontend ? " -p:GwdIncrementalBuild=true" : "")'));
assert(args.includes('restoreProperties + (profile.RequiresNode && !projectOwnsFrontend ? " -p:SkipClientBuild=true" : "")'));
assert(args.includes('-clp:PerformanceSummary;DisableConsoleColor'));
assert(!args.includes(' --no-build') && !args.includes(' --no-incremental'));
assert(publish.includes('var retryArguments = BuildPublishArguments(output)'));
console.log('Stage 9 / V358 source guards only; no build or runtime acceptance.');
