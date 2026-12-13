using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Configuration-only administration. Callers must hold the shared operation
// lease through confirmation revalidation and completion. Never deletes payloads.
internal sealed partial class IisUtilityManagementEngine
{
    private readonly CommandRunner runner;
    private readonly string appRoot;
    internal IisUtilityManagementEngine(CommandRunner runner, string appRoot)
    {
        this.runner = runner;
        this.appRoot = appRoot;
    }
    internal sealed record Snapshot(IisGlobalCleanup.Inventory Inventory, string RedirectionHash)
    {
        internal BindingTarget[] HttpBindings { get; } = HttpBindingTargets(Inventory);
        internal IisRuntimeActionPolicy RuntimeActions { get; } = new(Inventory);
        internal IReadOnlyDictionary<string, string?> PoolRuntimes { get; } =
            new Dictionary<string, string?>(Inventory.PoolRuntimes ?? [], StringComparer.OrdinalIgnoreCase);
    }
    internal sealed record SiteTarget(string Name, long Id);
    internal sealed record BindingTarget(string Site, long SiteId, string Protocol, string Information);
    internal static BindingTarget[] HttpBindingTargets(IisGlobalCleanup.Inventory inventory)
    {
        var result = new List<BindingTarget>();
        foreach (var site in inventory.Sites)
        {
            foreach (var raw in site.Bindings)
            {
                var separator = raw.IndexOf('/');
                if (separator < 0) throw new IOException($"Incomplete binding on website '{site.Name}'.");
                var protocol = raw[..separator].ToLowerInvariant();
                if (protocol is not ("http" or "https")) continue;
                var information = raw[(separator + 1)..];
                if (information.Length == 0) throw new IOException($"Empty {protocol} binding on website '{site.Name}'.");
                result.Add(new(site.Name, site.Id, protocol, information));
            }
        }
        return result.ToArray();
    }

    internal sealed record Change(string Action, string Site = "", long SiteId = 0, string Pool = "",
        string Root = "", string Ip = "*", int Port = 0, string Host = "", string Runtime = "",
        SiteTarget[]? Sites = null, string[]? Pools = null, BindingTarget[]? Bindings = null, string? ExpectedRuntime = null);

    internal static void RequireApprovedPoolRuntime(Snapshot snapshot, Change change)
    {
        if (change.ExpectedRuntime is null || !snapshot.Inventory.Pools.Contains(change.Pool, StringComparer.OrdinalIgnoreCase) ||
            !snapshot.PoolRuntimes.TryGetValue(change.Pool, out var observed) ||
            !string.Equals(observed, change.ExpectedRuntime, StringComparison.Ordinal))
            throw new IOException("The current application pool runtime is unverified. Refresh the inventory and review the change.");
        if (change.Runtime == observed) throw new IOException("The selected runtime is already configured.");
    }
    internal sealed record Backup(string Name, string Created, string Fingerprint)
    {
        internal bool CanPreview { get; init; } = true;
        internal string ScopeStatus { get; init; } = "Configuration scope read — preview required";
    }
    private static string IisRoot => Path.Combine(Environment.SystemDirectory, "inetsrv");
    private static string Config => Path.Combine(IisRoot, "config", "applicationHost.config");
    private static string Redirection => Path.Combine(IisRoot, "config", "redirection.config");
    private static string BackupRoot => Path.Combine(IisRoot, "backup");

    private static byte[] ReadConfig(string path)
    {
        DeploymentPathSafety.Normalize(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length is <= 0 or > 32 * 1024 * 1024) throw new IOException("IIS configuration size is not supported.");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new IOException("IIS configuration changed while reading.");
        return bytes;
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static string HashFile(string path) => Hash(ReadConfig(path));

    private static string LocalRedirectionHash()
    {
        var bytes = ReadConfig(Redirection);
        using var stream = new MemoryStream(bytes, writable: false);
        using var xml = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings
        { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 32 * 1024 * 1024 });
        var redirect = XDocument.Load(xml);
        // Reuse the strict local redirection proof, using an empty synthetic
        // collection only to isolate validation of the redirection document.
        var empty = XDocument.Parse("<configuration><system.applicationHost><sites/></system.applicationHost></configuration>");
        var failure = IisInventoryReader.LocalEmptyFailure("site", empty, redirect);
        if (failure is not null) throw new IOException(failure);
        return Hash(bytes);
    }

