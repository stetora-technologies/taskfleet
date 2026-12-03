using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TaskFleet.Agent;

/// <summary>Remembers how far into the event log the agent has shipped, across restarts.</summary>
public sealed class StateStore
{
    private sealed record State(long LastRecordId);

    private readonly string _path;
    private readonly ILogger<StateStore> _log;

    public StateStore(IOptions<AgentOptions> options, ILogger<StateStore> log)
    {
        _log = log;
        var dir = options.Value.EffectiveStateDirectory;
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "agent-state.json");
        LastRecordId = Load();
    }

    /// <summary>Record id of the last event the server confirmed. 0 means nothing shipped yet.</summary>
    public long LastRecordId { get; private set; }

    public void Save(long lastRecordId)
    {
        LastRecordId = lastRecordId;
        // Write to a temp file and swap, so a crash mid-write cannot leave a half-written state file.
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(new State(lastRecordId)));
        File.Move(tmp, _path, overwrite: true);
    }

    private long Load()
    {
        try
        {
            if (!File.Exists(_path)) return 0;
            return JsonSerializer.Deserialize<State>(File.ReadAllText(_path))?.LastRecordId ?? 0;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not read {Path}; starting from recent events", _path);
            return 0;
        }
    }
}
