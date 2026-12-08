'use strict';
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'..','src','DeploymentManager');
const read=p=>fs.readFileSync(path.join(root,p),'utf8');
const owner=read('WizardForm.IndependentUtilities.cs'),nav=read('WizardForm.Navigation.cs');
const sql=read('UI/Utilities/IndependentSqlUtilityForm.cs'),engine=read('Services/SqlUtilityEngine.cs');
const parser=read('Services/SqlUtilityScriptBatches.cs'),iis=read('UI/Utilities/IndependentIisUtilityForm.cs'),log=read('UI/Utilities/IndependentLogUtilityForm.cs');
assert((owner.match(/window\.Show\(this\);/g)||[]).length===3 && !owner.includes('ShowDialog(') && !owner.includes('ShowPage('));
// A new SQL utility may read a one-time project snapshot. No utility may
// keep or mutate the wizard's live profile, or require a project to open.
const readDefaults = 'SqlUtilityProjectDefaults.TryCreate(_profile.SnapshotForHealth())';
assert(owner.includes(readDefaults));
assert(!/\b_profile\b/.test(owner.replace(readDefaults, '')));
assert(!owner.includes('EnsureNavigationSourceReadiness'));
assert(owner.includes('_utilityMutationRunning = true;')&&owner.includes('AcquireOperationLeaseAsync')&&nav.includes('!_utilityMutationRunning'));
assert(nav.includes('if (FullDeploySqlStage) { ShowPage(5); return; }')&&nav.includes('OpenProjectSqlSettings()'));
assert(iis.includes('ListIisSitesAsync')&&iis.includes('ListIisAppPoolsAsync')&&iis.includes('GetActiveTcpListeners')&&iis.includes('_cleanup.ExecuteAsync'));
assert(sql.includes('new SqlUtilityConnectionSpec')&&sql.includes('ObjectTarget')&&sql.includes('Expand to inspect')&&sql.includes('Confirm SQL execution'));
assert(engine.includes('OpenVerifiedAsync')&&engine.includes('InitialCatalog = database')&&!/\bDeploymentProfile\b/.test(engine.replace(/^\s*\/\/.*$/gm,'')));
assert(engine.includes('command.CommandText = batches[b]')&&engine.includes('maxRows = 250')&&engine.includes('Previously committed statements may remain'));
assert(parser.includes('SQLCMD directives')&&parser.includes('GO repetition')&&parser.includes('block++'));
assert(log.includes('LogPreviewReader.ReadBatch')&&log.includes('LogPreviewReader.CopySnapshotAsync')&&log.includes('original evidence must not be overwritten'));
console.log('UTIL-01A source guards; Windows build and IIS/SQL runtime not tested.');

// UTIL-01B1: independent management uses exact approved inventory and shared initial provisioner.
const iisManagement=read('Services/IisUtilityManagementEngine.cs'), initialIis=read('Services/DeploymentService.InitialIis.cs');
assert(iis.includes('Delete all HTTP(S)')&&iis.includes('New website + pool')&&iis.includes('Configuration backups'));
assert(iisManagement.includes('RequireCurrent(approved)')&&iisManagement.includes('AcquireTargetLocks')&&iisManagement.includes('*.unresolved')&&iisManagement.includes('CreateBackupAsync(approved, ct)'));
assert(iisManagement.includes('DeploymentService.RunInitialIisConfigurationAsync(runner, plan')&&initialIis.includes('internal static async Task<long> RunInitialIisConfigurationAsync')&&initialIis.includes('AssertApprovedConfiguration'));
assert(iisManagement.includes('RequireNoBindingConflict')&&iisManagement.includes('RequireUnusedPool')&&iisManagement.includes('Root application changed.')===false&&iisManagement.includes('Physical path verification failed.'));
assert(iisManagement.includes('IIS_UTILITY_VERIFIED')&&iisManagement.includes('Binding deletion not verified.')&&!iisManagement.includes('Directory.Delete('));

