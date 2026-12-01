// V291 source checks; not Windows runtime or performance evidence.
'use strict';
const assert = require('node:assert/strict');
const { app, read, section, ordered } = require('./source-contract-r03.cjs');
const wizard=app('WizardForm.cs'), source=app('WizardForm.SourceAndTarget.cs');
const view=app('UI/Pages/DeploymentSourceView.cs'), dep=app('WizardForm.Dependencies.cs');
const open=section(dep,'private void OpenDependencyCenter(','async Task RunDependencyAsync(bool synchronize)');
const run=section(dep,'async Task RunDependencyAsync(bool synchronize)','sync.Click +=');
const shell=section(wizard,'private void BuildShell()','private async Task UpdateRuntimeMetricsAsync()');
const tests=[
 ['independent footer splitter and fixed command bar',shell.includes('Orientation = Orientation.Horizontal')&&shell.includes('FixedPanel = FixedPanel.Panel2')&&shell.includes('footerSplit.Panel2.Controls.Add(footer)')&&shell.includes('shell.Controls.Add(footerButtons, 0, 1)')],
 ['DPI-aware persisted footer height',shell.includes('_persistentState.FooterPanelHeight')&&shell.includes('DpiChanged +=')&&app('Services/AppDataService.cs').includes('public int FooterPanelHeight { get; set; } = 104;')],
 ['main and dashboard distinguishable without losing high contrast',shell.includes('Color.FromArgb(248, 250, 252)')&&shell.includes('GwdUi.HighContrast')&&app('WizardForm.VisualShell.cs').includes('Color.FromArgb(209, 222, 237)')],
 ['dependency menu is global',shell.includes('new ToolStripMenuItem("&Dependencies")')&&shell.includes('OpenDependencyCenter(1)')&&shell.includes('OpenDependencyCenter(2)')],
 ['source page compact',view.includes('AddRow(form, "Dependencies", Wrap(DependencySummary, OpenDependencies))')&&!view.includes('AddRow(form, "Shared Dependency Repository"')&&!view.includes('AddRow(form, "Dependency actions"')&&source.includes('view.OpenDependencies.Click')],
 ['prepared controls conditional',view.includes('internal void SetPreparedMode(bool prepared)')&&source.includes('view.SetPreparedMode(prepared);')],
 ['open does not scan or navigate',!/Task\.Run\(|DetectApiProject\(|ShowPage\(|RunSourcePreflight\(/.test(open)],
 ['actual settings still use existing persistence',dep.includes('new SettingsForm(_appData)')&&dep.includes('SaveDependencyMode(selected);')&&source.includes('SaveDependencyMode(_profile.DependencyResolutionMode);')],
 ['discovery and restore off UI',run.includes('await Task.Run(() =>')&&run.includes('await Task.Run(() => _deployment.PrepareOfflinePackageAsync(_profile, ct), ct)')&&run.includes('await Task.Run(() => _deployment.ValidateOfflinePackageAsync(_profile, ct), ct)')],
 ['no recursive UI cache polling',!wizard.includes('SafeDirectorySize(')&&!wizard.includes('TryGetLatestRepositoryFile(')],
 ['guarded lifetime and cancellation',ordered(run,'_dependencySyncRunning = true;','await Task.Run(','finally','_dependencySyncRunning = false;')&&dep.includes('window.FormClosing +=')&&dep.includes('active.Cancel();')],
 ['release metadata',read('Directory.Build.props').includes('<DeploymentManagerVersion>291.0.0</DeploymentManagerVersion>')&&JSON.parse(read('deployment-manager.version.json')).version==='291.0.0']
];
for(const [name,ok] of tests){assert(ok,name);console.log('PASS: '+name);}
console.log(tests.length+' V291 source checks; Windows runtime NOT_RUN.');
