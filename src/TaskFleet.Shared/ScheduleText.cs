using System.Globalization;

namespace TaskFleet.Shared;

/// <summary>
/// The words for a trigger's schedule as shown in the dashboard. The agent reads each trigger
/// and passes the pieces in; this only formats them. It lives here rather than in the agent so
/// the checks in tests/ can run it without Windows.
/// </summary>
public static class ScheduleText
{
    /// <summary>"30 s", "5 min", "3 h 30 min", "1 day", "2 days". Whole days stay in days; the rest is hours and down.</summary>
    public static string Span(TimeSpan span)
    {
        if (span.TotalDays >= 1 && span.TotalDays == Math.Floor(span.TotalDays))
            return span.TotalDays == 1 ? "1 day" : $"{(int)span.TotalDays} days";

        var parts = new List<string>(3);
        var hours = (int)span.TotalHours;
        if (hours > 0) parts.Add($"{hours} h");
        if (span.Minutes > 0) parts.Add($"{span.Minutes} min");
        if (span.Seconds > 0) parts.Add($"{span.Seconds} s");
        return parts.Count == 0 ? "0 s" : string.Join(" ", parts);
    }

    public static string Every(TimeSpan span)
    {
        if (span == TimeSpan.FromDays(1)) return "every day";
        if (span == TimeSpan.FromHours(1)) return "every hour";
        if (span == TimeSpan.FromMinutes(1)) return "every minute";
        return "every " + Span(span);
    }

    // Fixed formats on purpose: one dashboard shows servers from anywhere.
    public static string Stamp(DateTime at) => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public static string Clock(DateTime at) => at.ToString("HH:mm", CultureInfo.InvariantCulture);
    public static string Day(DateTime at) => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Joins a trigger's own phrase with its delay, repetition and end date.</summary>
    public static string Describe(string head, TimeSpan? delay, TimeSpan? repeat, DateTime? until, bool enabled)
    {
        var text = head;
        if (delay is { } d && d > TimeSpan.Zero) text += ", after " + Span(d);
        if (repeat is { } r && r > TimeSpan.Zero) text += ", then " + Every(r);
        if (until is { } end) text += ", until " + Day(end);
        if (!enabled) text += " (disabled)";
        return text;
    }
}
