using System.Collections.Concurrent;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Last-beat times for the background loops, keyed by loop name. A hosted
/// service beats once when it starts and once after every pass, so the
/// Tasks page can show when each loop last ran and when it is due next.
/// In memory only: a restart starts the clock over, same as the loops.
/// </summary>
public sealed class LoopHeartbeatStore
{
    /// <summary>Stable loop keys shared by the beaters and the page.</summary>
    public static class Keys
    {
        public const string AutoSync = "auto-sync";
        public const string SpotifyWriteBack = "spotify-writeback";
        public const string DownloadsCleanup = "downloads-cleanup";
        public const string TwoWaySync = "two-way-sync";
        public const string ScanScheduler = "scan-scheduler";
        public const string SyncJobScheduler = "sync-job-scheduler";
        public const string FileMonitoring = "file-monitoring";
        public const string CoverWarmup = "cover-warmup";
        public const string EndpointManifest = "endpoint-manifest";
        public const string UpdateWatch = "update-watch";
        public const string MediaServerStatus = "media-server-status";
        public const string PluginAuth = "plugin-auth";
        public const string ApiJobWorker = "api-job-worker";
    }

    private readonly ConcurrentDictionary<string, DateTimeOffset> _beats = new(StringComparer.Ordinal);

    public void Beat(string key) => _beats[key] = DateTimeOffset.UtcNow;

    public DateTimeOffset? Get(string key)
        => _beats.TryGetValue(key, out var at) ? at : null;
}
