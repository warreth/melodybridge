using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Keeps the Downloads playlist tied to one media connection: after a
/// finished download it makes sure the managed Jellyfin hard link exists
/// and asks Jellyfin to scan. The playlist itself is never published; only
/// the library link is.
/// </summary>
public sealed class DownloadsLibraryService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly DownloadsPlaylistService _downloads;
    private readonly MediaServerProfileStore _profiles;
    private readonly ArchiveProfileStore _archiveProfiles;
    private readonly ArchiveCopyService _archiveCopies;
    private readonly IMediaServerLibraryReaderFactory _readers;
    private readonly ILogger<DownloadsLibraryService> _logger;
    private readonly LikedFavoritesService? _favorites;
    private readonly JellyfinSync? _jellyfinSync;
    private readonly object _scanGate = new();
    private readonly Dictionary<string, DateTime> _lastScan = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingScans = new(StringComparer.Ordinal);

    /// <summary>One scan per connection within this window, so bursts of
    /// finished tracks do not hammer Jellyfin with refreshes.</summary>
    public static TimeSpan ScanDebounce { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>Short trailing-edge coalesce window so tracks finishing
    /// back-to-back share one library scan.</summary>
    public static TimeSpan BatchCoalesceDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Optional per-instance overrides used by tests.</summary>
    internal TimeSpan? ScanDebounceOverride { get; set; }
    internal TimeSpan? BatchCoalesceDelayOverride { get; set; }

    private TimeSpan EffectiveScanDebounce => ScanDebounceOverride ?? ScanDebounce;
    private TimeSpan EffectiveBatchCoalesceDelay => BatchCoalesceDelayOverride ?? BatchCoalesceDelay;

    public DownloadsLibraryService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        DownloadsPlaylistService downloads,
        MediaServerProfileStore profiles,
        ArchiveProfileStore archiveProfiles,
        ArchiveCopyService archiveCopies,
        IMediaServerLibraryReaderFactory readers,
        ILogger<DownloadsLibraryService> logger,
        LikedFavoritesService? favorites = null,
        JellyfinSync? jellyfinSync = null)
    {
        _dbFactory = dbFactory;
        _downloads = downloads;
        _profiles = profiles;
        _archiveProfiles = archiveProfiles;
        _archiveCopies = archiveCopies;
        _readers = readers;
        _logger = logger;
        _favorites = favorites;
        _jellyfinSync = jellyfinSync;
    }

    /// <summary>
    /// The managed archive profile of the connection the Downloads
    /// playlist points at, or null when the playlist has no target.
    /// </summary>
    public async Task<ArchiveProfileEntity?> ManagedProfileAsync(CancellationToken ct = default)
    {
        var connection = await _downloads.GetManagedConnectionAsync(ct);
        return connection is null
            ? null
            : await _archiveProfiles.GetManagedAsync(connection.Id, ct);
    }

    /// <summary>
    /// A finished Downloads track gets its managed link, then the server is
    /// asked to scan when a file or hardlink actually changed. Best effort:
    /// a media server that is down must not fail the download.
    /// </summary>
    public Task PublishTrackAsync(int trackId, CancellationToken ct = default)
        => PublishTrackAsync(trackId, connectionId: null, fileJustChanged: false, ct);

    /// <summary>
    /// Writes the managed link for a finished system-playlist track and
    /// queues a scan when a file changed.
    /// </summary>
    public Task PublishTrackAsync(
        int trackId, string? connectionId, CancellationToken ct = default)
        => PublishTrackAsync(trackId, connectionId, fileJustChanged: false, ct);

    /// <summary>
    /// Writes the managed link for a finished system-playlist track and
    /// queues a scan when the link changed on disk or <paramref name="fileJustChanged"/> is true.
    /// </summary>
    public async Task PublishTrackAsync(
        int trackId, string? connectionId, bool fileJustChanged, CancellationToken ct = default)
    {
        await PublishTrackCoreAsync(
            trackId, connectionId, fileJustChanged, queueScan: true, pushFavorites: true, ct);
    }

    /// <summary>
    /// Ensures the managed Jellyfin link exists and pushes favorites without
    /// queueing an immediate per-track scan. Returns true if a file or
    /// hardlink changed on disk.
    /// </summary>
    public async Task<bool> PublishWithoutScanAsync(
        int trackId, string? connectionId, CancellationToken ct = default)
    {
        var result = await PublishTrackCoreAsync(
            trackId, connectionId, fileJustChanged: false, queueScan: false, pushFavorites: true, ct);
        return result.FileSystemChanged;
    }

    /// <summary>
    /// Publishes a batch of tracks, queueing at most one coalesced scan per
    /// connection whose managed folder actually changed on disk.
    /// </summary>
    public async Task PublishBatchAsync(
        IReadOnlyList<int> trackIds,
        string? connectionId = null,
        bool pushFavorites = true,
        CancellationToken ct = default)
    {
        if (trackIds.Count == 0) return;
        var changedConnections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in trackIds)
        {
            ct.ThrowIfCancellationRequested();
            var result = await PublishTrackCoreAsync(
                id, connectionId, fileJustChanged: false, queueScan: false, pushFavorites: false, ct);
            if (result.FileSystemChanged && !string.IsNullOrWhiteSpace(result.ConnectionId))
                changedConnections.Add(result.ConnectionId);
        }
        foreach (var changedConnection in changedConnections)
            QueueScan(changedConnection);
        if (pushFavorites && _favorites is not null)
            await _favorites.PushTracksAsync(trackIds, ct);
    }

    private async Task<(bool FileSystemChanged, string? ConnectionId)> PublishTrackCoreAsync(
        int trackId, string? connectionId, bool fileJustChanged, bool queueScan,
        bool pushFavorites, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks.FirstOrDefaultAsync(t => t.Id == trackId, ct);
        if (track is null || track.DownloadStatus != "downloaded"
            || string.IsNullOrWhiteSpace(track.CurrentPath))
        {
            return (false, null);
        }
        var playlist = track.PlaylistEntityId is { Length: > 0 } playlistId
            ? await db.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == playlistId, ct)
            : null;
        if (playlist is null)
            return (false, null);

        var isRegularPublished = !playlist.IsSystem && playlist.PublishToMediaServer;
        if (playlist.IsSystemDownloads && !playlist.PublishToMediaServer)
            return (false, null);
        if (!playlist.IsSystemDownloads && !playlist.IsSystemLiked && !isRegularPublished)
            return (false, null);

        if (playlist.IsSystemDownloads)
            connectionId = playlist.DownloadsManagedConnectionId ?? await ResolveFirstJellyfinConnectionAsync(ct);
        else if (playlist.IsSystemLiked)
            connectionId ??= await ResolveLikedConnectionAsync(db, ct);
        else
            connectionId ??= await ResolveFirstJellyfinConnectionAsync(ct);

        var fileSystemChanged = false;
        if (!string.IsNullOrWhiteSpace(connectionId))
        {
            var managed = await ManagedProfileAsync(connectionId, ct);
            if (managed is not null)
            {
                try
                {
                    var copyResult = await _archiveCopies.ArchiveExtraCopiesDetailedAsync(
                        track, db, managed.Id, ct);
                    if (db.ChangeTracker.HasChanges())
                        await db.SaveChangesAsync(ct);
                    fileSystemChanged = copyResult.FileSystemChanged;
                    if (queueScan && (fileSystemChanged || fileJustChanged))
                    {
                        var managedPath = await db.TrackArchiveCopies.AsNoTracking()
                            .Where(c => c.TrackId == track.Id && c.ProfileId == managed.Id && c.Path != null)
                            .Select(c => c.Path)
                            .FirstOrDefaultAsync(ct);
                        // The scan is queued, not awaited: the caller may hold
                        // a download throttle slot, and one slow or offline
                        // server must not stall a whole run.
                        QueueScan(connectionId, managedPath);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "Managed Jellyfin link for {Playlist} track {TrackId} could not be written",
                        playlist.Name, trackId);
                }
            }
        }

        // A Liked row gets its heart even when no Jellyfin library is
        // linked, because Subsonic/Navidrome can still receive it.
        if (pushFavorites && playlist.IsSystemLiked && _favorites is not null)
            await _favorites.PushTrackAsync(trackId, ct);

        return (fileSystemChanged, connectionId);
    }

    private async Task<string?> ResolveFirstJellyfinConnectionAsync(CancellationToken ct)
    {
        var all = await _profiles.GetAllAsync(ct);
        foreach (var profile in all)
        {
            if (string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))
            {
                var managed = await _archiveProfiles.GetManagedAsync(profile.Id, ct);
                if (managed is not null) return profile.Id;
            }
        }
        return null;
    }

    private async Task<string?> ResolveLikedConnectionAsync(
        MelodyBridgeDbContext db, CancellationToken ct)
    {
        var linked = await db.LikedPlaylistConnections.AsNoTracking()
            .Where(connection => connection.PlaylistEntityId == SystemPlaylists.LikedId)
            .Select(connection => connection.MediaServerProfileId)
            .ToListAsync(ct);
        foreach (var id in linked)
        {
            var profile = await _profiles.FindAsync(id, ct);
            if (profile is not null
                && string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))
            {
                return id;
            }
        }
        return await _downloads.ResolveManagedConnectionIdAsync(ct);
    }

    private async Task<ArchiveProfileEntity?> ManagedProfileAsync(
        string connectionId, CancellationToken ct)
    {
        var profile = await _profiles.FindAsync(connectionId, ct);
        if (profile is null
            || !string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return await _archiveProfiles.GetManagedAsync(connectionId, ct);
    }

    private readonly Dictionary<string, HashSet<string>> _pendingPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Starts or coalesces a scan without blocking the caller.
    /// A failure is logged; the scheduled scan is the fallback.</summary>
    private void QueueScan(string? connectionId, string? managedPath = null)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) return;
        TimeSpan delay;
        lock (_scanGate)
        {
            if (!string.IsNullOrWhiteSpace(managedPath))
            {
                if (!_pendingPaths.TryGetValue(connectionId, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    _pendingPaths[connectionId] = set;
                }
                set.Add(managedPath);
            }
            if (!_pendingScans.Add(connectionId))
                return;
            var now = DateTime.UtcNow;
            var debounce = EffectiveScanDebounce;
            var coalesce = EffectiveBatchCoalesceDelay;
            var isTargeted = !string.IsNullOrWhiteSpace(managedPath)
                             || (_pendingPaths.TryGetValue(connectionId, out var existingPaths) && existingPaths.Count > 0);
            // Full scans keep the 90s debounce; targeted path refreshes cap debounce at 10s
            // so back-to-back downloads still coalesce into one refresh without long delays.
            var effectiveDebounce = isTargeted && debounce > TimeSpan.FromSeconds(10)
                ? TimeSpan.FromSeconds(10)
                : debounce;
            var earliest = effectiveDebounce > TimeSpan.Zero && _lastScan.TryGetValue(connectionId, out var last)
                ? last + effectiveDebounce
                : now;
            var target = now + (coalesce > TimeSpan.Zero ? coalesce : TimeSpan.Zero);
            if (earliest > target) target = earliest;
            delay = target - now;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay);
                List<string> paths;
                lock (_scanGate)
                {
                    _pendingScans.Remove(connectionId);
                    _lastScan[connectionId] = DateTime.UtcNow;
                    if (_pendingPaths.Remove(connectionId, out var set) && set.Count > 0)
                        paths = set.ToList();
                    else
                        paths = new List<string>();
                }
                await TriggerScanAsync(connectionId, paths, CancellationToken.None);
            }
            catch (Exception ex)
            {
                lock (_scanGate)
                {
                    _pendingScans.Remove(connectionId);
                    _pendingPaths.Remove(connectionId);
                }
                _logger.LogWarning(ex,
                    "Library scan for connection {ConnectionId} failed", connectionId);
            }
        });
    }

    /// <summary>Asks the given connection's server to rescan its library.</summary>
    public Task TriggerScanAsync(string? connectionId, CancellationToken ct = default)
        => TriggerScanAsync(connectionId, null, ct);

    /// <summary>Asks the given connection's server to refresh specific managed paths
    /// when supported, or its music library otherwise.</summary>
    public async Task TriggerScanAsync(
        string? connectionId, IReadOnlyList<string>? managedPaths, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) return;
        var profile = await _profiles.FindAsync(connectionId, ct);
        if (profile is null) return;
        var reader = _readers.For(profile.Kind);
        if (reader is null) return;
        var connection = new MediaServerConnection(profile.BaseUrl, profile.ApiKey, UserIdFor(profile));
        bool ok;
        if (reader is JellyfinLibraryReader jellyfinReader && managedPaths is { Count: > 0 })
        {
            var remap = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(profile.JellyfinLibraryPath)
                && !string.IsNullOrWhiteSpace(profile.JellyfinLibraryPathInServer))
            {
                remap[profile.JellyfinLibraryPath!] = profile.JellyfinLibraryPathInServer!;
            }
            var options = new PlaylistOutputOptions("", false, remap, connection);
            var serverPaths = managedPaths
                .Select(p => JellyfinSync.RemapPath(p, options) ?? p)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            ok = await jellyfinReader.TriggerPathRefreshAsync(connection, serverPaths, ct);
        }
        else
        {
            ok = await reader.TriggerScanAsync(connection, ct);
        }
        if (ok)
        {
            _jellyfinSync?.InvalidateLibraryCache();
        }
        else
        {
            _logger.LogWarning(
                "Library scan for {Name} was not accepted; the next scheduled scan picks the file up",
                profile.Name);
        }
    }

    /// <summary>Jellyfin needs a user id for favorites; Subsonic uses its username.</summary>
    public static string? UserIdFor(MediaServerProfile profile)
        => MediaServerKinds.IsSubsonic(profile.Kind) ? profile.Username : profile.UserId;
}
