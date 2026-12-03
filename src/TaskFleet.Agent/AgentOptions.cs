namespace TaskFleet.Agent;

public sealed class AgentOptions
{
    /// <summary>Base address of the TaskFleet server, for example http://taskfleet-server:5080.</summary>
    public string ServerUrl { get; set; } = "";

    /// <summary>Must match TaskFleet:ApiKey on the server.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Name shown in the dashboard. Empty means the machine name.</summary>
    public string ServerName { get; set; } = "";

    public int InventoryIntervalSeconds { get; set; } = 300;
    public int EventPollSeconds { get; set; } = 15;

    /// <summary>Windows ships well over a hundred tasks under \Microsoft\. Off by default to keep the list useful.</summary>
    public bool IncludeMicrosoftTasks { get; set; }

    /// <summary>
    /// Task history ("All Tasks History") is switched off by default on Windows Server. Without it
    /// there are no run events to read. When true, the agent switches it on at startup.
    /// </summary>
    public bool EnableHistoryLog { get; set; } = true;

    /// <summary>Task XML can contain command lines. Set to false to keep it on the server it came from.</summary>
    public bool SendDefinitionXml { get; set; } = true;

    /// <summary>Where the agent keeps its position in the event log. Empty means %ProgramData%\TaskFleet.</summary>
    public string StateDirectory { get; set; } = "";

    public string EffectiveServerName =>
        string.IsNullOrWhiteSpace(ServerName) ? Environment.MachineName : ServerName.Trim();

    public string EffectiveStateDirectory =>
        string.IsNullOrWhiteSpace(StateDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "TaskFleet")
            : StateDirectory;
}
