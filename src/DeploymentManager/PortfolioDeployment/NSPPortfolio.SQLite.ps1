# V339 SQLite recovery helpers. The native integrity check runs only
# on a copied database or backup, never the active production database.
. "$PSScriptRoot\NSPPortfolio.Common.ps1"
. "$PSScriptRoot\Gwd.SQLiteBackup.ps1"
function Assert-NspSqliteLiveFile([string]$Path) {
    $parent=Get-SafeLocalPath (Split-Path -Parent $Path)
    if([IO.DriveInfo]::new([IO.Path]::GetPathRoot($parent)).DriveType -ne [IO.DriveType]::Fixed){throw 'SQLite requires a fixed local drive.'}
    $item=Get-Item -LiteralPath $Path -Force
    if($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -lt 100){throw 'SQLite database missing or unsafe.'}
    foreach($suffix in @('-wal','-shm','-journal')){
        $side=Get-Item -LiteralPath ($Path+$suffix) -Force -ErrorAction SilentlyContinue
        if($null -ne $side -and ($side.PSIsContainer -or ($side.Attributes -band [IO.FileAttributes]::ReparsePoint))){throw 'Unsafe SQLite sidecar path.'}
    }
}
function Copy-NspSqliteOnlineFile([string]$Source,[string]$Destination) {
    Assert-NspSqliteLiveFile $Source
    [void](Get-SafeLocalPath (Split-Path -Parent $Destination))
    Assert-SeparatePaths @((Split-Path -Parent $Source),(Split-Path -Parent $Destination))
    Initialize-GwdSqliteBackup
    [GwdSQLiteOnlineBackupV339]::Snapshot($Source,$Destination,120000)
    Assert-NspSqliteColdFile $Destination
}
function Assert-NspSqliteColdFile([string]$Path) {
    $parent=Get-SafeLocalPath (Split-Path -Parent $Path)
    if([IO.DriveInfo]::new([IO.Path]::GetPathRoot($parent)).DriveType -ne [IO.DriveType]::Fixed){throw 'SQLite requires a fixed local drive.'}
    $item=Get-Item -LiteralPath $Path
    if($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -lt 100){throw 'SQLite database missing or unsafe.'}
    foreach($suffix in @('-wal','-shm','-journal')){
        if(Test-Path -LiteralPath ($Path+$suffix)){throw ('SQLite sidecar present: '+$suffix+'. Clean shutdown/checkpoint is required. GWD never deletes sidecars.')}
    }
}
function Assert-NspSqliteHeader($Stream) {
    $header=New-Object byte[] 16
    if($Stream.Read($header,0,16) -ne 16 -or [Text.Encoding]::ASCII.GetString($header) -cne ("SQLite format 3"+[char]0)){throw 'Invalid SQLite database header.'}
    $Stream.Position=0
}
function Test-NspSqliteColdAccess([string]$Source) {
    Assert-NspSqliteColdFile $Source
    $s=[IO.File]::Open($Source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
    try{Assert-NspSqliteHeader $s;Assert-NspSqliteColdFile $Source}finally{$s.Dispose()}
}
function Copy-NspSqliteColdFile([string]$Source,[string]$Destination) {
    Assert-NspSqliteColdFile $Source
    [void](Get-SafeLocalPath (Split-Path -Parent $Destination))
    if(Test-Path -LiteralPath $Destination){throw 'SQLite destination already exists.'}
    $s=[IO.File]::Open($Source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::None)
    try{
        Assert-NspSqliteHeader $s
        Assert-NspSqliteColdFile $Source
        $d=[IO.File]::Open($Destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try{$s.CopyTo($d);$d.Flush($true)}finally{$d.Dispose()}
        $s.Position=0
        $sha=[Security.Cryptography.SHA256]::Create()
        try{$expected=[BitConverter]::ToString($sha.ComputeHash($s)).Replace('-','')}finally{$sha.Dispose()}
        if((Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash -ine $expected){throw 'SQLite snapshot copy hash mismatch.'}
        Assert-NspSqliteColdFile $Source
    }finally{$s.Dispose()}
}
function Assert-NspSqliteIntegrity([string]$Path,[string]$AssetRoot='') {
    Assert-NspSqliteColdFile $Path
    if(-not ('GwdColdSqliteIntegrityV338' -as [type])){
        # Only the Windows system SQLite DLL, never a backup/package binary.
        # Missing DLL or unsupported entrypoint fails closed.
        Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
public static class GwdColdSqliteIntegrityV338 {
    const string Dll = "winsqlite3.dll";
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int count, out IntPtr stmt, IntPtr tail);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_text(IntPtr stmt, int column);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_column_int(IntPtr stmt, int column);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern long sqlite3_column_int64(IntPtr stmt, int column);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr stmt);
    static byte[] Utf8(string s) { return Encoding.UTF8.GetBytes(s + "\0"); }
    static void Check(IntPtr db, string sql, int mode, int expected=0) {
        IntPtr stmt=IntPtr.Zero;
        try {
            if(sqlite3_prepare_v2(db,Utf8(sql),-1,out stmt,IntPtr.Zero)!=0 || stmt==IntPtr.Zero)
                throw new IOException("SQLite verification query could not be prepared.");
            int rc=sqlite3_step(stmt);
            if(mode==0) {
                if(rc!=100 || Marshal.PtrToStringAnsi(sqlite3_column_text(stmt,0))!="ok" || sqlite3_step(stmt)!=101)
                    throw new IOException("SQLite integrity_check did not return exactly ok.");
            } else if(mode==1) {
                if(rc!=101) throw new IOException("SQLite foreign_key_check failed.");
            } else if(rc!=100 || sqlite3_column_int(stmt,0)!=expected || sqlite3_step(stmt)!=101)
                throw new IOException("SQLite Schema 3 contract verification failed.");
        } finally { if(stmt!=IntPtr.Zero) sqlite3_finalize(stmt); }
    }
    static void CheckAssets(IntPtr db,string assetRoot) {
        IntPtr stmt=IntPtr.Zero;
        try {
            if(sqlite3_prepare_v2(db,Utf8("SELECT Sha256,MediaType,Bytes FROM PB_Asset"),-1,out stmt,IntPtr.Zero)!=0 || stmt==IntPtr.Zero)
                throw new IOException("SQLite asset query failed.");
            int rc;
            while((rc=sqlite3_step(stmt))==100) {
                string hash=Marshal.PtrToStringAnsi(sqlite3_column_text(stmt,0));
                string media=Marshal.PtrToStringAnsi(sqlite3_column_text(stmt,1));
                long bytes=sqlite3_column_int64(stmt,2);
                string ext=media=="image/png"?"png":media=="image/jpeg"?"jpg":media=="image/webp"?"webp":media=="image/gif"?"gif":null;
                if(hash==null || !Regex.IsMatch(hash,@"\A[a-f0-9]{64}\z") || ext==null || bytes<=0)
                    throw new IOException("Invalid SQLite asset identity.");
                string folder=Path.Combine(assetRoot,hash.Substring(0,2));
                string file=Path.Combine(folder,hash+"."+ext);
                if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0 || (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0)
                    throw new IOException("Unsafe SQLite asset path.");
                using(var stream=File.Open(file,FileMode.Open,FileAccess.Read,FileShare.Read))
                using(var sha=SHA256.Create()) {
                    if(stream.Length!=bytes || BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant()!=hash)
                        throw new IOException("SQLite referenced asset missing or corrupt.");
                }
            }
            if(rc!=101) throw new IOException("SQLite asset enumeration failed.");
        } finally { if(stmt!=IntPtr.Zero) sqlite3_finalize(stmt); }
    }
    public static void Verify(string path,string assetRoot) {
        IntPtr db=IntPtr.Zero;
        string uri=new Uri(Path.GetFullPath(path)).AbsoluteUri+"?mode=ro&immutable=1";
        try {
            if(sqlite3_open_v2(Utf8(uri),out db,1|64,IntPtr.Zero)!=0)
                throw new IOException("SQLite snapshot could not be opened read-only.");
            Check(db,"PRAGMA integrity_check",0);
            Check(db,"PRAGMA foreign_key_check",1);
            Check(db,"PRAGMA application_id",2,1314082896);
            Check(db,"PRAGMA user_version",2,3);
            Check(db,"SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('PB_Schema','PB_Workspace','PB_Project','PB_Portfolio','PB_Page','PB_Asset','PB_ProjectAsset','PB_Backup')",2,8);
            Check(db,"SELECT CASE WHEN count(*)=3 AND sum(CASE WHEN Version IN (1,2,3) THEN 1 ELSE 0 END)=3 THEN 1 ELSE 0 END FROM PB_Schema",2,1);
            if(!String.IsNullOrEmpty(assetRoot)) CheckAssets(db,assetRoot);
        } finally { if(db!=IntPtr.Zero) sqlite3_close(db); }
    }
}
'@ -ErrorAction Stop
    }
    $hash=(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if($AssetRoot){$AssetRoot=Get-SafeLocalPath $AssetRoot;[void]@(Get-SafeTreeFiles $AssetRoot)}
    [GwdColdSqliteIntegrityV338]::Verify($Path,$AssetRoot)
    Assert-NspSqliteColdFile $Path
    if((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -cne $hash){throw 'SQLite integrity check changed snapshot bytes.'}
}
function Copy-NspSqliteAssets([string]$Source,[string]$Target) {
    Copy-NspVerifiedAssets $Source $Target
}
function Read-NspSqliteBackup([string]$Root,[string]$ExpectedHash='') {
    $Root=Get-SafeLocalPath $Root
    $manifestPath=Join-Path $Root 'backup-manifest.json'
    $m=Read-NspVerifiedManifest $manifestPath $ExpectedHash
    Assert-NspSqliteBackupPayload $Root $m
    return $m
}
function Assert-NspSqliteBackupPayload([string]$Root,$m) {
    $Root=Get-SafeLocalPath $Root
    if($m.contract -ne 1 -or $m.provider -cne 'SQLite' -or $m.database -cne 'NSPPortfolio' -or $m.schema -ne 3){throw 'Wrong SQLite backup contract/provider.'}
    Assert-NspInventory $Root $m.files 'backup-manifest.json'
    if(@($m.files|Where-Object {$_.path -ceq 'database/Portfolio.db'}).Count -ne 1){throw 'Canonical SQLite database missing.'}
    foreach($row in @($m.files)){
        if($row.path -ceq 'database/Portfolio.db'){continue}
        if($row.path -cnotmatch '^assets/([a-f0-9]{2})/([a-f0-9]{64})\.(png|jpg|webp|gif)$' -or $Matches[1] -cne $Matches[2].Substring(0,2) -or $row.sha256 -cne $Matches[2]){
            throw 'Unexpected backup asset identity.'
        }
    }
    if(-not(Test-Path -LiteralPath (Join-Path $Root 'assets') -PathType Container)){throw 'Backup assets directory missing.'}
    Assert-NspSqliteIntegrity (Join-Path $Root 'database/Portfolio.db') (Join-Path $Root 'assets')
}
