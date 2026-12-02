[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageFolder,
    [string]$HostingRoot='D:\NSPPortfolio',
    [string]$DataRoot='D:\NSPPortfolioData',
    [string]$BackupRoot='D:\NSPPortfolioBackups',
    [string]$SqlInstance='localhost',
    [Parameter(Mandatory)][string]$IPAddress,
    [Parameter(Mandatory)][string]$HttpHost,
    [string[]]$ManagerUsers=@(),
    [string[]]$ManagerGroups=@(),
    [string[]]$ReaderUsers=@(),
    [string[]]$ReaderGroups=@(),
    [switch]$Apply
)
. "$PSScriptRoot\NSPPortfolio.Common.ps1"
$HostingRoot=Get-SafeLocalPath $HostingRoot;$DataRoot=Get-SafeLocalPath $DataRoot;$BackupRoot=Get-SafeLocalPath $BackupRoot
$PackageFolder=Get-SafeLocalPath $PackageFolder
Assert-SeparatePaths @($PackageFolder,$HostingRoot,$DataRoot,$BackupRoot)
$m=Read-NspRelease $PackageFolder
$ip=[Net.IPAddress]::Parse($IPAddress)
if ($ip.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or $ip.IPAddressToString -ne $IPAddress -or $IPAddress -eq '0.0.0.0') { throw 'Specify an exact local IPv4, not wildcard.' }
if (-not @(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $IPAddress -ErrorAction SilentlyContinue).Count) { throw 'Selected IPv4 is not assigned locally.' }
Assert-NspHttpHost $HttpHost $IPAddress
if ($ManagerUsers.Count+$ManagerGroups.Count -eq 0) { throw 'At least one named Windows manager user or group is required.' }
foreach ($name in @($ManagerUsers+$ManagerGroups+$ReaderUsers+$ReaderGroups)) {
    if ($name -notmatch '^[^\\]+\\[^\\]+$' -or $name.Trim() -cne $name) { throw 'Use an explicit DOMAIN\Name Windows identity.' }
    [void]([Security.Principal.NTAccount]::new($name).Translate([Security.Principal.SecurityIdentifier]))
}
# Only local SQL is automated. A remote SQL/service-account setup needs a reviewed separate plan.
if ($SqlInstance -notmatch '^(localhost|\.|\(local\)|'+[regex]::Escape($env:COMPUTERNAME)+')(\\[A-Za-z0-9_]+)?$') {
    throw 'Only a local SQL instance is supported by this provisioning script.'
}
$cs=[System.Data.SqlClient.SqlConnectionStringBuilder]::new()
# Use canonical dictionary keywords, not PowerShell-adapted CLR property names.
$cs['Data Source']=$SqlInstance;$cs['Initial Catalog']='NSPPortfolio';$cs['Integrated Security']=$true
$cs['Encrypt']=$true;$cs['TrustServerCertificate']=$false;$cs['Connect Timeout']=8
if ($Apply) { Assert-Administrator }
$lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1')
$locked=$false
try {
    $locked=$lock.WaitOne(0)
    if (-not $locked) { throw 'Another Portfolio deployment is active.' }
    $sm=Open-NspIis
    try {
        if ($null -ne $sm.Sites[$script:NspSite] -or $null -ne $sm.ApplicationPools[$script:NspPool]) {
            throw 'Site or pool already exists. Do not take it over; use the verified activation workflow.'
        }
        Assert-OtherSitePaths $sm @($HostingRoot,$DataRoot,$BackupRoot,$PackageFolder)
        if (@(Get-NetTCPConnection -LocalPort 5088 -State Listen -ErrorAction SilentlyContinue).Count) { throw 'Port 5088 is already listening.' }
        foreach ($p in @($HostingRoot,$DataRoot,$BackupRoot)) {
            if (Test-Path -LiteralPath $p) { throw ('Fresh provisioning requires a new directory: '+$p) }
        }
        # The AppHost sections are read before any write. Never unlock sections globally.
        $cfg=$sm.GetApplicationHostConfiguration()
        foreach ($section in @('system.webServer/security/authentication/windowsAuthentication',
                'system.webServer/security/authentication/anonymousAuthentication','system.webServer/security/access',
                'system.webServer/security/requestFiltering')) { [void]$cfg.GetSection($section) }
        [pscustomobject]@{mode=if($Apply){'provision'}else{'plan'};site=$script:NspSite;pool=$script:NspPool;
            http=('http://'+$HttpHost+':5088');release=$m.releaseId;database='NSPPortfolio';hosting=$HostingRoot;
            data=$DataRoot;backups=$BackupRoot;managerUsers=$ManagerUsers;managerGroups=$ManagerGroups;
            gwd='HTTP supported; Portfolio-specific prepared release and external SQL acceptance pending';siteStarts=$false} | ConvertTo-Json -Depth 4
        if (-not $Apply) { return }
        # New directories only; never reset an existing tree ACL.
        foreach ($p in @($HostingRoot,$DataRoot,$BackupRoot)) {
            [void](New-Item -ItemType Directory -Path $p)
            & icacls.exe $p /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' | Out-Null
            if ($LASTEXITCODE -ne 0) { throw ('ACL setup failed: '+$p) }
        }
        [void](New-Item -ItemType Directory -Path (Join-Path $DataRoot 'assets'))
        $release=Copy-NspRelease $PackageFolder $HostingRoot
        $pool=$sm.ApplicationPools.Add($script:NspPool)
        $pool.ManagedRuntimeVersion='';$pool.ManagedPipelineMode='Integrated';$pool.AutoStart=$false
        $pool.ProcessModel.IdentityType='ApplicationPoolIdentity';$pool.ProcessModel.MaxProcesses=1
        $vars=$pool.GetCollection('environmentVariables')
        $envMap=[ordered]@{
            'ASPNETCORE_ENVIRONMENT'='Production';'DOTNET_ENVIRONMENT'='Production'
            'ConnectionStrings__Portfolio'=$cs.psbase.ConnectionString;'Portfolio__DataRoot'=$DataRoot
            'Portfolio__AllowAnonymousLoopback'='false'
        }
        $access=[ordered]@{ManagerUsers=$ManagerUsers;ManagerGroups=$ManagerGroups;ReaderUsers=$ReaderUsers;ReaderGroups=$ReaderGroups}
        foreach ($role in $access.Keys) {
            for($i=0;$i -lt $access[$role].Count;$i++) { $envMap['Portfolio__Access__'+$role+'__'+$i]=$access[$role][$i] }
        }
        foreach ($key in $envMap.Keys) {
            $entry=$vars.CreateElement('add');$entry.SetAttributeValue('name',$key);$entry.SetAttributeValue('value',[string]$envMap[$key]);$vars.Add($entry)
        }
        $site=$sm.Sites.Add($script:NspSite,'http',($IPAddress+':5088:'),$release)
        $site.ServerAutoStart=$false;$site.Applications['/'].ApplicationPoolName=$script:NspPool
        $cfg.GetSection('system.webServer/security/authentication/anonymousAuthentication',$script:NspSite).SetAttributeValue('enabled',$false)
        $cfg.GetSection('system.webServer/security/authentication/windowsAuthentication',$script:NspSite).SetAttributeValue('enabled',$true)
        # Exact read-only health locations only. Editor and APIs remain Windows authenticated.
        foreach($route in @('/api/health','/api/v1/health')){
            $health=$script:NspSite+$route
            $healthAnonymous=$cfg.GetSection('system.webServer/security/authentication/anonymousAuthentication',$health)
            $healthAnonymous.SetAttributeValue('enabled',$true)
            # Health-only requests use the app-pool identity that has explicit
            # access to the private release ACL, not default IUSR.
            $healthAnonymous.SetAttributeValue('userName','')
            $cfg.GetSection('system.webServer/security/authentication/windowsAuthentication',$health).SetAttributeValue('enabled',$false)
        }
        $cfg.GetSection('system.webServer/security/access',$script:NspSite).SetAttributeValue('sslFlags',0)
        $limits=$cfg.GetSection('system.webServer/security/requestFiltering',$script:NspSite).GetChildElement('requestLimits')
        $limits.SetAttributeValue('maxAllowedContentLength',[uint32](64MB))
        $sm.CommitChanges()
        # Grant virtual pool account only after IIS creates it. No rights to the backup root.
        & icacls.exe $HostingRoot /grant "IIS AppPool\NSPPortfolioPool:(OI)(CI)RX" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Application ACL grant failed; do not activate.' }
        & icacls.exe $DataRoot /grant "IIS AppPool\NSPPortfolioPool:(OI)(CI)M" | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Asset ACL grant failed; do not activate.' }
        Write-Output 'Provisioned only the dedicated site and pool (not started). Apply SQL provisioning, then activate with HTTP verification.'
    } finally { $sm.Dispose() }
} finally { if($locked){$lock.ReleaseMutex()};$lock.Dispose() }
