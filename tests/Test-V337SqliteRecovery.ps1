# Windows-only isolated fixture: no IIS, real SQLite native verification.
# Run in Windows PowerShell 5.1 from a checkout. All data are synthetic.
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. "$PSScriptRoot\..\src\DeploymentManager\PortfolioDeployment\NSPPortfolio.SQLite.ps1"
$root=Join-Path ([IO.Path]::GetTempPath()) ('GwdV339Sqlite-'+[guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $root)
$script:passed=0
function Check([bool]$ok,[string]$name){if(-not $ok){throw $name};$script:passed++;Write-Output "PASS $name"}
function Reject([scriptblock]$action,[string]$name){$failed=$false;try{& $action}catch{$failed=$true};Check $failed $name}
try {
    # SQLite Schema 3 fixture, generated from Portfolio main f4fe846fb246cca59d1c1af32aa66f8119a37015; one asset row.
    $bytes=[Convert]::FromBase64String('H4sIAAAAAAAC/+1aT3PbRBTftVOrSeumaSmidTPZwGhiTRTqP6nTNKSDYyutp47s2g4kHPDIltKq8b/YSkuY4eCkDHDjO8AZPkCPfABm4Bv0AgcuXBhmuLCSJXslO0lLAkPH+2xpd9++t7Pap7fvp93NP0hruoq26s2qrKMo8AAIwfsIAQAm8HUd9MiPrxGiDPHlNTJSPpsFg2kCvPvpzhmc8cEXRjkA/4J/wN/hb/CXDoPSf0BvGaZ8Yxzfxs/j27mzhkEMq4x4DKN64c8A2+QFTii9/uT3esF0JBSJzYXC+O/3OIvQWTQ0PHTQhvZlMc0/DuAGMOaH/VUPw3IcfJbR5VJFza4UP6w3t1sNuezIexM5MV4QUSG+khYRWRNMKSglFcS7Yg5JmQKS1tNplM2l1uK5TXRf3ESJe2LiPpZaDvMCyqlPtJZWr/WrdMTs+jumdFbeq9RlBRXEjYJb8nGrXis+kSuaErTEeKyx3lBkXVXi+rpedqklxdX4erqAgi29uaVrVTU4w23OcdU5TkHcvdvc2m1ua0aYqdWfzhAtrew5mxFQWm7pSa21nWmoTVk3nsUQ4NscZNipKbh/1R7IfPmRWpW7GY97CDvs4Adqc/CIEIMooHijUdFO4cF46v9D7v/wTwzidgF4AX/AyXv49+/T9hmGXZyG7VGtpqifpDaK+PXPNuuP1bJezNZbmuFGPdZZy1NSUlLcQIOlUUZCPXbQZgsphW9/7GXY6Wl4wNieaEn1cmfcvmi3k7Imm0QmnTYEVlKS4YKDfVKSq6p7duj2z+3Opzc38dERH3t3GgJzMFs7FYzni/KuXjfL5GCFe3kGW8FAgWCM+v9QE7U/xX/U/tT/KQ2v/3tBCIBfwfc4CR4n/9lZhl3mYJsjoVu9qW/VK1rdAd5s5vlB8K1PwwZwdkXQAiopRSDB3ALjY+9zR2GdbsthsjS2f8VnftgeVLso0K4j86N9SLC/Q0dCQgEdK/CKOJHAmMSg4LEQ0GomJ6buSs4qHuXEVTEnSgkx78SyvDHISTEt4l4l4vlEPCny1P+p/1P70/hPaXj9fwS8A+BP8Bso4MwSZiw5RPZ95xl2chIeFO3QGW+1VN1OL7lDpskN5h/JkZuxl14+sZZxK2rtof7IUuaXY/M4yq2piiYX9hp9QXNlT1dbhy0dm5V3Qlg/0VRPZ6Fl9xzDRgOwzZPYR36oOmAPLk8MQjyknA12MM+Bcyyo4cI8c2M+Nh44CvMYbYetzIWD0ijDBgLwi0AX6WC2lfhJY2HbXjQM3N+XYxAM0dOTgqGCpldeCQ0Zz0LuA3SsTbJT+Y5xMznk2BXoSvB8p52+3YdeW72qXmMk39qQGAjNSDseDtNIsT7INgAFD4ZvdP6ndOL5H8JvAf5T+p/SR9DX9k/B6VJJjiqL82E5JEfnSwtKKRJTwjcjpVs3w1u3FKW8UAort+RoTJVLcmk+uqiWQ4sLZTWmxCILEXl+UaviGexGo/Yw0Nv/HzPt/xzgP6XXi5Ijbf/oSd8JP/wSeIEE4I9Agl+ftEv7CxcYdnYWPuNce202YiSLVw7Zdevgx5fFIqb0S4DNw6I1oX8qKyrONsjWXa2QMJk3Arm5H7c87mMfzB6/mWdqkzt6JuPNG34fm5g8Qr2nZ+Yu0+9/+v1P7U/tT2l48b8HvA3gV/h2bWBMVybMk2yfs3ZMX5HL27uNbuaqO4532ORJQHKhJ75eyKQkrLMmSoXBuyHd04SHng/8J4cBrXWg/iN8p7VAJKCc/DRTq+z1r0nZ7YTsg41dQRQMCWFjcekiwy7Owvbl/jNRnZiNkYKLxR5+MKqr4jwY1cEcJCih8Z/6P7X/kM//cAnA7+ASHY1Xop3LDBudgu1JYsbuhL5iTi2rNb1bvj5gonZIWrO0FTgd8Sgp5hMCDqVGymcv+YzP600zElufdy11Z1etld3Fa46o7KoM1nDUFXCJ7v8POf0NRPl5+wA4AAA=')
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
    Check $true 'valid manifest and schema3 asset linkage verified'
    $missing=Join-Path $root 'missing-assets';[void](New-Item -ItemType Directory -Path $missing)
    Reject {Assert-NspSqliteIntegrity $snapshot $missing} 'missing referenced asset rejected'
    Reject {Read-NspSqliteBackup $backup ('0'*64)} 'stale manifest proof rejected'
    [IO.File]::AppendAllText((Join-Path (Join-Path (Join-Path $backup 'assets') $digest.Substring(0,2)) ($digest+'.png')),'tampered')
    Reject {Read-NspSqliteBackup $backup $manifestHash} 'tampered asset rejected'
    Reject {Assert-NspSqliteIntegrity $snapshot (Join-Path $backup 'assets')} 'referenced asset hash mismatch rejected'
    Check ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ceq $sourceHash) 'original database unchanged'
    # Execute the actual Windows native backup helper while a synthetic WAL
    # writer remains connected. Never run this fixture against production.
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
public sealed class GwdV339TestWriter : IDisposable {
    const string Dll="winsqlite3.dll";
    IntPtr db;
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_exec(IntPtr db,byte[] sql,IntPtr callback,IntPtr arg,IntPtr error);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int count,out IntPtr stmt,IntPtr tail);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_column_int(IntPtr stmt,int column);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr stmt);
    static byte[] Utf8(string s){return Encoding.UTF8.GetBytes(s+"\0");}
    public GwdV339TestWriter(string path,bool writable){
        int rc=sqlite3_open_v2(Utf8(path),out db,writable?2:1,IntPtr.Zero);
        if(rc!=0){Dispose();throw new IOException("Fixture open failed: "+rc);}
    }
    public void Exec(string sql){
        int rc=sqlite3_exec(db,Utf8(sql),IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
        if(rc!=0)throw new IOException("Fixture write failed: "+rc);
    }
    public int Scalar(string sql){
        IntPtr stmt=IntPtr.Zero;
        try{
            if(sqlite3_prepare_v2(db,Utf8(sql),-1,out stmt,IntPtr.Zero)!=0||sqlite3_step(stmt)!=100)
                throw new IOException("Fixture read failed.");
            int result=sqlite3_column_int(stmt,0);
            if(sqlite3_step(stmt)!=101)throw new IOException("Unexpected fixture row count.");
            return result;
        }finally{if(stmt!=IntPtr.Zero)sqlite3_finalize(stmt);}
    }
    public void Dispose(){if(db!=IntPtr.Zero){sqlite3_close(db);db=IntPtr.Zero;}}
}
'@ -ErrorAction Stop
    $onlineRoot=Join-Path $root 'online'
    [void](New-Item -ItemType Directory -Path $onlineRoot)
    $online=Join-Path $onlineRoot 'Portfolio.db'
    $writer=[GwdV339TestWriter]::new($source,$true)
    try{
        $writer.Exec("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; CREATE TABLE GwdV339Fixture(Id INTEGER PRIMARY KEY);")
        $writer.Exec("INSERT INTO GwdV339Fixture VALUES(1);")
        Check ((Get-Item -LiteralPath ($source+'-wal')).Length -gt 0) 'committed WAL present'
        $mainHash=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
        $walHash=(Get-FileHash -LiteralPath ($source+'-wal') -Algorithm SHA256).Hash
        $writer.Exec("BEGIN IMMEDIATE; INSERT INTO GwdV339Fixture VALUES(2);")
        Copy-NspSqliteOnlineFile $source $online
        Assert-NspSqliteIntegrity $online $assets
        $reader=[GwdV339TestWriter]::new($online,$false)
        try{
            Check ($reader.Scalar("SELECT COUNT(*) FROM GwdV339Fixture WHERE Id=1") -eq 1) 'committed WAL row backed up'
            Check ($reader.Scalar("SELECT COUNT(*) FROM GwdV339Fixture WHERE Id=2") -eq 0) 'uncommitted WAL row excluded'
        }finally{$reader.Dispose()}
        Check ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ceq $mainHash) 'online backup main database unchanged'
        Check ((Get-FileHash -LiteralPath ($source+'-wal') -Algorithm SHA256).Hash -ceq $walHash) 'online backup WAL unchanged'
        Reject {Copy-NspSqliteOnlineFile $source $online} 'online destination already exists'
        # Exercise the actual generic entry point in a new Windows PowerShell process
        # while the original writer and uncommitted transaction remain active.
        $genericRoot=Join-Path $root 'generic-online'
        [void](New-Item -ItemType Directory -Path $genericRoot)
        $genericSnapshot=Join-Path $genericRoot 'snapshot.db'
        $genericRequest=Join-Path $root 'generic-request.json'
        @{Source=$source;Destination=$genericSnapshot}|ConvertTo-Json|Set-Content -LiteralPath $genericRequest -Encoding UTF8
        $genericScript=Join-Path $PSScriptRoot '..\src\DeploymentManager\PortfolioDeployment\Invoke-GwdSqliteOnlineBackup.ps1'
        $windowsPowerShell=Join-Path $env:windir 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $output=@(& $windowsPowerShell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $genericScript -RequestPath $genericRequest)
        if($LASTEXITCODE -ne 0){throw 'Generic SQLite online entry point failed.'}
        Check (@($output|Where-Object {$_ -ceq 'GWD_SQLITE_ONLINE_SNAPSHOT_OK'}).Count -eq 1) 'generic entry point unique completion receipt'
        $genericReader=[GwdV339TestWriter]::new($genericSnapshot,$false)
        try{
            Check ($genericReader.Scalar("SELECT COUNT(*) FROM GwdV339Fixture WHERE Id=1") -eq 1) 'generic entry point includes committed WAL row'
            Check ($genericReader.Scalar("SELECT COUNT(*) FROM GwdV339Fixture WHERE Id=2") -eq 0) 'generic entry point excludes uncommitted WAL row'
        }finally{$genericReader.Dispose()}
        $writer.Exec("ROLLBACK;")
    }finally{$writer.Dispose()}
    Write-Output "$script:passed isolated SQLite helper checks passed. Real IIS/Portfolio acceptance remains separate."
}finally{Remove-Item -LiteralPath $root -Recurse -Force}
