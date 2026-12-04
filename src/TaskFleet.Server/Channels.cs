using System.Text;

namespace TaskFleet.Server;

/// <summary>Somewhere an alert can be sent. A throw means not delivered; the Alerter retries.</summary>
public interface IAlertChannel
{
    string Name { get; }
    Task SendAsync(AlertRow alert, CancellationToken ct);
}

public static class Channels
{
    public const string Webhook = "webhook";

    public static IReadOnlyList<IAlertChannel> From(ServerSettings settings)
    {
        var list = new List<IAlertChannel>();
        if (settings.WebhookConfigured) list.Add(new WebhookChannel(settings.WebhookUrl));
        return list;
    }
}

/// <summary>POSTs the alert's JSON. Any 2xx is delivered.</summary>
public sealed class WebhookChannel : IAlertChannel
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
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
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{(int)response.StatusCode} from the webhook");
    }
}
