'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const sync=app('Services/WorkspaceSynchronizer.cs'), d=app('Services/DeploymentService.cs');
const scan=section(sync,'private static Dictionary<string, string> Scan(','private static bool IsSameOrNested(');
const check=sync.slice(sync.indexOf('public static int Verify('));
const aggregate=section(d,'private static string HashFiles(','private static string HashDirectory(');
const checks=[
 ['initial full byte inventory or validated read-only prefetch; three full timed scans retained',sync.includes('TryUseSourceInventory(source, inventory, log, ct, reportProgress)')&&ordered(sync,'Scan(source, ct, log, "Incoming source scan"','Scan(workspace, ct, log, "Existing workspace scan"','var verified = Verify(','Scan(source, ct, log, "Verify incoming source"','Scan(workspace, ct, log, "Verify synchronized workspace"')],
 ['scratch reused, never cached digest',ordered(scan,'IncrementalHash.CreateHash','Shared.Rent','void Visit','Hash(entry, ct, buffer, hash, out var bytesRead)','try { Visit(root); }','Shared.Return(buffer, clearArray: true)')&&sync.includes('hash.GetHashAndReset()')&&sync.includes('hash.AppendData(buffer.AsSpan(0, read))')],
 ['real byte counters and phase timing',scan.includes('hashedBytes += bytesRead')&&scan.includes('hashBytes={hashedBytes}; elapsedMs={elapsed.ElapsedMilliseconds}')&&sync.includes('bytesRead += read;')&&sync.includes('elapsedMs={syncElapsed.ElapsedMilliseconds}')&&sync.includes('elapsedMs={comparisonElapsed.ElapsedMilliseconds}')],
 ['success logging bounded; errors detailed',sync.includes('if (unchanged == 1) log(')&&check.includes('if (verified == 1) log(')&&check.includes('Mismatch: {relative}; source SHA256=')&&check.includes('workspace SHA256=')],
 ['progress throttled with final counts',sync.includes('processed == total || syncProgress.ElapsedMilliseconds >= 250')&&check.includes('verified + mismatch == paths.Length || comparisonProgress.ElapsedMilliseconds >= 250')],
 ['source mutations and mismatch fail closed',check.includes('original == sourceHash')&&check.includes('sourceHash != workspaceHash || !stable')&&check.includes('Build/Publish blocked.')&&ordered(sync,'var verified = Verify(','ct.ThrowIfCancellationRequested();','File.Move(manifestPath')],
 ['aggregate hash same format with reused buffer',ordered(aggregate,'var buffer = new byte[64 * 1024]','foreach (var file in files.Where(File.Exists).OrderBy','sha.TransformBlock(name','sha.TransformBlock(buffer','sha.TransformFinalBlock')&&aggregate.split('new byte[64 * 1024]').length===2],
 ['runtime coverage added',read('src/DeploymentManager.SmokeTests/WorkspaceSyncTests.cs').includes('Throttling preserves exact terminal progress')&&read('src/DeploymentManager.SmokeTests/WorkspaceSyncTests.cs').includes('Aggregate fingerprint bytes and ordering remain identical')],
 ['release consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows benchmark NOT_RUN.');
