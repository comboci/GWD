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
check(nav.includes('!IndependentSqlWorkflow && _profile.DatabaseMode') && wizard.includes('SQL Database Utility...'), 'modern local SQL stage optional; utility explicit');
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
check(deploy.includes('if (IndependentSqlWorkflow && _profile.BuildMode == "Full IIS Deploy")') &&
    deploy.indexOf('VerifySourceSqlBeforeBuildAsync(ct)') > 0 &&
    deploy.indexOf('VerifySourceSqlBeforeBuildAsync(ct)') < deploy.indexOf('PublishAsync(_profile, ct)') &&
    deploy.includes('if (!IndependentSqlWorkflow && !isFastLocalTest && !isRemote && DatabaseContract.NeedsSql(_profile))') &&
    deploy.indexOf('PublishAsync(_profile, ct)') < deploy.indexOf('Existing database activation check') &&
    deploy.indexOf('Existing database activation check') < deploy.indexOf('ActivateStagingAsync(_profile'), 'Full IIS Deploy checks SQL before build; existing database checked before activation');
check(deploy.includes('requireExistingSqlDatabase: IndependentSqlWorkflow') && activation.includes('PrepareAsync(profile,_sql,ct,requireExistingSqlDatabase)') &&
    lifecycle.includes('allowCreate:!requireExistingSqlDatabase') && sql.includes('if (!allowCreate) throw new IOException'), 'no implicit creation on migrated deploy path');
check(utility.includes('Confirm explicit SQL creation') && utility.includes('CreateDatabaseFromUtilityAsync(selected)') &&
    utility.includes('new DatabaseRelocationForm(owner, _sql)'), 'explicit creation and existing relocation utility retained');
const recovery=read('WizardForm.SqlPasswordRecovery.cs');
check(deploy.indexOf('VerifySourceSqlBeforeBuildAsync(ct)') < deploy.indexOf('BeginIisAttempt(_profile') &&
    recovery.includes('forProbe: false') && recovery.includes('EditFullDeploySqlConnection(failure') &&
    recovery.includes('DescribeSqlPreflightFailure(ex)') && recovery.includes('SqlConnectionStrategy.IsPasswordRejection(ex.Number, ex.State)') &&
    recovery.includes('InspectDatabasePlacementAsync(_profile, ct)') &&
    !recovery.includes('DatabaseContract.ImportTarget(_profile, declared.ConnectionString)'),
    'SQL failure can be corrected and retried before IIS or Build; typed password rejection only');
const strategy=read('Services/SqlConnectionStrategy.cs');
const fullPreflight=recovery.slice(recovery.indexOf('private async Task VerifySourceSqlBeforeBuildAsync'),recovery.indexOf('private static string DescribeSqlPreflightFailure'));
check(fullPreflight.indexOf('_profile.SqlFullDeployConnectionString = declared.ConnectionString;') > fullPreflight.indexOf('await OpenApplicationAsync();') &&
    fullPreflight.indexOf('_profile.SqlFullDeployConnectionString = declared.ConnectionString;') < fullPreflight.indexOf('InspectDatabasePlacementAsync(_profile, ct)') &&
    fullPreflight.lastIndexOf('_profile.SqlFullDeployConnectionString = null;') < fullPreflight.indexOf('EditFullDeploySqlConnection(failure') &&
    fullPreflight.includes('_sqlInstances = await _sql.DetectInstancesAsync(ct)'),
    'verified SQL candidate pinned before placement, cleared on correction; local choices discovered on demand');
const exactOpen=strategy.slice(strategy.indexOf('private async Task<SqlConnection> OpenExactFullDeployAsync'),strategy.indexOf('internal static SqlConnectionStringBuilder Build('));
check(exactOpen.includes('ExactFullDeployBuilder(profile, database, exact)') && exactOpen.includes('builder.Pooling = false') &&
    !exactOpen.includes('OpenExplicitAsync') && !exactOpen.includes('_endpoints') &&
    strategy.includes('FullDeployConnection(profile) }))));') && strategy.includes('var eligible = exact is null'),
    'Full deployment retains exact connection options, rejects stale identity and disables fallback/reset eligibility');
console.log('Static guards only; SQL/IIS/Windows runtime not tested.');
