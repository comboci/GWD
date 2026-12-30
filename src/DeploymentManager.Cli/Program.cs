using GenericWeb.DeploymentManager.Models;
using GenericWeb.DeploymentManager.Cli;
using GenericWeb.DeploymentManager.Services;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

return await CliApplication.RunAsync(args);

internal static class CliApplication
{
    private static readonly string Version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task<int> RunAsync(string[] args)
    {
        var started = Stopwatch.StartNew();
        Arguments? parsed = null;
        OperationPerformanceBaseline? baseline = null;
        CliVisualSession? visual = null;
        CliResult result;
        try
        {
            parsed = Arguments.Parse(args);
            if (args.Length == 0 || parsed.Has("help") || parsed.Command is "help" or "--help" or "-h")
            {
                Console.Out.WriteLine(HelpText());
                return 0;
            }
            if (parsed.Command == "cleanup-worker")
            {
                var app = new AppDataService();
                var log = Path.Combine(app.Logs, "cleanup-" + Guid.NewGuid().ToString("N") + ".log");
                using var output = new StreamWriter(log, append: false) { AutoFlush = true };
                await PostSuccessArtifactCleanup.RunAsync(app.Root, line => output.WriteLine(Redact(line)), CancellationToken.None);
                return 0;
            }
            AppContext.SetSwitch("Switch.Microsoft.Data.SqlClient.UseManagedNetworkingOnWindows", true);
            if (parsed.Has("performance-baseline") && parsed.Command is ("compile" or "publish-only" or "publish-folder" or "direct-publish" or "prepared-copy" or "publish" or "deploy") && !parsed.Has("dry-run"))
            {
                baseline = OperationPerformanceBaseline.Begin("CLI " + parsed.Command);
                baseline.MarkPhase("Profile loading / validation");
            }
            if (parsed.Has("show-ui"))
            {
                if (parsed.Command != "deploy" || parsed.Get("show-ui") is not null ||
                    !string.Equals(parsed.Get("mode") ?? "full", "full", StringComparison.OrdinalIgnoreCase))
                    throw new CliFailure(2, "--show-ui is a switch for Full Deploy only.");
                visual = CliVisualSession.TryStart(RequireProject(parsed), "full", parsed.Has("dry-run"));
            }
            result = await ExecuteAsync(parsed);
        }
        catch (CliFailure ex)
        {
            result = CliResult.Fail(parsed?.Command ?? args.FirstOrDefault() ?? "", parsed?.Project, Redact(ex.Message), ex.ExitCode);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Redact(ex.ToString()));
            result = CliResult.Fail(parsed?.Command ?? args.FirstOrDefault() ?? "", parsed?.Project, Redact(ex.Message), 1);
        }
        result.DurationSeconds = Math.Round(started.Elapsed.TotalSeconds, 3);
        if (baseline is not null)
        {
            try
            {
                var outcome = result.Data.TryGetValue("artifactStatus", out var rawStatus) && rawStatus is string artifactStatus
                    ? artifactStatus
                    : result.Success ? "SUCCESS" : "FAILED";
                result.Data["performanceBaseline"] = baseline.Complete(outcome);
            }
            finally { baseline.Dispose(); }
        }
        var json = JsonSerializer.Serialize(result, JsonOptions);
        if (parsed?.Command != "publish-only" && !(parsed?.Command == "backups" && parsed.Subcommand == "plan") && !string.IsNullOrWhiteSpace(parsed?.Get("result-file")))
        {
            try
            {
                var file = Path.GetFullPath(parsed.Get("result-file")!);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, json, new UTF8Encoding(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                // A reporting failure must not mask a completed operation or
                // suppress the handoff of its durable cleanup queue.
                var warning = "Result file was not written (" + ex.GetType().Name + "). Operation outcome is available on stdout.";
                result.Warnings.Add(warning);
                result.Data["resultFileStatus"] = "FAILED";
                Console.Error.WriteLine("[RESULT FILE] " + warning);
                json = JsonSerializer.Serialize(result, JsonOptions);
            }
        }
        // Parsing itself may have rejected a duplicate or malformed argument.
        // Honor an explicit JSON-output request even before Arguments exists.
        var requestedJson = string.Equals(parsed?.Get("output"), "json", StringComparison.OrdinalIgnoreCase) ||
            (parsed is null && args.Zip(args.Skip(1)).Any(pair =>
                pair.First.Equals("--output", StringComparison.OrdinalIgnoreCase) &&
                pair.Second.Equals("json", StringComparison.OrdinalIgnoreCase)));
        if (requestedJson) Console.Out.WriteLine(json);
        else Console.Out.WriteLine(result.Success ? $"SUCCESS: {result.Operation}" : $"FAILED ({result.ExitCode}): {string.Join("; ", result.Errors)}");
        // Output and measured operation duration have already been published.
        // A separate worker owns the durable queue; CLI does not wait for cleanup.
        Console.Out.Flush();
        if (result.Success && result.StartCleanup)
        {
            try { StartDetachedCleanupWorker(); }
            catch (Exception ex) { Console.Error.WriteLine("[CLEANUP] Pending (worker launch failed): " + Redact(ex.Message)); }
        }
        visual?.Complete(result.Success, result.ExitCode, result.DurationSeconds, result.Errors);
        visual?.Dispose();
        return result.ExitCode;
    }

