using System.Collections.Concurrent;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Application.Services.Tasks;

/// <summary>
/// Owns the running state of every <see cref="IBackgroundTask"/>: one run
/// per task at a time, cooperative stop through a per-run token, and a
/// history row when a run ends (succeeded, failed or cancelled). Manual
/// runs from the Tasks page and any caller using
/// <see cref="TryStart(string, TaskTrigger)"/> go through the same gate,
/// so a manual run can never overlap itself; the scheduler loops keep
/// their own cadence and record through <see cref="TaskHistoryStore"/>
/// directly, and their services refuse a second pass while one runs.
/// </summary>
public sealed class TaskRegistry(
    IEnumerable<IBackgroundTask> tasks,
    TaskHistoryStore history,
    IDbContextFactory<MelodyBridgeDbContext> dbFactory,
    LoopHeartbeatStore heartbeats,
    ILogger<TaskRegistry>? logger = null) : ITaskRegistry
{
    private readonly ILogger<TaskRegistry> _logger =
        logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskRegistry>.Instance;
    private readonly IReadOnlyList<IBackgroundTask> _tasks = tasks.ToList();
    private readonly ConcurrentDictionary<string, RunningEntry> _running = new(StringComparer.Ordinal);

    public event Action? Changed;

    private sealed class RunningEntry
    {
        public required CancellationTokenSource Cts { get; init; }
        public required TaskTrigger Trigger { get; init; }
        public required DateTimeOffset StartedUtc { get; init; }
        public string? Argument { get; init; }
        public TaskProgress? Progress { get; set; }
        public long LastNotifyUtcTicks;
        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ThrottledProgress(RunningEntry entry, Action notify) : IProgress<TaskProgress>
    {
        public void Report(TaskProgress value)
        {
            entry.Progress = value;
            var now = DateTime.UtcNow.Ticks;
            if (Interlocked.Read(ref entry.LastNotifyUtcTicks) == 0
                || now - Interlocked.Read(ref entry.LastNotifyUtcTicks) > TimeSpan.FromMilliseconds(200).Ticks)
            {
                Interlocked.Exchange(ref entry.LastNotifyUtcTicks, now);
                notify();
            }
        }
    }

    public bool TryStart(string taskId) => TryStart(taskId, TaskTrigger.Manual);

    public bool TryStart(string taskId, TaskTrigger trigger)
        => TryStart(taskId, trigger, null);

    public bool TryStart(string taskId, TaskTrigger trigger, string? argument)
    {
        var task = Find(taskId);
        if (task is null || !task.CanStart) return false;
        if (task.IsRunningExternally) return false;

        var entry = new RunningEntry
        {
            Cts = new CancellationTokenSource(),
            Trigger = trigger,
            StartedUtc = DateTimeOffset.UtcNow,
            Argument = argument,
        };
        if (!_running.TryAdd(taskId, entry)) return false;

        _ = Task.Run(() => RunEntryAsync(task, entry));
        Changed?.Invoke();
        return true;
    }

    public void Stop(string taskId)
    {
        if (_running.TryGetValue(taskId, out var entry))
        {
            entry.Cts.Cancel();
            return;
        }
        var task = Find(taskId);
        if (task is { IsRunningExternally: true })
            task.TryCancelExternal();
    }

    public bool IsRunning(string taskId) => _running.ContainsKey(taskId);

    public async Task WaitForRunAsync(string taskId, CancellationToken ct = default)
    {
        if (!_running.TryGetValue(taskId, out var entry)) return;
        await entry.Completion.Task.WaitAsync(ct);
    }

    private IBackgroundTask? Find(string taskId)
        => _tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));

    private async Task RunEntryAsync(IBackgroundTask task, RunningEntry entry)
    {
        var started = entry.StartedUtc;
        string outcome;
        string? summary;
        try
        {
            var result = await task.RunAsync(
                entry.Cts.Token, new ThrottledProgress(entry, () => Changed?.Invoke()), entry.Argument);
            summary = result.Summary;
            outcome = entry.Cts.IsCancellationRequested
                ? TaskRunOutcomes.Cancelled
                : TaskRunOutcomes.Succeeded;
            if (outcome == TaskRunOutcomes.Cancelled && string.IsNullOrWhiteSpace(summary))
                summary = "Stopped.";
        }
        catch (OperationCanceledException) when (entry.Cts.IsCancellationRequested)
        {
            outcome = TaskRunOutcomes.Cancelled;
            summary = "Stopped.";
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background task {TaskId} failed", task.Id);
            outcome = TaskRunOutcomes.Failed;
            summary = ex.Message;
        }

        try
        {
            await history.RecordRunAsync(new TaskRunRecord(
                task.Id,
                started,
                DateTimeOffset.UtcNow,
                outcome,
                summary,
                entry.Trigger == TaskTrigger.Manual ? TaskRunOutcomes.Manual : TaskRunOutcomes.Schedule),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the run history for {TaskId}", task.Id);
        }
        finally
        {
            _running.TryRemove(task.Id, out _);
            entry.Cts.Dispose();
            entry.Completion.TrySetResult();
            Changed?.Invoke();
        }
    }

    public async Task<IReadOnlyList<BackgroundTaskSnapshot>> GetSnapshotsAsync(
        CancellationToken ct = default)
    {
        IReadOnlyDictionary<string, TaskRunRecord> last;
        try
        {
            last = await history.GetLastPerTaskAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the task run history");
            last = new Dictionary<string, TaskRunRecord>();
        }

        var snapshots = new List<BackgroundTaskSnapshot>(_tasks.Count);
        foreach (var task in _tasks)
        {
            snapshots.Add(await BuildSnapshotAsync(task, last, ct));
        }
        return snapshots;
    }

    private async Task<BackgroundTaskSnapshot> BuildSnapshotAsync(
        IBackgroundTask task,
        IReadOnlyDictionary<string, TaskRunRecord> last,
        CancellationToken ct)
    {
        var isWatcher = !task.CanStart;
        var heartbeat = SafeHeartbeat(task);
        DateTimeOffset? nextRun = null;
        try
        {
            nextRun = await task.GetNextRunAsync(ct);
        }
        catch
        {
            nextRun = null;
        }

        last.TryGetValue(task.Id, out var lastRun);

        BackgroundTaskState state;
        string stateText;
        TaskProgress? progress = null;
        if (_running.TryGetValue(task.Id, out var entry))
        {
            state = BackgroundTaskState.Running;
            stateText = "Running";
            progress = entry.Progress ?? SafeLiveProgress(task);
        }
        else if (SafeExternalRunning(task))
        {
            state = BackgroundTaskState.Running;
            stateText = "Running";
            progress = SafeLiveProgress(task);
        }
        else if (isWatcher)
        {
            state = BackgroundTaskState.Idle;
            stateText = WatcherStateText(task, heartbeat);
        }
        else if (lastRun is not null)
        {
            state = lastRun.Outcome switch
            {
                TaskRunOutcomes.Succeeded => BackgroundTaskState.Succeeded,
                TaskRunOutcomes.Failed => BackgroundTaskState.Failed,
                TaskRunOutcomes.Cancelled => BackgroundTaskState.Cancelled,
                _ => BackgroundTaskState.Idle,
            };
            stateText = state switch
            {
                BackgroundTaskState.Succeeded => "Succeeded",
                BackgroundTaskState.Failed => "Failed",
                BackgroundTaskState.Cancelled => "Cancelled",
                _ => "Never run",
            };
        }
        else
        {
            state = BackgroundTaskState.Idle;
            stateText = "Never run";
        }

        return new BackgroundTaskSnapshot(
            task.Id,
            task.Title,
            task.Description,
            task.CanStart,
            isWatcher,
            state,
            stateText,
            progress,
            lastRun?.StartedAtUtc,
            lastRun?.FinishedAtUtc,
            lastRun?.Duration,
            lastRun?.Outcome,
            lastRun?.Summary,
            lastRun?.Trigger,
            nextRun,
            task.ScheduleLabel,
            heartbeat);
    }

    private static string WatcherStateText(IBackgroundTask task, DateTimeOffset? heartbeat)
        => heartbeat is null ? "Starting" : task.IsOneShot ? "Completed" : "Monitoring";

    private static bool SafeExternalRunning(IBackgroundTask task)
    {
        try { return task.IsRunningExternally; } catch { return false; }
    }

    private static TaskProgress? SafeLiveProgress(IBackgroundTask task)
    {
        try { return task.LiveProgress; } catch { return null; }
    }

    private static DateTimeOffset? SafeHeartbeat(IBackgroundTask task)
    {
        try { return task.LastHeartbeatUtc; } catch { return null; }
    }

    public async Task<ApiQueueSnapshot> GetApiQueueAsync(CancellationToken ct = default)
    {
        var queued = 0;
        var running = 0;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            queued = await db.ApiJobs.AsNoTracking()
                .CountAsync(job => job.Status == "queued", ct);
            running = await db.ApiJobs.AsNoTracking()
                .CountAsync(job => job.Status == "downloading", ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the API job queue counts");
        }

        return new ApiQueueSnapshot(
            queued, running, heartbeats.Get(LoopHeartbeatStore.Keys.ApiJobWorker));
    }
}
