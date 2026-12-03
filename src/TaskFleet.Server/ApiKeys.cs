using System.Security.Cryptography;
using System.Text;

namespace TaskFleet.Server;

public enum KeyRole { Ingest, Dashboard }

/// <summary>Which keys open which doors. Agents post under /api/ingest; everything else is the dashboard.</summary>
public sealed class ApiKeys
{
    private const int MinLength = 16;

    private readonly byte[][] _ingest;
    private readonly byte[][] _dashboard;

    public ApiKeys(ServerSettings settings)
    {
        _ingest = Keys(settings.IngestKey, settings.ApiKey);
        _dashboard = Keys(settings.DashboardKey, settings.ApiKey);
    }

    public static KeyRole RoleFor(PathString path) =>
        path.StartsWithSegments("/api/ingest") ? KeyRole.Ingest : KeyRole.Dashboard;

    public bool Allows(KeyRole role, string? supplied)
    {
        var given = Encoding.UTF8.GetBytes((supplied ?? "").Trim());
        if (given.Length == 0) return false;
        foreach (var key in role == KeyRole.Ingest ? _ingest : _dashboard)
            if (CryptographicOperations.FixedTimeEquals(given, key)) return true;
        return false;
    }

    /// <summary>What is wrong with the configured keys, or null when the server can start.</summary>
    public static string? Problem(ServerSettings s)
    {
        foreach (var (name, value) in new[] { ("IngestKey", s.IngestKey), ("DashboardKey", s.DashboardKey), ("ApiKey", s.ApiKey) })
            if (value.Trim().Length is > 0 and < MinLength)
                return $"TaskFleet:{name} must be at least {MinLength} characters.";
        if (Keys(s.IngestKey, s.ApiKey).Length == 0)
            return "Agents need a key. Set TaskFleet:IngestKey, or TaskFleet:ApiKey for one key that does both.";
        if (Keys(s.DashboardKey, s.ApiKey).Length == 0)
            return "The dashboard needs a key. Set TaskFleet:DashboardKey, or TaskFleet:ApiKey for one key that does both.";
        return null;
    }

    private static byte[][] Keys(params string[] values) =>
        values.Select(v => v.Trim()).Where(v => v.Length > 0).Select(Encoding.UTF8.GetBytes).ToArray();
}
