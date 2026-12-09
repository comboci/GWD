'use strict';
const assert = require('node:assert/strict');
const { app, read, ordered } = require('./source-contract-r03.cjs');
const main = app('WizardForm.cs'), projects = app('WizardForm.Projects.cs'), life = app('WizardForm.ProfileLifecycle.cs');
const session = app('WizardForm.ProjectSession.cs'), nav = app('WizardForm.Navigation.cs');
const utils = app('WizardForm.IndependentUtilities.cs'), log = app('Services/LogService.cs');
const sql = app('WizardForm.InstallersAndSql.cs'), iis = app('WizardForm.Iis.cs'), source = app('WizardForm.SourceAndTarget.cs');
const advisory = app('WizardForm.DatabaseUtility.cs'), sqlite = app('WizardForm.SqlitePlacement.cs');
const checks = [
 ['single reset boundary', projects.includes('=> ProjectSessionReset(next, locked, render, clearLog, retainSelection)') &&
     main.includes('ResetProjectSessionCore(next, false, render: true, clearLog: clearLog, retainSelection: true)') &&
     life.includes('ResetProjectSessionCore(loaded.Profile,loaded.SourceLocked,render:false)')],
 ['fresh profile and services', ordered(projects, 'CancelBackgroundVerification();', 'DisposeContentControls();',
     'previous.SqlPassword = "";', 'AdvanceProjectSession(clearLog);', '_profile = next;', 'CreateFreshProjectServices();') &&
     session.includes('_deployment = new DeploymentService(_runner, _sql, _appData)') &&
     session.includes('_sql = new SqlServerService(_runner, _prereq)')],
 ['retired work cannot update new session', session.includes('Guid.NewGuid()') && session.includes('session.Token.IsCancellationRequested') &&
     main.includes('!ReferenceEquals(monitor, _healthMonitor)') && source.includes('IsCurrentProjectSession(session)') &&
     iis.includes('IsCurrentProjectSession(session)') && advisory.includes('CreateLinkedTokenSource(session.Token)') &&
     sqlite.includes('IsCurrentProjectSession(session)')],
 ['SQL inventory result checked before adoption', ordered(sql, 'var instances = await sessionSql.DetectInstancesAsync(session.Token);',
     'if (!Current()) return;', '_sqlInstances = instances;')],
 ['queued review action scoped', nav.includes('if (IsCurrentProjectSession(session)) await OfferReviewSaveAsync()')],
 ['late log routed to retired disk session', session.includes('WriteRetiredSession(path, session.Id, message)') &&
     log.includes('[RETIRED SESSION {sessionId:N}]') && session.includes('lock (_projectSessionGate)')],
 ['active attempt blocks reset', projects.includes('!_deployment.CanRetireProjectSession') &&
     app('Services/DeploymentService.ProjectSession.cs').includes('_iisAttempt is not { IsDisposed: false }') &&
     session.includes('!HasActiveUtilityWork')],
 ['exact profile bytes and hash', ordered(projects, 'input.ReadExactly(bytes);', 'SHA256.HashData(bytes)', 'JsonDocument.Parse(json') &&
     ordered(life, 'SHA256.HashData(current)) != loaded.FileHash', 'ResetProjectSessionCore(loaded.Profile', '_savedProfileFileHash=loaded.FileHash')],
 ['native machine probes tied to session lifetime', app('Services/EnvironmentService.cs').includes('ct: _sessionLifetime') && session.includes('new EnvironmentService(_runner, _projectSession.Token)')],
 ['old settings drained around view disposal', ordered(projects, 'if (!DrainSettingsSaves())', 'DisposeContentControls();', 'if (!DrainSettingsSaves())', '_profile = next;')],
 ['session secrets and consent revoked', projects.includes('previous.SqlFullDeployConnectionString = null;') &&
     projects.includes('next.SqlFullDeployConnectionString = null;') && projects.includes('_confirmedSqliteInstall = null;') &&
     projects.includes('ResetProjectHealthHeader();') && projects.includes('_directCompileResultKey = null;')],
 ['utility session closed not IIS/SQL stopped', utils.includes('sqlWindow.DiscardProjectSession()') &&
     utils.includes('_websitePortalWindow = null;') && utils.includes('window.Dispose()') &&
     !utils.includes('StopAsync()')],
 ['no destructive history/cache reset', !projects.includes('Directory.Delete(') && !session.includes('Directory.Delete(') &&
     projects.includes('_persistentState.CurrentProjectHasRecordedResult = false')],
 ['version consistent', read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')],
];
for (const [name, ok] of checks) { assert(ok, name); console.log('PASS: ' + name); }
console.log(checks.length + ' project session source contracts; native acceptance separate.');
