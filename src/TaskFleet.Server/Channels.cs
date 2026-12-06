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
/// followed, never from https down to http; the other redirects would turn the POST into a GET and are refused.
/// </summary>
public sealed class WebhookChannel : IAlertChannel
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly Uri _url;

    public WebhookChannel(string url)
    {
        _url = new Uri(url);
    }

    public string Name => Channels.Webhook;

    public async Task<string?> SendAsync(AlertRow alert, CancellationToken ct)
    {
        var url = _url;
        var response = await Post(url, alert.Json, ct);
        // One hop only: a loop would hold the channel.
        if ((int)response.StatusCode is 307 or 308 && Target(response, url) is { } next && Deliveries.MayFollow(url, next))
        {
            response.Dispose();
            url = next;
            response = await Post(url, alert.Json, ct);
        }
        using (response)
        {
            if (response.IsSuccessStatusCode) return null;
            // The status rides on the exception: the Alerter gives up on a refusal, never on an outage.
            var message = Deliveries.Refusal((int)response.StatusCode, url, Target(response, url));
            throw new HttpRequestException(message, null, response.StatusCode);
        }
    }

    private static async Task<HttpResponseMessage> Post(Uri url, string json, CancellationToken ct)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await Http.PostAsync(url, content, ct);
    }

    private static Uri? Target(HttpResponseMessage response, Uri from) =>
        response.Headers.Location is { } location
            ? location.IsAbsoluteUri ? location : new Uri(response.RequestMessage?.RequestUri ?? from, location)
            : null;
}
