using TaskFleet.Shared;

var failures = 0;
var checks = 0;

void Check(string name, object? actual, object? expected)
{
    checks++;
    if (Equals(actual, expected)) return;
    failures++;
    Console.WriteLine($"FAIL {name}: expected {expected ?? "null"}, got {actual ?? "null"}");
}

var t0 = new DateTime(2026, 11, 12, 3, 0, 0, DateTimeKind.Utc);
long record = 1000;
const string Path = @"\Ops\NightlyExport";
const string Instance = "7F3C2A10-AAAA-BBBB-CCCC-000000000001";

TaskEvent Ev(int id, int seconds, string? instance = Instance, int? result = null) =>
    new(record++, id, t0.AddSeconds(seconds), Path, instance, result, null, null);

// Replays events the way the server does: each event is applied to the run stored under its key.
Dictionary<string, RunRecord> Replay(params TaskEvent[] events)
{
    var runs = new Dictionary<string, RunRecord>();
    foreach (var e in events)
    {
        var key = RunReducer.KeyFor(e);
        var next = RunReducer.Apply(runs.GetValueOrDefault(key), e);
        if (next is not null) runs[key] = next;
    }
    return runs;
}

// A normal run: started, action started, action finished with 0, task completed.
{
    var runs = Replay(Ev(100, 0), Ev(200, 1), Ev(201, 95, result: 0), Ev(102, 95));
    Check("clean run: one run", runs.Count, 1);
    var run = runs.Values.Single();
    Check("clean run: status", run.Status, RunStatus.Success);
    Check("clean run: exit code", run.ExitCode, 0);
    Check("clean run: started", run.StartedUtc, t0);
    Check("clean run: finished", run.FinishedUtc, t0.AddSeconds(95));
    Check("clean run: no note", run.Note, null);
}

// The case Task Scheduler hides: the task "completed" but the program exited with 1.
{
    var run = Replay(Ev(100, 0), Ev(200, 1), Ev(201, 30, result: 1), Ev(102, 30)).Values.Single();
    Check("nonzero exit: status", run.Status, RunStatus.Failed);
    Check("nonzero exit: exit code", run.ExitCode, 1);
    Check("nonzero exit: note", run.Note, "Action exited with code 1");
}

// Two actions, the second fails. A later clean event must not turn it back into a success.
{
    var run = Replay(Ev(100, 0), Ev(201, 10, result: 0), Ev(201, 20, result: 2), Ev(201, 25, result: 0), Ev(102, 26))
        .Values.Single();
    Check("multi action: status", run.Status, RunStatus.Failed);
    Check("multi action: first failure kept", run.ExitCode, 2);
    Check("multi action: finished at failure", run.FinishedUtc, t0.AddSeconds(20));
}

// Still running: no completion event yet.
{
    var run = Replay(Ev(100, 0), Ev(200, 1)).Values.Single();
    Check("in progress: status", run.Status, RunStatus.Running);
    Check("in progress: not finished", run.FinishedUtc, null);
}

// Logon failure after a password change. No instance was created.
{
    var run = Replay(Ev(104, 0, instance: null, result: unchecked((int)0x8007052E))).Values.Single();
    Check("logon failure: status", run.Status, RunStatus.Failed);
    Check("logon failure: note", run.Note, "Logon failed for the run-as account (0x8007052E)");
    Check("logon failure: finished", run.FinishedUtc, t0);
}

// A launch refused because the previous run is still going. The event names the running
// instance, which must be left alone.
{
    var runs = Replay(Ev(100, 0), Ev(322, 600), Ev(201, 900, result: 0), Ev(102, 900));
    Check("overlap: two runs", runs.Count, 2);
    Check("overlap: original succeeds", runs[RunReducer.KeyFor(Ev(100, 0))].Status, RunStatus.Success);
    Check("overlap: one skipped", runs.Values.Count(r => r.Status == RunStatus.Skipped), 1);
}

// Stopped by a user, then the usual completion event follows.
{
    var run = Replay(Ev(100, 0), Ev(111, 40), Ev(102, 41)).Values.Single();
    Check("terminated: status", run.Status, RunStatus.Terminated);
    Check("terminated: finished at stop", run.FinishedUtc, t0.AddSeconds(40));
}

// Time limit reached.
Check("timeout: status", Replay(Ev(100, 0), Ev(329, 7200)).Values.Single().Status, RunStatus.TimedOut);

// Missed schedule.
Check("missed: status", Replay(Ev(153, 0, instance: null)).Values.Single().Status, RunStatus.Missed);

// Events arriving out of order across batches: the start time is still the earliest.
{
    var run = Replay(Ev(201, 50, result: 0), Ev(100, 0), Ev(102, 51)).Values.Single();
    Check("out of order: started", run.StartedUtc, t0);
    Check("out of order: status", run.Status, RunStatus.Success);
}

// The same instance id in different casing or with braces stripped is one run.
Check("key: case insensitive",
    RunReducer.KeyFor(Ev(100, 0, instance: Instance.ToLowerInvariant())), RunReducer.KeyFor(Ev(102, 5)));

// Events that are not about runs are ignored by the reducer.
Check("registration event ignored", RunReducer.Apply(null, Ev(106, 0)), null);

// Exit code formatting.
Check("format: small", RunReducer.FormatCode(1), "1");
Check("format: hresult", RunReducer.FormatCode(unchecked((int)0x80070002)), "0x80070002");
Check("format: scheduler status", RunReducer.FormatCode(0x41303), "0x00041303");

