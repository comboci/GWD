'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const w=app('WizardForm.cs'),projects=app('WizardForm.Projects.cs'),nav=app('WizardForm.Navigation.cs');
const source=app('WizardForm.SourceAndTarget.cs'),sv=app('UI/Pages/DeploymentSourceView.cs'),tv=app('UI/Pages/DeploymentTargetView.cs');
const dep=app('WizardForm.Dependencies.cs'),pol=app('Models/BuildDependencyModes.cs'),settings=app('Services/AppDataService.cs'),visual=app('WizardForm.VisualShell.cs');
const auto=section(w,'private async Task AutoDeployAsync()','private static bool IsLikelyOfflineDependencyFailure');
const next=section(w,'private async Task NextAsync()','private void BuildWelcomePage()');
const deploy=section(w,'private async Task DeployAsync()','private async Task NotifyDeploymentOutcomeAsync');
const background=section(w,'private async Task RunBackgroundAutoVerificationAsync','private void BuildScanPage()');
const checks=[
 ['File owns New Save Load',w.includes('new ToolStripMenuItem("New Project")')&&w.includes('await SaveProfileFromMenuAsync()')&&w.includes('await LoadProfileFromMenuAsync()')&&!sv.includes('Profile actions')],
 ['evidence in View only',w.includes('viewMenu.DropDownItems.Add(new ToolStripMenuItem("Deployment Status & Evidence..."')&&!visual.includes('var status = new Button { Text = "Deployment status & evidence')],
 ['complete atomic profile and legacy read',projects.includes('JsonSerializer.SerializeToNode(profile)')&&projects.includes('File.Move(temp, path, overwrite: true)')&&projects.includes('root.Deserialize<DeploymentProfileSnapshot>()')],
 ['reset clears session without deleting data',ordered(projects,'private void ResetProjectSession','CancelBackgroundVerification();','DisposeContentControls();','previous.SqlPassword = "";','_profile = next;','_projectOutcomeIsCurrent = false;','ShowPage(0);')&&!projects.includes('Directory.Delete(')],
 ['blank identity not previous settings',projects.includes('ApplicationName = "", SiteName = "", AppPoolName = "", DatabaseName = ""')&&projects.includes('HostingRoot = ""')&&projects.includes('_persistentState.CurrentProjectHasRecordedResult = false')],
 ['policy per build persisted and selected',pol.includes('string FastIisUpdate = "Offline Only"')&&pol.includes('string FullIisDeploy = "Hybrid"')&&dep.includes('_appData.SaveBuildDependencyModes(selected)')&&settings.includes('settings.BuildDependencyModes = modes.Normalized()')&&dep.includes('ApplyCurrentDependencyMode(_dependencyModes.ForBuild(selected))')],
 ['prepared publish no restore policy',dep.includes('Not applicable — no restore/build')],
 ['target moved to source and remote duplicate fields removed',sv.includes('AddRow(form, "Deployment target", TargetMode)')&&source.includes('targetMode.SelectedIndexChanged +=')&&!tv.includes('AddRow(form, "Identity"')&&!tv.includes('Detected Web project')&&!tv.includes('Prepared publish folder')],
 ['conditional stage numbering and forward/backward skip',nav.includes('index != 1 || IsRemoteTarget')&&nav.includes('VisibleStageCount => StageOrder.Count(StageApplicable)')&&nav.includes('StageOrder = [0, 5, 1, 2, 3, 4, 6, 7]')&&auto.includes('StageOrder.Skip(')&&w.includes('AdjacentStage(_pageIndex, -1)')&&next.includes('AdjacentStage(_pageIndex, 1)')&&auto.includes('if (!StageApplicable(step)) continue;')],
 ['source result reused only for navigation',next.includes('ValidateSourceForNavigationAsync()')&&auto.includes('ValidateSourceForNavigationAsync(ct)')&&ordered(next,'case 7:','await ValidateTargetPage();','await DeployAsync();')&&ordered(auto,'case 7:','await ValidateTargetPage(ct);','await DeployAsync();')],
 ['background keeps separate read-only workers',background.includes('var environmentTask = ScanEnvironmentAsync(ct)')&&background.includes('var locationTask = ProbeLocationAsync(snapshot)')&&background.includes('var installerTask = ProbeInstallersAsync(snapshot)')&&background.includes('var sqlTask = ProbeSqlWhenReadyAsync(environmentTask)')&&background.includes('await Task.WhenAll(environmentTask, sqlTask, locationTask, installerTask)')&&!background.includes('VerifySqlWithTimedRecoveryAsync')],
 ['next and auto reuse checked stages',next.includes('CanSkipVerifiedStage(nextPage)')&&auto.includes('CanSkipVerifiedStage(step)')&&w.includes('if (_backgroundSqlTask is { } task) await task.WaitAsync(ct)')&&w.includes('await existing.WaitAsync(ct)')],
 ['scoped evidence and visible checks',background.includes('ReferenceEquals(owner, _profile)')&&background.includes('TryAdoptSuccessfulVerification(owner, probe, fingerprint, previousEvidence)')&&background.includes('captured.Location != CurrentLocationKey()')&&w.includes('FreshEnvironment')&&w.includes('FreshLocation')&&w.includes('checkedState ? "✓ "')],
 ['one risk confirmation; final lease and validation preserved',deploy.includes('"Confirm deployment"')&&!deploy.includes('new AutoYesConfirmationForm')&&ordered(deploy,'BeginIisAttempt','ValidateIisPreflightAsync','PublishAsync(_profile, ct)','ActivateStagingAsync(_profile')],
 ['release consistent',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; Windows acceptance NOT_RUN.');
