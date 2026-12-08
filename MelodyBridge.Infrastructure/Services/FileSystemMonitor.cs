using System.Collections.Concurrent;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Monitors library folders for file system changes using FileSystemWatcher.
/// Automatically triggers rescans when audio files are added, modified, or deleted.
/// </summary>
public class FileSystemMonitor : IFileSystemMonitor, IDisposable
{
    private readonly ILogger<FileSystemMonitor> _logger;
    private readonly ConcurrentDictionary<string, MonitorEntry> _monitors = new();
    private readonly ConcurrentDictionary<string, DateTime> _debounceCache = new();
    private readonly ConcurrentDictionary<string, Timer> _trailingTimers = new();
    private readonly TimeSpan _debounceInterval = TimeSpan.FromSeconds(5);
    private readonly string[] _audioExtensions = { ".mp3", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wav", ".webm" };

    public event EventHandler<FileSystemChangeEventArgs>? ChangeDetected;

    public FileSystemMonitor(ILogger<FileSystemMonitor> logger)
    {
        _logger = logger;
    }

    public void StartMonitoring(string path, int scanLocationId)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            _logger.LogWarning("Cannot monitor empty path");
            return;
        }

        if (!Directory.Exists(path))
        {
            _logger.LogWarning("Cannot monitor non-existent directory: {Path}", path);
            return;
        }

        if (_monitors.ContainsKey(path))
        {
            _logger.LogDebug("Already monitoring: {Path}", path);
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };

            var entry = new MonitorEntry
            {
                Watcher = watcher,
                ScanLocationId = scanLocationId,
                Path = path
            };

            // Wire up events
            watcher.Created += (s, e) => OnFileSystemChanged(e.FullPath, FileSystemChangeType.Created, entry);
            watcher.Deleted += (s, e) => OnFileSystemChanged(e.FullPath, FileSystemChangeType.Deleted, entry);
            watcher.Changed += (s, e) => OnFileSystemChanged(e.FullPath, FileSystemChangeType.Changed, entry);
            watcher.Renamed += (s, e) => OnFileSystemChanged(e.FullPath, FileSystemChangeType.Renamed, entry);
            watcher.Error += (s, e) => OnWatcherError(path, e);

            _monitors[path] = entry;
            _logger.LogInformation("Started monitoring: {Path} (ID: {ScanLocationId})", path, scanLocationId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start monitoring: {Path}", path);
        }
    }

    public void StopMonitoring(string path)
    {
        if (_monitors.TryRemove(path, out var entry))
        {
            entry.Watcher.EnableRaisingEvents = false;
            entry.Watcher.Dispose();
            _logger.LogInformation("Stopped monitoring: {Path}", path);
        }
    }

    public void StopAll()
    {
        foreach (var kvp in _monitors)
        {
            try
            {
                kvp.Value.Watcher.EnableRaisingEvents = false;
                kvp.Value.Watcher.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing watcher for {Path}", kvp.Key);
            }
        }
        _monitors.Clear();
        _debounceCache.Clear();
        foreach (var timer in _trailingTimers.Values)
            try { timer.Dispose(); } catch { }
        _trailingTimers.Clear();
        _logger.LogInformation("Stopped all file system monitors");
    }

    public IReadOnlyList<string> GetMonitoredPaths()
    {
        return _monitors.Keys.ToList();
    }

    private void OnFileSystemChanged(string filePath, FileSystemChangeType changeType, MonitorEntry entry)
    {
        // Filter to audio files only
        var ext = Path.GetExtension(filePath);
        if (!_audioExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            return;

        // Debounce to prevent rapid-fire rescans. An event inside the
        // window is not dropped: it moves the window forward and marks a
        // trailing scan, so the last rename of a burst still gets a scan
        // when the current one ends.
        var now = DateTime.UtcNow;
        var key = entry.Path;

        if (_debounceCache.TryGetValue(key, out var lastTrigger)
            && now - lastTrigger < _debounceInterval)
        {
            ScheduleTrailingEmit(key, filePath, changeType, entry);
            return;
        }

        CancelTrailingEmit(key);
        _debounceCache[key] = now;
        EmitChange(filePath, changeType, entry);
    }

    private void ScheduleTrailingEmit(string key, string filePath, FileSystemChangeType changeType, MonitorEntry entry)
    {
        var delayMs = (int)_debounceInterval.TotalMilliseconds;
        var timer = new Timer(_ =>
        {
            CancelTrailingEmit(key);
            _debounceCache[key] = DateTime.UtcNow;
            EmitChange(filePath, changeType, entry);
        }, null, delayMs, Timeout.Infinite);
        if (_trailingTimers.TryGetValue(key, out var old))
        {
            try { old.Dispose(); } catch { }
        }
        _trailingTimers[key] = timer;
    }

    private void CancelTrailingEmit(string key)
    {
        if (_trailingTimers.TryRemove(key, out var timer))
            try { timer.Dispose(); } catch { }
    }

    private void EmitChange(string filePath, FileSystemChangeType changeType, MonitorEntry entry)
    {
        _logger.LogDebug("File system change detected: {ChangeType} - {File}", changeType, filePath);

        try
        {
            ChangeDetected?.Invoke(this, new FileSystemChangeEventArgs(filePath, changeType, entry.ScanLocationId));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in ChangeDetected event handler");
        }
    }



    /// <summary>
    /// A watcher error (buffer overflow, the handler failing on a large
    /// import, the watcher honestly dying) is exactly when events are
    /// lost. The only self-healing signal available is "rescan this
    /// location whole", so that is what the monitor raises: one debounce
    /// event for the root, which the service turns into a full scan.
    /// </summary>
    private void OnWatcherError(string path, ErrorEventArgs e)
    {
        _logger.LogError(e.GetException(), "FileSystemWatcher error for {Path}; queueing a full rescan", path);
        if (_monitors.TryGetValue(path, out var entry))
        {
            try
            {
                ChangeDetected?.Invoke(this, new FileSystemChangeEventArgs(
                    path, FileSystemChangeType.Changed, entry.ScanLocationId));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in the rescan signal after a watcher error");
            }
        }
    }

    public void Dispose()
    {
        StopAll();
        GC.SuppressFinalize(this);
    }

    private class MonitorEntry
    {
        public FileSystemWatcher Watcher { get; set; } = null!;
        public int ScanLocationId { get; set; }
        public string Path { get; set; } = string.Empty;
    }
}
