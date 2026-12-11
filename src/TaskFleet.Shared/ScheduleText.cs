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

    /// <summary>
    /// "under a minute", "17 min", "15 h 34 min", "2 days 4 h". For alerts, not schedules: how long
    /// something has gone on, in two units at most. Seconds are noise there.
    /// </summary>
    public static string Elapsed(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1)) return "under a minute";
        var parts = new List<string>(2);
        if (span.Days > 0)
        {
            parts.Add(span.Days == 1 ? "1 day" : $"{span.Days} days");
            if (span.Hours > 0) parts.Add($"{span.Hours} h");
        }
        else
        {
            if (span.Hours > 0) parts.Add($"{span.Hours} h");
            if (span.Minutes > 0) parts.Add($"{span.Minutes} min");
        }
        return string.Join(" ", parts);
    }

    public static string Every(TimeSpan span)
    {
        if (span == TimeSpan.FromDays(1)) return "every day";
        if (span == TimeSpan.FromHours(1)) return "every hour";
        if (span == TimeSpan.FromMinutes(1)) return "every minute";
        return "every " + Span(span);
    }

    /// <summary>Projects a synchronized trigger's repeating clock into the offset in effect at inventory time. Bare times are already wall clocks.</summary>
    public static DateTime BoundaryTime(DateTime value, TimeSpan localOffsetAtBoundary, TimeSpan currentOffset)
    {
        if (value.Kind == DateTimeKind.Unspecified) return value;
        var offset = value.Kind == DateTimeKind.Utc ? TimeSpan.Zero : localOffsetAtBoundary;
        var wall = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, offset).ToOffset(currentOffset).DateTime;
    }

    // Fixed formats on purpose: one dashboard shows servers from anywhere.
    public static string Stamp(DateTime at) => at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    public static string Clock(DateTime at) => at.ToString("HH:mm", CultureInfo.InvariantCulture);
    public static string Day(DateTime at) => at.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Keeps calendar selectors with their original clock if the local hour falls on another day.</summary>
    public static string Calendar(string days, string months, DateTimeOffset source, DateTime local)
    {
        var shift = (local.Date - source.Date).Days;
        if (shift == 0) return $"{days} at {Clock(local)}{months}";
        var zone = source.Offset == TimeSpan.Zero ? "UTC" : source.ToString("'UTC'zzz", CultureInfo.InvariantCulture);
        var day = shift switch
        {
            -2 => "two days earlier",
            -1 => "previous day",
            1 => "next day",
            _ => "two days later"
        };
        return $"{days} at {Clock(source.DateTime)} {zone}{months} ({Clock(local)} local, {day})";
    }

    /// <summary>Joins a trigger's own phrase with its delay, repetition and end date.</summary>
    public static string Describe(string head, TimeSpan? delay, TimeSpan? randomDelay, TimeSpan? repeat, DateTime? until, bool enabled)
    {
        var text = head;
        if (delay is { } d && d > TimeSpan.Zero) text += ", after " + Span(d);
        // "Delay task for up to" in Task Scheduler: a wait it picks afresh each time.
        if (randomDelay is { } rd && rd > TimeSpan.Zero) text += ", random delay up to " + Span(rd);
        if (repeat is { } r && r > TimeSpan.Zero) text += ", then " + Every(r);
        if (until is { } end) text += ", until " + Day(end);
        if (!enabled) text += " (disabled)";
        return text;
    }
}
