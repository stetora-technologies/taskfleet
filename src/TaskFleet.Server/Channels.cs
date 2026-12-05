using System.Net;
using System.Net.Mail;
using System.Text;
using TaskFleet.Shared;

namespace TaskFleet.Server;

/// <summary>
/// Somewhere an alert can be sent. A throw means not delivered; the Alerter retries. A note comes back
/// when it went out with a caveat worth logging.
/// </summary>
public interface IAlertChannel
{
    string Name { get; }
    Task<string?> SendAsync(AlertRow alert, CancellationToken ct);
}

public static class Channels
{
    public const string Email = "email";
    public const string Webhook = "webhook";

    public static IReadOnlyList<IAlertChannel> From(ServerSettings settings)
    {
        var list = new List<IAlertChannel>();
        if (settings.EmailConfigured) list.Add(new EmailChannel(settings.Email));
        if (settings.WebhookConfigured) list.Add(new WebhookChannel(settings.WebhookUrl.Trim()));
        return list;
    }
}

/// <summary>Plain-text mail over SMTP with STARTTLS. System.Net.Mail is enough for a relay; no package.</summary>
public sealed class EmailChannel : IAlertChannel
{
    private readonly EmailSettings _settings;

    public EmailChannel(EmailSettings settings)
    {
        _settings = settings;
    }

    public string Name => Channels.Email;

    public async Task<string?> SendAsync(AlertRow alert, CancellationToken ct)
    {
        using var client = new SmtpClient(_settings.Host, _settings.Port) { EnableSsl = _settings.StartTls, Timeout = 15000 };
        if (!string.IsNullOrEmpty(_settings.User))
            client.Credentials = new NetworkCredential(_settings.User, _settings.Password);

        using var message = new MailMessage { From = new MailAddress(_settings.From), Subject = alert.Subject, Body = alert.Body };
        foreach (var to in AlertConfig.Recipients(_settings.To))
            message.To.Add(to);
        try
        {
            await client.SendMailAsync(message, ct);
            return null;
        }
        catch (SmtpFailedRecipientException ex) when (Rejected(ex).Length < message.To.Count)
        {
            // The relay took the message for the rest. Sent again, they would get the same alert twice.
            return "rejected for " + string.Join(", ", Rejected(ex));
        }
    }

    private static string?[] Rejected(SmtpFailedRecipientException ex) =>
        ex is SmtpFailedRecipientsException many ? many.InnerExceptions.Select(e => e.FailedRecipient).ToArray() : [ex.FailedRecipient];
}

/// <summary>
/// POSTs the alert's JSON. Any 2xx is delivered. A 307 or 308 keeps the method and body, so one hop is
/// followed; the other redirects would turn the POST into a GET and are refused.
/// </summary>
public sealed class WebhookChannel : IAlertChannel
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string _url;

    public WebhookChannel(string url)
    {
        _url = url;
    }

    public string Name => Channels.Webhook;

    public async Task<string?> SendAsync(AlertRow alert, CancellationToken ct)
    {
        var response = await Post(_url, alert.Json, ct);
        // One hop only: a loop would hold the channel.
        if ((int)response.StatusCode is 307 or 308 && Target(response) is { } next)
        {
            response.Dispose();
            response = await Post(next.ToString(), alert.Json, ct);
        }
        using (response)
        {
            if (response.IsSuccessStatusCode) return null;
            var status = (int)response.StatusCode;
            var message = Target(response) is { } moved
                ? status is 301 or 308
                    ? $"{status} from the webhook, moved to {moved}; set WebhookUrl to that address"
                    : $"{status} from the webhook, redirected to {moved}"
                : $"{status} from the webhook";
            // The status rides on the exception: the Alerter gives up on a refusal, never on an outage.
            throw new HttpRequestException(message, null, response.StatusCode);
        }
    }

    private static async Task<HttpResponseMessage> Post(string url, string json, CancellationToken ct)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await Http.PostAsync(url, content, ct);
    }

    private Uri? Target(HttpResponseMessage response) =>
        response.Headers.Location is { } location
            ? location.IsAbsoluteUri ? location : new Uri(response.RequestMessage?.RequestUri ?? new Uri(_url), location)
            : null;
}
