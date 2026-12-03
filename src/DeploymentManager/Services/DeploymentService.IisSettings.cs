using System.Text;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    internal async Task ApplyExistingIisSettingsAsync(DeploymentProfile profile, IisSiteInfo original, IisPortSafety.Binding binding)
    {
        if (profile.TargetMode != "Local Server" || !new EnvironmentService(_runner).IsLocalTarget(profile.TargetHost) ||
            !string.Equals(original.Name, profile.SiteName, StringComparison.OrdinalIgnoreCase) || binding.Site != original.Name)
            throw new InvalidOperationException("Select the local IIS site and its HTTP binding again.");
        IisEndpoint.Validate(profile);
        var before = Environment.ExpandEnvironmentVariables(original.PhysicalPath);
        if (!PathsEqual(before, profile.HostingRoot))
        {
            ValidateDeploymentPaths(profile);
            var target = DeploymentPathSafety.RequireExclusiveLocalTarget(profile.HostingRoot);
            if (!Directory.Exists(target)) throw new IOException("Choose an existing application directory.");
        }
        if (profile.HttpPort is < 1 or > 65535 || (profile.HostHeader.Length > 0 && Uri.CheckHostName(profile.HostHeader) != UriHostNameType.Dns))
            throw new IOException("Choose a valid HTTP port and DNS host header.");
        if (binding.Port != profile.HttpPort || !string.Equals(binding.Host, profile.HostHeader, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(binding.Ip, IisEndpoint.BindingIp(profile), StringComparison.OrdinalIgnoreCase))
        {
            var port = await new IisPortSafety(_runner).InspectAsync(profile);
            if (port.BlocksDeployment) throw new IOException(port.Detail);
        }
        using var lease = new IisDeploymentAttempt(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GenericWeb.DeploymentManager", "TargetLocks"),
            Path.Combine(_appData.Root, "IisAttempts"),
            new[] { "site:" + original.Name, "pool:" + original.AppPool, "pool:" + profile.AppPoolName,
                "path:" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(before)), "path:" + Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.HostingRoot)) },
            Guid.NewGuid().ToString("N"), _runner.Report, profile.HostingRoot);
        await RunSiteSettingsAsync(profile, original, binding, CancellationToken.None);
        lease.Resolve();
    }

    private Task VerifyAuthenticationAsync(DeploymentProfile profile, CancellationToken ct) =>
        profile.IisAuthenticationMode == "Preserve" ? Task.CompletedTask : RunSiteSettingsAsync(profile, null, null, ct);

    private async Task RunSiteSettingsAsync(DeploymentProfile profile, IisSiteInfo? original, IisPortSafety.Binding? binding, CancellationToken ct)
    {
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var environment = new Dictionary<string, string?>
        {
            ["GWD_SITE"] = profile.SiteName, ["GWD_AUTH"] = profile.IisAuthenticationMode,
            ["GWD_EDIT"] = original is null ? "0" : "1", ["GWD_POOL"] = profile.AppPoolName,
            ["GWD_PREV_POOL"] = original?.AppPool, ["GWD_PREV_ROOT"] = original?.PhysicalPath,
            ["GWD_ROOT"] = profile.HostingRoot, ["GWD_PREV_BIND"] = binding is null || binding.Port == 0 ? "" : $"{binding.Ip}:{binding.Port}:{binding.Host}",
            ["GWD_BIND"] = $"{IisEndpoint.BindingIp(profile)}:{profile.HttpPort}:{profile.HostHeader}"
        };
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(SiteSettingsScript));
        var result = await _runner.RunAsync(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"),
            "-NoProfile -NonInteractive -EncodedCommand " + encoded, ct: ct, timeout: TimeSpan.FromSeconds(30), environment: environment);
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error))
            throw new IOException("IIS settings: " + SecretRedactor.Redact(result.Error));
    }

    private const string SiteSettingsScript = """
$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path ([Environment]::SystemDirectory) 'inetsrv\Microsoft.Web.Administration.dll')
function Full([string]$p) { [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($p)).TrimEnd('\') }
$m = New-Object Microsoft.Web.Administration.ServerManager
try {
    $site = $m.Sites[$env:GWD_SITE]
    if ($null -eq $site) { throw 'Site disappeared.' }
    $edit = $env:GWD_EDIT -eq '1'
    $changed = $false
    if ($edit) {
        $app = $site.Applications['/']
        $vd = $app.VirtualDirectories['/']
        $old = @($site.Bindings | Where-Object { $_.Protocol -eq 'http' -and $_.BindingInformation -ieq $env:GWD_PREV_BIND })
        $addBinding = [string]::IsNullOrEmpty($env:GWD_PREV_BIND)
        if ($addBinding -and @($site.Bindings | Where-Object { $_.Protocol -eq 'http' }).Count -gt 0) { throw 'HTTP bindings changed since selection.' }
        if ((!$addBinding -and $old.Count -ne 1) -or $app.ApplicationPoolName -ine $env:GWD_PREV_POOL -or (Full $vd.PhysicalPath) -ine (Full $env:GWD_PREV_ROOT)) { throw 'Site changed since selection. Refresh inventory.' }
        if ($env:GWD_BIND -ine $env:GWD_PREV_BIND) {
            foreach ($s in $m.Sites) {
                foreach ($b in $s.Bindings) {
                    if ($b.Protocol -eq 'http' -and $b.BindingInformation -ieq $env:GWD_BIND) { throw 'Binding already exists.' }
                }
            }
            if ($addBinding) { [void]$site.Bindings.Add($env:GWD_BIND,'http') }
            else { $old[0].BindingInformation = $env:GWD_BIND }
            $changed = $true
        }
        if ((Full $vd.PhysicalPath) -ine (Full $env:GWD_ROOT)) {
            $root = Full $env:GWD_ROOT
            foreach ($s in $m.Sites) {
                foreach ($a in $s.Applications) {
                    foreach ($v in $a.VirtualDirectories) {
                        if ($s.Id -eq $site.Id -and $a.Path -eq '/' -and $v.Path -eq '/') { continue }
                        $other = Full $v.PhysicalPath
                        if ($other -ieq $root -or $other.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase) -or $root.StartsWith($other+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Path overlaps another IIS target.' }
                    }
                }
            }
            $vd.PhysicalPath = $root
            $changed = $true
        }
        if ($app.ApplicationPoolName -ine $env:GWD_POOL) {
            if ($null -eq $m.ApplicationPools[$env:GWD_POOL]) { throw 'Selected pool does not exist.' }
            foreach ($s in $m.Sites) {
                foreach ($a in $s.Applications) {
                    if ($a.ApplicationPoolName -ieq $env:GWD_POOL) { throw 'Selected pool serves another application.' }
                }
            }
            $app.ApplicationPoolName = $env:GWD_POOL
            $changed = $true
        }
    }
    if ($env:GWD_AUTH -ne 'Preserve') {
        foreach ($mode in @('Anonymous','Windows')) {
            $section = $m.GetApplicationHostConfiguration().GetSection(('system.webServer/security/authentication/'+$mode.ToLowerInvariant()+'Authentication'), $site.Name)
            $enabled = $env:GWD_AUTH -eq $mode
            if ([bool]$section.GetAttributeValue('enabled') -ne $enabled) {
                if (!$edit) { throw 'IIS authentication differs from profile. Review and apply IIS settings.' }
                $section.SetAttributeValue('enabled',$enabled)
                $changed = $true
            }
        }
    }
    if ($changed) { $m.CommitChanges() }
} finally { $m.Dispose() }
""";
}
