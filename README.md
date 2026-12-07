# TaskFleet

One dashboard for every Windows scheduled task on every server. Working name; rename freely.

Windows Task Scheduler stays the engine. A small agent on each server reads the tasks and their
run events and reports them to a self-hosted server. Nothing about the existing tasks changes.

## What this first slice does

- Lists every task on every server in one searchable page, worst first.
- Builds real run history: start, duration, result, exit code.
- Marks a task as failing when the program exits non-zero, even though Task Scheduler calls
  that run "completed".
- Catches failures that leave "last run result" untouched: logon failures after a password
  change, missed starts, runs stopped on their time limit.
- Shows which agents have gone quiet.
- Shows tasks that have stopped running when they should.
- Sends an email or a webhook when a task starts failing, when it recovers, and when an agent
  goes quiet.

Not built yet: captured program output, git export of task definitions, user accounts.

## When to use something else

TaskFleet builds run history from the Task Scheduler event log and shows it on its own page. It is
for shops with no monitoring platform that reads Task Scheduler, or with one that sees only the last
result. If you already run Checkmk, its `windows_tasks` check reports each task's last result; the
Prometheus `windows_exporter` has a scheduled task collector that does the same. A failure followed
by a successful retry between their checks can be missed; TaskFleet records both runs from the event
log, so a task that fails every third night shows up. If the last result is enough for you, use those.

## Layout

| Path | What it is |
|---|---|
| `src/TaskFleet.Agent` | Windows service that runs on each monitored server |
| `src/TaskFleet.Server` | Web API, SQLite storage and the dashboard page |
| `src/TaskFleet.Shared` | Wire format, plus the logic that turns events into runs |
| `tests/TaskFleet.Tests` | Checks for that logic: `dotnet run --project tests/TaskFleet.Tests` |
| `tests/smoke` | Probes against a running server: `tests/smoke/run.sh` builds one and runs them |

## Build

Skip this if you only want to run it: every `v*` tag gets zips of the server and the agent on the
Releases page. To build yourself you need the .NET 10 SDK.

```powershell
dotnet publish src/TaskFleet.Server -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/server
dotnet publish src/TaskFleet.Agent  -c Release --self-contained -p:PublishSingleFile=true -o publish/agent
```

Both outputs are self-contained, so the target machines do not need .NET installed.
The server also runs on Linux; change `-r win-x64` to `-r linux-x64`.

## Set up the server

The short way: copy `publish/server` to the machine and run `.\install-server.ps1` from an
elevated PowerShell. It makes both keys, opens the port, installs the service and prints the
dashboard address. `-Uninstall` takes it out again. By hand:

1. Generate a key:

   ```powershell
   $b = New-Object byte[] 32
   [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
   [Convert]::ToBase64String($b)
   ```

2. Put it in `publish/server/appsettings.json` under `TaskFleet:IngestKey` for agents and
   `TaskFleet:DashboardKey` for people, or under `TaskFleet:ApiKey` to use one key for both. The
   server refuses to start without a key for each role, or with alert settings it cannot use.
3. Run `TaskFleet.Server.exe`, then open `http://<server>:5080` and enter the key.

To run it as a service:

```powershell
sc.exe create "TaskFleet Server" binPath= "C:\TaskFleet\Server\TaskFleet.Server.exe" start= auto
sc.exe start "TaskFleet Server"
```

The database is `data\taskfleet.db` next to the exe. Back up that one file.

## Set up an agent

The short way: copy `publish/agent` to the server and run
`.\install-agent.ps1 -ServerUrl http://<server>:5080 -ApiKey <ingest key>` from an elevated PowerShell.
`-Uninstall` takes it out again. By hand:

