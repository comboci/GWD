'use strict';
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'..','src','DeploymentManager');
const read=p=>fs.readFileSync(path.join(root,p),'utf8');
const modes=read('Models/BuildDependencyModes.cs'), ui=read('UI/Pages/DeploymentSourceView.cs'), wizard=read('WizardForm.cs'),
    nav=read('WizardForm.Navigation.cs'), standard=read('WizardForm.StandardFolderPublish.cs'),
    engine=read('Services/DeploymentService.cs'), cleanup=read('Services/DeploymentService.TemporaryPublishCleanup.cs'),
    cli=read('../DeploymentManager.Cli/Program.cs'), profiles=read('WizardForm.Projects.cs');
assert(modes.includes('DirectIisPublish = "Neutral"') && modes.includes('IsSimpleIisMode'));
assert(ui.includes('"Fast Local Test", "Direct IIS Publish", "Fast IIS Update", "Full IIS Deploy", "Prepared IIS Publish"'));
assert(profiles.includes('BuildDependencyModes.IsSelectableMode(profile.BuildMode)'));
assert(nav.includes('DirectDotNetCompile || SimpleIisCopyMode') && wizard.includes('await RunSelectedStandardIisModeAsync();'));
assert(wizard.includes('if (BuildDependencyModes.IsSimpleIisMode(_profile.BuildMode))') && wizard.includes('BeginTemporaryPublishCleanup(_profile)'));
assert(!standard.includes('new ToolStripMenuItem("Direct IIS Publish")') && standard.includes('PreparedIisCopyAsync') && standard.includes('DirectIisPublishAsync'));
assert(cli.includes('args.Command is "compile" or "publish-folder" or "publish"') && cli.includes('is ("direct" or "prepared" or "fast")') && cli.includes('BeginTemporaryPublishCleanup(profile)'));
assert(!engine.includes('CommitFastArtifactReceipt(profile, currentPublishFolder)') && !engine.includes('await TryPrepareFastArtifactAsync(profile,'));
assert(engine.includes('TrackTemporaryPublishFolder(output)') && engine.includes('TrackTemporaryPublishFolder(retryOutput)'));
assert(cleanup.includes('DeleteStandardPublishDirectory(safe)') && cleanup.includes('CleanupProtectedPaths(profile)') && cleanup.includes('OUTPUT_CLEANUP_BLOCKED'));
console.log('AUD-50 source guard only; build/runtime/cleanup NOT_RUN.');
