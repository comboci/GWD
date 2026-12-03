# V339: provider-neutral native SQLite Online Backup API.
# Trusted embedded helper; no source checkpoint, SQL write, raw WAL copy or
# source immutable flag. The adapter supplies a validated local path.
function Assert-GwdSqliteRegularSidecars([string]$Path) {
    foreach($suffix in @('-wal','-shm','-journal')){
        try{$item=Get-Item -LiteralPath ($Path+$suffix) -Force -ErrorAction Stop}
        catch [System.Management.Automation.ItemNotFoundException]{continue}
        if($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)){
            throw 'Unsafe SQLite transaction sidecar path.'
        }
    }
}
function Initialize-GwdSqliteBackup {
    if(-not ('GwdSQLiteOnlineBackupV339' -as [type])){
        Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Diagnostics;
using System.Runtime.InteropServices;
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
public static class GwdSQLiteOnlineBackupV339 {
    const string Dll = "winsqlite3.dll";
    const int OK=0, BUSY=5, LOCKED=6, ROW=100, DONE=101;
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_libversion_number();
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_close(IntPtr db);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_busy_timeout(IntPtr db,int ms);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_backup_init(IntPtr dest,byte[] destName,IntPtr source,byte[] sourceName);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_backup_step(IntPtr backup,int pages);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_backup_finish(IntPtr backup);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int count,out IntPtr stmt,IntPtr tail);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern IntPtr sqlite3_column_text(IntPtr stmt,int column);
    [DllImport(Dll, CallingConvention=CallingConvention.Cdecl)]
    static extern int sqlite3_finalize(IntPtr stmt);
    static byte[] Utf8(string s){return Encoding.UTF8.GetBytes(s+"\0");}
    static void Check(int rc,string stage){
        if(rc!=OK)throw new IOException("SQLite "+stage+" failed (code "+rc+").");
    }
    public static void RequireVersion(){
        if(sqlite3_libversion_number()<3022000)
            throw new IOException("System SQLite 3.22+ required for read-only WAL backup.");
    }
    static void DestinationDeleteJournal(IntPtr db){
        IntPtr stmt=IntPtr.Zero;
        try {
            Check(sqlite3_prepare_v2(db,Utf8("PRAGMA journal_mode=DELETE"),-1,out stmt,IntPtr.Zero),"prepare destination journal mode");
            if(sqlite3_step(stmt)!=ROW || !String.Equals(Marshal.PtrToStringAnsi(sqlite3_column_text(stmt,0)),"delete",StringComparison.OrdinalIgnoreCase) || sqlite3_step(stmt)!=DONE)
                throw new IOException("Could not normalize snapshot journal mode.");
        } finally {if(stmt!=IntPtr.Zero) sqlite3_finalize(stmt);}
    }
    public static void Snapshot(string source,string destination,int timeoutMs){
        if(timeoutMs<100 || timeoutMs>900000)throw new ArgumentOutOfRangeException("timeoutMs");
        RequireVersion();
        source=Path.GetFullPath(source);destination=Path.GetFullPath(destination);
        if(String.Equals(source,destination,StringComparison.OrdinalIgnoreCase))throw new IOException("Snapshot must not overwrite its source.");
        foreach(string suffix in new[]{"","-wal","-shm","-journal"})
            if(File.Exists(destination+suffix)||Directory.Exists(destination+suffix))throw new IOException("Snapshot destination or sidecar exists.");
        // Reserve only a new destination. On any failure keep it for inspection;
        // the adapter will not publish a completed backup manifest.
        using(var reserve=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None)){}
        IntPtr src=IntPtr.Zero,dst=IntPtr.Zero,backup=IntPtr.Zero;
        try {
            // URI mode=ro uses SQLite locking and WAL visibility; NEVER immutable.
            string uri=new Uri(source).AbsoluteUri+"?mode=ro";
            Check(sqlite3_open_v2(Utf8(uri),out src,1|64,IntPtr.Zero),"open read-only source");
            Check(sqlite3_open_v2(Utf8(destination),out dst,2,IntPtr.Zero),"open reserved snapshot");
            Check(sqlite3_busy_timeout(src,250),"source busy timeout");
            Check(sqlite3_busy_timeout(dst,250),"destination busy timeout");
            backup=sqlite3_backup_init(dst,Utf8("main"),src,Utf8("main"));
            if(backup==IntPtr.Zero)throw new IOException("SQLite backup initialization failed.");
            var timer=Stopwatch.StartNew();
            while(true){
                if(timer.ElapsedMilliseconds>=timeoutMs)throw new TimeoutException("SQLite snapshot exceeded retry deadline.");
                int rc=sqlite3_backup_step(backup,128);
                if(rc==DONE)break;
                if(rc!=OK && rc!=BUSY && rc!=LOCKED)throw new IOException("SQLite backup step failed (code "+rc+").");
                Thread.Sleep(rc==OK?5:50);
            }
            int finish=sqlite3_backup_finish(backup);backup=IntPtr.Zero;
            Check(finish,"finish completed snapshot");
            // Only the destination is writable. Produce a portable, sidecar-free
            // snapshot even if the source remains in WAL mode.
            DestinationDeleteJournal(dst);
        } finally {
            if(backup!=IntPtr.Zero)sqlite3_backup_finish(backup);
            try {if(dst!=IntPtr.Zero)Check(sqlite3_close(dst),"close snapshot");}
            finally {if(src!=IntPtr.Zero)Check(sqlite3_close(src),"close source");}
        }
        foreach(string suffix in new[]{"-wal","-shm","-journal"})
            if(File.Exists(destination+suffix)||Directory.Exists(destination+suffix))throw new IOException("Snapshot sidecar remains; backup not complete.");
    }
}
'@ -ErrorAction Stop
    }
    [GwdSQLiteOnlineBackupV339]::RequireVersion()
}
