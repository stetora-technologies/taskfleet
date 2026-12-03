namespace TaskFleet.Server;

public sealed class ServerSettings
{
    /// <summary>Shared secret for agents and the dashboard. Required, at least 16 characters.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Relative paths are resolved against the folder the exe is in.</summary>
    public string DatabasePath { get; set; } = "data/taskfleet.db";

    /// <summary>How long run history is kept.</summary>
    public int RetentionDays { get; set; } = 90;
}

public sealed record ServerInfo(
    long Id,
    string Name,
    string? AgentVersion,
    DateTime? LastSeenUtc,
    bool HistoryEnabled,
    int TaskCount);

public sealed record TaskRow(
    long Id,
    string Server,
    string Path,
    string Name,
    bool Enabled,
    string? State,
    string? RunAs,
    string? Triggers,
    string? Actions,
    DateTime? LastRunUtc,
    int? LastResult,
    string? LastResultText,
    DateTime? NextRunUtc,
    int MissedRuns,
    string Health,
    string? LastRunStatus,
    string? LastRunNote);

public sealed record RunRow(
    DateTime StartedUtc,
    DateTime? FinishedUtc,
    string Status,
    int? ExitCode,
    string? ExitCodeText,
    string? Note);

public sealed record TaskDetail(
    TaskRow Task,
    string? Author,
    string? DefinitionXml,
    List<RunRow> Runs);
