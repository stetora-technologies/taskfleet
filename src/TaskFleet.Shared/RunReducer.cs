namespace TaskFleet.Shared;

public static class RunStatus
{
    public const string Running = "running";
    public const string Success = "success";
    public const string Failed = "failed";
    public const string Terminated = "terminated";
    public const string TimedOut = "timed_out";
    public const string Skipped = "skipped";
    public const string Missed = "missed";

    public static bool IsProblem(string? status) =>
        status is Failed or Terminated or TimedOut or Missed;

    /// <summary>
    /// A run that began. A skipped launch (322) and a missed start (153) are records of one that did
    /// not. Db.StartStatuses is the same list in SQL; the smoke run pins both.
    /// </summary>
    public static bool IsStart(string? status) =>
        status is Running or Success or Failed or Terminated or TimedOut;
}

/// <summary>One execution of a task, built up from several event log records.</summary>
public sealed record RunRecord(
    string RunKey,
    string TaskPath,
    DateTime StartedUtc,
    DateTime? FinishedUtc,
    string Status,
    int? ExitCode,
    string? Note);

/// <summary>
/// Turns Task Scheduler operational events into runs. Pure logic with no I/O, so the server
/// can replay events in any batch size and the result is the same.
/// </summary>
public static class RunReducer
{
    // Task Scheduler operational event IDs.
    public const int TaskStarted = 100;
    public const int TaskStartFailed = 101;
    public const int TaskCompleted = 102;
    public const int ActionStartFailed = 103;
    public const int LogonFailure = 104;
    public const int TaskTerminated = 111;
    public const int MissedSchedule = 153;
    public const int ActionStarted = 200;
    public const int ActionCompleted = 201;
    public const int ActionFailed = 202;
    public const int ActionFailedToStart = 203;
    public const int InstanceAlreadyRunning = 322;
    public const int StoppedOnTimeout = 329;

    // What 101 carries when the run-as password no longer matches: ERROR_LOGON_FAILURE as an HRESULT.
    public const int LogonFailureCode = unchecked((int)0x8007052E);

    private static readonly HashSet<int> RunEvents =
    [
        TaskStarted, TaskStartFailed, TaskCompleted, ActionStartFailed, LogonFailure, TaskTerminated,
        MissedSchedule, ActionStarted, ActionCompleted, ActionFailed, ActionFailedToStart,
        InstanceAlreadyRunning, StoppedOnTimeout,
    ];

    // These events describe a launch that never became an instance. Any instance id they carry
    // belongs to a different run (322 names the instance that was already running), so each one
    // gets a run of its own. 101 and 104 are not here: they arrive as a pair for one attempt, with
    // the same correlation id, and belong in one run.
    private static readonly HashSet<int> StandaloneEvents = [MissedSchedule, InstanceAlreadyRunning];

    public static bool AffectsRuns(int eventId) => RunEvents.Contains(eventId);

    public static string KeyFor(TaskEvent e) =>
        StandaloneEvents.Contains(e.EventId) || string.IsNullOrWhiteSpace(e.InstanceId)
            ? $"evt-{e.RecordId}-{e.TimeUtc.Ticks}"
            : e.InstanceId.Trim().ToLowerInvariant();

