using System.Diagnostics;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

public sealed record BaselinePhase(string Name, double StartedMilliseconds, double ElapsedMilliseconds);
public sealed record BaselineIisObservation(string Name, string Status, double? StartedMilliseconds, double EndedMilliseconds, double? ElapsedMilliseconds);
public sealed record BaselineCommand(string Phase, string BuildStage, string Tool, string? LaunchedTool, string Operation,
    string? RequestedConfiguration, string[] ObservedOptions, double StartedMilliseconds,
    double RunnerMilliseconds, bool ProcessStarted, double? ProcessAndOutputMilliseconds, int? ExitCode, string Status);
public sealed record OperationPerformanceReport(int SchemaVersion, string Operation, string Outcome, DateTimeOffset StartedAtUtc,
    double WallMilliseconds, double ObservedRunnerWallMilliseconds, double OutsideObservedRunnerMilliseconds,
    int RunnerInvocations, int ProcessesStarted, int DotNetBuildProcesses, int DotNetPublishProcesses, int GwdNpmBuildProcesses,
    IReadOnlyList<BaselinePhase> Phases, IReadOnlyList<BaselineCommand> Commands, IReadOnlyList<BaselineIisObservation> IisObservations,
    string Coverage, string ChildAttribution);

// Optional operation-local observer, never an execution engine. It does not run
// probes, read source/cache files, change command arguments, or evaluate MSBuild.
// A separate AsyncLocal lets the same operation include nested runner instances
// (e.g. CLI validation), without merging unrelated pre-existing background work.
public sealed class OperationPerformanceBaseline : IDisposable
{
    private static readonly AsyncLocal<OperationPerformanceBaseline?> Active = new();
    public static OperationPerformanceBaseline? Current => Active.Value;
    private readonly OperationPerformanceBaseline? _previous;
    private readonly Action<OperationPerformanceReport>? _onComplete;
    private readonly object _gate = new();
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
    private readonly string _operation;
    private readonly List<BaselinePhase> _phases = new();
    private readonly List<BaselineCommand> _commands = new();
    private readonly List<BaselineIisObservation> _iis = new();
    private readonly Dictionary<string, long> _iisOpen = new(StringComparer.Ordinal);
    private string _phase = "Operation entry";
    private long _phaseStart;
    private OperationPerformanceReport? _report;
    private int _observerErrors;

    internal void NoteObserverError() => Interlocked.Increment(ref _observerErrors);

    private OperationPerformanceBaseline(string operation, Action<OperationPerformanceReport>? onComplete)
    {
        _operation = operation;
        _onComplete = onComplete;
        _phaseStart = _started;
        _previous = Active.Value;
        Active.Value = this;
    }

    public static OperationPerformanceBaseline Begin(string operation, Action<OperationPerformanceReport>? onComplete = null)
        => new(operation, onComplete);

    public string CurrentPhase { get { lock (_gate) return _phase; } }
    private double Offset(long timestamp) => Stopwatch.GetElapsedTime(_started, timestamp).TotalMilliseconds;

    public void MarkPhase(string phase)
    {
        lock (_gate)
        {
            if (_report is not null || _phase == phase) return;
            var now = Stopwatch.GetTimestamp();
            _phases.Add(new(_phase, Offset(_phaseStart), Stopwatch.GetElapsedTime(_phaseStart, now).TotalMilliseconds));
            _phase = phase;
            _phaseStart = now;
        }
    }

    internal void ObserveIisStage(string name, string status)
    {
        lock (_gate)
        {
            if (_report is not null) return;
            var now = Stopwatch.GetTimestamp();
            if (status == "RUNNING")
            {
                if (_iisOpen.Remove(name, out var previous))
                    _iis.Add(new(name, "SUPERSEDED_WITHOUT_COMPLETION", Offset(previous), Offset(now),
                        Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds));
                _iisOpen[name] = now;
                return;
            }
            if (_iisOpen.Remove(name, out var started))
                _iis.Add(new(name, status, Offset(started), Offset(now), Stopwatch.GetElapsedTime(started, now).TotalMilliseconds));
            else
                _iis.Add(new(name, status, null, Offset(now), status == "SKIPPED" ? 0 : null));
        }
    }

