namespace TaskFleet.Shared;

public static class AlertKind
{
    public const string TaskFailing = "task_failing";
    public const string TaskRecovered = "task_recovered";
    public const string AgentQuiet = "agent_quiet";
    public const string AgentBack = "agent_back";
}

public sealed record AlertContent(string Subject, string Body);

/// <summary>The words in an alert. Pure, so the test program can pin them.</summary>
public static class AlertText
{
    public static AlertContent TaskFailing(string server, string taskPath, DateTime atUtc, string? note, string? link) =>
        new($"[TaskFleet] Failing: {Name(taskPath)} on {server}",
            Lines($"{taskPath} on {server} failed at {Stamp(atUtc)}.", note, link));

    public static AlertContent TaskRecovered(string server, string taskPath, DateTime atUtc, DateTime failingSinceUtc, string? link) =>
        new($"[TaskFleet] Recovered: {Name(taskPath)} on {server}",
            Lines($"{taskPath} on {server} succeeded at {Stamp(atUtc)}, after failing since {Since(failingSinceUtc, atUtc)}.", link));

    public static AlertContent AgentQuiet(string server, DateTime lastSeenUtc, DateTime nowUtc) =>
        new($"[TaskFleet] Agent quiet: {server}",
            $"No report from the agent on {server} since {Stamp(lastSeenUtc)} ({ScheduleText.Elapsed(nowUtc - lastSeenUtc)}).");

    public static AlertContent AgentBack(string server, DateTime quietSinceUtc, DateTime nowUtc) =>
        new($"[TaskFleet] Agent back: {server}",
            $"The agent on {server} is reporting again after {ScheduleText.Elapsed(nowUtc - quietSinceUtc)}.");

    /// <summary>The last segment of a task path.</summary>
    public static string Name(string taskPath) => taskPath[(taskPath.LastIndexOf('\\') + 1)..];

    private static string Stamp(DateTime utc) => ScheduleText.Stamp(utc) + " UTC";

    // The same day as the recovery reads better as a time of day.
    private static string Since(DateTime since, DateTime at) =>
        since.Date == at.Date ? ScheduleText.Clock(since) + " UTC" : Stamp(since);

    private static string Lines(params string?[] parts) =>
        string.Join('\n', parts.Where(p => !string.IsNullOrWhiteSpace(p)));
}
