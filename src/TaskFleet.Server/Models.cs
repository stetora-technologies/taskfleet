using System.Text.Json;
using TaskFleet.Shared;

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

    /// <summary>Grace after a scheduled start before a task with no start recorded is overdue. 0 turns the check off.</summary>
    public int OverdueAfterMinutes { get; set; } = 60;

    /// <summary>Address of the dashboard as people reach it, for links in alerts. Empty means no links.</summary>
    public string PublicUrl { get; set; } = "";

    /// <summary>Alerts are POSTed here as JSON. Empty means no webhook.</summary>
    public string WebhookUrl { get; set; } = "";

    /// <summary>How often alerts are built and sent. The smoke script turns it down; nobody else needs to.</summary>
    public int AlertTickSeconds { get; set; } = 30;

    public EmailSettings Email { get; set; } = new();

    public bool EmailConfigured => !string.IsNullOrWhiteSpace(Email.Host);
    public bool WebhookConfigured => !string.IsNullOrWhiteSpace(WebhookUrl);
}

public sealed class EmailSettings
{
    public string Host { get; set; } = "";
    /// <summary>587 with STARTTLS. 465, implicit TLS, is not supported.</summary>
    public int Port { get; set; } = 587;

    /// <summary>Upgrade the connection with STARTTLS. Off only for a relay on your own network.</summary>
    public bool StartTls { get; set; } = true;

    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "";

    /// <summary>Comma-separated.</summary>
    public string To { get; set; } = "";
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
    string? LastRunNote,
    DateTime? DueUtc);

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

public sealed record AlertRow(long Id, string Kind, string Subject, string Body, string Json);

/// <summary>What an alert is about, before it has a row.</summary>
public sealed record AlertFacts(string Kind, long ServerId, string Server, string? TaskPath, long? IncidentId,
    string? Note, int? ExitCode, DateTime TimeUtc, string? Url)
{
    /// <summary>The webhook payload. `text` carries subject and body for receivers that show one string.</summary>
    public string ToJson(long id, AlertContent content) => JsonSerializer.Serialize(new
    {
        id, kind = Kind, text = content.Subject + "\n" + content.Body, server = Server,
        task = TaskPath is null ? null : AlertText.Name(TaskPath), path = TaskPath,
        note = Note, exitCode = ExitCode, timeUtc = TimeUtc, url = Url,
    });
}
