# Windows-only isolated fixture: no IIS, real SQLite native verification.
# Run in Windows PowerShell 5.1 from a checkout. All data are synthetic.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. "$PSScriptRoot\..\src\DeploymentManager\PortfolioDeployment\NSPPortfolio.SQLite.ps1"
$root=Join-Path ([IO.Path]::GetTempPath()) ('GwdV337Sqlite-'+[guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $root)
$script:passed=0
function Check([bool]$ok,[string]$name){if(-not $ok){throw $name};$script:passed++;Write-Output "PASS $name"}
function Reject([scriptblock]$action,[string]$name){$failed=$false;try{& $action}catch{$failed=$true};Check $failed $name}
try {
    # SQLite fixture, 512-byte pages, one application table, one row.
    $bytes=[Convert]::FromBase64String('H4sIAAAAAAAC/wsO9MksSVVIyy/KTSxRMGZgYmBkZHBQUGBgADIhGAYYgZgFjU8IMDHoVRXyghQzLmAAolFAIohjZBeXlmZsFC5JTMpJda1IzC2AU0zOQa6OIa4KIY5OPq4KUEENzxQFT78QV3fXIIWAIE9fx6BIBW/XSB2FgMTKnPzEFIUQ14gQBT9/IA718dGExM1rBiAaBcMbCDMyM+i6h7sohBkbmyukZVaUlBalAgAq/Zw0AAQAAA==')
    $source=Join-Path $root 'source.db'
    $mem=[IO.MemoryStream]::new($bytes)
    $gzip=[IO.Compression.GZipStream]::new($mem,[IO.Compression.CompressionMode]::Decompress)
    $out=[IO.File]::Open($source,[IO.FileMode]::CreateNew)
    try{$gzip.CopyTo($out)}finally{$out.Dispose();$gzip.Dispose();$mem.Dispose()}
    $sourceHash=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    $backup=Join-Path $root 'backup'
    [void](New-Item -ItemType Directory -Path (Join-Path $backup 'database'))
    $snapshot=Join-Path $backup 'database/Portfolio.db'
    Test-NspSqliteColdAccess $source
    Copy-NspSqliteColdFile $source $snapshot
    Assert-NspSqliteIntegrity $snapshot
    Check ((Get-FileHash -LiteralPath $snapshot -Algorithm SHA256).Hash -ceq $sourceHash) 'native integrity and exact cold copy'
    Reject {Copy-NspSqliteColdFile $source $snapshot} 'existing destination rejected'
    [IO.File]::WriteAllText($source+'-wal','synthetic sidecar')
    Reject {Test-NspSqliteColdAccess $source} 'WAL sidecar rejected'
    Remove-Item -LiteralPath ($source+'-wal')
    $handle=[IO.File]::Open($source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
    try{Reject {Test-NspSqliteColdAccess $source} 'open database handle rejected'}finally{$handle.Dispose()}
    $bad=Join-Path $root 'corrupt.db'
    $corrupt=[IO.File]::ReadAllBytes($source);$corrupt[100]=255;[IO.File]::WriteAllBytes($bad,$corrupt)
    Reject {Assert-NspSqliteIntegrity $bad} 'corrupted SQLite pages rejected'
    $assets=Join-Path $root 'source-assets'
    [void](New-Item -ItemType Directory -Path $assets)
    $tmp=Join-Path $root 'asset-fixture'
    [IO.File]::WriteAllText($tmp,'synthetic immutable content')
    $digest=(Get-FileHash -LiteralPath $tmp -Algorithm SHA256).Hash.ToLowerInvariant()
    $sub=Join-Path $assets $digest.Substring(0,2);[void](New-Item -ItemType Directory -Path $sub)
    $asset=Join-Path $sub ($digest+'.png')
    [IO.File]::Copy($tmp,$asset,$false)
    Copy-NspSqliteAssets $assets (Join-Path $backup 'assets')
    Check (Test-Path -LiteralPath (Join-Path (Join-Path (Join-Path $backup 'assets') $digest.Substring(0,2)) ($digest+'.png'))) 'verified asset copy'
    $manifest=[ordered]@{contract=1;provider='SQLite';database='NSPPortfolio';schema=3;files=@(Get-NspInventory $backup 'backup-manifest.json')}
    $manifestFile=Join-Path $backup 'backup-manifest.json'
    $manifest|ConvertTo-Json -Depth 6|Set-Content -LiteralPath $manifestFile -Encoding UTF8
    $manifestHash=(Get-FileHash -LiteralPath $manifestFile -Algorithm SHA256).Hash
    [void](Read-NspSqliteBackup $backup $manifestHash)
    Check $true 'valid manifest and snapshot verified'
    Reject {Read-NspSqliteBackup $backup ('0'*64)} 'stale manifest proof rejected'
    [IO.File]::AppendAllText((Join-Path (Join-Path (Join-Path $backup 'assets') $digest.Substring(0,2)) ($digest+'.png')),'tampered')
    Reject {Read-NspSqliteBackup $backup $manifestHash} 'tampered asset rejected'
    Check ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ceq $sourceHash) 'original database unchanged'
    Write-Output "$script:passed isolated SQLite helper checks passed. Real IIS/Portfolio acceptance remains separate."
}finally{Remove-Item -LiteralPath $root -Recurse -Force}
