using System.Globalization;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

internal sealed partial class IisUtilityManagementEngine
{
    internal sealed record PortalCreation(long SiteId, string Backup);

    internal async Task CheckWebsitePortalNamespaceAsync(Snapshot approved, long? existingId, CancellationToken ct)
    {
        RequireCurrent(approved);
        ct.ThrowIfCancellationRequested();
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(WebsitePortalService.ContentRoot);
        var stateRoot = DeploymentPathSafety.RequireExclusiveLocalTarget(PortalPrivateRoot());
        IisHostingPathPolicy.RequireDedicatedRoot(root);
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(root, stateRoot);
        var output = await RunPortalScriptAsync(approved, JsonSerializer.Serialize(new
        {
            Site = WebsitePortalService.SiteName, Pool = WebsitePortalService.PoolName,
            Root = root, Id = existingId ?? 0
        }), PortalPathCheckScript);
        var paths = JsonSerializer.Deserialize<string[]>(output)
            ?? throw new IOException("Portal namespace inventory was incomplete.");
        foreach (var path in paths)
        {
            // Do not infer independence from different drive letters or lexical
            // path strings alone. Every existing virtual directory is checked.
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(root, path);
            DeploymentPathSafety.RequireSeparateLocalVolumePaths(stateRoot, path);
        }
        RequireCurrent(approved);
        ct.ThrowIfCancellationRequested();
    }

