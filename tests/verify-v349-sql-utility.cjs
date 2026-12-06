'use strict';
const fs = require('node:fs');
const path = require('node:path');
const root = path.join(__dirname, '..', 'src', 'DeploymentManager');
const read = p => fs.readFileSync(path.join(root,p),'utf8');
const wizard=read('WizardForm.cs'), nav=read('WizardForm.Navigation.cs'), source=read('WizardForm.SourceAndTarget.cs');
const utility=read('WizardForm.DatabaseUtility.cs'), probe=read('Services/SqlDatabaseAdvisoryProbe.cs');
const sql=read('Services/SqlServerService.cs'), lifecycle=read('Services/DatabaseLifecycle.cs'), activation=read('Services/DeploymentService.DatabaseLifecycle.cs');
const health=read('Services/BackgroundHealthMonitor.cs'), installers=read('WizardForm.InstallersAndSql.cs');
function check(ok,label){if(!ok)throw Error(label);console.log('PASS '+label);}
check(nav.includes('|| FullDeploySqlStage ||') && nav.includes('!IndependentSqlWorkflow && _profile.DatabaseMode') && wizard.includes('SQL Database Utility...'), 'Full SQL stage restored; independent utility retained for other modes');
check(source.includes('if (result.Ready && IndependentSqlWorkflow && !DirectDotNetCompile && !SimpleIisCopyMode) _ = ShowSqlAdvisoryAsync()') &&
    utility.includes('_sqlAdvisoryKey == key && _sqlAdvisoryTask is not null') &&
    utility.includes('key != CurrentSqlAdvisoryKey()'), 'background advisory coalesces same input and rejects stale results');
check(probe.includes('target.OpenAsync(ct)') && probe.includes('DB_ID(@db)') &&
    probe.includes("HAS_PERMS_BY_NAME(NULL,NULL,'ALTER ANY DATABASE')") &&
    probe.includes('sameSourceCredential') && !/ExecuteNonQueryAsync|CREATE DATABASE|ResetVerified/.test(probe), 'advisory opens selected catalog, distinguishes proven absence and never mutates');
check(health.includes('!sqlAdvisoryOnly && !string.IsNullOrWhiteSpace(source.SqlInstance)') &&
    wizard.includes('if (IndependentSqlWorkflow || owner.BuildMode == "Fast Local Test"') &&
    installers.includes('showSqlPackage: !IndependentSqlWorkflow'), 'administrative background and installer gates skipped in modern local SQL');
const deploy=wizard.slice(wizard.indexOf('private async Task DeployAsync()'),wizard.indexOf('private async Task NotifyDeploymentOutcomeAsync'));
check(deploy.includes('if (FullDeploySqlStage && !await VerifySourceSqlBeforeBuildAsync(') &&
    deploy.indexOf('VerifySourceSqlBeforeBuildAsync(') > 0 &&
    deploy.indexOf('VerifySourceSqlBeforeBuildAsync(') < deploy.indexOf('PublishAsync(_profile, ct)') &&
    deploy.includes('if (!IndependentSqlWorkflow && !isFastLocalTest && !isRemote && DatabaseContract.NeedsSql(_profile))') &&
    deploy.indexOf('PublishAsync(_profile, ct)') < deploy.indexOf('Existing database activation check') &&
    deploy.indexOf('Existing database activation check') < deploy.indexOf('ActivateStagingAsync(_profile'), 'Full IIS Deploy checks SQL before build; existing database checked before activation');
check(deploy.includes('requireExistingSqlDatabase: IndependentSqlWorkflow') && activation.includes('PrepareAsync(profile,_sql,ct,requireExistingSqlDatabase)') &&
    lifecycle.includes('allowCreate:!requireExistingSqlDatabase') && sql.includes('if (!allowCreate) throw new IOException'), 'no implicit creation on migrated deploy path');
check(utility.includes('Confirm explicit SQL creation') && utility.includes('CreateDatabaseFromUtilityAsync(selected)') &&
    utility.includes('new DatabaseRelocationForm(owner, _sql)'), 'explicit creation and existing relocation utility retained');
const recovery=read('WizardForm.SqlPasswordRecovery.cs');
check(deploy.indexOf('VerifySourceSqlBeforeBuildAsync(') < deploy.indexOf('BeginIisAttempt(_profile') &&
    deploy.includes('ShowPage(5);') && recovery.includes('owner.SqlFullDeployConnectionString = result.Exact') &&
    !recovery.includes('EditFullDeploySqlConnection') &&
    utility.includes('forProbe: false') && utility.includes('InspectDatabasePlacementAsync(snapshot, ct)') &&
    utility.includes('snapshot.SqlFullDeployConnectionString = declared.ConnectionString') &&
    utility.includes('Environment.TickCount64 - _sqlAdvisoryCheckedAt < 120000'),
    'Full checks exact target and placement, returns to SQL page on failure, and reuses only fresh background evidence');
check(wizard.includes('5 => FullDeploySqlReady,') && wizard.includes('if (!await RequireFullDeploySqlStageAsync(ct)) return;') &&
    wizard.includes('if (!await RequireFullDeploySqlStageAsync()) return;') &&
    wizard.includes('if (step == 5 && FullDeploySqlStage && !FullDeploySqlReady)') &&
    wizard.includes('if (nextPage == 5 && FullDeploySqlStage && !FullDeploySqlReady)') &&
    installers.includes('await _sql.DetectInstancesAsync()') &&
    installers.includes('RefreshFullSqlAsync(force: true)') && installers.includes('Confirm SQL password reset') &&
    installers.includes('initialPassword = declared.IntegratedSecurity ? "" : declared.Password') &&
    installers.includes('ClearFullSqlPassword();') &&
    wizard.includes('if (_pageIndex == 5 && FullDeploySqlStage && !IsDisposed && !Disposing)') &&
    source.includes('if (result.Ready && FullDeploySqlStage) InvalidateSqlAdvisory();'),
    'manual and automatic paths share SQL gate; legacy inventory and explicit recovery available');
const strategy=read('Services/SqlConnectionStrategy.cs');
const exactOpen=strategy.slice(strategy.indexOf('private async Task<SqlConnection> OpenExactFullDeployAsync'),strategy.indexOf('internal static SqlConnectionStringBuilder Build('));
check(exactOpen.includes('ExactFullDeployBuilder(profile, database, exact)') && exactOpen.includes('builder.Pooling = false') &&
    !exactOpen.includes('OpenExplicitAsync') && !exactOpen.includes('_endpoints') &&
    strategy.includes('FullDeployConnection(profile) }))));') && strategy.includes('var eligible = exact is null'),
    'Full deployment retains exact connection options, rejects stale identity and disables fallback/reset eligibility');
console.log('Static guards only; SQL/IIS/Windows runtime not tested.');
