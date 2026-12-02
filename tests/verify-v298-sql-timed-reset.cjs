'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const strategy=app('Services/SqlConnectionStrategy.cs'), sql=app('Services/SqlServerService.cs');
const core=app('WizardForm.cs'), page=app('WizardForm.InstallersAndSql.cs'), flow=app('WizardForm.SqlPasswordRecovery.cs'), form=app('SqlPasswordResetForm.cs');
const attempt=section(core,'private async Task AutoDeployAsync()','private static bool IsLikelyOfflineDependencyFailure');
const deploy=section(core,'private async Task DeployAsync()','private async Task NotifyDeploymentOutcomeAsync');
const background=section(core,'private async Task RunBackgroundAutoVerificationAsync','private void BuildScanPage()');
const reset=section(sql,'public async Task ResetVerifiedLocalSaPasswordAsync','public async Task VerifyFreshLocalSaPasswordAsync');
const admin=section(sql,'private async Task<SqlConnection> OpenVerifiedLocalSaAdminAsync','public async Task ValidateTimedSaResetAsync');
const fresh=section(sql,'public async Task VerifyFreshLocalSaPasswordAsync','private static string SaPasswordChangeCommand');
const checks=[
 ['typed provider rejection only',strategy.includes('IsPasswordRejection(provider.Number, provider.State)')&&strategy.includes('!state.RequestedIntegrated && !integrated')&&strategy.includes('!fallbackAttempted && database.Equals("master"')&&strategy.includes('throw new SqlConnectionVerificationException(detail, provider?.Number, eligible)')],
 ['remote and Windows auth excluded',flow.includes('_profile.TargetMode == "Local Server"')&&flow.includes('!_profile.UseWindowsAuthentication')&&flow.includes('LocalSaRecoveryInstance(_profile.SqlInstance) is not null')],
 ['exact enabled built-in SA and Windows sysadmin proof',admin.includes("sid=0x01 AND name=N'sa' AND is_disabled=0")&&admin.includes("IS_SRVROLEMEMBER('sysadmin')")&&admin.includes('Environment.MachineName')&&admin.includes('row.GetInt32(3) != 0')],
 ['preflight before modal and recheck before mutation',ordered(flow,'ValidateTimedSaResetAsync(instance, ct)','dialog.ShowDialog(this)','ResetVerifiedLocalSaPasswordAsync(instance, password, ct)')&&ordered(reset,'OpenVerifiedLocalSaAdminAsync(instance, ct)','ct.ThrowIfCancellationRequested();','ExecuteNonQueryAsync(CancellationToken.None)')],
 ['no emergency, service repair or mode changes during automatic reset',!/(EmergencyRecover|RepairLocalConnectivity|SetMixedModeRegistry|StopService|StartService|ALTER SERVER ROLE|ENABLE;)/.test(reset)&&!/(EmergencyRecover|RepairLocalConnectivity|SetMixedModeRegistry)/.test(flow)],
 ['ten second monotonic countdown with explicit cancel/edit',form.includes('private const int AutoSeconds = 10;')&&form.includes('_clock.Elapsed >= TimeSpan.FromSeconds(AutoSeconds)')&&form.includes('AcceptReset(timed: true)')&&form.includes('_paused = true; _clock.Stop();')&&form.includes('DialogResult = DialogResult.Cancel')],
 ['no plaintext password log or profile persistence',flow.includes('SecretRedactor.Register(password)')&&!/AppendLog\([^;\n]*\+\s*password\b/.test(flow)&&app('Models/DeploymentProfile.cs').includes('[JsonIgnore]\n    public string SqlPassword')],
 ['new credential adopted before fresh verified login and continuation',ordered(flow,'_profile.SqlCredentialConfigured = true;','VerifyFreshLocalSaPasswordAsync(instance, password, ct)','_sql.TestConnectionWithSafeFallbackAsync(_profile, ct)','Fresh SQL Authentication verified. Continuing the same operation.')&&fresh.includes('pooling: false')&&fresh.includes('SUSER_SID()=0x01')],
 ['uncertain mutation cannot repeat',flow.includes('catch (SqlPasswordResetUncertainException)')&&flow.includes('_profile.SqlCredentialConfigured = false;')&&flow.includes('!_sqlResetAttempted')&&flow.includes('_sqlResetAttempted = true;')],
 ['auto SQL step does not rotate newly discovered unselected target',attempt.includes('allowReset: hadSelectedSqlInstance')&&attempt.includes('_sqlResetAttempted = true;')],
 ['direct deployment retries preflight before publish or activation',ordered(deploy,'VerifySqlWithTimedRecoveryAsync(ct, allowReset: !_autoSelectedSqlInstance)','PublishAsync(_profile, ct)','ActivateStagingAsync(_profile')],
 ['read-only speculative checks stay unchanged',!background.includes('VerifySqlWithTimedRecoveryAsync')&&!background.includes('ResetVerifiedLocalSaPasswordAsync')&&page.includes('Testing automatically...')],
 ['manual Test reuses recovery and updates password field',page.includes('try { await VerifySqlWithTimedRecoveryAsync(); }')&&page.includes('password.Text = _profile.SqlPassword;')],
 ['release consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows/SQL acceptance NOT_RUN.');
