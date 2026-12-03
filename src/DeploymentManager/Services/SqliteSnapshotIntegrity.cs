using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace GenericWeb.DeploymentManager.Services;

// Generic physical SQLite snapshot verification, independent of application
// schema. Never run this immutable reader against the live production file.
public static class SqliteSnapshotIntegrity
{
    private const string Dll="winsqlite3.dll";
    private const int Ok=0,Row=100,Done=101;
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_libversion_number();
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_close(IntPtr db);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int count,out IntPtr stmt,IntPtr tail);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_step(IntPtr stmt);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr sqlite3_column_text(IntPtr stmt,int column);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int sqlite3_finalize(IntPtr stmt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProgressCallback(IntPtr state);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void sqlite3_progress_handler(IntPtr db,int instructions,ProgressCallback callback,IntPtr state);
    private static byte[] Utf8(string s)=>Encoding.UTF8.GetBytes(s+"\0");

    internal static void OpenExistingReadOnly(string path)
    {
        IntPtr db = IntPtr.Zero, statement = IntPtr.Zero;
        try
        {
            // SQLITE_OPEN_READONLY, no URI interpretation or create flag. Let SQLite
            // use normal locks and see committed WAL data on a live database.
            if (sqlite3_open_v2(Utf8(DeploymentPathSafety.Normalize(path)), out db, 1, IntPtr.Zero) != Ok ||
                sqlite3_prepare_v2(db, Utf8("PRAGMA schema_version"), -1, out statement, IntPtr.Zero) != Ok ||
                statement == IntPtr.Zero || sqlite3_step(statement) != Row)
                throw new IOException("Windows SQLite could not read schema metadata from the existing database.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        { throw new IOException("The Windows SQLite reader is unavailable.", ex); }
        finally
        {
            if (statement != IntPtr.Zero) sqlite3_finalize(statement);
            if (db != IntPtr.Zero) sqlite3_close(db);
        }
    }

    public static void Verify(string snapshot,CancellationToken ct=default)
    {
        snapshot=DeploymentPathSafety.Normalize(snapshot);
        RecoveryPointContract.RequireNoFileDatabaseSidecars(snapshot,"SQLite");
        ct.ThrowIfCancellationRequested();
        using var lease=new FileStream(snapshot,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(lease.Length<100)throw new IOException("Incomplete SQLite snapshot.");
        var initial=Convert.ToHexString(SHA256.HashData(lease));
        var timer=Stopwatch.StartNew();
        ProgressCallback progress=_=>ct.IsCancellationRequested||timer.Elapsed>=TimeSpan.FromMinutes(10)?1:0;
        IntPtr db=IntPtr.Zero,stmt=IntPtr.Zero;
        try
        {
            if(sqlite3_libversion_number()<3022000)
                throw new IOException("System SQLite 3.22+ required to verify isolated recovery snapshots.");
            var uri=new Uri(snapshot).AbsoluteUri+"?mode=ro&immutable=1";
            if(sqlite3_open_v2(Utf8(uri),out db,1|64,IntPtr.Zero)!=Ok)
                throw new IOException("SQLite snapshot could not be opened read-only.");
            sqlite3_progress_handler(db,10000,progress,IntPtr.Zero);
            if(sqlite3_prepare_v2(db,Utf8("PRAGMA integrity_check"),-1,out stmt,IntPtr.Zero)!=Ok||
                stmt==IntPtr.Zero||sqlite3_step(stmt)!=Row||
                Marshal.PtrToStringUTF8(sqlite3_column_text(stmt,0))!="ok"||sqlite3_step(stmt)!=Done)
            {
                ct.ThrowIfCancellationRequested();
                if(timer.Elapsed>=TimeSpan.FromMinutes(10))throw new TimeoutException("SQLite snapshot verification exceeded its deadline.");
                throw new IOException("SQLite snapshot integrity_check failed.");
            }
        }
        catch(DllNotFoundException ex){throw new IOException("Trusted Windows SQLite verifier is unavailable; snapshot not accepted.",ex);}
        catch(EntryPointNotFoundException ex){throw new IOException("Trusted Windows SQLite verifier lacks required APIs; snapshot not accepted.",ex);}
        finally
        {
            if(stmt!=IntPtr.Zero)sqlite3_finalize(stmt);
            if(db!=IntPtr.Zero)sqlite3_close(db);
            GC.KeepAlive(progress);
        }
        ct.ThrowIfCancellationRequested();
        lease.Position=0;
        if(Convert.ToHexString(SHA256.HashData(lease))!=initial)
            throw new IOException("SQLite verification changed snapshot bytes.");
        RecoveryPointContract.RequireNoFileDatabaseSidecars(snapshot,"SQLite");
    }
}
