Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:NspSite = 'NSPPortfolio'
$script:NspPool = 'NSPPortfolioPool'
$script:NspPort = 5088
$script:NspDatabase = 'NSPPortfolio'
$script:NspManifest = 'nsp-portfolio-release.json'

function Assert-Administrator {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($id)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this script in elevated Windows PowerShell.'
    }
}
function Get-SafeLocalPath([string]$Path) {
    if ($Path -notmatch '^[A-Za-z]:[\\/]') { throw 'A fully qualified local drive path is required.' }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full.TrimEnd('\','/') -eq [IO.Path]::GetPathRoot($full).TrimEnd('\','/')) { throw 'Drive root is not an allowed target.' }
    $full = $full.TrimEnd('\','/')
    $dir = [IO.DirectoryInfo]::new($full)
    while ($null -ne $dir) {
        if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw ('Reparse point is not allowed: ' + $dir.FullName)
        }
        $dir = $dir.Parent
    }
    return $full
}
function Test-PathContains([string]$Parent,[string]$Child) {
    return $Child.Equals($Parent,[StringComparison]::OrdinalIgnoreCase) -or
        $Child.StartsWith($Parent.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)
}
function Assert-SeparatePaths([string[]]$Paths) {
    $safe = @($Paths | ForEach-Object { Get-SafeLocalPath $_ })
    for ($i=0; $i -lt $safe.Count; $i++) {
        for ($j=$i+1; $j -lt $safe.Count; $j++) {
            if ((Test-PathContains $safe[$i] $safe[$j]) -or (Test-PathContains $safe[$j] $safe[$i])) {
                throw ('Overlapping application/data/backup paths: ' + $safe[$i] + ' and ' + $safe[$j])
            }
        }
    }
}
function Get-SafeTreeFiles([string]$Root) {
    $rootPath=Get-SafeLocalPath $Root
    if (-not [IO.Directory]::Exists($rootPath)) { throw ('Directory not found: '+$rootPath) }
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($rootPath)
    while ($pending.Count -gt 0) {
        $dir=$pending.Pop()
        foreach ($item in Get-ChildItem -LiteralPath $dir -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw ('Reparse entry: '+$item.FullName) }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
            else { $item }
        }
    }
}
function Get-NspInventory([string]$Root,[string]$Exclude='') {
    $rootPath=Get-SafeLocalPath $Root
    @(
        Get-SafeTreeFiles $rootPath | ForEach-Object {
            $rel=$_.FullName.Substring($rootPath.Length+1).Replace('\','/')
            if ($rel -ne $Exclude) {
                [pscustomobject]@{path=$rel;bytes=[long]$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()}
            }
        } | Sort-Object path
    )
}
function Assert-NspInventory([string]$Root,$Expected,[string]$Exclude='') {
    $actual=@(Get-NspInventory $Root $Exclude)
    $wanted=@($Expected)
    if ($actual.Count -ne $wanted.Count -or $wanted.Count -eq 0) { throw 'Manifest file count mismatch.' }
    $map=@{}
    foreach ($row in $wanted) {
        $rel=[string]$row.path
        if ([string]::IsNullOrWhiteSpace($rel) -or $rel.StartsWith('/') -or $rel.Contains('\') -or $rel.Contains(':') -or
            ($rel.Split('/') | Where-Object { $_ -eq '' -or $_ -eq '.' -or $_ -eq '..' }) -or
            [string]$row.sha256 -notmatch '^[a-f0-9]{64}$' -or [long]$row.bytes -lt 0 -or $map.ContainsKey($rel)) {
            throw 'Invalid or duplicate manifest entry.'
        }
        $map.Add($rel,$row)
    }
    foreach ($row in $actual) {
        if (-not $map.ContainsKey($row.path) -or $map[$row.path].path -cne $row.path -or
            [long]$map[$row.path].bytes -ne $row.bytes -or $map[$row.path].sha256 -cne $row.sha256) {
            throw ('Manifest hash or identity mismatch: '+$row.path)
        }
    }
}
# Read and hash the same locked bytes. Reject links and oversized manifests.
function Read-NspVerifiedManifest([string]$Path,[string]$ExpectedHash='') {
    [void](Get-SafeLocalPath (Split-Path -Parent $Path))
    $item=Get-Item -LiteralPath $Path
    if($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -lt 1 -or $item.Length -gt 16777216){throw 'Unsafe or oversized manifest.'}
    if($ExpectedHash -and $ExpectedHash -notmatch '^[a-fA-F0-9]{64}$'){throw 'Invalid expected manifest proof.'}
    $stream=[IO.File]::Open($Path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try{
        if($stream.Length -lt 1 -or $stream.Length -gt 16777216){throw 'Invalid manifest size.'}
        $sha=[Security.Cryptography.SHA256]::Create()
        try{$hash=[BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','')}finally{$sha.Dispose()}
        if($ExpectedHash -and $hash -ine $ExpectedHash){throw 'Approved manifest changed; plan again.'}
        $stream.Position=0
        $reader=[IO.StreamReader]::new($stream,[Text.Encoding]::UTF8,$true)
        try{return ($reader.ReadToEnd()|ConvertFrom-Json)}finally{$reader.Dispose()}
    }finally{$stream.Dispose()}
}

function Assert-NspPublishLayout([string]$Root) {
    foreach ($file in @('NSP.Portfolio.Server.dll','NSP.Portfolio.Server.deps.json','NSP.Portfolio.Server.runtimeconfig.json','web.config',
        'EditorSource/index.html','EditorSource/Portfolio Instruction/feature.js','EditorSource/Portfolio Instruction/feature.json',
        'EditorSource/Portfolio Instruction/SECTIONS_STRUCTURE.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $Root $file) -PathType Leaf)) { throw ('Missing publish file: '+$file) }
    }
    [xml]$web=Get-Content -LiteralPath (Join-Path $Root 'web.config') -Raw
    $ancm=$web.SelectSingleNode('//aspNetCore')
    if ($null -eq $ancm -or $ancm.GetAttribute('hostingModel') -ine 'inprocess') { throw 'Expected in-process ASP.NET Core web.config.' }
}
function Read-NspRelease([string]$Root,[string]$ExpectedManifestHash='') {
    $rootPath=Get-SafeLocalPath $Root
    Assert-NspPublishLayout $rootPath
    $m=Read-NspVerifiedManifest (Join-Path $rootPath $script:NspManifest) $ExpectedManifestHash
    if ($m.contract -ne 2 -or $m.protocol -cne 'http' -or $m.sqlSchema -ne 3 -or $m.browserVersion -ne 348 -or
        [string]$m.commit -notmatch '^[a-f0-9]{40}$' -or [string]$m.releaseId -notmatch '^0\.4\.[0-9]+-[a-f0-9]{12}$' -or
        [version]$m.serverVersion -lt [version]'0.4.3' -or $m.releaseId -cne ($m.serverVersion+'-'+$m.commit.Substring(0,12))) {
        throw 'Release is not a compatible hardened Schema 3 package.'
    }
    $actualVersion=[Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $rootPath 'NSP.Portfolio.Server.dll')).FileVersion
    if ([version]$actualVersion -ne [version]($m.serverVersion+'.0')) { throw 'Manifest and DLL file version differ.' }
    Assert-NspInventory $rootPath $m.files $script:NspManifest
    return $m
}
function Test-NspPackageSupportsSqlite([string]$Root) {
    $rootPath=Get-SafeLocalPath $Root
    if(-not(Test-Path -LiteralPath (Join-Path $rootPath 'Microsoft.Data.Sqlite.dll') -PathType Leaf)){return $false}
    $deps=Get-Content -LiteralPath (Join-Path $rootPath 'NSP.Portfolio.Server.deps.json') -Raw|ConvertFrom-Json
    if(-not @($deps.libraries.PSObject.Properties | Where-Object {$_.Name -cmatch '^Microsoft\.Data\.Sqlite/'}).Count){return $false}
    $editor=Get-Content -LiteralPath (Join-Path $rootPath 'EditorSource/index.html') -Raw
    return ($editor.Contains('SERVER_TRANSPORT_REQUIRED') -and $editor -notmatch 'indexedDB\s*\.\s*open\s*\(|showDirectoryPicker\s*\(|showSaveFilePicker\s*\(')
}
function Get-NspConfiguredProvider($Pool) {
    $entries=@($Pool.GetCollection('environmentVariables') | Where-Object {$_.GetAttributeValue('name') -eq 'Portfolio__DatabaseProvider'})
    if($entries.Count -eq 0){return 'SqlServer'} # legacy explicit SQL contract
    if($entries.Count -ne 1){throw 'Ambiguous database provider.'}
    $provider=[string]$entries[0].GetAttributeValue('value')
    if($provider -cnotin @('SQLite','SqlServer')){throw 'Unsupported configured database provider.'}
    return $provider
}
function Assert-NspDatabaseProvider($Pool,[string]$Expected) {
    if((Get-NspConfiguredProvider $Pool) -cne $Expected){throw 'Installed database provider differs from request. No implicit data conversion is allowed.'}
}
function Copy-NspRelease([string]$Source,[string]$HostingRoot,[string]$ExpectedManifestHash='') {
    $m=Read-NspRelease $Source $ExpectedManifestHash
    $releases=Join-Path (Get-SafeLocalPath $HostingRoot) 'releases'
    $dest=Join-Path $releases $m.releaseId
    Assert-SeparatePaths @($Source,$dest)
    if (Test-Path -LiteralPath $dest) {
        $existing=Read-NspRelease $dest $ExpectedManifestHash
        if ($existing.commit -cne $m.commit) { throw 'Existing release identity mismatch.' }
        Assert-NspInventory $dest $m.files $script:NspManifest
        return $dest
    }
    [void](New-Item -ItemType Directory -Path $dest -Force)
    # Copy only to a new release. No recursive deletion, mirroring or overwrite.
    foreach ($f in Get-SafeTreeFiles $Source) {
        $relative=$f.FullName.Substring((Get-SafeLocalPath $Source).Length+1)
        $target=Join-Path $dest $relative
        [void](New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force)
        [IO.File]::Copy($f.FullName,$target,$false)
    }
    [void](Read-NspRelease $dest $ExpectedManifestHash)
    Assert-NspInventory $dest $m.files $script:NspManifest
    return $dest
}
function Copy-NspVerifiedAssets([string]$Source,[string]$Target) {
    $Source=Get-SafeLocalPath $Source
    [void](Get-SafeLocalPath $Target)
    if(Test-Path -LiteralPath $Target){throw 'Asset destination already exists.'}
    [void](New-Item -ItemType Directory -Path $Target)
    foreach($f in Get-SafeTreeFiles $Source){
        $relative=$f.FullName.Substring($Source.Length+1).Replace('\','/')
        if($relative -match '(^|/)\.health-[a-f0-9]+$' -or $relative -match '\.tmp$'){continue}
        if($relative -cnotmatch '^([a-f0-9]{2})/([a-f0-9]{64})\.(png|jpg|webp|gif)$' -or $Matches[1] -cne $Matches[2].Substring(0,2)){throw ('Unexpected asset path: '+$relative)}
        $digest=$Matches[2]
        if((Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -cne $digest){throw 'Source asset digest mismatch.'}
        $out=Join-Path $Target $relative
        [void](New-Item -ItemType Directory -Path (Split-Path -Parent $out) -Force)
        [IO.File]::Copy($f.FullName,$out,$false)
        if((Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash.ToLowerInvariant() -cne $digest){throw 'Copied asset digest mismatch.'}
    }
}
function Assert-NspRestoredAssetInventory([string]$Root,$ManifestFiles) {
    $expected=@($ManifestFiles|Where-Object {$_.path.StartsWith('assets/',[StringComparison]::Ordinal)}|ForEach-Object{
        [pscustomobject]@{path=$_.path.Substring(7);bytes=[long]$_.bytes;sha256=$_.sha256}
    })
    $actual=@(Get-NspInventory $Root)
    if($actual.Count -ne $expected.Count){throw 'Restored asset count differs from backup manifest.'}
    if($expected.Count -gt 0){Assert-NspInventory $Root $expected}
}
function Assert-NspIsolatedRecoveryPaths($Manager,[string]$RestoreRoot,[string]$BackupFolder) {
    Assert-OtherSitePaths $Manager @($RestoreRoot,$BackupFolder)
    $site=$Manager.Sites[$script:NspSite];$pool=$Manager.ApplicationPools[$script:NspPool]
    if(($null -eq $site) -ne ($null -eq $pool)){throw 'Incomplete dedicated IIS target; manual review required.'}
    if($null -ne $site){
        foreach($app in $site.Applications){foreach($vdir in $app.VirtualDirectories){
            $live=[Environment]::ExpandEnvironmentVariables($vdir.PhysicalPath)
            Assert-SeparatePaths @($RestoreRoot,$live)
            Assert-SeparatePaths @($BackupFolder,$live)
        }}
        $entry=@($pool.GetCollection('environmentVariables')|Where-Object {$_.GetAttributeValue('name') -eq 'Portfolio__DataRoot'})
        if($entry.Count -ne 1){throw 'Cannot determine configured production data root.'}
        $liveData=Get-SafeLocalPath ([string]$entry[0].GetAttributeValue('value'))
        Assert-SeparatePaths @($RestoreRoot,$liveData)
        Assert-SeparatePaths @($BackupFolder,$liveData)
    }
}
function Open-NspIis {
    $dll=Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll'
    if (-not (Test-Path -LiteralPath $dll)) { throw 'Install IIS and ASP.NET Core Hosting Bundle first. No global installation attempted.' }
    Add-Type -Path $dll
    return [Microsoft.Web.Administration.ServerManager]::new()
}
function Assert-OtherSitePaths($Manager,[string[]]$Paths) {
    foreach ($site in $Manager.Sites) {
        if ($site.Name -eq $script:NspSite) { continue }
        foreach ($app in $site.Applications) {
            if ($app.ApplicationPoolName -eq $script:NspPool) { throw 'Portfolio pool is shared by another site.' }
            foreach ($vdir in $app.VirtualDirectories) {
                $other=[Environment]::ExpandEnvironmentVariables($vdir.PhysicalPath)
                if (-not [string]::IsNullOrWhiteSpace($other)) {
                    $other=[IO.Path]::GetFullPath($other).TrimEnd('\','/')
                    foreach ($p in $Paths) {
                        if ((Test-PathContains $other $p) -or (Test-PathContains $p $other)) { throw ('Target overlaps other IIS site: '+$site.Name) }
                    }
                }
            }
        }
        foreach ($binding in $site.Bindings) {
            if ($binding.BindingInformation -match ':5088:') { throw ('Port 5088 is already used by '+$site.Name) }
        }
    }
}
function Assert-NspTargetProfile($Manager,[string]$HostingRoot,[string]$Provider,[string]$ExpectedDataRoot,[string]$ExpectedBackupRoot,[string]$ExpectedSqlInstance) {
    $pool=$Manager.ApplicationPools[$script:NspPool]
    Assert-NspDatabaseProvider $pool $Provider
    $vars=$pool.GetCollection('environmentVariables')
    $entry=@($vars|Where-Object {$_.GetAttributeValue('name') -eq 'Portfolio__DataRoot'})
    if($entry.Count -ne 1){throw 'Ambiguous installed persistent data root.'}
    $liveData=Get-SafeLocalPath ([string]$entry[0].GetAttributeValue('value'))
    if($ExpectedDataRoot -and (Get-SafeLocalPath $ExpectedDataRoot) -ine $liveData){throw 'Selected persistent data root differs from installed site.'}
    if($ExpectedBackupRoot){
        $backup=Get-SafeLocalPath $ExpectedBackupRoot
        Assert-SeparatePaths @($HostingRoot,$liveData,$backup)
        Assert-OtherSitePaths $Manager @($backup)
    }
    if($Provider -ceq 'SqlServer' -and $ExpectedSqlInstance){
        $sqlEntry=@($vars|Where-Object {$_.GetAttributeValue('name') -eq 'ConnectionStrings__Portfolio'})
        if($sqlEntry.Count -ne 1){throw 'Ambiguous installed SQL connection.'}
        $conn=[System.Data.SqlClient.SqlConnectionStringBuilder]::new([string]$sqlEntry[0].GetAttributeValue('value'))
        if($conn['Data Source'] -ine $ExpectedSqlInstance){throw 'Selected SQL instance differs from installed site.'}
    }
    return $liveData
}
function Assert-NspSite($Manager,[string]$HostingRoot) {
    $site=$Manager.Sites[$script:NspSite];$pool=$Manager.ApplicationPools[$script:NspPool]
    if ($null -eq $site -or $null -eq $pool) { throw 'Dedicated Portfolio site and pool must exist.' }
    if ($site.Applications.Count -ne 1 -or $site.Applications['/'].VirtualDirectories.Count -ne 1 -or
        $site.Applications['/'].ApplicationPoolName -ne $script:NspPool -or $site.Bindings.Count -ne 1 -or
        $site.Bindings[0].Protocol -ne 'http' -or $site.Bindings[0].BindingInformation -notmatch '^[0-9.]+:5088:$' -or
        $pool.ManagedRuntimeVersion -ne '' -or [string]$pool.ProcessModel.IdentityType -ne 'ApplicationPoolIdentity' -or
        $pool.ProcessModel.MaxProcesses -ne 1) { throw 'Existing site or pool is not the expected exclusive HTTP target.' }
    $p=Get-SafeLocalPath $site.Applications['/'].VirtualDirectories['/'].PhysicalPath
    $releaseRoot=Get-SafeLocalPath (Join-Path $HostingRoot 'releases')
    if (-not (Test-PathContains $releaseRoot $p) -or $releaseRoot -eq $p -or (Split-Path -Parent $p) -ine $releaseRoot) {
        throw 'Existing Portfolio physical path is not a direct verified release directory.'
    }
    $vars=$pool.GetCollection('environmentVariables')
    $map=@{}
    foreach($entry in $vars){
        $key=[string]$entry.GetAttributeValue('name')
        if($map.ContainsKey($key)){throw 'Duplicate installed environment variable.'}
        $map[$key]=[string]$entry.GetAttributeValue('value')
    }
    if($map['ASPNETCORE_ENVIRONMENT'] -cne 'Production' -or $map['DOTNET_ENVIRONMENT'] -cne 'Production' -or
       $map['Portfolio__AllowAnonymousLoopback'] -ne 'false'){
        throw 'Production HTTP/access policy drift detected.'
    }
    $data=Get-SafeLocalPath $map['Portfolio__DataRoot']
    Assert-SeparatePaths @($HostingRoot,$data)
    $provider=Get-NspConfiguredProvider $pool
    if($provider -ceq 'SQLite'){
        if(-not [string]::IsNullOrWhiteSpace($map['ConnectionStrings__Portfolio'])){throw 'SQLite target has an unexpected SQL connection.'}
        $file=Join-Path $data 'database/Portfolio.db'
        [void](Get-SafeLocalPath (Split-Path -Parent $file))
        $item=Get-Item -LiteralPath $file
        if($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -lt 100){throw 'SQLite database missing or unsafe.'}
        if(-not(Test-NspPackageSupportsSqlite $p)){throw 'Active release does not support SQLite.'}
    }else{
        $conn=[System.Data.SqlClient.SqlConnectionStringBuilder]::new($map['ConnectionStrings__Portfolio'])
        if($conn['Initial Catalog'] -ne 'NSPPortfolio' -or -not $conn['Integrated Security'] -or -not $conn['Encrypt'] -or $conn['TrustServerCertificate']){
            throw 'Unexpected production SQL identity or encryption policy.'
        }
    }
    $cfg=$Manager.GetApplicationHostConfiguration()
    $anon=$cfg.GetSection('system.webServer/security/authentication/anonymousAuthentication',$script:NspSite)
    $windows=$cfg.GetSection('system.webServer/security/authentication/windowsAuthentication',$script:NspSite)
    $ssl=$cfg.GetSection('system.webServer/security/access',$script:NspSite)
    if([bool]$anon.GetAttributeValue('enabled') -or -not [bool]$windows.GetAttributeValue('enabled') -or
       [int]$ssl.GetAttributeValue('sslFlags') -ne 0){
        throw 'Unexpected IIS authentication or HTTP-only policy.'
    }
    Assert-OtherSitePaths $Manager @((Get-SafeLocalPath $HostingRoot),$data)
    return $p
}
function Assert-NspHttpHost([string]$HttpHost,[string]$Ip) {
    if ($HttpHost -notmatch '^[A-Za-z0-9.-]+$') { throw 'Use an IPv4 address or simple DNS hostname.' }
    $addresses=@([Net.Dns]::GetHostAddresses($HttpHost) | ForEach-Object {$_.IPAddressToString} | Select-Object -Unique)
    if ($addresses.Count -ne 1 -or $addresses[0] -ne $Ip) { throw 'HTTP hostname does not resolve uniquely to the selected IPv4 binding.' }
}
function Test-NspHttpHealth([string]$HttpHost,[string]$ExpectedReleaseId,[int]$Attempts=12,[string]$ExpectedProvider="SqlServer") {
    if($ExpectedReleaseId -notmatch '^0\.4\.[0-9]+-[a-f0-9]{12}$'){throw 'Expected HTTP release identity is missing.'}
    $url='http://'+$HttpHost+':5088/api/health'
    $lastFailure='No HTTP response'
    for ($n=1; $n -le $Attempts; $n++) {
        try {
            $r=Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 6 -MaximumRedirection 0 -ErrorAction Stop
            $json=$r.Content | ConvertFrom-Json
            $reportedProvider=$json.PSObject.Properties['databaseProvider']
            $providerOk=if($null -eq $reportedProvider){$ExpectedProvider -ceq 'SqlServer'}else{[string]$reportedProvider.Value -ceq $ExpectedProvider}
            if ($providerOk -and $r.StatusCode -eq 200 -and $json.status -eq 'ready' -and
               $json.service -eq 'NSP.Portfolio.Server' -and $json.schema -eq 3 -and $json.protocol -ceq 'http' -and
               $json.browserVersion -eq 348 -and $json.releaseId -ceq $ExpectedReleaseId -and
               $json.version -ceq $ExpectedReleaseId.Split('-')[0] -and
               $json.commit -cmatch '^[a-f0-9]{40}$' -and $json.commit.Substring(0,12) -ceq $ExpectedReleaseId.Split('-')[1]) { return $true }
            $lastFailure='HTTP '+[string]$r.StatusCode+'; readiness or release identity did not match'
        } catch {
            $lastFailure=$_.Exception.GetType().Name
            if($_.Exception -is [Net.WebException] -and $null -ne $_.Exception.Response){
                $lastFailure+=' HTTP '+[string]([int]$_.Exception.Response.StatusCode)
            }
        }
        Start-Sleep -Seconds 1
    }
    Write-Warning ('HTTP health failed after '+$Attempts+' attempts: '+$lastFailure)
    return $false
}
function Assert-NspPoolStopped {
    param([int]$Attempts=20)
    for ($n=0;$n -lt $Attempts;$n++) {
        $sm=Open-NspIis
        try {
            if ([string]$sm.Sites[$script:NspSite].State -eq 'Stopped' -and [string]$sm.ApplicationPools[$script:NspPool].State -eq 'Stopped') { return }
        } finally { $sm.Dispose() }
        Start-Sleep -Seconds 1
    }
    throw 'Dedicated site/pool did not stop; release path not changed.'
}
function Assert-NspOperationIdentity($Manager,[string]$HostingRoot,[long]$ExpectedSiteId=0,[string]$ExpectedPath='',[string]$Provider='',[string]$DataRoot='',[string]$BackupRoot='',[string]$SqlInstance='') {
    $actual=Assert-NspSite $Manager $HostingRoot
    if($ExpectedSiteId -gt 0 -and [long]$Manager.Sites[$script:NspSite].Id -ne $ExpectedSiteId){throw 'IIS site ID changed; mutation refused.'}
    if($ExpectedPath -and $actual -ine $ExpectedPath){throw 'IIS active path changed; mutation refused.'}
    if($Provider){[void](Assert-NspTargetProfile $Manager $HostingRoot $Provider $DataRoot $BackupRoot $SqlInstance)}
    return $actual
}
function Stop-NspOnly([string]$HostingRoot,[long]$ExpectedSiteId=0,[string]$ExpectedPath='',[string]$Provider='',[string]$DataRoot='',[string]$BackupRoot='',[string]$SqlInstance='') {
    $sm=Open-NspIis
    try {
        [void](Assert-NspOperationIdentity $sm $HostingRoot $ExpectedSiteId $ExpectedPath $Provider $DataRoot $BackupRoot $SqlInstance)
        $site=$sm.Sites[$script:NspSite];$pool=$sm.ApplicationPools[$script:NspPool]
        if ($null -eq $site -or $null -eq $pool) { throw 'Dedicated target not found.' }
        if ([string]$site.State -ne 'Stopped') { [void]$site.Stop() }
        if ([string]$pool.State -ne 'Stopped') { [void]$pool.Stop() }
    } finally { $sm.Dispose() }
    Assert-NspPoolStopped
}
function Start-NspOnly([string]$HostingRoot,[long]$ExpectedSiteId=0,[string]$ExpectedPath='',[string]$Provider='',[string]$DataRoot='',[string]$BackupRoot='',[string]$SqlInstance='') {
    $sm=Open-NspIis
    try {
        [void](Assert-NspOperationIdentity $sm $HostingRoot $ExpectedSiteId $ExpectedPath $Provider $DataRoot $BackupRoot $SqlInstance)
        $site=$sm.Sites[$script:NspSite];$pool=$sm.ApplicationPools[$script:NspPool]
        if ($null -eq $site -or $null -eq $pool) { throw 'Dedicated target not found.' }
        if ([string]$pool.State -ne 'Started') { [void]$pool.Start() }
        if ([string]$site.State -ne 'Started') { [void]$site.Start() }
    } finally { $sm.Dispose() }
}
function Set-NspReleasePath([string]$HostingRoot,[string]$Expected,[string]$Next,[long]$ExpectedSiteId=0,[string]$Provider='',[string]$DataRoot='',[string]$BackupRoot='',[string]$SqlInstance='') {
    $sm=Open-NspIis
    try {
        $actual=Assert-NspOperationIdentity $sm $HostingRoot $ExpectedSiteId $Expected $Provider $DataRoot $BackupRoot $SqlInstance
        if ($actual -ine $Expected -or [string]$sm.Sites[$script:NspSite].State -ne 'Stopped' -or
            [string]$sm.ApplicationPools[$script:NspPool].State -ne 'Stopped') { throw 'IIS changed concurrently or is not stopped.' }
        $sm.Sites[$script:NspSite].Applications['/'].VirtualDirectories['/'].PhysicalPath=$Next
        $sm.CommitChanges()
    } finally { $sm.Dispose() }
}

function Assert-NspActiveRelease([string]$HostingRoot,[string]$ExpectedPath,[string]$ExpectedId,[long]$ExpectedSiteId=0,[string]$Provider='',[string]$DataRoot='',[string]$BackupRoot='',[string]$SqlInstance='') {
    $sm=Open-NspIis
    try {
        $actual=Assert-NspOperationIdentity $sm $HostingRoot $ExpectedSiteId $ExpectedPath $Provider $DataRoot $BackupRoot $SqlInstance
        if($actual -ine $ExpectedPath -or (Read-NspRelease $actual).releaseId -cne $ExpectedId){
            throw 'IIS physical path or release identity differs from the intended version.'
        }
    }finally{$sm.Dispose()}
}
# A result filename alone does not establish a safe terminal outcome.
# Retain compatibility with legacy HEALTHY and ROLLED_BACK_HEALTHY pairs.
function Assert-NspActivationJournalPair([string]$HostingRoot,[string]$JournalPath) {
    $journal=Read-NspVerifiedManifest $JournalPath
    $result=Read-NspVerifiedManifest ($JournalPath+'.result')
    if($journal.status -cne 'PREPARED' -or $result.status -cnotin @('HEALTHY','ROLLED_BACK_HEALTHY','ROLLED_BACK_STOPPED')){
        throw 'Activation journal has no verified terminal result.'
    }
    $releaseRoot=Get-SafeLocalPath (Join-Path $HostingRoot 'releases')
    foreach($path in @([string]$journal.old,[string]$journal.next)){
        $safe=Get-SafeLocalPath $path
        if((Split-Path -Parent $safe) -ine $releaseRoot){throw 'Activation journal path outside retained releases.'}
    }
    if([string]$result.old -ine [string]$journal.old){throw 'Activation result old path differs from journal.'}
    if($result.status -ceq 'HEALTHY'){
        if([string]$result.next -ine [string]$journal.next){throw 'Activation result next path differs from journal.'}
    }else{
        if([string]$result.attempted -ine [string]$journal.next){throw 'Rollback result attempted path differs from journal.'}
        if($result.status -ceq 'ROLLED_BACK_STOPPED' -and ($journal.priorRunning -isnot [bool] -or $journal.priorRunning)){throw 'Stopped rollback contradicts prior state.'}
        if($result.status -ceq 'ROLLED_BACK_HEALTHY' -and ($journal.priorRunning -isnot [bool] -or -not $journal.priorRunning)){throw 'Healthy rollback contradicts prior state.'}
    }
    if($null -ne $journal.PSObject.Properties['activationId']){
        if([string]$journal.activationId -cnotmatch '^[a-f0-9]{32}$' -or [long]$journal.siteId -le 0 -or
            $null -eq $result.PSObject.Properties['activationId'] -or $result.activationId -cne $journal.activationId -or
            $null -eq $result.PSObject.Properties['siteId'] -or [long]$result.siteId -ne [long]$journal.siteId){
            throw 'Activation receipt identity mismatch.'
        }
    }
}
function Write-NspActivationReceipt([string]$Path,$Value) {
    $pending=$Path+'.'+[guid]::NewGuid().ToString('N')+'.tmp'
    $bytes=[Text.Encoding]::UTF8.GetBytes(($Value|ConvertTo-Json -Depth 6))
    $stream=[IO.File]::Open($pending,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush($true)}finally{$stream.Dispose()}
    [IO.File]::Move($pending,$Path)
}
function Assert-NspNoInterruptedActivation([string]$HostingRoot) {
    foreach($journal in Get-ChildItem -LiteralPath $HostingRoot -Filter 'activation-*.json' -Force){
        if($journal.Name -notlike 'activation-*.json'){continue}
        try {
            if($journal.PSIsContainer -or ($journal.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Unsafe activation journal.'}
            Assert-NspActivationJournalPair $HostingRoot $journal.FullName
        } catch {throw ('Unresolved activation journal: '+$journal.FullName+'. '+$_.Exception.Message+' Inspect IIS and retain all releases before manual recovery.')}
    }
}
