using System.Globalization;
using Microsoft.Data.Sqlite;
using TaskFleet.Shared;

namespace TaskFleet.Server;

/// <summary>
/// All storage, on one SQLite file. Timestamps are stored as ISO 8601 UTC text, which sorts
/// correctly as plain text.
/// </summary>
public sealed class Db
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;

        CREATE TABLE IF NOT EXISTS servers (
            id              INTEGER PRIMARY KEY,
            name            TEXT NOT NULL UNIQUE COLLATE NOCASE,
            agent_version   TEXT,
            last_seen_utc   TEXT,
            history_enabled INTEGER NOT NULL DEFAULT 1
        );

        CREATE TABLE IF NOT EXISTS tasks (
            id             INTEGER PRIMARY KEY,
            server_id      INTEGER NOT NULL REFERENCES servers(id),
            path           TEXT NOT NULL COLLATE NOCASE,
            name           TEXT NOT NULL,
            enabled        INTEGER NOT NULL,
            state          TEXT,
            run_as         TEXT,
            author         TEXT,
            actions        TEXT,
            triggers       TEXT,
            last_run_utc   TEXT,
            last_result    INTEGER,
            next_run_utc   TEXT,
            missed_runs    INTEGER NOT NULL DEFAULT 0,
            definition_xml TEXT,
            present        INTEGER NOT NULL DEFAULT 1,
            updated_utc    TEXT,
            UNIQUE (server_id, path)
        );

        -- Raw event log records. The time is part of the key because clearing the Windows log
        -- restarts its record numbering.
        CREATE TABLE IF NOT EXISTS events (
            server_id    INTEGER NOT NULL,
            record_id    INTEGER NOT NULL,
            time_utc     TEXT NOT NULL,
            event_id     INTEGER NOT NULL,
            task_path    TEXT NOT NULL COLLATE NOCASE,
            instance_id  TEXT,
            result_code  INTEGER,
            action_name  TEXT,
            user_context TEXT,
            PRIMARY KEY (server_id, record_id, time_utc)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS runs (
            id           INTEGER PRIMARY KEY,
            server_id    INTEGER NOT NULL,
            task_path    TEXT NOT NULL COLLATE NOCASE,
            run_key      TEXT NOT NULL,
            started_utc  TEXT NOT NULL,
            finished_utc TEXT,
            status       TEXT NOT NULL,
            exit_code    INTEGER,
            note         TEXT,
            UNIQUE (server_id, run_key)
        );

        CREATE INDEX IF NOT EXISTS ix_runs_task ON runs (server_id, task_path, started_utc DESC);
        CREATE INDEX IF NOT EXISTS ix_events_time ON events (time_utc);
        """;

    private const string TaskColumns = """
        SELECT t.id, s.name, t.path, t.name, t.enabled, t.state, t.run_as, t.triggers, t.actions,
               t.last_run_utc, t.last_result, t.next_run_utc, t.missed_runs, lr.status, lr.note
        FROM tasks t
        JOIN servers s ON s.id = t.server_id
        LEFT JOIN runs lr ON lr.id = (
            SELECT r.id FROM runs r
            WHERE r.server_id = t.server_id AND r.task_path = t.path AND r.status <> 'skipped'
            ORDER BY r.started_utc DESC LIMIT 1)
        """;

    private readonly string _connectionString;

    // SQLite allows one writer at a time. Serialising writes here keeps agents posting at the
    // same moment from tripping over each other's locks.
    private readonly object _writeLock = new();

    public Db(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = true }.ToString();

        using var con = Open();
        using var cmd = Command(con, null, Schema);
        cmd.ExecuteNonQuery();
    }

    // ---- writes ----

    public void SaveInventory(InventoryReport report)
    {
        var now = Iso(DateTime.UtcNow);
        lock (_writeLock)
        {
            using var con = Open();
            using var tx = con.BeginTransaction();

            long serverId;
            using (var cmd = Command(con, tx, """
                INSERT INTO servers (name, agent_version, last_seen_utc, history_enabled)
                VALUES ($name, $version, $seen, $history)
                ON CONFLICT (name) DO UPDATE SET
                    agent_version = excluded.agent_version,
                    last_seen_utc = excluded.last_seen_utc,
                    history_enabled = excluded.history_enabled
                RETURNING id
                """,
                ("$name", report.Server.Trim()), ("$version", report.AgentVersion),
                ("$seen", now), ("$history", report.HistoryLogEnabled)))
            {
                serverId = (long)cmd.ExecuteScalar()!;
            }

            // A complete report is the full truth for this server: anything not in it no longer
            // exists. A partial one only adds and updates.
            if (!report.Partial)
            {
                using var sweep = Command(con, tx, "UPDATE tasks SET present = 0 WHERE server_id = $server",
                    ("$server", serverId));
                sweep.ExecuteNonQuery();
            }

            foreach (var t in report.Tasks)
            {
                using var cmd = Command(con, tx, """
                    INSERT INTO tasks (server_id, path, name, enabled, state, run_as, author, actions, triggers,
                                       last_run_utc, last_result, next_run_utc, missed_runs, definition_xml,
                                       present, updated_utc)
                    VALUES ($server, $path, $name, $enabled, $state, $runAs, $author, $actions, $triggers,
                            $lastRun, $lastResult, $nextRun, $missed, $xml, 1, $now)
                    ON CONFLICT (server_id, path) DO UPDATE SET
                        name = excluded.name, enabled = excluded.enabled, state = excluded.state,
                        run_as = excluded.run_as, author = excluded.author, actions = excluded.actions,
                        triggers = excluded.triggers, last_run_utc = excluded.last_run_utc,
                        last_result = excluded.last_result, next_run_utc = excluded.next_run_utc,
                        missed_runs = excluded.missed_runs, definition_xml = excluded.definition_xml,
                        present = 1, updated_utc = excluded.updated_utc
                    """,
                    ("$server", serverId), ("$path", t.Path), ("$name", t.Name), ("$enabled", t.Enabled),
                    ("$state", t.State), ("$runAs", t.RunAs), ("$author", t.Author), ("$actions", t.Actions),
                    ("$triggers", t.Triggers), ("$lastRun", Iso(t.LastRunUtc)), ("$lastResult", t.LastResult),
                    ("$nextRun", Iso(t.NextRunUtc)), ("$missed", t.MissedRuns), ("$xml", t.DefinitionXml),
                    ("$now", now));
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    /// <summary>Stores a batch of events and updates the runs they belong to. Returns how many were new.</summary>
    public int SaveEvents(EventBatch batch)
    {
        var accepted = 0;
        lock (_writeLock)
        {
            using var con = Open();
            using var tx = con.BeginTransaction();

            long serverId;
            using (var cmd = Command(con, tx, """
                INSERT INTO servers (name, last_seen_utc) VALUES ($name, $seen)
                ON CONFLICT (name) DO UPDATE SET last_seen_utc = excluded.last_seen_utc
                RETURNING id
                """,
                ("$name", batch.Server.Trim()), ("$seen", Iso(DateTime.UtcNow))))
            {
                serverId = (long)cmd.ExecuteScalar()!;
            }

            foreach (var e in batch.Events.OrderBy(x => x.TimeUtc).ThenBy(x => x.RecordId))
            {
                int inserted;
                using (var cmd = Command(con, tx, """
                    INSERT OR IGNORE INTO events (server_id, record_id, time_utc, event_id, task_path,
                                                  instance_id, result_code, action_name, user_context)
                    VALUES ($server, $record, $time, $event, $path, $instance, $result, $action, $user)
                    """,
                    ("$server", serverId), ("$record", e.RecordId), ("$time", Iso(e.TimeUtc)),
                    ("$event", e.EventId), ("$path", e.TaskPath), ("$instance", e.InstanceId),
                    ("$result", e.ResultCode), ("$action", e.ActionName), ("$user", e.UserContext)))
                {
                    inserted = cmd.ExecuteNonQuery();
                }

                // Already stored means already applied. Agents re-send after a failed pass.
                if (inserted == 0) continue;
                accepted++;

                if (!RunReducer.AffectsRuns(e.EventId)) continue;

                var key = RunReducer.KeyFor(e);
                var current = LoadRun(con, tx, serverId, key);
                var next = RunReducer.Apply(current, e);
                if (next is not null && next != current) SaveRun(con, tx, serverId, next);
            }

            tx.Commit();
        }
        return accepted;
    }

    /// <summary>Deletes run history older than the retention period. Raw events are only needed briefly.</summary>
    public void Prune(int retentionDays)
    {
        var runCutoff = Iso(DateTime.UtcNow.AddDays(-Math.Max(1, retentionDays)));
        var eventCutoff = Iso(DateTime.UtcNow.AddDays(-14));
        lock (_writeLock)
        {
            using var con = Open();
            using (var cmd = Command(con, null, "DELETE FROM runs WHERE started_utc < $cutoff", ("$cutoff", runCutoff)))
                cmd.ExecuteNonQuery();
            using (var cmd = Command(con, null, "DELETE FROM events WHERE time_utc < $cutoff", ("$cutoff", eventCutoff)))
                cmd.ExecuteNonQuery();
        }
    }

    private static RunRecord? LoadRun(SqliteConnection con, SqliteTransaction tx, long serverId, string key)
    {
        using var cmd = Command(con, tx, """
            SELECT run_key, task_path, started_utc, finished_utc, status, exit_code, note
            FROM runs WHERE server_id = $server AND run_key = $key
            """,
            ("$server", serverId), ("$key", key));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new RunRecord(r.GetString(0), r.GetString(1), Date(r, 2)!.Value, Date(r, 3),
            r.GetString(4), Int(r, 5), Text(r, 6));
    }

    private static void SaveRun(SqliteConnection con, SqliteTransaction tx, long serverId, RunRecord run)
    {
        using var cmd = Command(con, tx, """
            INSERT INTO runs (server_id, task_path, run_key, started_utc, finished_utc, status, exit_code, note)
            VALUES ($server, $path, $key, $started, $finished, $status, $exit, $note)
            ON CONFLICT (server_id, run_key) DO UPDATE SET
                started_utc = excluded.started_utc, finished_utc = excluded.finished_utc,
                status = excluded.status, exit_code = excluded.exit_code, note = excluded.note
            """,
            ("$server", serverId), ("$path", run.TaskPath), ("$key", run.RunKey),
            ("$started", Iso(run.StartedUtc)), ("$finished", Iso(run.FinishedUtc)),
            ("$status", run.Status), ("$exit", run.ExitCode), ("$note", run.Note));
        cmd.ExecuteNonQuery();
    }

    // ---- reads ----

    public List<ServerInfo> GetServers(TimeSpan quietAfter)
    {
        var cutoff = DateTime.UtcNow - quietAfter;
        using var con = Open();
        using var cmd = Command(con, null, """
            SELECT s.id, s.name, s.agent_version, s.last_seen_utc, s.history_enabled,
                   (SELECT COUNT(*) FROM tasks t WHERE t.server_id = s.id AND t.present = 1)
            FROM servers s ORDER BY s.name
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<ServerInfo>();
        while (r.Read())
        {
            var lastSeen = Date(r, 3);
            list.Add(new ServerInfo(r.GetInt64(0), r.GetString(1), Text(r, 2), lastSeen,
                r.GetInt64(4) != 0, (int)r.GetInt64(5), lastSeen is null || lastSeen < cutoff));
        }
        return list;
    }

    public List<TaskRow> GetTasks()
    {
        using var con = Open();
        using var cmd = Command(con, null, TaskColumns + " WHERE t.present = 1 ORDER BY s.name, t.path");
        using var r = cmd.ExecuteReader();
        var list = new List<TaskRow>();
        while (r.Read()) list.Add(ReadTask(r));
        return list;
    }

    public TaskDetail? GetTask(long id)
    {
        using var con = Open();

        TaskRow task;
        using (var cmd = Command(con, null, TaskColumns + " WHERE t.id = $id", ("$id", id)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            task = ReadTask(r);
        }

        long serverId;
        string? author, xml;
        using (var cmd = Command(con, null,
            "SELECT server_id, author, definition_xml FROM tasks WHERE id = $id", ("$id", id)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            serverId = r.GetInt64(0);
            author = Text(r, 1);
            xml = Text(r, 2);
        }

        var runs = new List<RunRow>();
        using (var cmd = Command(con, null, """
            SELECT started_utc, finished_utc, status, exit_code, note
            FROM runs WHERE server_id = $server AND task_path = $path
            ORDER BY started_utc DESC LIMIT 200
            """,
            ("$server", serverId), ("$path", task.Path)))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var exit = Int(r, 3);
                runs.Add(new RunRow(Date(r, 0)!.Value, Date(r, 1), r.GetString(2), exit,
                    exit is int code ? RunReducer.FormatCode(code) : null, Text(r, 4)));
            }
        }

        return new TaskDetail(task, author, xml, runs);
    }

    private static TaskRow ReadTask(SqliteDataReader r)
    {
        var enabled = r.GetInt64(4) != 0;
        var state = Text(r, 5);
        var lastResult = Int(r, 10);
        var lastRunStatus = Text(r, 13);
        return new TaskRow(
            Id: r.GetInt64(0),
            Server: r.GetString(1),
            Path: r.GetString(2),
            Name: r.GetString(3),
            Enabled: enabled,
            State: state,
            RunAs: Text(r, 6),
            Triggers: Text(r, 7),
            Actions: Text(r, 8),
            LastRunUtc: Date(r, 9),
            LastResult: lastResult,
            LastResultText: lastResult is int code ? RunReducer.FormatCode(code) : null,
            NextRunUtc: Date(r, 11),
            MissedRuns: (int)r.GetInt64(12),
            Health: TaskHealth.Compute(enabled, state, lastRunStatus, lastResult),
            LastRunStatus: lastRunStatus,
            LastRunNote: Text(r, 14));
    }

    // ---- helpers ----

    private SqliteConnection Open()
    {
        var con = new SqliteConnection(_connectionString);
        con.Open();
        return con;
    }

    private static SqliteCommand Command(SqliteConnection con, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    private static string? Iso(DateTime? value) => value is DateTime d ? Iso(d) : null;

    private static string Iso(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return utc.ToString("O", CultureInfo.InvariantCulture);
    }

    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static int? Int(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : unchecked((int)r.GetInt64(i));

    private static DateTime? Date(SqliteDataReader r, int i) =>
        r.IsDBNull(i)
            ? null
            : DateTime.Parse(r.GetString(i), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
