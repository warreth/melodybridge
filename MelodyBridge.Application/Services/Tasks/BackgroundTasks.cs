using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Application.Services.Tasks;

/// <summary>Shared words for task summaries.</summary>
internal static class TaskSummaryText
{
    public static string Bytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.#} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.#} GB";
    }

    public static DateTimeOffset? NextFromHeartbeat(LoopHeartbeatStore heartbeats, string key, TimeSpan interval)
    {
        var beat = heartbeats.Get(key);
        if (beat is null) return null;
        // A beat far in the past would name a next run that already
        // passed; only the near future is worth showing.
        var next = beat.Value + interval;
        return next > DateTimeOffset.UtcNow.AddMinutes(-5) ? next : null;
    }
}

/// <summary>
/// Full library scan: the Library page pass and nothing else. It walks
/// every configured scan location through the library scanner (the same
/// gated ScanAsync the scheduler and the file watcher use), then links
/// local files quality-aware, then stamps each location scanned, exactly
/// like the Library page button does.
/// </summary>
public sealed class LibraryScanTask(
    IServiceScopeFactory scopes,
    ILogger<LibraryScanTask>? logger = null) : IBackgroundTask
{
    private readonly ILogger<LibraryScanTask> _logger =
        logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<LibraryScanTask>.Instance;

    public string Id => "library-scan";
    public string Title => "Full library scan";
    public string Description =>
        "Walks every scan folder, links files to playlist rows by their MELODY_ID tag, then matches local files by quality.";
    public bool CanStart => true;
    public string ScheduleLabel => "Manual, plus per-folder schedules";

    public async Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
    {
        using var scope = scopes.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        List<string> paths;
        List<int> locationIds;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var locations = await db.ScanLocations.AsNoTracking().ToListAsync(ct);
            paths = locations.Select(l => l.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            locationIds = locations.Select(l => l.Id).ToList();
        }
        if (paths.Count == 0)
            return new TaskRunResult("No scan folders are configured. Add folders on the Library page first.");

        progress.Report(new TaskProgress(0, paths.Count, "Scanning folders", null));
        var scanner = scope.ServiceProvider.GetRequiredService<ILibraryScanner>();
        var report = await scanner.ScanAsync(
            paths.Select(p => new ScanLocation(p)).ToArray(), ct);

        progress.Report(new TaskProgress(paths.Count, paths.Count, "Linking local files", null));
        var local = await scope.ServiceProvider
            .GetRequiredService<LocalScanService>().ScanAllAsync(ct);
        ct.ThrowIfCancellationRequested();

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var rows = await db.ScanLocations
                .Where(l => locationIds.Contains(l.Id)).ToListAsync(ct);
            foreach (var row in rows) row.LastScannedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        _logger.LogInformation(
            "Full library scan done: {Locations} folder(s), {Tagged} tagged, {Untagged} untagged",
            report.Locations, report.TaggedFiles, report.UntaggedFiles);

        var summary = report.MissingPaths.Count > 0
            ? $"Scanned {report.Locations} folder(s): {report.TaggedFiles} with MELODY_ID, "
              + $"{report.UntaggedFiles} without. Missing: {string.Join(", ", report.MissingPaths)}. "
              + $"Linked {local.LinkedReady} ready, {local.LinkedUpgradeable} lower quality."
            : $"Scanned {report.Locations} folder(s): {report.TaggedFiles} with MELODY_ID, "
              + $"{report.UntaggedFiles} without. "
              + $"Linked {local.LinkedReady} ready, {local.LinkedUpgradeable} lower quality.";
        return new TaskRunResult(summary);
    }
}

