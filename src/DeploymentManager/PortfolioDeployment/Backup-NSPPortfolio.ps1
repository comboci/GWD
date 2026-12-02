[CmdletBinding()]
param(
    [string]$SqlInstance='localhost',
    [string]$HostingRoot='D:\NSPPortfolio',
    [string]$DataRoot='D:\NSPPortfolioData',
    [string]$BackupRoot='D:\NSPPortfolioBackups',
    [switch]$Apply
)
. "$PSScriptRoot\NSPPortfolio.Common.ps1"
. "$PSScriptRoot\NSPPortfolio.Sql.ps1"
Assert-NspLocalSql $SqlInstance
$HostingRoot=Get-SafeLocalPath $HostingRoot;$DataRoot=Get-SafeLocalPath $DataRoot;$BackupRoot=Get-SafeLocalPath $BackupRoot
Assert-SeparatePaths @($HostingRoot,$DataRoot,$BackupRoot)
if(-not(Test-Path -LiteralPath (Join-Path $DataRoot 'assets') -PathType Container) -or -not(Test-Path -LiteralPath $BackupRoot -PathType Container)){throw 'Configured data and backup roots must exist.'}
if(-not $Apply){Write-Output 'PLAN: COPY_ONLY SQL backup + verified immutable asset copy; unique output directory. SQL service requires write access to dedicated BackupRoot. No data changes.';return}
Assert-Administrator
$lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1');$locked=$false
try{
    $locked=$lock.WaitOne(0);if(-not $locked){throw 'Another Portfolio deployment is active.'}
    $sm=Open-NspIis
    try {
        [void](Assert-NspSite $sm $HostingRoot)
        Assert-NspDatabaseProvider $sm.ApplicationPools[$script:NspPool] 'SqlServer'
        Assert-OtherSitePaths $sm @($DataRoot,$BackupRoot)
        $vars=$sm.ApplicationPools[$script:NspPool].GetCollection('environmentVariables')
        $dataEntry=@($vars|Where-Object {$_.GetAttributeValue('name') -eq 'Portfolio__DataRoot'})
        if($dataEntry.Count -ne 1 -or (Get-SafeLocalPath ([string]$dataEntry[0].GetAttributeValue('value'))) -ine $DataRoot){throw 'DataRoot is not the configured Portfolio asset path.'}
        $sqlEntry=@($vars|Where-Object {$_.GetAttributeValue('name') -eq 'ConnectionStrings__Portfolio'})
        if($sqlEntry.Count -ne 1){throw 'Missing configured SQL connection.'}
        $conn=[System.Data.SqlClient.SqlConnectionStringBuilder]::new([string]$sqlEntry[0].GetAttributeValue('value'))
        if($conn['Initial Catalog'] -ne 'NSPPortfolio' -or $conn['Data Source'] -ine $SqlInstance){throw 'SQL instance differs from the configured Portfolio instance.'}
    }finally{$sm.Dispose()}
    $db=Open-NspSql $SqlInstance 'NSPPortfolio'
    try{Assert-NspSchema $db}finally{$db.Dispose()}
    $id=[DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff')+'-'+[guid]::NewGuid().ToString('N').Substring(0,12)
    $dest=Join-Path $BackupRoot $id
    if(Test-Path -LiteralPath $dest){throw 'Backup destination already exists.'}
    [void](New-Item -ItemType Directory -Path $dest)
    Grant-NspSqlServiceDirectory $SqlInstance $dest
    $bak=Join-Path $dest 'NSPPortfolio.bak'
    $db=Open-NspSql $SqlInstance
    try{
        Invoke-NspSql $db 'BACKUP DATABASE [NSPPortfolio] TO DISK=@file WITH COPY_ONLY,CHECKSUM,INIT;' @{'@file'=$bak} 3600
        Invoke-NspSql $db 'RESTORE VERIFYONLY FROM DISK=@file WITH CHECKSUM;' @{'@file'=$bak} 3600
    }finally{$db.Dispose()}
    if(-not(Test-Path -LiteralPath $bak -PathType Leaf)){throw 'SQL backup not readable on local disk.'}
    # Images are content-addressed, written before SQL commit and never deleted
    # by the application. Copy after SQL backup so all referenced files precede
    # the copy. External filesystem writers/GC must be disabled.
    $source=Join-Path $DataRoot 'assets';$target=Join-Path $dest 'assets'
    [void](New-Item -ItemType Directory -Path $target)
    foreach($f in Get-SafeTreeFiles $source){
        $relative=$f.FullName.Substring($source.Length+1).Replace('\','/')
        if($relative -match '(^|/)\.health-[a-f0-9]+$' -or $relative -match '\.tmp$'){continue}
        if($relative -notmatch '^([a-f0-9]{2})/([a-f0-9]{64})\.(png|jpg|webp|gif)$' -or $Matches[1] -cne $Matches[2].Substring(0,2)){throw ('Unexpected asset path: '+$relative)}
        $digest=$Matches[2]
        if((Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -cne $digest){throw ('Asset digest mismatch: '+$relative)}
        $out=Join-Path $target $relative
        [void](New-Item -ItemType Directory -Path (Split-Path -Parent $out) -Force)
        Copy-Item -LiteralPath $f.FullName -Destination $out
        if((Get-FileHash -LiteralPath $out -Algorithm SHA256).Hash.ToLowerInvariant() -cne $digest){throw 'Asset copy verification failed.'}
    }
    $manifest=[ordered]@{contract=1;database='NSPPortfolio';schema=3;id=$id;createdUtc=[DateTime]::UtcNow.ToString('O');files=@(Get-NspInventory $dest 'backup-manifest.json')}
    $manifest|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $dest 'backup-manifest.json') -Encoding UTF8
    Assert-NspInventory $dest $manifest.files 'backup-manifest.json'
    Write-Output ('Backup package verified (SQL VERIFYONLY and file hashes; separate restore drill required): '+$dest)
}finally{if($locked){$lock.ReleaseMutex()};$lock.Dispose()}