    /// <summary>
    /// Applies one event to the run it belongs to. Pass the current run for KeyFor(e), or null if
    /// there is none yet. Returns the new state of the run, or null if the event is not about runs.
    /// </summary>
    public static RunRecord? Apply(RunRecord? current, TaskEvent e)
    {
        if (!AffectsRuns(e.EventId)) return null;

        var run = current ?? new RunRecord(KeyFor(e), e.TaskPath, e.TimeUtc, null, RunStatus.Running, null, null);

        // Events can arrive out of order across batches; the earliest timestamp is the start.
        if (e.TimeUtc < run.StartedUtc) run = run with { StartedUtc = e.TimeUtc };

        switch (e.EventId)
        {
            case TaskStarted:
            case ActionStarted:
                return run;

            case ActionCompleted:
                if (e.ResultCode is int code && code != 0)
                    return Fail(run, e, RunStatus.Failed, $"Action exited with code {FormatCode(code)}");
                return run with { ExitCode = run.ExitCode ?? e.ResultCode };

            case TaskCompleted:
                return run.Status == RunStatus.Running
                    ? run with { Status = RunStatus.Success, FinishedUtc = e.TimeUtc }
                    : run with { FinishedUtc = run.FinishedUtc ?? e.TimeUtc };

            case TaskStartFailed:
                return Fail(run, e, RunStatus.Failed,
                    e.ResultCode == LogonFailureCode ? "Logon failed for the run-as account" : "Task failed to start");
            case ActionStartFailed:
            case ActionFailedToStart:
                return Fail(run, e, RunStatus.Failed, "Action failed to start");
            case ActionFailed:
                return Fail(run, e, RunStatus.Failed, "Action failed");
            case LogonFailure:
                return Fail(run, e, RunStatus.Failed, "Logon failed for the run-as account");
            case TaskTerminated:
                return Fail(run, e, RunStatus.Terminated, "Stopped by a user");
            case StoppedOnTimeout:
                return Fail(run, e, RunStatus.TimedOut, "Stopped after reaching its time limit");
            case MissedSchedule:
                return Fail(run, e, RunStatus.Missed, "Missed its scheduled start");
            case InstanceAlreadyRunning:
                return run with
                {
                    Status = RunStatus.Skipped,
                    FinishedUtc = e.TimeUtc,
                    Note = "Not launched: the previous run was still going",
                };

            default:
                return run;
        }
    }

    // The first problem wins: a later event never turns a failed run back into a success
    // and never replaces the original reason.
    private static RunRecord Fail(RunRecord run, TaskEvent e, string status, string note)
    {
        if (run.Status != RunStatus.Running) return run with { FinishedUtc = run.FinishedUtc ?? e.TimeUtc };

        var code = e.ResultCode is int c && c != 0 ? c : run.ExitCode;
        if (e.EventId != ActionCompleted && e.ResultCode is int rc && rc != 0)
            note = $"{note} ({FormatCode(rc)})";

        return run with { Status = status, FinishedUtc = e.TimeUtc, ExitCode = code, Note = note };
    }

    /// <summary>Small exit codes read best as decimal, HRESULT-style codes as hex.</summary>
    public static string FormatCode(int code) =>
        code is >= 0 and <= 0xFFFF ? code.ToString() : $"0x{unchecked((uint)code):X8}";
}

/// <summary>The single status shown for a task in the fleet list.</summary>
public static class TaskHealth
{
    public const string Ok = "ok";
    public const string Failing = "failing";
    public const string Running = "running";
    public const string Disabled = "disabled";
    public const string NeverRun = "never_run";
    public const string Overdue = "overdue";

    // Values of "last run result" that are states, not failures.
    private const int SchedSTaskReady = 0x41300;
    private const int SchedSTaskRunning = 0x41301;
    public const int HasNotRun = 0x41303;
    private const int SchedSTaskQueued = 0x41325;

    /// <param name="lastRunStatus">Status of the most recent run built from events, if any.</param>
    /// <param name="lastResult">"Last run result" reported by Task Scheduler itself.</param>
    /// <param name="overdue">A scheduled start passed with no start recorded, per <see cref="Shared.Overdue.Decide"/>.</param>
    public static string Compute(bool enabled, string? state, string? lastRunStatus, int? lastResult, bool overdue = false)
    {
        var health = Base(enabled, state, lastRunStatus, lastResult);
        // A start that did not happen outranks a clean last result, never a failure or a run in progress.
        return overdue && (health is Ok or NeverRun) ? Overdue : health;
    }

    private static string Base(bool enabled, string? state, string? lastRunStatus, int? lastResult)
    {
        if (!enabled) return Disabled;
        if (string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase)) return Running;

        // Event history is the better source when we have it: it sees failures that leave
        // "last run result" untouched, such as a logon failure.
        if (lastRunStatus is not null)
        {
            if (lastRunStatus == RunStatus.Running) return Running;
            if (RunStatus.IsProblem(lastRunStatus)) return Failing;
            if (lastRunStatus == RunStatus.Success) return Ok;
        }

        return lastResult switch
        {
            null or HasNotRun => NeverRun,
            0 or SchedSTaskReady or SchedSTaskQueued => Ok,
            SchedSTaskRunning => Running,
            _ => Failing,
        };
    }
}
