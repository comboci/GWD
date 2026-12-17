using Microsoft.Win32;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text.Json;

namespace GenericWeb.DeploymentManager.Services;

public sealed class EmailNotificationSettings
{
    public bool Enabled { get; set; }
    public bool OnSuccess { get; set; } = true;
    public bool OnFailure { get; set; } = true;
    public bool OnCancellation { get; set; } = true;
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string Sender { get; set; } = "";
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public string Recipient { get; set; } = "";

    public bool ShouldNotify(string result) => Enabled && (result switch
    {
        "Successful" => OnSuccess,
        "Failed" or "RecoveryFailed" => OnFailure,
        "Cancelled" => OnCancellation,
        _ => false
    });
}

public static class EmailNotificationService
{
    // Store the complete configuration encrypted in HKCU, outside project
    // profiles, shared settings.json, and diagnostic ZIP source directories.
    private const string RegistryPath = @"Software\NSP\DeploymentManager";
    private const string RegistryValue = "EmailNotificationsProtected";

    public static EmailNotificationSettings Load()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: false);
        if (key?.GetValue(RegistryValue) is not string value || string.IsNullOrEmpty(value)) return new();
        var plain = ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<EmailNotificationSettings>(plain) ?? new(); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static void Save(EmailNotificationSettings settings)
    {
        if (settings.Enabled) Validate(settings);
        var plain = JsonSerializer.SerializeToUtf8Bytes(settings);
        try
        {
            var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            using var key = Registry.CurrentUser.CreateSubKey(RegistryPath, writable: true);
            if (key is null) throw new InvalidOperationException("Windows credential store unavailable.");
            key.SetValue(RegistryValue, Convert.ToBase64String(encrypted), RegistryValueKind.String);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public static void Validate(EmailNotificationSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Host) || Uri.CheckHostName(settings.Host) == UriHostNameType.Unknown)
            throw new ArgumentException("Enter a valid SMTP hostname.");
        if (settings.Port is < 1 or > 65535 || settings.Port == 465)
            throw new ArgumentException("Use a STARTTLS SMTP port (normally 587); implicit TLS port 465 is not supported.");
        if (!MailAddress.TryCreate(settings.Sender, out _) || !MailAddress.TryCreate(settings.Recipient, out _))
            throw new ArgumentException("Enter a valid sender and recipient email address.");
        if (string.IsNullOrWhiteSpace(settings.Password))
            throw new ArgumentException("Enter the SMTP password or app password.");
    }

    public static string SingleLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ');

    // SmtpClient wraps transport/TLS failures in SmtpException(GeneralFailure).
    // Only typed exceptions and numeric SMTP replies are considered; raw
    // exception/reply strings can contain credentials and recipient addresses.
    public static string FailureCategory(Exception error)
    {
        var generalSmtp = false;
        var io = false;
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case TimeoutException: return "SMTP_TIMEOUT";
                case OperationCanceledException: return "TIMEOUT_OR_CANCELLED";
                case System.Security.Authentication.AuthenticationException: return "TLS_ERROR";
                case System.Net.Sockets.SocketException socket:
                    return socket.SocketErrorCode switch
                    {
                        System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData or
                        System.Net.Sockets.SocketError.TryAgain or System.Net.Sockets.SocketError.NoRecovery => "SMTP_DNS_ERROR",
                        System.Net.Sockets.SocketError.ConnectionReset => "SMTP_CONNECTION_RESET",
                        System.Net.Sockets.SocketError.ConnectionAborted => "SMTP_CONNECTION_ABORTED",
                        System.Net.Sockets.SocketError.ConnectionRefused => "SMTP_CONNECTION_REFUSED",
                        System.Net.Sockets.SocketError.TimedOut => "SMTP_TIMEOUT",
                        System.Net.Sockets.SocketError.NetworkUnreachable or System.Net.Sockets.SocketError.HostUnreachable => "SMTP_NETWORK_UNREACHABLE",
                        _ => "SMTP_NETWORK_ERROR"
                    };
                case SmtpException smtp:
                    var status = (int)smtp.StatusCode;
                    if (status is 530 or 534 or 535 or 538) return "SMTP_AUTH_OR_SECURITY_" + status.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (status == 454) return "SMTP_TEMPORARY_SECURITY_UNAVAILABLE";
                    if (smtp is SmtpFailedRecipientException && status >= 400) return "SMTP_RECIPIENT_REJECTED";
                    if (smtp.StatusCode != SmtpStatusCode.GeneralFailure)
                        return "SMTP_STATUS_" + status.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    generalSmtp = true;
                    break;
                case CryptographicException or FormatException or JsonException:
                    if (!generalSmtp) return "PROTECTED_SETTINGS_UNREADABLE";
                    break;
                case ArgumentException:
                    if (!generalSmtp) return "INVALID_SETTINGS";
                    break;
                case UnauthorizedAccessException:
                    if (!generalSmtp) return "SETTINGS_ACCESS_DENIED";
                    break;
                case IOException: io = true; break;
            }
        }
        return generalSmtp ? (io ? "SMTP_TRANSPORT_IO_ERROR" : "SMTP_TRANSPORT_UNCLASSIFIED") :
            io ? "IO_ERROR" : "UNCLASSIFIED_ERROR";
    }

    public static string FailureAdvice(string category) => category switch
    {
        "SMTP_TRANSPORT_IO_ERROR" or "SMTP_CONNECTION_RESET" or "SMTP_CONNECTION_ABORTED" =>
            "SMTP transport interrupted. Delivery uncertain; check relay logs before resending. Verify STARTTLS port (usually 587, not implicit TLS 465) and run Test Email from this host.",
        "SMTP_DNS_ERROR" => "Check SMTP hostname and DNS on this computer.",
        "SMTP_CONNECTION_REFUSED" or "SMTP_NETWORK_UNREACHABLE" or "SMTP_NETWORK_ERROR" =>
            "Check outbound network/firewall access and the configured STARTTLS port.",
        "SMTP_TIMEOUT" or "TIMEOUT_OR_CANCELLED" => "Check SMTP reachability and server response time; delivery is uncertain. No automatic resend.",
        "TLS_ERROR" => "Check STARTTLS support, certificate trust and the Windows clock. TLS validation remains required.",
        "SMTP_AUTH_OR_SECURITY_530" or "SMTP_AUTH_OR_SECURITY_534" or "SMTP_AUTH_OR_SECURITY_535" or "SMTP_AUTH_OR_SECURITY_538" =>
            "Check SMTP login, app password and provider security/SMTP AUTH requirements.",
        "SMTP_TEMPORARY_SECURITY_UNAVAILABLE" => "SMTP server reported a temporary security failure; check STARTTLS/authentication availability.",
        "SMTP_RECIPIENT_REJECTED" => "The SMTP server rejected a recipient. Check recipient address and relay policy.",
        "PROTECTED_SETTINGS_UNREADABLE" or "SETTINGS_ACCESS_DENIED" => "Review and re-save protected email settings under the current Windows user.",
        "INVALID_SETTINGS" => "Review the SMTP hostname, STARTTLS port and sender/recipient credentials.",
        _ => "Run Test Email in Email Notifications. Review provider SMTP policy and network; exact cause is not established."
    };

    public static async Task SendAsync(EmailNotificationSettings settings, string subject, string body)
    {
        Validate(settings);
        using var mail = new MailMessage(settings.Sender, settings.Recipient, SingleLine(subject), body);
        using var client = new SmtpClient(settings.Host, settings.Port)
        {
            DeliveryMethod = SmtpDeliveryMethod.Network,
            EnableSsl = true, // STARTTLS required; no insecure fallback
            UseDefaultCredentials = false,
            Credentials = new NetworkCredential(
                string.IsNullOrWhiteSpace(settings.UserName) ? new MailAddress(settings.Sender).Address : settings.UserName,
                settings.Password)
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await client.SendMailAsync(mail, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested)
        { throw new TimeoutException("SMTP delivery acknowledgement timed out; delivery is uncertain.", ex); }
    }
}
