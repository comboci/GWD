using System.Diagnostics;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed record BuildPerformanceStage(string Name, TimeSpan Elapsed, string Detail, string Status = "DONE")
{
    public bool Skipped => string.Equals(Status, "SKIPPED", StringComparison.OrdinalIgnoreCase);
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset EndedAtUtc { get; init; }
    public DateTime? StartedUtc => StartedAtUtc == default ? null : StartedAtUtc.UtcDateTime;
    public DateTime? FinishedUtc => EndedAtUtc == default ? null : EndedAtUtc.UtcDateTime;
}

public sealed record BuildCommandInvocation(string Stage, string Executable, string Arguments, string WorkingDirectory,
    DateTimeOffset StartedAtUtc, DateTimeOffset EndedAtUtc, double ElapsedMilliseconds, int? ExitCode, string Status)
{
    public bool ProcessStarted { get; init; }
    public string? ActualExecutable { get; init; }
    public double? ProcessAndOutputMilliseconds { get; init; }
}

public sealed record DeploymentWorkProgress(string Stage, long StartedTimestamp, int Completed = 0, int? Total = null)
{
    public TimeSpan Elapsed => Stopwatch.GetElapsedTime(StartedTimestamp);
    public int? Percent => Total is > 0 ? (int)Math.Clamp(100L * Completed / Total.Value, 0, 100) : null;
}

