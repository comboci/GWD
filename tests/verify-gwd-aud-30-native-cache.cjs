'use strict';
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.join(__dirname, '..', 'src', 'DeploymentManager');
const read = p => fs.readFileSync(path.join(root,p),'utf8');
const engine=read('Services/DeploymentService.StandardDotNet.cs'), store=read('Services/StandardPublishStore.cs'),
    cli=read('../DeploymentManager.Cli/Program.cs');
assert(engine.split('_runner.RunAsync(').length===2);
for(const forbidden of ['RemoveStaleStaticWebAssetMetadata(', '--no-incremental', '--no-build'])
    assert(!engine.includes(forbidden) && !store.includes(forbidden), forbidden);
assert(!engine.includes('Directory.Delete(') && !engine.includes('File.Delete('));
assert(store.includes('Directory.Delete(payload, recursive: true)') &&
    store.includes('DeploymentPathSafety.RequirePlainTree(payload)') &&
    store.includes('RetirePreviousOutputs(store, ct)'));
assert(store.includes('"StandardPublishOutputs", "Scoped", "v1"') &&
    store.includes('ScopeId(scope)') && store.includes('Guid.NewGuid().ToString("N")'));
assert(store.includes('FileShare.None') && store.includes('DeploymentPathSafety.RequireSeparate(source, store)') &&
    store.includes('DeploymentPathSafety.RequireSeparateLocalVolumePaths(source, store)') &&
    store.includes('RejectConfiguredOverlap(store, profile)'));
const safety=read('Services/DeploymentPathSafety.cs');
assert(safety.includes('RequireSeparateLocalVolumePaths') && safety.includes('a.Device.Equals(b.Device') &&
    safety.includes('Within(a.Relative, b.Relative)'));
const complete=store.slice(store.indexOf('internal StandardPublishArtifactReference Complete('),store.indexOf('internal void DiscardFailed()'));
const receipt=complete.indexOf('RecoveryPointContract.WriteComplete(receiptPath, receipt)');
const sealed=complete.indexOf('File.Move(pending,');
const latest=complete.indexOf('File.Move(latestCandidate,');
assert(receipt>=0 && sealed>receipt && latest>sealed);
assert(engine.indexOf('if (result.ExitCode != 0)') < engine.indexOf('generation!.Complete(settings.FullSha256Verification, ct)'));
assert(store.includes('FileAttributes.ReparsePoint') && store.includes('observed.SequenceEqual(receipt.Entries)'));
assert(store.includes('fullSha256 ? WorkspaceSynchronizer.Hash(safe, ct) : null') &&
    store.includes('requireByteProof && !strong'));
assert(store.includes('OpenLatest(') && store.includes('RecoveryReceiptLease<StandardPublishReceipt>.Open('));
assert(cli.includes('["artifact"] = result.Artifact'));
console.log('AUD-30 source guard only; build/runtime/benchmark NOT_RUN.');
