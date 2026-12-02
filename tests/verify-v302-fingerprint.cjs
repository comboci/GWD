'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const d=app('Services/DeploymentService.cs');
const groups=section(d,'private static string[] HashFingerprintGroups(','private static string HashPublishedApiPayload(');
const smart=section(d,'private SmartDeployState ComputeSmartState(','private string GetPersistentSmartStatePath(');
const tests=read('src/DeploymentManager.SmokeTests/WorkspaceSyncTests.cs');
const checks=[
 ['single inventory for grouping and version',ordered(smart,'var inventory = EnumerateFingerprintInputs(root).ToArray()','FindFrontendRoots(profile, inventory)','var backendInputs = inventory','HashFingerprintGroups(root','TryReadSourceVersionFromInventory(profile, inventory)')],
 ['strict subroot filtering and exclusions',d.includes('rel.StartsWith("../", StringComparison.Ordinal)')&&d.includes('IsGeneratedPath(rel) || WorkspaceSynchronizer.IsExcluded(rel)')],
 ['all five existing groups retained',ordered(smart,'frontendFiles.ToArray(), dependencyFiles.ToArray(), backendInputs','backendInputs.Where(MigrationInput).ToArray(), backendInputs.Where(BackendDependencyInput).ToArray()','digests[0]','digests[1]','digests[2]','digests[3]','digests[4]')&&smart.includes('frontendRoots.Count == 0 ? "NONE"')],
 ['equivalent streaming path-name and content order',ordered(groups,'Path.GetRelativePath(root, file)','Encoding.UTF8.GetBytes(relative + "\\n")','AppendData(name)','stream.Read(buffer','AppendData(buffer.AsSpan(0, read))')&&groups.includes('membership.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)')],
 ['nested duplicates and casing ties retain independent stable ordering',groups.includes('indexes.Contains(group)')&&groups.includes('Distinct(StringComparer.OrdinalIgnoreCase).Count() != membership.Count')&&groups.includes('groups[i].OrderBy(x => x, StringComparer.OrdinalIgnoreCase)')],
 ['missing and linked inputs fail closed',ordered(groups,'File.GetAttributes(file)','FileAttributes.Directory | FileAttributes.ReparsePoint','throw new IOException','File.OpenRead(file)')&&ordered(smart,'HashFingerprintGroups(root','SetEquals(EnumerateFingerprintInputs(root))','throw new IOException("FINGERPRINT_INCOMPLETE: source inventory changed','return new SmartDeployState')],
 ['real read counters and inventory timing',groups.includes('reads++')&&groups.includes('bytes += read')&&groups.includes('fileReads={reads}; hashBytes={bytes}')&&smart.includes('Inventory recheck: files=')],
 ['schema and existing payload path unchanged',d.includes('CurrentFingerprintSchemaVersion = 3;')&&d.includes('return HashFiles(files, publishFolder);')],
 ['regression coverage authored',tests.includes('Grouped digest equals independent V3 SHA256')&&tests.includes('Production grouping preserves V3 coverage')&&tests.includes('Disappeared fingerprint input fails closed')&&tests.includes('unchanged length and timestamp')],
 ['version consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows benchmark NOT_RUN.');