// Health shown in the fleet list.
Check("health: disabled wins", TaskHealth.Compute(false, "Disabled", RunStatus.Failed, 1), TaskHealth.Disabled);
Check("health: running state", TaskHealth.Compute(true, "Running", RunStatus.Success, 0), TaskHealth.Running);
Check("health: failed run", TaskHealth.Compute(true, "Ready", RunStatus.Failed, 0), TaskHealth.Failing);
Check("health: skipped run falls back to last result", TaskHealth.Compute(true, "Ready", RunStatus.Skipped, 0), TaskHealth.Ok);
Check("health: success", TaskHealth.Compute(true, "Ready", RunStatus.Success, 0), TaskHealth.Ok);
Check("health: no history, clean result", TaskHealth.Compute(true, "Ready", null, 0), TaskHealth.Ok);
Check("health: no history, bad result", TaskHealth.Compute(true, "Ready", null, 1), TaskHealth.Failing);
Check("health: never run", TaskHealth.Compute(true, "Ready", null, 0x41303), TaskHealth.NeverRun);
Check("health: no data", TaskHealth.Compute(true, "Ready", null, null), TaskHealth.NeverRun);
Check("health: overdue outranks a clean result", TaskHealth.Compute(true, "Ready", RunStatus.Success, 0, overdue: true), TaskHealth.Overdue);
Check("health: overdue outranks never run", TaskHealth.Compute(true, "Ready", null, 0x41303, overdue: true), TaskHealth.Overdue);
Check("health: a failure outranks overdue", TaskHealth.Compute(true, "Ready", RunStatus.Failed, 0, overdue: true), TaskHealth.Failing);
Check("start: a skipped launch is not one", RunStatus.IsStart(RunStatus.Skipped), false);
Check("start: a missed start is not one", RunStatus.IsStart(RunStatus.Missed), false);
Check("start: a failed run is one", RunStatus.IsStart(RunStatus.Failed), true);

// Schedule wording. The agent builds it from each trigger's properties; these are the pieces.
Check("span: seconds", ScheduleText.Span(TimeSpan.FromSeconds(30)), "30 s");
Check("span: minutes", ScheduleText.Span(TimeSpan.FromMinutes(5)), "5 min");
Check("span: hours", ScheduleText.Span(TimeSpan.FromHours(7)), "7 h");
Check("span: hours and minutes", ScheduleText.Span(new TimeSpan(3, 30, 0)), "3 h 30 min");
Check("span: minutes and seconds", ScheduleText.Span(new TimeSpan(0, 1, 30)), "1 min 30 s");
Check("span: one day", ScheduleText.Span(TimeSpan.FromDays(1)), "1 day");
Check("span: days", ScheduleText.Span(TimeSpan.FromDays(2)), "2 days");
Check("span: a day and a half stays in hours", ScheduleText.Span(TimeSpan.FromHours(36)), "36 h");
Check("every: day", ScheduleText.Every(TimeSpan.FromDays(1)), "every day");
Check("every: hour", ScheduleText.Every(TimeSpan.FromHours(1)), "every hour");
Check("every: minute", ScheduleText.Every(TimeSpan.FromMinutes(1)), "every minute");
Check("every: hours", ScheduleText.Every(TimeSpan.FromHours(7)), "every 7 h");
Check("every: mixed", ScheduleText.Every(new TimeSpan(3, 30, 0)), "every 3 h 30 min");
Check("stamp", ScheduleText.Stamp(new DateTime(2026, 11, 17, 21, 4, 0)), "2026-11-17 21:04");
Check("clock", ScheduleText.Clock(new DateTime(2026, 11, 17, 14, 37, 0)), "14:37");
// A repeating clock reads in the reporting machine's current offset. Both offsets here are synthetic.
{
    var winter = TimeSpan.FromHours(-8);
    var today = TimeSpan.FromHours(-7);
    var wall = new DateTime(2022, 11, 18, 20, 25, 33);
    var local = DateTime.SpecifyKind(wall, DateTimeKind.Local);
    Check("boundary: explicit offset parsed in the old local offset",
        ScheduleText.Clock(ScheduleText.BoundaryTime(local, winter, today)), "21:25");
    Check("boundary: bare wall clock", ScheduleText.BoundaryTime(wall, winter, today), wall);

    var utc = new DateTime(2030, 1, 1, 2, 10, 0, DateTimeKind.Utc);
    var evening = ScheduleText.BoundaryTime(utc, winter, today);
    Check("boundary: Z clock", ScheduleText.Clock(evening), "19:10");
    Check("boundary: Z stamp crosses into the previous year", ScheduleText.Stamp(evening), "2029-12-31 19:10");
    Check("describe: until takes the date given", ScheduleText.Describe("Daily at 19:10", null, null, null, evening, true),
        "Daily at 19:10, until 2029-12-31");
    var east = TimeSpan.FromMinutes(345);
    var late = new DateTime(2029, 12, 31, 20, 30, 0, DateTimeKind.Utc);
    Check("boundary: fractional positive offset crosses into next year",
        ScheduleText.Stamp(ScheduleText.BoundaryTime(late, winter, east)), "2030-01-01 02:15");

    var monday = new DateTimeOffset(2029, 1, 1, 2, 10, 0, TimeSpan.Zero);
    Check("calendar: Monday UTC is Sunday locally",
        ScheduleText.Calendar("Weekly on Mon", "", monday, monday.ToOffset(today).DateTime),
        "Weekly on Mon at 02:10 UTC (19:10 local, previous day)");
    var first = new DateTimeOffset(2030, 1, 1, 2, 10, 0, TimeSpan.FromHours(3));
    Check("calendar: preserve the selected month and day when the local date is in December",
        ScheduleText.Calendar("Monthly on day 1", " in Jan", first, first.ToOffset(today).DateTime),
        "Monthly on day 1 at 02:10 UTC+03:00 in Jan (16:10 local, previous day)");
    Check("calendar: same date takes the local clock", ScheduleText.Calendar("Weekly on Mon", "", monday,
        monday.ToOffset(east).DateTime), "Weekly on Mon at 07:55");
}
Check("describe: repeat",
    ScheduleText.Describe("Once at 1992-05-01 01:00", null, null, TimeSpan.FromDays(1), null, true),
    "Once at 1992-05-01 01:00, then every day");
