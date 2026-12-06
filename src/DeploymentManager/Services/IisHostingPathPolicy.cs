namespace GenericWeb.DeploymentManager.Services;

// New sites get one dedicated application directory. Shared IIS infrastructure
// and its web-root container are never a Full deployment payload directory.
internal static class IisHostingPathPolicy
{
    internal static string StandardWebRoot()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!Path.IsPathFullyQualified(windows))
            throw new IOException("Cannot determine the Windows system volume.");
        return Path.Combine(Path.GetPathRoot(windows)!, "inetpub", "wwwroot");
    }

    internal static string Suggest(string applicationName) => Suggest(StandardWebRoot(), applicationName);

    internal static string Suggest(string webRoot, string applicationName)
    {
        var name = string.IsNullOrWhiteSpace(applicationName) ? "WebApplication" : applicationName.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');
        // Explicit Windows restrictions also make the pure policy tests portable.
        foreach (var c in "<>:\\\"/|?*~") name = name.Replace(c, '-');
        name = name.Trim().TrimEnd('.', ' ');
        if (name.Length == 0) name = "WebApplication";
        var stem = name.Split('.')[0].TrimEnd(' ');
        if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }.Contains(stem, StringComparer.OrdinalIgnoreCase))
            name = "_" + name;
        if (name.Length > 100) name = name[..100].TrimEnd('.', ' ');
        return Path.Combine(webRoot, name);
    }

    internal static bool IsSharedContainer(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return true;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var volume = Path.GetPathRoot(full)!;
            var inetpub = Path.Combine(volume, "inetpub");
            var webRoot = Path.Combine(inetpub, "wwwroot");
            // Also forbid publishing into IIS administration/log/history/temp
            // trees. Explicitly selected dedicated paths outside inetpub remain supported.
            return string.Equals(full, volume, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full, inetpub, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full, webRoot, StringComparison.OrdinalIgnoreCase) ||
                (DeploymentPathSafety.Contains(inetpub, full) && !DeploymentPathSafety.Contains(webRoot, full));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return true; }
    }

    internal static void RequireDedicatedRoot(string path)
    {
        if (IsSharedContainer(path))
            throw new IOException("IIS_SHARED_ROOT_FORBIDDEN: select a dedicated application folder, e.g. inetpub\\wwwroot\\YourApplication; the shared IIS root and infrastructure folders cannot be deployment targets.");
        DeploymentPathSafety.RequireApplicationDirectory(path);
    }

    internal static bool NeedsNewIdentity(string name) => string.IsNullOrWhiteSpace(name) ||
        new[] { "Default Web Site", "DefaultAppPool", "Classic .NET AppPool", ".NET v4.5", ".NET v4.5 Classic" }
            .Contains(name, StringComparer.OrdinalIgnoreCase);
}
