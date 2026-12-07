namespace TaskFleet.Shared;

/// <summary>
/// A task that should have started and did not. Both rules are pure: the server stores the due
/// time and asks at read time. Confirmed by the agent's own observation, never by the clock here.
/// </summary>
public static class Overdue
{
    /// <summary>
    /// The due time to remember after a report. <paramref name="nextStart"/> is the start the agent
    /// vouches for, <paramref name="observed"/> when its walk began, <paramref name="lastRun"/> Task
    /// Scheduler's own last start, <paramref name="newestStart"/> the newest run row that was a start.
    /// </summary>
    public static DateTime? NextDue(DateTime? due, DateTime? nextStart, DateTime? observed, DateTime? lastRun,
        DateTime? newestStart, bool enabled, bool scheduleChanged, bool recreated)
    {
        // Nothing vouched, nothing owed.
        if (!enabled || nextStart is null || observed is null) return null;
        // A schedule edit starts fresh: a deadline moved between two reports is dropped, not held.
        if (scheduleChanged || recreated || due is null) return nextStart;
        // The start happened; on to the next one.
        if (lastRun >= due || newestStart >= due) return nextStart;
        // Held, behind the observation or still ahead of it. Once a slot passes the scheduler moves
        // the next start on whether or not anything ran, so following it without a run would lose
        // the miss that matters: a walk that began before the start and read the task after it.
        return due;
    }

    /// <summary>Whether the task is overdue now: a report collected after the due time plus the grace still shows no start.</summary>
    public static bool Decide(bool enabled, string? state, DateTime? due, DateTime? observed, TimeSpan? randomDelay,
        TimeSpan grace, DateTime? lastRun, DateTime? newestStart)
    {
        if (!enabled || grace <= TimeSpan.Zero) return false;
        if (string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase)) return false;
        if (due is not DateTime d || observed is not DateTime o || randomDelay is not TimeSpan r) return false;
        if (lastRun >= d || newestStart >= d) return false;
        // Elapsed time, never a sum of dates: a due time at the far end of the calendar would throw,
        // and one bad row must not take the whole task list down. A negative delay is unknown.
        if (o < d || r < TimeSpan.Zero) return false;
        var elapsed = o - d;
        return elapsed >= grace && elapsed - grace >= r;
    }

    /// <summary>The stored random delay, in whole seconds, back to a span. Negative or longer than a year is unknown.</summary>
    public static TimeSpan? Delay(long? seconds) =>
        seconds is >= 0 and <= 366L * 24 * 3600 ? TimeSpan.FromSeconds(seconds.Value) : null;
}
