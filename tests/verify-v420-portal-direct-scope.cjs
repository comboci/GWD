'use strict';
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
 ['portal does not enumerate historical recovery or read any project journals', ![recovery, native, service].some(s =>
     ['ReviewPortalRecovery(', 'ReadPortalMarkers(', 'MatchMissingJournal(', 'PortalRecoveryTargets(', 'PendingRecoveryDetails(', '"IisAttempts"', 'ReadProjectProfileFile(', '"*.unresolved"'].some(x => s.includes(x)))],
 ['direct keys separate from live configuration locks', policy.includes('DirectKeys(') &&
     recovery.includes('RequireNoDirectMarkers(PortalLockRoot(), scope.Keys, DirectMarkerExists)') &&
     recovery.includes('scope.Keys.Concat(catalogOnly ? Array.Empty<string>() : LiveConfigurationKeys(snapshot))') &&
     !recovery.includes('RequireNoDirectMarkers(PortalLockRoot(), keys')],
 ['path/ancestor protection, active volume lock but no historical volume barrier', policy.includes('PathAncestors(') &&
     recovery.includes('DirectMarkerExists(path + ".gwd.unresolved")') &&
     recovery.includes('foreach (var root in scope.WritableRoots)') &&
     recovery.includes('".gwd-content.lock"') &&
     !recovery.includes('Path.Combine(volume, ".gwd-content.unresolved")')],
 ['relocation adds exactly its affected namespaces', recovery.includes('move.Original.SiteId') &&
     recovery.includes('sites.Add(target.Name)') && recovery.includes('pools.Add(item.Pool)') &&
     recovery.includes('roots.Add(path)') && native.includes('operation.RequireMutation(this, approved, move)')],
 ['live coordination and no marker cleanup', recovery.includes('FileShare.None') &&
     recovery.includes('!LiveConfigurationKeys(snapshot).All(_heldKeys.Contains)') &&
     recovery.includes('engine.RequireDirectPortalSafety(current)') &&
     !recovery.includes('File.Delete(') && !recovery.includes('File.Move(') && !native.includes('AcquireTargetLocks(')],
 ['native preflight and backup before content', ordered(creation, 'operation.RequireMutation(this, approved, move)', 'CheckWebsitePortalNamespaceAsync',
     'RequireFreshPortalPortEvidenceAsync(move, ct)', 'GWD_PORTAL_PREFLIGHT_VERIFIED', 'backup = await CreateBackupAsync',
     'prepareContent(siteId, backup)', 'RequireFreshPortalPortEvidenceAsync(move, ct)', 'PreflightOnly = false')],
 ['native preflight before config mutation', ordered(native, "if ($r.PreflightOnly) { 'GWD_PORTAL_PREFLIGHT_VERIFIED'; return }",
     '$old.BindingInformation =', '$m.ApplicationPools.Add', '$s.Id = [long]$r.SiteId', '$m.CommitChanges()')],
 ['durable prepared owner before public content', ordered(start, 'PendingSiteId = id', 'SaveOwner(appRoot, preparedOwner)',
     'SecureNewDirectory(ContentRoot', 'InstallAssets(logo)', 'WriteCatalog(preparedOwner')],
 ['resume still requires proven ownership', service.includes('RequirePreparedContent(Owner owner)') &&
     service.includes('Legacy portal receipt has no matching public catalog') && service.includes('PendingTopology is null') &&
     service.includes('TopologyFingerprint(config) != owner.PendingTopology') && service.includes('RequirePortalAcl')],
 ['UI has no recovery investigation prerequisite', !form.includes('Recovery evidence') &&
     !service.includes('InspectRecoveryEvidence(') && form.includes('_start.Enabled = MayMutate && _canStart') &&
     form.includes('Confirm Website Portal Start')],
 ['catalog heartbeat takes only direct locks and cannot mutate IIS', ordered(service,
     'if (!CatalogNeedsWrite(previous, BuildCatalog', 'engine.AcquirePortalOperation', 'catalogOnly: true',
     'engine.RequireCatalogNamespace', 'operation.Require(engine', 'WriteCatalog(owner, observation.Sites, checkedAt') &&
     recovery.includes('Catalog lease cannot change IIS configuration')],
 ['version consistent', read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for (const [name, ok] of checks) { assert(ok, name); console.log('PASS: ' + name); }
console.log(checks.length + ' direct portal scope source contracts; native acceptance separate.');