    // Caller owns the existing global GWD utility lease. Old HTTP binding
    // relocation and the new portal site/pool are committed together through
    // a single ServerManager configuration transaction; no site file is moved.
    internal async Task<PortalCreation> CreateWebsitePortalAsync(Snapshot approved,
        WebsitePortalService.Move? move, PortalOperation operation, Action<long, string> prepareContent, CancellationToken ct)
    {
        operation.Require(this, approved, move is not null);
        string? backup = null;
        var prepared = false;
        try
        {
            await CheckWebsitePortalNamespaceAsync(approved, null, ct);
            operation.Require(this, approved, move is not null);
            if (approved.Inventory.Sites.Any(s => s.Name.Equals(WebsitePortalService.SiteName, StringComparison.OrdinalIgnoreCase)) ||
                approved.Inventory.Pools.Any(p => p.Equals(WebsitePortalService.PoolName, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Portal site or pool is already present.");
            var root = DeploymentPathSafety.RequireExclusiveLocalTarget(WebsitePortalService.ContentRoot);
            IisHostingPathPolicy.RequireDedicatedRoot(root);
            DeploymentPathSafety.RequirePlainTree(root);

            var ports = approved.HttpBindings.Select(b => (Target: b, Endpoint: IisPortSafety.ParseBinding(
                b.Site, "", b.Protocol + "/" + b.Information) ?? throw new IOException("Invalid IIS binding."))).ToArray();
            var at80 = ports.Where(b => b.Endpoint.Port == 80).ToArray();
            if (move is null ? at80.Length != 0 : at80.Length != 1 ||
                at80[0].Target != move.Original || move.Original.Protocol != "http")
                throw new IOException("Approved port 80 binding ownership changed.");
            if (move is not null)
            {
                if (move.Port is < 8080 or > 8999 || ports.Any(b => b.Endpoint.Port == move.Port))
                    throw new IOException("The proposed replacement port is not exclusive.");
                if (move.State is not ("Started" or "Stopped"))
                    throw new IOException("Relocation requires a stable IIS website state.");
            }
            await RequireFreshPortalPortEvidenceAsync(move, ct);

            var usedIds = approved.Inventory.Sites.Select(s => s.Id).ToHashSet();
            var siteId = Enumerable.Range(1, checked(usedIds.Count + 1)).Select(n => (long)n)
                .First(n => !usedIds.Contains(n));
            var request = new
            {
                Site = WebsitePortalService.SiteName,
                Pool = WebsitePortalService.PoolName,
                Root = root,
                SiteId = siteId,
                PreflightOnly = true,
                Old = move?.Original,
                OldState = move?.State,
                NewInformation = move is null ? null : move.Ip + ":" +
                    move.Port.ToString(CultureInfo.InvariantCulture) + ":" + move.Host,
                NewPort = move?.Port ?? 0
            };
            operation.Require(this, approved, move is not null);
            if (await RunPortalScriptAsync(approved, JsonSerializer.Serialize(request), PortalCreateScript) != "GWD_PORTAL_PREFLIGHT_VERIFIED")
                throw new IOException("Native portal preflight did not verify; no content prepared.");
            backup = await CreateBackupAsync(approved, ct);
            operation.Require(this, approved, move is not null);
            ct.ThrowIfCancellationRequested();

            // Only here may the service create its owned directories/receipt/assets.
            prepared = true;
            prepareContent(siteId, backup);
            operation.Require(this, approved, move is not null);
            DeploymentPathSafety.RequirePlainTree(root);
            if (!File.Exists(Path.Combine(root, "index.html")) || !File.Exists(Path.Combine(root, "websites.json")) ||
                !File.Exists(Path.Combine(root, "web.config")))
                throw new IOException("Prepared static portal content is incomplete.");
            // Namespace and reservations can change while backup/content
            // preparation runs. Verify device/path independence again and
            // preserve the original post-backup fresh URLACL/TCP gate.
            await CheckWebsitePortalNamespaceAsync(approved, null, ct);
            await RequireFreshPortalPortEvidenceAsync(move, ct);
            operation.Require(this, approved, move is not null);
            // The native transaction repeats the exact approved port/config checks.
            var output = await RunPortalScriptAsync(approved, JsonSerializer.Serialize(request with { PreflightOnly = false }), PortalCreateScript);
            var match = Regex.Match(output, @"\AGWD_PORTAL_SITE_ID=(?<id>[1-9][0-9]*)\z");
            if (!match.Success || !long.TryParse(match.Groups["id"].Value, NumberStyles.None,
                CultureInfo.InvariantCulture, out var id) || id != siteId)
                throw new IOException("Portal configuration transaction did not return the prepared site ID.");
            var current = await CaptureAsync(CancellationToken.None);
            var portal = current.Inventory.Sites.SingleOrDefault(s =>
                s.Name.Equals(WebsitePortalService.SiteName, StringComparison.OrdinalIgnoreCase));
            if (portal is null || portal.Id != id || !portal.HasSingleRoot ||
                !portal.Bindings.SequenceEqual(new[] { "http/*:80:" }, StringComparer.OrdinalIgnoreCase))
                throw new IOException("Created portal identity or binding did not verify.");
            // Every previously configured HTTP(S) binding must be preserved,
            // except the exact one explicitly approved for relocation.
            foreach (var oldSite in approved.Inventory.Sites)
            {
                var expected = oldSite.Bindings.Select(value => move is not null &&
                    oldSite.Id == move.Original.SiteId &&
                    value.Equals(move.Original.Protocol + "/" + move.Original.Information, StringComparison.OrdinalIgnoreCase)
                        ? "http/" + request.NewInformation : value).ToArray();
                var actual = current.Inventory.Sites.SingleOrDefault(s => s.Id == oldSite.Id &&
                    s.Name.Equals(oldSite.Name, StringComparison.OrdinalIgnoreCase));
                if (actual is null || !expected.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(actual.Bindings) ||
                    !oldSite.Applications.SequenceEqual(actual.Applications, StringComparer.Ordinal))
                    throw new IOException("An existing website's configuration differs from the approved transaction.");
            }
            if (current.Inventory.Sites.Length != approved.Inventory.Sites.Length + 1 ||
                !current.Inventory.Pools.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(
                    approved.Inventory.Pools.Append(WebsitePortalService.PoolName)))
                throw new IOException("Unexpected IIS site/pool topology after portal creation.");
            if (move is not null)
            {
                var environment = new EnvironmentService(runner);
                var stable = false;
                for (var attempt = 0; attempt < 6; attempt++)
                {
                    var sites = await environment.ListIisSitesAsync(CancellationToken.None);
                    if (sites.SingleOrDefault(x => x.Name.Equals(move.Original.Site, StringComparison.OrdinalIgnoreCase))?.State == move.State)
                    { stable = true; break; }
                    await Task.Delay(500);
                }
                if (!stable) throw new IOException("The relocated website did not return to its prior observed IIS state.");
            }
            operation.Require(this, current, move is not null);
            runner.Report("[PORTAL] Verified configuration transaction and existing website binding preservation. Backup: " + backup);
            return new(id, backup);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException((prepared
                ? "Portal creation did not verify. Retained owned preparation/backup must be reviewed before retry. "
                : "Portal preflight blocked before content preparation; no portal files were created by this attempt. ") +
                (backup is null ? "" : "Configuration safety backup: " + backup + ". ") + SecretRedactor.Redact(ex.Message), ex);
        }
    }

    private async Task RequireFreshPortalPortEvidenceAsync(WebsitePortalService.Move? move, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var reservations = await new UrlReservationInventory().ReadAsync(runner.RunUrlAclInventoryAsync, false, ct);
        if (move is not null && Regex.IsMatch(reservations.Output,
                $@"https?://[^\s/]+:{move.Port}/", RegexOptions.IgnoreCase))
            throw new IOException("Replacement port is reserved in HTTP.sys. Review a new plan.");
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
        if (move is not null && listeners.Any(l => l.Port == move.Port))
            throw new IOException("Replacement TCP port became occupied.");
        if ((move is null || move.State != "Started") && listeners.Any(l => l.Port == 80))
            throw new IOException("Port 80 has a listener without an approved running IIS binding.");
        ct.ThrowIfCancellationRequested();
    }

    internal Task SetWebsitePortalRuntimeAsync(Snapshot approved, long id, bool start, PortalOperation operation, CancellationToken ct)
        => ControlWebsitePortalAsync(approved, id, start ? "start" : "stop", operation, ct);

    internal Task SetWebsitePortalAutostartAsync(Snapshot approved, long id, bool enabled, PortalOperation operation, CancellationToken ct)
        => ControlWebsitePortalAsync(approved, id, enabled ? "enable" : "disable", operation, ct);

    private async Task ControlWebsitePortalAsync(Snapshot approved, long id, string action, PortalOperation operation, CancellationToken ct)
    {
        operation.Require(this, approved, operation.Relocation);
        ct.ThrowIfCancellationRequested();
        var root = DeploymentPathSafety.RequireExclusiveLocalTarget(WebsitePortalService.ContentRoot);
        if (action is "enable" or "disable")
            await CreateBackupAsync(approved, ct);
        operation.Require(this, approved, operation.Relocation);
        ct.ThrowIfCancellationRequested();
        var request = JsonSerializer.Serialize(new
        {
            Site = WebsitePortalService.SiteName, Pool = WebsitePortalService.PoolName,
            Root = root, Id = id, Operation = action
        });
        var output = await RunPortalScriptAsync(approved, request, PortalControlScript);
        if (output != "GWD_PORTAL_CONTROL_VERIFIED")
            throw new IOException("Portal runtime/autostart action did not verify.");
    }

    private async Task<string> RunPortalScriptAsync(Snapshot approved, string request, string script)
    {
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var result = await runner.RunAsync(shell, "-NoLogo -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(PortalScriptPrelude + "\n" + script)),
            ct: CancellationToken.None, timeout: TimeSpan.FromMinutes(2),
            environment: new Dictionary<string, string?>
            {
                ["GWD_PORTAL_REQUEST"] = request,
                ["GWD_PORTAL_CONFIG_HASH"] = approved.Inventory.Fingerprint,
                ["GWD_PORTAL_REDIRECT_HASH"] = approved.RedirectionHash
            });
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
            result.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
            throw new IOException("Native portal operation failed or is uncertain: " +
                SecretRedactor.Redact(result.Error + " " + result.Output));
        return result.Output.Trim();
    }

    private const string PortalScriptPrelude = """
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$r = ConvertFrom-Json -InputObject $env:GWD_PORTAL_REQUEST
$base = Join-Path ([Environment]::SystemDirectory) 'inetsrv'
Add-Type -Path (Join-Path $base 'Microsoft.Web.Administration.dll')
function AssertSnapshot {
    if ((Get-FileHash -LiteralPath (Join-Path $base 'config\applicationHost.config') -Algorithm SHA256).Hash -cne $env:GWD_PORTAL_CONFIG_HASH -or
        (Get-FileHash -LiteralPath (Join-Path $base 'config\redirection.config') -Algorithm SHA256).Hash -cne $env:GWD_PORTAL_REDIRECT_HASH) {
        throw 'IIS configuration changed after portal approval.'
    }
}
function Full([string]$p) { [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($p)).TrimEnd('\') }
function Overlaps([string]$a,[string]$b) { $a -ieq $b -or $a.StartsWith($b+'\',[StringComparison]::OrdinalIgnoreCase) -or $b.StartsWith($a+'\',[StringComparison]::OrdinalIgnoreCase) }
function BindingPort($b) {
    if ($b.Protocol -notin @('http','https')) { return 0 }
    if ($b.BindingInformation -notmatch '^(?<ip>\[[^\]]+\]|[^:]*):(?<port>[0-9]+):(?<host>.*)$') { throw 'Unrecognized HTTP(S) binding.' }
    return [int]$Matches.port
}
function RequireOwned($manager,[long]$id) {
    $s = $manager.Sites[[string]$r.Site]; $p = $manager.ApplicationPools[[string]$r.Pool]
    if ($null -eq $s -or $null -eq $p -or $s.Id -ne $id -or $s.Bindings.Count -ne 1 -or
        $s.Bindings[0].Protocol -ne 'http' -or $s.Bindings[0].BindingInformation -ne '*:80:' -or
        $s.Applications.Count -ne 1 -or $s.Applications['/'].VirtualDirectories.Count -ne 1 -or
        $s.Applications['/'].ApplicationPoolName -ine $r.Pool -or
        (Full $s.Applications['/'].VirtualDirectories['/'].PhysicalPath) -ine (Full $r.Root) -or
        $p.ManagedRuntimeVersion -ne '' -or [string]$p.ManagedPipelineMode -ne 'Integrated' -or
        [string]$p.ProcessModel.IdentityType -ne 'ApplicationPoolIdentity' -or $p.Enable32BitAppOnWin64) {
        throw 'Portal identity, root, binding or pool changed.'
    }
    $authConfig = $manager.GetApplicationHostConfiguration()
    $anon = $authConfig.GetSection('system.webServer/security/authentication/anonymousAuthentication',[string]$r.Site)
    $win = $authConfig.GetSection('system.webServer/security/authentication/windowsAuthentication',[string]$r.Site)
    if (-not [bool]$anon.GetAttributeValue('enabled') -or [string]$anon.GetAttributeValue('userName') -ne '' -or [bool]$win.GetAttributeValue('enabled')) {
        throw 'Portal anonymous identity changed.'
    }
    foreach ($other in $manager.Sites) {
        if ($other.Id -eq $id) { continue }
        foreach ($b in $other.Bindings) { if ((BindingPort $b) -eq 80) { throw 'Another site owns port 80.' } }
        foreach ($a in $other.Applications) {
            if ($a.ApplicationPoolName -ieq $r.Pool) { throw 'Portal application pool is shared.' }
            foreach ($v in $a.VirtualDirectories) { if (Overlaps (Full $r.Root) (Full $v.PhysicalPath)) { throw 'Portal content overlaps another website.' } }
        }
    }
}
""";

    private const string PortalPathCheckScript = """
AssertSnapshot
$m = New-Object Microsoft.Web.Administration.ServerManager
try {
    if ([long]$r.Id -gt 0) { RequireOwned $m ([long]$r.Id) }
    elseif ($null -ne $m.Sites[[string]$r.Site] -or $null -ne $m.ApplicationPools[[string]$r.Pool]) { throw 'Portal identities already exist.' }
    $paths = @(foreach ($s in $m.Sites) {
        if ([long]$r.Id -gt 0 -and $s.Id -eq [long]$r.Id) { continue }
        foreach ($a in $s.Applications) { foreach ($v in $a.VirtualDirectories) {
            if (Overlaps (Full $r.Root) (Full $v.PhysicalPath)) { throw 'Portal directory overlaps an existing website.' }
            [Environment]::ExpandEnvironmentVariables([string]$v.PhysicalPath)
        }}
    })
    AssertSnapshot
    ConvertTo-Json -InputObject @($paths) -Compress
} finally { $m.Dispose() }
""";

    private const string PortalCreateScript = """
AssertSnapshot
$m = New-Object Microsoft.Web.Administration.ServerManager
try {
    if ($null -ne $m.Sites[[string]$r.Site] -or $null -ne $m.ApplicationPools[[string]$r.Pool]) { throw 'Portal identities already exist.' }
    if ([long]$r.SiteId -lt 1 -or @($m.Sites | Where-Object Id -eq ([long]$r.SiteId)).Count -ne 0) { throw 'Prepared IIS site ID is no longer available.' }
    if (-not $r.PreflightOnly -and -not [IO.Directory]::Exists([string]$r.Root)) { throw 'Prepared portal folder is missing.' }
    $on80 = @()
    foreach ($s in $m.Sites) {
        foreach ($b in $s.Bindings) {
            $port = BindingPort $b
            if ($port -eq 80) { $on80 += [pscustomobject]@{ Site=$s; Binding=$b } }
            if ($r.NewPort -gt 0 -and $port -eq $r.NewPort) { throw 'Replacement port already bound.' }
        }
        foreach ($a in $s.Applications) { foreach ($v in $a.VirtualDirectories) {
            if (Overlaps (Full $r.Root) (Full $v.PhysicalPath)) { throw 'Portal directory overlaps an existing website.' }
        }}
    }
    $old = $null
    if ($null -eq $r.Old) {
        if ($on80.Count -ne 0) { throw 'Port 80 binding appeared after review.' }
    } else {
        if ($on80.Count -ne 1 -or $on80[0].Site.Id -ne $r.Old.SiteId -or $on80[0].Site.Name -ine $r.Old.Site -or
            $on80[0].Binding.Protocol -ne 'http' -or $on80[0].Binding.BindingInformation -ine $r.Old.Information -or
            [string]$on80[0].Site.State -ne $r.OldState) { throw 'Approved old binding or website state changed.' }
        $old = $on80[0].Binding
    }
    # Recheck real TCP listeners immediately before the single configuration
    # commit. PID 4 is consistent with HTTP.sys, not proof of all URL routes;
    # the subsequent local HTTP readback is mandatory.
    function AssertListeners {
        $listeners = @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners())
        if ($r.NewPort -gt 0 -and @($listeners | Where-Object Port -eq $r.NewPort).Count -gt 0) { throw 'Replacement port is listening.' }
        if (@($listeners | Where-Object Port -eq 80).Count -gt 0) {
            if ($null -eq $r.Old -or $r.OldState -ne 'Started') { throw 'Unidentified port 80 listener.' }
            $owners = @(Get-NetTCPConnection -State Listen | Where-Object LocalPort -eq 80)
            if ($owners.Count -eq 0 -or @($owners | Where-Object OwningProcess -ne 4).Count -gt 0) { throw 'Port 80 listener ownership is not consistent with HTTP.sys.' }
        }
    }
    AssertSnapshot
    AssertListeners
    if ($r.PreflightOnly) { 'GWD_PORTAL_PREFLIGHT_VERIFIED'; return }
    if ($null -ne $old) { $old.BindingInformation = [string]$r.NewInformation }
    $p = $m.ApplicationPools.Add([string]$r.Pool)
    $p.ManagedRuntimeVersion = ''
    $p.ManagedPipelineMode = [Microsoft.Web.Administration.ManagedPipelineMode]::Integrated
    $p.Enable32BitAppOnWin64 = $false
    $p.ProcessModel.IdentityType = [Microsoft.Web.Administration.ProcessModelIdentityType]::ApplicationPoolIdentity
    $p.AutoStart = $false
    $s = $m.Sites.Add([string]$r.Site,'http','*:80:',[string]$r.Root)
    $s.Id = [long]$r.SiteId
    $s.Applications['/'].ApplicationPoolName = [string]$r.Pool
    $s.ServerAutoStart = $false
    $anon = $m.GetApplicationHostConfiguration().GetSection('system.webServer/security/authentication/anonymousAuthentication',[string]$r.Site)
    $anon.SetAttributeValue('userName',''); $anon.SetAttributeValue('password',''); $anon.SetAttributeValue('enabled',$true)
    $win = $m.GetApplicationHostConfiguration().GetSection('system.webServer/security/authentication/windowsAuthentication',[string]$r.Site)
    $win.SetAttributeValue('enabled',$false)
    $id = [long]$s.Id
    if ($id -ne [long]$r.SiteId) { throw 'Prepared portal site ID could not be assigned.' }
    AssertSnapshot
    AssertListeners
    $m.CommitChanges()
} finally { $m.Dispose() }
$v = New-Object Microsoft.Web.Administration.ServerManager
try {
    RequireOwned $v $id
    if ($null -ne $r.Old) {
        $s = $v.Sites[[string]$r.Old.Site]
        if ($null -eq $s -or $s.Id -ne $r.Old.SiteId -or @($s.Bindings | Where-Object {
            $_.Protocol -eq 'http' -and $_.BindingInformation -ieq $r.NewInformation }).Count -ne 1 -or
            @($s.Bindings | Where-Object { $_.Protocol -eq 'http' -and $_.BindingInformation -ieq $r.Old.Information }).Count -ne 0) {
            throw 'Relocated binding readback failed.'
        }
    }
    Write-Output ("GWD_PORTAL_SITE_ID="+$id)
} finally { $v.Dispose() }
""";

    private const string PortalControlScript = """
AssertSnapshot
$m = New-Object Microsoft.Web.Administration.ServerManager
try {
    RequireOwned $m ([long]$r.Id)
    $s = $m.Sites[[string]$r.Site]; $p = $m.ApplicationPools[[string]$r.Pool]
    if ($r.Operation -in @('enable','disable')) {
        $enabled = $r.Operation -eq 'enable'
        if ($enabled -and ([string]$s.State -ne 'Started' -or [string]$p.State -ne 'Started')) { throw 'Portal startup not verified.' }
        if ($s.ServerAutoStart -ne $enabled -or $p.AutoStart -ne $enabled) {
            $s.ServerAutoStart=$enabled; $p.AutoStart=$enabled
            AssertSnapshot; $m.CommitChanges()
        }
    } elseif ($r.Operation -eq 'start') {
        if ([string]$p.State -notin @('Started','Stopped') -or [string]$s.State -notin @('Started','Stopped')) { throw 'Portal runtime state is transitional.' }
        if ([string]$p.State -eq 'Stopped') { [void]$p.Start() }
        for ($i=0; $i -lt 30 -and [string]$p.State -ne 'Started'; $i++) { Start-Sleep -Milliseconds 500 }
        if ([string]$p.State -ne 'Started') { throw 'Portal pool start not verified.' }
        AssertSnapshot
        if ([string]$s.State -eq 'Stopped') { [void]$s.Start() }
    } elseif ($r.Operation -eq 'stop') {
        if ([string]$p.State -notin @('Started','Stopped') -or [string]$s.State -notin @('Started','Stopped')) { throw 'Portal runtime state is transitional.' }
        if ([string]$s.State -eq 'Started') { [void]$s.Stop() }
        for ($i=0; $i -lt 30 -and [string]$s.State -ne 'Stopped'; $i++) { Start-Sleep -Milliseconds 500 }
        if ([string]$s.State -ne 'Stopped') { throw 'Portal site stop not verified.' }
        AssertSnapshot
        if ([string]$p.State -eq 'Started') { [void]$p.Stop() }
    } else { throw 'Unsupported portal action.' }
} finally { $m.Dispose() }
for ($i=0; $i -lt 30; $i++) {
    $v = New-Object Microsoft.Web.Administration.ServerManager
    try {
        RequireOwned $v ([long]$r.Id)
        $s=$v.Sites[[string]$r.Site]; $p=$v.ApplicationPools[[string]$r.Pool]
        if ($r.Operation -in @('enable','disable')) {
            $enabled=$r.Operation -eq 'enable'
            if ($s.ServerAutoStart -eq $enabled -and $p.AutoStart -eq $enabled) {
                if ($enabled -and ([string]$s.State -ne 'Started' -or [string]$p.State -ne 'Started')) { throw 'Portal stopped during autostart verification.' }
                'GWD_PORTAL_CONTROL_VERIFIED'; return
            }
        } else {
            $desired=if ($r.Operation -eq 'start') { 'Started' } else { 'Stopped' }
            if ([string]$s.State -eq $desired -and [string]$p.State -eq $desired) {
                AssertSnapshot; 'GWD_PORTAL_CONTROL_VERIFIED'; return
            }
        }
    } finally { $v.Dispose() }
    Start-Sleep -Milliseconds 500
}
throw 'Portal runtime/autostart action did not verify.'
""";
}
