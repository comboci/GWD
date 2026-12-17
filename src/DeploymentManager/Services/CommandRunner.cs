using System.Diagnostics;
using System.Text;

namespace GenericWeb.DeploymentManager.Services;

public sealed class CommandRunner
{
    public CodeQualitySession? CodeQuality { get; set; }
    private readonly AsyncLocal<BuildPerformanceTrace?> _performance = new();
    private readonly AsyncLocal<IReadOnlyDictionary<string, string>?> _offlineNpmEnvironment = new();

    // Only the current build flow and its child processes inherit these settings.
    // No machine/user npm configuration is modified.
    internal static IReadOnlyDictionary<string, string> CreateOfflineNpmEnvironment(string cache) =>
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["npm_config_offline"] = "true",
            ["npm_config_cache"] = Path.GetFullPath(cache),
            ["npm_config_audit"] = "false",
            ["npm_config_fund"] = "false",
            ["npm_config_update_notifier"] = "false"
        };

    internal IDisposable BeginOfflineNpmEnvironment(string cache)
    {
        var previous = _offlineNpmEnvironment.Value;
        _offlineNpmEnvironment.Value = CreateOfflineNpmEnvironment(cache);
        return new PerformanceScope(() => _offlineNpmEnvironment.Value = previous);
    }
    internal IDisposable BeginPerformanceTrace(BuildPerformanceTrace trace)
    {
        var previous = _performance.Value;
        _performance.Value = trace;
        return new PerformanceScope(() => _performance.Value = previous);
    }
    private sealed class PerformanceScope(Action release) : IDisposable
    {
        public void Dispose() => release();
    }
    public event Action<string>? Output;
    public void Report(string message) => Output?.Invoke(SecretRedactor.Redact(message));

    public Task<CommandResult> RunAsync(string fileName, string arguments, string? workingDirectory = null, CancellationToken ct = default, TimeSpan? timeout = null, IReadOnlyDictionary<string, string?>? environment = null)
        => RunCoreAsync(fileName, arguments, workingDirectory, ct, timeout, environment, reportProcessOutput: true);

    // Keep inventory bytes for validation without synchronously writing every
    // URLACL line to the GUI/session and diagnostic collector. No other command
    // gets this policy. Timeout remains bounded and cancellation is unchanged.
    internal Task<CommandResult> RunUrlAclInventoryAsync(CancellationToken ct)
        => RunCoreAsync("netsh.exe", "http show urlacl", null, ct, TimeSpan.FromSeconds(60), null, reportProcessOutput: false);

    // A selected npm shim and its preflight must use the same Node host.
    internal static string ResolveNpmNodeExecutable(string npmDirectory)
    {
        var adjacent = Path.Combine(npmDirectory, "node.exe");
        return File.Exists(adjacent) ? adjacent : EnvironmentService.ResolveExecutable("node.exe", @"C:\Program Files\nodejs\node.exe");
    }

    private async Task<CommandResult> RunCoreAsync(string fileName, string arguments, string? workingDirectory,
        CancellationToken ct, TimeSpan? timeout, IReadOnlyDictionary<string, string?>? environment, bool reportProcessOutput)
    {
        ct.ThrowIfCancellationRequested();
        var performance = _performance.Value;
        var stage = performance?.CurrentWork?.Stage ?? "Unclassified";
        var nativeTool = Path.GetFileNameWithoutExtension(fileName);
        var msBuildDiagnostics = (nativeTool.Equals("dotnet", StringComparison.OrdinalIgnoreCase) ||
            nativeTool.Equals("MSBuild", StringComparison.OrdinalIgnoreCase)) &&
            arguments.Contains("-clp:PerformanceSummary", StringComparison.OrdinalIgnoreCase);
        var startedAtUtc = DateTimeOffset.UtcNow;
        var performanceWatch = Stopwatch.StartNew();
        var invocationTimestamp = Stopwatch.GetTimestamp();
        var baseline = OperationPerformanceBaseline.Current;
        var baselinePhase = baseline?.CurrentPhase;
        Stopwatch? processWatch = null;
        string? launchedExecutable = null;
        var processStarted = false;
        var diagnosticArguments = CommandArgumentEvidence.ForDiagnostics(fileName, arguments);
        var quality = CodeQuality;
        var qualityStage = quality?.Begin(fileName, diagnosticArguments);
        int? qualityExitCode = null;
        var qualityStatus = "Interrupted";
        try
        {
        var cwd = workingDirectory ?? Environment.CurrentDirectory;
        Report($">>> {fileName} {diagnosticArguments}");
        Report($"Working directory: {cwd}");

        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = cwd
        };
        // A Windows npm.cmd shim cannot be launched as an executable with shell
        // execution disabled. Run the same installed npm CLI through its Node host.
        if (OperatingSystem.IsWindows() && Path.GetFileName(fileName).Equals("npm.cmd", StringComparison.OrdinalIgnoreCase))
        {
            var directories = Path.IsPathFullyQualified(fileName) ? new[] { Path.GetDirectoryName(fileName)! } :
                (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => x.Trim().Trim('"')).Where(Path.IsPathFullyQualified);
            var npmDirectory = directories.FirstOrDefault(dir => File.Exists(Path.Combine(dir, "npm.cmd")));
            if (npmDirectory is null) throw new FileNotFoundException("Installed npm.cmd was not found.", fileName);
            var npmCli = Path.Combine(npmDirectory, "node_modules", "npm", "bin", "npm-cli.js");
            if (!File.Exists(npmCli)) throw new FileNotFoundException("Installed npm CLI was not found.", npmCli);
            psi.FileName = ResolveNpmNodeExecutable(npmDirectory);
            psi.Arguments = $"\"{npmCli}\" {arguments}";
        }
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["DOTNET_NOLOGO"] = "1";
        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                if (pair.Value is null) psi.Environment.Remove(pair.Key);
                else psi.Environment[pair.Key] = pair.Value;
            }
        }
        // Apply after the command's ordinary environment so an Offline Only
        // build also passes the policy to npm invoked by dotnet/MSBuild targets.
        if (_offlineNpmEnvironment.Value is { } offlineNpm)
            foreach (var pair in offlineNpm)
                psi.Environment[pair.Key] = pair.Value;

        if (Path.GetFileName(fileName).StartsWith("npm", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(fileName).StartsWith("node", StringComparison.OrdinalIgnoreCase))
        {
            // Keep enough memory available for Windows, IIS, the browser and dotnet.  V46's
            // fixed 8 GB ceiling was unsafe on machines with limited RAM/commit availability.
            var heapMb = GetSafeNodeHeapMb();
            psi.Environment["NODE_OPTIONS"] = $"--max-old-space-size={heapMb}";
            Report($"[NODE] Adaptive memory limit: {heapMb} MB (NODE_OPTIONS). Maximum allowed: 4096 MB.");
        }

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        const int MaxCapturedChars = 256_000;
        var lastOutputTimestamp = Stopwatch.GetTimestamp();
        void ObserveOutput()
        {
            var stamp = Stopwatch.GetTimestamp();
            var previous = Interlocked.Read(ref lastOutputTimestamp);
            // stdout and stderr notifications may race; never move this timestamp backwards.
            while (stamp > previous)
            {
                var current = Interlocked.CompareExchange(ref lastOutputTimestamp, stamp, previous);
                if (current == previous) return;
                previous = current;
            }
        }
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                ObserveOutput();
                AppendBounded(stdout, e.Data, MaxCapturedChars, reportProcessOutput);
                if (reportProcessOutput)
                {
                    quality?.Line(qualityStage, "stdout", e.Data);
                    Report(e.Data);
                }
            }
        };
        int ignoredDirectiveCount = 0;
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                ObserveOutput();
                AppendBounded(stderr, e.Data, MaxCapturedChars, reportProcessOutput);
                if (reportProcessOutput)
                {
                    quality?.Line(qualityStage, "stderr", e.Data);
                    var directiveWarning = e.Data.Contains(
                        "Module level directives cause errors when bundled, \"use client\" in \"", StringComparison.Ordinal)
                        && e.Data.Contains("\" was ignored.", StringComparison.Ordinal);
                    if (!directiveWarning || Interlocked.Increment(ref ignoredDirectiveCount) <= 3)
                        Report((directiveWarning ? "WARN: " : "ERR: ") + e.Data);
                }
            }
        };

        var processStartedTimestamp = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref lastOutputTimestamp, processStartedTimestamp);
        launchedExecutable = psi.FileName;
        processWatch = Stopwatch.StartNew();
        if (!process.Start()) throw new InvalidOperationException($"Could not start {fileName}.");
        processStarted = true;
        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }
        catch
        {
            StopUnexpectedProcess(process);
            throw;
        }

        using var timeoutCts = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : null;
        using var linked = timeoutCts is null
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        var heartbeatTask = Task.Run(async () =>
        {
            while (!heartbeatCts.Token.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(10), heartbeatCts.Token); }
                catch (OperationCanceledException) { break; }
                if (process.HasExited) break;
                var elapsed = Stopwatch.GetElapsedTime(processStartedTimestamp);
                var quiet = Stopwatch.GetElapsedTime(Interlocked.Read(ref lastOutputTimestamp));
                Report($"RUNNING: {Path.GetFileName(fileName)} — elapsed {elapsed.ToString(@"hh\:mm\:ss")}; last process output {quiet.TotalSeconds:0}s ago.");
                if (msBuildDiagnostics && quiet.TotalSeconds >= 9)
                {
                    try { Report("[MSBUILD LIVE] " + BuildProcessObservation.Describe(process.Id)); }
                    catch (Exception ex) { Report("[MSBUILD LIVE] Observation unavailable: " + ex.GetType().Name); }
                }
            }
        }, heartbeatCts.Token);

        try
        {
            try
            {
                await process.WaitForExitAsync(linked.Token);
                // WaitForExitAsync includes redirected stream completion and
                // honors the linked cancellation/deadline. Never do a second,
                // unbounded drain after the process has signaled exit.
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts?.IsCancellationRequested == true)
            {
                qualityStatus = "TimedOut";
                qualityExitCode = StopAndObserveRootExit(process, "Timeout");
                Report(InterruptionEvidence("TIMEOUT", fileName, qualityExitCode));
                var configuredTimeout = timeout ?? TimeSpan.Zero;
                var message = $"Process timed out after {configuredTimeout.TotalMinutes:0.#} minute(s): {fileName} {diagnosticArguments}";
                Report("TIMEOUT: " + message);
                throw new TimeoutException(message);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                qualityStatus = "Cancelled";
                qualityExitCode = StopAndObserveRootExit(process, "Cancellation");
                Report(InterruptionEvidence("CANCELLED", fileName, qualityExitCode));
                throw;
            }
            catch
            {
                StopUnexpectedProcess(process);
                throw;
            }
        }
        finally
        {
            // Observe and stop the heartbeat on success, timeout, cancellation or failure.
            heartbeatCts.Cancel();
            try { await heartbeatTask; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Stop process heartbeat"); }
        }

        var duration = Stopwatch.GetElapsedTime(processStartedTimestamp);
        if (ignoredDirectiveCount > 3)
            Report($"WARN: {ignoredDirectiveCount} ignored use-client directives in total (first 3 shown).");
        Report($"<<< Exit code {process.ExitCode}; duration {duration.TotalSeconds:0.0}s");
        qualityExitCode = process.ExitCode;
        qualityStatus = "Completed";
        if (!reportProcessOutput)
        {
            var summary = $"[IIS][URLACL] Captured stdout_chars={stdout.Length}; stderr_chars={stderr.Length}; raw inventory not streamed to log.";
            Report(summary);
            quality?.Line(qualityStage, "stdout", summary);
        }
        if (msBuildDiagnostics)
        {
            var timing = MsBuildTimingSummary.Capture(stdout.ToString());
            performance?.RecordMsBuildSummary(timing);
            Report("[MSBUILD] " + (timing.StartsWith("No MSBuild", StringComparison.Ordinal)
                ? timing : "Performance summary captured; see Build Performance."));
        }
        return new CommandResult(process.ExitCode, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            performanceWatch.Stop();
            processWatch?.Stop();
            // The process interval includes startup, output draining and termination handling,
            // not exclusively CPU time. A failed launch is an invocation, not a child process.
            var processMs = processStarted ? processWatch?.Elapsed.TotalMilliseconds : null;
            if (performance is not null)
                performance.RecordCommand(new BuildCommandInvocation(stage, SecretRedactor.Redact(fileName),
                    SecretRedactor.Redact(diagnosticArguments), SecretRedactor.Redact(workingDirectory ?? Environment.CurrentDirectory),
                    startedAtUtc, DateTimeOffset.UtcNow, performanceWatch.Elapsed.TotalMilliseconds, qualityExitCode, qualityStatus)
                {
                    ProcessStarted = processStarted,
                    ActualExecutable = SecretRedactor.Redact(launchedExecutable),
                    ProcessAndOutputMilliseconds = processMs
                });
            if (baseline is not null)
            {
                try
                {
                    baseline.RecordCommand(baselinePhase, stage, fileName, launchedExecutable, diagnosticArguments,
                        invocationTimestamp, performanceWatch.Elapsed.TotalMilliseconds, processStarted, processMs, qualityExitCode, qualityStatus);
                }
                catch (Exception ex)
                {
                    baseline.NoteObserverError();
                    try { InternalDiagnostics.Record(ex, "Performance baseline command observation"); } catch { }
                }
            }
            quality?.End(qualityStage, qualityExitCode, qualityStatus);
        }
    }

    private static void StopUnexpectedProcess(Process process)
        => _ = StopAndObserveRootExit(process, "Failed process supervision");

    // A best-effort Kill(true) and an observed root exit do not prove that
    // detached children stopped or stopped writing. Leave that claim unknown.
    private static int? StopAndObserveRootExit(Process process, string reason)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) { RecordStopDiagnostic(ex, reason + " / request stop"); }
        try { return process.WaitForExit(5000) ? process.ExitCode : null; }
        catch (Exception ex) { RecordStopDiagnostic(ex, reason + " / observe root exit"); return null; }
    }

    private static void RecordStopDiagnostic(Exception exception, string context)
    {
        try { InternalDiagnostics.Record(exception, context); }
        catch { /* Do not mask cancellation or timeout with diagnostics I/O. */ }
    }

    private static string InterruptionEvidence(string state, string executable, int? rootExitCode)
        => $"{state}: {Path.GetFileName(executable)}; root exit " +
            (rootExitCode.HasValue ? $"observed ({rootExitCode.Value})" : "NOT_CONFIRMED") +
            "; descendant termination NOT_VERIFIED.";

    private static void AppendBounded(StringBuilder buffer, string line, int maxChars, bool streamed = true)
    {
        buffer.AppendLine(line);
        if (buffer.Length <= maxChars) return;
        var remove = buffer.Length - (maxChars / 2);
        buffer.Remove(0, remove);
        buffer.Insert(0, streamed
            ? "[... earlier process output omitted from in-memory buffer; full output remains in the deployment log ...]\r\n"
            : "[... earlier process output omitted from in-memory buffer; raw inventory not logged ...]\r\n");
    }

    private static int GetSafeNodeHeapMb()
    {
        const int minimumMb = 1536;
        const int maximumMb = 4096;

        // An administrator can lower the value for a constrained deployment machine.  The
        // upper bound is intentional: an override must not recreate the V46 system-pressure bug.
        var configured = Environment.GetEnvironmentVariable("GWDM_NODE_HEAP_MB");
        if (int.TryParse(configured, out var configuredMb))
            return Math.Clamp(configuredMb, minimumMb, maximumMb);

        var availableBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (availableBytes <= 0)
            return 2048;

        var availableMb = availableBytes / 1024L / 1024L;
        var adaptiveMb = availableMb * 30L / 100L;
        return (int)Math.Clamp(adaptiveMb, minimumMb, maximumMb);
    }

    internal Task<CommandResult> RunIisInventoryAsync(string appcmd, string command, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(30);
        return IisInventoryReader.ReadAsync(command,
            (args, token) => RunAsync(appcmd, args, ct: token, timeout: limit),
            (kind, token) => Task.FromResult(IisInventoryReader.ConfirmLocalEmpty(kind, token)), Report, ct);
    }

    public async Task<CommandResult> RunCheckedAsync(string fileName, string arguments, string? workingDirectory = null, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var result = await RunAsync(fileName, arguments, workingDirectory, ct, timeout);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{fileName} exited with code {result.ExitCode}.\r\n{result.Error}\r\n{result.Output}");
        return result;
    }

    public async Task<int> RunInteractiveAsync(string fileName, string arguments = "", string? workingDirectory = null, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = true,
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(fileName) ?? Environment.CurrentDirectory
        };
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {fileName}.");
        try
        {
            await process.WaitForExitAsync(ct);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Report(InterruptionEvidence("CANCELLED", fileName, StopAndObserveRootExit(process, "Interactive cancellation")));
            throw;
        }
    }
}
