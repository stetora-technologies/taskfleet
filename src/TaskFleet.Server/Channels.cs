using System.Net;
using System.Net.Mail;
using System.Text;
using TaskFleet.Shared;

namespace TaskFleet.Server;

/// <summary>Somewhere an alert can be sent. A throw means not delivered; the Alerter retries.</summary>
public interface IAlertChannel
{
    string Name { get; }
    Task SendAsync(AlertRow alert, CancellationToken ct);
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

    public async Task SendAsync(AlertRow alert, CancellationToken ct)
    {
        using var client = new SmtpClient(_settings.Host, _settings.Port) { EnableSsl = _settings.StartTls, Timeout = 15000 };
        if (!string.IsNullOrEmpty(_settings.User))
            client.Credentials = new NetworkCredential(_settings.User, _settings.Password);

        using var message = new MailMessage { From = new MailAddress(_settings.From), Subject = alert.Subject, Body = alert.Body };
        foreach (var to in AlertConfig.Recipients(_settings.To))
            message.To.Add(to);
        await client.SendMailAsync(message, ct);
    }
}

/// <summary>POSTs the alert's JSON. Any 2xx is delivered. A redirect is not followed: a POST comes back as a GET.</summary>
public sealed class WebhookChannel : IAlertChannel
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string _url;

    public WebhookChannel(string url)
    {
        _url = url;
    }

    public string Name => Channels.Webhook;

    public async Task SendAsync(AlertRow alert, CancellationToken ct)
    {
        using var content = new StringContent(alert.Json, Encoding.UTF8, "application/json");
        using var response = await Http.PostAsync(_url, content, ct);
        if (response.IsSuccessStatusCode) return;
        var moved = response.Headers.Location;
        if (moved is { IsAbsoluteUri: false }) moved = new Uri(new Uri(_url), moved);
        var message = moved is null
            ? $"{(int)response.StatusCode} from the webhook"
            : $"{(int)response.StatusCode} from the webhook, redirecting to {moved}; set WebhookUrl to that address";
        // The status rides on the exception: the Alerter gives up on a refusal, never on an outage.
        throw new HttpRequestException(message, null, response.StatusCode);
    }
}