Check("describe: repeat and expiry",
    ScheduleText.Describe("At log on of any user", null, null, new TimeSpan(3, 30, 0), new DateTime(2032, 5, 2, 8, 0, 0), true),
    "At log on of any user, then every 3 h 30 min, until 2032-05-02");
Check("describe: delay", ScheduleText.Describe("At startup", TimeSpan.FromSeconds(30), null, null, null, true), "At startup, after 30 s");
Check("describe: disabled", ScheduleText.Describe("Daily at 14:37", null, null, null, null, false), "Daily at 14:37 (disabled)");
Check("describe: zero spans are ignored", ScheduleText.Describe("Daily at 14:37", TimeSpan.Zero, null, TimeSpan.Zero, null, true), "Daily at 14:37");
Check("describe: random delay", ScheduleText.Describe("Once at 1992-05-01 01:00", null, TimeSpan.FromHours(4), TimeSpan.FromDays(1), null, true),
    "Once at 1992-05-01 01:00, random delay up to 4 h, then every day");
Check("describe: fixed delay reads as before", ScheduleText.Describe("At log on of CONTOSO\\svc-export", TimeSpan.FromMinutes(10), null, null, null, true),
    "At log on of CONTOSO\\svc-export, after 10 min");
Check("describe: both delays", ScheduleText.Describe("Daily at 14:37", TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), null, null, true),
    "Daily at 14:37, after 5 min, random delay up to 1 h");
Check("describe: zero random delay is ignored", ScheduleText.Describe("Daily at 14:37", null, TimeSpan.Zero, null, null, true), "Daily at 14:37");
Check("elapsed: under a minute", ScheduleText.Elapsed(TimeSpan.FromSeconds(45)), "under a minute");
Check("elapsed: a clock step back is under a minute too", ScheduleText.Elapsed(TimeSpan.FromSeconds(-5)), "under a minute");
Check("elapsed: exactly a minute", ScheduleText.Elapsed(TimeSpan.FromMinutes(1)), "1 min");
Check("elapsed: seconds dropped", ScheduleText.Elapsed(new TimeSpan(0, 17, 34)), "17 min");
Check("elapsed: hours and minutes", ScheduleText.Elapsed(new TimeSpan(15, 34, 34)), "15 h 34 min");
Check("elapsed: days and hours, nothing smaller", ScheduleText.Elapsed(new TimeSpan(2, 4, 7, 9)), "2 days 4 h");
Check("elapsed: one day exactly", ScheduleText.Elapsed(TimeSpan.FromDays(1)), "1 day");

