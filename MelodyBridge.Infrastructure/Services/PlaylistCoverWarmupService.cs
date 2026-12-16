using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Caches source covers for playlists that predate the local cover cache.
/// Runs once shortly after startup, then leaves the normal request path
/// alone. A dead source is logged and never blocks the host.
/// </summary>
public sealed class PlaylistCoverWarmupService : BackgroundService
{
    private readonly PlaylistCoverStore _covers;
    private readonly ILogger<PlaylistCoverWarmupService> _logger;
    private readonly LoopHeartbeatStore? _heartbeats;

    public PlaylistCoverWarmupService(
        PlaylistCoverStore covers, ILogger<PlaylistCoverWarmupService> logger,
        LoopHeartbeatStore? heartbeats = null)
    {
        _covers = covers;
        _logger = logger;
        _heartbeats = heartbeats;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _heartbeats?.Beat(LoopHeartbeatStore.Keys.CoverWarmup);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            await _covers.WarmMissingAsync(stoppingToken);
            _heartbeats?.Beat(LoopHeartbeatStore.Keys.CoverWarmup);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown before or during the warmup is normal.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Playlist cover warmup stopped early");
        }
    }
}
