'use strict';
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.join(__dirname,'..','src','DeploymentManager');
const read = p => fs.readFileSync(path.join(root,p),'utf8');
const policy=read('Services/BuildCleanupPolicy.cs'), settings=read('Services/AppDataService.cs'),
    form=read('SettingsForm.cs'), engine=read('Services/DeploymentService.cs'), protection=read('Services/DeploymentService.Protection.cs'),
    wizard=read('WizardForm.cs'), journal=read('Services/IisDeploymentAttempt.cs'),
    cli=read('../DeploymentManager.Cli/Program.cs');
for(const option of ['AutomaticallyCleanOldTestArtifacts','BackgroundCleanupAfterSuccess','CreateBackupBeforeDeployment','AutomaticallyCleanExpiredApplicationBackups','CleanupPreviousDeployments'])
    assert(policy.includes('bool '+option+' = false'), 'new optional policy OFF: '+option);
for(const option of ['AutomaticRecoveryBackup','AutomaticRollback','KeepPreviousDeployment','SourceSnapshot','StableWorkspaceSync','FullSha256Verification','ExtendedSourceVerification','ExtendedReleaseVerification','AdvancedHealthCheck','RemoteVersionCheck'])
    assert(settings.includes('bool '+option+' { get; set; } = false;'), 'new protection OFF: '+option);
assert(form.includes('Turn off all optional protection and cleanup') && form.includes('option.Checked = false') &&
    !form.includes('if (_automaticRollback.Checked) _keepPreviousDeployment.Checked = true'));
assert(settings.includes('EffectiveAutomaticRollback => AutomaticRollback && KeepPreviousDeployment') &&
    protection.includes('Protection.EffectiveAutomaticRollback') && cli.includes('settings.EffectiveAutomaticRollback'));
assert(engine.includes('if (optionalBackupRequested)') &&
    engine.includes('if (_automaticRecoveryBackupForAttempt) await CaptureDeploymentRecoveryPointAsync(profile,ct)') &&
    engine.includes('[BACKUP] OFF') && engine.includes('if (minimalPlan is not null && (KeepPreviousDeploymentEnabled || AutomaticRollbackEnabled))'));
assert(wizard.split('var rejected = iisAttempt is not null &&').length===3 &&
    !wizard.includes('readOnlyIisPreflight') &&
    wizard.includes('if (!rejected && iisAttempt is not null) await Task.Run(() => _deployment.CollectIisFailureDiagnosticsAsync'));
assert(journal.includes('RequiresFullRedeploy || _inheritedMarkers.Count != 0') &&
    engine.includes('if (_filesChanged || _iisAttempt?.TryCloseRejectedPreflight() != true)'));
assert(engine.includes('if (!AutomaticRollbackEnabled)') && engine.includes('AUTOMATIC_ROLLBACK_OFF / FILES_AND_RECOVERY_EVIDENCE_RETAINED / RETRY_REQUIRED') &&
    engine.includes('Previous payload and backup retained; explicit reviewed cleanup only.'));
assert(cli.includes('if (deployment.TryFinalizeRejectedIisPreflight())'));
console.log('Opt-in protection source guards only; no build or runtime acceptance.');
