using GenericWeb.DeploymentManager.Services;
using System.Text.Json;

int passed = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception(name); Console.WriteLine("PASS " + name); passed++; }
async Task Fails(Func<Task> operation, string name, string? expected = null)
{
    try { await operation(); }
    catch (IOException ex)
    {
        Check(expected is null || ex.Message.Contains(expected, StringComparison.Ordinal), name);
        return;
    }
    throw new Exception("Expected failure: " + name);
}
IisSafety Fake(Func<string, CommandResult> response, List<string> calls, List<string>? logs = null) =>
    new((c, _) => { calls.Add(c); return Task.FromResult(response(c)); }, x => logs?.Add(x));
CommandResult State(string s) => new(0, s, "");
foreach (var state in new[] { "Started", "Stopped" })
{
    var calls = new List<string>();
    var actual = await Fake(c => State(c.StartsWith("list app ") ? "pool" : state), calls).ValidateAsync("site", "pool", default);
    Check(actual.Site == state && actual.Pool == state && calls.Count == 3, "independent preflight " + state);
    Check(calls[1].StartsWith("list app ") && calls[2].StartsWith("list apppool "), "root pool identity before configured pool state " + state);
}
foreach (var state in new[] { "Unknown", "Starting", "Stopping", "", "Started\nUnknown", "ERROR" })
    await Fails(() => Fake(c => State(c.Contains("list site") ? state : "Started"), new()).ValidateAsync("site", "pool", default), "block site " + state);
await Fails(() => Fake(c => State(c.StartsWith("list app ") ? "pool" : c.Contains("list apppool") ? "Unknown" : "Started"), new()).ValidateAsync("site", "pool", default), "block unknown pool with healthy site", "apppool=Unknown");
await Fails(() => Fake(_ => new(5, "", "access denied"), new()).ValidateAsync("site", "pool", default), "access denied blocks", "IIS_ACCESS_DENIED");
{
    var calls = new List<string>();
    await Fails(() => Fake(c => State(c.StartsWith("list app ") ? "NSPOffice" : "Started"), calls)
        .ValidateAsync("NSPOffice", "NSPOfficePool", default), "profile pool mismatch identifies actual pool", "actual_pool='NSPOffice'");
    Check(calls.Count == 2 && calls.All(x => !x.StartsWith("list apppool ")), "stale configured pool never queried");
}
{
    var calls = new List<string>();
    await Fails(() => Fake(c => c == "list apppool /text:name" ? State("other") :
        c.StartsWith("list apppool ") ? new(1, "", "") :
        State(c.StartsWith("list app ") ? "pool" : "Started"), calls)
        .ValidateAsync("site", "pool", default), "silent exit one requires inventory proof of missing pool", "IIS_TARGET_NOT_FOUND");
    Check(calls.Count == 4 && calls.All(x => x.StartsWith("list ")), "missing pool classification is read-only");
}
await Fails(() => Fake(c => c == "list apppool /text:name" ? State("pool") : new(1, "", ""), new())
    .StateAsync("apppool", "pool", default), "silent command failure with existing pool is not absence", "IIS_COMMAND_FAILED");
await Fails(() => Fake(c => c == "list site /text:name" ? State("other") : new(1, "", ""), new())
    .StateAsync("site", "site", default), "missing site classified using inventory", "IIS_TARGET_NOT_FOUND");
await Fails(() => Fake(c => c == "list apppool /text:name" ? State("[... earlier process output omitted") : new(1, "", ""), new())
    .StateAsync("apppool", "pool", default), "incomplete inventory never proves absence", "IIS_INVENTORY_INCOMPLETE");
await Fails(() => Fake(c => State(c.StartsWith("list app ") ? "pool\nother" : "Started"), new())
    .ValidateAsync("site", "pool", default), "ambiguous root pool output rejected", "IIS_ROOT_POOL_UNVERIFIED");
