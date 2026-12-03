using System.Net.Http.Json;
using TaskFleet.Shared;

namespace TaskFleet.Agent;

/// <summary>Sends reports to the TaskFleet server. Base address and API key are set in Program.cs.</summary>
public sealed class ServerClient
{
    private readonly HttpClient _http;

    public ServerClient(HttpClient http) => _http = http;

    public async Task SendInventoryAsync(InventoryReport report, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("api/ingest/inventory", report, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task SendEventsAsync(EventBatch batch, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("api/ingest/events", batch, ct);
        response.EnsureSuccessStatusCode();
    }
}