    internal void RecordCommand(string? phase, string stage, string executable, string? actualExecutable, string arguments,
        long started, double runnerMilliseconds, bool processStarted, double? processMilliseconds, int? exitCode, string status)
    {
        // Record only an allowlisted command kind and option NAMES, not arbitrary
        // command lines, environment values, working paths, connection strings or logs.
        // This is requested configuration, not evaluated properties from a Binlog.
        var tool = SafeTool(executable);
        var operation = tool switch
        {
            "dotnet" => FirstKnownVerb(arguments, "build", "publish", "restore", "--version", "--list-sdks", "--list-runtimes", "msbuild"),
            "npm" => Regex.IsMatch(arguments, @"^\s*run(?:-script)?\s+build(?:[:\w.-]+)?(?:\s|$)", RegexOptions.IgnoreCase)
                ? "build" : FirstKnownVerb(arguments, "ci", "install", "--version"),
            "appcmd" => FirstKnownVerb(arguments, "list", "set", "start", "stop", "add", "delete", "recycle"),
            _ => "other"
        };
        var requested = tool == "dotnet" ? Regex.Match(arguments,
            @"(?:^|\s)(?:-c|--configuration)\s+[""]?(Debug|Release)[""]?(?=\s|$)", RegexOptions.IgnoreCase) : Match.Empty;
        var optionNames = tool == "dotnet" ? new[] { "--no-restore", "--no-build", "--no-incremental", "--self-contained",
            "--framework", "-f", "--runtime", "-r", "--output", "-o", "-p:RestorePackagesPath", "-p:RestoreConfigFile", "-p:RestoreSources",
            "-p:SkipClientBuild", "-p:PublishProfile", "-bl" }.Where(option =>
                Regex.IsMatch(arguments, @"(?:^|\s|"")" + Regex.Escape(option) + @"(?=$|[\s=:""])", RegexOptions.IgnoreCase)).ToArray()
            : Array.Empty<string>();
        lock (_gate)
        {
            if (_report is not null) return;
            _commands.Add(new(phase ?? "Unclassified", stage, tool, actualExecutable is null ? null : SafeTool(actualExecutable),
                operation, requested.Success ? requested.Groups[1].Value : null, optionNames, Offset(started), runnerMilliseconds,
                processStarted, processMilliseconds, exitCode, status));
        }
    }

    private static string SafeTool(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        return name is "dotnet" or "msbuild" or "npm" or "node" or "appcmd" or "netsh" or "icacls" or "sqlcmd" or
            "powershell" or "pwsh" or "robocopy" or "cmd" or "where" or "dism" or "sc" ? name : "other";
    }

    private static string FirstKnownVerb(string arguments, params string[] choices)
    {
        var value = arguments.TrimStart();
        return choices.FirstOrDefault(choice => value.Equals(choice, StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith(choice + " ", StringComparison.OrdinalIgnoreCase)) ?? "other";
    }

    public OperationPerformanceReport Complete(string outcome)
    {
        OperationPerformanceReport report;
        lock (_gate)
        {
            if (_report is not null) return _report;
            var now = Stopwatch.GetTimestamp();
            var total = Offset(now);
            _phases.Add(new(_phase, Offset(_phaseStart), Stopwatch.GetElapsedTime(_phaseStart, now).TotalMilliseconds));
            foreach (var (name, started) in _iisOpen)
                _iis.Add(new(name, "NOT_COMPLETED", Offset(started), total, Stopwatch.GetElapsedTime(started, now).TotalMilliseconds));
            _iisOpen.Clear();
            var commands = _commands.OrderBy(c => c.StartedMilliseconds).ToArray();
            // Merge observed runner intervals. Summing parallel/nested durations
            // would exaggerate coverage; outside time is residual wall time only.
            double covered = 0, end = 0;
            foreach (var command in commands)
            {
                var left = Math.Clamp(command.StartedMilliseconds, 0, total);
                var right = Math.Clamp(command.StartedMilliseconds + command.RunnerMilliseconds, left, total);
                covered += Math.Max(0, right - Math.Max(left, end));
                end = Math.Max(end, right);
            }
            int Count(string tool, string verb) => commands.Count(c => c.ProcessStarted && c.Tool == tool && c.Operation == verb);
            report = new(1, _operation, outcome, _startedUtc, total, covered, Math.Max(0, total - covered),
                commands.Length, commands.Count(c => c.ProcessStarted), Count("dotnet", "build"), Count("dotnet", "publish"), Count("npm", "build"),
                _phases.ToArray(), commands, _iis.ToArray(),
                "Only completed CommandRunner.RunAsync calls within this operation are observed; pre-existing background workers, direct in-process SQL/HTTP, interactive runners and child processes are not counted. IIS observations may overlap phases. GUI timing starts at operation entry, excludes final dialogs where explicitly completed, and can include operator confirmations. Observer errors=" + Volatile.Read(ref _observerErrors) + "; any observer error means coverage is incomplete.",
                "NOT_MEASURED: use a separately authorized local MSBuild Binlog and child-process timing. Requested command flags are not effective evaluated properties.");
            _report = report;
        }
        // Optional diagnostics must never turn a valid deployment into a failed one.
        try { _onComplete?.Invoke(report); }
        catch (Exception ex) { try { InternalDiagnostics.Record(ex, "Performance baseline report callback"); } catch { } }
        return report;
    }

    public void Dispose()
    {
        try { Complete("NOT_COMPLETED"); }
        finally { if (ReferenceEquals(Active.Value, this)) Active.Value = _previous; }
    }
}
