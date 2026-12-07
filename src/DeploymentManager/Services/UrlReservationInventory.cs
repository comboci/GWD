namespace GenericWeb.DeploymentManager.Services;

// One in-memory host-wide reservation inventory per CommandRunner, never
// a cached port verdict or a persisted deployment authorization. Only an
// explicitly preliminary caller may reuse a complete recent observation.
// Fresh callers always re-read and failures invalidate prior evidence.
internal sealed class UrlReservationInventory(TimeProvider? timeProvider = null)
{
    internal sealed record Observation(string Output,bool Reused);
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1,1);
    private string? _output;
    private long _observedAt;
    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(15);

    internal async Task<Observation> ReadAsync(Func<CancellationToken,Task<CommandResult>> read,
        bool allowCached,CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            var now = _clock.GetTimestamp();
            if (allowCached && _output is not null &&
                _clock.GetElapsedTime(_observedAt,now) is var age && age >= TimeSpan.Zero && age < MaxAge)
                return new(_output,true);
            _output = null;
            var result = await read(ct);
            ct.ThrowIfCancellationRequested();
            if (result.ExitCode!=0 || !string.IsNullOrWhiteSpace(result.Error) ||
                string.IsNullOrWhiteSpace(result.Output) ||
                result.Output.Contains("[... earlier process output omitted",StringComparison.Ordinal))
                throw new IOException("Read-only inventory failed or incomplete: http show urlacl");
            // Age from start, not completion: a slow query is not fresh for
            // a second stage just because it recently completed.
            _observedAt = now;
            _output = result.Output;
            return new(_output,false);
        }
        finally { _gate.Release(); }
    }
}
