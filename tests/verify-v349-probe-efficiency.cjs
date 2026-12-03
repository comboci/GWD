const fs = require('node:fs');
const path = require('node:path');
const root = path.resolve(__dirname, '..');
const read = p => fs.readFileSync(path.join(root, 'src/DeploymentManager', p), 'utf8');
const iis = read('WizardForm.Iis.cs'), wizard = read('WizardForm.cs');
const port = read('Services/IisPortSafety.cs'), parser = read('Services/IisInventoryParser.cs');
const loc = read('WizardForm.ReviewAndLocation.cs'), engine = read('Services/DeploymentService.cs');
function check(ok, label) { if (!ok) throw Error(label); console.log('PASS ' + label); }
check(!iis.includes('portPoll') && !iis.includes('Interval=6000'), 'IIS page has no external-command polling timer');
check(iis.includes('portKey == key') && iis.includes('portTask is { IsCompleted: false }') &&
    iis.includes('Task.Delay(250, request.Token)') && iis.includes('CheckPortAsync(refresh: true)'), 'identical advisory checks coalesce; changed selection debounces; explicit refresh remains');
check(port.includes('ParseSiteBindings(await Read(appcmd, "list site /xml"))') &&
    !port.includes('list app /xml') && !port.includes('list vdir /xml') && port.includes('http show urlacl') &&
    port.includes('GetActiveTcpListeners()'), 'port scan only reads site bindings, URL reservations and listeners');
check(parser.includes('Root application or virtual directory missing from inventory.'), 'full IIS ownership inventory still rejects missing roots');
const invalidator = wizard.slice(wizard.indexOf('private void InvalidateIisSelectionEvidence()'), wizard.indexOf('private void CancelEnvironmentScan()'));
check(invalidator.includes('_verifiedIisTarget = null') && !invalidator.includes('CancelEnvironmentScan') &&
    !invalidator.includes('_runtimesAutoVerified') && loc.includes('if (changed) InvalidateIisSelectionEvidence()'),
    'IIS/location edits invalidate only target evidence, not prerequisite inventory');
check(wizard.includes('if (_pageIndex == 7 && FreshIisTarget)') &&
    wizard.includes('await Task.Run(() => _deployment.ValidateIisPreflightAsync(_profile, ct, requireExistingTarget: requireExistingIisTarget))') &&
    engine.includes('ValidateIisPreflightAsync'), 'fresh Review navigation evidence does not remove deployment preflight');
console.log('Static source guards only; no IIS or deployment operations.');
