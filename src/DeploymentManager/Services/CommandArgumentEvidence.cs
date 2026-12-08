using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GenericWeb.DeploymentManager.Services;

// Diagnostic projection only. Never pass this representation to ProcessStartInfo.
// Omit the full tail to avoid leaking quoted, malformed or extra encoded payloads.
internal static class CommandArgumentEvidence
{
    internal static string ForDiagnostics(string executable, string arguments)
    {
        var tool = Path.GetFileNameWithoutExtension(executable);
        if (!tool.Equals("powershell", StringComparison.OrdinalIgnoreCase) &&
            !tool.Equals("pwsh", StringComparison.OrdinalIgnoreCase)) return arguments;
        var flag = Regex.Match(arguments, @"(?<!\S)-(?:EncodedCommand|enc|ec|e)(?=\s|:|=|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!flag.Success) return arguments;
        var end = flag.Index + flag.Length;
        var tail = arguments[end..].TrimStart(' ', '\t', ':', '=');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tail))).ToLowerInvariant();
        return arguments[..end] + " [encoded argument tail omitted; chars=" +
            tail.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "; sha256=" + hash + "]";
    }
}
