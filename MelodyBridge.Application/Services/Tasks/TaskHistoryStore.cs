using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Application.Services.Tasks;

/// <summary>
/// Real-SQLite run history for background tasks. The last 50 runs per
/// task key stay; older rows are pruned on every insert, so the table
/// stays bounded no matter how often a loop fires. Registered as the
/// <see cref="ITaskRunRecorder"/> the Infrastructure schedulers write
/// scheduled runs through.
/// </summary>
public sealed class TaskHistoryStore(IDbContextFactory<MelodyBridgeDbContext> dbFactory)
    : ITaskRunRecorder
{
    /// <summary>Runs kept per task key.</summary>
    public const int MaxRunsPerTask = 50;

    public async Task RecordRunAsync(TaskRunRecord record, CancellationToken ct = default)
        => await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.TaskRuns.Add(new TaskRunEntity
            {
                TaskKey = record.TaskKey,
                StartedAt = record.StartedAtUtc.UtcDateTime,
                FinishedAt = record.FinishedAtUtc.UtcDateTime,
                DurationMs = (long)record.Duration.TotalMilliseconds,
                Outcome = record.Outcome,
                Summary = Truncate(record.Summary, 2048),
                Trigger = record.Trigger,
            });
            await db.SaveChangesAsync(ct);
            await PruneAsync(db, record.TaskKey, ct);
            return true;
        }, ct: ct);

    /// <summary>The newest run per task key, fetched without scanning the whole history table.</summary>
    public async Task<IReadOnlyDictionary<string, TaskRunRecord>> GetLastPerTaskAsync(
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var keys = await db.TaskRuns.AsNoTracking()
            .Select(r => r.TaskKey)
            .Distinct()
            .ToListAsync(ct);
        var last = new Dictionary<string, TaskRunRecord>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var newest = await db.TaskRuns.AsNoTracking()
                .Where(r => r.TaskKey == key)
                .OrderByDescending(r => r.StartedAt)
                .ThenByDescending(r => r.Id)
                .FirstOrDefaultAsync(ct);
            if (newest is not null)
                last[key] = ToRecord(newest);
        }
        return last;
    }

    /// <summary>The newest runs of one task, newest first.</summary>
    public async Task<IReadOnlyList<TaskRunRecord>> GetRecentAsync(
        string taskKey, int take, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.TaskRuns.AsNoTracking()
            .Where(r => r.TaskKey == taskKey)
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Take(Math.Max(1, take))
            .ToListAsync(ct);
        return rows.Select(ToRecord).ToList();
    }

    private static async Task PruneAsync(MelodyBridgeDbContext db, string taskKey, CancellationToken ct)
    {
        var staleIds = await db.TaskRuns.AsNoTracking()
            .Where(r => r.TaskKey == taskKey)
            .OrderByDescending(r => r.StartedAt)
            .ThenByDescending(r => r.Id)
            .Skip(MaxRunsPerTask)
            .Select(r => r.Id)
            .ToListAsync(ct);
        if (staleIds.Count == 0) return;
        var stale = await db.TaskRuns.Where(r => staleIds.Contains(r.Id)).ToListAsync(ct);
        db.TaskRuns.RemoveRange(stale);
        await db.SaveChangesAsync(ct);
    }

    private static TaskRunRecord ToRecord(TaskRunEntity row)
    {
        var started = new DateTimeOffset(DateTime.SpecifyKind(row.StartedAt, DateTimeKind.Utc));
        var finished = row.FinishedAt is { } at
            ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc))
            : started + TimeSpan.FromMilliseconds(row.DurationMs ?? 0);
        return new TaskRunRecord(row.TaskKey, started, finished, row.Outcome, row.Summary, row.Trigger);
    }

    private static string? Truncate(string? value, int max)
        => value is null || value.Length <= max ? value : value[..max];
}
