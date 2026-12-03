using System.Net.Http;
using System.Net;
using System.Net.NetworkInformation;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public static class IisEndpoint
{
    internal static string BindingIp(DeploymentProfile profile)
    {
        if (profile.IisBindingIp is "" or "*") return "*";
        if (!IPAddress.TryParse(profile.IisBindingIp.Trim('[', ']'), out var ip))
            throw new InvalidDataException("Enter a literal binding IP address or * for all addresses.");
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
    }

    internal static void Validate(DeploymentProfile profile)
    {
        _ = BindingIp(profile);
        if (profile.IisSiteSelection is not ("By name" or "Existing" or "New"))
            throw new InvalidDataException("Unknown IIS site selection.");
        if (profile.IisAuthenticationMode is not ("Preserve" or "Anonymous" or "Windows"))
            throw new InvalidDataException("Unknown IIS authentication mode.");
    }

    public static string DisplayHost(DeploymentProfile profile)
    {
        if (!string.IsNullOrWhiteSpace(profile.HostHeader)) return profile.HostHeader;
        if (profile.IisBindingIp is "" or "*") return "localhost";
        var address = profile.IisBindingIp.Trim('[', ']');
        return address.Contains(':') ? $"[{address}]" : address;
    }

    public static string LocalHost(DeploymentProfile profile)
    {
        var address = BindingIp(profile);
        if (address == "*") return "127.0.0.1";
        var ip = IPAddress.Parse(address.Trim('[', ']'));
        if (!IPAddress.IsLoopback(ip) && !NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
            adapter.GetIPProperties().UnicastAddresses.Any(entry => entry.Address.Equals(ip))))
            throw new IOException("The selected IIS binding address is not local.");
        return address;
    }

    public static HttpClient LocalClient(DeploymentProfile profile, TimeSpan timeout, bool preserveWindowsCredentials = false)
    {
        _ = LocalHost(profile);
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false,
            UseDefaultCredentials = profile.IisAuthenticationMode == "Windows" || (preserveWindowsCredentials && profile.IisAuthenticationMode == "Preserve"), AutomaticDecompression = DecompressionMethods.None }) { Timeout = timeout };
        if (!string.IsNullOrWhiteSpace(profile.HostHeader)) client.DefaultRequestHeaders.Host = profile.HostHeader;
        return client;
    }
}
