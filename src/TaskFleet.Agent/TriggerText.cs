using System.Globalization;
using System.Xml.Linq;
using Microsoft.Win32.TaskScheduler;
using TaskFleet.Shared;

namespace TaskFleet.Agent;

/// <summary>
/// One line of plain English per trigger, built from its properties rather than the library's
/// ToString, so every server reads the same whatever its language settings are.
/// </summary>
public static class TriggerText
{
    public static string Describe(Trigger trigger, TimeSpan currentOffset, string? writtenStart)
    {
        try
        {
            var boundary = trigger.StartBoundary;
            // The repeating clock reads in today's offset; a one-off moment in its own.
            var start = LocalBoundary(boundary, currentOffset);
            var end = trigger.EndBoundary;
            // An unset end boundary is DateTime.MaxValue.
            DateTime? until = end.Year is > 1 and < 9999 ? OwnLocal(end) : null;
            var (delay, random) = Delays(trigger);
            return ScheduleText.Describe(Head(trigger, boundary, start, writtenStart), delay, random, trigger.Repetition.Interval, until, trigger.Enabled);
        }
        catch (Exception)
        {
            // One trigger the library cannot read should not blank the whole task.
            return "Unreadable trigger";
        }
    }

    private static string Head(Trigger trigger, DateTime boundary, DateTime start, string? writtenStart)
    {
        var clock = ScheduleText.Clock(start);
        switch (trigger)
        {
            case TimeTrigger:
                return "Once at " + ScheduleText.Stamp(OwnLocal(boundary));

            case DailyTrigger d:
                return d.DaysInterval <= 1 ? $"Daily at {clock}" : $"Every {d.DaysInterval} days at {clock}";

            case WeeklyTrigger w:
                if (w.DaysOfWeek == DaysOfTheWeek.AllDays && w.WeeksInterval <= 1) return $"Every day at {clock}";
                var days = w.DaysOfWeek == DaysOfTheWeek.AllDays ? "every day" : Days(w.DaysOfWeek, shortNames: true);
                var weekly = w.WeeksInterval <= 1 ? $"Weekly on {days}" : $"Every {w.WeeksInterval} weeks on {days}";
                return Calendar(weekly, "", boundary, start, writtenStart);

            case MonthlyTrigger m:
                return Calendar($"Monthly on {MonthDays(m)}", Months(m.MonthsOfYear), boundary, start, writtenStart);

            case MonthlyDOWTrigger m:
                var day = Days(m.DaysOfWeek, shortNames: false);
                var which = m.WeeksOfMonth == WhichWeek.AllWeeks ? $"every {day}" : $"the {Weeks(m.WeeksOfMonth)} {day}";
                return Calendar($"Monthly on {which}", Months(m.MonthsOfYear), boundary, start, writtenStart);

            case LogonTrigger l:
                return string.IsNullOrEmpty(l.UserId) ? "At log on of any user" : $"At log on of {l.UserId}";

            case BootTrigger:
                return "At startup";

            case IdleTrigger:
                return "When idle";

            case RegistrationTrigger:
                return "When registered";

            case EventTrigger e:
                if (!e.GetBasic(out var log, out var source, out var id))
                {
                    // A query with no source or id filter is not "basic" to the library, but it still names the log.
                    log = LogPath(e.Subscription);
                    return log is null ? "On an event" : $"On events in {log}";
                }
                var what = id is null ? $"On events in {log}" : $"On event {id} in {log}";
                return string.IsNullOrEmpty(source) ? what : $"{what} from {source}";

            case SessionStateChangeTrigger s:
                var change = s.StateChange switch
                {
                    TaskSessionStateChangeType.ConsoleConnect => "console connect",
                    TaskSessionStateChangeType.ConsoleDisconnect => "console disconnect",
                    TaskSessionStateChangeType.RemoteConnect => "remote connect",
                    TaskSessionStateChangeType.RemoteDisconnect => "remote disconnect",
                    TaskSessionStateChangeType.SessionLock => "session lock",
                    TaskSessionStateChangeType.SessionUnlock => "session unlock",
                    _ => "session change",
                };
                return string.IsNullOrEmpty(s.UserId) ? $"On {change}" : $"On {change} of {s.UserId}";

            default:
                return "Custom trigger";
        }
    }

