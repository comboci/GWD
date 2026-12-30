using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace GenericWeb.DeploymentManager.Services;

/// <summary>One read-only monitor per Windows user, interactive session and app-data root.</summary>
internal sealed class CliMonitorInbox : IDisposable
{
    private readonly string name;
    private readonly Mutex mutex;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentQueue<Guid> pending = new();
    private bool ownsMutex;
    private Task? listener;

    public CliMonitorInbox(string root)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var key = $"{identity.User?.Value}|{Process.GetCurrentProcess().SessionId}|{Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant()}";
        name = "GwdCliMonitorV1-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        mutex = new Mutex(false, @"Local\" + name);
    }

    private bool TryOwn()
    {
        try { return ownsMutex = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return ownsMutex = true; }
    }

    // Only the owning GUI displays a window. Later launches send just their GUID.
    // The CLI and its per-run log never depend on the observer being available.
    public bool OpenOrForward(Guid id)
    {
        if (TryOwn()) { Start(id); return true; }
        try
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.Connect(4000);
            client.Write(Encoding.ASCII.GetBytes(id.ToString("N")));
            client.Flush();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var ack = new byte[1];
            client.ReadExactlyAsync(ack.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult();
            if (ack[0] == 1) return false;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException)
        { InternalDiagnostics.Record(ex, "Forward CLI run to existing monitor"); }
        // If the previous monitor closed during handover, this invocation can own a fresh one.
        if (TryOwn()) { Start(id); return true; }
        return false;
    }

    private void Start(Guid id)
    {
        pending.Enqueue(id);
        listener = Task.Run(ListenAsync);
    }

    public bool TryTake(out Guid id) => pending.TryDequeue(out id);

    private async Task ListenAsync()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(stop.Token).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var bytes = new byte[32];
                await server.ReadExactlyAsync(bytes.AsMemory(), timeout.Token).ConfigureAwait(false);
                var accepted = Guid.TryParseExact(Encoding.ASCII.GetString(bytes), "N", out var id);
                if (accepted) pending.Enqueue(id);
                await server.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, timeout.Token).ConfigureAwait(false);
                await server.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                InternalDiagnostics.Record(ex, "CLI monitor inbox");
                try { await Task.Delay(100, stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { listener?.GetAwaiter().GetResult(); }
        finally
        {
            if (ownsMutex) mutex.ReleaseMutex();
            mutex.Dispose();
            stop.Dispose();
        }
    }
}
