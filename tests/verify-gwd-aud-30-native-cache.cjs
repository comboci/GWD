'use strict';
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'..','src','DeploymentManager','Services');
const read=p=>fs.readFileSync(path.join(root,p),'utf8');
const engine=read('DeploymentService.StandardDotNet.cs'), copy=read('DeploymentService.StandardTransfer.cs');
assert(engine.split('_runner.RunAsync(').length===2);
for(const forbidden of ['RemoveStaleStaticWebAssetMetadata(', '--no-incremental', '--no-build','StandardPublishStore','WorkspaceSynchronizer.Hash('])
    assert(!engine.includes(forbidden) && !copy.includes(forbidden), forbidden);
assert(!fs.existsSync(path.join(root,'StandardPublishStore.cs')));
assert(copy.includes('Path.Combine(_appData.Root, "StandardPublishTemp")') && copy.includes('OpenStandardPublishTemp(temporary)'));
assert(copy.includes('DeploymentPathSafety.RequirePlainTree(path)') && copy.includes('Directory.Delete(path, recursive: true)'));
assert(copy.includes('Unowned temporary publish folder; deletion blocked.'));
assert(engine.includes('DeploymentPathSafety.RequireSeparateLocalVolumePaths(root, output)'));
console.log('AUD-30 superseding source guard only; native cache preservation, not runtime evidence.');
