using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.Extensions.Options;
using Microsoft.Win32.TaskScheduler;
using TaskFleet.Shared;

// The TaskScheduler library has its own TaskSnapshot. Ours is the one meant here.
using TaskSnapshot = TaskFleet.Shared.TaskSnapshot;

namespace TaskFleet.Agent;

/// <summary>Reads every scheduled task on this machine through the Task Scheduler COM API.</summary>
public sealed class TaskInventory
{
    private const string MicrosoftFolder = @"\Microsoft\";

    private readonly AgentOptions _options;
    private readonly ILogger<TaskInventory> _log;

    public TaskInventory(IOptions<AgentOptions> options, ILogger<TaskInventory> log)
    {
        _options = options.Value;
        _log = log;
    }

    /// <summary>
    /// Every task the service will show us. Partial is true when any folder or task could not be
    /// read, so the server knows not to treat what is missing as deleted.
    /// </summary>
    public (List<TaskSnapshot> Tasks, bool Partial) Collect()
    {
        var result = new List<TaskSnapshot>();
        var partial = false;
        using var service = new TaskService();
        Walk(service.RootFolder, result, ref partial);
        return (result, partial);
    }

    // The library's AllTasks walks lazily and one folder it cannot open throws out of the whole
    // loop. Walking by hand keeps the damage to that folder.
    private void Walk(TaskFolder folder, List<TaskSnapshot> result, ref bool partial)
    {
        if (!_options.IncludeMicrosoftTasks &&
            folder.Path.TrimEnd('\\').Equals(MicrosoftFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            return;

        Microsoft.Win32.TaskScheduler.Task[] tasks;
        try
        {
            tasks = folder.Tasks.ToArray();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not list the tasks in {Folder}", folder.Path);
            partial = true;
            tasks = Array.Empty<Microsoft.Win32.TaskScheduler.Task>();
        }

        foreach (var task in tasks)
        {
            using (task)
            {
                string path;
                try
                {
                    path = task.Path;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Skipping a task in {Folder} whose path could not be read", folder.Path);
                    partial = true;
                    continue;
                }

                try
                {
                    result.Add(Describe(task, path));
                }
                catch (Exception ex)
                {
                    // One unreadable task must not hide the rest of the server.
                    _log.LogWarning(ex, "Could not read task {Path}", path);
                    partial = true;
                }
            }
        }

        TaskFolder[] subfolders;
        try
        {
            subfolders = folder.SubFolders.ToArray();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not list the folders under {Folder}", folder.Path);
            partial = true;
            return;
        }

        foreach (var sub in subfolders)
        {
            using (sub) Walk(sub, result, ref partial);
        }
    }

    private TaskSnapshot Describe(Microsoft.Win32.TaskScheduler.Task task, string path)
    {
        string? runAs = null, author = null, actions = null, triggers = null, xml = null, scheduleKey = null;
        var nextRun = ToUtc(task.NextRunTime);   // read once: the column and, when vouched for, the start owed
        DateTime? nextStart = null;
        TimeSpan? randomDelay = null;
        Trigger[]? items = null;
        XElement? schedule = null;

        // The definition can be unreadable (newer schema, access denied) while the basic
        // properties still work. Keep what we can get.
        try
        {
            var definition = task.Definition;
            runAs = definition.Principal.UserId;
            if (string.IsNullOrWhiteSpace(runAs)) runAs = definition.Principal.GroupId;
            author = definition.RegistrationInfo.Author;
            actions = string.Join("; ", definition.Actions.Select(a => a.ToString()));
            items = definition.Triggers.ToArray();
            var fullXml = task.Xml;
            if (_options.SendDefinitionXml) xml = fullXml;
            schedule = XDocument.Parse(fullXml).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Triggers");
            scheduleKey = ScheduleKey(schedule);

            // The next start is vouched for only when it can be trusted. Windows lets a disabled
            // trigger shape NextRunTime, so one disabled trigger means unknown; logon, boot and
            // event triggers owe no start at all.
            var timed = items.Where(TriggerText.HasRandomDelay).ToList();
            randomDelay = timed.Count == 0 ? TimeSpan.Zero : timed.Max(t => ((ITriggerDelay)t).Delay);
            if (timed.Count > 0 && items.All(t => t.Enabled)) nextStart = nextRun;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not read the definition of {Path}", path);
        }

        if (items is not null)
        {
            var offset = DateTimeOffset.Now.Offset;
            var starts = schedule?.Elements().Select(e => (string?)e.Element(e.Name.Namespace + "StartBoundary")).ToArray();
            triggers = string.Join("; ", items.Select((t, i) => TriggerText.Describe(t, offset, starts?.ElementAtOrDefault(i))));
        }

        return new TaskSnapshot(
            Path: path,
            Name: task.Name,
            Enabled: task.Enabled,
            State: task.State.ToString(),
            RunAs: runAs,
            Author: author,
            Actions: actions,
            Triggers: triggers,
            LastRunUtc: ToUtc(task.LastRunTime),
            LastResult: task.LastTaskResult,
            NextRunUtc: nextRun,
            MissedRuns: task.NumberOfMissedRuns,
            DefinitionXml: xml,
            NextStartUtc: nextStart,
            RandomDelay: randomDelay,
            ScheduleKey: scheduleKey);
    }

    // The Triggers element carries start and end boundaries, repetition, delays and each trigger's
    // enabled flag, so its hash changes when the schedule does and not otherwise. The trigger text
    // cannot tell today's "Daily at 10:00" from tomorrow's.
    private static string ScheduleKey(XElement? triggers)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(triggers?.ToString(SaveOptions.DisableFormatting) ?? ""));
        return Convert.ToHexString(bytes)[..16];
    }

    // Task Scheduler reports "never" as a date in 1899 or 1999 depending on the property.
    private static DateTime? ToUtc(DateTime local) =>
        local.Year < 2000 ? null : local.ToUniversalTime();
}