// UTIL-01B2: separate native restore and certificate workflows.
const iisRestore=read('Services/IisUtilityManagementEngine.Restore.cs'), iisTls=read('Services/IisUtilityManagementEngine.Tls.cs');
assert(iis.includes('Preview restore')&&iis.includes('Restore selected...')&&iis.includes('FINAL CONFIRMATION')&&iis.includes('Server certificates'));
assert(iisRestore.includes('PreviewRestore(approved, selection)')&&iisRestore.includes('CreateBackupAsync(approved, ct)')&&iisRestore.includes('preview.CandidateSignature')&&iisRestore.includes('IisCleanupServiceLease')&&iisRestore.includes('/stop:false'));
assert(iisRestore.includes('Restore of HTTPS, FTP')&&iisRestore.includes('Safety backup does not cover')&&iisRestore.includes('services.RestoreAsync()')&&iisRestore.includes('ReadSslRawAsync(CancellationToken.None)'));
assert(iisTls.includes('HasPrivateKey')&&iisTls.includes('MatchesHostname(host)')&&iisTls.includes('SslFlags')&&iisTls.includes('IIS_TLS_VERIFIED')&&iisTls.includes('HTTP.sys mapping or unrelated SSL mappings differ'));
assert(iisTls.includes('Only certificate replacement on an unchanged, exclusive HTTPS port')&&read('Services/IisHttpSslInventory.cs').includes('Unsupported or ambiguous HTTP.sys SSL/CCS configuration')&&iisManagement.includes('PrepareTlsRemovalAsync')&&!iisTls.includes('http delete sslcert'));

assert(iisTls.includes('!entries[0].IisOwned')&&iisTls.includes('!selected[0].IisOwned')&&iisTls.includes('AssertSslInventory $env:GWD_TLS_SSL_HASH')&&iisManagement.includes('RequireSimpleTlsRemoval'));

// UTIL-01C1: exact-session native backup and strict archive / restore-as-new.
const sqlBackup=read('Services/SqlUtilityEngine.Backup.cs'), archive=read('Services/SqlUtilityBackupArchive.cs');
assert(sql.includes('Full backup / ZIP...')&&sql.includes('Verify backup...')&&sql.includes('Restore as new database...')&&sql.includes('ConfirmRestorePreview'));
assert(sqlBackup.includes('OpenLocalAdminAsync')&&sqlBackup.includes('IS_SRVROLEMEMBER')&&sqlBackup.includes('RequireBackupCatalogAsync')&&sqlBackup.includes('stamp.Guid == Guid.Empty'));
assert(sqlBackup.includes('COPY_ONLY, CHECKSUM, NOINIT')&&sqlBackup.includes('RESTORE VERIFYONLY FROM DISK=@media WITH FILE=1, CHECKSUM')&&sqlBackup.includes('File.Move(staged, output, overwrite: false)'));
assert(archive.includes('zip.Entries.Count != 2')&&archive.includes('CopyAndHashAsync')&&archive.includes('MaxMediaBytes')&&archive.includes('ZIP database SHA-256 verification failed'));
assert(sqlBackup.includes('RequireRestoreDestinationsAsync')&&sqlBackup.includes('MOVE ')&&sqlBackup.includes('RECOVERY, STATS=5')&&!sqlBackup.includes('WITH REPLACE')&&sqlBackup.includes('Restored physical file inventory differs'));
assert(sqlBackup.includes('Database changed before backup')&&sqlBackup.includes('No automatic DROP or retry')&&sqlBackup.includes('Directory.Delete(root, recursive: false)'));

assert(sqlBackup.includes('media.BindingId != before.Guid')&&sqlBackup.includes('stamp.FamilyGuid != plan.Media.FamilyGuid')&&sqlBackup.includes('EncryptorThumbprint'));
assert(sql.includes('DataGridView automatically selects its first row')&&sqlBackup.includes('RetainForReview')&&sqlBackup.includes('prepared.CleanupWarning'));
assert(archive.includes('InspectArchiveAsync')&&archive.includes('FileAttributes.ReparsePoint | FileAttributes.Directory'));

