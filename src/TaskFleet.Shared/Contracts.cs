namespace TaskFleet.Shared;

// Wire format between agent and server. Both sides use System.Text.Json web defaults (camelCase).

/// <summary>One scheduled task as it exists on a server right now.</summary>
public sealed record TaskSnapshot(
    string Path,
    string Name,
    bool Enabled,
    string State,
    string? RunAs,
    string? Author,
    string? Actions,
    string? Triggers,
    DateTime? LastRunUtc,
    int? LastResult,
    DateTime? NextRunUtc,
    int MissedRuns,
    string? DefinitionXml,
    /// <summary>
    /// Task Scheduler's next run time, sent only when the agent vouches for it: the definition was
    /// readable, every trigger is enabled (Windows lets a disabled one shape this value) and one trigger
    /// is time-based. Null is unknown, and unknown is never overdue. v0.4; older agents send nothing.
    /// </summary>
    DateTime? NextStartUtc = null,
    /// <summary>The largest random delay among the time-based triggers; zero when none has one; null when unknown.</summary>
    TimeSpan? RandomDelay = null,
    /// <summary>A short hash of the Triggers element of the task XML: changes when the schedule does, not otherwise.</summary>
    string? ScheduleKey = null);

/// <summary>
/// Full list of tasks on one server. Sent every few minutes; the server treats it as the truth,
/// unless the agent says it is partial because part of the task tree could not be read.
/// </summary>
public sealed record InventoryReport(
    string Server,
    string AgentVersion,
    DateTime SentUtc,
    bool HistoryLogEnabled,
    List<TaskSnapshot> Tasks,
    bool Partial = false,
    /// <summary>When the walk began: the observation time of every task in the report. v0.4.</summary>
    DateTime? CollectedUtc = null);

/// <summary>One record from the Microsoft-Windows-TaskScheduler/Operational event log.</summary>
public sealed record TaskEvent(
    long RecordId,
    int EventId,
    DateTime TimeUtc,
    string TaskPath,
    string? InstanceId,
    int? ResultCode,
    string? ActionName,
    string? UserContext);

public sealed record EventBatch(string Server, List<TaskEvent> Events);

public static class Wire
{
    public const string ApiKeyHeader = "X-Api-Key";
}
