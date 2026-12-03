'use strict';
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.join(__dirname, '..', 'src', 'DeploymentManager');
const read = p => fs.readFileSync(path.join(root,p),'utf8');
const engine = read('Services/DeploymentService.cs');
const persistent = read('Services/DeploymentService.PersistentData.cs');
const minimal = read('Services/DeploymentService.Minimal.cs');
const wizard = read('WizardForm.IisUtility.cs');
assert(wizard.includes('_loadedProjectProfile && _profile.IisSiteSelection == "By name"'));
assert(persistent.includes('profile.IisSiteSelection is ("Existing" or "By name") && _authorizedInitialTarget is null'));
assert(minimal.includes('!PreserveExistingIisConfiguration(profile)'));
assert(minimal.includes('await RequireExclusivePhysicalTargetAsync(profile, ct)') &&
    minimal.includes('!approveExistingOverlay(collisions.AsReadOnly())'));
assert(persistent.includes('Guid.TryParseExact(value, "N", out var attempt) && attempt != Guid.Empty') &&
    persistent.includes('DateTimeOffset.TryParse(value') && persistent.includes('SourceMetadata.ReadText(marker, 128)'));
assert(minimal.includes('var markerBytes = Encoding.UTF8.GetBytes(plan.AttemptId)'));
assert(minimal.includes('!_iisAttempt.InheritsRecoveryOwner(pending.RecoveryOwner)') &&
    minimal.includes('!string.Equals(marker, pending.AttemptId, StringComparison.Ordinal)') &&
    minimal.includes('previous.FilesChanged'));
assert(engine.includes('!minimalRecovery && incompleteMarker is not null && Guid.TryParseExact(incompleteMarker') &&
    engine.includes('!string.Equals(ReadIncompletePayloadMarker(publishFolder), transfer.AttemptId, StringComparison.Ordinal)'));
assert(engine.indexOf('CheckExistingReleaseReceiptBeforePublish(incomingProfile, ct)') <
    engine.indexOf('Starting the project-defined frontend build script'));
assert(minimal.includes('known.TryGetValue(relative, out var previousHash)') &&
    minimal.includes('Protection.ExtendedSourceVerification || FullSha256Enabled || ExtendedReleaseEnabled') &&
    minimal.includes('no overwrite was authorized.'));
console.log('Final integration source guards only; no Windows/IIS runtime acceptance.');