// UTIL-01C2A: independent SQL lifecycle and destructive-operation protection.
const sqlLifecycle=read('Services/SqlUtilityEngine.Lifecycle.cs'), sqlLifecycleUi=read('UI/Utilities/IndependentSqlUtilityForm.Lifecycle.cs');
assert(sql.includes('WireLifecycleCommands()')&&sqlLifecycleUi.includes('Create database...')&&sqlLifecycleUi.includes('Attach files...')&&sqlLifecycleUi.includes('Detach...')&&sqlLifecycleUi.includes('Drop database...')&&sqlLifecycleUi.includes('Move files...'));
assert(sqlLifecycle.includes('CreateLifecycleSafetyAsync')&&sqlLifecycle.includes('BackupAsync(spec, server, approved.Selected')&&sqlLifecycle.includes('header.BindingId != approved.Stamp.Guid')&&sqlLifecycle.includes('IdentityGuard(approved)'));
assert(sqlLifecycle.includes('RequireNoUserSessionsAsync')&&sqlLifecycle.includes('SINGLE_USER WITH NO_WAIT')&&!sqlLifecycle.includes('ROLLBACK IMMEDIATE'));
assert(sqlLifecycle.includes('FOR ATTACH;')&&sqlLifecycle.includes('VerifyDetachedAsync')&&sqlLifecycle.includes('DROP DATABASE ')&&sqlLifecycle.includes('RequireAbsentPath(file.Path)'));
assert(sqlLifecycle.includes('FileMode.CreateNew')&&sqlLifecycle.includes('FixedTimeEquals')&&sqlLifecycle.includes('plan.Destinations, approved.Stamp.FamilyGuid')&&!sqlLifecycle.includes('File.Delete('));
assert(sqlLifecycleUi.includes('input.Text == requiredName')&&sqlLifecycleUi.includes('await _mutate(async token =>')&&sqlLifecycle.includes('RecoverAccessAsync'));

// UTIL-01C2B: constrained in-place restore and same-family file mapping.
const sqlExistingRestore=read('Services/SqlUtilityEngine.RestoreExisting.cs'), sqlRestoreLayout=read('Services/SqlUtilityRestoreLayout.cs');
assert(sqlLifecycleUi.includes('Restore over existing database...')&&sqlLifecycleUi.includes('Confirm destructive existing database RESTORE')&&sqlLifecycleUi.includes('PickSafetyBackup()'));
assert(sqlRestoreLayout.includes('selectedFamily != mediaFamily')&&sqlRestoreLayout.includes('f.Id == m.Id && f.Logical == m.Logical')&&sqlRestoreLayout.includes('Distinct(StringComparer.OrdinalIgnoreCase)'));
assert(sqlExistingRestore.includes('CreateLifecycleSafetyAsync')&&sqlExistingRestore.includes('RequireExistingRestorePathsAsync')&&sqlExistingRestore.includes('RECOVERY, REPLACE, STATS=5')&&sqlExistingRestore.includes('IdentityGuard(target)'));
assert(sqlExistingRestore.includes('VerifyRegisteredAsync')&&sqlExistingRestore.includes('RetainForReview')&&sqlExistingRestore.includes('Native RESTORE was attempted; manual catalog/media review required.'));
assert(sqlLifecycle.includes('d.user_access_desc=')&&sqlLifecycle.includes('RequireUnregisteredPathsAsync(connection, files.Select(x => x.Path), ct, stamp.Id)')&&sqlLifecycle.includes('markAttempt()'));

// UTIL-01D1: local exact service and installer administration, no project borrowing.
const sqlInstances=read('Services/SqlUtilityInstanceService.cs'), sqlInstancesUi=read('UI/Utilities/IndependentSqlUtilityForm.Instances.cs');
assert(sql.includes('BuildInstanceAdministrationTab()')&&sqlInstancesUi.includes('Instances & services')&&sqlInstancesUi.includes('Scan services')&&sqlInstancesUi.includes('Reset sa password...'));
assert(sqlInstances.includes('QueryServiceStatusEx')&&sqlInstances.includes('RequireCurrent(approved, ct)')&&sqlInstances.includes('error == 1051')&&sqlInstances.includes('No automatic retry or forced dependent-service stop'));
assert(sqlInstances.includes('Get-AuthenticodeSignature -LiteralPath')&&sqlInstances.includes('MICROSOFT_SIGNATURE_VERIFIED')&&sqlInstances.includes('RequireNewInstance(name)')&&sqlInstances.includes('/TCPENABLED=0 /NPENABLED=0'));
assert(sqlInstancesUi.includes('ValidateTimedSaResetAsync')&&sqlInstancesUi.includes('ResetVerifiedLocalSaPasswordAsync')&&sqlInstancesUi.includes('VerifyFreshLocalSaPasswordAsync')&&!sqlInstancesUi.includes('EmergencyRecoverSqlAccessAsync'));
assert(sqlInstancesUi.includes('await _mutate(')&&sqlInstancesUi.includes('UseSystemPasswordChar = true')&&sqlInstancesUi.includes('InvalidateConnection()'));

