using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

// Explicit local test-server IIS and inetpub cleanup. No database-server
// operations, outside-path deletion, automatic rollback or IIS uninstallation.
internal sealed class IisGlobalCleanup(CommandRunner runner, string appRoot)
{
    internal sealed record Site(string Name, long Id, string[] Bindings, string[] Applications)
    {
        public bool HasSingleRoot { get; init; }
    }
    internal sealed record Inventory(string Fingerprint, Site[] Sites, string[] Pools)
    {
        public Dictionary<string, string?>? PoolRuntimes { get; init; }
        public string[]? ReferencedPools { get; init; }
    }

    private static string IisRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "inetsrv");
    private static string ConfigPath => Path.Combine(IisRoot, "config", "applicationHost.config");
    private static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private async Task<string> RunScriptAsync(string mode, string? expected = null, CancellationToken ct = default)
    {
        var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        var result = await runner.RunAsync(shell, "-NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(ConfigurationScript)), ct: ct, timeout: TimeSpan.FromMinutes(2),
            environment: new Dictionary<string, string?> { ["GWD_CLEAN_MODE"] = mode, ["GWD_CLEAN_EXPECTED"] = expected ?? "" });
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
            result.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
            throw new IOException("IIS cleanup " + mode + " failed: " + SecretRedactor.Redact(result.Error + "\r\n" + result.Output));
        return result.Output.Trim();
    }

    internal async Task<Inventory> InspectAsync(CancellationToken ct = default)
    {
        var inventory = JsonSerializer.Deserialize<Inventory>(await RunScriptAsync("inventory", ct: ct))
            ?? throw new IOException("IIS inventory was empty or invalid.");
        if (inventory.Fingerprint is null || inventory.Fingerprint.Length != 64 ||
            inventory.Fingerprint.Any(c => !Uri.IsHexDigit(c)) || inventory.Sites is null || inventory.Pools is null ||
            inventory.Sites.Any(s => s is null || string.IsNullOrWhiteSpace(s.Name) || s.Id <= 0 || s.Bindings is null || s.Applications is null) ||
            inventory.Pools.Any(string.IsNullOrWhiteSpace) ||
            inventory.Sites.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inventory.Sites.Length ||
            inventory.Pools.Distinct(StringComparer.OrdinalIgnoreCase).Count() != inventory.Pools.Length)
            throw new IOException("IIS inventory was incomplete or ambiguous.");
        return inventory;
    }

    internal async Task<string?> ExecuteAsync(Inventory approved, IisInetpubCleanup.Inventory approvedPhysical,
        IProgress<(int Percent, string Detail)> progress, CancellationToken ct = default)
    {
        progress.Report((10, "Waiting for exclusive GWD operation access..."));
        using var operation = await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(appRoot, ct);
        var locks = new List<FileStream>();
        try
        {
            // Share the exact site/pool locks used by deployment attempts. Do not
            // truncate their evidence or remove unresolved recovery markers.
            var lockRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GenericWeb.DeploymentManager", "TargetLocks");
            DeploymentPathSafety.Normalize(lockRoot);
            Directory.CreateDirectory(lockRoot);
            var keys = approved.Sites.Select(s => "site:" + s.Name).Concat(approved.Pools.Select(p => "pool:" + p))
                .Select(key => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant()))))
                .Distinct().Order(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                ct.ThrowIfCancellationRequested();
                var path = DeploymentPathSafety.Normalize(Path.Combine(lockRoot, key + ".lock"));
                locks.Add(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            }

            // Coordinate physical cleanup with deployments anywhere on this volume,
            // including another profile whose site name is not in the inventory.
            var inetpub = IisInetpubCleanup.Root();
            if (!inetpub.Equals(approvedPhysical.Root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Inetpub root changed after confirmation.");
            var volumeLock = DeploymentPathSafety.Normalize(Path.Combine(Path.GetPathRoot(inetpub)!, ".gwd-content.lock"));
            locks.Add(new FileStream(volumeLock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));

            progress.Report((25, "Rechecking the confirmed configuration and physical inetpub tree..."));
            var current = await InspectAsync(ct);
            if (current.Fingerprint != approved.Fingerprint)
                throw new IOException("IIS configuration changed after confirmation. Review the new inventory and confirm again.");
            // Fail before configuration mutation on a protected or uninspectable
            // physical tree. Counts may change as the running IIS writes logs.
            var physical = IisInetpubCleanup.Inspect();
            if (!physical.Root.Equals(approvedPhysical.Root, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Inetpub root changed after confirmation.");
            runner.Report("[CLEAN IIS] Physical inventory: " + physical.Breakdown);
            if (current.Sites.Length == 0 && current.Pools.Length == 0 && physical.Pending == 0)
            {
                progress.Report((100, "Verified empty IIS and inetpub inventory."));
                return null;
            }

            var backup = "GWD-CLEAN-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
            progress.Report((45, "Creating IIS configuration backup: " + backup));
            var result = await runner.RunAsync(Path.Combine(IisRoot, "appcmd.exe"), "add backup \"" + backup + "\"",
                ct: ct, timeout: TimeSpan.FromMinutes(1));
            if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error))
                throw new IOException("IIS backup failed. Nothing was deleted. " + SecretRedactor.Redact(result.Error));
            var backupConfig = Path.Combine(IisRoot, "backup", backup, "applicationHost.config");
            if (!string.Equals(FileHash(backupConfig), approved.Fingerprint, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(FileHash(ConfigPath), approved.Fingerprint, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The backup or live configuration differs from the confirmed inventory. Nothing was deleted.");
            runner.Report("[CLEAN IIS] Verified configuration backup: " + backup);

            using var services = new IisCleanupServiceLease();
            Exception? failure = null;
            var configurationCleared = false;
            try
            {
                progress.Report((50, "Stopping W3SVC and WAS safely before removing configuration and physical files..."));
                await services.QuiesceAsync(ct);
                if (!string.Equals(FileHash(ConfigPath), approved.Fingerprint, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("IIS configuration changed while stopping services; nothing was deleted.");
                if (current.Sites.Length != 0 || current.Pools.Length != 0)
                {
                    progress.Report((60, $"Removing {current.Sites.Length} sites and {current.Pools.Length} pools in one IIS configuration commit..."));
                    var output = await RunScriptAsync("clear", approved.Fingerprint, CancellationToken.None);
                    if (output != "CONFIGURATION_COMMITTED")
                        throw new IOException("IIS configuration commit outcome was not confirmed.");
                }

                progress.Report((75, "Verifying all IIS sites and pools are gone before removing files..."));
                var remaining = await InspectAsync(CancellationToken.None);
                if (remaining.Sites.Length != 0 || remaining.Pools.Length != 0)
                    throw new IOException($"IIS is not empty: {remaining.Sites.Length} sites and {remaining.Pools.Length} pools remain.");
                configurationCleared = true;
                services.EnsureStopped();
                progress.Report((80, "Deleting physical contents inside " + inetpub));
                IisInetpubCleanup.Clear(approvedPhysical.Root, progress, services.EnsureStopped);
                services.EnsureStopped();
                var stoppedPhysical = IisInetpubCleanup.Inspect();
                if (stoppedPhysical.Pending != 0)
                    throw new IOException("Physical content remained while IIS was stopped: " + stoppedPhysical.Detail);
                runner.Report("[CLEAN IIS] Stopped-service physical verification: " + stoppedPhysical.Breakdown);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                progress.Report((98, "Restoring the original IIS service states..."));
                try { await services.RestoreAsync(); }
                catch (Exception ex)
                {
                    failure = failure is null ? ex : new IOException(failure.Message + " | " + ex.Message, new AggregateException(failure, ex));
                }
            }
            if (failure is not null)
                throw new IOException((configurationCleared ? "IIS configuration was cleared, but cleanup or service recovery did not fully verify. " :
                    "IIS cleanup did not verify the configuration removal. ") + "Configuration backup: " + backup +
                    ". Physical files already deleted cannot be restored from that backup. " + failure.Message, failure);

            // Restored services must not leave new physical contents unreported.
            var finalInventory = await InspectAsync(CancellationToken.None);
            var finalPhysical = IisInetpubCleanup.Inspect();
            if (finalInventory.Sites.Length != 0 || finalInventory.Pools.Length != 0 || finalPhysical.Pending != 0)
                throw new IOException($"IIS cleanup incomplete after service restoration: {finalInventory.Sites.Length} sites, {finalInventory.Pools.Length} pools, {finalPhysical.Files} files and {finalPhysical.Directories} non-standard directories remain or were recreated by services. {finalPhysical.Detail}. Configuration backup: {backup}");
            runner.Report("[CLEAN IIS] Final physical verification after service restoration: " + finalPhysical.Breakdown);
            progress.Report((100, "Verified: 0 websites, 0 application pools and no remaining inetpub content."));
            return backup;
        }
        finally
        {
            foreach (var handle in locks) handle.Dispose();
        }
    }

    private const string ConfigurationScript = """
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$root = Join-Path ([Environment]::SystemDirectory) 'inetsrv'
$config = Join-Path $root 'config\applicationHost.config'
$redirectFile = Join-Path $root 'config\redirection.config'
if (Test-Path -LiteralPath $redirectFile) {
    [xml]$redirect = [IO.File]::ReadAllText($redirectFile)
    $node = $redirect.SelectSingleNode('/configuration/configurationRedirection')
    if ($null -ne $node -and $node.GetAttribute('enabled') -eq 'true') { throw 'Shared IIS configuration is not eligible for local test-server cleanup.' }
}
Add-Type -Path (Join-Path $root 'Microsoft.Web.Administration.dll')
$hash = (Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
$manager = New-Object Microsoft.Web.Administration.ServerManager
try {
    $inspecting = $env:GWD_CLEAN_MODE -eq 'inventory'
    if ($inspecting) { $referencedPools = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase) }
    $sites = @(foreach ($site in $manager.Sites) {
        $bindings = @(foreach ($binding in $site.Bindings) { [string]($binding.Protocol + '/' + $binding.BindingInformation) })
        $applications = @(foreach ($app in $site.Applications) {
            if ($inspecting) { [void]$referencedPools.Add([string]$app.ApplicationPoolName) }
            $dirs = @(foreach ($dir in $app.VirtualDirectories) { [string]($dir.Path + ' => ' + $dir.PhysicalPath) })
            [string]($app.Path + ' | Pool: ' + $app.ApplicationPoolName + ' | ' + ($dirs -join '; '))
        })
        $record = [ordered]@{ Name = [string]$site.Name; Id = [long]$site.Id; Bindings = $bindings; Applications = $applications }
        if ($inspecting) {
            $rootApp = $site.Applications['/']
            $record['HasSingleRoot'] = $site.Applications.Count -eq 1 -and $null -ne $rootApp -and
                $rootApp.VirtualDirectories.Count -eq 1 -and $null -ne $rootApp.VirtualDirectories['/']
        }
        $record
    })
    $poolRuntimes = @{}
    $pools = @(foreach ($pool in $manager.ApplicationPools) {
        $name = [string]$pool.Name
        if ($env:GWD_CLEAN_MODE -eq 'inventory') {
            # MWA resolves inherited defaults. Preserve explicit "" (unmanaged) versus an unreadable property.
            try { $poolRuntimes[$name] = $pool.ManagedRuntimeVersion } catch { $poolRuntimes[$name] = $null }
        }
        $name
    })
    if ((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -cne $hash) { throw 'IIS configuration changed during inventory.' }
    if ($env:GWD_CLEAN_MODE -eq 'inventory') {
        $snapshot = [ordered]@{ Fingerprint = $hash; Sites = $sites; Pools = $pools }
        $snapshot['ReferencedPools'] = @($referencedPools | Sort-Object)
        $snapshot['PoolRuntimes'] = $poolRuntimes
        ConvertTo-Json -InputObject $snapshot -Depth 8 -Compress
    }
    elseif ($env:GWD_CLEAN_MODE -eq 'clear') {
        if ($hash -cne $env:GWD_CLEAN_EXPECTED) { throw 'IIS configuration changed after confirmation.' }
        # Remove only configuration objects, never physical paths or certificates.
        foreach ($site in @($manager.Sites)) { [void]$manager.Sites.Remove($site) }
        foreach ($pool in @($manager.ApplicationPools)) { [void]$manager.ApplicationPools.Remove($pool) }
        if ((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -cne $hash) { throw 'IIS configuration changed before commit.' }
        $manager.CommitChanges()
        'CONFIGURATION_COMMITTED'
    }
    else { throw 'Invalid IIS cleanup operation.' }
}
finally { $manager.Dispose() }
""";
}
