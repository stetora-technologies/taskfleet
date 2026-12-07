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
    public static string Describe(Trigger trigger)
    {
        try
        {
            var (delay, random) = Delays(trigger);
            return ScheduleText.Describe(Head(trigger), delay, random, trigger.Repetition.Interval, Until(trigger), trigger.Enabled);
        }
        catch (Exception)
        {
            // One trigger the library cannot read should not blank the whole task.
            return "Unreadable trigger";
        }
    }

    private static string Head(Trigger trigger)
    {
        var clock = ScheduleText.Clock(trigger.StartBoundary);
        switch (trigger)
        {
            case TimeTrigger:
                return "Once at " + ScheduleText.Stamp(trigger.StartBoundary);

            case DailyTrigger d:
                return d.DaysInterval <= 1 ? $"Daily at {clock}" : $"Every {d.DaysInterval} days at {clock}";

            case WeeklyTrigger w:
                if (w.DaysOfWeek == DaysOfTheWeek.AllDays && w.WeeksInterval <= 1) return $"Every day at {clock}";
                var days = w.DaysOfWeek == DaysOfTheWeek.AllDays ? "every day" : Days(w.DaysOfWeek, shortNames: true);
                return w.WeeksInterval <= 1
                    ? $"Weekly on {days} at {clock}"
                    : $"Every {w.WeeksInterval} weeks on {days} at {clock}";

            case MonthlyTrigger m:
                return $"Monthly on {MonthDays(m)} at {clock}" + Months(m.MonthsOfYear);

            case MonthlyDOWTrigger m:
                var day = Days(m.DaysOfWeek, shortNames: false);
                var which = m.WeeksOfMonth == WhichWeek.AllWeeks ? $"every {day}" : $"the {Weeks(m.WeeksOfMonth)} {day}";
                return $"Monthly on {which} at {clock}" + Months(m.MonthsOfYear);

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

    // No end date comes back as DateTime.MaxValue.
    private static DateTime? Until(Trigger trigger) =>
        trigger.EndBoundary.Year is > 1 and < 9999 ? trigger.EndBoundary : null;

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
