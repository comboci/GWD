'use strict';
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.join(__dirname,'..','src','DeploymentManager');
const read = p => fs.readFileSync(path.join(root,p),'utf8');
const nav=read('WizardForm.Navigation.cs'), utility=read('WizardForm.IisUtility.cs'), wizard=read('WizardForm.cs'),
    iis=read('WizardForm.Iis.cs'), lifecycle=read('WizardForm.ProfileLifecycle.cs'), engine=read('Services/DeploymentService.cs');
assert(utility.includes('_selectedProjectPath is not null') && utility.includes('RequiresExistingIisTarget') &&
    utility.includes('_profile.DeploymentLayout == "Single Folder"') && nav.includes('!(index is 3 or 6)'));
assert(lifecycle.includes('_loadedProjectProfile=true') && read('WizardForm.Projects.cs').includes('_loadedProjectProfile = false'));
assert(wizard.includes('IIS Utility...') && nav.includes('requested == 3 && _iisUtilityReturnPage.HasValue') &&
    utility.includes('NavigateToPage(3, forceRebuild: true)') && wizard.includes('if (IisUtilityOpen) { ReturnFromIisUtility(); return; }'));
assert(iis.includes('initialInventoryPending = !IisUtilityOpen && !_loadedProjectProfile') &&
    iis.includes('ApplySiteChoice(choice, explicitSelection: true)') && iis.includes('Confirm live IIS configuration'));
assert(wizard.includes('!requireExistingIisTarget&&_profile.TargetMode') && wizard.includes('requireExistingTarget: requireExistingIisTarget') &&
    engine.includes('IIS_SAVED_TARGET_MISSING'));
assert(wizard.includes('if (reuseIisTarget && (string.IsNullOrWhiteSpace(currentPath)') &&
    wizard.includes('reuseIisTarget ? null : currentPath, reuseIisTarget ? null : publish'));
assert(wizard.includes('if (!ReuseSavedIisTarget && !string.Equals(_profile.BuildMode') &&
    wizard.includes('if (ReuseSavedIisTarget || probe.BuildMode'));
console.log('IIS utility source guards only; no Windows/IIS runtime acceptance.');
