'use strict';
const fs = require('node:fs'), path = require('node:path'), assert = require('node:assert/strict');
const root = path.join(__dirname, '..', 'src');
const app = p => fs.readFileSync(path.join(root, 'DeploymentManager', p), 'utf8');
const read = p => fs.readFileSync(path.join(root, p), 'utf8');
function* files(dir) {
  for (const e of fs.readdirSync(dir, {withFileTypes:true})) {
    if (e.isDirectory() && !['bin','obj','node_modules'].includes(e.name)) yield* files(path.join(dir,e.name));
    if (e.isFile() && /\.(cs|csproj|ps1)$/.test(e.name)) yield path.join(dir,e.name);
  }
}
for (const project of ['DeploymentManager', 'DeploymentManager.Cli', 'DeploymentManager.CodeQuality'])
  for (const file of files(path.join(root, project))) {
    const source = fs.readFileSync(file, 'utf8');
    assert(!/\bgit\.exe\b|ReadLocalGitEvidenceAsync|VerifyIncomingGitProvenanceAsync|LocalGitEvidence|GitSourceVerificationMode|\.GitVerification\b|gitVerification\s*=\s*null|_gitVerification|GIT_TERMINAL_PROMPT|GIT_NO_LAZY_FETCH/.test(source), 'Runtime Git integration: '+file);
  }
const settings=app('Services/AppDataService.cs'), model=app('Models/DeploymentProfile.cs'), service=app('Services/DeploymentService.cs'), local=app('Services/DeploymentService.V345.cs');
assert(!settings.includes('public bool GitVerification') && !model.includes('GitSourceVerificationMode'));
assert(settings.includes('k.Equals("GitVerification", StringComparison.OrdinalIgnoreCase)'));
assert(service.includes('VerifyBuildSourceIdentity(profile)') && service.includes('RequireUnchangedLocalInputs(profile.SourceFolder, directInputs, finalDirectInputs)'));
assert(local.includes('Authored or unqualified local input changed during compilation:'));
assert(app('Services/WorkspaceSynchronizer.cs').includes('".git"'), 'Repository metadata must remain excluded from copy/fingerprint');
assert(app('Services/DeploymentService.CompileOnly.cs').includes('RunStandardDotNetAsync(profile, output: null,') &&
    app('Services/DeploymentService.StandardDotNet.cs').includes('BuildRestoreProperties(profile)'));
assert(!read('DeploymentManager.Cli/Program.cs').includes('settings.GitVerification'));
console.log('Source guards only; no compiler or Git process executed.');