public sealed class BuildPerformanceTrace
{
    private readonly Stopwatch _total = Stopwatch.StartNew();
    private readonly List<BuildPerformanceStage> _stages = new();
    private readonly List<BuildCommandInvocation> _commands = new();
    private readonly List<string> _msBuildTimingSummaries = new();
    public IReadOnlyList<string> MsBuildTimingSummaries { get { lock (_gate) return _msBuildTimingSummaries.ToArray(); } }
    internal void RecordMsBuildSummary(string summary) { lock (_gate) _msBuildTimingSummaries.Add(SecretRedactor.Redact(summary)); }
    public IReadOnlyList<BuildCommandInvocation> Commands { get { lock (_gate) return _commands.ToArray(); } }
    public ArtifactReleaseEvidence? ArtifactEvidence { get; internal set; }
    public string? RuntimeVerificationDetail { get; internal set; }
    public string? BackupVerificationDetail { get; internal set; }
    public double? OperationToSuccessMilliseconds { get; private set; }
    public IReadOnlyDictionary<string, double> IisStageMilliseconds { get; private set; } = new Dictionary<string, double>();
    public IReadOnlyList<IisStageTiming> IisStageTimings { get; private set; } = Array.Empty<IisStageTiming>();
    private double RunnerMilliseconds(string executable, string prefix) => Commands
        .Where(command => Path.GetFileNameWithoutExtension(command.Executable).Equals(executable, StringComparison.OrdinalIgnoreCase) &&
            command.Arguments.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Sum(x => x.ElapsedMilliseconds);
    public double DotNetBuildMilliseconds => RunnerMilliseconds("dotnet", "build ");
    public double DotNetPublishMilliseconds => RunnerMilliseconds("dotnet", "publish ");
    public double NpmBuildMilliseconds => RunnerMilliseconds("npm", "run build");
    public double BuildCommandMilliseconds => DotNetBuildMilliseconds + DotNetPublishMilliseconds + NpmBuildMilliseconds;
    // Compatibility alias for existing callers. Not an exclusive compiler duration.
    public double CompileMilliseconds => BuildCommandMilliseconds;
    public double? OutsideBuildMilliseconds => OperationToSuccessMilliseconds is double total
        ? Math.Max(0, total - TotalElapsed.TotalMilliseconds) : null;
    public void RecordOperationToSuccess(TimeSpan elapsed, IReadOnlyDictionary<string,double>? iisStages,
        IReadOnlyList<IisStageTiming>? occurrences = null)
    {
        OperationToSuccessMilliseconds = elapsed.TotalMilliseconds;
        RecordIisStageTimings(iisStages, occurrences);
    }
    internal void RecordIisStageTimings(IReadOnlyDictionary<string,double>? iisStages,
        IReadOnlyList<IisStageTiming>? occurrences)
    {
        IisStageMilliseconds = iisStages is null ? new Dictionary<string,double>() : new Dictionary<string,double>(iisStages);
        IisStageTimings = occurrences?.ToArray() ?? Array.Empty<IisStageTiming>();
    }
    internal void RecordCommand(BuildCommandInvocation command) { lock (_gate) _commands.Add(command); }
    private readonly object _gate = new();
    private DeploymentWorkProgress? _currentWork;
    public DeploymentWorkProgress? CurrentWork => Volatile.Read(ref _currentWork);

    internal void UpdateWork(string stage, int completed, int? total)
    {
        var before = CurrentWork;
        var started = before?.Stage == stage ? before.StartedTimestamp : Stopwatch.GetTimestamp();
        Volatile.Write(ref _currentWork, new DeploymentWorkProgress(stage, started, completed, total));
    }


    public BuildPerformanceTrace(string buildMode, string dependencyMode)
    {
        StartedAt = DateTime.Now;
        BuildMode = buildMode;
        DependencyMode = dependencyMode;
    }

    public DateTime StartedAt { get; }
    public DateTime? CompletedAt { get; private set; }
    public string BuildMode { get; }
    public string DependencyMode { get; }
    public TimeSpan TotalElapsed => _total.Elapsed;
    public IReadOnlyList<BuildPerformanceStage> Stages { get { lock (_gate) return _stages.ToArray(); } }

    public T Measure<T>(string name, Func<T> action, string detail = "")
    {
        UpdateWork(name, 0, null);
        var startedAt = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();
        try
        {
            var result = action();
            sw.Stop();
            AddMeasuredResult(name, sw.Elapsed, detail, result, startedAt);
            return result;
        }
        catch (Exception ex) { sw.Stop(); Add(name, sw.Elapsed, AppendError(detail, ex), "FAILED", startedAt); throw; }
    }

    public void Measure(string name, Action action, string detail = "")
    {
        UpdateWork(name, 0, null);
        var startedAt = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();
        try { action(); sw.Stop(); Add(name, sw.Elapsed, detail, startedAtUtc: startedAt); }
        catch (Exception ex) { sw.Stop(); Add(name, sw.Elapsed, AppendError(detail, ex), "FAILED", startedAt); throw; }
    }

    public async Task<T> MeasureAsync<T>(string name, Func<Task<T>> action, string detail = "")
    {
        UpdateWork(name, 0, null);
        var startedAt = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();
        try
        {
            var result = await action();
            sw.Stop();
            // RunAsync returns nonzero exit codes instead of throwing (including retryable failures).
            // Preserve the result for the caller's retry/error policy, but never label it DONE.
            AddMeasuredResult(name, sw.Elapsed, detail, result, startedAt);
            return result;
        }
        catch (Exception ex) { sw.Stop(); Add(name, sw.Elapsed, AppendError(detail, ex), "FAILED", startedAt); throw; }
    }

    public async Task MeasureAsync(string name, Func<Task> action, string detail = "")
    {
        UpdateWork(name, 0, null);
        var startedAt = DateTimeOffset.UtcNow;
        var sw = Stopwatch.StartNew();
        try { await action(); sw.Stop(); Add(name, sw.Elapsed, detail, startedAtUtc: startedAt); }
        catch (Exception ex) { sw.Stop(); Add(name, sw.Elapsed, AppendError(detail, ex), "FAILED", startedAt); throw; }
    }

    public void AddSkipped(string name, string detail)
        => Add(name, TimeSpan.Zero, detail, "SKIPPED");

    public void Complete()
    {
        if (CompletedAt.HasValue) return;
        _total.Stop();
        Volatile.Write(ref _currentWork, null);
        CompletedAt = DateTime.Now;
    }

    private void AddMeasuredResult<T>(string name, TimeSpan elapsed, string detail, T result, DateTimeOffset startedAt)
    {
        if (result is CommandResult command && command.ExitCode != 0)
            Add(name, elapsed, detail + $" Process exit code: {command.ExitCode}.", "FAILED", startedAt);
        else if (result is DeploymentService.OfflinePackageValidation offline && !offline.Ok)
            Add(name, elapsed, detail + " Validation failed: " + offline.Detail, "FAILED", startedAt);
        else if (result is ValueTuple<bool, string> probe && !probe.Item1)
            Add(name, elapsed, detail + " Validation failed: " + probe.Item2, "FAILED", startedAt);
        else if (result is System.Runtime.CompilerServices.ITuple tuple && tuple.Length > 0 &&
            tuple[0] is StandardTransferResult transfer && !transfer.Success)
            Add(name, elapsed, detail + " Transfer status: " + transfer.TransferStatus, "FAILED", startedAt);
        else
            Add(name, elapsed, detail, startedAtUtc: startedAt);
    }

    private void Add(string name, TimeSpan elapsed, string detail, string status = "DONE", DateTimeOffset? startedAtUtc = null)
    {
        var ended = DateTimeOffset.UtcNow;
        lock (_gate) _stages.Add(new BuildPerformanceStage(name, elapsed, SecretRedactor.Redact(detail), status)
            { StartedAtUtc = startedAtUtc ?? ended, EndedAtUtc = ended });
        if (status != "SKIPPED") Volatile.Write(ref _currentWork, null);
    }

    private static string AppendError(string detail, Exception ex) =>
        string.IsNullOrWhiteSpace(detail) ? ex.Message : detail + " Error: " + ex.Message;

    internal static string FormatElapsed(TimeSpan elapsed)
        => elapsed.ToString(elapsed.TotalDays >= 1 ? @"d\.hh\:mm\:ss\.fff" : @"hh\:mm\:ss\.fff");

    internal static string FormatObservedSeconds(double? milliseconds)
        => milliseconds is double observed ? $"{observed / 1000:F3}s" : "NOT_OBSERVED";

    public string ToPlainText()
    {
        var stages = Stages;
        var total = TotalElapsed.TotalMilliseconds <= 0 ? 1 : TotalElapsed.TotalMilliseconds;
        var lines = new List<string>
        {
            "Generic Web Deployment Manager — Build Performance",
            $"Started: {StartedAt:yyyy-MM-dd HH:mm:ss}",
            $"Build mode: {BuildMode}",
            $"Dependency mode: {DependencyMode}",
            $"BUILD TOTAL: {FormatElapsed(TotalElapsed)}",
            "",
            "Stage                                      Time          %    Status / Detail",
            new string('-', 100)
        };
        foreach (var s in stages.OrderByDescending(x => x.Elapsed))
        {
            var pct = s.Skipped ? 0 : (s.Elapsed.TotalMilliseconds / total) * 100.0;
            var status = s.Status;
            lines.Add($"{s.Name,-42} {FormatElapsed(s.Elapsed),13} {pct,6:0.0}%  {status}  {s.Detail}".TrimEnd());
        }
        if (stages.Count > 0)
        {
            var top = stages.Where(x => !x.Skipped).OrderByDescending(x => x.Elapsed).Take(3).ToArray();
            lines.Add("");
            lines.Add("Top time consumers:");
            for (var i = 0; i < top.Length; i++) lines.Add($"{i + 1}. {top[i].Name} — {FormatElapsed(top[i].Elapsed)}");
        }
        lines.Add("");
        var commands = Commands;
        int CountCommands(string executable, string prefix) => commands.Count(command =>
            Path.GetFileNameWithoutExtension(command.Executable).Equals(executable, StringComparison.OrdinalIgnoreCase) &&
            command.Arguments.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        lines.Add($"Build tool runner durations (sum): {BuildCommandMilliseconds / 1000:F3} s");
        lines.Add($"dotnet build: {DotNetBuildMilliseconds / 1000:F3} s; dotnet publish: {DotNetPublishMilliseconds / 1000:F3} s; GWD npm build: {NpmBuildMilliseconds / 1000:F3} s.");
        lines.Add("Runner durations include process launch, restore, nested work and output. Exclusive C# time is not measured by this total; see MSBuild Csc task summary when available. Do not sum overlapping stages.");
        lines.Add($"Top-level command counts: dotnet build={CountCommands("dotnet", "build ")}; dotnet publish={CountCommands("dotnet", "publish ")}; GWD npm ci={CountCommands("npm", "ci ")}; GWD npm build={CountCommands("npm", "run build")}.");
        lines.Add($"All runner invocations={commands.Count}; processes started={commands.Count(c => c.ProcessStarted)}; failed launches/not started={commands.Count(c => !c.ProcessStarted)}.");
        int CountStarted(string executable, string prefix) => commands.Count(command => command.ProcessStarted &&
            Path.GetFileNameWithoutExtension(command.Executable).Equals(executable, StringComparison.OrdinalIgnoreCase) &&
            command.Arguments.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        lines.Add($"Actually started: dotnet build={CountStarted("dotnet", "build ")}; dotnet publish={CountStarted("dotnet", "publish ")}; GWD npm ci={CountStarted("npm", "ci ")}; GWD npm build={CountStarted("npm", "run build")}.");
        lines.Add("MSBuild-owned child processes are included in parent elapsed time. Descendant observations in the live log are samples, not complete invocation counts.");
        lines.Add("MSBuild timing (inclusive/possibly parallel; do not sum with parent durations):");
        var summaries = MsBuildTimingSummaries;
        if (summaries.Count == 0) lines.Add("No MSBuild performance summary captured for this operation.");
        else foreach (var summary in summaries) lines.Add(summary);
        lines.Add($"Total until SUCCESS status: {FormatObservedSeconds(OperationToSuccessMilliseconds)}");
        lines.Add($"Outside build pipeline (includes IIS, history and other unclassified work): {FormatObservedSeconds(OutsideBuildMilliseconds)}");
        lines.Add("IIS stage cumulative measured durations (all occurrences; BUILD may overlap Build TOTAL):");
        foreach (var item in IisStageMilliseconds) lines.Add($"{item.Key}: {item.Value:F0} ms");
        lines.Add("IIS stage occurrence history (monotonic elapsed; unknown is not zero):");
        foreach (var item in IisStageTimings)
            lines.Add($"{item.Name} | {item.Status} | start={item.StartedAtUtc?.ToString("O") ?? "unknown"} | end={item.EndedAtUtc?.ToString("O") ?? "unknown"} | elapsed={item.ElapsedMilliseconds?.ToString("F3") ?? "unknown"} ms");
        lines.Add("Runtime completion evidence: " + (RuntimeVerificationDetail ?? "NOT_RECORDED"));
        lines.Add("Backup completion evidence: " + (BackupVerificationDetail ?? "NOT_RECORDED"));
        lines.Add("Command invocations (logical process timings; physical disk I/O not measured):");
        foreach (var command in commands)
        {
            lines.Add($"{command.StartedAtUtc:O} - {command.EndedAtUtc:O} | {command.Stage} | {command.Status} | exit={command.ExitCode?.ToString() ?? "unknown"} | runner={command.ElapsedMilliseconds:F0}ms | process+output={command.ProcessAndOutputMilliseconds?.ToString("F0") ?? "not started"}ms | {command.Executable} {command.Arguments}");
            lines.Add($"  cwd={command.WorkingDirectory}; launched={command.ActualExecutable ?? "unknown"}; started={command.ProcessStarted}");
        }
        lines.Add("Recorded arguments are requested properties, not MSBuild-evaluated properties. Review redacted reports locally before sharing; do not export raw Binlogs automatically.");
        lines.Add("Background Cleanup duration/status is recorded independently in the PostSuccessCleanup receipts.");
        return SecretRedactor.Redact(string.Join(Environment.NewLine, lines));
    }
}
