'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const w=app('WizardForm.cs'),p=app('WizardForm.ProfileLifecycle.cs'),pr=app('WizardForm.Projects.cs'),start=app('StartWindow.cs');
const recent=app('Services/RecentProjectStore.cs'),db=app('Services/DatabaseContract.cs'),dbui=app('WizardForm.DatabaseSettings.cs'),sql=app('Services/SqlServerService.cs');
const src=app('WizardForm.SourceAndTarget.cs'),sv=app('UI/Pages/DeploymentSourceView.cs'),dep=app('WizardForm.Dependencies.cs'),nav=app('WizardForm.Navigation.cs');
const engine=app('Services/DeploymentService.cs'),port=app('Services/IisPortSafety.cs'),iis=app('WizardForm.Iis.cs'),clean=app('WizardForm.CleanIis.cs');
const portfolio=app('PortfolioDeploymentForm.cs'),sqlScript=app('PortfolioDeployment/Initialize-NSPPortfolioSql.ps1');
const checks=[
 ['startup before main; no auto deploy',ordered(app('Program.cs'),'new StartWindow','start.ShowDialog()','InitializeStartupProject','Application.Run(main)')&&!start.includes('DeployAsync(')],
 ['recent inventory shares actual profile store and last use',start.includes('new(data)')&&recent.includes('Scan(ProfilesFolder)')&&recent.includes('Scan(data.LegacyProjects)')&&recent.includes('RecordUse(')&&p.includes('new RecentProjectStore(_appData).List()')],
 ['new OFF, loaded ON; explicit action',pr.includes('_autoDeployAllowed = false;')&&p.includes('_autoDeployAllowed=true;')&&w.includes('CanAutoDeployStart() && _autoDeployAllowed')],
 ['profile save and concurrent change checks',p.includes('RequireSavedProjectProfile()')&&recent.includes('Profile changed while saving')&&p.includes('new RecentProjectStore(_appData).Save(path!,captured,locked,expectedFileHash)')&&w.includes('RequireSavedProjectProfile();')&&p.includes('ConfirmProjectSwitchAsync')],
 ['global settings not duplicate dependency editor',w.includes('OpenGlobalSettingsHub()')&&p.includes('OpenProjectSettings()')&&dep.includes('mode.Enabled = false;')&&!dep.includes('paths.Click +=')],
 ['independent pool and no fabricated db name',sv.includes('ApplicationPool')&&src.includes('_profile.AppPoolName = pool.Text.Trim()')&&!src.includes('_profile.AppPoolName = _profile.SiteName')&&!src.includes('database.Text = simple;')],
 ['database type evidence and unknown fail closed',db.includes('Unsupported database manifest schema.')&&db.includes('An empty connection string is not proof of no database')&&db.includes('Database type is Unknown')&&nav.includes('Services.DatabaseContract.NeedsSql(_profile)')],
 ['local file path saved and checked; no invented MDB',dbui.includes('DatabaseFilePath=')&&db.includes('ValidateLocalFileSelection')&&db.includes('GWD never invents a database schema')&&db.includes('RewriteLocalConnection')],
 ['SQL first creation scoped and existing paths retained',ordered(sql,'ReadDatabasePlacementAsync(master,dbName,ct)','if(placement.Exists)','Existing database file placement retained','BuildCreateDatabaseCommand(profile)')&&sql.includes('FIRST_DATABASE_PLACEMENT_REQUIRED')&&dbui.includes('First database installation')],
 ['SQL placement stays in standard Database stage',dbui.includes('AddSqlPlacementControls')&&app('WizardForm.InstallersAndSql.cs').includes('AddSqlPlacementControls(body)')&&!dbui.slice(dbui.indexOf('private async Task<bool> EnsureDatabasePlacementAsync')).includes('ShowDialog')&&dbui.includes('DatabaseLifecycle.RequirePlacementAsync(snapshot,_sql,ct)')&&app('Services/DatabaseLifecycle.cs').includes('SqlServerService.RequireCreationSelection(profile)')&&w.includes('5 => localOnly,')&&!app('UI/Pages/SqlConfigurationView.cs').includes('Text = "NSPOFFICE"')],
 ['named connection rewrite or skip no-db',engine.includes('if(profile.DatabaseMode==DatabaseContract.None)return;')&&engine.includes('DatabaseContract.RewriteLocalConnection')&&engine.includes('Selected connection string key was not present')],
 ['port check, reservation warning and authoritative preflight',port.includes('http show urlacl')&&port.includes('GetActiveTcpListeners()')&&port.includes('not proof of a conflict')&&iis.includes('portPoll.Tick')&&engine.includes('port.BlocksDeployment')],
 ['missing site distinguished; cleanup does not delete',engine.includes('IisInventoryParser.ParseSiteNames')&&engine.includes('No Previous Deployment Found')&&engine.includes('FAST_BASELINE_MISSING')&&clean.includes('Delete all IIS websites — BLOCKED')&&!clean.includes('Directory.Delete(')],
 ['dedicated SQL storage and HTTP contract preserved',portfolio.includes('DatabaseCreationDirectory')&&portfolio.includes('StoreProjectSettings(request)')&&sqlScript.includes('Get-NspDatabasePlacement')&&sqlScript.includes('Existing NSPPortfolio files retained')&&app('PortfolioDeployment/NSPPortfolio.Common.ps1').includes('$script:NspPort = 5088')],
 ['new runtime fixtures in CI',read('.github/workflows/portfolio-http.yml').includes('--v310-workflow')&&read('src/DeploymentManager.SmokeTests/Program.cs').includes('V310WorkflowTests.Run(testRoot)')],
 ['successor version consistent and not accepted',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')&&Number(JSON.parse(read('deployment-manager.version.json')).version.split('.')[0])>=310&&read('deployment-manager.version.json').includes('NOT ACCEPTED')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; runtime/Windows acceptance separate.');
