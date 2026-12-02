[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Backup','RestoreDrill')][string]$Operation,
    [Parameter(Mandatory)][string]$HostingRoot,
    [Parameter(Mandatory)][string]$DataRoot,
    [Parameter(Mandatory)][string]$BackupRoot,
    [string]$BackupFolder='',
    [string]$RestoreRoot='',
    [string]$ExpectedBackupManifestHash='',
    [switch]$Apply
)
. "$PSScriptRoot\NSPPortfolio.SQLite.ps1"
$HostingRoot=Get-SafeLocalPath $HostingRoot
$DataRoot=Get-SafeLocalPath $DataRoot
$BackupRoot=Get-SafeLocalPath $BackupRoot
Assert-SeparatePaths @($HostingRoot,$DataRoot,$BackupRoot)
if($Apply){Assert-Administrator}
if($ExpectedBackupManifestHash -and (-not $Apply -or $Operation -ne 'RestoreDrill' -or $ExpectedBackupManifestHash -notmatch '^[a-fA-F0-9]{64}$')){throw 'Unexpected SQLite recovery proof.'}
if($Operation -eq 'RestoreDrill'){
    $BackupFolder=Get-SafeLocalPath $BackupFolder
    $RestoreRoot=Get-SafeLocalPath $RestoreRoot
    Assert-SeparatePaths @($HostingRoot,$DataRoot,$BackupRoot,$RestoreRoot)
    Assert-SeparatePaths @($HostingRoot,$DataRoot,$BackupFolder,$RestoreRoot)
    if(Test-Path -LiteralPath $RestoreRoot){throw 'Restore requires a new isolated data root.'}
}
function Assert-NspColdTarget($sm) {
    $active=Assert-NspSite $sm $HostingRoot
    $site=$sm.Sites[$script:NspSite];$pool=$sm.ApplicationPools[$script:NspPool]
    Assert-NspDatabaseProvider $pool 'SQLite'
    Assert-NspNoInterruptedActivation $HostingRoot
    [void](Read-NspRelease $active)
    Assert-OtherSitePaths $sm @($DataRoot,$BackupRoot)
    if([string]$site.State -cne 'Stopped' -or [string]$pool.State -cne 'Stopped'){throw 'Cold SQLite backup requires the dedicated IIS site and pool already stopped. GWD will not stop or start them.'}
    $entry=@($pool.GetCollection('environmentVariables')|Where-Object {$_.GetAttributeValue('name') -eq 'Portfolio__DataRoot'})
    if($entry.Count -ne 1 -or (Get-SafeLocalPath ([string]$entry[0].GetAttributeValue('value'))) -ine $DataRoot){throw 'Selected DataRoot differs from installed SQLite target.'}
}
$lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1');$locked=$false
try {
    $locked=$lock.WaitOne(0);if(-not $locked){throw 'Another Portfolio deployment is active.'}
    $sm=Open-NspIis
    try {
        $site=$sm.Sites[$script:NspSite];$pool=$sm.ApplicationPools[$script:NspPool]
        if($Operation -eq 'Backup'){
            Assert-NspColdTarget $sm
        }else{
            Assert-OtherSitePaths $sm @($RestoreRoot,$BackupFolder)
            # Restore drill must work even when production DB is missing.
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
    }finally{$sm.Dispose()}

    if($Operation -eq 'Backup'){
        $source=Join-Path $DataRoot 'database/Portfolio.db'
        $assets=Get-SafeLocalPath (Join-Path $DataRoot 'assets')
        if(-not(Test-Path -LiteralPath $assets -PathType Container) -or -not(Test-Path -LiteralPath $BackupRoot -PathType Container)){throw 'Configured data/assets and backup directories must exist.'}
        Test-NspSqliteColdAccess $source
        if(-not $Apply){Write-Output 'PLAN: cold SQLite copy and verified immutable assets into a unique backup; no IIS state changes.';return}
        $id=[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff')+'-'+[guid]::NewGuid().ToString('N').Substring(0,12)
        $dest=Join-Path $BackupRoot $id
        if(Test-Path -LiteralPath $dest){throw 'Backup destination already exists.'}
        [void](New-Item -ItemType Directory -Path $dest)
        [void](New-Item -ItemType Directory -Path (Join-Path $dest 'database'))
        Copy-NspSqliteColdFile $source (Join-Path $dest 'database/Portfolio.db')
        Assert-NspSqliteIntegrity (Join-Path $dest 'database/Portfolio.db')
        Copy-NspSqliteAssets $assets (Join-Path $dest 'assets')
        $sm=Open-NspIis
        try{Assert-NspColdTarget $sm}finally{$sm.Dispose()}
        $manifest=[ordered]@{contract=1;provider='SQLite';database='NSPPortfolio';schema=3;id=$id;createdUtc=[DateTime]::UtcNow.ToString('O');files=@(Get-NspInventory $dest 'backup-manifest.json')}
        Assert-NspInventory $dest $manifest.files 'backup-manifest.json'
        $pending=$dest+'.manifest.tmp'
        $manifest|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $pending -Encoding UTF8
        [IO.File]::Move($pending,(Join-Path $dest 'backup-manifest.json'))
        [void](Read-NspSqliteBackup $dest)
        Write-Output ('SQLite backup verified (integrity, foreign keys, inventory and asset hashes): '+$dest)
    }else{
        $manifest=Read-NspSqliteBackup $BackupFolder $ExpectedBackupManifestHash
        if(Test-Path -LiteralPath $RestoreRoot){throw 'Restore destination is no longer new.'}
        if(-not $Apply){Write-Output 'PLAN: verify SQLite backup and restore to a NEW isolated data root; no production cutover.';return}
        [void](New-Item -ItemType Directory -Path $RestoreRoot)
        [void](New-Item -ItemType Directory -Path (Join-Path $RestoreRoot 'database'))
        Copy-NspSqliteColdFile (Join-Path $BackupFolder 'database/Portfolio.db') (Join-Path $RestoreRoot 'database/Portfolio.db')
        Copy-NspSqliteAssets (Join-Path $BackupFolder 'assets') (Join-Path $RestoreRoot 'assets')
        Assert-NspInventory $RestoreRoot $manifest.files
        Assert-NspSqliteIntegrity (Join-Path $RestoreRoot 'database/Portfolio.db')
        Write-Output ('SQLite restore drill verified in isolated data root: '+$RestoreRoot+'; no production cutover.')
    }
}finally{if($locked){$lock.ReleaseMutex()};$lock.Dispose()}
