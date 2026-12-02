'use strict';
const assert=require('node:assert/strict');
const {app,read,section,ordered}=require('./source-contract-r03.cjs');
const s=app('Services/RecentProjectStore.cs'),data=app('Services/AppDataService.cs'),start=app('StartWindow.cs');
const w=app('WizardForm.cs'),p=app('WizardForm.ProfileLifecycle.cs'),cli=read('src/DeploymentManager.Cli/Program.cs');
const d=app('Services/DiagnosticResetService.cs');
const checks=[
 ['single canonical Profiles directory',data.includes('public string Profiles => Path.Combine(Root, "Profiles")')&&data.includes('public string Projects => Profiles')&&s.includes('return Scan(ProfilesFolder).Select')],
 ['legacy migration preserves conflicting files',s.includes('Scan(data.LegacyProjects)')&&s.includes('CopyVerified(entry,UniquePath')&&s.includes('Archive(entry,SameSettings(match,entry)?"LegacyProjects":"DifferentSettings"')],
 ['identity not just application name',s.includes('Norm(profile.SiteName),Norm(profile.TargetMode),host')],
 ['archive verifies original bytes',ordered(s,'private string Archive(','CheckUnchanged(entry);','File.Move(entry.Path,destination);','WorkspaceSynchronizer.Hash(destination)!=entry.FileHash')],
 ['shared writer and stale hash check',s.includes('Global\\NSP.GWD.ProjectProfileWriter.V1')&&s.includes('current!=expectedFileHash')&&p.includes('new RecentProjectStore(_appData).Save(path!,captured,locked,expectedFileHash)')],
 ['deploy does not create second snapshot',!w.includes('_appData.SaveProjectProfile(_profile)')&&w.includes('Rechecking saved project profile; no duplicate snapshot is created.')],
 ['external import without silent overwrite',s.includes('This deployment already has a managed profile:')&&s.includes('Settings differ.')&&start.includes('SelectedProfile=store.Import(path)')],
 ['explicit delete/rename from startup and management',start.includes('Delete Project...')&&start.includes('Rename Project...')&&start.includes('recent.ContextMenuStrip=menu')&&w.includes('Manage Projects...')&&start.includes('MessageBoxDefaultButton.Button2')],
 ['only profile archive, not website or data deletion',s.includes('return Archive(fresh,"DeletedProfiles"')&&!s.includes('Directory.Delete(')&&start.includes('No website, application pool, source, database, deployment files, logs or backups will be deleted.')],
 ['CLI no legacy resurrection and visible profile selector',cli.includes('appData.ListManagedProjectProfiles()')&&cli.includes('item["profileName"]=x.ProfileName')&&!cli.includes('appData.CreateLegacyProjectProfile(')],
 ['diagnostic cleanup protects migration archive and databases',d.includes('data.LegacyProjects, data.Profiles')&&d.includes('ProfileArchive')&&d.includes('p.DatabaseFilePath, p.DatabaseCreationDirectory, p.PortfolioAssetRoot')],
 ['version consistent and test registered',read('Directory.Build.props').includes('<DeploymentManagerVersion>'+JSON.parse(read('deployment-manager.version.json')).version+'</DeploymentManagerVersion>')&&Number(JSON.parse(read('deployment-manager.version.json')).version.split('.')[0])>=311&&read('.github/workflows/portfolio-http.yml').includes('--v311-profile-catalog')]
];
for(const [name,ok] of checks){assert(ok,name);console.log('PASS: '+name);}
console.log(checks.length+' source guards; runtime/Windows acceptance separate.');
