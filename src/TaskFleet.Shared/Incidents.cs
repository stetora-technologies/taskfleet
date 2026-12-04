namespace TaskFleet.Shared;

public enum IncidentChange { None, Open, Close }

/// <summary>
/// Decides whether a run's new status opens or closes the task's incident. Pure, so the rules can
/// be checked without a database; the server stores the result.
/// </summary>
public static class Incidents
{
    /// <param name="previousStatus">The run's status before this event, or null for a new run.</param>
    /// <param name="status">The run's status after it.</param>
    /// <param name="runStartedUtc">When the run started.</param>
    /// <param name="openSinceUtc">Start of the task's open incident, or null when there is none.</param>
    /// <param name="lastSuccessUtc">Start of the task's most recent successful run, or null. The server reads it
    /// from the runs, not the incidents, so a success that closed nothing still makes an older failure stale.</param>
    /// <param name="lastProblemUtc">Start of the task's most recent failed, stopped, timed out or missed run,
    /// or null. A success older than that is not a recovery: the newest run is what the dashboard shows.</param>
    public static IncidentChange Decide(string? previousStatus, string status, DateTime runStartedUtc,
        DateTime? openSinceUtc, DateTime? lastSuccessUtc, DateTime? lastProblemUtc)
    {
        if (status == previousStatus) return IncidentChange.None;

        if (RunStatus.IsProblem(status) && !RunStatus.IsProblem(previousStatus))
        {
            if (openSinceUtc is not null) return IncidentChange.None;
            // Older than the newest success: a late arrival, not a new failure.
            if (lastSuccessUtc is DateTime success && runStartedUtc < success) return IncidentChange.None;
            return IncidentChange.Open;
        }

        if (status == RunStatus.Success && openSinceUtc is DateTime since && since < runStartedUtc)
        {
            // Instances allowed to overlap: an older run can finish well after a newer one failed.
            if (lastProblemUtc is DateTime problem && runStartedUtc < problem) return IncidentChange.None;
            return IncidentChange.Close;
        }

        return IncidentChange.None;
    }
}
