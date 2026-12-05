namespace TaskFleet.Shared;

/// <summary>One unsent delivery of an alert on one channel.</summary>
public sealed record PendingDelivery(long AlertId, string Channel, int Attempts, DateTime? NextTryUtc);

public static class Deliveries
{
    private static readonly TimeSpan[] Backoffs =
    [
        TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10),
    ];

    /// <summary>
    /// The delivery to try now, or null. Always the oldest unsent one: a channel waits on it until
    /// it goes through, so a recovery never arrives before its failure.
    /// </summary>
    public static PendingDelivery? Next(IReadOnlyList<PendingDelivery> unsentOldestFirst, DateTime nowUtc)
    {
        if (unsentOldestFirst.Count == 0) return null;
        var head = unsentOldestFirst[0];
        return head.NextTryUtc is null || head.NextTryUtc <= nowUtc ? head : null;
    }

    /// <summary>The wait after that many failed attempts: 30 s, then 1, 2, 5 and 10 minutes, then every 10.</summary>
    public static TimeSpan Backoff(int attempts) => Backoffs[Math.Clamp(attempts, 1, Backoffs.Length) - 1];

    /// <summary>Attempts before a refused delivery is given up: the first try and every step of the backoff, about 18 minutes.</summary>
    public static int MaxAttempts => Backoffs.Length + 1;

    /// <summary>3xx and 4xx are the receiver refusing this request; 408, 425 and 429 ask for a retry. 5xx is the receiver down.</summary>
    public static bool IsPermanent(int httpStatus) => httpStatus is >= 300 and < 500 and not (408 or 425 or 429);

    /// <summary>Whether to stop trying. A receiver that is down is retried for as long as it takes.</summary>
    public static bool GiveUp(int attempts, bool permanent) => permanent && attempts >= MaxAttempts;
}
