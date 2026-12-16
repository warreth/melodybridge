using MelodyBridge.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Polls the connected media servers for new favorites and playlist items.
/// The interval is read from the settings table on every wait, so a change
/// applies without a restart. Off by default only through the global
/// setting or a playlist's own opt-out. Each poll records a scheduled run
/// in the task history (when a recorder is registered), the same rows the
/// Tasks page writes for a manual run.
/// </summary>
public sealed class TwoWaySyncBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly SettingsStore _settings;
    private readonly ILogger<TwoWaySyncBackgroundService> _logger;
    private readonly LoopHeartbeatStore? _heartbeats;
    private readonly ITaskRunRecorder? _recorder;

    public TwoWaySyncBackgroundService(
        IServiceScopeFactory scopes,
        SettingsStore settings,
        ILogger<TwoWaySyncBackgroundService> logger,
        LoopHeartbeatStore? heartbeats = null,
        ITaskRunRecorder? recorder = null)
    {
        _scopes = scopes;
        _settings = settings;
        _logger = logger;
        _heartbeats = heartbeats;
        _recorder = recorder;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _heartbeats?.Beat(LoopHeartbeatStore.Keys.TwoWaySync);

        // Let startup finish: database patches, the first reconciliation
        // and the Downloads row all settle before the first poll.
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            try
            {
                using var scope = _scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<TwoWaySyncService>();
                await service.PollAsync(stoppingToken);
                _heartbeats?.Beat(LoopHeartbeatStore.Keys.TwoWaySync);
                await RecordRunAsync(started, await PollSummaryAsync(stoppingToken),
                    TaskRunOutcomes.Succeeded);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "2-way sync poll failed; the next interval retries");
                await RecordRunAsync(started, ex.Message, TaskRunOutcomes.Failed);
            }

            var minutes = await ReadIntervalAsync(stoppingToken);
            try { await Task.Delay(TimeSpan.FromMinutes(minutes), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<string> PollSummaryAsync(CancellationToken ct)
    {
        try
        {
            return await _settings.GetBoolAsync("two_way_sync_enabled", true, ct)
                ? "Poll complete."
                : "Skipped: two-way sync is off in Settings.";
        }
        catch
        {
            return "Poll complete.";
        }
    }

    private async Task RecordRunAsync(DateTimeOffset started, string summary, string outcome)
    {
        if (_recorder is null) return;
        try
        {
            await _recorder.RecordRunAsync(new TaskRunRecord(
                "two-way-sync", started, DateTimeOffset.UtcNow, outcome, summary,
                TaskRunOutcomes.Schedule), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the two-way sync run history");
        }
    }

    private async Task<double> ReadIntervalAsync(CancellationToken ct)
    {
        try
        {
            var raw = await _settings.GetAsync("two_way_sync_interval_minutes", "5", ct);
            return int.TryParse(raw, out var value) ? Math.Clamp(value, 1, 120) : 5;
        }
        catch
        {
            return 5;
        }
    }
}

/// <summary>
/// Runs the Downloads cleanup on a fixed cadence. The policy itself is on
/// the playlist, so this service only decides when to look. Each pass
/// records a scheduled run in the task history, the same rows the Tasks
/// page writes for a manual run.
/// </summary>
public sealed class DownloadsCleanupBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<DownloadsCleanupBackgroundService> _logger;
    private readonly LoopHeartbeatStore? _heartbeats;
    private readonly ITaskRunRecorder? _recorder;

    public DownloadsCleanupBackgroundService(
        IServiceScopeFactory scopes,
        ILogger<DownloadsCleanupBackgroundService> logger,
        LoopHeartbeatStore? heartbeats = null,
        ITaskRunRecorder? recorder = null)
    {
        _scopes = scopes;
        _logger = logger;
        _heartbeats = heartbeats;
        _recorder = recorder;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _heartbeats?.Beat(LoopHeartbeatStore.Keys.DownloadsCleanup);

        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            try
            {
                using var scope = _scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<DownloadsCleanupService>();
                var result = await service.RunAsync(stoppingToken);
                _heartbeats?.Beat(LoopHeartbeatStore.Keys.DownloadsCleanup);
                await RecordRunAsync(started, CleanupSummary(result), TaskRunOutcomes.Succeeded);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Downloads cleanup failed; the next pass retries");
                await RecordRunAsync(started, ex.Message, TaskRunOutcomes.Failed);
            }

            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    public static string CleanupSummary(DownloadsCleanupResult result)
        => result.TracksRemoved == 0
            ? "Nothing to clean up."
            : $"Removed {result.TracksRemoved} track{(result.TracksRemoved == 1 ? "" : "s")}, "
              + $"{result.FilesRemoved} file{(result.FilesRemoved == 1 ? "" : "s")}, "
              + $"{result.BytesFreed} bytes freed."
              + (result.KeptUsedElsewhere > 0
                  ? $" Kept {result.KeptUsedElsewhere} used elsewhere."
                  : "");

    private async Task RecordRunAsync(DateTimeOffset started, string summary, string outcome)
    {
        if (_recorder is null) return;
        try
        {
            await _recorder.RecordRunAsync(new TaskRunRecord(
                "downloads-cleanup", started, DateTimeOffset.UtcNow, outcome, summary,
                TaskRunOutcomes.Schedule), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the Downloads cleanup run history");
        }
    }
}
