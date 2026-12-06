using System.Net.Mail;

namespace TaskFleet.Shared;

/// <summary>
/// What is wrong with the alert settings, or null. Checked before the server starts and before a test
/// alert goes out. A null, which appsettings.json can hold where the model has "", counts as empty.
/// </summary>
public static class AlertConfig
{
    public static string? Problem(string? webhookUrl, string? host, int port, string? from, string? to)
    {
        if (!string.IsNullOrWhiteSpace(webhookUrl)
            && !(Uri.TryCreate(webhookUrl.Trim(), UriKind.Absolute, out var url) && url.Scheme is "http" or "https"))
            return "TaskFleet:WebhookUrl must be an http or https address.";
        if (string.IsNullOrWhiteSpace(host)) return null;

        if (port is < 1 or > 65535) return "TaskFleet:Email:Port must be between 1 and 65535.";
        // SmtpClient does STARTTLS only. 465 expects TLS before the first byte and fails at connect, slowly.
        if (port == 465) return "TaskFleet:Email:Port 465 is implicit TLS, which the server does not do. Use 587 with StartTls.";
        if (!IsOneAddress(from ?? "")) return "TaskFleet:Email:From must be one email address.";
        var recipients = Recipients(to);
        if (recipients.Length == 0 || !recipients.All(IsOneAddress))
            return "TaskFleet:Email:To must be one or more email addresses, comma-separated.";
        return null;
    }

    /// <summary>The To setting split up: comma-separated, blanks dropped.</summary>
    public static string[] Recipients(string? to) =>
        (to ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // "a@x.test b@y.test" parses as a display name and an address: two addresses missing their comma.
    private static bool IsOneAddress(string entry) =>
        MailAddress.TryCreate(entry.Trim(), out var address) && !(address.DisplayName.Contains('@') && !entry.TrimEnd().EndsWith('>'));
}
