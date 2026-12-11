using Microsoft.Win32;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed record IisSiteInfo(string Name, string State, string Bindings, string PhysicalPath, string AppPool);
public sealed record IisAppPoolInfo(string Name, string State);

public sealed class EnvironmentService
{
    private readonly CommandRunner _runner;
    private readonly CancellationToken _sessionLifetime;
    private readonly MachineToolchainReadiness _toolchain = new();
    internal void InvalidateToolchainReadiness() => _toolchain.Clear();
    public EnvironmentService(CommandRunner runner) : this(runner, CancellationToken.None) { }
    internal EnvironmentService(CommandRunner runner, CancellationToken sessionLifetime)
    {
        _runner = runner;
        _sessionLifetime = sessionLifetime;
    }

    public string GetWindowsDescription()
    {
        var product = ReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "ProductName");
        var display = ReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion");
        var build = ReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber");
        return $"{product} {display} (Build {build})".Replace("  ", " ").Trim();
    }

    public bool IsLocalTarget(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.Equals(".", StringComparison.OrdinalIgnoreCase)
            || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || host.Equals(Dns.GetHostName(), StringComparison.OrdinalIgnoreCase);
    }

    public async Task<PrerequisiteState> CheckIisAsync()
    {
        _sessionLifetime.ThrowIfCancellationRequested();
        var appCmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        if (File.Exists(appCmd)) return new(true, "Installed — IIS administration tools (appcmd.exe) detected.");

        var result = await _runner.RunAsync("dism.exe", "/Online /Get-FeatureInfo /FeatureName:IIS-WebServerRole /English", ct: _sessionLifetime);
        var enabled = result.Output.Contains("State : Enabled", StringComparison.OrdinalIgnoreCase);
        return enabled ? new(true, "Installed — IIS Web Server Windows feature is enabled.") : new(false, "Missing — IIS Web Server role is not enabled.");
    }

    public async Task InstallIisAsync()
    {
        var args = "/Online /Enable-Feature /FeatureName:IIS-WebServerRole /FeatureName:IIS-WebServer /FeatureName:IIS-CommonHttpFeatures /FeatureName:IIS-DefaultDocument /FeatureName:IIS-StaticContent /FeatureName:IIS-HttpErrors /FeatureName:IIS-HttpLogging /FeatureName:IIS-RequestFiltering /FeatureName:IIS-WebServerManagementTools /FeatureName:IIS-ManagementConsole /FeatureName:IIS-ManagementScriptingTools /All /NoRestart /English";
        await _runner.RunCheckedAsync("dism.exe", args);
    }

    public PrerequisiteState CheckHostingBundle(int major)
    {
        var dll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "IIS", "Asp.Net Core Module", "V2", "aspnetcorev2.dll");
        var runtimeRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", "Microsoft.AspNetCore.App");
        var matchingRuntime = Directory.Exists(runtimeRoot) && Directory.EnumerateDirectories(runtimeRoot)
            .Select(Path.GetFileName)
            .Any(x => x is not null && x.StartsWith(major + ".", StringComparison.OrdinalIgnoreCase));
        if (!File.Exists(dll) || !matchingRuntime)
            return new(false, $"Missing/incomplete — ASP.NET Core {major} runtime + IIS Hosting Bundle are required.");
        var version = FileVersionInfo.GetVersionInfo(dll).FileVersion ?? "installed";
        return new(true, $"Installed — ASP.NET Core {major} runtime detected; IIS Module V2 {version}.");
    }

    public Task<PrerequisiteState> CheckHostingBundleAsync(int major, CancellationToken ct = default)
        => Task.Run(() => CheckHostingBundle(major), ct);

    public Task<PrerequisiteState> CheckDotNetSdkAsync(int major)
    {
        _sessionLifetime.ThrowIfCancellationRequested();
        var executable = ResolveProgramFilesExecutable("dotnet.exe", "dotnet");
        var key = MachineToolchainReadiness.SdkKey(executable, major);
        return _toolchain.ReadAsync(key, () => ProbeDotNetSdkAsync(executable, major));
    }

    private async Task<PrerequisiteState> ProbeDotNetSdkAsync(string executable, int major)
    {
        try
        {
            var result = await _runner.RunAsync(executable, "--list-sdks", ct: _sessionLifetime);
            if (result.ExitCode != 0) return new(false, "Missing/broken — dotnet SDK inventory failed.");
            var line = result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(x => x.TrimStart().StartsWith(major + ".", StringComparison.OrdinalIgnoreCase));
            return line is null
                ? new(false, $"Missing — .NET {major} SDK was not found.")
                : new(true, $"Installed — {line.Trim()}");
        }
        catch (OperationCanceledException) when (_sessionLifetime.IsCancellationRequested) { throw; }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Check .NET SDK"); return new(false, $"Missing — dotnet.exe / .NET {major} SDK was not found."); }
    }

    public Task<PrerequisiteState> CheckNodeAsync(bool required)
    {
        _sessionLifetime.ThrowIfCancellationRequested();
        if (!required) return Task.FromResult(new PrerequisiteState(true, "Not required — no package.json was detected in this source."));
        var node = ResolveProgramFilesExecutable("node.exe", "nodejs");
        var npm = ResolveProgramFilesExecutable("npm.cmd", "nodejs");
        return _toolchain.ReadAsync(MachineToolchainReadiness.NodeKey(node, npm), () => ProbeNodeAsync(node, npm));
    }

    private async Task<PrerequisiteState> ProbeNodeAsync(string nodeExecutable, string npmExecutable)
    {
        try
        {
            var node = await _runner.RunAsync(nodeExecutable, "--version", ct: _sessionLifetime);
            var npm = await _runner.RunAsync(npmExecutable, "--version", ct: _sessionLifetime);
            if (node.ExitCode == 0 && npm.ExitCode == 0)
                return new(true, $"Installed — Node {node.Output.Trim()}, npm {npm.Output.Trim()}.");
            return new(false, "Missing/broken — Node.js or npm is not working.");
        }
        catch (OperationCanceledException) when (_sessionLifetime.IsCancellationRequested) { throw; }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Check Node.js/npm"); return new(false, "Missing — Node.js/npm was not found."); }
    }

    public int DetectTargetFrameworkMajor(string projectPath)
    {
        if (!File.Exists(projectPath)) return 9;
        var text = File.ReadAllText(projectPath);
        var match = Regex.Match(text, @"<TargetFrameworks?>\s*net(?<major>\d+)\.", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups["major"].Value, out var major) ? major : 9;
    }

    public bool DetectNodeRequirement(string sourceFolder, string projectPath)
    {
        if(!Directory.Exists(sourceFolder)||!File.Exists(projectPath))return false;
        return GenericSourceDiscovery.FindFrontend(DeploymentService.ResolveCanonicalSourceRoot(sourceFolder,projectPath),projectPath).Required;
    }

    public bool IsPortFree(int port) => !IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(x => x.Port == port);

    public async Task<IReadOnlyList<IisSiteInfo>> ListIisSitesAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var appcmd = AppCmdPath();
        if (!File.Exists(appcmd)) return Array.Empty<IisSiteInfo>();
        try
        {
            // Default XML only, never full configuration (which may contain credentials).
            var sites = await ReadInventoryXmlAsync(appcmd, "list site /xml", ct);
            var apps = await ReadInventoryXmlAsync(appcmd, "list app /xml", ct);
            var vdirs = await ReadInventoryXmlAsync(appcmd, "list vdir /xml", ct);
            ct.ThrowIfCancellationRequested();
            return IisInventoryParser.ParseSites(sites, apps, vdirs);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or InvalidOperationException)
        {
            _runner.Report("[IIS] Bulk site inventory unavailable; using compatible individual queries.");
            InternalDiagnostics.Record(ex, "Bulk IIS site inventory fallback");
            return await ListIisSitesLegacyAsync(ct);
        }
    }

    private async Task<IReadOnlyList<IisSiteInfo>> ListIisSitesLegacyAsync(CancellationToken ct)
    {
        var appcmd = AppCmdPath();
        if (!File.Exists(appcmd)) return Array.Empty<IisSiteInfo>();
        var namesResult = await _runner.RunIisInventoryAsync(appcmd, "list site /text:name", ct);
        if (namesResult.ExitCode != 0 || !string.IsNullOrWhiteSpace(namesResult.Error) || namesResult.Output.Contains("[... earlier process output omitted from in-memory buffer", StringComparison.Ordinal))
            throw new InvalidOperationException("IIS site inventory failed or exceeded the output limit; an empty list is not evidence.");
        var names = namesResult.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().Trim('"')).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var list = new List<IisSiteInfo>();
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            var state = await ReadAppCmdTextAsync(appcmd, $"list site /name:\"{EscapeArg(name)}\" /text:state", ct);
            var bindings = await ReadAppCmdTextAsync(appcmd, $"list site /name:\"{EscapeArg(name)}\" /text:bindings", ct);
            var path = await ReadAppCmdTextAsync(appcmd, $"list vdir /vdir.name:\"{EscapeArg(name)}/\" /text:physicalPath", ct);
            var pool = await ReadAppCmdTextAsync(appcmd, $"list app /app.name:\"{EscapeArg(name)}/\" /text:applicationPool", ct);
            list.Add(new IisSiteInfo(name, string.IsNullOrWhiteSpace(state) ? "Unknown" : state, bindings, path.Trim('"'), pool.Trim('"')));
        }
        return list;
    }

    public async Task<IReadOnlyList<IisAppPoolInfo>> ListIisAppPoolsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var appcmd = AppCmdPath();
        if (!File.Exists(appcmd)) return Array.Empty<IisAppPoolInfo>();
        try
        {
            var pools = await ReadInventoryXmlAsync(appcmd, "list apppool /xml", ct);
            ct.ThrowIfCancellationRequested();
            return IisInventoryParser.ParsePools(pools);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is FormatException or System.Xml.XmlException or InvalidOperationException)
        {
            _runner.Report("[IIS] Bulk application pool inventory unavailable; using compatible individual queries.");
            InternalDiagnostics.Record(ex, "Bulk IIS application pool inventory fallback");
            return await ListIisAppPoolsLegacyAsync(ct);
        }
    }

    private async Task<string> ReadInventoryXmlAsync(string appcmd, string arguments, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await _runner.RunIisInventoryAsync(appcmd, arguments, ct);
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error))
            throw new IOException("Read-only AppCmd inventory failed or was not independently verified; exit code " + result.ExitCode);
        if (result.Output.Contains("[... earlier process output omitted from in-memory buffer", StringComparison.Ordinal))
            throw new FormatException("AppCmd inventory exceeded the bounded capture.");
        return result.Output;
    }

    private async Task<IReadOnlyList<IisAppPoolInfo>> ListIisAppPoolsLegacyAsync(CancellationToken ct)
    {
        var appcmd = AppCmdPath();
        if (!File.Exists(appcmd)) return Array.Empty<IisAppPoolInfo>();
        var namesResult = await _runner.RunIisInventoryAsync(appcmd, "list apppool /text:name", ct);
        if (namesResult.ExitCode != 0 || !string.IsNullOrWhiteSpace(namesResult.Error) || namesResult.Output.Contains("[... earlier process output omitted from in-memory buffer", StringComparison.Ordinal))
            throw new InvalidOperationException("IIS application pool inventory failed or exceeded the output limit; an empty list is not evidence.");
        var names = namesResult.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().Trim('"')).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase);
        var list = new List<IisAppPoolInfo>();
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            var state = await ReadAppCmdTextAsync(appcmd, $"list apppool /apppool.name:\"{EscapeArg(name)}\" /text:state", ct);
            list.Add(new IisAppPoolInfo(name, string.IsNullOrWhiteSpace(state) ? "Unknown" : state));
        }
        return list;
    }

    // The background health monitor needs counts, not per-site bindings, paths,
    // pool assignments or states. Fetch the same distinct names used by the
    // detailed listing with exactly one read-only appcmd call per object type.
    // The management UI uses detailed bulk inventory, with legacy fallback.
    public async Task<(int Sites, int AppPools)> CountIisObjectsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var appcmd = AppCmdPath();
        if (!File.Exists(appcmd)) return (0, 0);

        async Task<int> CountDistinctNamesAsync(string arguments)
        {
            ct.ThrowIfCancellationRequested();
            var result = await _runner.RunIisInventoryAsync(appcmd, arguments, ct);
            if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) ||
                result.Output.Contains("[... earlier process output omitted", StringComparison.Ordinal))
                throw new IOException("IIS object count could not be verified: " + arguments);
            return result.Output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim().Trim('"'))
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
        }

        var sites = await CountDistinctNamesAsync("list site /text:name");
        var pools = await CountDistinctNamesAsync("list apppool /text:name");
        return (sites, pools);
    }

    public async Task StartIisAppPoolAsync(string name, CancellationToken ct = default)
        => await _runner.RunCheckedAsync(AppCmdPath(), $"start apppool /apppool.name:\"{EscapeArg(name)}\"", ct: ct);

    public async Task StopIisAppPoolAsync(string name, CancellationToken ct = default)
        => await _runner.RunCheckedAsync(AppCmdPath(), $"stop apppool /apppool.name:\"{EscapeArg(name)}\"", ct: ct);

    public async Task RecycleIisAppPoolAsync(string name, CancellationToken ct = default)
        => await _runner.RunCheckedAsync(AppCmdPath(), $"recycle apppool /apppool.name:\"{EscapeArg(name)}\"", ct: ct);

    public Task DeleteIisAppPoolAsync(string name, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        throw new InvalidOperationException("IIS_DESTRUCTIVE_CLEANUP_SAFETY_BLOCK: application-pool deletion requires shared lease ownership and recoverable IIS configuration. No stop or delete was performed.");
    }

    public async Task StartIisSiteAsync(string siteName, CancellationToken ct = default)
    {
        var appcmd = AppCmdPath();
        await _runner.RunCheckedAsync(appcmd, $"start site /site.name:\"{EscapeArg(siteName)}\"", ct: ct);
    }

    public async Task StopIisSiteAsync(string siteName, CancellationToken ct = default)
    {
        var appcmd = AppCmdPath();
        await _runner.RunCheckedAsync(appcmd, $"stop site /site.name:\"{EscapeArg(siteName)}\"", ct: ct);
    }

    public Task RemoveIisSiteAndFilesAsync(IisSiteInfo site, bool deletePhysicalFiles, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // A cached site listing and a lexical path check cannot prove that the
        // selected files/configuration are exclusively owned and recoverable.
        // Block before STOP, config deletion or physical-file deletion.
        throw new InvalidOperationException("IIS_DESTRUCTIVE_CLEANUP_SAFETY_BLOCK: site/file removal requires shared lease ownership, current IIS identity and a verified recoverable backup. No stop, configuration change or file deletion was performed.");
    }

    private async Task<string> ReadAppCmdTextAsync(string appcmd, string args, CancellationToken ct)
    {
        var r = await _runner.RunAsync(appcmd, args, ct: ct);
        return r.ExitCode == 0 ? r.Output.Trim() : string.Empty;
    }

    private static string AppCmdPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
    private static string EscapeArg(string value) => value.Replace("\"", "\\\"");
    private static void EnsureSafeIisCleanupPath(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var root = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(full) || string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to delete a drive root as IIS cleanup.");
        var protectedPaths = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.System)
        }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => Path.GetFullPath(x).TrimEnd('\\')).ToArray();
        if (protectedPaths.Any(x => string.Equals(full, x, StringComparison.OrdinalIgnoreCase) || full.StartsWith(x + "\\", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Refusing to delete protected system folder '{full}'.");
        if (string.Equals(full, @"C:\inetpub", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to delete C:\\inetpub itself. Delete a site folder below it instead.");
    }

    public string? GetIisSiteUsingPort(int port)
    {
        var appCmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "inetsrv", "appcmd.exe");
        if (!File.Exists(appCmd)) return null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = appCmd,
                Arguments = "list site",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process is null) return null;
            // Drain both redirected streams concurrently so appcmd cannot block on a full pipe.
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(4000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) { InternalDiagnostics.Record(ex, "Stop timed-out IIS port inspection"); }
                return null;
            }
            var output = outputTask.GetAwaiter().GetResult();
            _ = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0) return null;

            // Typical line: SITE "WebApplication" (id:2,bindings:http/*:8080:,state:Started)
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Regex.IsMatch(line, $@"bindings:[^\r\n]*[:]{port}(?::|,)", RegexOptions.IgnoreCase)) continue;
                var match = Regex.Match(line, "SITE \\\"(?<name>[^\\\"]+)\\\"", RegexOptions.IgnoreCase);
                if (match.Success) return match.Groups["name"].Value;
            }
        }
        catch (Exception ex) { InternalDiagnostics.Record(ex, "Inspect IIS port owner"); }
        return null;
    }

    public bool IsPortUsableForSite(int port, string? siteName, out string detail)
    {
        if (IsPortFree(port))
        {
            detail = "Available";
            return true;
        }

        var owner = GetIisSiteUsingPort(port);
        if (!string.IsNullOrWhiteSpace(owner) && string.Equals(owner, siteName, StringComparison.OrdinalIgnoreCase))
        {
            detail = $"In use by this IIS site ({owner}) — existing deployment can be upgraded";
            return true;
        }

        if (!string.IsNullOrWhiteSpace(owner))
        {
            detail = $"In use by another IIS site ('{owner}') — choose another port or explicitly reconfigure the existing site's binding";
            return false;
        }

        detail = "In use by another process/service";
        return false;
    }

    public string? DetectApiProject(string sourceFolder)
    {
        return GenericSourceDiscovery.Inspect(sourceFolder).StartupProject;
    }

    internal static string ResolveProgramFilesExecutable(string name, string folder)
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return Path.IsPathFullyQualified(root) ? ResolveExecutable(name, Path.Combine(root, folder, name)) : name;
    }

    public static string ResolveExecutable(string name, params string[] candidates)
    {
        foreach (var candidate in candidates) if (File.Exists(candidate)) return candidate;
        return name;
    }

    public static string? ReadRegistryString(RegistryHive hive, string path, string name)
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(path);
                var value = key?.GetValue(name)?.ToString();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
            catch (Exception ex) { InternalDiagnostics.Record(ex, "Read registry value"); }
        }
        return null;
    }
}