foreach (var exit in new[] { 0, 1 })
{
    var logs = new List<string>();
    await Fails(() => Fake(_ => new(exit, "HRESULT 0x80010006", "bogus state"), new(), logs).ValidateAsync("site", "pool", default), "HRESULT blocks even zero exit " + exit, "IIS_MANAGEMENT_FAILURE");
    Check(logs.Any(x => x.Contains("management_failure=True") && x.Contains("stdout=") && x.Contains("stderr=")), "command diagnostics retained");
}
{
    var calls = new List<string>();
    await Fails(() => Fake(_ => State("Unknown"), calls).TransitionAsync("site", "site", "Stopped", default), "unknown stop blocked");
    Check(calls.Count == 1 && calls.All(x => x.StartsWith("list")), "unknown never mutates");
}
{
    var calls = new List<string>();
    await Fake(_ => State("Stopped"), calls).TransitionAsync("site", "site", "Stopped", default);
    Check(calls.Count == 1, "stopped stop idempotent");
}
foreach (var desired in new[] { "Stopped", "Started" })
{
    var calls = new List<string>(); int reads = 0;
    var fake = Fake(c => c.StartsWith("list") ? State(reads++ == 0 ? (desired == "Stopped" ? "Started" : "Stopped") : desired) : State(""), calls);
    await fake.TransitionAsync("site", "site", desired, default);
    Check(calls.Count == 3, "transition observed before and after " + desired);
}
{
    var calls = new List<string>();
    await Fails(() => Fake(c => c.StartsWith("list") ? State("Started") : new(1, "stop failed", ""), calls).TransitionAsync("site", "site", "Stopped", default), "failed stop propagates");
    Check(calls.Count == 2, "failed stop not retried");
}
{
    var root = Path.Combine(Path.GetTempPath(), "gwd-test-" + Guid.NewGuid().ToString("N"));
    var locks = Path.Combine(root, "locks"); var journals = Path.Combine(root, "attempts");
    try
    {
        using (var first = new IisDeploymentAttempt(locks, journals, new[] { "site:a", "pool:a", "path:a" }, "one", _ => { }))
        {
            await Fails(() => { using var other = new IisDeploymentAttempt(locks, journals, new[] { "site:a", "pool:b", "path:b" }, "two", _ => { }); return Task.CompletedTask; }, "same site rejects concurrent profile");
            first.Stage("PREFLIGHT", "RUNNING"); first.Stage("PREFLIGHT", "PASS");
            first.BeginMutation();
            first.Stage("STOP", "RUNNING");
            first.RecordRecovery("FILES_RESTORED / IIS_UNHEALTHY");
        }
        await Fails(() => { using var retry = new IisDeploymentAttempt(locks, journals, new[] { "site:b", "pool:a", "path:b" }, "retry", _ => { }); return Task.CompletedTask; }, "unresolved pool blocks changed site retry");
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(journals, "one.json")));
        Check(doc.RootElement.GetProperty("Stages").GetProperty("STOP").GetString() == "FAILED", "failed running stage persisted");
        Check(doc.RootElement.GetProperty("Stages").GetProperty("FILE_DEPLOY").GetString() == "SKIPPED", "failed STOP skips files");
        Check(doc.RootElement.GetProperty("Recovery").GetString() == "FILES_RESTORED / IIS_UNHEALTHY", "independent file/service recovery persisted");
        Check(doc.RootElement.GetProperty("DurationMs").TryGetProperty("STOP", out _), "stage duration persisted");
        using (var clean = new IisDeploymentAttempt(locks, journals, new[] { "site:c" }, "clean", _ => { })) { clean.BeginMutation(); clean.Resolve(); }
        using var again = new IisDeploymentAttempt(locks, journals, new[] { "site:c" }, "again", _ => { });
        Check(true, "resolved attempt allows new lease");
    }
    finally { Directory.Delete(root, true); }
}
{
    var calls = new List<string>(); var logs = new List<string>();
    await IisDiagnostics.CollectAsync(command => { calls.Add(command); if (command.Contains("apppool")) throw new IOException("access denied"); return Task.CompletedTask; },
        () => throw new IOException("Event Log denied"), "site", "pool", logs.Add);
    Check(calls.Count == 3, "one diagnostic failure preserves other IIS observations");
    Check(logs.Any(x => x.Contains("Event Log unavailable")) && logs.Any(x => x.Contains("access denied")), "Event Log failure nonfatal and explicit");
}
{
    var calls = new List<string>();
    await Fails(() => Fake(c => c.StartsWith("list") ? State("Stopped") : new(1, "HRESULT 0x80010006", ""), calls).TransitionAsync("site", "site", "Started", default), "start failure propagated for rollback");
    Check(calls.Count == 2, "start management failure never blindly retried");
}
{
    // Simulate the session writer's exact Windows file-sharing flags.
    var root = Path.Combine(Path.GetTempPath(), "gwd-log-sharing-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var file = Path.Combine(root, "active.log");
    try
    {
        using (var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.Read))
        using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false), 1024, leaveOpen: true))
        {
            writer.AutoFlush = true;
            writer.WriteLine("start");
            writer.WriteLine("original deployment error");
            Check(DeploymentLogTailReader.ReadLastLines(file, 1)
                .SequenceEqual(new[] { "original deployment error" }), "active writer permits diagnostic log-tail reader");
            writer.WriteLine("recovery failed");
            Check(DeploymentLogTailReader.ReadLastLines(file, 2)
                .SequenceEqual(new[] { "original deployment error", "recovery failed" }),
                "bounded log tail keeps the most recent lines while append writer remains open");
            Check(DeploymentLogTailReader.ReadLastLines(file, 0).Count == 0,
                "zero-line diagnostic request returns empty");
        }
        Check(DeploymentLogTailReader.ReadLastLines(Path.Combine(root, "missing.log"), 20).Count == 0,
            "missing active log does not prevent diagnostic recovery");
    }
    finally { Directory.Delete(root, true); }
}
Console.WriteLine($"{passed} checks passed; no IIS or production files accessed.");
