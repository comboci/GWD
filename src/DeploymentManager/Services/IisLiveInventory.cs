using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Process-level, read-only observation. Never an authorization for an IIS write.
// Configuration fingerprints are still rechecked under existing operation leases.
internal sealed class IisLiveInventory : IDisposable
{
    internal sealed record Observation(IisUtilityManagementEngine.Snapshot Configuration,
        IReadOnlyList<IisSiteInfo> Sites, IReadOnlyList<IisAppPoolInfo> Pools,
        IPEndPoint[] Listeners, string? Reservations, DateTimeOffset CheckedAt, long StartedAt)
    {
        internal bool ListenersKnown { get; init; } = true;
        internal string? PortError { get; init; }
        internal bool Fresh => Environment.TickCount64 - StartedAt is >= 0 and <= 20000;

        internal bool SameDisplay(Observation other) =>
            ReferenceEquals(Configuration, other.Configuration) &&
            Sites.Select(s => (s.Name, s.State, s.Bindings, s.PhysicalPath, s.AppPool))
                .SequenceEqual(other.Sites.Select(s => (s.Name, s.State, s.Bindings, s.PhysicalPath, s.AppPool))) &&
            Pools.Select(p => (p.Name, p.State)).SequenceEqual(other.Pools.Select(p => (p.Name, p.State))) &&
            Listeners.ToHashSet().SetEquals(other.Listeners) && Reservations == other.Reservations &&
            ListenersKnown == other.ListenersKnown && PortError == other.PortError;

        internal bool HasReservation(int port) => Regex.IsMatch(Reservations ?? throw new IOException("URL reservation inventory unavailable."),
            $@"https?://[^\s/]+:{port}/", RegexOptions.IgnoreCase);

        internal IisPortSafety.Result Evaluate(DeploymentProfile profile)
        {
            if (profile.TargetMode != "Local Server")
                return new(true, false, true, "Remote port ownership is not verified by local inventory.");
            if (PortError is not null || !ListenersKnown || Reservations is null)
                return new(true, false, true, "Port ownership is unverified: " + (PortError ?? "Incomplete TCP or HTTP.sys inventory."));
            var ip = IisEndpoint.BindingIp(profile);
            var listening = Listeners.Any(x => x.Port == profile.HttpPort &&
                (ip == "*" || x.Address.Equals(IPAddress.Any) || x.Address.Equals(IPAddress.IPv6Any) ||
                    x.Address.Equals(IPAddress.Parse(ip.Trim('[', ']')))));
            return IisPortSafety.Evaluate(profile.HttpPort, profile.SiteName, profile.HostHeader,
                IisPortSafety.ParseBindings(Sites), listening, HasReservation(profile.HttpPort), ip);
        }

        internal bool HasBinding(int port) => IisPortSafety.ParseBindings(Sites).Any(x => x.Port == port);

        internal int? SuggestPort(int preferred = 8080)
        {
            if (!Fresh || PortError is not null || !ListenersKnown || Reservations is null) return null;
            var occupied = IisPortSafety.ParseBindings(Sites).Select(x => x.Port)
                .Concat(Listeners.Select(x => x.Port)).ToHashSet();
            bool Free(int port) => port is >= 1 and <= 65535 && !occupied.Contains(port) && !HasReservation(port);
            if (Free(preferred)) return preferred;
            for (var port = 8080; port <= 8999; port++) if (Free(port)) return port;
            return null;
        }
    }

    internal sealed record State(Observation? Observation, string? Error);
    private State _state = new(null, null);
    internal State Current => Volatile.Read(ref _state);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CommandRunner _runner = new();
    private readonly EnvironmentService _environment;
    private readonly IisUtilityManagementEngine _management;
    private readonly string _appRoot;
    private readonly UrlReservationInventory _reservations = new();
    private Task<Observation>? _inFlight;
    private Task? _loop;
    private bool _disposed;
    private int _fastConsumers, _paused;

    internal IisLiveInventory(string appRoot)
    {
        _appRoot = appRoot;
        _environment = new(_runner);
        _management = new(_runner, appRoot);
    }

    internal void Start()
    {
        lock (_gate)
        {
            if (_disposed || _loop is not null) return;
            _loop = Task.Run(LoopAsync);
        }
    }

