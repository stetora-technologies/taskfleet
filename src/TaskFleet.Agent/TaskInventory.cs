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

    public List<TaskSnapshot> Collect()
    {
        var result = new List<TaskSnapshot>();
        using var service = new TaskService();

        foreach (var task in service.AllTasks)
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
                    _log.LogDebug(ex, "Skipping a task whose path could not be read");
                    continue;
                }

                if (!_options.IncludeMicrosoftTasks &&
                    path.StartsWith(MicrosoftFolder, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    result.Add(Describe(task, path));
                }
                catch (Exception ex)
                {
                    // One unreadable task must not hide the rest of the server.
                    _log.LogWarning(ex, "Could not read task {Path}", path);
                }
            }
        }

        return result;
    }

    private TaskSnapshot Describe(Microsoft.Win32.TaskScheduler.Task task, string path)
    {
        string? runAs = null, author = null, actions = null, triggers = null, xml = null;

        // The definition can be unreadable (newer schema, access denied) while the basic
        // properties still work. Keep what we can get.
        try
        {
            var definition = task.Definition;
            runAs = definition.Principal.UserId;
            if (string.IsNullOrWhiteSpace(runAs)) runAs = definition.Principal.GroupId;
            author = definition.RegistrationInfo.Author;
            actions = string.Join("; ", definition.Actions.Select(a => a.ToString()));
            triggers = string.Join("; ", definition.Triggers.Select(TriggerText.Describe));
            if (_options.SendDefinitionXml) xml = task.Xml;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Could not read the definition of {Path}", path);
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
            NextRunUtc: ToUtc(task.NextRunTime),
            MissedRuns: task.NumberOfMissedRuns,
            DefinitionXml: xml);
    }

    // Task Scheduler reports "never" as a date in 1899 or 1999 depending on the property.
    private static DateTime? ToUtc(DateTime local) =>
        local.Year < 2000 ? null : local.ToUniversalTime();
}