    internal async Task<Snapshot> CaptureAsync(CancellationToken ct)
    {
        var redirect = LocalRedirectionHash();
        var inventory = await new IisGlobalCleanup(runner, appRoot).InspectAsync(ct);
        var snapshot = new Snapshot(inventory, redirect);
        RequireCurrent(snapshot);
        return snapshot;
    }

    internal static void RequireCurrent(Snapshot approved)
    {
        if (LocalRedirectionHash() != approved.RedirectionHash || HashFile(Config) != approved.Inventory.Fingerprint)
            throw new IOException("IIS configuration changed since Scan. Refresh and review the operation again.");
    }

    internal string? PendingRecoveryDetails()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "GenericWeb.DeploymentManager", "TargetLocks");
        DeploymentPathSafety.Normalize(directory);
        if (!Directory.Exists(directory)) return null;
        var unresolved = Directory.EnumerateFileSystemEntries(directory, "*.unresolved", SearchOption.TopDirectoryOnly)
            .Take(21).ToArray();
        if (unresolved.Length == 0) return null;
        var details = unresolved.Take(20).Select(path => Path.GetFileName(path) + ": " +
            IisDeploymentAttempt.DescribeUnresolvedMarker(path, Path.Combine(appRoot, "IisAttempts")));
        return "Unresolved IIS deployment evidence exists. Select the owning project and open Project IIS Target Settings / Review previous deployment. Verified full redeployment may be needed. Do not delete markers manually.\r\n\r\n" +
            string.Join("\r\n", details) + (unresolved.Length > 20 ? "\r\nAdditional markers exist." : "");
    }

    private List<FileStream> AcquireTargetLocks(Snapshot snapshot, Change change)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "GenericWeb.DeploymentManager", "TargetLocks");
        DeploymentPathSafety.Normalize(directory);
        Directory.CreateDirectory(directory);
        var keys = snapshot.Inventory.Sites.Select(s => "site:" + s.Name)
            .Concat(snapshot.Inventory.Pools.Select(p => "pool:" + p))
            .Concat(string.IsNullOrWhiteSpace(change.Site) ? Array.Empty<string>() : new[] { "site:" + change.Site })
            .Concat(string.IsNullOrWhiteSpace(change.Pool) ? Array.Empty<string>() : new[] { "pool:" + change.Pool })
            .Concat((change.Sites ?? []).Select(s => "site:" + s.Name))
            .Concat((change.Pools ?? []).Select(p => "pool:" + p))
            .Select(s => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s.ToUpperInvariant()))))
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        var leases = new List<FileStream>();
        try
        {
            foreach (var key in keys)
                leases.Add(new FileStream(DeploymentPathSafety.Normalize(Path.Combine(directory, key + ".lock")),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
            // Do not change server configuration over unresolved deployment
            // evidence, even when the affected site was already removed.
            // A protective configuration-only backup is allowed; live mutations
            // and restore still require resolution of all relevant recovery evidence.
            if (change.Action != "backup" && PendingRecoveryDetails() is string recovery)
                throw new IOException(recovery);
            return leases;
        }
        catch { foreach (var lease in leases) lease.Dispose(); throw; }
    }

    private async Task<string> CreateBackupAsync(Snapshot snapshot, CancellationToken ct)
    {
        RequireCurrent(snapshot);
        var before = ReadSupportedLiveFiles();
        if (before["applicationHost.config"] != snapshot.Inventory.Fingerprint)
            throw new IOException("IIS configuration changed before backup.");
        var name = "GWD-UTIL-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var result = await runner.RunAsync(Path.Combine(IisRoot, "appcmd.exe"), "add backup \"" + name + "\"",
                ct: ct, timeout: TimeSpan.FromMinutes(1));
            if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
                result.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
                throw new IOException("Native IIS backup failed or is uncertain (exit " + result.ExitCode + "): " +
                    SecretRedactor.Redact(result.Error + " " + result.Output));
            var (included, unsupported) = ReadBackupScope(name);
            if (included.Any(x => !before.TryGetValue(x.Key, out var hash) || hash != x.Value))
                throw new IOException("An included configuration file differs from its pre-backup live fingerprint.");
            RequireCurrent(snapshot);
            if (Signature(ReadSupportedLiveFiles()) != Signature(before))
                throw new IOException("Live configuration changed during backup.");
            ct.ThrowIfCancellationRequested();
            var finalBackup = ReadBackupScope(name);
            if (Signature(finalBackup.Files) != Signature(included) ||
                !finalBackup.Unsupported.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(unsupported))
                throw new IOException("The new backup changed during verification.");
            runner.Report("[IIS UTILITY] Verified configuration backup: " + name +
                "; included and byte-verified: " + string.Join(", ", included.Keys) +
                "; not included: " + string.Join(", ", before.Keys.Except(included.Keys, StringComparer.OrdinalIgnoreCase)));
            if (unsupported.Length != 0)
                runner.Report("[IIS UTILITY] Backup retained; unsupported native entries prevent automated restore: " +
                    SecretRedactor.Redact(string.Join(", ", unsupported)));
            return name;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new IOException("IIS backup could not be verified. No management change authorized. Backup name (inspect any retained directory): " +
                name + ". " + SecretRedactor.Redact(ex.Message), ex);
        }
    }

    internal static Backup[] ListBackups()
    {
        DeploymentPathSafety.Normalize(BackupRoot);
        if (!Directory.Exists(BackupRoot)) return [];
        var directories = Directory.EnumerateDirectories(BackupRoot).Take(1001).ToArray();
        if (directories.Length > 1000)
            throw new IOException("IIS backup inventory exceeds the supported limit; archive old backups using IIS administration tools.");
        var result = new List<Backup>();
        foreach (var path in directories)
        {
            var name = Path.GetFileName(path);
            var created = "";
            var fingerprint = "";
            try
            {
                var safe = BackupDirectory(name);
                created = Directory.GetCreationTime(safe).ToString("yyyy-MM-dd HH:mm:ss");
                var (files, unsupported) = ReadBackupScope(name);
                fingerprint = files["applicationHost.config"];
                result.Add(new(name, created, fingerprint)
                {
                    CanPreview = unsupported.Length == 0,
                    ScopeStatus = unsupported.Length == 0
                        ? "Preview required: " + string.Join(", ", files.Keys)
                        : "Manual restore only — unsupported entries: " + SecretRedactor.Redact(string.Join(", ", unsupported))
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                NotSupportedException or System.Security.SecurityException)
            {
                // One broken, incomplete or unsupported backup must not hide
                // the other backups. It is never offered as a verified restore.
                result.Add(new(name, created, fingerprint)
                {
                    CanPreview = false,
                    ScopeStatus = "Unavailable — " + SecretRedactor.Redact(ex.Message)
                });
            }
        }
        return result.OrderByDescending(x => x.Created, StringComparer.Ordinal)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal async Task<string?> ExecuteAsync(Snapshot approved, Change change, CancellationToken ct)
    {
        RequireCurrent(approved);
        var leases = AcquireTargetLocks(approved, change);
        try
        {
            RequireCurrent(approved);
            ct.ThrowIfCancellationRequested();
            var configMutation = change.Action is "new-site" or "new-pool" or "edit-pool" or "delete-sites" or "delete-pools"
                or "add-binding" or "edit-binding" or "delete-bindings" or "edit-root";
            if (change.Action == "backup") return await CreateBackupAsync(approved, ct);
            if (change.Action == "new-site")
            {
                IisHostingContract.ValidateNewIdentity(change.Site, change.Pool, change.Port, change.Host);
                if (change.Runtime is not ("" or "v4.0")) throw new IOException("Unsupported managed runtime.");
                IisHostingPathPolicy.RequireDedicatedRoot(change.Root);
                DeploymentPathSafety.RequireExclusiveLocalTarget(change.Root);
                if (approved.Inventory.Sites.Any(x => x.Name.Equals(change.Site, StringComparison.OrdinalIgnoreCase)) ||
                    approved.Inventory.Pools.Any(x => x.Equals(change.Pool, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("The new site and pool names must both be unused.");
                if (Directory.Exists(change.Root) && Directory.EnumerateFileSystemEntries(change.Root).Any())
                    throw new IOException("A new empty site requires an empty dedicated folder.");
                await RequirePortAsync(change, true, ct);
            }
            else if (change.Action is "new-pool" or "edit-pool")
            {
                if (change.Action == "new-pool") IisHostingContract.ValidateNewIdentity("GwdNewSite", change.Pool, 80, "");
                else RequireApprovedPoolRuntime(approved, change);
                if (change.Runtime is not ("" or "v4.0")) throw new IOException("Unsupported managed runtime.");
            }
            else if (change.Action is "add-binding" or "edit-binding")
            {
                IisHostingContract.ValidateNewIdentity("GwdSite", "GwdPool", change.Port, change.Host);
                await RequirePortAsync(change, false, ct);
            }
            else if (change.Action == "edit-root")
            {
                IisHostingPathPolicy.RequireDedicatedRoot(change.Root);
                DeploymentPathSafety.RequireExclusiveLocalTarget(change.Root);
                if (!Directory.Exists(change.Root)) throw new IOException("Select an existing dedicated physical directory.");
            }
            string? backup = null;
            if (configMutation) backup = await CreateBackupAsync(approved, ct);
            RequireCurrent(approved);
            ct.ThrowIfCancellationRequested();
            try
            {
                if (change.Action == "new-site")
                {
                    var path = DeploymentPathSafety.RequireExclusiveLocalTarget(change.Root);
                    Directory.CreateDirectory(path);
                    IisHostingPathPolicy.RequireDedicatedRoot(path);
                    var plan = new DeploymentService.InitialIisTargetPlan(change.Site, change.Pool, path, change.Port, change.Host,
                        change.Runtime == "v4.0" ? TechnologyBuildStrategy.ClassicMsBuild : TechnologyBuildStrategy.DotNetPublish,
                        0, change.Runtime, change.Ip, "Anonymous");
                    var id = await DeploymentService.RunInitialIisConfigurationAsync(runner, plan, "create", 0,
                        CancellationToken.None, approved.Inventory.Fingerprint, approved.RedirectionHash);
                    await DeploymentService.RunInitialIisConfigurationAsync(runner, plan, "verify-disabled", id, CancellationToken.None);
                    var safety = new IisSafety((args, token) => runner.RunIisInventoryAsync(Path.Combine(IisRoot, "appcmd.exe"), args, token), runner.Report);
                    if (await safety.ValidateAsync(change.Site, change.Pool, CancellationToken.None) != ("Stopped", "Stopped"))
                        throw new IOException("New site/pool not verified stopped.");
                }
                else
                {
                    // HTTP.sys certificate mappings may be shared or external.
                    // Ordinary HTTP CRUD must not accidentally remove those mappings.
                    var tlsRemoval = await PrepareTlsRemovalAsync(approved, change, ct);
                    await RunChangeAsync(approved, change, tlsRemoval);
                    if (tlsRemoval is not null) await VerifyTlsRemovalAsync(tlsRemoval);
                }
            }
            catch (Exception ex)
            {
                throw new IOException("IIS operation did not verify; refresh live inventory before retrying. " +
                    (backup is null ? "" : "Configuration backup: " + backup + ". ") + SecretRedactor.Redact(ex.Message), ex);
            }
            ReportVerifiedOperation("[IIS UTILITY] Verified " + change.Action + (backup is null ? "" : "; configuration backup " + backup));
            return backup;
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    // Reporting happens only after the operation's verification has succeeded.
    private void ReportVerifiedOperation(string message)
    {
        try { runner.Report(message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            InternalDiagnostics.Record(ex, "IIS utility verified operation log");
        }
    }

    private async Task RequirePortAsync(Change change, bool requireUnused, CancellationToken ct)
    {
        var profile = new DeploymentProfile { TargetMode = "Local Server", SiteName = change.Site,
            HttpPort = change.Port, HostHeader = change.Host, IisBindingIp = change.Ip };
        if (IisEndpoint.BindingIp(profile) != change.Ip) throw new IOException("Binding IP must be normalized.");
        _ = IisEndpoint.LocalHost(profile);
        var result = await new IisPortSafety(runner).InspectAsync(profile, ct);
        if (result.BlocksDeployment || (requireUnused && ((result.Potential && !result.ReservationOnly) ||
            IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x => x.Port == change.Port))))
            throw new IOException(result.Detail);
    }

    private async Task RunChangeAsync(Snapshot approved, Change change, TlsRemoval? tlsRemoval)
    {
        var environment = new Dictionary<string, string?>
        {
            ["GWD_IIS_UTIL_REQUEST"] = JsonSerializer.Serialize(change),
            ["GWD_IIS_UTIL_HASH"] = approved.Inventory.Fingerprint,
            ["GWD_IIS_UTIL_REDIRECT"] = approved.RedirectionHash,
            ["GWD_IIS_UTIL_SSL_HASH"] = tlsRemoval is null ? "" : Hash(Encoding.UTF8.GetBytes(tlsRemoval.Before.Raw))
        };
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var result = await runner.RunAsync(shell, "-NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)), ct: CancellationToken.None,
            timeout: TimeSpan.FromMinutes(2), environment: environment);
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) || result.Output.Trim() != "IIS_UTILITY_VERIFIED")
            throw new IOException("IIS management command failed or its result was uncertain: " + SecretRedactor.Redact(result.Error));
    }

    private const string Script = """
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$r = ConvertFrom-Json -InputObject $env:GWD_IIS_UTIL_REQUEST
$base = Join-Path ([Environment]::SystemDirectory) 'inetsrv'
$config = Join-Path $base 'config\applicationHost.config'
$redirect = Join-Path $base 'config\redirection.config'
function AssertSnapshot {
    if ((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -cne $env:GWD_IIS_UTIL_HASH -or
        (Get-FileHash -LiteralPath $redirect -Algorithm SHA256).Hash -cne $env:GWD_IIS_UTIL_REDIRECT) { throw 'IIS configuration changed after approval.' }
}
function AssertSslInventory([string]$expected) {
    if (-not $expected) { throw 'TLS approval is missing.' }
    $lines = @(& (Join-Path ([Environment]::SystemDirectory) 'netsh.exe') http show sslcert 2>&1)
    if ($LASTEXITCODE -ne 0 -or @($lines | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] }).Count -ne 0) { throw 'HTTP.sys SSL inventory is unavailable.' }
    $raw = ($lines -join [char]10).Trim()
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $actual = ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($raw)))).Replace('-','') }
    finally { $sha.Dispose() }
    if ($actual -cne $expected) { throw 'HTTP.sys SSL inventory changed after approval.' }
}
function RequireSimpleTlsRemoval($binding) {
    if ($binding.Protocol -eq 'https' -and (-not $env:GWD_IIS_UTIL_SSL_HASH -or [int]$binding.SslFlags -notin @(0,1))) {
        throw 'HTTPS removal requires a verified exclusive ordinary SSL mapping.'
    }
}
function RequireSite($manager, [string]$name, [long]$id) {
    $s = $manager.Sites[$name]
    if ($null -eq $s -or $s.Id -ne $id) { throw 'Website identity changed. Scan again.' }
    return $s
}
function RequirePool($manager, [string]$name) {
    $p = $manager.ApplicationPools[$name]
    if ($null -eq $p) { throw 'Application pool no longer exists.' }
    return $p
}
function RequireUnusedPool($manager, [string]$name) {
    foreach ($s in $manager.Sites) { foreach ($app in $s.Applications) {
        if ($app.ApplicationPoolName -ieq $name) { throw 'Pool is still referenced by an IIS application.' }
    }}
}
function RequireBinding($manager, $target) {
    $site = RequireSite $manager $target.Site $target.SiteId
    $matches = @($site.Bindings | Where-Object { $_.Protocol -ieq $target.Protocol -and $_.BindingInformation -ieq $target.Information })
    if ($matches.Count -ne 1) { throw 'Binding identity changed. Scan again.' }
    return $matches[0]
}
function FullPath([string]$p) { return [IO.Path]::GetFullPath([Environment]::ExpandEnvironmentVariables($p)).TrimEnd('\') }
function Overlaps([string]$a,[string]$b) { return $a -ieq $b -or $a.StartsWith($b+'\',[StringComparison]::OrdinalIgnoreCase) -or $b.StartsWith($a+'\',[StringComparison]::OrdinalIgnoreCase) }
function BindingText { return [string]$r.Ip + ':' + [string]$r.Port + ':' + [string]$r.Host }
function RequireNoBindingConflict($manager, $old) {
    foreach ($s in $manager.Sites) { foreach ($b in $s.Bindings) {
        if ($b.Protocol -notin @('http','https')) { continue }
        if ($null -ne $old -and $s.Id -eq $r.SiteId -and $b.Protocol -ieq $old.Protocol -and $b.BindingInformation -ieq $old.BindingInformation) { continue }
        if ($b.BindingInformation -notmatch '^(?<ip>\[[^\]]+\]|[^:]*):(?<port>\d+):(?<host>.*)$') { throw 'Unrecognized HTTP binding.' }
        $bip = $Matches.ip; $bport = [int]$Matches.port; $bhost = $Matches.host
        $wild = @('', '*', '0.0.0.0', '[::]')
        if ($bport -eq $r.Port -and ($bip -in $wild -or $r.Ip -in $wild -or $bip -ieq $r.Ip) -and
            ($b.Protocol -eq 'https' -or -not $bhost -or -not $r.Host -or $bhost -ieq $r.Host)) { throw 'New HTTP binding overlaps an existing binding.' }
    }}
}
Add-Type -Path (Join-Path $base 'Microsoft.Web.Administration.dll')
AssertSnapshot
$m = New-Object Microsoft.Web.Administration.ServerManager
try {
    $configChange = $true
    if ($env:GWD_IIS_UTIL_SSL_HASH) { AssertSslInventory $env:GWD_IIS_UTIL_SSL_HASH }
    switch ($r.Action) {
        'new-pool' {
            if ($null -ne $m.ApplicationPools[$r.Pool]) { throw 'Pool already exists.' }
            $p = $m.ApplicationPools.Add([string]$r.Pool)
            $p.ManagedRuntimeVersion = [string]$r.Runtime
            $p.ManagedPipelineMode = [Microsoft.Web.Administration.ManagedPipelineMode]::Integrated
            $p.Enable32BitAppOnWin64 = $false
            $p.ProcessModel.IdentityType = [Microsoft.Web.Administration.ProcessModelIdentityType]::ApplicationPoolIdentity
            $p.AutoStart = $false
        }
        'edit-pool' {
            $p = RequirePool $m $r.Pool
            RequireUnusedPool $m $r.Pool
            if ([string]$p.State -ne 'Stopped') { throw 'Stop unused pool before editing runtime.' }
            $currentRuntime = $p.ManagedRuntimeVersion
            if ($null -eq $currentRuntime -or $null -eq $r.ExpectedRuntime -or $currentRuntime -cne $r.ExpectedRuntime) {
                throw 'Application pool runtime changed since review. Refresh the inventory.'
            }
            $p.ManagedRuntimeVersion = [string]$r.Runtime
        }
        'delete-sites' {
            if (@($r.Sites).Count -eq 0) { throw 'No site selected.' }
            foreach ($target in $r.Sites) {
                $site = RequireSite $m $target.Name $target.Id
                if ([string]$site.State -ne 'Stopped') { throw 'Stop selected websites before deleting them.' }
                foreach ($binding in $site.Bindings) { RequireSimpleTlsRemoval $binding }
            }
            foreach ($target in $r.Sites) { [void]$m.Sites.Remove((RequireSite $m $target.Name $target.Id)) }
        }
        'delete-pools' {
            if (@($r.Pools).Count -eq 0) { throw 'No pool selected.' }
            foreach ($name in $r.Pools) {
                $pool = RequirePool $m $name
                RequireUnusedPool $m $name
                if ([string]$pool.State -ne 'Stopped') { throw 'Stop selected unused pools before deleting them.' }
            }
            foreach ($name in $r.Pools) { [void]$m.ApplicationPools.Remove((RequirePool $m $name)) }
        }
        'add-binding' {
            $site = RequireSite $m $r.Site $r.SiteId
            RequireNoBindingConflict $m $null
            [void]$site.Bindings.Add((BindingText), 'http')
        }
        'edit-binding' {
            $site = RequireSite $m $r.Site $r.SiteId
            if (@($r.Bindings).Count -ne 1 -or $r.Bindings[0].Protocol -ne 'http' -or $r.Bindings[0].SiteId -ne $r.SiteId) { throw 'Select exactly one HTTP binding.' }
            $old = RequireBinding $m $r.Bindings[0]
            RequireNoBindingConflict $m $old
            [void]$site.Bindings.Remove($old)
            [void]$site.Bindings.Add((BindingText), 'http')
        }
        'delete-bindings' {
            if (@($r.Bindings).Count -eq 0) { throw 'No binding selected.' }
            foreach ($target in $r.Bindings) { RequireSimpleTlsRemoval (RequireBinding $m $target) }
            foreach ($target in $r.Bindings) {
                $site = RequireSite $m $target.Site $target.SiteId
                [void]$site.Bindings.Remove((RequireBinding $m $target))
            }
        }
        'edit-root' {
            $site = RequireSite $m $r.Site $r.SiteId
            if ([string]$site.State -ne 'Stopped' -or $site.Applications.Count -ne 1 -or $site.Applications['/'].VirtualDirectories.Count -ne 1) { throw 'Stop the single-root website before changing its physical path.' }
            $path = FullPath $r.Root
            if (-not [IO.Directory]::Exists($path)) { throw 'New physical directory is missing.' }
            foreach ($other in $m.Sites) {
                if ($other.Id -eq $site.Id) { continue }
                foreach ($app in $other.Applications) { foreach ($vd in $app.VirtualDirectories) {
                    if (Overlaps $path (FullPath $vd.PhysicalPath)) { throw 'Physical path overlaps another website.' }
                }}
            }
            $site.Applications['/'].VirtualDirectories['/'].PhysicalPath = $path
        }
        { $_ -in @('start-site','stop-site','restart-site','start-pool','stop-pool','recycle-pool') } {
            $configChange = $false
            if ($r.Action.EndsWith('-site')) { $object = RequireSite $m $r.Site $r.SiteId } else { $object = RequirePool $m $r.Pool }
            if ([string]$object.State -notin @('Started','Stopped')) { throw 'IIS runtime state is transitional or unknown.' }
            AssertSnapshot
            if ($r.Action.StartsWith('restart')) {
                if ([string]$object.State -ne 'Started') { throw 'Restart requires a started website.' }
                [void]$object.Stop()
                for ($i=0; $i -lt 30 -and [string]$object.State -ne 'Stopped'; $i++) { Start-Sleep -Milliseconds 500 }
                if ([string]$object.State -ne 'Stopped') { throw 'Website stop not verified.' }
                [void]$object.Start()
            } elseif ($r.Action.StartsWith('recycle')) {
                if ([string]$object.State -ne 'Started') { throw 'Recycle requires a started pool.' }
                [void]$object.Recycle()
            } elseif ($r.Action.StartsWith('start')) {
                if ([string]$object.State -ne 'Started') { [void]$object.Start() }
            } elseif ([string]$object.State -ne 'Stopped') { [void]$object.Stop() }
        }
        default { throw 'Unsupported IIS management action.' }
    }
    if ($configChange) { AssertSnapshot; $m.CommitChanges() }
} finally { $m.Dispose() }

# Reopen configuration for independent postcondition verification.
if ($configChange) {
    $v = New-Object Microsoft.Web.Administration.ServerManager
    try {
        switch ($r.Action) {
            { $_ -in @('new-pool','edit-pool') } {
                $p = RequirePool $v $r.Pool
                $verifiedRuntime = $p.ManagedRuntimeVersion
                if ($null -eq $verifiedRuntime -or $verifiedRuntime -cne [string]$r.Runtime) { throw 'Pool runtime verification failed.' }
                if ($r.Action -eq 'new-pool' -and ($p.AutoStart -or [string]$p.State -ne 'Stopped' -or [string]$p.ProcessModel.IdentityType -ne 'ApplicationPoolIdentity')) { throw 'New pool verification failed.' }
            }
            'delete-sites' { foreach ($target in $r.Sites) { if ($null -ne $v.Sites[$target.Name]) { throw 'Site deletion not verified.' } } }
            'delete-pools' { foreach ($name in $r.Pools) { if ($null -ne $v.ApplicationPools[$name]) { throw 'Pool deletion not verified.' } } }
            { $_ -in @('add-binding','edit-binding') } {
                $s = RequireSite $v $r.Site $r.SiteId
                if (@($s.Bindings | Where-Object { $_.Protocol -eq 'http' -and $_.BindingInformation -ieq (BindingText) }).Count -ne 1) { throw 'New binding verification failed.' }
                if ($r.Action -eq 'edit-binding' -and $r.Bindings[0].Information -ine (BindingText) -and @($s.Bindings | Where-Object { $_.Protocol -eq 'http' -and $_.BindingInformation -ieq $r.Bindings[0].Information }).Count -ne 0) { throw 'Old binding remains.' }
            }
            'delete-bindings' {
                foreach ($target in $r.Bindings) {
                    $s = RequireSite $v $target.Site $target.SiteId
                    if (@($s.Bindings | Where-Object { $_.Protocol -ieq $target.Protocol -and $_.BindingInformation -ieq $target.Information }).Count -ne 0) { throw 'Binding deletion not verified.' }
                }
            }
            'edit-root' {
                $s = RequireSite $v $r.Site $r.SiteId
                if ((FullPath $s.Applications['/'].VirtualDirectories['/'].PhysicalPath) -ine (FullPath $r.Root)) { throw 'Physical path verification failed.' }
            }
        }
    } finally { $v.Dispose() }
} else {
    $desired = if ($r.Action.StartsWith('stop')) { 'Stopped' } else { 'Started' }
    $verified = $false
    for ($i=0; $i -lt 30; $i++) {
        $v = New-Object Microsoft.Web.Administration.ServerManager
        try {
            if ($r.Action.EndsWith('-site')) { $object = RequireSite $v $r.Site $r.SiteId } else { $object = RequirePool $v $r.Pool }
            if ([string]$object.State -eq $desired) { $verified = $true; break }
        } finally { $v.Dispose() }
        Start-Sleep -Milliseconds 500
    }
    if (-not $verified) { throw 'IIS state transition did not verify.' }
    AssertSnapshot
}
'IIS_UTILITY_VERIFIED'
""";
}
