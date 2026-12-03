[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Backup','RestoreDrill')][string]$Operation,
    [Parameter(Mandatory)][string]$HostingRoot,
    [Parameter(Mandatory)][string]$DataRoot,
    [Parameter(Mandatory)][string]$BackupRoot,
    [string]$BackupFolder='',
    [string]$RestoreRoot='',
    [string]$ExpectedBackupManifestHash='',
    [string]$ExpectedActiveProof='',
    [switch]$Apply
)
. "$PSScriptRoot\NSPPortfolio.SQLite.ps1"
$HostingRoot=Get-SafeLocalPath $HostingRoot
$DataRoot=Get-SafeLocalPath $DataRoot
$BackupRoot=Get-SafeLocalPath $BackupRoot
Assert-SeparatePaths @($HostingRoot,$DataRoot,$BackupRoot)
if($Apply){Assert-Administrator}
if($ExpectedActiveProof -and (-not $Apply -or $Operation -ne 'Backup')){throw 'Unexpected active backup proof.'}
if($ExpectedBackupManifestHash -and (-not $Apply -or $Operation -ne 'RestoreDrill' -or $ExpectedBackupManifestHash -notmatch '^[a-fA-F0-9]{64}$')){throw 'Unexpected SQLite recovery proof.'}
if($Operation -eq 'RestoreDrill'){
    $BackupFolder=Get-SafeLocalPath $BackupFolder
    $RestoreRoot=Get-SafeLocalPath $RestoreRoot
    Assert-SeparatePaths @($HostingRoot,$DataRoot,$BackupRoot,$RestoreRoot)
    Assert-SeparatePaths @($HostingRoot,$DataRoot,$BackupFolder,$RestoreRoot)
    if(Test-Path -LiteralPath $RestoreRoot){throw 'Restore requires a new isolated data root.'}
}
function Get-NspBackupTargetProof($sm) {
    $active=Assert-NspSite $sm $HostingRoot
    $site=$sm.Sites[$script:NspSite];$pool=$sm.ApplicationPools[$script:NspPool]
    Assert-NspDatabaseProvider $pool 'SQLite'
    Assert-NspNoInterruptedActivation $HostingRoot
    $release=Read-NspRelease $active
    Assert-OtherSitePaths $sm @($DataRoot,$BackupRoot)
    $siteState=[string]$site.State;$poolState=[string]$pool.State
    if($siteState -cnotin @('Started','Stopped') -or $siteState -cne $poolState){throw 'Backup requires a stable matching site/pool state; GWD will not stop or start them.'}
    $entry=@($pool.GetCollection('environmentVariables')|Where-Object {$_.GetAttributeValue('name') -eq 'Portfolio__DataRoot'})
    if($entry.Count -ne 1 -or (Get-SafeLocalPath ([string]$entry[0].GetAttributeValue('value'))) -ine $DataRoot){throw 'Selected DataRoot differs from installed SQLite target.'}
    return ([string]$site.Id+'|'+[string]$release.releaseId+'|'+$siteState+'|'+$poolState)
}
$lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1');$locked=$false
try {
    $locked=$lock.WaitOne(0);if(-not $locked){throw 'Another Portfolio deployment is active.'}
    $sm=Open-NspIis
    try {
        $site=$sm.Sites[$script:NspSite];$pool=$sm.ApplicationPools[$script:NspPool]
        if($Operation -eq 'Backup'){
            $targetProof=Get-NspBackupTargetProof $sm
            if($ExpectedActiveProof -and $ExpectedActiveProof -cne $targetProof){throw 'Backup target changed since Check / Plan.'}
            Write-Output ('GWD_ACTIVE_PROOF='+$targetProof)
        }else{
            Assert-NspIsolatedRecoveryPaths $sm $RestoreRoot $BackupFolder
        }
    }finally{$sm.Dispose()}

    if($Operation -eq 'Backup'){
        $source=Join-Path $DataRoot 'database/Portfolio.db'
        $assets=Get-SafeLocalPath (Join-Path $DataRoot 'assets')
        if(-not(Test-Path -LiteralPath $assets -PathType Container) -or -not(Test-Path -LiteralPath $BackupRoot -PathType Container)){throw 'Configured data/assets and backup directories must exist.'}
        Assert-NspSqliteLiveFile $source
        Initialize-GwdSqliteBackup
        if(-not $Apply){Write-Output 'PLAN: SQLite online backup API (also supports stopped site); verified immutable assets; no IIS state changes. Snapshot and native locking verified on Apply.';return}
        $id=[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff')+'-'+[guid]::NewGuid().ToString('N').Substring(0,12)
        $dest=Join-Path $BackupRoot $id
        if(Test-Path -LiteralPath $dest){throw 'Backup destination already exists.'}
        [void](New-Item -ItemType Directory -Path $dest)
        [void](New-Item -ItemType Directory -Path (Join-Path $dest 'database'))
        Copy-NspSqliteOnlineFile $source (Join-Path $dest 'database/Portfolio.db')
        Assert-NspSqliteIntegrity (Join-Path $dest 'database/Portfolio.db')
        Copy-NspSqliteAssets $assets (Join-Path $dest 'assets')
        Assert-NspSqliteIntegrity (Join-Path $dest 'database/Portfolio.db') (Join-Path $dest 'assets')
        $sm=Open-NspIis
        try{if((Get-NspBackupTargetProof $sm) -cne $targetProof){throw 'Backup target changed during snapshot; no completed manifest.'}}finally{$sm.Dispose()}
        $manifest=[ordered]@{contract=1;provider='SQLite';database='NSPPortfolio';schema=3;snapshotMode='OnlineBackupApi';id=$id;createdUtc=[DateTime]::UtcNow.ToString('O');files=@(Get-NspInventory $dest 'backup-manifest.json')}
        Assert-NspInventory $dest $manifest.files 'backup-manifest.json'
        # All final validation must precede publication; a failed check must
        # never leave a completed manifest authorizing RestoreDrill.
        Assert-NspSqliteBackupPayload $dest $manifest
        $pending=$dest+'.manifest.tmp'
        $manifest|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $pending -Encoding UTF8
        [IO.File]::Move($pending,(Join-Path $dest 'backup-manifest.json'))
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
        Assert-NspSqliteIntegrity (Join-Path $RestoreRoot 'database/Portfolio.db') (Join-Path $RestoreRoot 'assets')
        Write-Output ('SQLite restore drill verified in isolated data root: '+$RestoreRoot+'; no production cutover.')
    }
}finally{if($locked){$lock.ReleaseMutex()};$lock.Dispose()}
