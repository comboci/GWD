using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Requested SDK parameters only; MSBuild's evaluated properties can differ.
// Native/Neutral leaves NuGet and frontend target ownership with the project.
public sealed record StandardDotNetOptions(string DependencyMode = "Neutral", string? Configuration = null,
    string? TargetFramework = null, string? RuntimeIdentifier = null, bool? SelfContained = null, string? Platform = null, int? TimeoutMinutes = null);

public sealed record StandardDotNetResult(string Configuration, string DependencyMode, string SourceRoot,
    string ProjectPath, string? PublishPath, int ExitCode, string? RequestedFramework,
    string? RequestedRuntime, bool? RequestedSelfContained, bool ValidationOnly = false);

public sealed class StandardDotNetCommandException(string operation, int exitCode)
    : IOException($"{operation} exited with code {exitCode}. See the build log.")
{
    public int ExitCode { get; } = exitCode;
}

public sealed partial class DeploymentService
{
    public Task<StandardDotNetResult> CompileStandardDotNetAsync(DeploymentProfile selected,
        StandardDotNetOptions? options = null, CancellationToken ct = default)
        => CompileOnlyAsync(selected, options, ct);

    public Task<StandardDotNetResult> PublishOnlyAsync(DeploymentProfile selected, string destination,
        StandardDotNetOptions? options = null, CancellationToken ct = default)
    {
        WindowsOperationPrivilege.RequireStandardBuildToken();
        if (!_appData.GetSettings().IsReadableForOperations)
            throw new IOException("Software settings are unreadable; operation was not started.");
        return PublishOwnedFolderAsync(selected, destination, options ?? new(), ct);
    }

    // Folder-only publish is an explicit user destination, never a GWD archive.
    // Require a new directory so a failed operation can discard its own output
    // without deleting a previous or user-managed folder.
    public Task<StandardDotNetResult> PublishStandardDotNetAsync(DeploymentProfile selected,
        string destination, StandardDotNetOptions? options = null, CancellationToken ct = default)
    {
        WindowsOperationPrivilege.RequireStandardBuildToken();
        if (!_appData.GetSettings().IsReadableForOperations)
            throw new IOException("Software settings are unreadable; operation was not started.");
        return PublishStandardFolderCoreAsync(selected, destination, options ?? new(), ct);
    }