// Real records from a Windows machine, captured 2026-12-03, with the machine and account names
// changed. The field names are what the log writes, which is not always what the documentation says.
{
    TaskEvent? Parse(string xml, bool microsoft = false) =>
        EventXml.ToTaskEvent(System.Xml.Linq.XElement.Parse(xml), microsoft);

    // A task whose run-as password had changed: 104 and 101 within a millisecond of each other.
    const string Logon104 = """
        <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
          <System><Provider Name='Microsoft-Windows-TaskScheduler' Guid='{de7b24ea-73c8-4a09-985d-5bdadcfa9017}'/>
            <EventID>104</EventID><Version>0</Version><Level>2</Level><Task>104</Task><Opcode>0</Opcode>
            <Keywords>0x8000000000000000</Keywords><TimeCreated SystemTime='2026-12-03T21:16:09.252759600Z'/>
            <EventRecordID>1350774</EventRecordID><Correlation ActivityID='{816c326d-3159-4936-985b-e1ff7d2510e7}'/>
            <Execution ProcessID='1076' ThreadID='16428'/><Channel>Microsoft-Windows-TaskScheduler/Operational</Channel>
            <Computer>win-test01</Computer><Security UserID='S-1-5-18'/></System>
          <EventData Name='LogonFailureEvent'><Data Name='UserName'>\Ops\BadLogon</Data>
            <Data Name='ErrorDescription'>LogonUserExEx</Data><Data Name='ResultCode'>2147943726</Data></EventData>
        </Event>
        """;
    const string Start101 = """
        <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
          <System><Provider Name='Microsoft-Windows-TaskScheduler' Guid='{de7b24ea-73c8-4a09-985d-5bdadcfa9017}'/>
            <EventID>101</EventID><Version>0</Version><Level>2</Level><Task>101</Task><Opcode>101</Opcode>
            <Keywords>0x8000000000000001</Keywords><TimeCreated SystemTime='2026-12-03T21:16:09.253032500Z'/>
            <EventRecordID>1350775</EventRecordID><Correlation ActivityID='{816c326d-3159-4936-985b-e1ff7d2510e7}'/>
            <Execution ProcessID='1076' ThreadID='16428'/><Channel>Microsoft-Windows-TaskScheduler/Operational</Channel>
            <Computer>win-test01</Computer><Security UserID='S-1-5-18'/></System>
          <EventData Name='TaskStartFailedEvent'><Data Name='TaskName'>\Ops\BadLogon</Data>
            <Data Name='UserContext'>WIN-TEST01\tftest</Data><Data Name='ResultCode'>2147943726</Data></EventData>
        </Event>
        """;
    // A built-in task, to check the filter.
    const string Microsoft100 = """
        <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
          <System><Provider Name='Microsoft-Windows-TaskScheduler' Guid='{de7b24ea-73c8-4a09-985d-5bdadcfa9017}'/>
            <EventID>100</EventID><Version>0</Version><Level>4</Level><Task>100</Task><Opcode>1</Opcode>
            <Keywords>0x8000000000000001</Keywords><TimeCreated SystemTime='2026-12-03T21:15:56.019283500Z'/>
            <EventRecordID>1350772</EventRecordID><Correlation ActivityID='{ffa5de84-d772-43c1-9b8a-1f3278e2249a}'/>
            <Execution ProcessID='1076' ThreadID='16428'/><Channel>Microsoft-Windows-TaskScheduler/Operational</Channel>
            <Computer>win-test01</Computer><Security UserID='S-1-5-18'/></System>
          <EventData Name='TaskStartEvent'><Data Name='TaskName'>\Microsoft\Windows\PI\Secure-Boot-Update</Data>
            <Data Name='UserContext'>NT AUTHORITY\SYSTEM</Data><Data Name='InstanceId'>{ffa5de84-d772-43c1-9b8a-1f3278e2249a}</Data></EventData>
        </Event>
        """;
    // One clean run of a user's task, start to finish.
    const string Start100 = """
        <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
          <System><Provider Name='Microsoft-Windows-TaskScheduler' Guid='{de7b24ea-73c8-4a09-985d-5bdadcfa9017}'/>
            <EventID>100</EventID><Version>0</Version><Level>4</Level><Task>100</Task><Opcode>1</Opcode>
            <Keywords>0x8000000000000001</Keywords><TimeCreated SystemTime='2026-12-03T21:09:56.015886200Z'/>
            <EventRecordID>1350742</EventRecordID><Correlation ActivityID='{eefc8875-7f6b-4efc-a77b-de0970672a70}'/>
            <Execution ProcessID='1076' ThreadID='19656'/><Channel>Microsoft-Windows-TaskScheduler/Operational</Channel>
            <Computer>win-test01</Computer><Security UserID='S-1-5-18'/></System>
          <EventData Name='TaskStartEvent'><Data Name='TaskName'>\User_Feed_Synchronization-{03E3AE93-96AF-4FEE-84FE-3E132EEC85FE}</Data>
            <Data Name='UserContext'>CORP\denys</Data><Data Name='InstanceId'>{eefc8875-7f6b-4efc-a77b-de0970672a70}</Data></EventData>
        </Event>
        """;
    const string Done102 = """
        <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
          <System><Provider Name='Microsoft-Windows-TaskScheduler' Guid='{de7b24ea-73c8-4a09-985d-5bdadcfa9017}'/>
            <EventID>102</EventID><Version>0</Version><Level>4</Level><Task>102</Task><Opcode>2</Opcode>
            <Keywords>0x8000000000000001</Keywords><TimeCreated SystemTime='2026-12-03T21:10:00.146436500Z'/>
            <EventRecordID>1350746</EventRecordID><Correlation ActivityID='{eefc8875-7f6b-4efc-a77b-de0970672a70}'/>
            <Execution ProcessID='1076' ThreadID='19656'/><Channel>Microsoft-Windows-TaskScheduler/Operational</Channel>
            <Computer>win-test01</Computer><Security UserID='S-1-5-18'/></System>
          <EventData Name='TaskSuccessEvent'><Data Name='TaskName'>\User_Feed_Synchronization-{03E3AE93-96AF-4FEE-84FE-3E132EEC85FE}</Data>
            <Data Name='UserContext'>CORP\denys</Data><Data Name='InstanceId'>{eefc8875-7f6b-4efc-a77b-de0970672a70}</Data></EventData>
        </Event>
        """;

    // A missed start. No instance id: the Correlation element is empty and the data block holds
    // only the task name, so the run is keyed by record.
    const string Missed153 = """
        <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'>
          <System><Provider Name='Microsoft-Windows-TaskScheduler' Guid='{de7b24ea-73c8-4a09-985d-5bdadcfa9017}'/>
            <EventID>153</EventID><Version>0</Version><Level>3</Level><Task>153</Task><Opcode>0</Opcode>
            <Keywords>0x8000000000000000</Keywords><TimeCreated SystemTime='2026-12-03T21:24:47.700870600Z'/>
            <EventRecordID>1350786</EventRecordID><Correlation/>
            <Execution ProcessID='1076' ThreadID='21624'/><Channel>Microsoft-Windows-TaskScheduler/Operational</Channel>
            <Computer>win-test01</Computer><Security UserID='S-1-5-18'/></System>
          <EventData Name='MissedTaskRejected'><Data Name='TaskName'>\Ops\Missed</Data></EventData>
        </Event>
        """;

    var e101 = Parse(Start101);
    Check("real 101: task path", e101?.TaskPath, @"\Ops\BadLogon");
    Check("real 101: record id", e101?.RecordId, 1350775L);
    Check("real 101: time", e101?.TimeUtc, new DateTime(2026, 12, 3, 21, 16, 9, 253, DateTimeKind.Utc).AddTicks(325));
    Check("real 101: time is UTC", e101?.TimeUtc.Kind, DateTimeKind.Utc);
    Check("real 101: instance is the correlation id", e101?.InstanceId, "816c326d-3159-4936-985b-e1ff7d2510e7");
    Check("real 101: result code", e101?.ResultCode, unchecked((int)0x8007052E));
    Check("real 101: user context", e101?.UserContext, @"WIN-TEST01\tftest");

    var e104 = Parse(Logon104);
    Check("real 104: task path is in the UserName field", e104?.TaskPath, @"\Ops\BadLogon");
    Check("real 104: same instance as the 101", e104?.InstanceId, e101?.InstanceId);
    Check("real 104: no user context", e104?.UserContext, null);
    Check("real 104: result code", e104?.ResultCode, unchecked((int)0x8007052E));

    if (e101 is not null && e104 is not null)
    {
        var pair = Replay(e104, e101);
        Check("real logon failure: one run for the pair", pair.Count, 1);
        var run = pair.Values.Single();
        Check("real logon failure: status", run.Status, RunStatus.Failed);
        Check("real logon failure: note", run.Note, "Logon failed for the run-as account (0x8007052E)");
        Check("real logon failure: exit code", run.ExitCode, unchecked((int)0x8007052E));
        Check("real logon failure: 101 alone says the same", Replay(e101).Values.Single().Note, run.Note);
    }
    else
    {
        Check("real logon failure: both records parsed", false, true);
    }

    Check("real 100: built-in task dropped", Parse(Microsoft100), null);
    Check("real 100: built-in task kept when asked", Parse(Microsoft100, microsoft: true)?.TaskPath, @"\Microsoft\Windows\PI\Secure-Boot-Update");

    var e100 = Parse(Start100);
    var e102 = Parse(Done102);
    Check("real 100: instance", e100?.InstanceId, "eefc8875-7f6b-4efc-a77b-de0970672a70");
    Check("real 102: user context", e102?.UserContext, @"CORP\denys");
    if (e100 is not null && e102 is not null)
    {
        var clean = Replay(e100, e102).Values.Single();
        Check("real clean run: status", clean.Status, RunStatus.Success);
        Check("real clean run: started", clean.StartedUtc, new DateTime(2026, 12, 3, 21, 9, 56, 15, DateTimeKind.Utc).AddTicks(8862));
        Check("real clean run: finished", clean.FinishedUtc, new DateTime(2026, 12, 3, 21, 10, 0, 146, DateTimeKind.Utc).AddTicks(4365));
    }
    else
    {
        Check("real clean run: both records parsed", false, true);
    }

    var e153 = Parse(Missed153);
    Check("real 153: task path", e153?.TaskPath, @"\Ops\Missed");
    Check("real 153: record id", e153?.RecordId, 1350786L);
    Check("real 153: time", e153?.TimeUtc, new DateTime(2026, 12, 3, 21, 24, 47, 700, DateTimeKind.Utc).AddTicks(8706));
    Check("real 153: no instance id", e153?.InstanceId, null);
    Check("real 153: no result code", e153?.ResultCode, null);
    Check("real 153: no user context", e153?.UserContext, null);
    if (e153 is not null)
    {
        Check("real 153: keyed by record", RunReducer.KeyFor(e153).StartsWith("evt-1350786-"), true);
        var missed = Replay(e153).Values.Single();
        Check("real missed start: status", missed.Status, RunStatus.Missed);
        Check("real missed start: note", missed.Note, "Missed its scheduled start");
        Check("real missed start: started at the event time", missed.StartedUtc, e153.TimeUtc);
        Check("real missed start: finished at the same time", missed.FinishedUtc, e153.TimeUtc);
        Check("real missed start: no exit code", missed.ExitCode, null);
    }
    else
    {
        Check("real missed start: record parsed", false, true);
    }
}

