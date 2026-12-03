using System.Globalization;
using System.Xml.Linq;

namespace TaskFleet.Shared;

/// <summary>
/// Turns one record of the Task Scheduler operational log into a TaskEvent. Lives here rather than
/// in the agent so the checks in tests/ can feed it real XML without Windows.
/// </summary>
public static class EventXml
{
    public static readonly XNamespace Ns = "http://schemas.microsoft.com/win/2004/08/events/event";

    private const string NoActivity = "00000000-0000-0000-0000-000000000000";

    public static TaskEvent? ToTaskEvent(XElement eventXml, bool includeMicrosoft)
    {
        var system = eventXml.Element(Ns + "System");
        if (system is null) return null;
        if (!long.TryParse(system.Element(Ns + "EventRecordID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var recordId)) return null;
        if (!int.TryParse(system.Element(Ns + "EventID")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventId)) return null;
        if (!DateTime.TryParse(system.Element(Ns + "TimeCreated")?.Attribute("SystemTime")?.Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var created)) return null;

        var data = eventXml
            .Descendants(Ns + "Data")
            .Where(d => d.Attribute("Name") is not null)
            .GroupBy(d => d.Attribute("Name")!.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.OrdinalIgnoreCase);

        // 104 has no TaskName: the field called UserName holds the task path, backslash and all, and
        // the account that failed to log on is not in the record.
        var taskPath = data.GetValueOrDefault("TaskName");
        var userName = data.GetValueOrDefault("UserName");
        if (string.IsNullOrWhiteSpace(taskPath) && eventId == RunReducer.LogonFailure && userName is not null && userName.StartsWith('\\'))
        {
            taskPath = userName;
            userName = null;
        }
        if (string.IsNullOrWhiteSpace(taskPath)) return null;

        if (!includeMicrosoft && taskPath.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase))
            return null;

        // Task-level events call it InstanceId, action-level events TaskInstanceId. A launch that
        // failed (101, 104) has neither, but the correlation id in the header is the same value.
        var instance = data.GetValueOrDefault("InstanceId") ?? data.GetValueOrDefault("TaskInstanceId")
            ?? system.Element(Ns + "Correlation")?.Attribute("ActivityID")?.Value;
        instance = instance?.Trim().Trim('{', '}');
        if (string.IsNullOrWhiteSpace(instance) || instance == NoActivity) instance = null;

        return new TaskEvent(
            RecordId: recordId,
            EventId: eventId,
            TimeUtc: created,
            TaskPath: taskPath,
            InstanceId: instance,
            ResultCode: ParseCode(data.GetValueOrDefault("ResultCode")),
            ActionName: data.GetValueOrDefault("ActionName"),
            UserContext: data.GetValueOrDefault("UserContext") ?? userName);
    }

    // Result codes are logged as unsigned decimals, e.g. 2147942402 for 0x80070002.
    public static int? ParseCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            return unchecked((int)value);
        return null;
    }
}
