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
    string? DefinitionXml);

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
    bool Partial = false);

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
