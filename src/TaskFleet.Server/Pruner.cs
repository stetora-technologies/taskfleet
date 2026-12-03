namespace TaskFleet.Server;

/// <summary>Trims old history once a day so the database does not grow without bound.</summary>
public sealed class Pruner : BackgroundService
{
    private readonly Db _db;
    private readonly ServerSettings _settings;
    private readonly ILogger<Pruner> _log;

    public Pruner(Db db, ServerSettings settings, ILogger<Pruner> log)
    {
        _db = db;
        _settings = settings;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24));
        try
        {
            do
            {
                try
                {
                    _db.Prune(_settings.RetentionDays);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Pruning old history failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