// UTIL-01D2: direct least-privilege SQL security management.
const sqlSecurity=read('Services/SqlUtilityEngine.Security.cs'), sqlSecurityPolicy=read('Services/SqlUtilitySecurityPolicy.cs'), sqlSecurityUi=read('UI/Utilities/IndependentSqlUtilityForm.Security.cs');
assert(sql.includes('BuildSecurityAdministrationTab()')&&sqlSecurityUi.includes('Security / Users')&&sqlSecurityUi.includes('New login + user...')&&sqlSecurityUi.includes('Grant role...')&&sqlSecurityUi.includes('Revoke role...'));
assert(sqlSecurity.includes('OpenLocalAdminAsync')&&sqlSecurity.includes('RequireSecurityDatabaseAsync')&&sqlSecurity.includes('CatalogAsync(connection, database.Name, ct, transaction)')&&sqlSecurity.includes('RequireLoginAsync'));
assert(sqlSecurity.includes('BeginTransactionAsync')&&sqlSecurity.includes('CREATE LOGIN ')&&sqlSecurity.includes('CREATE USER ')&&sqlSecurity.includes('GRANT CONNECT TO ')&&sqlSecurity.includes('CHECK_POLICY=ON, CHECK_EXPIRATION=OFF'));
assert(sqlSecurityPolicy.includes('role is "db_datareader" or "db_datawriter"')&&!sqlSecurity.includes('ALTER SERVER ROLE ')&&!sqlSecurity.includes('ADD MEMBER [db_owner]'));
assert(sqlSecurity.includes('RequireFreshLoginIdentityAsync')&&sqlSecurity.includes('HAS_DBACCESS(@db)')&&sqlSecurity.includes('DisableNewLoginAsync')&&sqlSecurity.includes('LoginIdentityGuard(expected)')&&!sqlSecurity.includes('DROP LOGIN '));
assert(sqlSecurity.includes('containsPassword: true')&&sqlSecurity.includes('SecretRedactor.Register(password)')&&sqlSecurityUi.includes('AskAdminPassword')&&sqlSecurityUi.includes('await _mutate(')&&sql.includes('InvalidateSecurityInventory()'));

// Guard the administrative routes behind the regrouped menu items without invoking SQL or SCM.
const adminBindings = [
    [sqlInstancesUi, '_startService', '() => ChangeSqlServiceAsync("start")'],
    [sqlInstancesUi, '_stopService', '() => ChangeSqlServiceAsync("stop")'],
    [sqlInstancesUi, '_restartService', '() => ChangeSqlServiceAsync("restart")'],
    [sqlInstancesUi, '_mixedMode', 'EnableMixedModeFromUtilityAsync'],
    [sqlInstancesUi, '_resetSa', 'ResetSaFromUtilityAsync'],
    [sqlInstancesUi, '_downloadExpress', 'DownloadExpressFromUtilityAsync'],
    [sqlInstancesUi, '_installExpress', 'InstallExpressFromUtilityAsync'],
    [sqlSecurityUi, '_newLogin', '() => CreateSecurityLoginAsync(false)'],
    [sqlSecurityUi, '_newScopedLogin', '() => CreateSecurityLoginAsync(true)'],
    [sqlSecurityUi, '_mapUser', 'MapSecurityUserAsync'],
    [sqlSecurityUi, '_resetLogin', 'ResetSecurityLoginAsync'],
    [sqlSecurityUi, '_grantRole', '() => ChangeSecurityRoleAsync(true)'],
    [sqlSecurityUi, '_revokeRole', '() => ChangeSecurityRoleAsync(false)'],
];
for (const [source, item, operation] of adminBindings) {
    assert(source.includes(item + '.Click += async (_, _) => await LifecycleClickAsync(' + operation + ')'), item);
}

