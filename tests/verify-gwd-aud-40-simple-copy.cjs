'use strict';
const fs=require('node:fs'),path=require('node:path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'..','src','DeploymentManager');
const read=p=>fs.readFileSync(path.join(root,p),'utf8');
const copy=read('Services/DeploymentService.StandardTransfer.cs'), gui=read('WizardForm.StandardFolderPublish.cs'), cli=read('../DeploymentManager.Cli/Program.cs');
const prepared=copy.slice(copy.indexOf('public async Task<StandardTransferResult> PreparedIisCopyAsync'),copy.indexOf('private static void RequireStandardLocalTarget'));
assert(prepared.includes('CopyStandardIisFilesAsync(profile, folder, prepared: true, ct)') && !prepared.includes('RunStandardDotNetAsync') && !prepared.includes('DeleteStandardPublishDirectory'));
assert(copy.includes('ValidatePreparedApplication(source, application)'));
for(const forbidden of ['ActivateStagingAsync(', 'BeginIisAttempt(', 'StopSiteForDeploymentAsync(', 'RestartAppAsync(', 'ConfigureIisAsync(', 'PrepareDatabaseForActivationAsync(', 'WorkspaceSynchronizer.Hash('])
    assert(!copy.includes(forbidden), forbidden);
assert(copy.includes('RequireExclusivePhysicalTargetAsync(profile, ct, compareLocalVolumes: true)') && copy.includes('MinimalProtected(profile, relative)'));
assert(copy.includes('FileMode.CreateNew') && copy.includes('File.Move(temporary, destination, overwrite: !preserveExisting)') &&
    copy.includes('if (ownedTemporary && SourceMetadata.OptionalFile(temporary)) File.Delete(temporary)'));
assert(copy.includes('copied > 0 ? "PARTIAL"') && copy.includes('Runtime NOT_VERIFIED'));
assert(gui.includes('RunSelectedStandardIisModeAsync()') && gui.includes('RequireSavedProjectProfile()'));
assert(cli.includes('return await RunStandardCopyCommandAsync(appData, args)') && cli.includes('["transfer"] = transfer'));
console.log('AUD-40 source guard only; no build, IIS, SQL, file transfer or cleanup executed.');
