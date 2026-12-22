namespace MelodyBridge.Application.Services.Tasks;

/// <summary>Who started a task run.</summary>
public enum TaskTrigger
{
    Manual,
    Schedule,
}

/// <summary>Live or last-known state of a task row on the Tasks page.</summary>
public enum BackgroundTaskState
{
    Idle,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>
/// Progress of one run. Total 0 means the work has no countable total
/// (a scan phase, a rename pass): the page shows an indeterminate bar
/// with <see cref="Current"/> as the label instead of a percentage.
/// </summary>
public sealed record TaskProgress(int Done, int Total, string? Current, string? Message)
{
    public int Percent => Total <= 0
        ? 0
        : Math.Clamp(100 * Done / Total, 0, 100);

    public static readonly TaskProgress Empty = new(0, 0, null, null);
}

/// <summary>What a finished run reports back to the registry.</summary>
public sealed record TaskRunResult(string Summary);

/// <summary>
/// One background job the Tasks page can show and, where the job allows
/// it, start and stop by hand. Implementations wrap an existing service
/// and call the same method its scheduler calls; none of them reimplement
/// the work. A task that only reports status (the watcher loops) sets
/// <see cref="CanStart"/> to false and throws from <see cref="RunAsync"/>.
/// </summary>
public interface IBackgroundTask
{
    /// <summary>Stable key, also the history table's task key.</summary>
    string Id { get; }

    string Title { get; }

    string Description { get; }

    /// <summary>True when the page may start and stop this task.</summary>
    bool CanStart { get; }

    /// <summary>Short schedule words for the row ("Hourly", "Manual only").</summary>
    string ScheduleLabel { get; }

    /// <summary>
    /// Runs the work once and returns its summary. Must honor the token
    /// cooperatively: stop is cancellation, reported as cancelled.
    /// </summary>
    Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress);

    /// <summary>
    /// Runs the work with an optional caller argument (an archive
    /// profile id, an attention fix mode). Tasks that need no argument
    /// ignore it through this default; tasks with a narrower start
    /// override it. The existing page buttons pass the same argument
    /// the Tasks page passes implicitly (none), so both entry points
    /// run one code path.
    /// </summary>
    Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress, string? argument)
        => RunAsync(ct, progress);

    /// <summary>
    /// Live progress of a run this task owns outside the registry (the
    /// archive backfill and attention repair runners). Null when the
    /// registry run (or nothing) is the source of truth.
    /// </summary>
    TaskProgress? LiveProgress => null;

    /// <summary>True while this task runs outside the registry.</summary>
    bool IsRunningExternally => false;

    /// <summary>Requests cancellation of a run started outside the registry.</summary>
    bool TryCancelExternal() => false;

    /// <summary>True for a one-shot startup watcher that finishes once its heartbeat is set.</summary>
    bool IsOneShot => false;

    /// <summary>Last heartbeat for watcher loops; null when unknown.</summary>
    DateTimeOffset? LastHeartbeatUtc => null;

    /// <summary>Next scheduled start, where the schedule makes it known.</summary>
    Task<DateTimeOffset?> GetNextRunAsync(CancellationToken ct)
        => Task.FromResult<DateTimeOffset?>(null);
}

/// <summary>Everything one Tasks page row shows.</summary>
public sealed record BackgroundTaskSnapshot(
    string Id,
    string Title,
    string Description,
    bool CanStart,
    bool IsWatcher,
    BackgroundTaskState State,
    string StateText,
    TaskProgress? Progress,
    DateTimeOffset? LastStartedUtc,
    DateTimeOffset? LastFinishedUtc,
    TimeSpan? LastDuration,
    string? LastOutcome,
    string? LastSummary,
    string? LastTrigger,
    DateTimeOffset? NextRunUtc,
    string ScheduleLabel,
    DateTimeOffset? HeartbeatUtc);

/// <summary>Queued and running counts for the API job queue row.</summary>
public sealed record ApiQueueSnapshot(
    int Queued,
    int Running,
    DateTimeOffset? WorkerHeartbeatUtc);

/// <summary>
/// The registry the Tasks page reads. Start is fire-and-forget with a
/// single-run gate; a second start while a task runs (by hand, by
/// schedule through the same registry, or outside it) is rejected.
/// </summary>
public interface ITaskRegistry
{
    event Action? Changed;

    /// <summary>Starts a manual run. False when the task cannot start or is already running.</summary>
    bool TryStart(string taskId);

    /// <summary>Starts a run with an explicit trigger (schedulers use Schedule).</summary>
    bool TryStart(string taskId, TaskTrigger trigger);

    /// <summary>
    /// Starts a run with an optional argument (an archive profile id, an
    /// attention fix mode). This is the overload the existing page
    /// buttons use, so a Library or Attention page run gets the same
    /// gate and history row as a Tasks page run.
    /// </summary>
    bool TryStart(string taskId, TaskTrigger trigger, string? argument);

    /// <summary>Asks a running task to stop. Its run ends as cancelled.</summary>
    void Stop(string taskId);

    bool IsRunning(string taskId);

    /// <summary>
    /// Waits until the current run of a task ends (its history row is
    /// written). Completes at once when nothing runs. Pages that start
    /// a run and then report its outcome await this.
    /// </summary>
    Task WaitForRunAsync(string taskId, CancellationToken ct = default);

    Task<IReadOnlyList<BackgroundTaskSnapshot>> GetSnapshotsAsync(CancellationToken ct = default);

    Task<ApiQueueSnapshot> GetApiQueueAsync(CancellationToken ct = default);
}
