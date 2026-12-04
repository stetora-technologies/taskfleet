using TaskFleet.Shared;

namespace TaskFleet.Server;

/// <summary>Turns incidents and agent silence into alerts and sends them, oldest first per channel.</summary>
public sealed class Alerter : BackgroundService
{
    private readonly Db _db;
    private readonly ServerSettings _settings;
    private readonly IReadOnlyList<IAlertChannel> _channels;
    private readonly ILogger<Alerter> _log;

    public Alerter(Db db, ServerSettings settings, IReadOnlyList<IAlertChannel> channels, ILogger<Alerter> log)
    {
        _db = db;
        _settings = settings;
        _channels = channels;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Nothing configured: incidents are still recorded, nobody is told.
        if (_channels.Count == 0) return;

        var quietAfter = TimeSpan.FromMinutes(Math.Max(1, _settings.QuietAfterMinutes));
        var names = _channels.Select(c => c.Name).ToArray();
        var initialised = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, _settings.AlertTickSeconds)));
        try
        {
            do
            {
                try
                {
                    // Nothing goes out until the first-start pass has run: it is what keeps old news quiet.
                    if (!initialised)
                    {
                        if (_db.InitializeAlerts(quietAfter) is { } noted)
                            _log.LogInformation("Alerting is on. {Failing} already failing tasks and {Quiet} quiet agents noted without an alert",
                                noted.Failing, noted.Quiet);
                        initialised = true;
                    }
                    foreach (var subject in _db.MaterializeAlerts(names, _settings.PublicUrl, quietAfter))
                        _log.LogInformation("Alert: {Subject}", subject);
                    await DeliverAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Alert pass failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task DeliverAsync(CancellationToken ct)
    {
        foreach (var channel in _channels)
        {
            // Oldest first, and a failure holds the channel until its retry time, so order is kept.
            while (Deliveries.Next(_db.PendingDeliveries(channel.Name), DateTime.UtcNow) is { } next)
            {
                var alert = _db.GetAlert(next.AlertId);
                if (alert is null)
                {
                    _db.MarkSent(next.AlertId, channel.Name);
                    continue;
                }
                try
                {
                    await channel.SendAsync(alert, ct);
                    _db.MarkSent(next.AlertId, channel.Name);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var attempts = next.Attempts + 1;
                    _db.MarkFailed(next.AlertId, channel.Name, ex.Message, DateTime.UtcNow + Deliveries.Backoff(attempts));
                    _log.LogWarning("{Channel}: alert {Id} not delivered, attempt {Attempts}: {Error}", channel.Name, next.AlertId, attempts, ex.Message);
                    break;
                }
            }
        }
    }
}