    // A local hour can land outside the weekday or month selected in the task definition.
    private static string Calendar(string days, string months, DateTime boundary, DateTime local, string? writtenStart)
    {
        var clock = ScheduleText.Clock(local);
        if (boundary.Kind == DateTimeKind.Unspecified) return $"{days} at {clock}{months}";

        if (boundary.Kind == DateTimeKind.Utc)
            return ScheduleText.Calendar(days, months, new DateTimeOffset(boundary), local);

        // Local no longer carries the offset written in the XML. Use it only if it matches this trigger.
        var text = writtenStart?.Trim();
        var hasOffset = text is { Length: >= 6 } && (text[^1] == 'Z' || text[^6] is '+' or '-');
        if (hasOffset && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var source)
                      && source.UtcDateTime == boundary.ToUniversalTime())
            return ScheduleText.Calendar(days, months, source, local);

        return $"{days}{months} (as configured), local time {clock}";
    }

    private static string? LogPath(string subscription)
    {
        try
        {
            return XDocument.Parse(subscription).Descendants()
                .FirstOrDefault(x => x.Name.LocalName == "Select")?.Attribute("Path")?.Value;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The trigger types whose delay is a random one. The same five own a scheduled start.</summary>
    public static bool HasRandomDelay(Trigger trigger) =>
        trigger is TimeTrigger or DailyTrigger or WeeklyTrigger or MonthlyTrigger or MonthlyDOWTrigger;

    // The library hands both kinds back through ITriggerDelay; the type says which one it is.
    private static (TimeSpan? Fixed, TimeSpan? Random) Delays(Trigger trigger) =>
        trigger is not ITriggerDelay d ? (null, null)
        : HasRandomDelay(trigger) ? (null, d.Delay)
        : (d.Delay, null);

    // The library converts a numeric offset to Local with the rules for the boundary's own date, and
    // a Z end boundary too; only a Z start comes back Utc.
    private static DateTime LocalBoundary(DateTime boundary, TimeSpan currentOffset)
    {
        var offset = boundary.Kind == DateTimeKind.Local ? new DateTimeOffset(boundary).Offset : TimeSpan.Zero;
        return ScheduleText.BoundaryTime(boundary, offset, currentOffset);
    }

    // A one-off moment reads at its own date's offset, not today's: a July start on a machine with
    // daylight saving keeps its July hour when read in December. The Local value already is that.
    private static DateTime OwnLocal(DateTime boundary) =>
        boundary.Kind == DateTimeKind.Utc ? boundary.ToLocalTime() : boundary;

    private static string Days(DaysOfTheWeek days, bool shortNames)
    {
        // Monday first. The flag for a day is 1 << DayOfWeek, Sunday being 0.
        var order = new[]
        {
            DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
            DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
        };
        var names = order
            .Where(d => days.HasFlag((DaysOfTheWeek)(1 << (int)d)))
            .Select(d => shortNames ? d.ToString()[..3] : d.ToString());
        return string.Join(", ", names);
    }

    private static string Weeks(WhichWeek weeks)
    {
        var names = new List<string>(5);
        if (weeks.HasFlag(WhichWeek.FirstWeek)) names.Add("first");
        if (weeks.HasFlag(WhichWeek.SecondWeek)) names.Add("second");
        if (weeks.HasFlag(WhichWeek.ThirdWeek)) names.Add("third");
        if (weeks.HasFlag(WhichWeek.FourthWeek)) names.Add("fourth");
        if (weeks.HasFlag(WhichWeek.LastWeek)) names.Add("last");
        return string.Join(", ", names);
    }

    private static string Months(MonthsOfTheYear months)
    {
        if (months == MonthsOfTheYear.AllMonths) return "";
        var names = CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames;
        var list = Enumerable.Range(0, 12)
            .Where(i => months.HasFlag((MonthsOfTheYear)(1 << i)))
            .Select(i => names[i]);
        return " in " + string.Join(", ", list);
    }

    private static string MonthDays(MonthlyTrigger m)
    {
        var days = (m.DaysOfMonth ?? Array.Empty<int>()).OrderBy(d => d).ToArray();
        var list = string.Join(", ", days);
        if (m.RunOnLastDayOfMonth) list = days.Length == 0 ? "the last day" : list + " and the last day";
        if (days.Length == 0) return list;
        return days.Length == 1 && !m.RunOnLastDayOfMonth ? "day " + list : "days " + list;
    }
}
