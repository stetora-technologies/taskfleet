namespace TaskFleet.Server;

public sealed class ServerSettings
{
    /// <summary>Key agents send. At least 16 characters.</summary>
    public string IngestKey { get; set; } = "";

    /// <summary>Key people type into the dashboard. At least 16 characters.</summary>
    public string DashboardKey { get; set; } = "";

    /// <summary>The single key from v0.1. Still accepted for both roles so old installs keep working.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Relative paths are resolved against the folder the exe is in.</summary>
    public string DatabasePath { get; set; } = "data/taskfleet.db";

    /// <summary>How long run history is kept.</summary>
    public int RetentionDays { get; set; } = 90;

    /// <summary>An agent silent for longer than this is quiet. Keep it above the agents' inventory interval.</summary>
    public int QuietAfterMinutes { get; set; } = 15;
}

public sealed record ServerInfo(
    long Id,
    string Name,
    string? AgentVersion,
    DateTime? LastSeenUtc,
    bool HistoryEnabled,
    int TaskCount,
    bool Quiet);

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
