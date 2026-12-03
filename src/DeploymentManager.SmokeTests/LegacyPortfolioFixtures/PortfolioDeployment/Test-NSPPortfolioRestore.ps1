[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$BackupFolder,
    [Parameter(Mandatory)][string]$RestoreRoot,
    [string]$SqlInstance='localhost',
    [string]$ExpectedBackupManifestHash='',
    [switch]$Apply
)
. "$PSScriptRoot\NSPPortfolio.Common.ps1"
. "$PSScriptRoot\NSPPortfolio.Sql.ps1"
Assert-NspLocalSql $SqlInstance
$BackupFolder=Get-SafeLocalPath $BackupFolder;$RestoreRoot=Get-SafeLocalPath $RestoreRoot
Assert-SeparatePaths @($BackupFolder,$RestoreRoot)
$manifestPath=Join-Path $BackupFolder 'backup-manifest.json'
$m=Read-NspVerifiedManifest $manifestPath $ExpectedBackupManifestHash
if($null -ne $m.PSObject.Properties['provider'] -and $m.provider -cne 'SqlServer'){throw 'Backup provider is not SQL Server.'}
if($m.contract -ne 1 -or $m.database -cne 'NSPPortfolio' -or $m.schema -ne 3){throw 'Invalid Portfolio backup manifest.'}
Assert-NspInventory $BackupFolder $m.files 'backup-manifest.json'
$bak=Join-Path $BackupFolder 'NSPPortfolio.bak'
if(-not(Test-Path -LiteralPath $bak -PathType Leaf)){throw 'Backup SQL file missing.'}
if(Test-Path -LiteralPath $RestoreRoot){throw 'Use a new empty isolated restore directory (no overwriting existing files).'}
if($Apply){Assert-Administrator}
$lock=[Threading.Mutex]::new($false,'Global\NSPPortfolioDeploymentV1');$locked=$false;$backupLease=$null
try{
    $locked=$lock.WaitOne(0);if(-not $locked){throw 'Another Portfolio deployment is active.'}
    $m=Read-NspVerifiedManifest $manifestPath $ExpectedBackupManifestHash
    if(($null -ne $m.PSObject.Properties['provider'] -and $m.provider -cne 'SqlServer') -or $m.contract -ne 1 -or $m.database -cne 'NSPPortfolio' -or $m.schema -ne 3){throw 'Wrong SQL backup contract/provider.'}
    Assert-NspInventory $BackupFolder $m.files 'backup-manifest.json'
    $entry=@($m.files|Where-Object {$_.path -ceq 'NSPPortfolio.bak'})
    if($entry.Count -ne 1){throw 'Canonical SQL backup entry missing or ambiguous.'}
    $backupLease=[IO.File]::Open($bak,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    $sha=[Security.Cryptography.SHA256]::Create()
    try{$actualHash=[BitConverter]::ToString($sha.ComputeHash($backupLease)).Replace('-','').ToLowerInvariant()}finally{$sha.Dispose()}
    if($actualHash -cne $entry[0].sha256 -or $backupLease.Length -ne [long]$entry[0].bytes){throw 'SQL backup changed after receipt validation.'}
    if(Test-Path -LiteralPath $RestoreRoot){throw 'Restore directory is no longer new.'}
    $sm=Open-NspIis
    try{Assert-NspIsolatedRecoveryPaths $sm $RestoreRoot $BackupFolder}finally{$sm.Dispose()}
    $id=[guid]::NewGuid().ToString('N').Substring(0,12)
    $database='NSPPortfolio_Restore_'+$id
    # Confirm the backup header belongs to the expected source database before creating anything.
    $db=Open-NspSql $SqlInstance
    try{
        $check=Get-NspSqlTable $db 'SELECT DB_ID(@db) AS Id;' @{'@db'=$database}
        if(-not($check.Rows[0].IsNull('Id'))){throw 'Restore database already exists.'}
        Invoke-NspSql $db 'RESTORE VERIFYONLY FROM DISK=@file WITH CHECKSUM;' @{'@file'=$bak} 3600
        $header=Get-NspSqlTable $db 'RESTORE HEADERONLY FROM DISK=@file;' @{'@file'=$bak}
        if($header.Rows.Count -ne 1 -or [string]$header.Rows[0].DatabaseName -cne 'NSPPortfolio' -or
           [int]$header.Rows[0].BackupType -ne 1 -or [int]$header.Rows[0].Position -ne 1 -or
           -not [bool]$header.Rows[0].HasBackupChecksums -or -not [bool]$header.Rows[0].IsCopyOnly){throw 'Unexpected backup source or backup type.'}
        $list=Get-NspSqlTable $db 'RESTORE FILELISTONLY FROM DISK=@file;' @{'@file'=$bak}
        if($list.Rows.Count -lt 2){throw 'Unexpected SQL file list.'}
        if(@($list.Rows|Where-Object {[string]$_.Type -notin @('D','L')}).Count){throw 'Unsupported SQL file type; manual restore required.'}
        if(-not $Apply){Write-Output 'PLAN: restore into a NEW NSPPortfolio_Restore_<random> database and new directory; NEVER replace NSPPortfolio or any other existing database.';return}
        if(Test-Path -LiteralPath $RestoreRoot){throw 'Restore directory is no longer new.'}
        [void](New-Item -ItemType Directory -Path $RestoreRoot)
        Grant-NspSqlServiceDirectory $SqlInstance $RestoreRoot
        Copy-NspVerifiedAssets (Join-Path $BackupFolder 'assets') (Join-Path $RestoreRoot 'assets')
        Assert-NspRestoredAssetInventory (Join-Path $RestoreRoot 'assets') $m.files
        $moves=@();$expectedPaths=@();$i=0
        foreach($row in $list.Rows){
            $kind=[string]$row.Type
            if($kind -notin @('D','L')){throw 'Unsupported SQL file type; manual restore required.'}
            $ext=if($kind -eq 'L'){'.ldf'}elseif($i -eq 0){'.mdf'}else{'.ndf'}
            $physical=Join-Path $RestoreRoot ('file-'+$i+$ext)
            if(Test-Path -LiteralPath $physical){throw 'Restore file already exists.'}
            $moves+='MOVE '+(Quote-NspSqlString ([string]$row.LogicalName))+' TO '+(Quote-NspSqlString $physical)
            $expectedPaths+=$physical
            $i++
        }
        # Validated generated database identifier; no REPLACE, no production DB.
        $statement='RESTORE DATABASE ['+$database+'] FROM DISK=@file WITH FILE=1,CHECKSUM,RECOVERY,RESTRICTED_USER,'+($moves -join ',')+';'
        Invoke-NspSql $db $statement @{'@file'=$bak} 3600
        $relocated=Get-NspSqlTable $db 'SELECT d.state_desc,d.user_access_desc,f.physical_name FROM sys.databases d JOIN sys.master_files f ON d.database_id=f.database_id WHERE d.name=@db;' @{'@db'=$database}
        if($relocated.Rows.Count -ne $expectedPaths.Count){throw 'Restored SQL file inventory differs from plan.'}
        $seen=@{}
        foreach($row in $relocated.Rows){
            $physical=[IO.Path]::GetFullPath([string]$row.physical_name)
            if([string]$row.state_desc -cne 'ONLINE' -or [string]$row.user_access_desc -cne 'RESTRICTED_USER' -or
                $physical -notin $expectedPaths -or $seen.ContainsKey($physical)){throw 'Restored SQL isolation or physical file placement differs from plan.'}
            $seen[$physical]=$true
        }
    }finally{$db.Dispose()}
    $restored=Open-NspSql $SqlInstance $database
    try{
        Assert-NspSchema $restored $database
        Invoke-NspSql $restored 'DBCC CHECKDB WITH NO_INFOMSGS;' @{} 3600
        $assets=Get-NspSqlTable $restored 'SELECT Sha256,MediaType,Bytes FROM dbo.PB_Asset;'
        $map=@{'image/png'='png';'image/jpeg'='jpg';'image/webp'='webp';'image/gif'='gif'}
        foreach($row in $assets.Rows){
            $hash=([string]$row.Sha256).Trim()
            if($hash -notmatch '^[a-f0-9]{64}$' -or -not $map.ContainsKey([string]$row.MediaType)){throw 'Invalid restored asset identity.'}
            $file=Join-Path (Join-Path (Join-Path $RestoreRoot 'assets') $hash.Substring(0,2)) ($hash+'.'+$map[[string]$row.MediaType])
            $item=Get-Item -LiteralPath $file
            if($item.Length -ne [long]$row.Bytes -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -cne $hash){throw 'Restored asset missing or corrupt.'}
        }
        Assert-NspRestoredAssetInventory (Join-Path $RestoreRoot 'assets') $m.files
        Write-Output ('Restore drill PASS: '+$database+' / '+$assets.Rows.Count+' asset records. Retained for inspection; no production cutover or DROP performed.')
    }finally{$restored.Dispose()}
}finally{if($null -ne $backupLease){$backupLease.Dispose()};if($locked){$lock.ReleaseMutex()};$lock.Dispose()}