/// <summary>
/// Downloads cleanup: the hourly retention and size pass, through the
/// same service method the scheduler calls.
/// </summary>
public sealed class DownloadsCleanupTask(
    IServiceScopeFactory scopes,
    LoopHeartbeatStore heartbeats) : IBackgroundTask
{
    public string Id => "downloads-cleanup";
    public string Title => "Downloads cleanup";
    public string Description =>
        "Removes Downloads tracks past their retention days or over the size cap, and frees their files.";
    public bool CanStart => true;
    public string ScheduleLabel => "Hourly";

    public async Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
    {
        progress.Report(new TaskProgress(0, 0, "Checking Downloads retention and size", null));
        using var scope = scopes.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<DownloadsCleanupService>();
        var result = await service.RunAsync(ct);
        return new TaskRunResult(DownloadsCleanupBackgroundService.CleanupSummary(result));
    }

    public Task<DateTimeOffset?> GetNextRunAsync(CancellationToken ct)
        => Task.FromResult(TaskSummaryText.NextFromHeartbeat(
            heartbeats, LoopHeartbeatStore.Keys.DownloadsCleanup, TimeSpan.FromHours(1)));
}

/// <summary>
/// Two-way sync: one poll of the media servers, through the same service
/// method (and poll gate) the five-minute scheduler calls.
/// </summary>
public sealed class TwoWaySyncTask(
    IServiceScopeFactory scopes,
    SettingsStore settings,
    LoopHeartbeatStore heartbeats) : IBackgroundTask
{
    public string Id => "two-way-sync";
    public string Title => "Two-way sync";
    public string Description =>
        "Polls media servers for new favorites and playlist items, imports them, and links or downloads what is missing.";
    public bool CanStart => true;
    public string ScheduleLabel => "Every few minutes";

    public async Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
    {
        if (!await settings.GetBoolAsync("two_way_sync_enabled", true, ct))
            return new TaskRunResult("Two-way sync is off in Settings. Turn it on to poll media servers.");

        progress.Report(new TaskProgress(0, 0, "Polling media servers", null));
        using var scope = scopes.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<TwoWaySyncService>();
        await service.PollAsync(ct);
        return new TaskRunResult("Poll complete. New server favorites and playlist items were imported.");
    }

    public async Task<DateTimeOffset?> GetNextRunAsync(CancellationToken ct)
    {
        var minutes = 5;
        try
        {
            var raw = await settings.GetAsync("two_way_sync_interval_minutes", "5", ct);
            if (int.TryParse(raw, out var value)) minutes = Math.Clamp(value, 1, 120);
        }
        catch
        {
            minutes = 5;
        }
        return TaskSummaryText.NextFromHeartbeat(
            heartbeats, LoopHeartbeatStore.Keys.TwoWaySync, TimeSpan.FromMinutes(minutes));
    }
}

/// <summary>
/// Auto sync: one pass over the playlists and liked sources with
/// auto-sync on. The scheduled cycle only takes due playlists; a manual
/// run forces every enabled one through the same per-playlist steps.
/// The cycle lives on the hosted service, which DI registers as
/// IHostedService only, so it is picked out of the hosted services.
/// </summary>
public sealed class AutoSyncTask(
    IEnumerable<Microsoft.Extensions.Hosting.IHostedService> hostedServices,
    LoopHeartbeatStore heartbeats) : IBackgroundTask
{
    private readonly AutoSyncBackgroundService? _autoSync =
        hostedServices.OfType<AutoSyncBackgroundService>().FirstOrDefault();

    public string Id => "auto-sync";
    public string Title => "Auto sync";
    public string Description =>
        "Refreshes every playlist and liked source with auto-sync on from its source, then stamps the attempt so the schedule keeps its rhythm.";
    public bool CanStart => true;
    public string ScheduleLabel => "Checks every minute";

    public bool IsRunningExternally => _autoSync?.IsCycleRunning == true;

    public async Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
    {
        if (_autoSync is null)
            throw new InvalidOperationException("The auto-sync service is not available in this host.");
        progress.Report(new TaskProgress(0, 0, "Syncing due playlists and liked sources", null));
        var result = await _autoSync.RunCycleAsync(ct, forceAll: true);
        if (result.SkippedBecauseRunning)
            throw new InvalidOperationException("An auto-sync pass is already running.");
        return new TaskRunResult(AutoSyncBackgroundService.CycleSummary(result));
    }

    public Task<DateTimeOffset?> GetNextRunAsync(CancellationToken ct)
        => Task.FromResult(TaskSummaryText.NextFromHeartbeat(
            heartbeats, LoopHeartbeatStore.Keys.AutoSync, TimeSpan.FromMinutes(1)));
}