1. Copy `publish/agent` to the server, for example `C:\Program Files\TaskFleet\Agent`.
2. In its `appsettings.json` set `Agent:ServerUrl` and `Agent:ApiKey` (the server's ingest key).
3. Install it:

   ```powershell
   sc.exe create "TaskFleet Agent" binPath= "C:\Program Files\TaskFleet\Agent\TaskFleet.Agent.exe" start= auto
   sc.exe failure "TaskFleet Agent" reset= 86400 actions= restart/60000/restart/60000/restart/60000
   sc.exe start "TaskFleet Agent"
   ```

The service runs as LocalSystem, which it needs to see every task and read the task log.
The server appears in the dashboard within a minute. To try it without installing, run the exe
from an elevated prompt.

### Agent settings

| Setting | Default | Meaning |
|---|---|---|
| `ServerUrl` | none | Address of the TaskFleet server |
| `ApiKey` | none | The server's ingest key |
| `ServerName` | machine name | Name shown in the dashboard |
| `InventoryIntervalSeconds` | 300 | How often the full task list is sent |
| `EventPollSeconds` | 15 | How often new run events are shipped |
| `IncludeMicrosoftTasks` | false | Include the built-in tasks under `\Microsoft\` |
| `EnableHistoryLog` | true | Switch on task history if it is off (see below) |
| `SendDefinitionXml` | true | Send each task's XML, which includes its command line |

## Things to know

**Task history is off by default on Windows Server.** Run events come from the
`Microsoft-Windows-TaskScheduler/Operational` log, which Windows ships disabled. The agent
switches it on at startup unless `EnableHistoryLog` is false. That is a change to the monitored
machine, the same one as clicking "Enable All Tasks History" in Task Scheduler. With it off you
still get the task list and last result, but no run history, and the dashboard says so.

**Use HTTPS outside a lab.** The key travels in a header on every request. Put the server
behind IIS or another reverse proxy with a certificate, or give Kestrel a certificate, before
agents talk to it across a network you do not control.

**Two keys.** Agents send the ingest key; people type the dashboard key. Anyone with the
dashboard key can read every task definition, so treat it like a password. The single `ApiKey`
from v0.1 still works for both until you remove it, which is how an existing install upgrades
without touching the agents: upgrade the server, give new agents the ingest key, then drop
`ApiKey` once the old ones are moved over.

**Nothing is buffered on the agent.** If the server is down, events stay in the Windows log and
are shipped from the saved position when it returns. The server ignores events it already has,
so a re-send is harmless. The Windows log is a ring buffer; a long outage on a very busy server
can lose the oldest events. Raising that log's maximum size fixes it.

**A scan the agent could not finish does not delete anything.** If a folder or a task cannot be
read, the agent still sends what it got and marks the report partial. The server updates those
tasks and leaves the rest alone. Only a complete scan removes tasks that have gone.

**A task that stops running shows as Overdue.** Task Scheduler says when a task is next due. If a
later report from the agent, collected an hour after that time, still shows no start, the task
is Overdue until a start is recorded. The hour is `OverdueAfterMinutes`; 0 turns the check off, and
a trigger's random delay is added on top. Only tasks with a time-based trigger qualify, and only
while every trigger is enabled, because Windows lets a disabled trigger shape the next-run time;
logon, boot and event triggers owe nothing. The check is confirmed by the agent's own report,
never by the server's clock, so a quiet agent flags nothing new, and agents older than 0.4 never
flag at all. One common cause is a task set to run only when its user is logged on, on a machine
where nobody is. A run that overruns its next slot leaves that slot missed, so the task reads
Overdue from the run's end until the next start. A task re-registered on a cadence, as deployment
tools do, starts a fresh deadline each time and may never flag. A clock change can hold a deadline
an hour past a run that satisfied it, once a year, until the next run.

## Alerts

Set an email relay, a webhook, or both in the server's `appsettings.json`:

```json
"TaskFleet": {
  "PublicUrl": "http://taskfleet:5080",
  "QuietAfterMinutes": 15,
  "OverdueAfterMinutes": 60,
  "Email": { "Host": "smtp.example.com", "Port": 587, "StartTls": true, "User": "", "Password": "",
             "From": "taskfleet@example.com", "To": "ops@example.com" },
  "WebhookUrl": ""
}
```

One message when a task starts failing, one when it succeeds again, one when an agent has not
reported for `QuietAfterMinutes`, one when it is back. A task that keeps failing sends nothing more
until it recovers. Silence is counted from the server's own start as well as from the agent's last
report, so a server outage does not flag every agent quiet the moment the server is back. Where
instances of a task may overlap, only a success newer than every failure counts as a recovery.
Disabling or deleting a failing task, or re-creating it so that Task Scheduler shows it as never
run, ends its incident without a message. Email is plain text over STARTTLS on port 587;
`StartTls: false` is for a relay on your own network. Port 465, implicit TLS, is not supported. The
webhook gets a JSON POST with `id`, `kind`, `text`, `server`, `task`, `path`, `note`, `exitCode`,
`timeUtc` and `url`, and any 2xx counts as delivered. `PublicUrl` turns the task into a link that
opens its panel. Keep `QuietAfterMinutes` above the agents' inventory interval.

Delivery is at least once, except to a webhook that refuses. Messages leave in order per channel; a
channel that cannot be reached is retried after 30 seconds, then 1, 2, 5 and 10 minutes, and nothing
newer overtakes a message still waiting, so a recovery never arrives before its failure. A receiver
that is down (5xx, no connection) is retried for as long as it takes. A webhook that refuses the
message (a 3xx, or a 4xx other than 408, 425 and 429) is given up after the sixth failed attempt,
attempts during an outage included, with the status in the server log, so one bad address does not
hold every later alert. A 307 or 308 is followed for one hop, never from https down to http; the
other redirects would turn the POST into a GET and count as refusals. The log names a new address by
host only, since the rest of a webhook address is often its secret. A relay that rejects some
recipients still delivers to the rest, and the rejected ones are named in the log; one that rejects
the message outright is retried. A crash between the receiver accepting a message and the server
noting it repeats that message once. Removing a channel drops whatever was still waiting for it.

Switching alerts on in an existing install is quiet: tasks already failing are noted, not announced,
and nothing from a period with no channel configured is kept for later. An agent already silent is
announced once the server has been up for `QuietAfterMinutes`. A new agent's first report replays
the last day of its task log just as quietly: a failure still open is noted, and its recovery will
be announced. A run that was still going at enrolment and fails afterwards is announced. An agent
enrolled before an outage has its backlog announced when it catches up.

`TaskFleet.Server.exe --test-alert` sends one sample failure through every configured channel and
exits 0 if all accepted it. A setting the server would refuse to start on is printed in one line
instead. `--check-settings`, with an optional path to a settings file, does that check without
sending anything; the installer runs it on the new version before it touches the old service.

## How runs are built

The agent ships raw events and the server assembles them, so the logic can change without
redeploying agents. `RunReducer` in `TaskFleet.Shared` holds the rules:

| Event | Meaning | Effect on the run |
|---|---|---|
| 100, 200 | Task or action started | Run is running |
| 201 | Action finished with an exit code | Non-zero marks the run failed |
| 102 | Task completed | Success if nothing failed before it |
| 101, 103, 202, 203 | Task or action failed to start, or failed | Failed |
| 104 | Logon failure, logged next to the 101 of the same attempt | Failed, in the same run as the 101 |
| 111 | Stopped by a user | Stopped |
| 329 | Stopped on its time limit | Timed out |
| 153 | Missed its scheduled start | Missed |
| 322 | Launch refused, previous run still going | Skipped |

The first problem on a run sticks: later events never turn a failed run back into a success.

Event 104 is the odd one. It has no task name field and no instance id: the task path is in a field
called `UserName`, and the only link to the 101 is the correlation id in the record header. The
parser takes both from there. Event 153 has no instance id at all and nothing to pair with, so each
missed start is a run of its own.

## Status of this code

Early. One server and one agent have run together, on one Windows machine, for one evening.

Checked: the run-building rules, the schedule wording and the alert rules (222 checks in `tests`), the server's
API and SQL end to end against a real SQLite database, the dashboard in a browser, and the agent
on a real Windows machine. It listed the tasks, read the task log, shipped the backlog of events,
and the dashboard showed one real failure that Task Scheduler itself reported as "completed".
Records from that machine's log, including a real logon failure and a real missed start, are in
the checks. Alerts have been delivered to a webhook sink and to Mailpit by the smoke run, not yet
to a real mailbox. The install scripts have been run for a first install and for the upgrade to 0.2.

Not yet checked:

- More than one agent at a time, and servers with thousands of tasks or a very busy task log.
- Windows Server editions. The one machine so far was a desktop Windows VM.
- Non-English Windows. The schedule text is built from each trigger's fields rather than the
  system's wording, which should make it read the same everywhere, but nobody has looked.
- Email through a real relay with STARTTLS and a password.
- Overdue on a real schedule. The rule is checked with synthetic reports; the first real run is the VM.
