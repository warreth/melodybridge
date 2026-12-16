using System.Collections.Concurrent;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Background service that manages file system monitoring for library folders.
/// Automatically starts/stops watchers based on ScanLocationEntity.LiveMonitoring setting.
/// </summary>
public class FileSystemMonitoringBackgroundService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<FileSystemMonitoringBackgroundService> _logger;
    private readonly LoopHeartbeatStore? _heartbeats;
    private IFileSystemMonitor? _monitor;
    private ITrackClaimRegistry? _claims;

    /// <summary>Locations with an event waiting for the current scan to end.</summary>
    private readonly ConcurrentDictionary<int, byte> _scanQueued = new();

    /// <summary>Locations with an event deferred because a download run was active.</summary>
    private readonly ConcurrentDictionary<int, byte> _deferredAfterDownloads = new();

    /// <summary>Locations with a scan loop running.</summary>
    private readonly ConcurrentDictionary<int, byte> _scanning = new();

    public FileSystemMonitoringBackgroundService(
        IServiceProvider serviceProvider,
        ILogger<FileSystemMonitoringBackgroundService> logger,
        LoopHeartbeatStore? heartbeats = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _heartbeats = heartbeats;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Get the IFileSystemMonitor singleton
            _monitor = _serviceProvider.GetRequiredService<IFileSystemMonitor>();
            _claims = _serviceProvider.GetService<ITrackClaimRegistry>();

            // Subscribe to changes
            _monitor.ChangeDetected += OnFileSystemChange;

            _logger.LogInformation("File system monitoring background service started");

            // Initial load of monitored paths
            await LoadMonitoredPathsAsync(stoppingToken);
            _heartbeats?.Beat(LoopHeartbeatStore.Keys.FileMonitoring);

            // Check for new/removed monitored paths every 30 seconds and flush any deferred scans once downloads finish.
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await LoadMonitoredPathsAsync(stoppingToken);
                    _heartbeats?.Beat(LoopHeartbeatStore.Keys.FileMonitoring);
                    FlushDeferredScans();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error refreshing monitored paths");
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("File system monitoring background service stopped");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "File system monitoring background service error");
        }
        finally
        {
            if (_monitor != null)
            {
                _monitor.ChangeDetected -= OnFileSystemChange;
                _monitor.StopAll();
            }
        }
    }

    private async Task LoadMonitoredPathsAsync(CancellationToken ct)
    {
        if (_monitor == null) return;

        try
        {
            using var scope = _serviceProvider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MelodyBridgeDbContext>();

            // Get all scan locations with LiveMonitoring enabled
            var monitoredLocations = await db.ScanLocations
                .Where(sl => sl.LiveMonitoring)
                .ToListAsync(ct);

            var currentlyMonitored = _monitor.GetMonitoredPaths();

            // Start monitoring new paths
            foreach (var location in monitoredLocations)
            {
                if (!string.IsNullOrWhiteSpace(location.Path) &&
                    !currentlyMonitored.Contains(location.Path, StringComparer.OrdinalIgnoreCase))
                {
                    _monitor.StartMonitoring(location.Path, location.Id);
                }
            }

            // Stop monitoring paths that are no longer enabled
            foreach (var path in currentlyMonitored)
            {
                var isStillMonitored = monitoredLocations.Any(
                    sl => sl.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

                if (!isStillMonitored)
                {
                    _monitor.StopMonitoring(path);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error loading monitored paths");
        }
    }

    private void OnFileSystemChange(object? sender, FileSystemChangeEventArgs e)
    {
        _logger.LogDebug("File system change detected: {ChangeType} - {Path}", e.ChangeType, e.Path);

        if (_claims is { ActiveCount: > 0 })
        {
            _deferredAfterDownloads[e.ScanLocationId] = 0;
            _logger.LogDebug(
                "Deferred live rescan of location {Id} until active download completes", e.ScanLocationId);
            return;
        }

        QueueLocationScan(e.ScanLocationId);
    }

    private void FlushDeferredScans()
    {
        if (_claims is { ActiveCount: > 0 } || _deferredAfterDownloads.IsEmpty) return;
        foreach (var id in _deferredAfterDownloads.Keys.ToList())
        {
            if (_deferredAfterDownloads.TryRemove(id, out _))
                QueueLocationScan(id);
        }
    }

    private void QueueLocationScan(int scanLocationId)
    {
        _scanQueued[scanLocationId] = 0;
        if (!_scanning.TryAdd(scanLocationId, 0)) return;
        _ = Task.Run(() => DrainScansAsync(scanLocationId));
    }

    private async Task DrainScansAsync(int scanLocationId)
    {
        try
        {
            while (_scanQueued.TryRemove(scanLocationId, out _))
            {
                await RescanLocationAsync(scanLocationId);
            }
        }
        finally
        {
            _scanning.TryRemove(scanLocationId, out _);
            // An event that landed between the last queued check and the
            // flag coming off must not wait for the next one.
            if (_scanQueued.ContainsKey(scanLocationId)
                && _scanning.TryAdd(scanLocationId, 0))
            {
                _ = Task.Run(() => DrainScansAsync(scanLocationId));
            }
        }
    }


    private async Task RescanLocationAsync(int scanLocationId)
    {
        try
        {
            using var scope = _serviceProvider.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
            var scanner = scope.ServiceProvider.GetRequiredService<ILibraryScanner>();

            await using var db = await dbFactory.CreateDbContextAsync();
            var loc = await db.ScanLocations.FindAsync(scanLocationId);
            if (loc is null || !loc.LiveMonitoring)
                return; // deleted or switched off between the event and now

            _logger.LogInformation("Live monitoring rescan for: {path}", loc.Path);
            await scanner.ScanAsync(new[] { new ScanLocation(loc.Path) });

            loc.LastScannedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Live monitoring rescan failed for location {Id}", scanLocationId);
        }
    }
}
