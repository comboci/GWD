[CmdletBinding()]
param([Parameter(Mandatory)][string]$RequestPath)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
try {
    $request=Get-Content -LiteralPath $RequestPath -Raw|ConvertFrom-Json
    $source=[string]$request.Source
    $destination=[string]$request.Destination
    foreach($path in @($source,$destination)){
        if($path -notmatch '^[A-Za-z]:[\\/]'){throw 'Only absolute local drive paths are accepted.'}
        $parent=[IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($path))
        if([IO.DriveInfo]::new([IO.Path]::GetPathRoot($parent)).DriveType -ne [IO.DriveType]::Fixed){throw 'Fixed local drive required.'}
        $dir=[IO.DirectoryInfo]::new($parent)
        while($null -ne $dir){
            if(-not $dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)){throw 'Invalid or linked snapshot directory.'}
            $dir=$dir.Parent
        }
    }
    $item=Get-Item -LiteralPath $source -Force
    if($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -lt 100){throw 'Invalid SQLite source.'}
    . "$PSScriptRoot\Gwd.SQLiteBackup.ps1"
    Assert-GwdSqliteRegularSidecars $source
    Initialize-GwdSqliteBackup
    [GwdSQLiteOnlineBackupV339]::Snapshot($source,$destination,120000)
    Write-Output 'GWD_SQLITE_ONLINE_SNAPSHOT_OK'
    exit 0
}catch{
    Write-Error -ErrorAction Continue $_
    exit 1
}
