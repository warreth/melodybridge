using MelodyBridge.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>What one auto-sync cycle did.</summary>
public sealed record AutoSyncCycleResult(
    int PlaylistsSynced,
    int LikedSourcesSynced,
    int SkippedActiveDownloads,
    bool SkippedBecauseRunning,
    int SpotifyTargetsPushed = 0,
    int SpotifyTargetsBlocked = 0,
    int SpotifyTargetsFailed = 0);

/// <summary>
/// Background service that periodically syncs playlists whose auto-sync
/// interval has elapsed (per-playlist intervals via PlaylistStore).
/// One cycle is <see cref="RunCycleAsync"/>: the scheduler loop runs it
/// when due work exists, and the Tasks page runs the same cycle by hand
/// with <c>forceAll</c> set, so a manual run syncs every playlist with
/// auto-sync on instead of only the due ones. The per-playlist steps
/// (refresh, optional download start, attempt stamp) are identical.
/// </summary>
public class AutoSyncBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<AutoSyncBackgroundService> _logger;
    private readonly LoopHeartbeatStore? _heartbeats;
    private readonly ITaskRunRecorder? _recorder;
    private int _cycleRunning;

    // Check frequently; each playlist's own interval decides what is due.
    internal virtual TimeSpan PollInterval => TimeSpan.FromMinutes(1);

    public AutoSyncBackgroundService(
        IServiceProvider serviceProvider,
        ILogger<AutoSyncBackgroundService> logger,
        LoopHeartbeatStore? heartbeats = null,
        ITaskRunRecorder? recorder = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _heartbeats = heartbeats;
        _recorder = recorder;
    }

    /// <summary>True while a cycle (scheduled or manual) is running.</summary>
    public bool IsCycleRunning => Volatile.Read(ref _cycleRunning) == 1;

    /// <summary>
    /// Runs one auto-sync pass. A second call while a pass runs returns
    /// immediately with <see cref="AutoSyncCycleResult.SkippedBecauseRunning"/>,
    /// so a manual run and the scheduler never sync side by side.
    /// </summary>
    public virtual async Task<AutoSyncCycleResult> RunCycleAsync(
        CancellationToken ct = default, bool forceAll = false)
    {
        if (Interlocked.CompareExchange(ref _cycleRunning, 1, 0) != 0)
            return new AutoSyncCycleResult(0, 0, 0, SkippedBecauseRunning: true);

        var playlistsSynced = 0;
        var likedSynced = 0;
        var skippedActive = 0;
        var spotifyPushed = 0;
        var spotifyBlocked = 0;
        var spotifyFailed = 0;
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<PlaylistStore>();
            var trigger = scope.ServiceProvider.GetService<IDownloadTrigger>();
            var failures = scope.ServiceProvider.GetService<IBackgroundFailureSink>();
            var liked = scope.ServiceProvider.GetService<LikedPlaylistService>();
            var likedSongs = scope.ServiceProvider.GetService<LikedSongsService>();
            var playlistSources = scope.ServiceProvider.GetService<PlaylistSourcesService>();
            var spotifyWriteBack = scope.ServiceProvider.GetService<SpotifyWriteBackService>();
            var due = await store.GetDueForAutoSyncAsync(ct, forceAll);

            foreach (var playlist in due)
            {
                // The built-in Liked Songs row has no single source URL;
                // its linked sources sync separately below.
                if (playlist.IsSystemLiked) continue;
                // Replacing the track snapshot while a download run is
                // walking its fixed work list would invalidate every
                // row id the run still holds. Wait until the run ends;
                // the playlist stays due and is picked up on a later poll.
                if (trigger?.IsActive(playlist.Id) == true)
                {
                    _logger.LogInformation(
                        "Skipping auto-sync for {Playlist}: a download run is active", playlist.Name);
                    skippedActive++;
                    continue;
                }

                try
                {
                    _logger.LogInformation("Auto-syncing playlist {Playlist} ({Source})",
                        playlist.Name, playlist.SourceUrl);
                    if (playlistSources is not null
                        && await playlistSources.HasSourcesAsync(playlist.Id, ct))
                    {
                        await playlistSources.SyncAllSourcesAsync(playlist.Id, ct: ct);
                    }
                    else
                    {
                        await store.AddOrRefreshAsync(playlist.SourceUrl, playlist.TargetDirectory, ct);
                    }
                    playlistsSynced++;

                    // Opt-in: a refresh that left work starts a run.
                    if (playlist.AutoDownloadEnabled && trigger is not null
                        && await trigger.HasPendingWorkAsync(playlist.Id, ct))
                    {
                        _logger.LogInformation(
                            "Auto-sync left pending work for {Playlist}; starting a download run",
                            playlist.Name);
                        trigger.Start(playlist.Id);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Auto-sync failed for playlist {Playlist}", playlist.Name);
                    if (failures is not null)
                        await failures.ReportAsync($"Auto-sync failed for '{playlist.Name}': {ex.Message}");
                }
                finally
                {
                    // Stamp the try even when it failed: without this a
                    // broken source is due again on the next poll and
                    // the scheduler hammers it every minute.
                    try
                    {
                        await store.RecordSyncAttemptAsync(playlist.Id, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Could not stamp the auto-sync attempt for {Playlist}", playlist.Name);
                    }
                }
            }

            if (trigger?.IsActive(SystemPlaylists.LikedId) == true)
            {
                _logger.LogInformation(
                    "Skipping Liked source auto-sync: a download run is active");
                skippedActive++;
            }
            else if (liked is not null && likedSongs is not null)
            {
                var dueSources = await liked.GetDueAutoSyncSourcesAsync(
                    DateTime.UtcNow, ct, forceAll);
                foreach (var source in dueSources)
                {
                    try
                    {
                        _logger.LogInformation(
                            "Auto-syncing Liked source {Source}", source.DisplayName);
                        await likedSongs.SyncSourceAsync(source.Id, ct: ct);
                        likedSynced++;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex,
                            "Auto-sync failed for Liked source {Source}", source.DisplayName);
                        if (failures is not null)
                        {
                            await failures.ReportAsync(
                                $"Auto-sync failed for '{source.DisplayName}': {ex.Message}");
                        }
                    }
                }
            }

            if (spotifyWriteBack is not null)
            {
                try
                {
                    var pushResult = await spotifyWriteBack.PushDueTargetsAsync(ct, forceAll);
                    spotifyPushed = pushResult.Pushed;
                    spotifyBlocked = pushResult.Blocked;
                    spotifyFailed = pushResult.Failed;
                    if ((pushResult.Failed > 0 || pushResult.Blocked > 0) && failures is not null)
                    {
                        await failures.ReportAsync(
                            $"Spotify sync-back: {pushResult.Pushed} pushed, {pushResult.Blocked} blocked by safety guard, {pushResult.Failed} failed.");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    spotifyFailed++;
                    _logger.LogError(ex, "Scheduled Spotify write-back sweep failed");
                    if (failures is not null)
                        await failures.ReportAsync($"Spotify sync-back failed: {ex.Message}");
                }
            }

            return new AutoSyncCycleResult(
                playlistsSynced, likedSynced, skippedActive, false, spotifyPushed, spotifyBlocked, spotifyFailed);
        }
        finally
        {
            Volatile.Write(ref _cycleRunning, 0);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AutoSync background service started");
        _heartbeats?.Beat(LoopHeartbeatStore.Keys.AutoSync);
        _heartbeats?.Beat(LoopHeartbeatStore.Keys.SpotifyWriteBack);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, stoppingToken);

                var started = DateTimeOffset.UtcNow;
                var result = await RunCycleAsync(stoppingToken);
                _heartbeats?.Beat(LoopHeartbeatStore.Keys.AutoSync);
                _heartbeats?.Beat(LoopHeartbeatStore.Keys.SpotifyWriteBack);
                var spotifyTotal = result.SpotifyTargetsPushed + result.SpotifyTargetsBlocked + result.SpotifyTargetsFailed;
                if (!result.SkippedBecauseRunning
                    && (result.PlaylistsSynced > 0 || result.LikedSourcesSynced > 0 || spotifyTotal > 0))
                {
                    await RecordScheduleRunAsync(started, CycleSummary(result), TaskRunOutcomes.Succeeded);
                    if (spotifyTotal > 0 && _recorder is not null)
                    {
                        try
                        {
                            var outcome = result.SpotifyTargetsFailed > 0 || result.SpotifyTargetsBlocked > 0
                                ? TaskRunOutcomes.Failed
                                : TaskRunOutcomes.Succeeded;
                            await _recorder.RecordRunAsync(new TaskRunRecord(
                                "spotify-writeback", started, DateTimeOffset.UtcNow,
                                outcome,
                                $"Spotify sync-back: {result.SpotifyTargetsPushed} pushed, {result.SpotifyTargetsBlocked} blocked, {result.SpotifyTargetsFailed} failed.",
                                TaskRunOutcomes.Schedule), CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Could not record Spotify write-back run history");
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AutoSync cycle failed");
            }
        }

        _logger.LogInformation("AutoSync background service stopped");
    }

    private async Task RecordScheduleRunAsync(
        DateTimeOffset started, string summary, string outcome)
    {
        if (_recorder is null) return;
        try
        {
            await _recorder.RecordRunAsync(new TaskRunRecord(
                "auto-sync", started, DateTimeOffset.UtcNow, outcome, summary,
                TaskRunOutcomes.Schedule), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the auto-sync run history");
        }
    }

    public static string CycleSummary(AutoSyncCycleResult result)
    {
        var summary = $"Synced {result.PlaylistsSynced} playlist{(result.PlaylistsSynced == 1 ? "" : "s")}"
            + $" and {result.LikedSourcesSynced} liked source{(result.LikedSourcesSynced == 1 ? "" : "s")}.";
        if (result.SpotifyTargetsPushed > 0)
            summary += $" Pushed {result.SpotifyTargetsPushed} Spotify target{(result.SpotifyTargetsPushed == 1 ? "" : "s")}.";
        if (result.SkippedActiveDownloads > 0)
            summary += $" {result.SkippedActiveDownloads} waiting for a download run to finish.";
        return summary;
    }
}
