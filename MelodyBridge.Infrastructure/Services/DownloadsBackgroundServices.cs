using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Polls the connected media servers for new favorites and playlist items.
/// The interval is read from the settings table on every wait, so a change
/// applies without a restart. Off by default only through the global
/// setting or a playlist's own opt-out.
/// </summary>
public sealed class TwoWaySyncBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly SettingsStore _settings;
    private readonly ILogger<TwoWaySyncBackgroundService> _logger;

    public TwoWaySyncBackgroundService(
        IServiceScopeFactory scopes,
        SettingsStore settings,
        ILogger<TwoWaySyncBackgroundService> logger)
    {
        _scopes = scopes;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let startup finish: database patches, the first reconciliation
        // and the Downloads row all settle before the first poll.
        try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<TwoWaySyncService>();
                await service.PollAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "2-way sync poll failed; the next interval retries");
            }

            var minutes = await ReadIntervalAsync(stoppingToken);
            try { await Task.Delay(TimeSpan.FromMinutes(minutes), stoppingToken); }
            catch (OperationCanceledException) { return; }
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
/// the playlist, so this service only decides when to look.
/// </summary>
public sealed class DownloadsCleanupBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<DownloadsCleanupBackgroundService> _logger;

    public DownloadsCleanupBackgroundService(
        IServiceScopeFactory scopes, ILogger<DownloadsCleanupBackgroundService> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<DownloadsCleanupService>();
                await service.RunAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Downloads cleanup failed; the next pass retries");
            }

            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
