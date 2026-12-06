using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Microsoft.Data.SqlClient;
using Microsoft.Win32.SafeHandles;

namespace GenericWeb.DeploymentManager.Services;

// Local SQL instance administration is independent of the deployment profile.
// Registry is the discovery source; SCM handles and numeric states are authoritative.
internal sealed class SqlUtilityInstanceService(CommandRunner runner)
{
    internal sealed record Registration(string Name, string Id, string Edition, string Version)
    {
        internal string Endpoint => Name.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? "." : @".\" + Name;
        internal string Engine => Name.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? "MSSQLSERVER" : "MSSQL$" + Name;
        internal string Agent => Name.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase) ? "SQLSERVERAGENT" : "SQLAgent$" + Name;
    }

    internal sealed record ServiceRow(Registration? Instance, string Service, string Kind, string State,
        uint ProcessId, int StartMode, string ImagePath)
    {
        internal string Startup => StartMode switch { 2 => "Automatic", 3 => "Manual", 4 => "Disabled", _ => "Unknown" };
    }
    internal sealed record InstallReceipt(string Endpoint, string Detail, bool Ready);

    private const uint Stopped = 1, StartPending = 2, StopPending = 3, Running = 4;
    private static string StateName(uint value) => value switch
    {
        Stopped => "Stopped", StartPending => "Starting", StopPending => "Stopping", Running => "Running",
        5 => "Continue pending", 6 => "Pause pending", 7 => "Paused", _ => "Unknown"
    };

    internal static void ValidateInstanceName(string name)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9_]{0,15}\z", RegexOptions.CultureInvariant) ||
            name.Equals("LOCALDB", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Enter a new SQL instance name: 1–16 letters/digits/underscore, starting with a letter.");
    }

    internal static void ValidatePassword(string value)
    {
        if (value is null || value.Length is < 12 or > 128 || string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
            throw new IOException("Password must contain 12–128 characters, without control characters. SQL Server password policy also applies.");
    }

    internal static Registration[] ReadRegistrations()
    {
        var found = new Dictionary<string, Registration>(StringComparer.OrdinalIgnoreCase);
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var names = root.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL", false);
            if (names is null) continue;
            foreach (var name in names.GetValueNames())
            {
                ValidateInstanceName(name);
                var id = names.GetValue(name) as string;
                if (id is null || !Regex.IsMatch(id, @"\A[A-Za-z0-9_.-]{1,128}\z", RegexOptions.CultureInvariant))
                    throw new IOException("SQL instance registry identity is invalid: " + name);
                using var setup = root.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\" + id + @"\Setup", false);
                var item = new Registration(name, id, setup?.GetValue("Edition")?.ToString() ?? "",
                    setup?.GetValue("PatchLevel")?.ToString() ?? setup?.GetValue("Version")?.ToString() ?? "");
                if (found.TryGetValue(name, out var previous))
                {
                    if (!previous.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Conflicting SQL instance registrations: " + name);
                    if (previous.Edition.Length != 0 && item.Edition.Length != 0 &&
                        !previous.Edition.Equals(item.Edition, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Conflicting SQL edition registrations: " + name);
                    if (previous.Edition.Length != 0 || item.Edition.Length == 0) continue;
                }
                found[name] = item;
            }
        }
        return found.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static ServiceHandle Manager()
    {
        var manager = OpenSCManager(null, null, 1); // SC_MANAGER_CONNECT
        if (!manager.IsInvalid) return manager;
        var error = Marshal.GetLastWin32Error();
        manager.Dispose();
        throw new Win32Exception(error, "Open local service manager");
    }

    private static ServiceHandle? Open(ServiceHandle manager, string name, uint access, bool allowMissing = false)
    {
        var service = OpenService(manager, name, access);
        if (!service.IsInvalid) return service;
        var error = Marshal.GetLastWin32Error();
        service.Dispose();
        if (allowMissing && error == 1060) return null;
        throw new Win32Exception(error, "Open SQL service " + name);
    }

    private static ServiceStatusProcess ReadState(ServiceHandle handle)
    {
        if (!QueryServiceStatusEx(handle, 0, out var status, (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Query SQL service state");
        return status;
    }

    private static ServiceRow? Inspect(ServiceHandle manager, Registration? registration, string serviceName, string kind)
    {
        using var service = Open(manager, serviceName, 4, allowMissing: true);
        if (service is null) return null;
        var status = ReadState(service);
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + serviceName, false)
            ?? throw new IOException("SQL service registration disappeared: " + serviceName);
        var image = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        if (string.IsNullOrWhiteSpace(image) || key.GetValue("Start") is not int start)
            throw new IOException("SQL service registration is incomplete: " + serviceName);
        return new(registration, serviceName, kind, StateName(status.CurrentState), status.ProcessId, start, image);
    }

    internal static ServiceRow[] Scan(CancellationToken ct)
    {
        using var manager = Manager();
        var rows = new List<ServiceRow>();
        foreach (var registration in ReadRegistrations())
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(Inspect(manager, registration, registration.Engine, "Database Engine") ??
                new ServiceRow(registration, registration.Engine, "Database Engine", "Missing", 0, -1, ""));
            var agent = Inspect(manager, registration, registration.Agent, "SQL Agent");
            if (agent is not null) rows.Add(agent);
        }
        var browser = Inspect(manager, null, "SQLBrowser", "SQL Browser (shared)");
        if (browser is not null) rows.Add(browser);
        return rows.ToArray();
    }

    internal static ServiceRow RequireCurrent(ServiceRow approved, CancellationToken ct)
    {
        var current = Scan(ct).SingleOrDefault(x => x.Service.Equals(approved.Service, StringComparison.OrdinalIgnoreCase));
        if (current is null || current != approved)
            throw new IOException("SQL service identity, registration, state or process changed since scan. Refresh and review.");
        return current;
    }

    private static async Task WaitForAsync(ServiceHandle service, uint desired)
    {
        var timer = Stopwatch.StartNew();
        var transition = desired == Stopped ? StopPending : StartPending;
        while (true)
        {
            var status = ReadState(service);
            if (status.CurrentState == desired) return;
            if (status.CurrentState != transition || timer.Elapsed >= TimeSpan.FromSeconds(120))
                throw new IOException("SQL service did not reach " + StateName(desired) + "; actual " + StateName(status.CurrentState) +
                    ", Win32 exit " + status.Win32ExitCode + ".");
            await Task.Delay(500, CancellationToken.None);
        }
    }

    private static async Task StopAsync(ServiceHandle service)
    {
        if (ReadState(service).CurrentState != Running) throw new IOException("SQL service is no longer running.");
        if (!ControlService(service, 1, out _))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 1051) throw new IOException("Other running services depend on this service. Stop the intended dependents explicitly first.");
            throw new Win32Exception(error, "Stop selected SQL service");
        }
        await WaitForAsync(service, Stopped);
    }

    private static async Task StartAsync(ServiceHandle service)
    {
        if (ReadState(service).CurrentState != Stopped) throw new IOException("SQL service is no longer stopped.");
        if (!StartService(service, 0, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Start selected SQL service");
        await WaitForAsync(service, Running);
    }

    internal async Task<ServiceRow> ChangeAsync(ServiceRow approved, string action, CancellationToken ct)
    {
        if (action is not ("start" or "stop" or "restart"))
            throw new IOException("Unsupported SQL service action.");
        if ((action == "start" ? approved.State != "Stopped" : approved.State != "Running") ||
            (action != "stop" && approved.StartMode == 4))
            throw new IOException("Selected service does not have a supported stable state for this action.");
        RequireCurrent(approved, ct);
        using var manager = Manager();
        uint access = 4u | (action is "start" or "restart" ? 16u : 0u) |
            (action is "stop" or "restart" ? 32u : 0u);
        using var service = Open(manager, approved.Service, access) ?? throw new IOException("SQL service is missing.");
        RequireCurrent(approved, ct);
        var state = ReadState(service);
        if (StateName(state.CurrentState) != approved.State || state.ProcessId != approved.ProcessId)
            throw new IOException("Service state changed after confirmation.");
        ct.ThrowIfCancellationRequested();
        // Keep the exact native service handle throughout the bounded operation.
        // Never change startup type, stop dependencies forcibly or use iisreset/net stop /y.
        try
        {
            if (action is "stop" or "restart") await StopAsync(service);
            if (action is "start" or "restart") await StartAsync(service);
            var expected = action == "stop" ? "Stopped" : "Running";
            var final = Scan(CancellationToken.None).SingleOrDefault(x => x.Service == approved.Service);
            if (final is null || final.Instance != approved.Instance || final.ImagePath != approved.ImagePath ||
                final.StartMode != approved.StartMode || final.State != expected ||
                (expected == "Running" && final.ProcessId == 0))
                throw new IOException("SQL service final state or registration did not verify.");
            runner.Report("[SQL UTILITY] SCM verified " + approved.Service + " " + final.State);
            return final;
        }
        catch (Exception ex)
        {
            string observed;
            try { observed = StateName(ReadState(service).CurrentState); }
            catch { observed = "Unknown"; }
            throw new IOException("SQL service action did not verify; current SCM state: " + observed +
                ". No automatic retry or forced dependent-service stop. " + SecretRedactor.Redact(ex.Message), ex);
        }
    }

    private static int ReadRegisteredLoginMode(Registration registration)
    {
        var modes = new List<int>();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var names = root.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL", false);
            if (!string.Equals(names?.GetValue(registration.Name) as string, registration.Id, StringComparison.OrdinalIgnoreCase)) continue;
            using var settings = root.OpenSubKey(@"SOFTWARE\Microsoft\Microsoft SQL Server\" + registration.Id + @"\MSSQLServer", false);
            if (settings is null || !settings.GetValueNames().Contains("LoginMode", StringComparer.OrdinalIgnoreCase)) continue;
            if (settings.GetValueKind("LoginMode") != RegistryValueKind.DWord ||
                settings.GetValue("LoginMode") is not int mode || mode is not (1 or 2))
                throw new IOException("Registered SQL authentication mode is invalid.");
            modes.Add(mode);
        }
        if (modes.Count != 1)
            throw new IOException("Cannot establish one unambiguous local SQL LoginMode registry location.");
        return modes[0];
    }

    private static async Task<(bool WindowsOnly, bool SaEnabled)> VerifyWindowsAdminAsync(
        SqlConnection connection, Registration registration, CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = 15;
        cmd.CommandText = """
SELECT CONVERT(nvarchar(128),SERVERPROPERTY('MachineName')),
       CONVERT(nvarchar(128),SERVERPROPERTY('ComputerNamePhysicalNetBIOS')),
       COALESCE(CONVERT(nvarchar(128),SERVERPROPERTY('InstanceName')),N'MSSQLSERVER'),
       CONVERT(int,SERVERPROPERTY('IsClustered')),
       IS_SRVROLEMEMBER('sysadmin'),
       CONVERT(int,SERVERPROPERTY('IsIntegratedSecurityOnly')),
       CASE WHEN EXISTS(SELECT 1 FROM sys.sql_logins WHERE sid=0x01 AND is_disabled=0) THEN 1 ELSE 0 END;
""";
        await using var row = await cmd.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct) || Enumerable.Range(0, 7).Any(row.IsDBNull) ||
            !row.GetString(0).Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
            !row.GetString(1).Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ||
            !row.GetString(2).Equals(registration.Name, StringComparison.OrdinalIgnoreCase) ||
            row.GetInt32(3) != 0 || row.GetInt32(4) != 1 || row.GetInt32(5) is not (0 or 1))
            throw new IOException("Exact running local nonclustered SQL instance and Windows sysadmin identity could not be established.");
        return (row.GetInt32(5) == 1, row.GetInt32(6) == 1);
    }

    internal static async Task<string> RequestMixedModeAsync(ServiceRow approved, bool trustCertificate, CancellationToken ct)
    {
        if (approved is not { Kind: "Database Engine", State: "Running", Instance: { } registration })
            throw new IOException("Select a running local SQL Database Engine service.");
        RequireCurrent(approved, ct);
        var spec = new SqlUtilityConnectionSpec(registration.Endpoint, true, "", "", trustCertificate);
        await using var connection = await spec.OpenAsync("master", ct);
        var before = await VerifyWindowsAdminAsync(connection, registration, ct);
        var mode = ReadRegisteredLoginMode(registration);
        if (!before.WindowsOnly && mode == 2) return "Mixed Mode already active. No change.";
        if (before.WindowsOnly && mode == 2)
            return "Mixed Mode already configured; SQL Server restart and fresh verification are pending.";
        if (!before.WindowsOnly || mode != 1)
            throw new IOException("Live authentication mode and registry disagree. Inspect manually.");
        RequireCurrent(approved, ct);
        if (await VerifyWindowsAdminAsync(connection, registration, ct) != before ||
            ReadRegisteredLoginMode(registration) != 1)
            throw new IOException("SQL identity or authentication settings changed after approval.");
        ct.ThrowIfCancellationRequested();
        // Microsoft-documented instance-relative LoginMode operation. No
        // arbitrary registry path/value supplied by the UI. No automatic
        // restart, protocol changes, password reset or sa enablement.
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandTimeout = 30;
            command.CommandText = """
EXECUTE master.dbo.xp_instance_regwrite N'HKEY_LOCAL_MACHINE',
    N'Software\Microsoft\MSSQLServer\MSSQLServer', N'LoginMode', REG_DWORD, 2;
""";
            await command.ExecuteNonQueryAsync(CancellationToken.None);
            if (ReadRegisteredLoginMode(registration) != 2)
                throw new IOException("Configured LoginMode did not verify.");
            RequireCurrent(approved, CancellationToken.None);
            var after = await VerifyWindowsAdminAsync(connection, registration, CancellationToken.None);
            if (after.SaEnabled != before.SaEnabled)
                throw new IOException("Built-in sa state changed during authentication configuration.");
            return after.WindowsOnly
                ? "Mixed Mode configured (registry verified), NOT active yet. Explicitly restart this SQL Engine, then reconnect and refresh Security."
                : "Mixed Mode active and built-in sa state unchanged.";
        }
        catch (Exception ex)
        {
            throw new IOException("Authentication configuration did not verify. Registry may already have changed; inspect before retrying. No restart or sa enablement attempted. " +
                SecretRedactor.Redact(ex.Message), ex);
        }
    }

    private static string RequireInstallerPath(string path)
    {
        var full = DeploymentPathSafety.RequireExclusiveLocalTarget(path);
        if (!File.Exists(full) || !Path.GetExtension(full).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select a local executable from genuine Microsoft SQL Server installation media.");
        return full;
    }

    private async Task VerifyMicrosoftSignatureAsync(string path, CancellationToken ct)
    {
        // The script receives a literal path through environment data.
        // No shell interpolation, no certificate installation or trust changes.
        const string script = """
$ErrorActionPreference = 'Stop'
$s = Get-AuthenticodeSignature -LiteralPath $env:GWD_SQL_SIGNED_FILE
if ($s.Status -ne 'Valid' -or $null -eq $s.SignerCertificate -or
    $s.SignerCertificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName,$false) -ne 'Microsoft Corporation') {
    throw 'Valid Microsoft Corporation Authenticode signature required.'
}
'MICROSOFT_SIGNATURE_VERIFIED'
""";
        var shell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var result = await runner.RunAsync(shell, "-NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)), ct: ct, timeout: TimeSpan.FromMinutes(2),
            environment: new Dictionary<string, string?> { ["GWD_SQL_SIGNED_FILE"] = path });
        if (result.ExitCode != 0 || !string.IsNullOrWhiteSpace(result.Error) || result.Output.Trim() != "MICROSOFT_SIGNATURE_VERIFIED")
            throw new IOException("Installer signature did not verify as Microsoft Corporation. It was not executed.");
    }

    internal async Task<string> DownloadExpressAsync(string version, string directory, IProgress<int> progress, CancellationToken ct)
    {
        var parent = DeploymentPathSafety.RequireExclusiveLocalTarget(directory);
        if (!Directory.Exists(parent)) throw new IOException("Choose an existing local download directory.");
        var workspace = Path.Combine(parent, "GWD-SQL-Express-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(workspace) || File.Exists(workspace)) throw new IOException("Download directory already exists.");
        Directory.CreateDirectory(workspace);
        _ = DeploymentPathSafety.RequireExclusiveLocalTarget(workspace);
        var prerequisite = new PrerequisiteService(runner);
        var package = prerequisite.Sql(version);
        var path = await prerequisite.DownloadAsync(package, workspace, progress, ct);
        path = RequireInstallerPath(path);
        await using var read = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        await VerifyMicrosoftSignatureAsync(path, ct);
        return path; // Downloader is not executed. Operator obtains the complete Express media.
    }

    private static void RequireNewInstance(string name)
    {
        ValidateInstanceName(name);
        if (ReadRegistrations().Any(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("SQL instance name is already registered. Install only a new instance.");
        var candidate = new Registration(name, "", "", "");
        using var manager = Manager();
        using var engine = Open(manager, candidate.Engine, 4, allowMissing: true);
        using var agent = Open(manager, candidate.Agent, 4, allowMissing: true);
        if (engine is not null || agent is not null)
            throw new IOException("An SQL service already uses this instance name.");
    }

    internal async Task<InstallReceipt> InstallExpressAsync(string setup, string name, string version, CancellationToken ct)
    {
        ValidateInstanceName(name);
        var major = version switch { "SQL Server 2019 Express" => 15, "SQL Server 2022 Express" => 16,
            _ => throw new IOException("Select a supported SQL Server Express version.") };
        RequireNewInstance(name);
        var file = RequireInstallerPath(setup);
        if (!Path.GetFileName(file).Equals("setup.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose setup.exe from complete extracted official Express media, not the web downloader.");
        await using var guard = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        var info = FileVersionInfo.GetVersionInfo(file);
        if (info.FileMajorPart != major || !string.Equals(info.OriginalFilename, "setup.exe", StringComparison.OrdinalIgnoreCase) ||
            !(info.ProductName ?? "").Contains("SQL Server", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Selected SQL setup executable metadata does not match the chosen version.");
        await VerifyMicrosoftSignatureAsync(file, ct);
        RequireNewInstance(name);
        using var identity = WindowsIdentity.GetCurrent();
        var account = identity.Name;
        if (string.IsNullOrWhiteSpace(account) || account.Contains('"') || account.Any(char.IsControl))
            throw new IOException("Current Windows administrator identity cannot be passed safely to SQL Setup.");
        ct.ThrowIfCancellationRequested();
        // Express media only: the operator confirms edition and license. Setup
        // validates its complete installation media. Do not repair/rebuild any
        // existing instance; never pass a password or enable network protocols.
        var args = "/Q /ACTION=Install /FEATURES=SQLEngine /INSTANCENAME=" + name +
            " /SQLSYSADMINACCOUNTS=\"" + account + "\" /IACCEPTSQLSERVERLICENSETERMS /SUPPRESSPRIVACYSTATEMENTNOTICE /TCPENABLED=0 /NPENABLED=0";
        var result = await runner.RunAsync(file, args, Path.GetDirectoryName(file), ct: CancellationToken.None, timeout: TimeSpan.FromMinutes(45));
        if (result.ExitCode is not (0 or 3010))
            throw new IOException("SQL Setup did not report success; exit " + result.ExitCode + ". Inspect SQL Setup logs and registered services. No automatic retry.");
        var registration = ReadRegistrations().SingleOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (registration is null || !registration.Edition.Contains("Express", StringComparison.OrdinalIgnoreCase) ||
            !registration.Version.StartsWith(major.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".", StringComparison.Ordinal))
            throw new IOException("Setup completed but the expected Express version/instance was not verified. Inspect Setup logs; no rollback attempted.");
        var state = Scan(CancellationToken.None).SingleOrDefault(x => x.Service == registration.Engine)
            ?? throw new IOException("SQL Engine service is missing after setup.");
        if (result.ExitCode == 3010)
            return new(registration.Endpoint, "Express instance registered; SQL Setup requires a Windows restart. SCM state: " + state.State, false);
        if (state.State != "Running")
            return new(registration.Endpoint, "Express instance registered, but SQL Engine is not Running. SCM state: " + state.State, false);
        return new(registration.Endpoint, "Express registration and Running SCM state verified. Connect explicitly to verify SQL authentication.", true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatusEx(ServiceHandle service, int infoLevel, out ServiceStatusProcess status, uint bufferSize, out uint bytesNeeded);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(ServiceHandle service, uint control, out ServiceStatus status);
    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartService(ServiceHandle service, uint argc, IntPtr argv);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr service);
}
