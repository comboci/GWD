namespace GenericWeb.DeploymentManager.Services;

// Shared by the real appcmd adapter and the fake-runner regression harness.
public sealed class IisSafety
{
    private readonly Func<string, CancellationToken, Task<CommandResult>> _run;
    private readonly Action<string> _log;
    public IisSafety(Func<string, CancellationToken, Task<CommandResult>> run, Action<string> log)
    { _run = run; _log = log; }

    public static string ParseState(CommandResult result)
    {
        var text = result.Output.Trim();
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error)) return "Unknown";
        return text is "Started" or "Stopped" or "Starting" or "Stopping" ? text : "Unknown";
    }

    private sealed class IisCommandException : IOException
    {
        public bool CanCheckMissing { get; }
        public IisCommandException(string message, bool canCheckMissing) : base(message)
        { CanCheckMissing = canCheckMissing; }
    }

    public async Task<CommandResult> CheckedAsync(string command, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        try
        {
            var result = await _run(command, ct);
            var text = result.Output + "\n" + result.Error;
            var hresult = System.Text.RegularExpressions.Regex.Match(text, @"0x[0-9a-fA-F]{8}").Value;
            if (string.IsNullOrEmpty(hresult) && result.ExitCode < 0) hresult = $"0x{unchecked((uint)result.ExitCode):X8}";
            var managementFailure = text.Contains("0x80010006", StringComparison.OrdinalIgnoreCase)
                || text.Contains("bogus state", StringComparison.OrdinalIgnoreCase);
            // Keep the full inventory for parsing and validation. Only compact
            // successful large XML reads in the UI and attempt journal.
            var loggedOutput = result.Output;
            if (result.ExitCode == 0 && !managementFailure && string.IsNullOrEmpty(hresult)
                && string.IsNullOrWhiteSpace(result.Error)
                && (command is "list site /xml" or "list vdir /xml")
                && loggedOutput.Length > 1024
                && !loggedOutput.Contains("[... earlier process output omitted", StringComparison.Ordinal))
            {
                var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(loggedOutput));
                loggedOutput = $"[inventory XML chars={loggedOutput.Length} sha256={Convert.ToHexString(digest)}]";
            }
            _log($"[IIS] command={command}; exit={result.ExitCode}; HRESULT={hresult}; management_failure={managementFailure}; elapsed_ms={(DateTime.UtcNow-started).TotalMilliseconds:F0}; stdout={loggedOutput}; stderr={result.Error}");
            if (result.ExitCode != 0 || managementFailure || !string.IsNullOrWhiteSpace(result.Error))
            {
                var denied = result.ExitCode == 5 || hresult.Equals("0x80070005", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("access denied", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("access is denied", StringComparison.OrdinalIgnoreCase);
                var category = managementFailure ? "IIS_MANAGEMENT_FAILURE" : denied ? "IIS_ACCESS_DENIED" : "IIS_COMMAND_FAILED";
                // AppCmd can return exit 1 with no output for an absent object.
                // That exit alone is not proof of absence; verify via inventory.
                var canCheckMissing = !managementFailure && !denied && result.ExitCode == 1 &&
                    string.IsNullOrWhiteSpace(result.Output) && string.IsNullOrWhiteSpace(result.Error);
                throw new IisCommandException($"{category}: {command}; exit={result.ExitCode}; HRESULT={hresult}; {text}", canCheckMissing);
            }
            return result;
        }
        catch (Exception ex)
        {
            _log($"[IIS] FAILED command={command}; exception_hresult=0x{ex.HResult:X8}; {ex.Message}");
            throw;
        }
    }

    private static string Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
            throw new ArgumentException("Invalid IIS target name.");
        return name;
    }

    public async Task<string> StateAsync(string kind, string name, CancellationToken ct)
    {
        if (kind is not ("site" or "apppool")) throw new ArgumentException("Invalid IIS target kind.");
        Name(name);
        CommandResult result;
        try
        {
            result = await CheckedAsync($"list {kind} /name:\"{name}\" /text:state", ct);
        }
        catch (IisCommandException ex) when (ex.CanCheckMissing)
        {
            var inventory = await CheckedAsync($"list {kind} /text:name", ct);
            if (inventory.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
                throw new IOException("IIS_INVENTORY_INCOMPLETE: cannot establish target existence.", ex);
            var names = inventory.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim().Trim('"'));
            if (!names.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new IOException($"IIS_TARGET_NOT_FOUND: {kind}='{name}'. Refresh the IIS page and select the correct target; no automatic creation or reset was performed.", ex);
            throw;
        }
        var state = ParseState(result);
        _log($"[IIS] {kind}={name}; state={state}");
        return state;
    }

    public async Task<long> SiteIdAsync(string site,CancellationToken ct)
    {
        var result=await CheckedAsync($"list site /name:\"{Name(site)}\" /text:id",ct);
        if(!long.TryParse(result.Output.Trim(),System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,out var id)||id<=0)
            throw new IOException("IIS site ID unavailable or ambiguous.");
        return id;
    }

    public async Task RequireRootPoolAsync(string site, string pool, CancellationToken ct)
    {
        Name(pool);
        var result = await CheckedAsync($"list app /app.name:\"{Name(site)}/\" /text:applicationPool", ct);
        var actual = result.Output.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(actual) || actual.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0 ||
            actual.Contains("[... earlier process output omitted", StringComparison.Ordinal))
            throw new IOException($"IIS_ROOT_POOL_UNVERIFIED: cannot establish root application pool for site='{site}'. Refresh IIS inventory.");
        if (!actual.Equals(pool, StringComparison.OrdinalIgnoreCase))
            throw new IOException($"IIS_PROFILE_POOL_MISMATCH: site='{site}'; configured_pool='{pool}'; actual_pool='{actual}'. Use Utilities / IIS Utility to select the existing site and its actual pool. No IIS configuration was changed.");
    }

    public async Task<(string Site, string Pool)> ValidateAsync(string site, string pool, CancellationToken ct)
    {
        // Establish the root application's identity before querying the profile's
        // pool. Never switch the deployment target implicitly under an acquired lease.
        var s = await StateAsync("site", site, ct);
        if (s is not ("Started" or "Stopped"))
            throw new IOException($"IIS_PREFLIGHT_FAILED: site={s}; apppool=NotChecked. Resolve IIS site state before deployment; no automatic IIS reset is permitted.");
        await RequireRootPoolAsync(site, pool, ct);
        var p = await StateAsync("apppool", pool, ct);
        if (p is not ("Started" or "Stopped"))
            throw new IOException($"IIS_PREFLIGHT_FAILED: site={s}; apppool={p}. Deployment blocked before backup/file changes. Resolve IIS management/state manually, then retry. No automatic IIS reset or site recreation is permitted.");
        return (s, p);
    }

    public sealed record ExclusiveObservation(long SiteId, string Site, string Pool, string Bindings);

    // One fresh site inventory provides ID, state and bindings together.
    // The exact single root application in the selected pool proves both its
    // assignment and exclusivity, so the redundant inverse query is unnecessary.
    // No observations are cached across callers, mutations, or file batches.
    public Task<ExclusiveObservation> ObserveExclusiveAsync(string site, string pool, CancellationToken ct)
        => ObserveExclusiveAsync(site, pool, ct, expectedSiteId: null, requiredState: null);

    // All evidence is freshly read for this one boundary. No observation is
    // stored on the service or accepted as authority at a later boundary.
    internal async Task<ExclusiveObservation> ObserveExclusiveAsync(string site, string pool, CancellationToken ct,
        long? expectedSiteId, string? requiredState,
        Func<string, CancellationToken, Task>? inspectSiteInventory = null)
    {
        Name(site); Name(pool);
        if (expectedSiteId is <= 0) throw new ArgumentOutOfRangeException(nameof(expectedSiteId));
        if (requiredState is not (null or "Started" or "Stopped"))
            throw new ArgumentException("Expected a stable IIS state.", nameof(requiredState));
        ct.ThrowIfCancellationRequested();
        var inventory = await CheckedAsync("list site /xml", ct);
        if (inventory.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
            throw new IOException("IIS_INVENTORY_INCOMPLETE: cannot establish site identity.");
        (long Id, string State, string Bindings) selected;
        try { selected = IisInventoryParser.ParseSiteObservation(inventory.Output, site); }
        catch (Exception ex) when (ex is FormatException or System.Xml.XmlException)
        { throw new IOException("IIS_INVENTORY_UNVERIFIED: complete site ID, state and binding evidence required.", ex); }
        if (expectedSiteId is long expected && selected.Id != expected)
            throw new IOException($"IIS_SITE_ID_MISMATCH: expected={expected}; actual={selected.Id}. Site identity changed.");
        if (selected.State is not ("Started" or "Stopped"))
            throw new IOException($"IIS_PREFLIGHT_FAILED: site={selected.State}; apppool=NotChecked. Resolve IIS site state before deployment.");
        if (requiredState is not null && selected.State != requiredState)
            throw new IOException($"IIS_REQUIRED_STATE_MISMATCH: site={selected.State}; required={requiredState}; apppool=NotChecked.");
        // A same-boundary consumer may inspect this complete fresh XML (e.g.
        // all-site port conflicts). Never export it as cached live authority.
        if (inspectSiteInventory is not null)
            await inspectSiteInventory(inventory.Output, ct);
        ct.ThrowIfCancellationRequested();
        await RequireExclusivePoolAsync(site, pool, ct);
        var poolState = await StateAsync("apppool", pool, ct);
        if (poolState is not ("Started" or "Stopped"))
            throw new IOException($"IIS_PREFLIGHT_FAILED: site={selected.State}; apppool={poolState}. Deployment blocked; no automatic reset.");
        if (requiredState is not null && poolState != requiredState)
            throw new IOException($"IIS_REQUIRED_STATE_MISMATCH: site={selected.State}; apppool={poolState}; required={requiredState}.");
        ct.ThrowIfCancellationRequested();
        _log($"[IIS][OBSERVATION] site={site}; site_id={selected.Id}; site_state={selected.State}; pool={pool}; pool_state={poolState}; bindings={selected.Bindings}; exclusive_root=verified");
        return new(selected.Id, selected.State, poolState, selected.Bindings);
    }

    public async Task RequireExclusivePoolAsync(string site, string pool, CancellationToken ct)
    {
        var result = await CheckedAsync($"list app /apppool.name:\"{Name(pool)}\" /text:app.name", ct);
        var applications = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).ToArray();
        if (applications.Length != 1
            || !string.Equals(applications[0], Name(site) + "/", StringComparison.OrdinalIgnoreCase))
            throw new IOException("IIS_SHARED_APPPOOL_SAFETY_BLOCK: selected pool must belong exclusively to the selected root application. No stop was performed.");
    }

    public async Task TransitionAsync(string kind, string name, string desired, CancellationToken ct)
    {
        var before = await StateAsync(kind, name, ct);
        if (before == desired) return; // Idempotent; no repeated stop/start.
        if (before is not ("Started" or "Stopped"))
            throw new IOException($"IIS_MANAGEMENT_STATE_INVALID: {kind}={name}; before={before}; requested={desired}. No action taken.");
        var verb = desired == "Stopped" ? "stop" : "start";
        await CheckedAsync($"{verb} {kind} /{(kind == "site" ? "site.name" : "apppool.name")}:\"{Name(name)}\"", ct);
        // Bounded polling is only for observed transitional states, never command failures.
        for (var i = 0; i < 10; i++)
        {
            var after = await StateAsync(kind, name, ct);
            if (after == desired) return;
            if (after is not ("Starting" or "Stopping"))
                throw new IOException($"IIS_TRANSITION_FAILED: {kind}={name}; before={before}; after={after}; expected={desired}");
            await Task.Delay(500, ct);
        }
        throw new IOException($"IIS_TRANSITION_TIMEOUT: {kind}={name}; expected={desired}");
    }
}