    private static void StartDetachedCleanupWorker()
    {
        var exe = Environment.ProcessPath ?? throw new IOException("Current CLI executable path unavailable.");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(CliApplication).Assembly.Location);
        start.ArgumentList.Add("cleanup-worker");
        using var child = Process.Start(start) ?? throw new IOException("Cleanup worker did not start.");
        // The worker writes to its own file, not to the result pipe.
    }

    private static async Task<CliResult> ExecuteAsync(Arguments args)
    {
        // Reject malformed operator intent before loading profiles or acquiring a mutation lease.
        var backupRestore = args.Command == "backups" && args.Subcommand == "restore";
        if (args.Has("reuse-hosted-sql") && (args.Command != "deploy" ||
            !string.Equals(args.Get("mode") ?? "full", "full", StringComparison.OrdinalIgnoreCase) ||
            args.Get("reuse-hosted-sql") is not null))
            throw new CliFailure(2, "--reuse-hosted-sql is a switch for local Full Deploy only.");
        if (args.Has("dry-run") &&
            (args.Command == "rollback" ||
             (args.Command == "backups" && (args.Subcommand is "create" or "restore")) ||
             (args.Command == "project" && args.Subcommand == "import-source")))
            throw new CliFailure(2, "--dry-run is not supported for this operation. No operation was started.");
        if (args.Command is "deploy" or "rollback" or "direct-publish" or "prepared-copy" ||
            (args.Command == "backups" && (args.Subcommand is "create" or "restore")))
            RequireNonInteractive(args);
        if (args.Command == "deploy" && args.Has("no-auto-rollback") && args.Get("no-auto-rollback") is not null)
            throw new CliFailure(2, "--no-auto-rollback is a switch and must not have a value.");
        if ((args.Command == "rollback" || backupRestore) && args.Has("to") && string.IsNullOrWhiteSpace(args.Get("to")))
            throw new CliFailure(2, "--to requires a named backup or latest.");

        // An omitted mode keeps the legacy default; an explicit mode without a value must not deploy.
        if (args.Command == "deploy" && args.Has("mode") && string.IsNullOrWhiteSpace(args.Get("mode")))
            throw new CliFailure(2, "--mode requires a value: full, direct, fast, or prepared.");

        if (args.Command == "backups" && args.Subcommand == "plan")
        {
            var root = args.Get("root");
            if (string.IsNullOrWhiteSpace(root)) throw new CliFailure(2, "Read-only capacity planning requires --root with an absolute artifact container; no profile is loaded or saved.");
            var keep = 5;
            var days = 30;
            if (args.Has("keep") && (!int.TryParse(args.Get("keep"), out keep) || keep < 1)) throw new CliFailure(2, "--keep must be a positive integer.");
            if (args.Has("min-age-days") && (!int.TryParse(args.Get("min-age-days"), out days) || days < 1)) throw new CliFailure(2, "--min-age-days must be a positive integer.");
            return CliResult.Ok("backups plan", null, new() { ["plan"] = RetentionPlanner.Inspect(new[] { root }, keep, days) });
        }
        var appData = new AppDataService();
        if (args.Command == "projects" && args.Subcommand == "list")
        {
            var projects = appData.ListManagedProjectProfiles().Select(x =>
            {
                var item=PublicProfile(x.Profile);item["profileName"]=x.ProfileName;return item;
            }).ToList();
            // No synthetic legacy row: a deleted profile must not reappear.
            return CliResult.Ok("projects list", null, new() { ["projects"] = projects });
        }

        if (args.Command is "compile" or "publish-only" or "publish-folder" or "publish")
            return await RunStandardArtifactCommandAsync(appData, args);
        if (args.Command is "direct-publish" or "prepared-copy")
            return await RunStandardCopyCommandAsync(appData, args);
        if (args.Command == "deploy" && args.Get("mode")?.ToLowerInvariant() is ("direct" or "prepared" or "fast"))
            return await RunStandardCopyCommandAsync(appData, args);

        var projectName = RequireProject(args);
        if (args.Command == "project" && args.Subcommand == "import-source")
        {
            if (args.Get("zip") is not { Length: > 0 } zip || args.Get("destination") is not { Length: > 0 } destination)
                throw new CliFailure(2, "Supply --zip and --destination (a new source directory).");
            var imported = appData.ImportProjectSource(projectName, Path.GetFullPath(zip), Path.GetFullPath(destination));
            return CliResult.Ok("project import-source", projectName, new() { ["sourcePath"] = imported });
        }
        var profile = ResolveProject(appData, projectName);
        if ((args.Command is "status" or "health-check" or "validate") &&
            IsExplicitRemoteProfile(profile))
            throw new CliFailure(2, "This CLI check only observes local IIS; the remote target was not checked.");
        if (args.Command == "project" && args.Subcommand == "show") return CliResult.Ok("project show", projectName, PublicProfile(profile));
        if (args.Command == "backups" && args.Subcommand == "list") return ListBackups(profile);
        if (args.Command == "rollback" || args.Command == "backups" && args.Subcommand is ("create" or "restore"))
            RejectExplicitRemoteProfile(profile, "This CLI command only supports local IIS; no remote recovery operation was started.");
        if (args.Command == "backups" && args.Subcommand is "create" or "restore")
        {
            RequireNonInteractive(args);
            EnsureAdministrator();
            using var operation = await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(appData.Root, CancellationToken.None);
            if (args.Subcommand == "restore") return await RollbackAsync(profile, args);
            using var project = AcquireProjectLock(profile.ApplicationName);
            var (runner, deployment, _) = CreateEngine();
            runner.Output += line => Console.Error.WriteLine(Redact(line));
            var folder = await deployment.CreateApplicationBackupNowAsync(profile);
            var result = CliResult.Ok("backups create", profile.ApplicationName, new() { ["backupPath"] = folder });
            result.StartCleanup = profile.BackgroundCleanupAfterSuccess;
            return result;
        }
        if (args.Command == "status") return await StatusAsync(profile);
        if (args.Command == "health-check") return await HealthAsync(profile);
        if (args.Command == "validate") return await ValidateResultAsync(profile, requireAdministrator: true, requireIisSite: true, "validate");
        if (args.Command is "deploy" or "rollback")
        {
            if (args.Command == "deploy" && args.Has("dry-run")) return await DeployAsync(profile, args);
            using var cleanupLease = await PostSuccessArtifactCleanup.AcquireOperationLeaseAsync(appData.Root, CancellationToken.None);
            if (args.Command == "deploy") return await DeployAsync(profile, args);
            return await RollbackAsync(profile, args);
        }
        throw new CliFailure(2, "Unknown command. Use --help for supported commands.");
    }

    // The explicit standard commands bypass deployment validation, the
    // cleanup-operation lease, IIS/SQL placement and the legacy publish route.
    private static async Task<CliResult> RunStandardArtifactCommandAsync(AppDataService appData, Arguments args)
    {
        if (args.Has("dry-run")) throw new CliFailure(2, "Standard artifact commands do not support --dry-run.");
        args.RequireOnlyOptions("project", "source", "startup-project", "dependency-mode", "configuration",
            "framework", "runtime", "self-contained", "output", "result-file", "performance-baseline", "artifact-only", "destination", "platform", "timeout-minutes");
        if (args.Has("artifact-only") && args.Command != "publish")
            throw new CliFailure(2, "--artifact-only is an alias option for publish only.");
        if (!appData.GetSettings().IsReadableForOperations)
            throw new CliFailure(2, "Protection settings are unreadable.");
        var publishOnly = args.Command == "publish-only";
        bool explicitSource = args.Has("source") || args.Has("startup-project");
        if (publishOnly && !explicitSource)
            throw new CliFailure(2, "Publish Only requires explicit --source and --startup-project paths.");
        DeploymentProfile profile;
        if (explicitSource)
        {
            if (args.Has("project") || string.IsNullOrWhiteSpace(args.Get("source")) ||
                ((args.Command != "compile" || args.Has("startup-project")) && string.IsNullOrWhiteSpace(args.Get("startup-project"))))
                throw new CliFailure(2, "Supply both --source and --startup-project as absolute paths, without --project.");
            profile = new DeploymentProfile
            {
                SourceFolder = args.Get("source")!,
                ApiProjectPath = args.Get("startup-project") ?? "",
                ApplicationName = Path.GetFileNameWithoutExtension(args.Get("startup-project")!) ?? "Selected project"
            };
        }
        else
        {
            var name = RequireProject(args);
            profile = appData.LoadProjectProfile(name) ?? throw new CliFailure(9, "Managed project was not found: " + name);
        }
        string? Value(string option)
        {
            if (!args.Has(option)) return null;
            return !string.IsNullOrWhiteSpace(args.Get(option)) ? args.Get(option) :
                throw new CliFailure(2, "--" + option + " requires a value.");
        }
        bool? selfContained = null;
        if (Value("self-contained") is { } value)
        {
            if (!bool.TryParse(value, out var parsed)) throw new CliFailure(2, "--self-contained must be true or false.");
            selfContained = parsed;
        }
        if (args.Command != "compile" && args.Has("platform")) throw new CliFailure(2, "--platform is available only for Compile Only.");
        int? timeout = null;
        if (Value("timeout-minutes") is { } timeoutText)
        {
            if (args.Command != "compile" || !int.TryParse(timeoutText, out var minutes) || minutes is < 1 or > 180)
                throw new CliFailure(2, "Compile Only --timeout-minutes requires 1–180.");
            timeout = minutes;
        }
        var options = new StandardDotNetOptions(Value("dependency-mode") ?? "Neutral", Value("configuration"),
            Value("framework"), Value("runtime"), selfContained, Value("platform"), timeout);
        var (runner, deployment, _) = CreateEngine();
        runner.Output += line => Console.Error.WriteLine(Redact(line));
        OperationPerformanceBaseline.Current?.MarkPhase("Standard artifact production");
        var publish = args.Command != "compile";
        if (publishOnly && args.Has("result-file"))
            throw new CliFailure(2, "Publish Only writes its result to stdout; --result-file is not allowed.");
        var destination = Value("destination");
        if (publish && destination is null) throw new CliFailure(2, "Publish Folder requires --destination NEW_ABSOLUTE_FOLDER.");
        if (!publish && destination is not null) throw new CliFailure(2, "Compile Only does not accept a publish destination.");
        using var request = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; request.Cancel(); };
        CliResult ArtifactFailure(string status, string error, int exitCode, int? observedCompilerExit = null)
        {
            var failed = CliResult.Fail(args.Command, profile.ApplicationName, error, exitCode);
            failed.Data["artifactStatus"] = status;
            failed.Data["compilerExitCode"] = observedCompilerExit;
            failed.Data["deploymentPerformed"] = false;
            failed.Data["publishPerformance"] = publishOnly ? PublishPerformance(deployment.LastPerformanceSnapshot) : null;
            failed.Data["compilePerformance"] = !publish ? PublishPerformance(deployment.LastPerformanceSnapshot) : null;
            return failed;
        }

        if (publishOnly || !publish) Console.CancelKeyPress += cancel;
        try
        {
            var result = publishOnly
                ? await deployment.PublishOnlyAsync(profile, destination!, options, request.Token)
                : publish ? await deployment.PublishStandardDotNetAsync(profile, destination!, options)
                : await deployment.CompileOnlyAsync(profile, options, request.Token);
            return CliResult.Ok(args.Command, profile.ApplicationName, new()
            {
                ["configuration"] = result.Configuration, ["dependencyMode"] = result.DependencyMode,
                ["sourcePath"] = result.SourceRoot, ["projectPath"] = result.ProjectPath,
                ["publishPath"] = result.PublishPath, ["compilerExitCode"] = result.ValidationOnly ? (int?)null : result.ExitCode,
                ["operation"] = result.ValidationOnly ? "VALIDATION_ONLY" : args.Command,
                ["artifactStatus"] = result.ValidationOnly ? "VALIDATION_ONLY" : "SUCCESS",
                ["requestedFramework"] = result.RequestedFramework, ["requestedRuntime"] = result.RequestedRuntime,
                ["requestedSelfContained"] = result.RequestedSelfContained,
                ["deploymentPerformed"] = false,
                ["publishPerformance"] = publishOnly ? PublishPerformance(deployment.LastPerformanceSnapshot) : null,
                ["compilePerformance"] = !publish ? PublishPerformance(deployment.LastPerformanceSnapshot) : null
            });
        }
        catch (StandardDotNetCommandException ex)
        {
            // Preserve the actual compiler exit code; no hidden retry or Full promotion.
            return ArtifactFailure("FAILED", Redact(ex.Message), ex.ExitCode, ex.ExitCode);
        }
        catch (PublishRecoveryRequiredException ex) when (publish)
        {
            return ArtifactFailure("RECOVERY_REQUIRED", Redact(ex.Message), 3);
        }
        catch (CompileRecoveryRequiredException ex) when (!publish)
        {
            return ArtifactFailure("RECOVERY_REQUIRED", "RECOVERY_REQUIRED: " + Redact(ex.Message), 3);
        }
        catch (OperationCanceledException) when ((publishOnly || !publish) && request.IsCancellationRequested)
        {
            return ArtifactFailure("CANCELLED", "CANCELLED", 130);
        }
        catch (Exception ex) when ((publishOnly || !publish) &&
            (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException))
        {
            Console.Error.WriteLine(Redact(ex.ToString()));
            return ArtifactFailure("FAILED", Redact(ex.Message), 1);
        }
        finally
        {
            if (publishOnly || !publish) Console.CancelKeyPress -= cancel;
        }
    }

    private static object? PublishPerformance(BuildPerformanceTrace? trace) => trace is null ? null : new
    {
        totalWallMilliseconds = trace.TotalElapsed.TotalMilliseconds,
        stages = trace.Stages,
        directInvocations = trace.Commands,
        childAndTargetEvidence = trace.MsBuildTimingSummaries,
        unobservedChildTiming = "NOT_OBSERVED unless independently reported by the project",
        overlappingChildTimesAreNotAdded = true
    };

    private static async Task<CliResult> RunStandardCopyCommandAsync(AppDataService appData, Arguments args)
    {
        args.RequireOnlyOptions("project", "confirm-target", "non-interactive", "output", "result-file", "performance-baseline", "prepared-folder", "dependency-mode", "mode", "dry-run");
        RequireNonInteractive(args);
        var profile = appData.LoadProjectProfile(RequireProject(args)) ?? throw new CliFailure(9, "Managed project was not found.");
        RejectExplicitRemoteProfile(profile, "This CLI command only supports local IIS; no remote operation was started.");
        var confirmation = args.Get("confirm-target");
        if (string.IsNullOrWhiteSpace(confirmation) || !Path.IsPathFullyQualified(confirmation) ||
            !string.Equals(DeploymentPathSafety.Normalize(confirmation), DeploymentPathSafety.Normalize(profile.HostingRoot), StringComparison.OrdinalIgnoreCase))
            throw new CliFailure(2, "--confirm-target must be the exact saved local IIS hosting folder.");
        var prepared = args.Command == "prepared-copy" || args.Command == "deploy" &&
            string.Equals(args.Get("mode"), "prepared", StringComparison.OrdinalIgnoreCase);
        var fast = args.Command == "deploy" && string.Equals(args.Get("mode"), "fast", StringComparison.OrdinalIgnoreCase);
        if (!prepared && args.Has("prepared-folder")) throw new CliFailure(2, "--prepared-folder is only for prepared-copy.");
        if (prepared && args.Has("dependency-mode")) throw new CliFailure(2, "Prepared copy does not use a dependency policy.");
        if (args.Has("dependency-mode") && string.IsNullOrWhiteSpace(args.Get("dependency-mode")))
            throw new CliFailure(2, "--dependency-mode requires a value.");
        if (args.Has("prepared-folder") && string.IsNullOrWhiteSpace(args.Get("prepared-folder")))
            throw new CliFailure(2, "--prepared-folder requires an absolute folder.");
        if (args.Command != "deploy" && args.Has("mode")) throw new CliFailure(2, "--mode is only for deploy.");
        var folder = args.Get("prepared-folder") ?? profile.ReadyPublishFolder;
        if (args.Has("dry-run"))
            return CliResult.Ok(args.Command, profile.ApplicationName, new()
            {
                ["mode"] = prepared ? "prepared" : fast ? "fast" : "direct", ["dryRun"] = true,
                ["readyForActualDeploy"] = false, ["validation"] = "PLAN_ONLY",
                ["targetPath"] = profile.HostingRoot, ["plannedActions"] = prepared ? new[] { "copy only" } :
                    fast ? new[] { "verify saved target and current evidence at execution",
                        "conditionally choose NO_OP / ISOLATED_HOST_NO_OP / STATIC_ONLY / FRONTEND_ONLY / BACKEND_INCREMENTAL / CLEAN_NATIVE_PUBLISH / STANDARD_PUBLISH",
                        "copy changed bytes and retire only verified obsolete frontend files if required",
                        "discard operation-owned temporary output if created" } :
                    new[] { "standard publish", "copy", "discard temporary output" }
            });
        var (runner, deployment, _) = CreateEngine();
        runner.Output += line => Console.Error.WriteLine(Redact(line));
        try
        {
            var transfer = prepared ? await deployment.PreparedIisCopyAsync(profile, folder)
                : await deployment.DirectIisPublishAsync(profile,
                    args.Get("dependency-mode") is { } explicitMode ? new StandardDotNetOptions(explicitMode) : null,
                    changedOnly: fast);
            var result = transfer.Success ? CliResult.Ok(args.Command, profile.ApplicationName)
                : CliResult.Fail(args.Command, profile.ApplicationName, Redact(transfer.Error ?? transfer.TransferStatus), 5);
            result.Data["mode"] = prepared ? "prepared" : fast ? "fast" : "direct";
            result.Data["transfer"] = transfer;
            result.Data["runtimeVerification"] = "NOT_VERIFIED";
            return result;
        }
        catch (StandardDotNetCommandException ex)
        {
            var failed = CliResult.Fail(args.Command, profile.ApplicationName, Redact(ex.Message), ex.ExitCode);
            failed.Data["publishStatus"] = "FAILED";
            failed.Data["transferStatus"] = "NOT_RUN";
            return failed;
        }
    }

    private static async Task<CliResult> ValidateResultAsync(DeploymentProfile profile, bool requireAdministrator, bool requireIisSite, string operation)
    {
        var validation = await ValidateAsync(profile, requireAdministrator, requireIisSite);
        if (!validation.Success) throw new CliFailure(validation.ExitCode, string.Join("; ", validation.Errors));
        return CliResult.Ok(operation, profile.ApplicationName, validation.Data);
    }

    // Standalone publish now routes through the explicit destination standard engine.
    private static async Task<string> PublishWithQualityAsync(CommandRunner runner, DeploymentService deployment, DeploymentProfile profile)
    {
        var quality = new CodeQualitySession();
        try
        {
            var appData = new AppDataService();
            await Task.Run(() => quality.Start(appData, profile, new DeploymentHistoryService().GetProjectId(profile), Guid.NewGuid().ToString("N")));
            runner.CodeQuality = quality;
        }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "CLI Code Quality start (non-blocking)"); }
        var result = "Failed";
        try
        {
            var publish = await deployment.PublishAsync(profile);
            result = "Successful";
            return publish;
        }
        catch (OperationCanceledException) { result = "Cancelled"; throw; }
        finally { quality.Finish(result); runner.CodeQuality = null; }
    }

    private static bool IsExplicitRemoteProfile(DeploymentProfile profile) =>
        string.Equals(profile.TargetMode, "Remote IIS Server", StringComparison.OrdinalIgnoreCase);

    private static void RejectExplicitRemoteProfile(DeploymentProfile profile, string message)
    {
        if (IsExplicitRemoteProfile(profile)) throw new CliFailure(2, message);
    }

    private static async Task<CliResult> DeployAsync(DeploymentProfile profile, Arguments args)
    {
        RequireNonInteractive(args);
        RejectExplicitRemoteProfile(profile, "This CLI command only supports local IIS; no remote operation was started.");
        using var projectLock = AcquireProjectLock(profile.ApplicationName);
        var mode = (args.Get("mode") ?? "full").ToLowerInvariant();
        if (mode != "full") throw new CliFailure(2, "The controlled deployment route requires --mode full.");
        var dryRun = args.Has("dry-run");
        var overlayTarget = args.Get("confirm-overlay-target");
        if (args.Has("confirm-overlay-target") && (string.IsNullOrWhiteSpace(overlayTarget) ||
            !Path.IsPathFullyQualified(overlayTarget) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(overlayTarget)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(profile.HostingRoot)), StringComparison.OrdinalIgnoreCase)))
            throw new CliFailure(2, "--confirm-overlay-target must identify the exact saved dedicated hosting folder.");
        var overlayTargetConfirmed = args.Has("confirm-overlay-target");
        var requireExistingSql = profile.TargetMode == "Local Server" &&
            profile.DeploymentLayout == "Single Folder" && DatabaseContract.NeedsSql(profile);
        profile.BuildMode = mode == "fast" ? "Fast IIS Update" : "Full IIS Deploy";
        if (args.Has("show-ui")) Console.Error.WriteLine("[CLI STAGE] Validating saved project, source and IIS target.");
        var validation = await ValidateAsync(profile, !dryRun, true);
        if (!validation.Success) throw new CliFailure(validation.ExitCode, string.Join("; ", validation.Errors));
        if (args.Has("show-ui")) Console.Error.WriteLine("[CLI STAGE] Project and target validation passed.");
        var reuseHostedSql = args.Has("reuse-hosted-sql");
        if (reuseHostedSql && (!requireExistingSql || !IsAdministrator() || profile.UseDefaultIisWebsite))
            throw new CliFailure(2, "Hosted SQL reuse requires an Administrator, existing SQL and a dedicated local IIS target.");
        var sqlVerified = false;
        if (requireExistingSql && (!dryRun || IsAdministrator()))
        {
            if (args.Has("show-ui")) Console.Error.WriteLine("[CLI STAGE] Verifying the existing SQL target.");
            var (_, reader, sqlReader) = CreateEngine();
            string? verifiedHostedRoot = null;
            if (reuseHostedSql)
            {
                var physical = await reader.GetSitePhysicalPathAsync(profile);
                if (string.IsNullOrWhiteSpace(physical) || !string.Equals(DeploymentPathSafety.Normalize(physical),
                        DeploymentPathSafety.Normalize(profile.HostingRoot), StringComparison.OrdinalIgnoreCase))
                    throw new CliFailure(2, "Observed IIS site path does not match the saved dedicated hosting target.");
                verifiedHostedRoot = physical;
            }
            try
            {
                await sqlReader.VerifyExistingFullDeploySqlAsync(profile, verifiedHostedRoot);
                sqlVerified = true;
                if (args.Has("show-ui")) Console.Error.WriteLine("[CLI STAGE] Existing SQL target verified.");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
            {
                // No build or IIS mutation has begun. Never echo connection strings.
                throw new CliFailure(2, "Exact existing SQL verification failed; no operation was started. " + Redact(ex.Message));
            }
        }
        var previousVersion = DetectVersion(profile.HostingRoot);
        var settings = new AppDataService().GetSettings();
        if (!settings.IsReadableForOperations) throw new CliFailure(2, "Protection settings are unreadable.");
        var dryRunData = new Dictionary<string, object?>(validation.Data)
        {
            ["mode"] = mode,
            ["dryRun"] = dryRun,
            ["existingOverlayExplicitlyConfirmed"] = overlayTargetConfirmed,
            ["requireExistingSqlDatabase"] = requireExistingSql,
            ["protection"] = new { settings.RemoteVersionCheck, settings.StableWorkspaceSync,
                settings.SourceSnapshot, settings.ExtendedSourceVerification, settings.FullSha256Verification,
                settings.ExtendedReleaseVerification, settings.AdvancedHealthCheck, settings.AutomaticRecoveryBackup,
                keepPreviousDeployment = settings.KeepPreviousDeployment,
                automaticRollback = settings.EffectiveAutomaticRollback && !args.Has("no-auto-rollback") },
            ["administrator"] = IsAdministrator(),
            ["existingSqlVerified"] = requireExistingSql ? sqlVerified : null,
            ["hostedSqlReuseRequested"] = reuseHostedSql,
            ["readyForActualDeploy"] = validation.Success && IsAdministrator() && (!requireExistingSql || sqlVerified),
            ["plannedActions"] = new[] { "validate", "build/publish to staging", "validate artifacts", "stop IIS site and application pool", profile.CreateBackupBeforeDeployment ? "backup" : "no backup (disabled)", "preserve production settings", "activate files", "start IIS", "apply advanced runtime verification policy", "automatic rollback only under selected recovery policy" },
            ["previousVersion"] = previousVersion
        };
        if (dryRun)
        {
            if (args.Has("show-ui")) Console.Error.WriteLine("[CLI STAGE] Dry run finished. No build, IIS or database change was performed.");
            var result = CliResult.Ok("deploy", profile.ApplicationName, dryRunData);
            if (!IsAdministrator()) result.Warnings.Add("Dry run made no changes. Administrator access will be required for an actual deployment.");
            return result;
        }

        if (args.Has("show-ui")) Console.Error.WriteLine("[CLI STAGE] Preflight passed. Starting the deployment engine.");
        var (runner, deployment, sql) = CreateEngine();
        runner.Output += line => Console.Error.WriteLine(Redact(line));
        OperationPerformanceBaseline.Current?.MarkPhase("Database placement");
        try
        {
            if (requireExistingSql) DatabaseContract.RequireSelection(profile);
            else await DatabaseLifecycle.RequirePlacementAsync(profile,sql);
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {throw new CliFailure(2,"Database placement is incomplete: "+Redact(ex.Message));}
        OperationPerformanceBaseline.Current?.MarkPhase("IIS preflight / lease");
        using var iisAttempt = deployment.BeginIisAttempt(profile, allowFullRedeployRecovery: true,
            disableAutomaticRollback: args.Has("no-auto-rollback"));
        using var publishCleanup = deployment.BeginTemporaryPublishCleanup(profile);
        try { await deployment.ValidateIisPreflightAsync(profile, requireExistingTarget: true); }
        catch { deployment.TryFinalizeRejectedIisPreflight(); throw; }
        OperationPerformanceBaseline.Current?.MarkPhase("Build / publish");
        deployment.IisStage("BUILD", "RUNNING");
        string stage;
        try
        {
            stage = await PublishWithQualityAsync(runner, deployment, profile);
        }
        catch (Exception ex)
        {
            deployment.TryFinalizeRejectedIisPreflight();
            throw new CliFailure(3, "Build/publish failed: " + ex.Message);
        }
        try
        {
            runner.Report("[PUBLISH] Output produced successfully. IIS file activation is a separate stage.");
        }
        catch (Exception ex)
        {
            deployment.TryFinalizeRejectedIisPreflight();
            throw new CliFailure(5, "Build/publish succeeded, but CLI output failed before IIS activation; deployment stopped: " + ex.Message);
        }
        deployment.IisStage("BUILD", "PASS");

        string backup = string.Empty;
        string? previousSitePath = null;
        var preparationPhase = "activation validation";
        OperationPerformanceBaseline.Current?.MarkPhase("Activation validation");
        try
        {
            if (requireExistingSql && !(await sql.InspectDatabasePlacementAsync(profile)).Exists)
                throw new IOException("Selected SQL database is missing. Create it explicitly in SQL Database Utility; build output was produced, no hosted files were changed.");
            previousSitePath = await deployment.GetSitePhysicalPathAsync(profile);
            deployment.ValidatePreviousPayloadBackupPolicy(profile, previousSitePath);
            // ActivateStagingAsync owns STOP and the application backup for both
            // GUI and CLI. Never create an additional CLI snapshot here.
            // Recovery uses the shared engine's prevalidated staging and owned,
            // SHA256-verified backup before any STOP or payload replacement.
        }
        catch (Exception ex)
        {
            OperationPerformanceBaseline.Current?.MarkPhase("Activation rejection / recovery");
            if (deployment.TryFinalizeRejectedIisPreflight())
                throw new CliFailure(5, "Activation validation failed before IIS or hosted-file mutation; no rollback required: " + ex.Message);
            // Recover with an uncancelled token if mutation was not conclusively excluded;
            // never leave IIS offline just
            // because backup/copy failed before the hosted files were replaced.
            try { await deployment.CleanupFailedDeploymentAsync(profile, null, previousSitePath, CancellationToken.None); }
            catch (Exception recoveryEx)
            {
                throw new CliFailure(7, "Pre-activation " + preparationPhase + " failed: " + ex.Message
                    + "; original IIS state recovery failed: " + recoveryEx.Message);
            }
            throw new CliFailure(preparationPhase == "backup" ? 4 : 5,
                "Pre-activation " + preparationPhase + " failed: " + ex.Message
                + "; original IIS states restored if mutated (HTTP health not verified).");
        }
        string target = "";
        try
        {
            Func<IReadOnlyList<string>, bool>? overlayApproval = overlayTargetConfirmed ? _ => true : null;
            OperationPerformanceBaseline.Current?.MarkPhase("Activation / transfer");
            target = await deployment.ActivateStagingAsync(profile, stage, CancellationToken.None, approveExistingOverlay: overlayApproval);
            backup = deployment.CurrentVerifiedBackup ?? backup;
            OperationPerformanceBaseline.Current?.MarkPhase("IIS configuration");
            deployment.IisStage("CONFIGURE", "RUNNING");
            await deployment.ConfigureIisAsync(profile, target, approvedPreviousPath: args.Get("confirm-path-from"), approvedNextPath: args.Get("confirm-path-to"));
            deployment.IisStage("CONFIGURE", "PASS");
            OperationPerformanceBaseline.Current?.MarkPhase("Database preparation");
            await deployment.PrepareDatabaseForActivationAsync(profile,target,requireExistingSqlDatabase: requireExistingSql);
            OperationPerformanceBaseline.Current?.MarkPhase("IIS start");
            deployment.IisStage("START", "RUNNING");
            await deployment.RestartAppAsync(profile);
            deployment.IisStage("START", "PASS");
            OperationPerformanceBaseline.Current?.MarkPhase("Runtime verification");
            var verified = await deployment.CompleteDeploymentRuntimeAsync(profile, target);
            var runtimeStatus = verified is null ? "NOT_VERIFIED" : "VERIFIED";
            HealthResult? health = verified is null ? null :
                new(verified.Url ?? "", verified.HttpStatus, verified.Ok, verified.Attempts, null);
            OperationPerformanceBaseline.Current?.MarkPhase("Commit / completion");
            deployment.IisStage("COMMIT", "RUNNING");
            deployment.IisStage("COMMIT", "PASS");
            // Preserve the recovery lease until both completion markers are durable.
            // A failed success-marker write must still be eligible for compensation.
            deployment.MarkDeploymentSuccessful(target);
            deployment.ResolveIisAttempt();
            // Best-effort build-state/retention bookkeeping must not roll back a
            // verified healthy release after its recovery journal is resolved.
            try
            {
                deployment.FinalizeSuccessfulDeployment(profile, target);
                deployment.CleanupCommittedAttempt(profile);
            }
            catch (Exception cleanupEx)
            {
                try { runner.Report("[CLEANUP] Post-success bookkeeping warning: " + cleanupEx.Message); }
                catch (Exception logEx) when (logEx is IOException or ObjectDisposedException)
                {
                    InternalDiagnostics.Record(new AggregateException(cleanupEx, logEx),
                        "CLI post-success bookkeeping warning output");
                }
            }
            var result = CliResult.Ok("deploy", profile.ApplicationName, new()
            {
                ["mode"] = deployment.IsFullRedeployRecovery ? "full" : mode, ["sourcePath"] = profile.SourceFolder, ["publishPath"] = target,
                ["targetPath"] = profile.HostingRoot, ["backupPath"] = backup, ["previousDeploymentPath"] = deployment.RetainedPreviousDeployment,
                ["previousVersion"] = previousVersion, ["deployedVersion"] = DetectVersion(target),
                ["healthCheck"] = health, ["runtimeVerification"] = runtimeStatus, ["rolledBack"] = false
            });
            result.StartCleanup = profile.BackgroundCleanupAfterSuccess;
            return result;
        }
        catch (Exception ex)
        {
            OperationPerformanceBaseline.Current?.MarkPhase("Deployment failure / recovery");
            if (deployment.TryFinalizeRejectedIisPreflight())
                throw new CliFailure(5, "Deploy failed before IIS or hosted-file mutation; no rollback required: " + ex.Message);
            try { await deployment.CollectIisFailureDiagnosticsAsync(profile); }
            catch (Exception diagnosticEx)
            {
                try { runner.Report("[DIAGNOSTICS] Collection failed; primary deployment error preserved: " + diagnosticEx.Message); }
                catch (Exception logEx) when (logEx is IOException or ObjectDisposedException)
                {
                    try { InternalDiagnostics.Record(logEx, "CLI deployment recovery diagnostics output"); } catch { }
                }
            }
            try { await deployment.CleanupFailedDeploymentAsync(profile, target, previousSitePath); }
            catch (Exception recoveryEx) { throw new CliFailure(7, "Deploy failed: " + ex.Message + "; Recovery: " + recoveryEx.Message); }
            throw new CliFailure(5, "Deploy failed: " + ex.Message);
        }
    }

    private static async Task<CliResult> RollbackAsync(DeploymentProfile profile, Arguments args)
    {
        RequireNonInteractive(args);
        EnsureAdministrator();
        using var projectLock = AcquireProjectLock(profile.ApplicationName);
        var backups = GetBackups(profile).ToArray();
        var requested = args.Get("to") ?? "latest";
        var (backup, ambiguous) = BackupSelection.Select(backups, requested);
        if (ambiguous) throw new CliFailure(2, "The backup name matches multiple backup directories; no restore was started. Use backups list to review the paths.");
        if (backup is null) throw new CliFailure(9, "Requested backup was not found.");
        var (runner, deployment, _) = CreateEngine();
        runner.Output += line => Console.Error.WriteLine(Redact(line));
        try
        {
            var restored = await deployment.RestoreApplicationBackupAsync(profile, backup);
            var result = CliResult.Ok(args.Command == "backups" ? "backups restore" : "rollback", profile.ApplicationName,
                new() { ["backupPath"] = backup, ["targetPath"] = restored.Target, ["previousPath"] = restored.PreviousFolder, ["runtime"] = restored.Runtime });
            result.StartCleanup = profile.BackgroundCleanupAfterSuccess;
            return result;
        }
        catch (AggregateException ex) { throw new CliFailure(7, ex.Message); }
        catch (Exception ex) { throw new CliFailure(5, ex.Message); }
    }

    private static async Task<Validation> ValidateAsync(DeploymentProfile profile, bool requireAdministrator, bool requireIisSite)
    {
        var errors = new List<string>();
        var data = new Dictionary<string, object?> { ["sourcePath"] = profile.SourceFolder, ["apiProjectPath"] = profile.ApiProjectPath, ["targetPath"] = profile.HostingRoot, ["siteName"] = profile.SiteName, ["backupRoot"] = ProjectStorage.ApplicationBase(profile) };
        if (requireAdministrator && !IsAdministrator()) return new(false, 8, ["Administrator access is required."], data);
        try { ProjectStorage.Validate(profile); } catch (Exception ex) { errors.Add(ex.Message); }
        if (profile.BuildMode == "Prepared IIS Publish")
        {
            var prepared = DeploymentService.ValidatePreparedPublish(profile.ReadyPublishFolder);
            if (!prepared.Ok) errors.Add(prepared.Detail);
        }
        else if (!Directory.Exists(profile.SourceFolder)) errors.Add("Source folder was not found.");
        else
        {
            var source = GenericSourceDiscovery.Inspect(profile.SourceFolder, profile.ApiProjectPath);
            if (!source.Ready && !DeploymentService.GetTechnologyPackagePlan(source).SupportsStandardWorkflow(profile.BuildMode))
                errors.Add(source.Detail);
        }
        var appcmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        data["iisInstalled"] = File.Exists(appcmd);
        if (requireIisSite)
        {
            if (!File.Exists(appcmd)) errors.Add("IIS appcmd.exe was not found.");
            else
            {
                var runner = new CommandRunner();
                var site = await runner.RunAsync(appcmd, $"list site /name:\"{profile.SiteName}\" /text:state");
                if (!requireAdministrator && site.ExitCode == 5)
                {
                    data["iisSiteFound"] = null;
                    data["iisSiteCheck"] = "Not readable without Administrator access; actual deploy will revalidate.";
                }
                else
                {
                    data["iisSiteFound"] = IisSafety.ParseState(site) is "Started" or "Stopped";
                    if (!(bool)data["iisSiteFound"]!) errors.Add("IIS site state invalid/unknown: " + profile.SiteName);
                    var pool = await runner.RunAsync(appcmd, $"list apppool /name:\"{profile.AppPoolName}\" /text:state");
                    if (IisSafety.ParseState(pool) is not ("Started" or "Stopped")) errors.Add("IIS app pool state invalid/unknown: " + profile.AppPoolName);
                }
            }
        }
        data["sourceFreeBytes"] = FreeBytes(profile.SourceFolder);
        var targetFreeBytes = FreeBytes(profile.HostingRoot);
        data["targetFreeBytes"] = targetFreeBytes;
        var requiresBackupSpace = requireIisSite && profile.CreateBackupBeforeDeployment;
        long? backupFreeBytes = requiresBackupSpace ? FreeBytes(ProjectStorage.ApplicationBase(profile)) : null;
        data["backupFreeBytes"] = backupFreeBytes;
        if (requireIisSite)
        {
            if (targetFreeBytes is null) errors.Add("Free space on the target drive could not be determined.");
            else if (targetFreeBytes is < 1_073_741_824L) errors.Add("Less than 1 GB is free on the target drive.");
        }
        if (requiresBackupSpace)
        {
            if (backupFreeBytes is null) errors.Add("Free space on the backup drive could not be determined.");
            else if (backupFreeBytes is < 1_073_741_824L) errors.Add("Less than 1 GB is free on the backup drive.");
        }
        if (errors.Count == 0) return new(true, 0, errors, data);
        var notFound = errors.Any(x => x.Contains("not found", StringComparison.OrdinalIgnoreCase));
        return new(false, notFound ? 9 : 2, errors, data);
    }

    private static async Task<CliResult> StatusAsync(DeploymentProfile profile)
    {
        var appcmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        if (!File.Exists(appcmd))
        {
            var unavailable = CliResult.Fail("status", profile.ApplicationName,
                "IIS appcmd.exe was not found; site status was not observed.", 2);
            unavailable.Data["site"] = "IIS unavailable";
            unavailable.Data["targetPath"] = profile.HostingRoot;
            // Keep the on-disk version hint separate from IIS/HTTP evidence.
            unavailable.Data["deployedVersion"] = DetectVersion(profile.HostingRoot);
            return unavailable;
        }

        var r = await new CommandRunner().RunAsync(appcmd, $"list site /name:\"{profile.SiteName}\"");
        if (r.ExitCode == 5) throw new CliFailure(8, "Administrator access is required to read IIS status.");
        if (r.ExitCode != 0 || string.IsNullOrWhiteSpace(r.Output)) throw new CliFailure(9, "IIS site was not found: " + profile.SiteName);
        return CliResult.Ok("status", profile.ApplicationName, new() { ["site"] = r.Output.Trim(), ["targetPath"] = profile.HostingRoot, ["deployedVersion"] = DetectVersion(profile.HostingRoot) });
    }

    private static async Task<CliResult> HealthAsync(DeploymentProfile profile)
    {
        var health = await HealthWithRetryAsync(profile, 3, TimeSpan.FromSeconds(2));
        if (!health.Passed)
        {
            var failed = CliResult.Fail("health-check", profile.ApplicationName, health.Error ?? "Health check failed.", 5);
            failed.Data["healthCheck"] = health;
            return failed;
        }
        return CliResult.Ok("health-check", profile.ApplicationName, new() { ["healthCheck"] = health });
    }

    private static async Task<HealthResult> HealthWithRetryAsync(DeploymentProfile profile, int attempts, TimeSpan delay)
    {
        var host = IisEndpoint.LocalHost(profile);
        var path = "/" + profile.HealthPath.TrimStart('/');
        var url = profile.HttpPort == 80 ? $"http://{host}{path}" : $"http://{host}:{profile.HttpPort}{path}";
        string? error = null;
        int? lastStatusCode = null;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            lastStatusCode = null;
            try
            {
                using var client = IisEndpoint.LocalClient(profile, TimeSpan.FromSeconds(15));
                using var response = await client.GetAsync(url);
                lastStatusCode = (int)response.StatusCode;
                if (response.IsSuccessStatusCode) return new(url, lastStatusCode, true, attempt, null);
                error = $"HTTP {lastStatusCode}";
            }
            catch (Exception ex) { lastStatusCode = null; error = ex.Message; }
            if (attempt < attempts) await Task.Delay(delay);
        }
        return new(url, lastStatusCode, false, attempts, error);
    }

    private static CliResult ListBackups(DeploymentProfile profile) => CliResult.Ok("backups list", profile.ApplicationName, new() { ["backups"] = GetBackups(profile).Select(x => new { path = x, version = DetectVersion(x), createdUtc = Directory.GetCreationTimeUtc(x) }).ToArray() });
    private static IEnumerable<string> GetBackups(DeploymentProfile profile)
    {
        // Include valid historical CLI backups alongside shared-engine backups.
        // Neither recovery points nor database backups are application releases.
        var root = string.IsNullOrWhiteSpace(profile.BackupRoot) ? string.Empty : ProjectBackupRoot(profile);
        var previousEngineRoot = Path.Combine(profile.DeploymentRoot, "Backups", SafeName(profile.ApplicationName));
        return new[] { root, DeploymentService.GetApplicationBackupRoot(profile), previousEngineRoot }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(Directory.Exists).SelectMany(path => Directory.EnumerateDirectories(path))
            .Where(path => !Path.GetFileName(path).StartsWith(".incomplete-", StringComparison.OrdinalIgnoreCase)
                && File.Exists(path + ".complete.json") && !BackupIntegrity.IsRetiring(path))
            .OrderByDescending(Directory.GetCreationTimeUtc);
    }
    private static string ProjectBackupRoot(DeploymentProfile p)
    {
        var name = SafeName(p.ApplicationName);
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..") throw new IOException("Invalid backup project folder name.");
        var root = DeploymentPathSafety.Normalize(p.BackupRoot);
        var project = DeploymentPathSafety.RequireApplicationDirectory(Path.Combine(root, name));
        if (!DeploymentPathSafety.Contains(root, project) || root.Equals(project, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Backup project folder escapes its root.");
        return project;
    }

    private static (CommandRunner Runner, DeploymentService Deployment, SqlServerService Sql) CreateEngine()
    {
        var appData = new AppDataService();
        var runner = new CommandRunner();
        var prereq = new PrerequisiteService(runner);
        var sql = new SqlServerService(runner, prereq);
        return (runner, new DeploymentService(runner, sql, appData), sql);
    }

    private static DeploymentProfile ResolveProject(AppDataService appData, string name)
    {
        var stored = appData.LoadProjectProfile(name);
        if (stored is not null)
        {
            appData.GetSettings().ApplyOperationPolicy(stored);
            return stored;
        }
        throw new CliFailure(9, "Managed project was not found: " + name + ". Save or import its profile explicitly in GWD.");
    }

    private static IDisposable AcquireProjectLock(string project)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(project.ToUpperInvariant())))[..24];
        var mutex = new Mutex(false, @"Global\NSP.DeploymentManager." + key);
        try { if (!mutex.WaitOne(0)) { mutex.Dispose(); throw new CliFailure(10, "Another operation is already running for this project."); } }
        catch (AbandonedMutexException) { }
        return new MutexLease(mutex);
    }

    private static void RequireNonInteractive(Arguments args)
    {
        if (!args.Has("non-interactive")) throw new CliFailure(2, "Mutating operations require --non-interactive in CLI mode.");
        if (args.Get("non-interactive") is not null)
            throw new CliFailure(2, "--non-interactive is a switch and must not have a value.");
    }
    private static string RequireProject(Arguments args) => string.IsNullOrWhiteSpace(args.Project) ? throw new CliFailure(2, "--project is required.") : args.Project!;
    private static void EnsureAdministrator() { if (!IsAdministrator()) throw new CliFailure(8, "Administrator access is required."); }
    private static bool IsAdministrator() { try { using var id = WindowsIdentity.GetCurrent(); return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator); } catch { return false; } }
    private static long? FreeBytes(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return null; }
    }
    private static string SafeName(string value) { foreach (var c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '-'); return value.Trim(); }
    private static string? DetectVersion(string folder)
    {
        foreach (var name in new[] { "gwd-release-integrity.json", ".smart-deploy-state.json" })
        {
            var path = Path.Combine(folder, name);
            if (!File.Exists(path)) continue;
            try
            {
                using var file = File.OpenRead(DeploymentPathSafety.Normalize(path));
                if (file.Length > 1024 * 1024) return null;
                using var doc = JsonDocument.Parse(file);
                var root = doc.RootElement;
                if ((root.TryGetProperty("sourceVersion", out var value) || root.TryGetProperty("SourceVersion", out value)) &&
                    value.ValueKind == JsonValueKind.String && value.GetString() is { } version &&
                    !string.IsNullOrWhiteSpace(version) && !version.Equals("unknown", StringComparison.OrdinalIgnoreCase))
                    return version;
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
        }
        return null;
    }
    private static string Redact(string text) => SecretRedactor.Redact(text);
    private static Dictionary<string, object?> PublicProfile(DeploymentProfile p) => new() { ["name"] = p.ApplicationName, ["sourcePath"] = p.SourceFolder, ["apiProjectPath"] = p.ApiProjectPath, ["siteName"] = p.SiteName, ["appPoolName"] = p.AppPoolName, ["targetPath"] = p.HostingRoot, ["bindingIp"] = p.IisBindingIp, ["hostHeader"] = p.HostHeader, ["authentication"] = p.IisAuthenticationMode, ["healthUrl"] = $"http://{IisEndpoint.DisplayHost(p)}:{p.HttpPort}/{p.HealthPath.TrimStart('/')}", ["backupRoot"] = ProjectStorage.ApplicationBase(p), ["persistentDataRoot"] = ProjectStorage.Data(p), ["recoveryBackupRoot"] = ProjectStorage.RecoveryBase(p), ["databaseBackupRoot"] = ProjectStorage.DatabaseBase(p), ["dependencyMode"] = p.DependencyResolutionMode, ["workspaceRoot"] = p.WorkspaceRoot, ["preserveProductionFiles"] = p.PreserveProductionFiles };

    private static string HelpText() => """
Deployment Manager CLI V{VERSION}

DeploymentManager.exe projects list --output json
DeploymentManager.exe project import-source --project "My Web App" --zip "D:\Sources\app.zip" --destination "D:\Sources\app" --output json
DeploymentManager.exe project show --project "My Web App" --output json
DeploymentManager.exe validate --project "My Web App" --output json
DeploymentManager.exe publish --project "My Web App" --destination "D:\Output\NewFolder" --output json
DeploymentManager.exe compile --project "My Web App" --output json
DeploymentManager.exe compile --source "C:\Source" --startup-project "C:\Source\App.sln" --timeout-minutes 30 --output json
DeploymentManager.exe publish-only --source "D:\Source" --startup-project "D:\Source\App.csproj" --destination "D:\Output\App" --output json
DeploymentManager.exe publish-folder --project "My Web App" --destination "D:\Output\NewFolder" --output json
DeploymentManager.exe direct-publish --project "My Web App" --confirm-target "C:\inetpub\wwwroot\MyApp" --non-interactive --output json
DeploymentManager.exe prepared-copy --project "My Web App" --prepared-folder "D:\Output\Prepared" --confirm-target "C:\inetpub\wwwroot\MyApp" --non-interactive --output json
  Compile: use --project or --source ABS_ROOT [--startup-project ABS_ENTRY]. Publish Folder requires a web startup project.
  Options: --dependency-mode Neutral|Hybrid|Online|"Offline Only" (default Neutral),
  --configuration Debug|Release, --framework TFM, --runtime RID, --self-contained true|false.
  publish-folder requires a new explicit destination; no GWD output archive or generation receipt.
  direct-publish defaults to Native SDK (optional --dependency-mode), copies files, and discards temporary output even on failure.
  prepared-copy only copies the selected input; no build and no input deletion.
  publish and publish-folder are the same explicit-destination operation.
DeploymentManager.exe deploy --project "My Web App" --mode full --non-interactive [--dry-run] [--reuse-hosted-sql] [--no-auto-rollback] [--confirm-path-from OLD --confirm-path-to NEW] [--confirm-overlay-target EXACT_HOSTING_FOLDER] --output json
  The overlay option explicitly allows replacement of conflicting publish paths in the matching dedicated application; protected and unmatched files remain untouched.
  --non-interactive and --no-auto-rollback are no-value switches. If --to is supplied, use latest or an unambiguous exact backup name.
  For rollback and backups restore, specify --project and --to at most once each.
DeploymentManager.exe deploy --project "My Web App" --mode direct|fast|prepared --confirm-target "C:\inetpub\wwwroot\MyApp" --non-interactive [--dry-run] --output json
  Modern .NET standard copy modes; fast reports its actual FastPlan. Verified unchanged native or isolated hosted success can return NO_CHANGES; proven independent static/frontend changes can transfer with publish NOT_RUN. Supported backend changes use one incremental MSBuild Publish with affected-project cache repair and frontend reuse; unsupported/invalid proof uses conservative Publish. Transfer copies only new or changed bytes and retires only verified obsolete frontend files. Without an explicit dependency override, fast uses the saved Fast profile policy or the configured Fast mode default. Other technologies use --mode full.
DeploymentManager.exe status --project "My Web App" --output json
DeploymentManager.exe health-check --project "My Web App" --output json
DeploymentManager.exe rollback --project "My Web App" --to latest --non-interactive --output json
DeploymentManager.exe backups create --project "My Web App" --non-interactive --output json
DeploymentManager.exe backups restore --project "My Web App" --to BACKUP_NAME --non-interactive --output json
DeploymentManager.exe backups list --project "My Web App" --output json
DeploymentManager.exe backups plan --root "C:\Deploy" [--keep 5] [--min-age-days 30] --output json
  Read-only stdout report; --result-file is ignored for backups plan.
  --dry-run is supported for deploy only, not rollback, backups create/restore, or project import-source.

Optional: --result-file "C:\Temp\deploy-result.json"
For Full Deploy (including dry-run), add --show-ui to open a read-only live CLI log window.
For compile, publish-folder, direct-publish, prepared-copy, publish or deploy (not dry-run), add --performance-baseline --output json
to include observed operation phases, runner invocations and IIS journal timings. No extra process is launched.
""".Replace("{VERSION}", Version.Split('.')[0]);
}