// Incidents: one open incident per task, opened by the first failing run, closed by the next success.
{
    var open = new DateTime(2026, 12, 4, 3, 0, 0, DateTimeKind.Utc);
    var later = open.AddHours(1);
    var earlier = open.AddHours(-1);
    Check("incident: first failure opens", Incidents.Decide(RunStatus.Running, RunStatus.Failed, open, null, null, null), IncidentChange.Open);
    Check("incident: a new run that is already missed opens", Incidents.Decide(null, RunStatus.Missed, open, null, null, null), IncidentChange.Open);
    Check("incident: stopped opens", Incidents.Decide(RunStatus.Running, RunStatus.Terminated, open, null, null, null), IncidentChange.Open);
    Check("incident: timed out opens", Incidents.Decide(RunStatus.Running, RunStatus.TimedOut, open, null, null, null), IncidentChange.Open);
    Check("incident: another failure while open changes nothing", Incidents.Decide(RunStatus.Running, RunStatus.Failed, later, open, null, null), IncidentChange.None);
    Check("incident: the same status again changes nothing", Incidents.Decide(RunStatus.Failed, RunStatus.Failed, open, open, null, null), IncidentChange.None);
    Check("incident: success after the failure closes", Incidents.Decide(RunStatus.Running, RunStatus.Success, later, open, null, null), IncidentChange.Close);
    Check("incident: success with nothing open changes nothing", Incidents.Decide(RunStatus.Running, RunStatus.Success, later, null, null, null), IncidentChange.None);
    Check("incident: an older success does not close", Incidents.Decide(RunStatus.Running, RunStatus.Success, earlier, open, null, null), IncidentChange.None);
    Check("incident: a late failure from before the newest success is ignored", Incidents.Decide(RunStatus.Running, RunStatus.Failed, earlier, null, open, null), IncidentChange.None);
    Check("incident: the newest success counts even when it closed nothing", Incidents.Decide(RunStatus.Running, RunStatus.Failed, earlier, null, open, null), IncidentChange.None);
    Check("incident: a failure after the newest success opens", Incidents.Decide(RunStatus.Running, RunStatus.Failed, later, null, open, null), IncidentChange.Open);
    Check("incident: a success older than the newest failure does not close", Incidents.Decide(RunStatus.Running, RunStatus.Success, open, earlier, null, later), IncidentChange.None);
    Check("incident: a success newer than every failure closes", Incidents.Decide(RunStatus.Running, RunStatus.Success, later, earlier, null, open), IncidentChange.Close);
    Check("incident: running changes nothing", Incidents.Decide(null, RunStatus.Running, open, null, null, null), IncidentChange.None);
    Check("incident: skipped changes nothing", Incidents.Decide(null, RunStatus.Skipped, open, open, null, null), IncidentChange.None);
}

