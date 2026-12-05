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
        var quietAfter = TimeSpan.FromMinutes(Math.Max(1, _settings.QuietAfterMinutes));
        var names = _channels.Select(c => c.Name).ToArray();
        var started = DateTime.UtcNow;
        var initialised = false;
        var swept = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, _settings.AlertTickSeconds)));
        try
        {
            do
            {
                try
                {
                    // A channel taken out of the settings leaves its queue behind; sent the day it came
                    // back, that queue would be old news. Once per start, with or without channels.
                    if (!swept)
                    {
                        var dropped = _db.DropUnsent(names);
                        if (dropped > 0) _log.LogWarning("Dropped {Dropped} unsent deliveries for channels no longer configured", dropped);
                        swept = true;
                    }

                    // Nothing configured: incidents are still recorded, and what they queue is dropped
                    // as it comes, so switching a channel on later announces nothing from before.
                    if (_channels.Count == 0)
                    {
                        _db.DiscardQueued();
                        continue;
                    }

                    // Nothing goes out until the first-start pass has run: it is what keeps old news quiet.
                    if (!initialised)
                    {
                        if (_db.InitializeAlerts() is { } failing)
                            _log.LogInformation("Alerting is on. {Failing} already failing tasks noted without an alert", failing);
                        initialised = true;
                    }
                    // Silence counts from this process's start as well as from the agent's last report,
                    // so a server outage does not flag every agent quiet the moment the server is back.
                    var now = DateTime.UtcNow;
                    DateTime? quietCutoff = now - started >= quietAfter ? now - quietAfter : null;
                    foreach (var subject in _db.MaterializeAlerts(names, _settings.PublicUrl, quietCutoff))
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
                    var note = await channel.SendAsync(alert, ct);
                    _db.MarkSent(next.AlertId, channel.Name);
                    if (note is not null) _log.LogWarning("{Channel}: alert {Id} sent, {Note}", channel.Name, next.AlertId, note);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var attempts = next.Attempts + 1;
                    // A 3xx or 4xx is the receiver refusing this request; the same request again changes
                    // nothing. An outage (5xx, timeout, no connection) carries no status and is retried for good.
                    var refused = ex is HttpRequestException { StatusCode: { } code } && Deliveries.IsPermanent((int)code);
                    if (Deliveries.GiveUp(attempts, refused))
                    {
                        _db.DropDelivery(next.AlertId, channel.Name);
                        _log.LogWarning("{Channel}: alert {Id} given up after {Attempts} attempts: {Error}", channel.Name, next.AlertId, attempts, ex.Message);
                        continue;
                    }
                    _db.MarkFailed(next.AlertId, channel.Name, ex.Message, DateTime.UtcNow + Deliveries.Backoff(attempts));
                    _log.LogWarning("{Channel}: alert {Id} not delivered, attempt {Attempts}: {Error}", channel.Name, next.AlertId, attempts, ex.Message);
                    break;
                }
            }
        }
    }
}
