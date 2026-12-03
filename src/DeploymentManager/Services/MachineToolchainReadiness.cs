using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

// Advisory machine inventory, not authorization to skip restore/build or to
// reuse a previous release. Lifetime is the EnvironmentService session.
internal sealed class MachineToolchainReadiness
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Task<PrerequisiteState>> _checks = new(StringComparer.Ordinal);

    internal void Clear() { lock (_gate) _checks.Clear(); }

    internal async Task<PrerequisiteState> ReadAsync(string? key, Func<Task<PrerequisiteState>> probe)
    {
        if (key is null) return await probe(); // unknown executable: no cache
        Task<PrerequisiteState> task;
        lock (_gate)
        {
            if (!_checks.TryGetValue(key, out var existing))
            {
                if (_checks.Count >= 32) _checks.Clear();
                task = Task.Run(probe);
                _checks.Add(key, task);
            }
            else task = existing;
        }
        try
        {
            var result = await task;
            if (!result.Installed) Forget();
            return result;
        }
        catch { Forget(); throw; }
        void Forget()
        {
            lock (_gate)
                if (_checks.TryGetValue(key, out var current) && ReferenceEquals(current, task))
                    _checks.Remove(key);
        }
    }

    private static string? FileStamp(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        var file = new FileInfo(path);
        return file.Exists ? file.FullName + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks : null;
    }

    internal static string? SdkKey(string executable, int major)
    {
        try
        {
            var stamp = FileStamp(executable);
            if (stamp is null) return null;
            var sdkRoot = Path.Combine(Path.GetDirectoryName(executable)!, "sdk");
            if (!Directory.Exists(sdkRoot)) return null;
            var folders = Directory.EnumerateDirectories(sdkRoot).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .Select(x => Path.GetFileName(x) + ":" + Directory.GetLastWriteTimeUtc(x).Ticks);
            return "sdk|" + major + "|" + stamp + "|" + string.Join(";", folders) + "|" +
                Environment.GetEnvironmentVariable("DOTNET_ROOT") + "|" + Environment.GetEnvironmentVariable("DOTNET_ROOT_X64") + "|" +
                Environment.GetEnvironmentVariable("PATH");
        }
        catch (Exception) { return null; }
    }

    internal static string? NodeKey(string node, string npm)
    {
        try
        {
            var nodeStamp = FileStamp(node);
            var npmStamp = FileStamp(npm);
            if (nodeStamp is null || npmStamp is null) return null;
            var root = Path.GetDirectoryName(npm)!;
            var cli = FileStamp(Path.Combine(root, "node_modules", "npm", "bin", "npm-cli.js"));
            var package = FileStamp(Path.Combine(root, "node_modules", "npm", "package.json"));
            if (cli is null || package is null) return null;
            var npmNode = FileStamp(Path.Combine(root, "node.exe")) ?? nodeStamp;
            return "node|" + nodeStamp + "|" + npmStamp + "|" + cli + "|" + package + "|" + npmNode + "|" +
                Environment.GetEnvironmentVariable("PATH") + "|" + Environment.GetEnvironmentVariable("NODE_OPTIONS");
        }
        catch (Exception) { return null; }
    }
}
