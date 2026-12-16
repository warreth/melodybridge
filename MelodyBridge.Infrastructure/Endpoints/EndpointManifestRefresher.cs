using MelodyBridge.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Endpoints;

/// <summary>
/// Fetches the signed endpoint manifest shortly after startup and then
/// every few hours. It runs beside the app, never in front of it: a slow
/// GitHub, an offline install or a bad signature leaves the built-in
/// defaults and the last verified copy in charge.
/// </summary>
public sealed class EndpointManifestRefresher : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    private readonly EndpointCatalog _catalog;
    private readonly ILogger<EndpointManifestRefresher> _logger;
    private readonly MelodyBridge.Infrastructure.Services.LoopHeartbeatStore? _heartbeats;

    public EndpointManifestRefresher(
        EndpointCatalog catalog, ILogger<EndpointManifestRefresher> logger,
        MelodyBridge.Infrastructure.Services.LoopHeartbeatStore? heartbeats = null)
    {
        _catalog = catalog;
        _logger = logger;
        _heartbeats = heartbeats;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _heartbeats?.Beat(MelodyBridge.Infrastructure.Services.LoopHeartbeatStore.Keys.EndpointManifest);
        using var timer = new PeriodicTimer(Interval);
        do
        {
            var result = await _catalog.RefreshAsync(stoppingToken);
            _heartbeats?.Beat(MelodyBridge.Infrastructure.Services.LoopHeartbeatStore.Keys.EndpointManifest);
            if (result.Error is not null)
                _logger.LogDebug("Endpoint manifest refresh: {Error}", result.Error);
        }
        while (await WaitForNextAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitForNextAsync(
        PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