    internal void RequestRefresh()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_wake.CurrentCount == 0) _wake.Release();
        }
    }

    internal void SetPaused(bool paused)
    {
        if (Interlocked.Exchange(ref _paused, paused ? 1 : 0) == (paused ? 1 : 0)) return;
        RequestRefresh();
    }

    internal IDisposable FastConsumer()
    {
        Interlocked.Increment(ref _fastConsumers);
        RequestRefresh();
        return new Consumer(this);
    }

    private sealed class Consumer(IisLiveInventory owner) : IDisposable
    {
        private int _closed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            Interlocked.Decrement(ref owner._fastConsumers);
            owner.RequestRefresh();
        }
    }

    internal async Task<Observation> ReadAsync(CancellationToken ct, bool force = false)
    {
        ct.ThrowIfCancellationRequested();
        Task<Observation> pending;
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(IisLiveInventory));
            if (!force && Current.Observation is { Fresh: true } cached) return cached;
            if (_inFlight is null || _inFlight.IsCompleted)
                _inFlight = Task.Run(CaptureAsync);
            pending = _inFlight;
        }
        return await pending.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<Observation> CaptureAsync()
    {
        var ct = _stop.Token;
        var started = Environment.TickCount64;
        try
        {
            if (!File.Exists(Path.Combine(Environment.SystemDirectory, "inetsrv", "appcmd.exe")))
                throw new IOException("IIS management tools are not installed.");
            var config = Current.Observation?.Configuration;
            if (config is not null)
            {
                try { IisUtilityManagementEngine.RequireCurrent(config); }
                catch (IOException) { config = null; }
            }
            config ??= await _management.CaptureAsync(ct).ConfigureAwait(false);
            var sites = (await _environment.ListIisSitesAsync(ct).ConfigureAwait(false)).ToArray();
            var pools = (await _environment.ListIisAppPoolsAsync(ct).ConfigureAwait(false)).ToArray();
            // A port observation can fail independently of the configuration
            // inventory. Keep verified sites/pools available for backup and
            // read-only inspection, but never suggest a port from partial data.
            IPEndPoint[] listeners = [];
            string? reservations = null;
            var listenersKnown = false;
            var portErrors = new List<string>();
            try
            {
                listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
                listenersKnown = true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
            {
                portErrors.Add("TCP listeners: " + SecretRedactor.Redact(ex.Message));
            }
            try
            {
                reservations = (await _reservations.ReadAsync(_runner.RunUrlAclInventoryAsync, false, ct)
                    .ConfigureAwait(false)).Output;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OperationCanceledException)
            {
                portErrors.Add("HTTP.sys reservations: " + SecretRedactor.Redact(ex.Message));
            }
            IisUtilityManagementEngine.RequireCurrent(config);
            if (!sites.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(config.Inventory.Sites.Select(s => s.Name)) ||
                !pools.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(config.Inventory.Pools))
                throw new IOException("IIS changed during inventory. Waiting for a complete observation.");
            // Parsing failures must not appear as an empty port inventory.
            _ = IisPortSafety.ParseBindings(sites);
            ct.ThrowIfCancellationRequested();
            var observation = new Observation(config, sites, pools, listeners, reservations,
                DateTimeOffset.Now, started)
            {
                ListenersKnown = listenersKnown,
                PortError = portErrors.Count == 0 ? null : string.Join(" | ", portErrors)
            };
            Volatile.Write(ref _state, new(observation, null));
            // An explicitly installed/started portal consumes this same
            // observation; no additional IIS scanner or service is launched.
            WebsitePortalService.TryPublishObservation(_appRoot, observation);
            return observation;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                Volatile.Write(ref _state, new(null, SecretRedactor.Redact(ex.Message)));
            throw;
        }
    }

    private async Task LoopAsync()
    {
        var ct = _stop.Token;
        while (!ct.IsCancellationRequested)
        {
            if (Volatile.Read(ref _paused) == 0)
            {
                try { await ReadAsync(ct, force: true).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception) { /* Error is published as unavailable, not as an empty inventory. */ }
            }
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(Volatile.Read(ref _fastConsumers) > 0 ? 3 : 15), ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
    }

    public void Dispose()
    {
        Task[] pending;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = new Task?[] { _loop, _inFlight }.OfType<Task>().ToArray();
        }
        _stop.Cancel();
        _ = Task.WhenAll(pending).ContinueWith(t =>
        {
            _ = t.Exception; // observe a failed final read
            _wake.Dispose();
            _stop.Dispose();
        }, TaskScheduler.Default);
    }
}
