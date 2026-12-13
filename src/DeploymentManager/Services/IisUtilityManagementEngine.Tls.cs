using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

internal sealed partial class IisUtilityManagementEngine
{
    internal sealed record CertificateChoice(string Store, string Thumbprint, string Subject, DateTime Expires)
    {
        public override string ToString() => $"{Store} | {Subject} | {Expires:yyyy-MM-dd} | {Thumbprint}";
    }

    internal static CertificateChoice[] ListCertificates()
    {
        var choices = new List<CertificateChoice>();
        foreach (var name in new[] { "My", "WebHosting" })
        {
            using var store = new X509Store(name, StoreLocation.LocalMachine);
            try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); }
            catch (System.Security.Cryptography.CryptographicException) when (name == "WebHosting") { continue; }
            foreach (var certificate in store.Certificates)
            {
                using (certificate)
                {
                    if (!UsableServerCertificate(certificate)) continue;
                    choices.Add(new(name, certificate.Thumbprint, certificate.Subject, certificate.NotAfter));
                }
            }
        }
        return choices.OrderBy(x => x.Subject, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Thumbprint).ToArray();
    }

    private static bool UsableServerCertificate(X509Certificate2 certificate)
    {
        var now = DateTime.Now;
        if (!certificate.HasPrivateKey || certificate.NotBefore > now || certificate.NotAfter <= now) return false;
        var eku = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().ToArray();
        return eku.Length == 0 || (eku.Length == 1 && eku[0].EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>()
            .Any(oid => oid.Value is "1.3.6.1.5.5.7.3.1" or "2.5.29.37.0"));
    }

    private static void RequireCertificate(CertificateChoice choice, string host)
    {
        if (choice.Store is not ("My" or "WebHosting") || !Regex.IsMatch(choice.Thumbprint, @"\A[0-9A-Fa-f]{40}\z"))
            throw new IOException("Select a certificate in the local machine My or WebHosting store.");
        using var store = new X509Store(choice.Store, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var matches = store.Certificates.Find(X509FindType.FindByThumbprint, choice.Thumbprint, validOnly: false);
        try
        {
            if (matches.Count != 1 || !UsableServerCertificate(matches[0]))
                throw new IOException("Selected certificate is missing, expired, lacks a private key, or is not for server authentication.");
            if (!string.IsNullOrEmpty(host) && !matches[0].MatchesHostname(host))
                throw new IOException("Selected certificate does not match the requested DNS host.");
        }
        finally { foreach (var certificate in matches) certificate.Dispose(); }
    }

    // HTTP.sys is separate from applicationHost.config. Recognize the standard
    // English netsh inventory explicitly; reject unknown/CCS layouts rather than
    // assuming they describe an empty endpoint. Never execute its output.
    private async Task<string> ReadSslRawAsync(CancellationToken ct)
    {
        var result = await runner.RunAsync(Path.Combine(Environment.SystemDirectory, "netsh.exe"), "http show sslcert",
            ct: ct, timeout: TimeSpan.FromSeconds(20));
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
            result.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
            throw new IOException("HTTP.sys SSL inventory is unavailable.");
        return result.Output.Replace("\r\n", "\n").Trim();
    }

    internal sealed record TlsPlan(string Site, long SiteId, string Information, string Ip, int Port, string Host, int Flags,
        CertificateChoice Certificate, bool Replace, string PriorThumbprint, string PriorStore, string SslRaw);
    private static (string Kind, string Endpoint) SslKey(string ip, int port, string host, int flags) =>
        flags == 1 ? ("hostname:port", host + ":" + port) : ("ip:port", (ip == "*" ? "0.0.0.0" : ip) + ":" + port);

    internal async Task<TlsPlan> PreviewTlsAsync(Snapshot approved, SiteTarget site, string ip, int port, string host,
        int flags, CertificateChoice certificate, BindingTarget? old, CancellationToken ct)
    {
        RequireCurrent(approved);
        IisHostingContract.ValidateNewIdentity("GwdSite", "GwdPool", port, host);
        if (flags is not (0 or 1) || (flags == 1 && (ip != "*" || string.IsNullOrWhiteSpace(host))) ||
            (flags == 0 && host.Length != 0) ||
            (ip != "*" && (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.ToString() != ip)))
            throw new IOException("Supported TLS mode: dedicated IPv4/all-addresses IP:port (no host), or SNI DNS hostname on all addresses.");
        var profile = new DeploymentProfile { IisBindingIp = ip, TargetMode = "Local Server" };
        _ = IisEndpoint.LocalHost(profile);
        RequireCertificate(certificate, host);
        var chosen = approved.Inventory.Sites.SingleOrDefault(x => x.Id == site.Id && x.Name == site.Name)
            ?? throw new IOException("Selected IIS site changed.");
        var information = ip + ":" + port + ":" + host;
        var all = IisPortSafety.ParseBindingRows(approved.Inventory.Sites.Select(s => (s.Name, "Unknown", string.Join(",", s.Bindings))));
        var onPort = all.Where(x => x.Port == port).ToArray();
        if (old is not null)
        {
            if (old.Site != site.Name || old.SiteId != site.Id || old.Protocol != "https" || old.Information != information ||
                onPort.Length != 1 || onPort[0].Site != site.Name || onPort[0].Protocol != "https" ||
                !chosen.Bindings.Contains("https/" + information, StringComparer.OrdinalIgnoreCase))
                throw new IOException("Only certificate replacement on an unchanged, exclusive HTTPS port is supported.");
        }
        else
        {
            if (onPort.Length != 0) throw new IOException("HTTPS creation requires an unused dedicated port, including other HTTP(S) sites.");
            await RequirePortAsync(new Change("add-binding", Site: site.Name, Ip: ip, Port: port, Host: host), true, ct);
        }

        var ssl = IisHttpSslInventory.Parse(await ReadSslRawAsync(ct));
        var entries = ssl.Entries.Where(x => x.Port == port).ToArray();
        var key = SslKey(ip, port, host, flags);
        if (old is null && entries.Length != 0) throw new IOException("HTTP.sys already has a certificate mapping on this port.");
        if (old is not null && (entries.Length != 1 || !entries[0].IisOwned || entries[0].Kind != key.Kind ||
            !entries[0].Endpoint.Equals(key.Endpoint, StringComparison.OrdinalIgnoreCase) ||
            !entries[0].Store.Equals(certificate.Store, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Existing HTTPS mapping is shared, unsupported, or uses another store; no certificate replacement authorized.");
        RequireCurrent(approved);
        return new(site.Name, site.Id, information, ip, port, host, flags, certificate, old is not null,
            old is null ? "" : entries[0].Thumbprint, old is null ? "" : entries[0].Store, ssl.Raw);
    }

    internal async Task<string> ExecuteTlsAsync(Snapshot approved, TlsPlan plan, CancellationToken ct)
    {
        var leases = AcquireTargetLocks(approved, new Change("tls", Site: plan.Site));
        try
        {
            async Task Recheck()
            {
                var current = await PreviewTlsAsync(approved, new SiteTarget(plan.Site, plan.SiteId), plan.Ip, plan.Port, plan.Host,
                    plan.Flags, plan.Certificate, plan.Replace ? new BindingTarget(plan.Site, plan.SiteId, "https", plan.Information) : null, ct);
                if (current != plan) throw new IOException("TLS selection or HTTP.sys mappings changed after confirmation.");
            }
            await Recheck();
            var backup = await CreateBackupAsync(approved, ct);
            await Recheck();
            ct.ThrowIfCancellationRequested();
            try
            {
                var environment = new Dictionary<string, string?>
                {
                    ["GWD_TLS_REQUEST"] = JsonSerializer.Serialize(plan with { SslRaw = "" }),
                    ["GWD_TLS_CONFIG"] = approved.Inventory.Fingerprint,
                    ["GWD_TLS_REDIRECT"] = approved.RedirectionHash,
                    ["GWD_TLS_SSL_HASH"] = Hash(Encoding.UTF8.GetBytes(plan.SslRaw))
                };
                var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                var result = await runner.RunAsync(shell, "-NoProfile -NonInteractive -EncodedCommand " +
                    Convert.ToBase64String(Encoding.Unicode.GetBytes(TlsScript)), ct: CancellationToken.None,
                    timeout: TimeSpan.FromMinutes(2), environment: environment);
                if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) || result.Output.Trim() != "IIS_TLS_VERIFIED")
                    throw new IOException("IIS binding/certificate change did not verify.");
                var before = IisHttpSslInventory.Parse(plan.SslRaw);
                var after = IisHttpSslInventory.Parse(await ReadSslRawAsync(CancellationToken.None));
                var key = SslKey(plan.Ip, plan.Port, plan.Host, plan.Flags);
                var selected = after.Entries.Where(x => x.Port == plan.Port).ToArray();
                if (selected.Length != 1 || !selected[0].IisOwned || selected[0].Kind != key.Kind ||
                    !selected[0].Endpoint.Equals(key.Endpoint, StringComparison.OrdinalIgnoreCase) ||
                    !selected[0].Thumbprint.Equals(plan.Certificate.Thumbprint, StringComparison.OrdinalIgnoreCase) ||
                    !selected[0].Store.Equals(plan.Certificate.Store, StringComparison.OrdinalIgnoreCase) ||
                    !before.Entries.Where(x => x.Port != plan.Port).Select(x => x.Raw).ToHashSet(StringComparer.Ordinal)
                        .SetEquals(after.Entries.Where(x => x.Port != plan.Port).Select(x => x.Raw)))
                    throw new IOException("HTTP.sys mapping or unrelated SSL mappings differ from the approved change.");
                if (plan.Replace)
                {
                    // Certificate renewal must not change unrelated HTTP.sys
                    // client-certificate policies or application ownership.
                    var old = before.Entries.Single(x => x.Port == plan.Port);
                    if (!string.Equals(old.Raw.Replace(old.Thumbprint, plan.Certificate.Thumbprint, StringComparison.OrdinalIgnoreCase),
                        selected[0].Raw, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("HTTP.sys policy changed during certificate replacement.");
                }
            }
            catch (Exception ex)
            {
                throw new IOException("TLS change not verified; inspect IIS and HTTP.sys before retrying. Configuration backup: " + backup +
                    " (does not include SSL mappings or private keys). " + SecretRedactor.Redact(ex.Message), ex);
            }
            ReportVerifiedOperation("[IIS UTILITY] IIS and HTTP.sys HTTPS mapping verified; configuration backup: " + backup +
                ". Certificate trust and live TLS handshake are not verified.");
            return backup;
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    // Existing binding/site deletion is allowed only if its HTTPS mapping
    // is an exclusive, understood endpoint. No direct netsh delete command.
    private sealed record TlsRemoval(SslInventory Before, int[] Ports);
    private async Task<TlsRemoval?> PrepareTlsRemovalAsync(Snapshot approved, Change change, CancellationToken ct)
    {
        if (change.Action is not ("delete-sites" or "delete-bindings")) return null;
        var all = IisPortSafety.ParseBindingRows(approved.Inventory.Sites.Select(s => (s.Name, "Unknown", string.Join(",", s.Bindings))));
        var requested = change.Bindings ?? [];
        var selected = all.Where(x => x.Protocol == "https" && (change.Action == "delete-sites"
            ? (change.Sites ?? []).Any(s => s.Name.Equals(x.Site, StringComparison.OrdinalIgnoreCase))
            : requested.Any(b => b.Protocol.Equals("https", StringComparison.OrdinalIgnoreCase) &&
                b.Site.Equals(x.Site, StringComparison.OrdinalIgnoreCase) &&
                b.Information.Equals(x.Ip + ":" + x.Port + ":" + x.Host, StringComparison.OrdinalIgnoreCase)))).ToArray();
        if (change.Action == "delete-bindings" && selected.Length != requested.Count(x => x.Protocol.Equals("https", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Selected HTTPS binding identity could not be established exactly.");
        if (selected.Length == 0) return null;
        var ssl = IisHttpSslInventory.Parse(await ReadSslRawAsync(ct));
        foreach (var item in selected)
        {
            var mappings = ssl.Entries.Where(x => x.Port == item.Port).ToArray();
            if (all.Count(x => x.Port == item.Port) != 1 || mappings.Length != 1 || !mappings[0].IisOwned ||
                !(mappings[0].Kind == "ip:port" && item.Host.Length == 0 &&
                    mappings[0].Endpoint.Equals((item.Ip == "*" ? "0.0.0.0" : item.Ip) + ":" + item.Port, StringComparison.OrdinalIgnoreCase) ||
                  mappings[0].Kind == "hostname:port" && item.Host.Length != 0 &&
                    mappings[0].Endpoint.Equals(item.Host + ":" + item.Port, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Selected HTTPS binding may share an SSL endpoint; use explicit advanced IIS certificate management.");
        }
        RequireCurrent(approved);
        return new(ssl, selected.Select(x => x.Port).Distinct().ToArray());
    }

    private async Task VerifyTlsRemovalAsync(TlsRemoval removal)
    {
        var after = IisHttpSslInventory.Parse(await ReadSslRawAsync(CancellationToken.None));
        if (!removal.Before.Entries.Where(x => !removal.Ports.Contains(x.Port)).Select(x => x.Raw).ToHashSet(StringComparer.Ordinal)
                .SetEquals(after.Entries.Where(x => !removal.Ports.Contains(x.Port)).Select(x => x.Raw)))
            throw new IOException("Unrelated HTTP.sys certificate mappings changed.");
        if (after.Entries.Any(x => removal.Ports.Contains(x.Port)))
            throw new IOException("IIS deletion verified, but a residual HTTP.sys SSL mapping remains. Review the SSL endpoint; it was not forcibly deleted.");
    }

    private const string TlsScript = """
$ErrorActionPreference = 'Stop'
$r = ConvertFrom-Json -InputObject $env:GWD_TLS_REQUEST
$base = Join-Path ([Environment]::SystemDirectory) 'inetsrv'
function AssertSnapshot {
    if ((Get-FileHash -LiteralPath (Join-Path $base 'config\applicationHost.config') -Algorithm SHA256).Hash -cne $env:GWD_TLS_CONFIG -or
        (Get-FileHash -LiteralPath (Join-Path $base 'config\redirection.config') -Algorithm SHA256).Hash -cne $env:GWD_TLS_REDIRECT) {
        throw 'IIS configuration changed after approval.'
    }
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
Add-Type -Path (Join-Path $base 'Microsoft.Web.Administration.dll')
function RequireSite($manager) {
    $s = $manager.Sites[$r.Site]
    if ($null -eq $s -or $s.Id -ne $r.SiteId) { throw 'Site identity changed.' }
    return $s
}
function Hex($bytes) { if ($null -eq $bytes) { return '' }; return ([BitConverter]::ToString($bytes)).Replace('-','') }
$cert = Get-Item -LiteralPath ('Cert:\LocalMachine\' + [string]$r.Certificate.Store + '\' + [string]$r.Certificate.Thumbprint)
if (-not $cert.HasPrivateKey -or $cert.NotAfter -le (Get-Date) -or $cert.NotBefore -gt (Get-Date)) { throw 'Certificate unavailable or invalid.' }
AssertSnapshot
$m = New-Object Microsoft.Web.Administration.ServerManager
try {
    $s = RequireSite $m
    $onPort = @(foreach ($site in $m.Sites) { foreach ($b in $site.Bindings) {
        if ($b.Protocol -notin @('http','https')) { continue }
        if ($b.BindingInformation -notmatch '^(?<ip>\[[^\]]+\]|[^:]*):(?<port>\d+):(?<host>.*)$') { throw 'Unrecognized HTTP binding.' }
        if ([int]$Matches.port -eq [int]$r.Port) { $b }
    }})
    AssertSnapshot
    AssertSslInventory $env:GWD_TLS_SSL_HASH
    if ($r.Replace) {
        if ($onPort.Count -ne 1) { throw 'TLS port is no longer exclusive.' }
        $b = @($s.Bindings | Where-Object { $_.Protocol -eq 'https' -and $_.BindingInformation -ieq $r.Information })
        if ($b.Count -ne 1 -or [int]$b[0].SslFlags -ne [int]$r.Flags -or
            (Hex $b[0].CertificateHash) -ine $r.PriorThumbprint -or $b[0].CertificateStoreName -ine $r.PriorStore -or
            $r.PriorStore -ine $r.Certificate.Store) { throw 'Existing HTTPS mapping changed or is unsupported.' }
        $b[0].CertificateHash = $cert.GetCertHash()
    } else {
        if ($onPort.Count -ne 0) { throw 'TLS port is no longer free.' }
        [void]$s.Bindings.Add([string]$r.Information, [byte[]]$cert.GetCertHash(), [string]$r.Certificate.Store, [Microsoft.Web.Administration.SslFlags][int]$r.Flags)
    }
    AssertSnapshot
    $m.CommitChanges()
} finally { $m.Dispose() }
$v = New-Object Microsoft.Web.Administration.ServerManager
try {
    $s = RequireSite $v
    $b = @($s.Bindings | Where-Object { $_.Protocol -eq 'https' -and $_.BindingInformation -ieq $r.Information })
    if ($b.Count -ne 1 -or [int]$b[0].SslFlags -ne [int]$r.Flags -or
        (Hex $b[0].CertificateHash) -ine $r.Certificate.Thumbprint -or $b[0].CertificateStoreName -ine $r.Certificate.Store) {
        throw 'IIS HTTPS certificate readback did not match.'
    }
} finally { $v.Dispose() }
'IIS_TLS_VERIFIED'
""";
}
