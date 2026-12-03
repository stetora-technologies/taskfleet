using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.Extensions.Options;
using TaskFleet.Shared;

namespace TaskFleet.Agent;

/// <summary>Reads new records from the Task Scheduler operational log.</summary>
public sealed class EventTailer
{
    public const string LogName = "Microsoft-Windows-TaskScheduler/Operational";

    // On first start, ship the last day of history so the dashboard is not empty.
    private static readonly TimeSpan FirstRunLookback = TimeSpan.FromHours(24);

    // Events we keep beyond the ones that make up runs: registered, updated, deleted, disabled.
    private static readonly HashSet<int> ChangeEvents = [106, 140, 141, 142];

    private static readonly XNamespace Ns = "http://schemas.microsoft.com/win/2004/08/events/event";

    private readonly AgentOptions _options;
    private readonly ILogger<EventTailer> _log;

    public EventTailer(IOptions<AgentOptions> options, ILogger<EventTailer> log)
    {
        _options = options.Value;
        _log = log;
    }

    /// <summary>Returns true if the history log is on, switching it on first when allowed to.</summary>
    public bool EnsureLogEnabled()
    {
        try
        {
            using var config = new EventLogConfiguration(LogName);
            if (config.IsEnabled) return true;
            if (!_options.EnableHistoryLog) return false;

            config.IsEnabled = true;
            config.SaveChanges();
            _log.LogInformation("Switched on task history ({Log})", LogName);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not check or enable {Log}", LogName);
            return false;
        }
    }

    /// <summary>
    /// The record id to resume from. Clearing the log restarts its numbering, which would leave
    /// the saved position ahead of everything; in that case start over from recent events.
    /// </summary>
    public long ValidatePosition(long lastRecordId)
    {
        if (lastRecordId <= 0) return 0;
        try
        {
            var info = EventLogSession.GlobalSession.GetLogInformation(LogName, PathType.LogName);
            var count = info.RecordCount ?? 0;
            var newest = (info.OldestRecordNumber ?? 0) + count - 1;
            if (count == 0 || newest < lastRecordId)
            {
                _log.LogInformation("Task history was cleared; reading from recent events again");
                return 0;
            }
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not read log information");
        }
        return lastRecordId;
    }

    /// <summary>Reads up to <paramref name="max"/> relevant events after the given record id, oldest first.</summary>
    public List<TaskEvent> ReadAfter(long lastRecordId, int max, out long newestRecordSeen)
    {
        // Filter by id range in the query and by exact id in code: the event log limits how many
        // conditions a single query may contain.
        var position = lastRecordId > 0
            ? $"EventRecordID > {lastRecordId}"
            : $"TimeCreated[timediff(@SystemTime) <= {(long)FirstRunLookback.TotalMilliseconds}]";
        var query = new EventLogQuery(LogName, PathType.LogName,
            $"*[System[(EventID >= 100 and EventID <= 332) and {position}]]");

        var events = new List<TaskEvent>();
        newestRecordSeen = lastRecordId;

        using var reader = new EventLogReader(query);
        while (events.Count < max)
        {
            using var record = reader.ReadEvent();
            if (record is null) break;

            if (record.RecordId is long id && id > newestRecordSeen) newestRecordSeen = id;
            if (!RunReducer.AffectsRuns(record.Id) && !ChangeEvents.Contains(record.Id)) continue;

            try
            {
                var parsed = Parse(record);
                if (parsed is not null) events.Add(parsed);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Could not parse event record {RecordId}", record.RecordId);
            }
        }

        return events;
    }

    private TaskEvent? Parse(EventRecord record)
    {
        if (record.RecordId is not long recordId || record.TimeCreated is not DateTime created) return null;

        var data = XElement.Parse(record.ToXml())
            .Descendants(Ns + "Data")
            .Where(d => d.Attribute("Name") is not null)
            .GroupBy(d => d.Attribute("Name")!.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);

        if (!data.TryGetValue("TaskName", out var taskPath) || string.IsNullOrWhiteSpace(taskPath)) return null;

        if (!_options.IncludeMicrosoftTasks &&
            taskPath.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase))
            return null;

        // Task-level events call it InstanceId, action-level events TaskInstanceId.
        var instance = data.GetValueOrDefault("InstanceId") ?? data.GetValueOrDefault("TaskInstanceId");

        return new TaskEvent(
            RecordId: recordId,
            EventId: record.Id,
            TimeUtc: created.ToUniversalTime(),
            TaskPath: taskPath,
            InstanceId: string.IsNullOrWhiteSpace(instance) ? null : instance.Trim('{', '}'),
            ResultCode: ParseCode(data.GetValueOrDefault("ResultCode")),
            ActionName: data.GetValueOrDefault("ActionName"),
            UserContext: data.GetValueOrDefault("UserContext") ?? data.GetValueOrDefault("UserName"));
    }

    // Result codes are logged as unsigned decimals, e.g. 2147942402 for 0x80070002.
    private static int? ParseCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return unchecked((int)value);
        return null;
    }
}