/// <summary>
/// File name rename pass: applies the library file name pattern to files
/// already on disk, the same pass the Advanced page button runs.
/// </summary>
public sealed class FileRenameTask(FileNameRenamer renamer) : IBackgroundTask
{
    public string Id => "file-rename";
    public string Title => "File name rename";
    public string Description =>
        "Renames downloaded files to the library file name pattern. Files outside the managed folders stay put.";
    public bool CanStart => true;
    public string ScheduleLabel => "Manual only";

    public async Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
    {
        progress.Report(new TaskProgress(0, 0, "Renaming files to the pattern", null));
        var report = await renamer.RenameAsync(ct);
        var summary = $"Renamed {report.Renamed} track{(report.Renamed == 1 ? "" : "s")}, "
            + $"{report.Skipped} skipped.";
        if (report.ArchiveSkipped > 0)
            summary += $" {report.ArchiveSkipped} archive copies skipped.";
        if (report.Failed > 0)
            summary += $" {report.Failed} failed.";
        return new TaskRunResult(summary);
    }
}

/// <summary>
/// Archive backfill: builds every missing archive copy, one enabled
/// profile at a time, through the same background service the Library
/// page buttons drive. Stop cancels the running pass cooperatively.
/// </summary>
public sealed class ArchiveBackfillTask(
    ArchiveBackfillService backfill,
    IDbContextFactory<MelodyBridgeDbContext> dbFactory) : IBackgroundTask
{
    public string Id => "archive-backfill";
    public string Title => "Archive backfill";
    public string Description =>
        "Builds missing archive copies for every enabled archive profile, including the managed Jellyfin library.";
    public bool CanStart => true;
    public string ScheduleLabel => "Manual only";

    public bool IsRunningExternally => backfill.IsRunning;

    public TaskProgress? LiveProgress
    {
        get
        {
            var progress = backfill.Progress;
            if (!backfill.IsRunning && progress.Total <= 0) return null;
            return new TaskProgress(
                progress.Done, progress.Total,
                progress.Current ?? progress.Message, progress.Message);
        }
    }

    public async Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
    {
        List<(string Id, string Name)> profiles;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            profiles = await db.ArchiveProfiles.AsNoTracking()
                .Where(p => p.Enabled)
                .OrderBy(p => p.Priority).ThenBy(p => p.Name)
                .Select(p => new ValueTuple<string, string>(p.Id, p.Name))
                .ToListAsync(ct);
        }
        if (profiles.Count == 0)
            return new TaskRunResult("No archive profiles are enabled. Add one on the Library page first.");

        using var stopRegistration = ct.Register(() => backfill.Stop());
        var done = 0;
        var failed = 0;
        foreach (var (profileId, profileName) in profiles)
        {
            ct.ThrowIfCancellationRequested();
            backfill.Start(profileId, profileName);
            while (backfill.IsRunning)
            {
                if (LiveProgress is { } live) progress.Report(live);
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
            if (LiveProgress is { } final) progress.Report(final);
            var finished = backfill.Progress;
            done += finished.Done;
            failed += finished.Failed;
        }

        return new TaskRunResult(
            $"Built missing copies for {profiles.Count} archive profile{(profiles.Count == 1 ? "" : "s")}: "
            + $"{done} done, {failed} failed.");
    }
}

/// <summary>
/// Read-only status for a background loop that runs on its own. The
/// heartbeat comes from the loop itself; the next check is the last beat
/// plus the loop's interval, where the loop has one.
/// </summary>
public sealed class WatcherTask(
    string id,
    string title,
    string description,
    LoopHeartbeatStore heartbeats,
    TimeSpan? interval,
    string scheduleLabel) : IBackgroundTask
{
    public string Id => id;
    public string Title => title;
    public string Description => description;
    public bool CanStart => false;
    public string ScheduleLabel => scheduleLabel;

    public DateTimeOffset? LastHeartbeatUtc => heartbeats.Get(id);

    public Task<DateTimeOffset?> GetNextRunAsync(CancellationToken ct)
        => Task.FromResult(interval is { } span
            ? TaskSummaryText.NextFromHeartbeat(heartbeats, id, span)
            : null);

    public Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
        => throw new NotSupportedException("This background loop runs on its own and cannot be started by hand.");
}
