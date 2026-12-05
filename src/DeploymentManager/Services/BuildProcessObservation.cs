using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GenericWeb.DeploymentManager.Services;

// Read-only Windows Toolhelp snapshot. No WMI process, no command lines,
// no process termination. A sample can miss short-lived children.
internal static class BuildProcessObservation
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public UIntPtr DefaultHeap;
        public uint ModuleId, Threads, ParentId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Exe;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    internal static string Describe(int rootPid)
    {
        if (!OperatingSystem.IsWindows()) return "Descendant observation is Windows-only.";
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) return "Process snapshot unavailable.";
        var entries = new List<(uint Id, uint Parent, string Name)>();
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>(), Exe = "" };
            if (!Process32FirstW(snapshot, ref entry)) return "Process snapshot unavailable.";
            do { entries.Add((entry.Id, entry.ParentId, entry.Exe)); }
            while (Process32NextW(snapshot, ref entry));
        }
        finally { CloseHandle(snapshot); }

        var root = (uint)rootPid;
        var seen = new HashSet<uint> { root };
        var children = new List<(uint Id, uint Parent, string Name)>();
        var queue = new Queue<uint>();
        queue.Enqueue(root);
        while (queue.TryDequeue(out var parent))
        {
            foreach (var child in entries.Where(x => x.Parent == parent))
            {
                if (!seen.Add(child.Id)) continue;
                children.Add(child);
                queue.Enqueue(child.Id);
            }
        }
        if (children.Count == 0) return $"dotnet PID={rootPid}; no descendants observed in this sample (reused workers may be outside tree).";
        var details = new List<string>();
        foreach (var child in children.Take(24))
        {
            var detail = $"{child.Name} PID={child.Id} parent={child.Parent}";
            try
            {
                using var p = Process.GetProcessById((int)child.Id);
                detail += $" age={Math.Max(0, (DateTime.Now - p.StartTime).TotalSeconds):0}s cpu={p.TotalProcessorTime.TotalSeconds:0.0}s";
            }
            catch { detail += " metrics unavailable"; }
            details.Add(detail);
        }
        if (children.Count > 24) details.Add($"{children.Count - 24} more");
        return $"Observed {children.Count} descendant(s); sampled, not exhaustive: " + string.Join(" | ", details);
    }
}