    private async Task<StandardDotNetResult> PublishStandardFolderCoreAsync(DeploymentProfile selected,
        string destination, StandardDotNetOptions options, CancellationToken ct)
    {
        var output = DeploymentPathSafety.RequireExclusiveLocalTarget(destination);
        RequireSeparateStandardOutput(selected, output);
        DeploymentPathSafety.RequireSeparate(_appData.Root, output);
        DeploymentPathSafety.RequireSeparateLocalVolumePaths(_appData.Root, output);
        ct.ThrowIfCancellationRequested();
        try { _ = File.GetAttributes(output); throw new IOException("Choose a new Publish Folder that does not already exist."); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        // Coordinate explicit folder publishers; never overwrite another operation.
        var parent = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(parent);
        using var outputLease = new FileStream(DeploymentPathSafety.Normalize(output + ".gwd-publish.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try { _ = File.GetAttributes(output); throw new IOException("Publish Folder already exists."); }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        Directory.CreateDirectory(output);
        try
        {
            return await RunStandardDotNetAsync(selected, output, options, ct, legacyFolderPublish: true);
        }
        catch (PublishRecoveryRequiredException)
        {
            // An uncertain SDK invocation can still own the output.
            throw;
        }
        catch (Exception failure)
        {
            try { DeleteStandardPublishDirectory(output); }
            catch (Exception ex)
            {
                try { _runner.Report("[PUBLISH] OUTPUT_CLEANUP_BLOCKED: " + SecretRedactor.Redact(ex.Message)); }
                catch (Exception logError) { try { InternalDiagnostics.Record(logError, "Report blocked folder publish cleanup"); } catch { } }
            }
            if (failure is CompileRecoveryRequiredException)
                throw new PublishRecoveryRequiredException("RECOVERY_REQUIRED: " + failure.Message, failure);
            throw;
        }
    }

    private static string StandardDependencyMode(string mode)
    {
        if (string.Equals(mode, "Native", StringComparison.OrdinalIgnoreCase)) return "Neutral";
        return BuildDependencyModes.Choices.FirstOrDefault(x => string.Equals(x, mode, StringComparison.OrdinalIgnoreCase))
            ?? throw new IOException("Choose Neutral (Native), Hybrid, Online or Offline Only.");
    }

    private static string StandardSdkIdentifier(string value, string name)
    {
        // Typed arguments only, never arbitrary MSBuild properties or a web
        // deployment profile. The SDK validates the actual framework/RID.
        if (!Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9.-]{0,79}\z", RegexOptions.CultureInvariant))
            throw new IOException("Invalid requested " + name + ".");
        return value;
    }

    private async Task<StandardDotNetResult> RunStandardDotNetAsync(DeploymentProfile selected, string? output,
        StandardDotNetOptions options, CancellationToken ct, bool checkoutLeaseHeld = false,
        string? isolatedNativePath = null, StandardFastInputs? preparedFrontend = null,
        BuildPerformanceTrace? operationTrace = null, bool publishOnly = false, bool compileInputVerified = false, bool compileOnly = false, string? compileRecoveryMarker = null, bool legacyFolderPublish = false)
    {
        var publish = output is not null;
        ct.ThrowIfCancellationRequested();
        if (_iisAttempt is { IsDisposed: false })
            throw new IOException("Standard artifact production cannot run inside a deployment attempt.");
        var profile = selected.SnapshotForHealth();
        var mode = StandardDependencyMode(options.DependencyMode);
        var operation = publish ? "dotnet publish" : "dotnet build";
        var trace = operationTrace ?? new BuildPerformanceTrace(publish ? "Publish Folder" : "Compile Only", mode);
        LastPerformanceSnapshot = trace;
        using var commandTrace = _runner.BeginPerformanceTrace(trace);
        try
        {
            var settings = publishOnly || (!publish && options.Configuration is not null) ? null : _appData.GetSettings();
            if (settings?.IsReadOnlyFallback == true) throw new IOException("Software Settings are unreadable.");
            var configuration = options.Configuration ?? (publish ? "Release" : settings!.BuildCleanup.LocalBuildConfiguration);
            if (configuration is not ("Debug" or "Release"))
                throw new IOException("Choose Debug or Release.");
            var root = DeploymentPathSafety.Normalize(profile.SourceFolder);
            var project = DeploymentPathSafety.Normalize(profile.ApiProjectPath);
            if (!Directory.Exists(root) || !File.Exists(project) ||
                !(compileInputVerified && !publish
                    ? IsCompileProject(project) || IsCompileSolution(project)
                    : project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) ||
                !DeploymentPathSafety.Contains(root, project) ||
                WorkspaceSynchronizer.IsExcluded(Path.GetRelativePath(root, project)))
                throw new IOException("Choose an existing .NET project inside the selected source folder.");
            var framework = options.TargetFramework is { } tfm ? StandardSdkIdentifier(tfm, "target framework") : null;
            var runtime = options.RuntimeIdentifier is { } rid ? StandardSdkIdentifier(rid, "runtime identifier") : null;

            profile.SourceFolder = root;
            profile.ApiProjectPath = project;
            profile.LocalBuildConfiguration = configuration;
            profile.DependencyResolutionMode = mode;
            profile.OfflineBuild = IsOfflineOnly(profile);
            _sourceInventoryPrefetch.Cancel();
            // The same checkout lease as the existing GUI build; no source
            // mirror, complete source fingerprint or environment/installer scan.
            using var lease = checkoutLeaseHeld ? null : AcquireDirectCheckoutLease(profile);
            if ((publish || !compileInputVerified) && !GenericSourceDiscovery.IsExplicitAspNetCoreProject(project))
                throw new IOException("Standard artifact production currently supports literal Microsoft.NET.Sdk.Web C# projects. Use the existing technology-specific workflow for other projects.");
            using var offlineNpm = profile.OfflineBuild
                ? _runner.BeginOfflineNpmEnvironment(GetOfflinePaths(profile).NpmCache) : null;
            var dotnet = compileOnly
                ? FindPackageTool("dotnet.exe", root, root, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"))
                : publishOnly
                    ? EnvironmentService.ResolveProgramFilesExecutable("dotnet.exe", "dotnet")
                    : EnvironmentService.ResolveExecutable("dotnet.exe", @"C:\Program Files\dotnet\dotnet.exe");

            if (output is not null)
            {
                output = DeploymentPathSafety.RequireExclusiveLocalTarget(output);
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(root, output);
                if (!Directory.Exists(output) || Directory.EnumerateFileSystemEntries(output).Any())
                    throw new IOException("Standard Publish requires an empty output folder.");
            }

            // The trust boundary remains the selected source. The SDK muxer's
            // lookup starts where a native CLI user opens the selected entry.
            var sdkWorkingDirectory = publishOnly || compileOnly
                ? DeploymentPathSafety.Normalize(Path.GetDirectoryName(project)!)
                : root;
            if (publishOnly || compileOnly)
                await trace.MeasureAsync("Toolchain preflight", () =>
                    CheckPublishToolchainAsync(dotnet, root, project, sdkWorkingDirectory, ct, compileOnly));

            // Only Fast's already leased, private operation scratch may
            // redirect SDK native artifacts. Publish payload stays in a
            // separate sibling so compiler caches are never copied to IIS.
            if (isolatedNativePath is not null)
            {
                var scratch = DeploymentPathSafety.Normalize(Path.Combine(_appData.Root, "StandardPublishTemp"));
                if (!publish || !checkoutLeaseHeld ||
                    !PathsEqual(isolatedNativePath, Path.Combine(scratch, "native")) ||
                    !PathsEqual(output!, Path.Combine(scratch, "payload")))
                    throw new IOException("Isolated native compilation requires the owned Fast scratch layout.");
                isolatedNativePath = DeploymentPathSafety.RequireExclusiveLocalTarget(isolatedNativePath);
                DeploymentPathSafety.RequireSeparateLocalVolumePaths(root, isolatedNativePath);
                DeploymentPathSafety.RequireSeparate(isolatedNativePath, output!);
                if (!Directory.Exists(isolatedNativePath) || Directory.EnumerateFileSystemEntries(isolatedNativePath).Any())
                    throw new IOException("Isolated native output must start empty.");
            }

            // This is not a generic SkipClientBuild switch. Only the exact
            // two-target product opt-in, rechecked immediately before SDK
            // invocation, can authorize the declared prepared property.
            if (preparedFrontend is not null)
            {
                var scratch = DeploymentPathSafety.Normalize(Path.Combine(_appData.Root, "StandardPublishTemp"));
                if (!publish || !checkoutLeaseHeld || operationTrace is null ||
                    !(PathsEqual(output!, scratch) || PathsEqual(output!, Path.Combine(scratch, "payload"))) ||
                    preparedFrontend.Frontend is not { Ready: true })
                    throw new IOException("Prepared frontend requires the owned Fast operation and a verified output.");
                var verified = TryCaptureStandardFastInputs(profile, options, ct);
                if (verified?.Frontend is not { Ready: true } ||
                    verified.InputsHash != preparedFrontend.InputsHash || verified.Frontend != preparedFrontend.Frontend)
                    throw new IOException("Prepared frontend ownership or input/output bytes changed before SDK invocation.");
            }

            // Standard direct local operations may opt into a project's incremental
            // contract. Unknown projects ignore the property; GWD never skips an
            // arbitrary project target or SDK restore. Fast/IIS and isolated native
            // publish retain their existing separately verified contracts.
            var requestedProjectOptIn = !compileOnly ||
                (IsCompileProject(project) && ReadCompileXml(project).DescendantsAndSelf().Any(element =>
                    element.Name.LocalName == "GwdIncrementalBuild" ||
                    element.Attributes().Any(attribute => attribute.Name.LocalName == "Condition" &&
                        attribute.Value.Contains("$(GwdIncrementalBuild)", StringComparison.OrdinalIgnoreCase))));
            var requestIncremental = !publishOnly && operationTrace is null && isolatedNativePath is null &&
                preparedFrontend is null && requestedProjectOptIn;
            if (publishOnly)
                _runner.Report("[PUBLISH] Native SDK incrementality; project owns any frontend cache verification. No GWD skip decision.");
            var platform = compileOnly ? CompilePlatformProperty(options.Platform) : "";
            var arguments = $"{(publish ? "publish" : "build")} \"{project}\" -c {configuration}" +
                (!publish ? " -p:DeployOnBuild=false" : "") +
                (compileOnly ? " -nr:false" : "") +
                (framework is null ? "" : $" --framework {framework}") +
                (runtime is null ? "" : $" --runtime {runtime}") +
                (options.SelfContained.HasValue ? $" --self-contained {options.SelfContained.Value.ToString().ToLowerInvariant()}" : "") +
                (output is null ? "" : $" -o \"{output}\"") +
                (isolatedNativePath is null ? "" : $" --artifacts-path \"{isolatedNativePath}\"") +
                (preparedFrontend is null ? "" : " -p:GwdFrontendPrepared=true") +
                (requestIncremental ? " -p:GwdIncrementalBuild=true" : "") +
                platform + (compileOnly ? CompileRestoreProperties(profile) : BuildRestoreProperties(profile)) + " --verbosity minimal -clp:PerformanceSummary;DisableConsoleColor";

            _runner.Report("[MSBUILD] Standard console performance summary enabled; project/target/task times may overlap. No additional build.");
            _runner.Report($"[STANDARD] {operation}; dependency policy={mode}. SDK/MSBuild owns required targets and restore.");
            _runner.Report(preparedFrontend is null
                ? "[STANDARD] Frontend remains project-owned; no separate GWD npm."
                : "[STANDARD] Verified explicit frontend preparation contract; only its build target is bypassed. Native publish item registration remains active.");
            if (requestIncremental)
                _runner.Report("[STANDARD] Requested project-owned incremental build; unsupported projects retain native behavior. No automatic --no-build or --no-restore.");
            if (compileOnly)
                _runner.Report("[COMPILE] Native MSBuild graph and caches are authoritative. GWD never asserts NO_CHANGES or forces a rebuild.");
            _runner.Report("[STANDARD] No GWD deployment, IIS/SQL, broad cache cleaning or automatic retry.");
            if (isolatedNativePath is not null)
                _runner.Report("[STANDARD] One native Publish with clean, operation-owned SDK intermediates; ordinary bin/obj preserved.");
            ct.ThrowIfCancellationRequested();
            OperationPerformanceBaseline.Current?.MarkPhase(publish ? "Standard dotnet publish" : "Standard dotnet build");
            // An ambient GWD-owned prepared flag must not skip the
            // product target in an unproved Fast fallback. Only the exact
            // verified explicit command-line property above can authorize it.
            var invocationEnvironment = publishOnly || compileOnly
                ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["GwdFrontendPrepared"] = null, ["SkipClientBuild"] = null, ["NoBuild"] = null,
                    ["NoRestore"] = null, ["GwdIncrementalBuild"] = null
                }
                : operationTrace is null ? null : new Dictionary<string, string?> { ["GwdFrontendPrepared"] = null };
            CommandResult result;
            try
            {
                result = await trace.MeasureAsync(operation, () => compileOnly
                    ? RunOwnedCompileCommandAsync(compileRecoveryMarker ?? throw new IOException("Missing compile checkout lease."),
                        dotnet, arguments, sdkWorkingDirectory, ct, TimeSpan.FromMinutes(options.TimeoutMinutes ?? 30), invocationEnvironment)
                    : legacyFolderPublish
                        ? RunLegacyFolderPublishCommandAsync(
                            lease ?? throw new IOException("Missing Folder Publish checkout lease."),
                            output ?? throw new IOException("Missing Folder Publish output."),
                            dotnet, arguments, sdkWorkingDirectory, ct)
                        : _runner.RunAsync(dotnet, arguments, sdkWorkingDirectory, ct,
                        timeout: publishOnly ? TimeSpan.FromMinutes(30) : null, environment: invocationEnvironment));
            }
            catch (Exception ex) when (publishOnly)
            {
                // A failed wait or best-effort process-tree kill cannot prove
                // detached tool children have stopped writing this checkout.
                throw new PublishRecoveryRequiredException("SDK process completion could not be established.", ex);
            }
            ct.ThrowIfCancellationRequested();
            if (result.ExitCode != 0) throw new StandardDotNetCommandException(operation, result.ExitCode);

            if (output is not null)
            {
                if (!Directory.EnumerateFiles(output, "*", SearchOption.TopDirectoryOnly).Any())
                    throw new IOException("Publish returned success but produced no root files.");
                if (publishOnly)
                    ReportPublishProgressBestEffort("[PUBLISH] SDK staging output created; verification pending: " + output);
                else
                    _runner.Report("[PUBLISH] Standard folder output completed: " + output);
            }
            else _runner.Report("[COMPILE] PASS — dotnet returned exit code 0.");

            return new(configuration, mode, root, project, output, result.ExitCode, framework, runtime, options.SelfContained);
        }
        finally
        {
            if (operationTrace is null)
            {
                trace.Complete();
                _runner.Report($"[PERF] Standard artifact pipeline total: {trace.TotalElapsed:hh\\:mm\\:ss\\.fff}.");
            }
        }
    }

    private async Task<CommandResult> RunLegacyFolderPublishCommandAsync(CheckoutLease lease, string output,
        string tool, string arguments, string work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var marker = DeploymentPathSafety.Normalize(lease.Name + ".publish-recovery");
        using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            System.Text.Json.JsonSerializer.Serialize(stream, new { output, ownerPid = Environment.ProcessId, startedUtc = DateTimeOffset.UtcNow });
            stream.Flush(flushToDisk: true);
        }

        try
        {
            var result = await _runner.RunAsync(tool, arguments, work, ct);
            File.Delete(marker);
            return result;
        }
        catch (Exception ex)
        {
            // A best-effort process-tree stop does not prove that descendants are gone.
            throw new PublishRecoveryRequiredException(
                $"RECOVERY_REQUIRED: Folder Publish completion or marker removal is uncertain. Output was preserved: {output}. Checkout recovery marker: {marker}", ex);
        }
    }
}
