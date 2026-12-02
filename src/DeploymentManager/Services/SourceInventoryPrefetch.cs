namespace GenericWeb.DeploymentManager.Services;

/// <summary>One wizard-owned, cancellable, read-only speculative source scan.</summary>
internal sealed class SourceInventoryPrefetch
{
    private sealed class Request(string source, string api)
    {
        public readonly string Source = source;
        public readonly string Api = api;
        public readonly CancellationTokenSource Cancellation = new();
        public Task<WorkspaceSynchronizer.SourceInventory?>? Work;
        public bool Finished;
        public bool Matches(string source, string api) =>
            string.Equals(Source, source, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Api, api, StringComparison.OrdinalIgnoreCase);
    }

    private readonly object _gate = new();
    private readonly SemaphoreSlim _slot = new(1, 1);
    private Request? _current;

    internal void Start(string source, string api)
    {
        lock (_gate)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(api))
            {
                CancelLocked();
                return;
            }
            if (_current?.Matches(source, api) == true) return;
            CancelLocked();
            var request = new Request(source, api);
            _current = request;
            request.Cancellation.CancelAfter(TimeSpan.FromMinutes(3));
            request.Work = Task.Run(() => CaptureAsync(request));
        }
    }

    private async Task<WorkspaceSynchronizer.SourceInventory?> CaptureAsync(Request request)
    {
        var ct = request.Cancellation.Token;
        var acquired = false;
        try
        {
            await _slot.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            ct.ThrowIfCancellationRequested();
            // Local fixed disks only; avoid speculative scans on disconnected
            // network shares, removable media or unknown drive types.
            var selected = Path.GetFullPath(request.Source);
            var drive = Path.GetPathRoot(selected);
            if (string.IsNullOrEmpty(drive) || selected.StartsWith(@"\\", StringComparison.Ordinal) ||
                new DriveInfo(drive).DriveType != DriveType.Fixed) return null;
            var root = DeploymentService.ResolveCanonicalSourceRoot(selected, request.Api);
            ct.ThrowIfCancellationRequested();
            return WorkspaceSynchronizer.CaptureSourceInventory(root, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            // Advisory failure never fails source selection or deployment.
            try { InternalDiagnostics.Record(ex, "Read-only source inventory prefetch"); } catch { }
            return null;
        }
        finally
        {
            if (acquired) _slot.Release();
            lock (_gate)
            {
                request.Finished = true;
                request.Cancellation.Dispose();
            }
        }
    }

    // Consume a completed snapshot only; never wait for an unfinished
    // speculative worker or allow it to mutate a workspace.
    internal WorkspaceSynchronizer.SourceInventory? Take(string source, string api)
    {
        lock (_gate)
        {
            var request = _current;
            _current = null;
            if (request is null) return null;
            if (!request.Finished)
            {
                request.Cancellation.Cancel();
                return null;
            }
            return request.Matches(source, api) && request.Work is { IsCompletedSuccessfully: true } work
                ? work.Result : null;
        }
    }

    internal void Cancel()
    {
        lock (_gate) CancelLocked();
    }

    private void CancelLocked()
    {
        var request = _current;
        _current = null;
        if (request is { Finished: false }) request.Cancellation.Cancel();
    }
}
