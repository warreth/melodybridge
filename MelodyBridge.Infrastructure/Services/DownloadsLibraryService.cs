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
    private readonly object _scanGate = new();
    private readonly Dictionary<string, DateTime> _lastScan = new(StringComparer.Ordinal);

    /// <summary>One scan per connection within this window, so a batch of
    /// finished tracks does not start one Jellyfin refresh per track.</summary>
    public static TimeSpan ScanDebounce { get; set; } = TimeSpan.FromSeconds(5);

    public DownloadsLibraryService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        DownloadsPlaylistService downloads,
        MediaServerProfileStore profiles,
        ArchiveProfileStore archiveProfiles,
        ArchiveCopyService archiveCopies,
        IMediaServerLibraryReaderFactory readers,
        ILogger<DownloadsLibraryService> logger,
        LikedFavoritesService? favorites = null)
    {
        _dbFactory = dbFactory;
        _downloads = downloads;
        _profiles = profiles;
        _archiveProfiles = archiveProfiles;
        _archiveCopies = archiveCopies;
        _readers = readers;
        _logger = logger;
        _favorites = favorites;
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
    /// asked to scan. Best effort: a media server that is down must not
    /// fail the download.
    /// </summary>
    public Task PublishTrackAsync(int trackId, CancellationToken ct = default)
        => PublishTrackAsync(trackId, connectionId: null, ct);

    /// <summary>
    /// Writes the managed link for a finished system-playlist track and
    /// queues a scan. Downloads uses its configured connection; Liked
    /// Songs uses the given Jellyfin connection, the first linked one, or
    /// the app default.
    /// </summary>
    public async Task PublishTrackAsync(
        int trackId, string? connectionId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks.FirstOrDefaultAsync(t => t.Id == trackId, ct);
        if (track is null || track.DownloadStatus != "downloaded"
            || string.IsNullOrWhiteSpace(track.CurrentPath))
        {
            return;
        }
        var playlist = track.PlaylistEntityId is { Length: > 0 } playlistId
            ? await db.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == playlistId, ct)
            : null;
        if (playlist is not { } system || (!system.IsSystemDownloads && !system.IsSystemLiked))
            return;

        if (system.IsSystemDownloads) connectionId = system.DownloadsManagedConnectionId;
        else connectionId ??= await ResolveLikedConnectionAsync(db, ct);

        if (!string.IsNullOrWhiteSpace(connectionId))
        {
            var managed = await ManagedProfileAsync(connectionId, ct);
            if (managed is not null)
            {
                try
                {
                    await _archiveCopies.ArchiveExtraCopiesAsync(track, db, managed.Id, ct);
                    await db.SaveChangesAsync(ct);
                    // The scan is queued, not awaited: the caller may hold
                    // a download throttle slot, and one slow or offline
                    // server must not stall a whole run.
                    QueueScan(connectionId);
                }
                catch (Exception ex)
                {
                    _logger.LogInformation(ex,
                        "Managed Jellyfin link for {Playlist} track {TrackId} could not be written",
                        system.Name, trackId);
                }
            }
        }

        // A Liked row gets its heart even when no Jellyfin library is
        // linked, because Subsonic/Navidrome can still receive it.
        if (system.IsSystemLiked && _favorites is not null)
            await _favorites.PushTrackAsync(trackId, ct);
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

    /// <summary>Starts the scan without blocking the caller. A failure is
    /// logged; the scheduled scan is the fallback.</summary>
    private void QueueScan(string? connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) return;
        lock (_scanGate)
        {
            var now = DateTime.UtcNow;
            if (_lastScan.TryGetValue(connectionId, out var last)
                && now - last < ScanDebounce)
            {
                return;
            }
            _lastScan[connectionId] = now;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await TriggerScanAsync(connectionId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex,
                    "Library scan for connection {ConnectionId} failed", connectionId);
            }
        });
    }

    /// <summary>Asks the given connection's server to rescan its library.</summary>
    public async Task TriggerScanAsync(string? connectionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(connectionId)) return;
        var profile = await _profiles.FindAsync(connectionId, ct);
        if (profile is null) return;
        var reader = _readers.For(profile.Kind);
        if (reader is null) return;
        var ok = await reader.TriggerScanAsync(new MediaServerConnection(
            profile.BaseUrl, profile.ApiKey, UserIdFor(profile)), ct);
        if (!ok)
        {
            _logger.LogInformation(
                "Library scan for {Name} was not accepted; the next scheduled scan picks the file up",
                profile.Name);
        }
    }

    /// <summary>Jellyfin needs a user id for favorites; Subsonic uses its username.</summary>
    public static string? UserIdFor(MediaServerProfile profile)
        => MediaServerKinds.IsSubsonic(profile.Kind) ? profile.Username : null;
}
