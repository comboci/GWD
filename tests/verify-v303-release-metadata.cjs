'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const d=app('Services/DeploymentService.cs'), f=app('Services/DeploymentService.FastIncremental.cs');
const resolver=section(d,'private static string TryReadSourceVersionFromInventory(','private static string? ResolveFrontendOutputFolder(');
const proof=section(f,'private async Task<FastProof?> TryCaptureFastProofAsync(','private string FastReceiptPath(');
const smoke=read('src/DeploymentManager.SmokeTests/WorkspaceSyncTests.cs');
const checks=[
 ['explicit manifest before legacy selection',ordered(resolver,'deployment.manifest.json','if (hasManifest)','ReadLiteralVersion(metadata, "version")','return version;','var candidates = (inventory ?? EnumerateFingerprintInputs(root))')],
 ['schema and API binding',resolver.includes('schemaNumber != 1')&&resolver.includes('!PathsEqual(Path.Combine(root, relative), profile.ApiProjectPath)')],
 ['verified inventory includes explicit metadata',resolver.includes('inventory.Contains(manifest, StringComparer.OrdinalIgnoreCase) != hasManifest')&&resolver.includes('inventory.Contains(props, StringComparer.OrdinalIgnoreCase) != hasProps')],
 ['literal props checked without XML external resources',resolver.includes('DtdProcessing = System.Xml.DtdProcessing.Prohibit')&&resolver.includes('XmlResolver = null')&&resolver.includes('value == "$(ProductVersion)"')&&resolver.includes('Deployment manifest and build properties disagree.')],
 ['unknown and unsafe fail closed',resolver.includes('FileAttributes.Directory | FileAttributes.ReparsePoint')&&resolver.includes('stream.Length > maximumBytes')&&resolver.includes('!ReleaseVersionContract.Matches(value, value)')&&resolver.includes('Conflicting legacy source release metadata.')],
 ['legacy deterministic tiers',resolver.includes('rootCandidates.Length > 0 ? rootCandidates : apiCandidates.Length > 0 ? apiCandidates : candidates')],
 ['fast proof uses verified paths and still checks version',ordered(proof,'verifiedInputs.Select','TryReadSourceVersionFromInventory(workspace','verified artifact reuse prohibited','FastToolchainHashAsync')&&f.includes('previous.Version == next.Version')],
 ['single source release used in full staging',ordered(d,'var sourceRelease = TryReadSourceVersion(profile);','ReleaseVersionContract.Matches(sourceRelease, uiVersion)','sourceVersion = sourceRelease,','sourceVersion = sourceRelease,')],
 ['strict live evidence unchanged',d.includes('Strict mode requires gwd-ui-version.json')&&d.includes('Strict mode requires a valid expected API version')&&d.includes('ReleaseVersionContract.Matches(expected, observed)')],
 ['regression coverage authored',smoke.includes('Invalid authoritative manifest never falls back')&&smoke.includes('Conflicting build properties prohibit release reuse')&&smoke.includes('New manifest outside verified inventory')],
 ['release consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows benchmark NOT_RUN.');
