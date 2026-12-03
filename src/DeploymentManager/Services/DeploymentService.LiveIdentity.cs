using System.Text.Json;
using GenericWeb.DeploymentManager.Models;

namespace GenericWeb.DeploymentManager.Services;

public sealed partial class DeploymentService
{
    private async Task<HealthCheckResult> VerifySpecializedIdentityAsync(DeploymentProfile profile,
        string manifest, string expectedOperation, CancellationToken ct)
    {
        var host = string.IsNullOrWhiteSpace(profile.HostHeader) ? "localhost" : profile.HostHeader;
        var url = new UriBuilder("http", host, profile.HttpPort, "/" + manifest).Uri;
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseDefaultCredentials = true })
            { Timeout = TimeSpan.FromSeconds(15) };
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode) return new(false, "Live operation marker is unavailable.", "LIVE_IDENTITY_UNAVAILABLE", (int)response.StatusCode, url.ToString());
        var text = await response.Content.ReadAsStringAsync(ct);
        if (text.Length > 16 * 1024 * 1024) throw new IOException("Live operation marker is oversized.");
        using var json = JsonDocument.Parse(text);
        var value = json.RootElement.TryGetProperty("ReleaseId", out var recorded) ? recorded : default;
        var matches = value.ValueKind == JsonValueKind.String && value.GetString() == expectedOperation;
        return new(matches, matches ? "Current operation marker verified; full HTTP SHA256 verification was OFF." : "IIS serves another operation marker.",
            matches ? "LIVE_IDENTITY_VERIFIED" : "LIVE_IDENTITY_MISMATCH", (int)response.StatusCode, url.ToString());
    }
}
