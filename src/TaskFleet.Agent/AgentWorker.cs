using System.Reflection;
using Microsoft.Extensions.Options;
using TaskFleet.Shared;

namespace TaskFleet.Agent;

/// <summary>
/// The agent's only loop: send the full task list every few minutes, and ship new run events
/// every few seconds. Nothing is buffered on disk. If the server is unreachable the events stay
/// in the Windows log and are picked up from the saved position on the next pass.
/// </summary>
public sealed class AgentWorker : BackgroundService
{
    private const int BatchSize = 500;

    private static readonly string Version =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    private readonly AgentOptions _options;
    private readonly TaskInventory _inventory;
    private readonly EventTailer _tailer;
    private readonly StateStore _state;
    private readonly ServerClient _server;
    private readonly ILogger<AgentWorker> _log;

    public AgentWorker(
        IOptions<AgentOptions> options,
        TaskInventory inventory,
        EventTailer tailer,
        StateStore state,
        ServerClient server,
        ILogger<AgentWorker> log)
    {
        _options = options.Value;
        _inventory = inventory;
        _tailer = tailer;
        _state = state;
        _server = server;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var name = _options.EffectiveServerName;
        _log.LogInformation("TaskFleet agent {Version} reporting as {Server} to {Url}",
            Version, name, _options.ServerUrl);

        var inventoryEvery = TimeSpan.FromSeconds(Math.Max(30, _options.InventoryIntervalSeconds));
        var pollEvery = TimeSpan.FromSeconds(Math.Max(5, _options.EventPollSeconds));
        var nextInventory = DateTime.MinValue;
        var historyEnabled = false;

        while (!stoppingToken.IsCancellationRequested)
        {
            if (DateTime.UtcNow >= nextInventory)
            {
                try
                {
                    historyEnabled = _tailer.EnsureLogEnabled();
                    // Taken before the walk: the observation time of every task in the report.
                    var collectedUtc = DateTime.UtcNow;
                    var (tasks, partial) = _inventory.Collect();
                    await _server.SendInventoryAsync(
                        new InventoryReport(name, Version, DateTime.UtcNow, historyEnabled, tasks, partial, collectedUtc),
                        stoppingToken);
                    nextInventory = DateTime.UtcNow + inventoryEvery;
                    _log.LogDebug("Sent {Count} tasks{Partial}", tasks.Count, partial ? " (partial)" : "");
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Usually the server being unreachable. Events below still get their turn.
                    _log.LogWarning("Inventory pass failed, will retry: {Message}", ex.Message);
                }
            }

            try
            {
                if (historyEnabled) await ShipEventsAsync(name, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogWarning("Event pass failed, will retry: {Message}", ex.Message);
            }

            try
            {
                await Task.Delay(pollEvery, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ShipEventsAsync(string name, CancellationToken ct)
    {
        var position = _tailer.ValidatePosition(_state.LastRecordId);

        while (!ct.IsCancellationRequested)
        {
            var events = _tailer.ReadAfter(position, BatchSize, out var newest);

            if (events.Count > 0)
            {
                // Save the position only after the server has the events. A crash in between
                // re-sends the batch, and the server ignores records it already stored.
                await _server.SendEventsAsync(new EventBatch(name, events), ct);
                _log.LogDebug("Sent {Count} events", events.Count);
            }

            if (newest != _state.LastRecordId) _state.Save(newest);
            if (events.Count < BatchSize) break;
            position = newest;
        }
    }
}
