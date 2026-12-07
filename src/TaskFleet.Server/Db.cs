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
            history_enabled INTEGER NOT NULL DEFAULT 1,
            quiet_since_utc TEXT,
            first_seen_utc  TEXT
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
            -- v0.4: the scheduled start still owed, when the agent last looked, its random delay in
            -- seconds, and a hash of its schedule. Null means unknown, and unknown is never overdue.
            due_utc        TEXT,
            observed_utc   TEXT,
            random_delay_s INTEGER,
            schedule_key   TEXT,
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

        -- One open incident per task: opened by the first failing run, closed by the next success.
        CREATE TABLE IF NOT EXISTS incidents (
            id            INTEGER PRIMARY KEY,
            server_id     INTEGER NOT NULL,
            task_path     TEXT NOT NULL COLLATE NOCASE,
            opened_run_id INTEGER,
            opened_utc    TEXT NOT NULL,
            opened_note   TEXT,
            closed_run_id INTEGER,
            closed_utc    TEXT,
            closed_reason TEXT
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ix_incidents_open ON incidents (server_id, task_path) WHERE closed_utc IS NULL;
        CREATE INDEX IF NOT EXISTS ix_incidents_task ON incidents (server_id, task_path, closed_utc);

        -- Every open and close, in the order recorded: the queue the Alerter works through. Ids are
        -- never reused. alert_id 0 means noted and never announced: seeded, or from before enrolment.
        CREATE TABLE IF NOT EXISTS transitions (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            incident_id INTEGER NOT NULL,
            side        TEXT NOT NULL,
            alert_id    INTEGER
        );

        CREATE TABLE IF NOT EXISTS alerts (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            kind        TEXT NOT NULL,
            server_id   INTEGER NOT NULL,
            task_path   TEXT,
            incident_id INTEGER,
            created_utc TEXT NOT NULL,
            subject     TEXT NOT NULL,
            body        TEXT NOT NULL,
            json        TEXT NOT NULL
        );

        -- One row per alert and channel. sent_utc set means delivered. A row still to send is never pruned;
        -- one given up, or left by a removed channel, is deleted and the log is its record.
        CREATE TABLE IF NOT EXISTS deliveries (
            alert_id     INTEGER NOT NULL,
            channel      TEXT NOT NULL,
            sent_utc     TEXT,
            attempts     INTEGER NOT NULL DEFAULT 0,
            last_error   TEXT,
            next_try_utc TEXT,
            PRIMARY KEY (alert_id, channel)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        ) WITHOUT ROWID;
        """;

    private const string TaskColumns = $"""
        SELECT t.id, s.name, t.path, t.name, t.enabled, t.state, t.run_as, t.triggers, t.actions,
               t.last_run_utc, t.last_result, t.next_run_utc, t.missed_runs, lr.status, lr.note,
               t.due_utc, t.observed_utc, t.random_delay_s, ls.started_utc
        FROM tasks t
        JOIN servers s ON s.id = t.server_id
        LEFT JOIN runs lr ON lr.id = (
            SELECT r.id FROM runs r
            WHERE r.server_id = t.server_id AND r.task_path = t.path AND r.status <> 'skipped'
            ORDER BY r.started_utc DESC LIMIT 1)
        LEFT JOIN runs ls ON ls.id = (
            SELECT r.id FROM runs r
            WHERE r.server_id = t.server_id AND r.task_path = t.path AND r.status IN ({StartStatuses})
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

        // Columns added after v0.1 (servers) and after v0.3 (tasks); SQLite has no ADD COLUMN IF NOT EXISTS.
        // Servers from before first_seen_utc have no enrolment time, which reads as "long ago": nothing is quiet.
        foreach (var (table, column, type) in new[]
        {
            ("servers", "quiet_since_utc", "TEXT"), ("servers", "first_seen_utc", "TEXT"),
            ("tasks", "due_utc", "TEXT"), ("tasks", "observed_utc", "TEXT"),
            ("tasks", "random_delay_s", "INTEGER"), ("tasks", "schedule_key", "TEXT"),
        })
        {
            using var check = Command(con, null, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = $name", ("$name", column));
            if ((long)check.ExecuteScalar()! == 0)
                Exec(con, null, $"ALTER TABLE {table} ADD COLUMN {column} {type}");
        }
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
                INSERT INTO servers (name, agent_version, last_seen_utc, history_enabled, first_seen_utc)
                VALUES ($name, $version, $seen, $history, $seen)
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
            var firstSeen = FirstSeen(con, tx, serverId);

            // A complete report is the full truth for this server: anything not in it no longer
            // exists. A partial one only adds and updates.
            if (!report.Partial)
            {
                using var sweep = Command(con, tx, "UPDATE tasks SET present = 0 WHERE server_id = $server",
                    ("$server", serverId));
                sweep.ExecuteNonQuery();
            }

            var reset = new List<string>();
            foreach (var t in report.Tasks)
            {
                var before = StoredResult(con, tx, serverId, t.Path);
                // "Has not run" after a real result means the task was re-created. The same value again
                // is a task that still has not run, whatever the event log says about it.
                var recreated = t.LastResult == TaskHealth.HasNotRun && before is { Result: int prev } && prev != TaskHealth.HasNotRun;
                // The newest start is read only when a due time is held: that is the one rule that needs it.
                var due = Overdue.NextDue(before?.Due, t.NextStartUtc, report.CollectedUtc, t.LastRunUtc,
                    before?.Due is null ? null : NewestRunUtc(con, tx, serverId, t.Path, StartStatuses), t.Enabled,
                    scheduleChanged: before is { } b && b.ScheduleKey != t.ScheduleKey, recreated);
                using var cmd = Command(con, tx, """
                    INSERT INTO tasks (server_id, path, name, enabled, state, run_as, author, actions, triggers,
                                       last_run_utc, last_result, next_run_utc, missed_runs, definition_xml,
                                       present, updated_utc, due_utc, observed_utc, random_delay_s, schedule_key)
                    VALUES ($server, $path, $name, $enabled, $state, $runAs, $author, $actions, $triggers,
                            $lastRun, $lastResult, $nextRun, $missed, $xml, 1, $now, $due, $observed, $randomDelay, $key)
                    ON CONFLICT (server_id, path) DO UPDATE SET
                        name = excluded.name, enabled = excluded.enabled, state = excluded.state,
                        run_as = excluded.run_as, author = excluded.author, actions = excluded.actions,
                        triggers = excluded.triggers, last_run_utc = excluded.last_run_utc,
                        last_result = excluded.last_result, next_run_utc = excluded.next_run_utc,
                        missed_runs = excluded.missed_runs, definition_xml = excluded.definition_xml,
                        present = 1, updated_utc = excluded.updated_utc, due_utc = excluded.due_utc,
                        observed_utc = excluded.observed_utc, random_delay_s = excluded.random_delay_s,
                        schedule_key = excluded.schedule_key
                    """,
                    ("$server", serverId), ("$path", t.Path), ("$name", t.Name), ("$enabled", t.Enabled),
                    ("$state", t.State), ("$runAs", t.RunAs), ("$author", t.Author), ("$actions", t.Actions),
                    ("$triggers", t.Triggers), ("$lastRun", Iso(t.LastRunUtc)), ("$lastResult", t.LastResult),
                    ("$nextRun", Iso(t.NextRunUtc)), ("$missed", t.MissedRuns), ("$xml", t.DefinitionXml),
                    ("$now", now), ("$due", Iso(due)), ("$observed", Iso(report.CollectedUtc)),
                    ("$randomDelay", t.RandomDelay is { } delay && delay >= TimeSpan.Zero ? delay.Ticks / TimeSpan.TicksPerSecond : (long?)null), ("$key", t.ScheduleKey));
                cmd.ExecuteNonQuery();
                if (!report.HistoryLogEnabled) TrackFromLastResult(con, tx, serverId, t, firstSeen);
                if (recreated) reset.Add(t.Path);
            }

            // A task that is gone, disabled or re-created ends its incident without a word.
            Exec(con, tx, """
                UPDATE incidents SET closed_utc = $now, closed_reason = 'cleared'
                WHERE server_id = $server AND closed_utc IS NULL AND task_path IN (
                    SELECT path FROM tasks WHERE server_id = $server AND (present = 0 OR enabled = 0))
                """, ("$now", now), ("$server", serverId));
            // A task that is gone owes nothing. Cleared here, after the loop has marked the reported
            // ones present again; in the sweep before it, this would wipe every held deadline.
            Exec(con, tx, "UPDATE tasks SET due_utc = NULL WHERE server_id = $server AND present = 0", ("$server", serverId));
            foreach (var path in reset)
                Exec(con, tx, "UPDATE incidents SET closed_utc = $now, closed_reason = 'cleared' WHERE server_id = $server AND task_path = $path AND closed_utc IS NULL",
                    ("$now", now), ("$server", serverId), ("$path", path));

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
                INSERT INTO servers (name, last_seen_utc, first_seen_utc) VALUES ($name, $seen, $seen)
                ON CONFLICT (name) DO UPDATE SET last_seen_utc = excluded.last_seen_utc
                RETURNING id
                """,
                ("$name", batch.Server.Trim()), ("$seen", Iso(DateTime.UtcNow))))
            {
                serverId = (long)cmd.ExecuteScalar()!;
            }
            var firstSeen = FirstSeen(con, tx, serverId);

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
                if (next is null || next == current) continue;
                var runId = SaveRun(con, tx, serverId, next);
                if (next.Status != current?.Status) TrackIncident(con, tx, serverId, next, runId, current?.Status, firstSeen);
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

            // Alerts go with the runs they describe; a delivery that never went out keeps its alert,
            // and an incident keeps its rows while anything about it is still queued.
            Exec(con, null, "DELETE FROM deliveries WHERE sent_utc IS NOT NULL AND alert_id IN (SELECT id FROM alerts WHERE created_utc < $cutoff)", ("$cutoff", runCutoff));
            Exec(con, null, "DELETE FROM alerts WHERE created_utc < $cutoff AND NOT EXISTS (SELECT 1 FROM deliveries d WHERE d.alert_id = alerts.id)", ("$cutoff", runCutoff));
            Exec(con, null, """
                DELETE FROM incidents WHERE closed_utc IS NOT NULL AND closed_utc < $cutoff
                AND NOT EXISTS (SELECT 1 FROM transitions x WHERE x.incident_id = incidents.id AND x.alert_id IS NULL)
                """, ("$cutoff", runCutoff));
            Exec(con, null, "DELETE FROM transitions WHERE incident_id NOT IN (SELECT id FROM incidents)");

            // A run an incident still points at stays, however old: the alert text and the dashboard
            // read it, and its row id would otherwise be handed to some later run. So does the newest
            // start at or after a task's due time: it is what keeps that task from reading overdue, and
            // a quiet agent sends nothing to replace it.
            Exec(con, null, $"""
                DELETE FROM runs WHERE started_utc < $cutoff AND id NOT IN (
                    SELECT opened_run_id FROM incidents WHERE opened_run_id IS NOT NULL
                    UNION SELECT closed_run_id FROM incidents WHERE closed_run_id IS NOT NULL
                    UNION SELECT proof.id FROM tasks t JOIN runs proof ON proof.id = (
                        SELECT r.id FROM runs r
                        WHERE r.server_id = t.server_id AND r.task_path = t.path
                          AND r.status IN ({StartStatuses}) AND r.started_utc >= t.due_utc
                        ORDER BY r.started_utc DESC LIMIT 1)
                    WHERE t.due_utc IS NOT NULL)
                """, ("$cutoff", runCutoff));
            Exec(con, null, "DELETE FROM events WHERE time_utc < $cutoff", ("$cutoff", eventCutoff));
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

    private static long SaveRun(SqliteConnection con, SqliteTransaction tx, long serverId, RunRecord run)
    {
        using var cmd = Command(con, tx, """
            INSERT INTO runs (server_id, task_path, run_key, started_utc, finished_utc, status, exit_code, note)
            VALUES ($server, $path, $key, $started, $finished, $status, $exit, $note)
            ON CONFLICT (server_id, run_key) DO UPDATE SET
                started_utc = excluded.started_utc, finished_utc = excluded.finished_utc,
                status = excluded.status, exit_code = excluded.exit_code, note = excluded.note
            RETURNING id
            """,
            ("$server", serverId), ("$path", run.TaskPath), ("$key", run.RunKey),
            ("$started", Iso(run.StartedUtc)), ("$finished", Iso(run.FinishedUtc)),
            ("$status", run.Status), ("$exit", run.ExitCode), ("$note", run.Note));
        return (long)cmd.ExecuteScalar()!;
    }

    // ---- incidents ----

    // Runs the incident rule on a change of run status, inside the run's own transaction.
    private static void TrackIncident(SqliteConnection con, SqliteTransaction tx, long serverId, RunRecord run, long runId,
        string? previousStatus, DateTime firstSeen)
    {
        var open = FindOpenIncident(con, tx, serverId, run.TaskPath);
        // Ordered by its start, news by its end: a run still going when the agent was enrolled and
        // failing afterwards is announced.
        var quiet = (run.FinishedUtc ?? run.StartedUtc) < firstSeen;
        switch (Incidents.Decide(previousStatus, run.Status, run.StartedUtc, open?.OpenedUtc,
            NewestRunUtc(con, tx, serverId, run.TaskPath, SuccessStatuses),
            NewestRunUtc(con, tx, serverId, run.TaskPath, ProblemStatuses)))
        {
            case IncidentChange.Open:
                var opened = OpenIncident(con, tx, serverId, run.TaskPath, runId, run.StartedUtc, run.Note);
                Transition(con, tx, opened, "open", quiet);
                break;
            case IncidentChange.Close:
                CloseIncident(con, tx, open!.Value.Id, runId, run.StartedUtc);
                Transition(con, tx, open.Value.Id, "close", quiet);
                break;
        }
    }

    // Without run history, "last run result" is all there is. A failing result from a run newer than
    // the task's last incident opens one; a success newer than the open incident closes it. The same
    // report again changes nothing, and a disabled task recovers nothing: the sweep clears it.
    private static void TrackFromLastResult(SqliteConnection con, SqliteTransaction tx, long serverId, TaskSnapshot t, DateTime firstSeen)
    {
        if (!t.Enabled || t.LastResult is not int result || t.LastRunUtc is not DateTime at) return;

        var open = FindOpenIncident(con, tx, serverId, t.Path);
        if (result == 0)
        {
            if (open is not { } o || at <= o.OpenedUtc) return;
            CloseIncident(con, tx, o.Id, null, at);
            Transition(con, tx, o.Id, "close", at < firstSeen);
        }
        else if (open is null && TaskHealth.Compute(true, null, null, result) == TaskHealth.Failing)
        {
            if (LastIncidentOpenedUtc(con, tx, serverId, t.Path) is DateTime last && at <= last) return;
            var opened = OpenIncident(con, tx, serverId, t.Path, null, at, "Last run result " + RunReducer.FormatCode(result));
            Transition(con, tx, opened, "open", at < firstSeen);
        }
    }

    private static long OpenIncident(SqliteConnection con, SqliteTransaction tx, long serverId, string path, long? runId, DateTime at, string? note)
    {
        using var cmd = Command(con, tx,
            "INSERT INTO incidents (server_id, task_path, opened_run_id, opened_utc, opened_note) VALUES ($server, $path, $run, $at, $note) RETURNING id",
            ("$server", serverId), ("$path", path), ("$run", runId), ("$at", Iso(at)), ("$note", note));
        return (long)cmd.ExecuteScalar()!;
    }

    private static void CloseIncident(SqliteConnection con, SqliteTransaction tx, long id, long? runId, DateTime at) =>
        Exec(con, tx, "UPDATE incidents SET closed_run_id = $run, closed_utc = $at, closed_reason = 'recovered' WHERE id = $id",
            ("$run", runId), ("$at", Iso(at)), ("$id", id));

    // Queues the change for the Alerter. Runs from before the server was enrolled are old news.
    private static void Transition(SqliteConnection con, SqliteTransaction tx, long incidentId, string side, bool quiet) =>
        Exec(con, tx, "INSERT INTO transitions (incident_id, side, alert_id) VALUES ($incident, $side, $alert)",
            ("$incident", incidentId), ("$side", side), ("$alert", quiet ? 0 : (int?)null));

    private static (long Id, DateTime OpenedUtc)? FindOpenIncident(SqliteConnection con, SqliteTransaction tx, long serverId, string path)
    {
        using var cmd = Command(con, tx, "SELECT id, opened_utc FROM incidents WHERE server_id = $server AND task_path = $path AND closed_utc IS NULL",
            ("$server", serverId), ("$path", path));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0), ParseIso(r.GetString(1))) : null;
    }

    private const string SuccessStatuses = "'success'";
    private const string ProblemStatuses = "'failed', 'terminated', 'timed_out', 'missed'";
    // A run that began. A skipped launch and a missed start are records of one that did not; see RunStatus.IsStart.
    private const string StartStatuses = "'running', 'success', 'failed', 'terminated', 'timed_out'";

    // From the runs, not the incidents: a success that closed nothing still makes an older failure
    // stale, and a failure that opened nothing still makes an older success no recovery.
    private static DateTime? NewestRunUtc(SqliteConnection con, SqliteTransaction tx, long serverId, string path, string statuses)
    {
        // Newest first through the task index, so the scan stops at the first row with a wanted status.
        using var cmd = Command(con, tx, $"SELECT started_utc FROM runs WHERE server_id = $server AND task_path = $path AND status IN ({statuses}) ORDER BY started_utc DESC LIMIT 1",
            ("$server", serverId), ("$path", path));
        return cmd.ExecuteScalar() is string s ? ParseIso(s) : null;
    }

    private static DateTime? LastIncidentOpenedUtc(SqliteConnection con, SqliteTransaction tx, long serverId, string path)
    {
        using var cmd = Command(con, tx, "SELECT MAX(opened_utc) FROM incidents WHERE server_id = $server AND task_path = $path",
            ("$server", serverId), ("$path", path));
        return cmd.ExecuteScalar() is string s ? ParseIso(s) : null;
    }

    private static DateTime FirstSeen(SqliteConnection con, SqliteTransaction tx, long serverId)
    {
        using var cmd = Command(con, tx, "SELECT first_seen_utc FROM servers WHERE id = $id", ("$id", serverId));
        return cmd.ExecuteScalar() is string s ? ParseIso(s) : DateTime.MinValue;
    }

    private static (int? Result, DateTime? RunUtc, DateTime? Due, string? ScheduleKey)? StoredResult(SqliteConnection con, SqliteTransaction tx, long serverId, string path)
    {
        using var cmd = Command(con, tx, "SELECT last_result, last_run_utc, due_utc, schedule_key FROM tasks WHERE server_id = $server AND path = $path",
            ("$server", serverId), ("$path", path));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (Int(r, 0), Date(r, 1), Date(r, 2), Text(r, 3)) : null;
    }

    // ---- alerts ----

    /// <summary>
    /// The first start with alerting on: what is already failing is noted without an alert, so
    /// switching alerts on announces nothing old. Returns null when done before.
    /// </summary>
    public int? InitializeAlerts()
    {
        lock (_writeLock)
        {
            using var con = Open();
            using var tx = con.BeginTransaction();
            using (var cmd = Command(con, tx, "SELECT COUNT(*) FROM meta WHERE key = 'alerts_initialized_utc'"))
                if ((long)cmd.ExecuteScalar()! > 0) return null;

            // Tasks failing before incidents existed get one now. Nothing is queued for them.
            Exec(con, tx, $"""
                INSERT INTO incidents (server_id, task_path, opened_run_id, opened_utc, opened_note)
                SELECT t.server_id, t.path, r.id, r.started_utc, r.note
                FROM tasks t
                JOIN runs r ON r.id = (
                    SELECT r2.id FROM runs r2
                    WHERE r2.server_id = t.server_id AND r2.task_path = t.path AND r2.status <> 'skipped'
                    ORDER BY r2.started_utc DESC LIMIT 1)
                WHERE t.present = 1 AND t.enabled = 1
                  AND r.status IN ({ProblemStatuses})
                  AND NOT EXISTS (SELECT 1 FROM incidents i
                                  WHERE i.server_id = t.server_id AND i.task_path = t.path AND i.closed_utc IS NULL)
                """);

            // Servers without history have no runs; their last result is the only evidence.
            var noHistory = new List<(long ServerId, string Path, DateTime? At, int Result)>();
            using (var cmd = Command(con, tx, """
                SELECT t.server_id, t.path, t.last_run_utc, t.last_result
                FROM tasks t JOIN servers s ON s.id = t.server_id
                WHERE s.history_enabled = 0 AND t.present = 1 AND t.enabled = 1 AND t.last_result IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM incidents i
                                  WHERE i.server_id = t.server_id AND i.task_path = t.path AND i.closed_utc IS NULL)
                """))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) noHistory.Add((r.GetInt64(0), r.GetString(1), Date(r, 2), Int(r, 3)!.Value));
            foreach (var (serverId, path, at, result) in noHistory)
                if (TaskHealth.Compute(true, null, null, result) == TaskHealth.Failing)
                    OpenIncident(con, tx, serverId, path, null, at ?? DateTime.UtcNow, "Last run result " + RunReducer.FormatCode(result));

            // Whatever was queued before this moment is old news.
            Exec(con, tx, "UPDATE transitions SET alert_id = 0 WHERE alert_id IS NULL");

            int failing;
            using (var cmd = Command(con, tx, "SELECT COUNT(*) FROM incidents WHERE closed_utc IS NULL"))
                failing = (int)(long)cmd.ExecuteScalar()!;
            Exec(con, tx, "INSERT INTO meta (key, value) VALUES ('alerts_initialized_utc', $now)", ("$now", Iso(DateTime.UtcNow)));
            tx.Commit();
            return failing;
        }
    }

    /// <summary>Marks every queued transition as announced to nobody. For a server with no channel configured.</summary>
    public int DiscardQueued()
    {
        lock (_writeLock)
        {
            using var con = Open();
            return Exec(con, null, "UPDATE transitions SET alert_id = 0 WHERE alert_id IS NULL");
        }
    }

    /// <summary>
    /// Builds the alerts for queued transitions and for agents gone quiet or back, with one delivery
    /// row per channel, each alert in its own transaction. Returns their subjects, for the log.
    /// Agents are judged quiet only when a cutoff is given: the caller withholds it while the
    /// server itself has not been up for long enough to know.
    /// </summary>
    public List<string> MaterializeAlerts(string[] channels, string publicUrl, DateTime? quietCutoff)
    {
        var subjects = new List<string>();
        var now = DateTime.UtcNow;
        lock (_writeLock)
        {
            using var con = Open();

            // Transitions in the order they were recorded, so a task that failed, recovered and
            // failed again reads that way. The time is when the run finished, or started if it never
            // did, or the last result's time on a server without history.
            var queued = new List<(long TransitionId, AlertContent Content, AlertFacts Facts)>();
            using (var cmd = Command(con, null, """
                SELECT x.id, x.side, i.id, i.server_id, s.name, i.task_path, i.opened_utc, i.opened_note, i.closed_utc,
                       ro.finished_utc, ro.started_utc, ro.note, ro.exit_code, rc.finished_utc, t.id
                FROM transitions x
                JOIN incidents i ON i.id = x.incident_id
                JOIN servers s ON s.id = i.server_id
                LEFT JOIN runs ro ON ro.id = i.opened_run_id
                LEFT JOIN runs rc ON rc.id = i.closed_run_id
                LEFT JOIN tasks t ON t.server_id = i.server_id AND t.path = i.task_path
                WHERE x.alert_id IS NULL
                ORDER BY x.id LIMIT 100
                """))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    var server = r.GetString(4);
                    var path = r.GetString(5);
                    var link = Link(publicUrl, r.IsDBNull(14) ? null : r.GetInt64(14));
                    var failedAt = Date(r, 9) ?? Date(r, 10) ?? Date(r, 6)!.Value;
                    if (r.GetString(1) == "open")
                    {
                        var note = Text(r, 11) ?? Text(r, 7);
                        queued.Add((r.GetInt64(0), AlertText.TaskFailing(server, path, failedAt, note, link),
                            new AlertFacts(AlertKind.TaskFailing, r.GetInt64(3), server, path, r.GetInt64(2), note, Int(r, 12), failedAt, link)));
                    }
                    else
                    {
                        var at = Date(r, 13) ?? Date(r, 8)!.Value;
                        queued.Add((r.GetInt64(0), AlertText.TaskRecovered(server, path, at, failedAt, link),
                            new AlertFacts(AlertKind.TaskRecovered, r.GetInt64(3), server, path, r.GetInt64(2), null, null, at, link)));
                    }
                }
            }
            foreach (var (transitionId, content, facts) in queued)
            {
                using var tx = con.BeginTransaction();
                var id = InsertAlert(con, tx, facts, content, channels, now);
                Exec(con, tx, "UPDATE transitions SET alert_id = $alert WHERE id = $id", ("$alert", id), ("$id", transitionId));
                tx.Commit();
                subjects.Add(content.Subject);
            }

            // Agents gone quiet, then agents back. quiet_since_utc holds the last report seen when
            // silence was noticed, so a newer last_seen_utc means the agent is reporting again.
            var gone = new List<(long Id, string Name, DateTime LastSeen)>();
            if (quietCutoff is DateTime cutoff)
            {
                using var cmd = Command(con, null,
                    "SELECT id, name, last_seen_utc FROM servers WHERE quiet_since_utc IS NULL AND last_seen_utc IS NOT NULL AND last_seen_utc < $cutoff ORDER BY name",
                    ("$cutoff", Iso(cutoff)));
                using var r = cmd.ExecuteReader();
                while (r.Read()) gone.Add((r.GetInt64(0), r.GetString(1), Date(r, 2)!.Value));
            }
            foreach (var (id, name, lastSeen) in gone)
            {
                var content = AlertText.AgentQuiet(name, lastSeen, now);
                using var tx = con.BeginTransaction();
                InsertAlert(con, tx, new AlertFacts(AlertKind.AgentQuiet, id, name, null, null, null, null, lastSeen, null), content, channels, now);
                Exec(con, tx, "UPDATE servers SET quiet_since_utc = $seen WHERE id = $id", ("$seen", Iso(lastSeen)), ("$id", id));
                tx.Commit();
                subjects.Add(content.Subject);
            }

            var back = new List<(long Id, string Name, DateTime QuietSince)>();
            using (var cmd = Command(con, null,
                "SELECT id, name, quiet_since_utc FROM servers WHERE quiet_since_utc IS NOT NULL AND last_seen_utc > quiet_since_utc ORDER BY name"))
            using (var r = cmd.ExecuteReader())
                while (r.Read()) back.Add((r.GetInt64(0), r.GetString(1), Date(r, 2)!.Value));
            foreach (var (id, name, quietSince) in back)
            {
                var content = AlertText.AgentBack(name, quietSince, now);
                using var tx = con.BeginTransaction();
                InsertAlert(con, tx, new AlertFacts(AlertKind.AgentBack, id, name, null, null, null, null, now, null), content, channels, now);
                Exec(con, tx, "UPDATE servers SET quiet_since_utc = NULL WHERE id = $id", ("$id", id));
                tx.Commit();
                subjects.Add(content.Subject);
            }
        }
        return subjects;
    }

    private static string? Link(string publicUrl, long? taskId) =>
        string.IsNullOrWhiteSpace(publicUrl) || taskId is null ? null : $"{publicUrl.TrimEnd('/')}/#task={taskId}";

    private static long InsertAlert(SqliteConnection con, SqliteTransaction tx, AlertFacts facts, AlertContent content, string[] channels, DateTime now)
    {
        long id;
        using (var cmd = Command(con, tx, """
            INSERT INTO alerts (kind, server_id, task_path, incident_id, created_utc, subject, body, json)
            VALUES ($kind, $server, $path, $incident, $now, $subject, $body, '')
            RETURNING id
            """,
            ("$kind", facts.Kind), ("$server", facts.ServerId), ("$path", facts.TaskPath), ("$incident", facts.IncidentId),
            ("$now", Iso(now)), ("$subject", content.Subject), ("$body", content.Body)))
            id = (long)cmd.ExecuteScalar()!;
        // The payload names its own id, so it is written once the row has one.
        Exec(con, tx, "UPDATE alerts SET json = $json WHERE id = $id", ("$json", facts.ToJson(id, content)), ("$id", id));
        foreach (var channel in channels)
            Exec(con, tx, "INSERT INTO deliveries (alert_id, channel) VALUES ($id, $channel)", ("$id", id), ("$channel", channel));
        return id;
    }

    /// <summary>Unsent deliveries on one channel, oldest alert first.</summary>
    public List<PendingDelivery> PendingDeliveries(string channel)
    {
        using var con = Open();
        using var cmd = Command(con, null,
            "SELECT alert_id, attempts, next_try_utc FROM deliveries WHERE channel = $channel AND sent_utc IS NULL ORDER BY alert_id LIMIT 20",
            ("$channel", channel));
        using var r = cmd.ExecuteReader();
        var list = new List<PendingDelivery>();
        while (r.Read()) list.Add(new PendingDelivery(r.GetInt64(0), channel, (int)r.GetInt64(1), Date(r, 2)));
        return list;
    }

    public AlertRow? GetAlert(long id)
    {
        using var con = Open();
        using var cmd = Command(con, null, "SELECT id, kind, subject, body, json FROM alerts WHERE id = $id", ("$id", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new AlertRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)) : null;
    }

    public void MarkSent(long alertId, string channel)
    {
        lock (_writeLock)
        {
            using var con = Open();
            Exec(con, null, "UPDATE deliveries SET sent_utc = $now WHERE alert_id = $id AND channel = $channel",
                ("$now", Iso(DateTime.UtcNow)), ("$id", alertId), ("$channel", channel));
        }
    }

    public void MarkFailed(long alertId, string channel, string error, DateTime nextTryUtc)
    {
        lock (_writeLock)
        {
            using var con = Open();
            Exec(con, null, "UPDATE deliveries SET attempts = attempts + 1, last_error = $error, next_try_utc = $next WHERE alert_id = $id AND channel = $channel",
                ("$error", error), ("$next", Iso(nextTryUtc)), ("$id", alertId), ("$channel", channel));
        }
    }

    /// <summary>Removes one delivery that is given up. The warning in the log is its record.</summary>
    public void DropDelivery(long alertId, string channel)
    {
        lock (_writeLock)
        {
            using var con = Open();
            Exec(con, null, "DELETE FROM deliveries WHERE alert_id = $id AND channel = $channel AND sent_utc IS NULL",
                ("$id", alertId), ("$channel", channel));
        }
    }

    /// <summary>Removes every delivery still to send on a channel not in the list; an empty list drops them all. Returns how many.</summary>
    public int DropUnsent(IReadOnlyList<string> channels)
    {
        lock (_writeLock)
        {
            using var con = Open();
            var keep = string.Join(", ", channels.Select((_, i) => $"$c{i}"));
            var sql = "DELETE FROM deliveries WHERE sent_utc IS NULL" + (keep.Length > 0 ? $" AND channel NOT IN ({keep})" : "");
            return Exec(con, null, sql, channels.Select((c, i) => ($"$c{i}", (object?)c)).ToArray());
        }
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

    public List<TaskRow> GetTasks(TimeSpan overdueGrace)
    {
        using var con = Open();
        using var cmd = Command(con, null, TaskColumns + " WHERE t.present = 1 ORDER BY s.name, t.path");
        using var r = cmd.ExecuteReader();
        var list = new List<TaskRow>();
        while (r.Read()) list.Add(ReadTask(r, overdueGrace));
        return list;
    }

    public TaskDetail? GetTask(long id, TimeSpan overdueGrace)
    {
        using var con = Open();

        TaskRow task;
        using (var cmd = Command(con, null, TaskColumns + " WHERE t.id = $id", ("$id", id)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return null;
            task = ReadTask(r, overdueGrace);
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

    private static TaskRow ReadTask(SqliteDataReader r, TimeSpan overdueGrace)
    {
        var enabled = r.GetInt64(4) != 0;
        var state = Text(r, 5);
        var lastResult = Int(r, 10);
        var lastRunStatus = Text(r, 13);
        // 64-bit on the way back: through Int, a long delay would wrap negative and read as early.
        var randomDelay = Overdue.Delay(r.IsDBNull(17) ? null : r.GetInt64(17));
        var overdue = Overdue.Decide(enabled, state, Date(r, 15), Date(r, 16), randomDelay, overdueGrace, Date(r, 9), Date(r, 18));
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
            Health: TaskHealth.Compute(enabled, state, lastRunStatus, lastResult, overdue),
            LastRunStatus: lastRunStatus,
            LastRunNote: Text(r, 14),
            DueUtc: Date(r, 15));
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

    private static int Exec(SqliteConnection con, SqliteTransaction? tx, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var cmd = Command(con, tx, sql, parameters);
        return cmd.ExecuteNonQuery();
    }

    private static DateTime ParseIso(string text) =>
        DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string? Iso(DateTime? value) => value is DateTime d ? Iso(d) : null;

    private static string Iso(DateTime value)
    {
        var utc = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
        return utc.ToString("O", CultureInfo.InvariantCulture);
    }

    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static int? Int(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : unchecked((int)r.GetInt64(i));

    private static DateTime? Date(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : ParseIso(r.GetString(i));
}