assert(sqlInstances.includes('RequestMixedModeAsync')&&sqlInstances.includes('ReadRegisteredLoginMode')&&sqlInstances.includes('xp_instance_regwrite')&&sqlInstancesUi.includes('Enable Mixed Mode...')&&sqlInstances.includes('NOT active yet'));
assert(sqlSecurity.includes('commitAttempted && created is not null')&&sqlSecurity.includes('await connection.DisposeAsync()')&&sqlSecurity.includes('Ambiguous role name'));

// UTIL-01E: integration evidence, log preview and shutdown coordination.
const wizardMain=read('WizardForm.cs'), utilityUi=read('UI/Utilities/UtilityWindowUi.cs'), logPreview=read('Services/LogUtilityPreview.cs'), logReader=read('Services/LogPreviewReader.cs');
for (const area of ['IIS', 'SQL']) {
    assert(owner.includes('window.SessionLogRequested += (_, _) => OpenIndependentLogUtility("' + area + '")'));
}
assert(owner.includes('new IndependentLogUtilityForm(_appData.Logs, () => _logService.LogFile)'));
assert(log.includes('LogPreviewReader.ReadSnapshotTextAsync(source, request.Token)'));
assert(owner.includes('HasActiveUtilityWork')&&owner.includes('!_utilityShutdownPending')&&wizardMain.includes('_utilityMutationRunning || HasActiveUtilityWork')&&utilityUi.includes('HasPendingWork => Busy'));
assert(owner.includes('_v345CleanupCancellation?.Cancel()')&&wizardMain.includes('_utilityMutationRunning || _utilityShutdownPending || _cleanupWorker'));
const cleanIis = iis.slice(iis.indexOf('private async Task CleanAsync()'));
assert.match(cleanIis, /await RecordConfirmedAsync\([\s\S]*?_cleanup\.ExecuteAsync[\s\S]*?cleanup: true\)/);
const confirmedIis = iis.slice(iis.indexOf('private async Task RecordConfirmedAsync('), iis.indexOf('private void PublishOperation('));
assert.match(confirmedIis, /InvalidateInventory\(\);[\s\S]*?await _mutate\([\s\S]*?await operation\(token\)[\s\S]*?operationOwnsLease: cleanup/);
const invalidation = iis.match(/private void InvalidateInventory\(\)\s*\{([^}]+)\}/)?.[1] ?? '';
assert(invalidation.includes('_inventoryValid = false;') && invalidation.includes('_snapshot = null;') && invalidation.includes('InvalidatePortInspection();'));
assert(iis.includes('all ? _snapshot?.HttpBindings ?? [] : SelectedBindings()'));
assert.match(iis, /dialog\.CancelButton = cancel;\s*dialog\.AcceptButton = cancel/);
assert.match(iis, /private bool PublishPortInspection\([^)]*\)\s*\{\s*if \(!IsCurrentPortInspection\(revision, port\)\) return false;/);
assert(iis.includes('_port.TextChanged += (_, _) => InvalidatePortInspection()') &&
    iis.includes('_port.ValueChanged += (_, _) => InvalidatePortInspection()'));
assert(wizardMain.includes('OpenIisUtility(serverMaintenance: true)') &&
    owner.includes('if (serverMaintenance) existing.ShowServerMaintenance()') &&
    owner.includes('if (serverMaintenance) window.ShowServerMaintenance()'));
assert(sql.includes('InventoryVerifiedAsync(spec, server, token)')&&sql.includes('x.Id == previous.Id && x.Created == previous.Created')&&engine.includes('InventoryVerifiedAsync'));
assert(sql.includes('_catalogSelection = selected;') && sql.includes('_tree.SelectedNode = treeSelection') && sql.includes('row.Selected = true'));
assert(sql.includes('await InspectAsync(node, showPhysicalFiles: false)')&&sql.includes('if (showPhysicalFiles)'));
assert(log.includes('_view.VirtualMode = true')&&log.includes('Toggle bookmark')&&log.includes('Next bookmark')&&log.includes('CellFormatting')&&logPreview.includes('MaximumLines = 6000'));
assert(log.includes('_generation++; _readRequested = _manualRequested = false;')&&log.includes('generation != _generation')&&logPreview.includes('_skipInitialFragment'));
assert(log.includes('overwrite: false')&&log.includes('RequireSeparateLocalVolumePaths(managed, target)')&&logReader.includes('overwrite: overwrite')&&log.includes('_cancelExport.Click += (_, _) => _exportRequest?.Cancel()'));
