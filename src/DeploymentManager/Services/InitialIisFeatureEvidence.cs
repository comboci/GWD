using System.Diagnostics;

namespace GenericWeb.DeploymentManager.Services;

// One instance belongs to one sequential, owned IIS attempt. Standalone
// previews use a disposable-in-scope instance and never seed attempt evidence.
// Only the exact complete enabled feature set can satisfy a preliminary read.
// The caller must force a fresh read at the final mutation boundary.
internal sealed class InitialIisFeatureEvidence
{
    private string[]? _verified;

    internal async Task<string?> CheckAsync(IReadOnlyList<string> features,
        Func<string, CancellationToken, Task<CommandResult>> read, bool allowReuse,
        Action<string> report, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            _verified = null;
            ct.ThrowIfCancellationRequested();
        }
        if (allowReuse && _verified is not null &&
            features.SequenceEqual(_verified, StringComparer.OrdinalIgnoreCase))
        {
            report("[IIS][FEATURES] REUSED: complete current-attempt enabled feature evidence; preliminary only; DISM commands=0.");
            return null;
        }

        // A failed, cancelled or incomplete refresh must never leave the old
        // successful set available for a later preliminary check.
        _verified = null;
        var started = Stopwatch.StartNew();
        var count = 0;
        foreach (var feature in features)
        {
            ct.ThrowIfCancellationRequested();
            count++;
            var result = await read(feature, ct);
            ct.ThrowIfCancellationRequested();
            if (!IsEnabled(feature, result))
            {
                report($"[IIS][FEATURES] FRESH: not verified: {feature}; DISM commands={count}; elapsed_ms={started.ElapsedMilliseconds}.");
                return feature;
            }
        }
        ct.ThrowIfCancellationRequested();
        _verified = features.ToArray();
        report($"[IIS][FEATURES] FRESH: complete enabled feature evidence; DISM commands={count}; elapsed_ms={started.ElapsedMilliseconds}.");
        return null;
    }

    private static bool IsEnabled(string expected, CommandResult result)
    {
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
            result.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
            return false;

        // /English emits Feature Name and State fields. Match exact values,
        // not an Enabled substring (pending or ambiguous output is not proof).
        var names = new List<string>();
        var states = new List<string>();
        foreach (var raw in result.Output.Split('\n'))
        {
            var line = raw.Trim().TrimStart('\uFEFF');
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (key.Equals("Feature Name", StringComparison.OrdinalIgnoreCase)) names.Add(value);
            if (key.Equals("State", StringComparison.OrdinalIgnoreCase)) states.Add(value);
        }
        return names.Count == 1 && states.Count == 1 &&
            names[0].Equals(expected, StringComparison.OrdinalIgnoreCase) &&
            states[0].Equals("Enabled", StringComparison.OrdinalIgnoreCase);
    }
}