// Overdue: the due time remembered after a report, and whether it has been missed. Times are the
// agent's; the server's clock never enters.
{
    var d1 = new DateTime(2030, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    var d2 = d1.AddDays(1);
    var before = d1.AddHours(-1);
    var after = d1.AddMinutes(90);
    var hour = TimeSpan.FromHours(1);
    var none = TimeSpan.Zero;
    Check("due: first report takes the next start", Overdue.NextDue(null, d1, before, null, null, true, false, false), d1);
    Check("due: nothing vouched, nothing owed", Overdue.NextDue(d1, null, after, null, null, true, false, false), null);
    Check("due: no observation time, nothing owed", Overdue.NextDue(d1, d2, null, null, null, true, false, false), null);
    Check("due: disabled owes nothing", Overdue.NextDue(d1, d2, after, null, null, false, false, false), null);
    Check("due: held until a start", Overdue.NextDue(d1, d2, after, d1.AddDays(-1), null, true, false, false), d1);
    Check("due: the scheduler's last run clears it", Overdue.NextDue(d1, d2, after, d1.AddSeconds(5), null, true, false, false), d2);
    Check("due: a run row clears it", Overdue.NextDue(d1, d2, after, null, d1.AddSeconds(2), true, false, false), d2);
    Check("due: held through a walk that straddled the start", Overdue.NextDue(d1, d2, d1.AddSeconds(-5), d1.AddDays(-1), null, true, false, false), d1);
    Check("due: a schedule edit starts fresh", Overdue.NextDue(d1, d1.AddHours(5), d1.AddMinutes(5), d1.AddDays(-1), null, true, true, false), d1.AddHours(5));
    Check("due: a re-created task starts fresh", Overdue.NextDue(d1, d2, after, null, null, true, false, true), d2);
    Check("due: still ahead and unchanged is held, not followed", Overdue.NextDue(d2, d2.AddHours(1), d1, null, null, true, false, false), d2);

    Check("overdue: confirmed after the grace", Overdue.Decide(true, "Ready", d1, after, none, hour, d1.AddDays(-1), null), true);
    Check("overdue: not before the grace is up", Overdue.Decide(true, "Ready", d1, d1.AddMinutes(30), none, hour, d1.AddDays(-1), null), false);
    Check("overdue: an observation before the start", Overdue.Decide(true, "Ready", d1, before, none, hour, null, null), false);
    Check("overdue: the random delay extends the grace", Overdue.Decide(true, "Ready", d1, after, TimeSpan.FromHours(4), hour, null, null), false);
    Check("overdue: grace 0 turns it off", Overdue.Decide(true, "Ready", d1, after, none, none, null, null), false);
    Check("overdue: unknown random delay turns it off", Overdue.Decide(true, "Ready", d1, after, null, hour, null, null), false);
    Check("overdue: the scheduler's last run clears it", Overdue.Decide(true, "Ready", d1, after, none, hour, d1.AddSeconds(5), null), false);
    Check("overdue: a run row clears it", Overdue.Decide(true, "Ready", d1, after, none, hour, null, d1.AddSeconds(1)), false);
    Check("overdue: running is not overdue", Overdue.Decide(true, "Running", d1, after, none, hour, null, null), false);
    Check("overdue: disabled is not overdue", Overdue.Decide(false, "Disabled", d1, after, none, hour, null, null), false);
    Check("overdue: no due time", Overdue.Decide(true, "Ready", null, after, none, hour, null, null), false);
    // A date the agent should never send must not take the whole task list down with it.
    Check("overdue: a far-off due time does not throw", Overdue.Decide(true, "Ready", DateTime.MaxValue, after, none, hour, null, null), false);
    Check("overdue: a huge random delay does not throw", Overdue.Decide(true, "Ready", d1, after, TimeSpan.MaxValue, hour, null, null), false);
    Check("overdue: a negative random delay is unknown", Overdue.Decide(true, "Ready", d1, after, TimeSpan.FromSeconds(-1), hour, null, null), false);
    // The delay stretches the grace, it does not switch the check off: at the boundary, and either side of it.
    Check("overdue: past grace plus delay", Overdue.Decide(true, "Ready", d1, d1.AddHours(5).AddMinutes(1), TimeSpan.FromHours(4), hour, null, null), true);
    Check("overdue: exactly at grace plus delay", Overdue.Decide(true, "Ready", d1, d1.AddHours(5), TimeSpan.FromHours(4), hour, null, null), true);
    Check("overdue: a second before that", Overdue.Decide(true, "Ready", d1, d1.AddHours(5).AddSeconds(-1), TimeSpan.FromHours(4), hour, null, null), false);
    Check("delay: seconds back to a span", Overdue.Delay(14400), TimeSpan.FromHours(4));
    Check("delay: none stored", Overdue.Delay(null), null);
    Check("delay: negative is unknown", Overdue.Delay(-1), null);
    Check("delay: longer than a year is unknown", Overdue.Delay(long.MaxValue), null);
}

// Alert settings: refused before the server starts, in one line that names the setting.
{
    const string WebhookBad = "TaskFleet:WebhookUrl must be an http or https address.";
    const string FromBad = "TaskFleet:Email:From must be one email address.";
    const string ToBad = "TaskFleet:Email:To must be one or more email addresses, comma-separated.";
    Check("config: nothing configured", AlertConfig.Problem("", "", 587, "", ""), null);
    Check("config: webhook address", AlertConfig.Problem("http://hooks.example/x", "", 587, "", ""), null);
    Check("config: webhook address trimmed, any case", AlertConfig.Problem(" HTTPS://hooks.example/x ", "", 587, "", ""), null);
    Check("config: webhook on an IPv6 address", AlertConfig.Problem("http://[::1]:5090/hook", "", 587, "", ""), null);
    Check("config: webhook needs a scheme", AlertConfig.Problem("hooks.example/x", "", 587, "", ""), WebhookBad);
    Check("config: webhook only http or https", AlertConfig.Problem("ftp://hooks.example/x", "", 587, "", ""), WebhookBad);
    Check("config: email complete", AlertConfig.Problem("", "smtp.example", 587, "tf@example.test", "a@example.test, b@example.test"), null);
    Check("config: from with a display name", AlertConfig.Problem("", "smtp.example", 587, "\"Ops\" <ops@example.test>", "a@example.test"), null);
    Check("config: a bare display name is allowed", AlertConfig.Problem("", "smtp.example", 587, "Ops ops@example.test", "a@example.test"), null);
    Check("config: port 465", AlertConfig.Problem("", "smtp.example", 465, "tf@example.test", "a@example.test"), "TaskFleet:Email:Port 465 is implicit TLS, which the server does not do. Use 587 with StartTls.");
    Check("config: from missing", AlertConfig.Problem("", "smtp.example", 587, "", "a@example.test"), FromBad);
    Check("config: from malformed", AlertConfig.Problem("", "smtp.example", 587, "not an address", "a@example.test"), FromBad);
    Check("config: to missing", AlertConfig.Problem("", "smtp.example", 587, "tf@example.test", " , "), ToBad);
    Check("config: one bad recipient", AlertConfig.Problem("", "smtp.example", 587, "tf@example.test", "a@example.test, nope"), ToBad);
    Check("config: two addresses without a comma", AlertConfig.Problem("", "smtp.example", 587, "tf@example.test", "a@example.test b@example.test"), ToBad);
    Check("config: recipients", string.Join("|", AlertConfig.Recipients(" a@example.test ,, b@example.test ")), "a@example.test|b@example.test");
    // appsettings.json may say null where the model says "": the same answer either way.
    Check("config: a null setting is an empty one", AlertConfig.Problem(null, "smtp.example", 587, null, "a@example.test"), FromBad);
    Check("config: null recipients", AlertConfig.Problem("", "smtp.example", 587, "tf@example.test", null), ToBad);
    Check("config: nothing configured, all null", AlertConfig.Problem(null, null, 587, null, null), null);
    Check("config: port out of range", AlertConfig.Problem("", "smtp.example", 0, "tf@example.test", "a@example.test"), "TaskFleet:Email:Port must be between 1 and 65535.");
    Check("config: port too large", AlertConfig.Problem("", "smtp.example", 70000, "tf@example.test", "a@example.test"), "TaskFleet:Email:Port must be between 1 and 65535.");
}

// Deliveries: oldest first, and a failed one holds its channel until its retry time.
{
    var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    var due = new PendingDelivery(1, "webhook", 1, now.AddSeconds(-1));
    var waiting = new PendingDelivery(1, "webhook", 1, now.AddSeconds(30));
    var fresh = new PendingDelivery(2, "webhook", 0, null);
    Check("delivery: nothing pending", Deliveries.Next([], now), null);
    Check("delivery: oldest first", Deliveries.Next([fresh, new PendingDelivery(3, "webhook", 0, null)], now)?.AlertId, 2L);
    Check("delivery: a due retry goes first", Deliveries.Next([due, fresh], now)?.AlertId, 1L);
    Check("delivery: a waiting retry blocks the newer ones", Deliveries.Next([waiting, fresh], now), null);
    Check("backoff: first", Deliveries.Backoff(1), TimeSpan.FromSeconds(30));
    Check("backoff: second", Deliveries.Backoff(2), TimeSpan.FromMinutes(1));
    Check("backoff: third", Deliveries.Backoff(3), TimeSpan.FromMinutes(2));
    Check("backoff: fourth", Deliveries.Backoff(4), TimeSpan.FromMinutes(5));
    Check("backoff: fifth", Deliveries.Backoff(5), TimeSpan.FromMinutes(10));
    Check("backoff: then every ten minutes", Deliveries.Backoff(40), TimeSpan.FromMinutes(10));
    Check("refused: 400", Deliveries.IsPermanent(400), true);
    Check("refused: 404", Deliveries.IsPermanent(404), true);
    Check("refused: a redirect", Deliveries.IsPermanent(302), true);
    Check("refused: 429 asks for a retry", Deliveries.IsPermanent(429), false);
    Check("refused: 408 asks for a retry", Deliveries.IsPermanent(408), false);
    Check("refused: 503 is the receiver down", Deliveries.IsPermanent(503), false);
    Check("give up: a refusal after the schedule", Deliveries.GiveUp(6, true), true);
    Check("give up: not before", Deliveries.GiveUp(5, true), false);
    Check("give up: never for an outage", Deliveries.GiveUp(600, false), false);
    Check("give up: the first try plus every backoff step", Deliveries.MaxAttempts, 6);

    // A 307 or 308 is followed once, never from https down to http, and the log names the new address by
    // host only: the path of a webhook address is often its secret.
    var hook = new Uri("https://hooks.example/services/T0/B0/secret");
    Check("redirect: followed to https", Deliveries.MayFollow(hook, new Uri("https://new.example/services/T0/B0/secret")), true);
    Check("redirect: http may go up to https", Deliveries.MayFollow(new Uri("http://hooks.example/x"), new Uri("https://hooks.example/x")), true);
    Check("redirect: http stays http", Deliveries.MayFollow(new Uri("http://hooks.example/x"), new Uri("http://hooks.example/y")), true);
    Check("redirect: https never down to http", Deliveries.MayFollow(hook, new Uri("http://hooks.example/services/T0/B0/secret")), false);
    Check("redirect: only http or https", Deliveries.MayFollow(hook, new Uri("ftp://hooks.example/x")), false);
    Check("refusal: status only", Deliveries.Refusal(400, hook, null), "400 from the webhook");
    Check("refusal: moved, host only", Deliveries.Refusal(301, hook, new Uri("https://new.example/services/T0/B0/secret")), "301 from the webhook, moved to https://new.example; set WebhookUrl");
    Check("refusal: redirected, host and port only", Deliveries.Refusal(302, hook, new Uri("http://127.0.0.1:5090/moved")), "302 from the webhook, redirected to http://127.0.0.1:5090");
    Check("refusal: a hop that drops TLS is not taken", Deliveries.Refusal(308, hook, new Uri("http://new.example/services/T0/B0/secret")), "308 from the webhook, moved to http://new.example, not followed without TLS; set WebhookUrl");
    Check("refusal: a temporary hop that drops TLS", Deliveries.Refusal(307, hook, new Uri("http://new.example/x")), "307 from the webhook, redirected to http://new.example, not followed without TLS");
}

// Alert text. Times are when the run finished, in UTC; the link only when the server knows its address.
{
    var failedAt = new DateTime(2026, 12, 3, 3, 0, 0, DateTimeKind.Utc);
    var failing = AlertText.TaskFailing("WIN-SRV01", @"\Ops\NightlyExport", failedAt, "Action exited with code 1", "http://taskfleet:5080/#task=42");
    Check("alert failing: subject", failing.Subject, "[TaskFleet] Failing: NightlyExport on WIN-SRV01");
    Check("alert failing: body", failing.Body, "\\Ops\\NightlyExport on WIN-SRV01 failed at 2026-12-03 03:00 UTC.\nAction exited with code 1\nhttp://taskfleet:5080/#task=42");
    Check("alert failing: no note, no link", AlertText.TaskFailing("WIN-SRV01", @"\Ops\NightlyExport", failedAt, null, null).Body,
        "\\Ops\\NightlyExport on WIN-SRV01 failed at 2026-12-03 03:00 UTC.");
    var recovered = AlertText.TaskRecovered("WIN-SRV01", @"\Ops\NightlyExport", failedAt.AddHours(1), failedAt, null);
    Check("alert recovered: subject", recovered.Subject, "[TaskFleet] Recovered: NightlyExport on WIN-SRV01");
    Check("alert recovered: body", recovered.Body, "\\Ops\\NightlyExport on WIN-SRV01 succeeded at 2026-12-03 04:00 UTC, after failing since 03:00 UTC.");
    Check("alert recovered: across days", AlertText.TaskRecovered("WIN-SRV01", @"\Ops\NightlyExport", failedAt.AddDays(1), failedAt, null).Body,
        "\\Ops\\NightlyExport on WIN-SRV01 succeeded at 2026-12-04 03:00 UTC, after failing since 2026-12-03 03:00 UTC.");
    var quiet = AlertText.AgentQuiet("WIN-SRV01", new DateTime(2026, 12, 3, 2, 40, 0, DateTimeKind.Utc), new DateTime(2026, 12, 3, 2, 57, 0, DateTimeKind.Utc));
    Check("alert quiet: subject", quiet.Subject, "[TaskFleet] Agent quiet: WIN-SRV01");
    Check("alert quiet: body", quiet.Body, "No report from the agent on WIN-SRV01 since 2026-12-03 02:40 UTC (17 min).");
    var back = AlertText.AgentBack("WIN-SRV01", new DateTime(2026, 12, 3, 2, 40, 0, DateTimeKind.Utc), new DateTime(2026, 12, 3, 3, 22, 0, DateTimeKind.Utc));
    Check("alert back: subject", back.Subject, "[TaskFleet] Agent back: WIN-SRV01");
    Check("alert back: body", back.Body, "The agent on WIN-SRV01 is reporting again after 42 min.");
    Check("alert quiet: seconds are noise", AlertText.AgentQuiet("WIN-SRV01", new DateTime(2026, 12, 3, 2, 40, 0, DateTimeKind.Utc), new DateTime(2026, 12, 3, 2, 57, 34, DateTimeKind.Utc)).Body,
        "No report from the agent on WIN-SRV01 since 2026-12-03 02:40 UTC (17 min).");
    Check("alert back: seconds are noise", AlertText.AgentBack("WIN-SRV01", new DateTime(2026, 12, 3, 2, 40, 0, DateTimeKind.Utc), new DateTime(2026, 12, 3, 18, 14, 34, DateTimeKind.Utc)).Body,
        "The agent on WIN-SRV01 is reporting again after 15 h 34 min.");
    Check("alert: task name is the last segment", AlertText.Name(@"\Ops\Nightly\Export"), "Export");
    Check("alert: name of a root task", AlertText.Name(@"\Backup"), "Backup");
}

Console.WriteLine(failures == 0 ? $"All {checks} checks passed." : $"{failures} of {checks} checks failed.");
return failures == 0 ? 0 : 1;
