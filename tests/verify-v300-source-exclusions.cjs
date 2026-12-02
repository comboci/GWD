'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const sync=app('Services/WorkspaceSynchronizer.cs'),env=app('Services/EnvironmentService.cs'),d=app('Services/DeploymentService.cs'),p=app('SourcePreviewInspector.cs');
const discovery=app('Services/GenericSourceDiscovery.cs');
const scan=section(sync,'private static Dictionary<string, string> Scan(','private static bool IsSameOrNested(');
const fingerprint=section(d,'private static IEnumerable<string> EnumerateFingerprintInputs(','private static string HashDeploymentInputs(');
const canonical=section(d,'public static string ResolveCanonicalSourceRoot(','private static string HashSingleFile(');
const checks=[
 ['reserved output names only added to existing exclusions',sync.includes('".closeout", ".recovery", "TestResults"')&&!sync.includes('"tests",')],
 ['pruned workspace hashing',ordered(scan,'IsExcludedDirectoryName(Path.GetFileName(entry))','Visit(entry)','Hash(entry, ct, buffer, hash, out var bytesRead)')],
 ['same pruning for fingerprints',fingerprint.includes('WorkspaceSynchronizer.IsExcluded(relative + "/.fingerprint-input")')],
 ['project and Node discovery use pruned manifest enumeration',env.includes('GenericSourceDiscovery.Inspect(sourceFolder)')&&env.includes('GenericSourceDiscovery.FindFrontend(')&&discovery.includes('WorkspaceSynchronizer.IsExcludedDirectoryName(name)')&&discovery.includes('WorkspaceSynchronizer.EnumerateSourceManifests(directory,"package.json")')&&discovery.includes('!WorkspaceSynchronizer.IsExcluded(Path.GetRelativePath(root,p))')],
 ['preview and watcher respect policy',p.includes('WorkspaceSynchronizer.IsExcluded(relative)')&&p.includes('GenericSourceDiscovery.Inspect(folder,preferredProject,ct)')&&discovery.includes('WorkspaceSynchronizer.IsExcludedDirectoryName(name)')&&discovery.includes('FileAttributes.ReparsePoint')],
 ['stale archive canonical selection rejected',canonical.includes('!WorkspaceSynchronizer.IsExcluded(relative)')&&canonical.includes('WorkspaceSynchronizer.EnumerateSourceManifests(selected, "*.csproj")')],
 ['retained archives not touched in static-web-assets repair',d.includes('if (WorkspaceSynchronizer.IsExcludedDirectoryName(name)) continue;')&&d.includes('foreach (var obj in FindObj(sourceRoot).ToArray())')],
 ['actual content verification still mandatory',sync.includes('hash == destinationHash')&&ordered(sync,'var verified = Verify(','File.Move(manifestPath')&&sync.includes('Build/Publish blocked.')],
 ['release metadata coherent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows benchmark NOT_RUN.');
