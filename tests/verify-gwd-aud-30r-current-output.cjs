'use strict';
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'..','src','DeploymentManager','Services');
const read=p=>fs.readFileSync(path.join(root,p),'utf8');
const engine=read('DeploymentService.StandardDotNet.cs'), copy=read('DeploymentService.StandardTransfer.cs');
const direct=copy.slice(copy.indexOf('public async Task<StandardTransferResult> DirectIisPublishAsync'),copy.indexOf('public async Task<StandardTransferResult> PreparedIisCopyAsync'));
assert(direct.includes('finally') && direct.includes('DeleteStandardPublishDirectory(temporary)'));
assert(direct.indexOf('await RunStandardDotNetAsync') < direct.indexOf('await CopyStandardIisFilesAsync') &&
    direct.indexOf('await CopyStandardIisFilesAsync') < direct.indexOf('DeleteStandardPublishDirectory(temporary)'));
assert(direct.includes('OUTPUT_CLEANUP_BLOCKED') && direct.includes('CleanupStatus = "BLOCKED"'));
assert(!/StandardPublishReceipt|OpenLatest\(|latest\.json|DiscardCurrent\(|StandardPublishGeneration/.test(engine+copy));
assert(engine.includes('DeleteStandardPublishDirectory(output)') && engine.includes('Choose a new Publish Folder'));
console.log('AUD-30R superseded by zero-retention contract; source guard only.');