internal sealed class Arguments
{
    private readonly Dictionary<string, string?> _options = new(StringComparer.OrdinalIgnoreCase);
    public string Command { get; private init; } = "";
    public string? Subcommand { get; private set; }
    public string? Project => Get("project");
    public string? Get(string name) => _options.TryGetValue(name, out var value) ? value : null;
    public bool Has(string name) => _options.ContainsKey(name);
    public void RequireOnlyOptions(params string[] allowed)
    {
        foreach (var name in _options.Keys)
            if (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw new CliFailure(2, "Unsupported option for standard artifact production: --" + name);
    }
    public static Arguments Parse(string[] args)
    {
        var result = new Arguments { Command = args.FirstOrDefault()?.ToLowerInvariant() ?? "" };
        var singleArtifactSelection = result.Command is "compile" or "publish-only" or "publish-folder" or "publish";
        var index = 1;
        if (result.Command is "projects" or "project" or "backups") { result.Subcommand = index < args.Length && !args[index].StartsWith("--") ? args[index++].ToLowerInvariant() : null; }
        var singleRecoverySelection = result.Command == "rollback" ||
            (result.Command == "backups" && result.Subcommand == "restore");
        while (index < args.Length)
        {
            var token = args[index++];
            if (!token.StartsWith("--")) throw new CliFailure(2, "Unexpected argument: " + token);
            var name = token[2..];
            if (result.Has(name) && (name.Equals("reuse-hosted-sql", StringComparison.OrdinalIgnoreCase) || name.Equals("show-ui", StringComparison.OrdinalIgnoreCase)))
                throw new CliFailure(2, "Supply --" + name + " only once.");
            if (singleRecoverySelection && result.Has(name) &&
                (name.Equals("project", StringComparison.OrdinalIgnoreCase) || name.Equals("to", StringComparison.OrdinalIgnoreCase)))
                throw new CliFailure(2, "Supply --" + name + " only once per restore operation.");
            if (singleArtifactSelection && result.Has(name) &&
                (name.Equals("project", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("source", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("startup-project", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("destination", StringComparison.OrdinalIgnoreCase)))
                throw new CliFailure(2, "Supply --" + name + " only once for standard artifact production.");
            string? value = null;
            if (index < args.Length && !args[index].StartsWith("--")) value = args[index++];
            result._options[name] = value;
        }
        return result;
    }
}

internal sealed class CliResult
{
    public bool Success { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool StartCleanup { get; set; }
    public string Operation { get; set; } = "";
    public string? Project { get; set; }
    public int ExitCode { get; set; }
    public double DurationSeconds { get; set; }
    public List<string> Warnings { get; set; } = [];
    public List<string> Errors { get; set; } = [];
    public Dictionary<string, object?> Data { get; set; } = new();
    public static CliResult Ok(string operation, string? project, Dictionary<string, object?>? data = null) => new() { Success = true, Operation = operation, Project = project, Data = data ?? new() };
    public static CliResult Fail(string operation, string? project, string error, int code) => new() { Success = false, Operation = operation, Project = project, ExitCode = code, Errors = [error] };
}

internal sealed record Validation(bool Success, int ExitCode, List<string> Errors, Dictionary<string, object?> Data);
internal sealed record HealthResult(string Url, int? StatusCode, bool Passed, int? Attempts, string? Error);
internal sealed class CliFailure(int exitCode, string message) : Exception(message) { public int ExitCode { get; } = exitCode; }
internal sealed class MutexLease(Mutex mutex) : IDisposable { public void Dispose() { try { mutex.ReleaseMutex(); } catch { } mutex.Dispose(); } }

