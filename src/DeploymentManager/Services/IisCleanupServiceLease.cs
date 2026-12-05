using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace GenericWeb.DeploymentManager.Services;

// Stop only the two IIS runtime services, without force or changing start type.
// Retain handles and original states; restore even after partial failure.
internal sealed class IisCleanupServiceLease : IDisposable
{
    private const uint Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private readonly ServiceHandle _was;
    private readonly ServiceHandle _web;
    private readonly uint _wasBefore, _webBefore;

    internal IisCleanupServiceLease()
    {
        using var manager = OpenSCManager(null, null, 1); // SC_MANAGER_CONNECT
        Check(manager, "Open service manager");
        _was = OpenService(manager, "WAS", 0x34); // QUERY_STATUS | START | STOP
        try
        {
            Check(_was, "Open WAS");
            _web = OpenService(manager, "W3SVC", 0x34);
            try
            {
                Check(_web, "Open W3SVC");
                _wasBefore = State(_was);
                _webBefore = State(_web);
                if (_wasBefore is not (Stopped or Running) || _webBefore is not (Stopped or Running) ||
                    (_webBefore == Running && _wasBefore != Running))
                    throw new IOException("IIS services are in a transitional or inconsistent state; retry after they stabilize.");
            }
            catch { _web.Dispose(); throw; }
        }
        catch { _was.Dispose(); throw; }
    }

    internal async Task QuiesceAsync(CancellationToken ct)
    {
        // W3SVC depends on WAS; never forcibly stop an unrelated dependent.
        ct.ThrowIfCancellationRequested();
        await StopAsync(_web, "W3SVC", ct);
        await StopAsync(_was, "WAS", ct);
        EnsureStopped();
    }

    internal void EnsureStopped()
    {
        if (State(_web) != Stopped || State(_was) != Stopped)
            throw new IOException("IIS services are not stopped; physical cleanup is unsafe.");
    }

    internal async Task RestoreAsync()
    {
        var failures = new List<string>();
        async Task Restore(ServiceHandle handle, string name, uint previous)
        {
            try
            {
                var state = State(handle);
                if (state == StopPending) { await WaitForAsync(handle, name, Stopped, CancellationToken.None); state = Stopped; }
                if (state == StartPending) { await WaitForAsync(handle, name, Running, CancellationToken.None); state = Running; }
                if (previous == Running && state == Stopped)
                {
                    if (!StartService(handle, 0, IntPtr.Zero))
                    {
                        var code = Marshal.GetLastWin32Error();
                        if (code != 1056) throw new Win32Exception(code, "Start " + name);
                    }
                    await WaitForAsync(handle, name, Running, CancellationToken.None);
                }
                if (State(handle) != previous) throw new IOException(name + " original service state could not be restored.");
            }
            catch (Exception ex) { failures.Add(name + ": " + ex.Message); }
        }
        // Reverse dependency order, even if the first restoration fails.
        await Restore(_was, "WAS", _wasBefore);
        await Restore(_web, "W3SVC", _webBefore);
        if (failures.Count != 0) throw new IOException("IIS service restoration incomplete: " + string.Join("; ", failures));
    }

    private static async Task StopAsync(ServiceHandle handle, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var state = State(handle);
        if (state == Stopped) return;
        if (state != Running && state != StopPending)
            throw new IOException(name + " is not in a stable stoppable state.");
        if (state == Running && !ControlService(handle, 1, out _))
        {
            var code = Marshal.GetLastWin32Error();
            if (code != 1062) throw new Win32Exception(code, "Stop " + name + " (no forced dependent-service stop)");
        }
        await WaitForAsync(handle, name, Stopped, ct);
    }

    private static async Task WaitForAsync(ServiceHandle handle, string name, uint target, CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = State(handle);
            if (state == target) return;
            if (state != (target == Stopped ? StopPending : StartPending) || timer.Elapsed >= TimeSpan.FromSeconds(30))
                throw new IOException(name + " did not reach the requested service state (current=" + state + ", expected=" + target + ").");
            await Task.Delay(250, ct);
        }
    }

    private static uint State(ServiceHandle handle)
    {
        if (!QueryServiceStatus(handle, out var status)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Query IIS service state");
        return status.CurrentState;
    }

    private static void Check(ServiceHandle handle, string action)
    {
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error(), action);
    }

    public void Dispose() { _web.Dispose(); _was.Dispose(); }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceStatus status);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(ServiceHandle service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(ServiceHandle service, uint argc, IntPtr argv);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr service);
}
