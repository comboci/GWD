'use strict';
// V420 deliberately supersedes V419's all-orphan attribution requirement.
const release = JSON.parse(require('./source-contract-r03.cjs').read('deployment-manager.version.json')).version;
if (Number(release.split('.')[0]) >= 420) {
    console.log('V419 portal recovery-group policy superseded by V420 direct scope.');
    require('./verify-v420-portal-direct-scope.cjs');
} else {
    const assert = require('node:assert/strict');
    const { app, read, ordered, section } = require('./source-contract-r03.cjs');
    const generic = app('Services/IisUtilityManagementEngine.cs');
    const recovery = app('Services/IisUtilityManagementEngine.PortalRecovery.cs');
    const native = app('Services/IisUtilityManagementEngine.WebsitePortal.cs');
    const service = app('Services/WebsitePortalService.cs');
    const policy = app('Services/PortalRecoveryIsolation.cs');
    const form = app('UI/Utilities/WebsitePortalForm.cs');
    const creation = section(native, 'internal async Task<PortalCreation> CreateWebsitePortalAsync(', 'private async Task RequireFreshPortalPortEvidenceAsync(');
    const start = section(service, 'internal async Task<StartResult> StartAsync(', 'internal async Task StopAsync(');
    const checks = [
     ['global IIS barrier remains', generic.includes('change.Action != "backup" && PendingRecoveryDetails() is string recovery')],
     ['isolated portal uses dedicated lease rather than general exception', !native.includes('AcquireTargetLocks(') &&
         recovery.includes('PortalLockKeys(snapshot)') && recovery.includes('FileShare.None') &&
         recovery.includes('".gwd-content.lock"') && recovery.includes('current.Proof != _review.Proof')],
     ['missing journal needs complete exact target proof', recovery.includes('MatchMissingJournal(keys, candidates)') &&
         recovery.includes('journal missing: ') && policy.includes('a.Length == 3 && b.Length == 3')],
     ['relocation never bypasses recovery', recovery.includes('relocation && markers.Length != 0') &&
         policy.includes('if (relocation)') && recovery.includes('owner is not null && (relocation ||')],
     ['physical and hashed scope checks', recovery.includes('RequireNoPortalPathMarkers(privateRoot)') &&
         policy.includes('keys.Intersect(forbidden') && policy.includes('separate(root, portalRoot)') &&
         policy.includes('separate(root, privateRoot)') && native.includes('RequireSeparateLocalVolumePaths(stateRoot, path)')],
     ['native preflight and backup before content', ordered(creation, 'operation.Require(this, approved', 'CheckWebsitePortalNamespaceAsync',
         'RequireFreshPortalPortEvidenceAsync(move, ct)', 'GWD_PORTAL_PREFLIGHT_VERIFIED', 'backup = await CreateBackupAsync',
         'prepareContent(siteId, backup)', 'RequireFreshPortalPortEvidenceAsync(move, ct)', 'PreflightOnly = false')],
     ['native preflight before config mutation', ordered(native, "if ($r.PreflightOnly) { 'GWD_PORTAL_PREFLIGHT_VERIFIED'; return }",
         '$old.BindingInformation =', '$m.ApplicationPools.Add', '$s.Id = [long]$r.SiteId', '$m.CommitChanges()')],
     ['durable prepared owner before public content', ordered(start, 'PendingSiteId = id', 'SaveOwner(appRoot, preparedOwner)',
         'SecureNewDirectory(ContentRoot', 'InstallAssets(logo)', 'WriteCatalog(preparedOwner')],
     ['safe recovery of incomplete portal', service.includes('RequirePreparedContent(Owner owner)') &&
         service.includes('Legacy portal receipt has no matching public catalog') && service.includes('PendingTopology is null') &&
         service.includes('TopologyFingerprint(config) != owner.PendingTopology') && service.includes('RequirePortalAcl')],
     ['no automatic removal of recovery evidence', !recovery.includes('File.Delete(') && !recovery.includes('File.Move(') &&
         recovery.includes('Temporary journal exists; preserve for manual inspection')],
     ['read-only recovery evidence UI', form.includes('Recovery evidence') && form.includes('_portal.InspectRecoveryEvidence') &&
         form.includes('_start.Enabled = MayMutate && _canStart')],
     ['catalog heartbeat guarded without new native inventory', ordered(service, 'if (!CatalogNeedsWrite(previous, BuildCatalog', 'engine.AcquirePortalOperation',
         'engine.RequireCatalogNamespace', 'operation.Require(engine', 'WriteCatalog(owner, observation.Sites, checkedAt')],
     ['version consistent', read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
    ];
    for (const [name, ok] of checks) { assert(ok, name); console.log('PASS: ' + name); }
    console.log(checks.length + ' portal recovery source contracts; native acceptance separate.');

}
