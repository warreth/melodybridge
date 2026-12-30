using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Pushes the local Liked Songs rows to media servers whose connection has
/// "push favorites" enabled. It only sets hearts; it never creates a
/// visible playlist called Liked Songs.
/// </summary>
public sealed class LikedFavoritesService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly MediaServerProfileStore _profiles;
    private readonly IEnumerable<IMediaServerFavoriteWriter> _writers;
    private readonly ILogger<LikedFavoritesService> _logger;

    public LikedFavoritesService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        MediaServerProfileStore profiles,
        IEnumerable<IMediaServerFavoriteWriter> writers,
        ILogger<LikedFavoritesService> logger)
    {
        _dbFactory = dbFactory;
        _profiles = profiles;
        _writers = writers;
        _logger = logger;
    }

    /// <summary>Pushes every downloaded Liked Songs row to every enabled
    /// connection. Best effort: one server never blocks the others.</summary>
    public async Task<int> PushAllAsync(CancellationToken ct = default)
    {
        int pushed = 0;
        List<LikedPlaylistConnectionEntity> connections;
        List<TrackEntity> tracks;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            connections = await db.LikedPlaylistConnections.AsNoTracking()
                .Where(connection => connection.PlaylistEntityId == SystemPlaylists.LikedId
                    && connection.PushFavorites)
                .ToListAsync(ct);
            if (connections.Count == 0) return 0;
            tracks = await db.Tracks.AsNoTracking()
                .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId
                    && track.DownloadStatus == "downloaded"
                    && track.CurrentPath != null)
                .ToListAsync(ct);
        }

        foreach (var connection in connections)
        {
            pushed += await PushAsync(connection.MediaServerProfileId, tracks, ct);
        }
        _logger.LogInformation(
            "Liked favorites push complete: {Pushed} heart(s) set across {Connections} connection(s)",
            pushed, connections.Count);
        return pushed;
    }

    /// <summary>Pushes one track to the connections that want hearts.</summary>
    public async Task<int> PushTrackAsync(int trackId, CancellationToken ct = default)
        => await PushTracksAsync(new[] { trackId }, ct);

    /// <summary>Pushes only the requested tracks to the connections that want hearts.</summary>
    public async Task<int> PushTracksAsync(
        IReadOnlyList<int> trackIds, CancellationToken ct = default)
    {
        if (trackIds.Count == 0) return 0;
        var distinct = trackIds.Distinct().ToList();
        List<LikedPlaylistConnectionEntity> connections;
        List<TrackEntity> tracks;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            connections = await db.LikedPlaylistConnections.AsNoTracking()
                .Where(connection => connection.PlaylistEntityId == SystemPlaylists.LikedId
                    && connection.PushFavorites)
                .ToListAsync(ct);
            if (connections.Count == 0) return 0;
            tracks = await db.Tracks.AsNoTracking()
                .Where(t => distinct.Contains(t.Id)
                    && t.DownloadStatus == "downloaded"
                    && t.CurrentPath != null)
                .ToListAsync(ct);
        }
        if (tracks.Count == 0 || connections.Count == 0) return 0;
        var pushed = 0;
        foreach (var connection in connections)
            pushed += await PushAsync(connection.MediaServerProfileId, tracks, ct);
        return pushed;
    }

    private async Task<int> PushAsync(
        string profileId, IReadOnlyList<TrackEntity> tracks, CancellationToken ct)
    {
        if (tracks.Count == 0) return 0;
        var profile = await _profiles.FindAsync(profileId, ct);
        if (profile is null) return 0;
        var writer = _writers.FirstOrDefault(candidate =>
            string.Equals(candidate.Kind, MediaServerKinds.Canonical(profile.Kind),
                StringComparison.OrdinalIgnoreCase));
        if (writer is null) return 0;

        var remap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(profile.JellyfinLibraryPath)
            && !string.IsNullOrWhiteSpace(profile.JellyfinLibraryPathInServer))
        {
            remap[profile.JellyfinLibraryPath!] = profile.JellyfinLibraryPathInServer!;
        }
        var user = MediaServerKinds.IsSubsonic(profile.Kind) ? profile.Username : profile.UserId;
        var connection = new MediaServerConnection(profile.BaseUrl, profile.ApiKey, user);
        var managedPaths = new Dictionary<int, string>();
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var managedProfileId = await db.ArchiveProfiles.AsNoTracking()
                .Where(p => p.ManagedBy == profile.Id && p.Enabled)
                .Select(p => p.Id)
                .FirstOrDefaultAsync(ct);
            if (!string.IsNullOrWhiteSpace(managedProfileId))
            {
                var trackIds = tracks.Select(t => t.Id).ToList();
                var copies = await db.TrackArchiveCopies.AsNoTracking()
                    .Where(c => c.ProfileId == managedProfileId && trackIds.Contains(c.TrackId) && c.Path != null)
                    .Select(c => new { c.TrackId, c.Path })
                    .ToListAsync(ct);
                foreach (var c in copies)
                {
                    if (!string.IsNullOrWhiteSpace(c.Path) && File.Exists(c.Path))
                        managedPaths[c.TrackId] = c.Path;
                }
            }
        }
        var pushed = 0;
        foreach (var row in tracks)
        {
            var path = managedPaths.TryGetValue(row.Id, out var managed)
                ? managed
                : row.CurrentPath;
            if (path is not { Length: > 0 } || !File.Exists(path)) continue;
            var track = new Track
            {
                Title = row.Title,
                Artist = row.Artist,
                Album = row.Album,
                Duration = row.DurationMs is > 0
                    ? TimeSpan.FromMilliseconds(row.DurationMs.Value)
                    : null,
                CurrentTrackLocation = new FileLocation(path),
                IsLiked = true,
            };
            try
            {
                if (await writer.SetFavoriteAsync(connection, path, track, remap, ct))
                    pushed++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Pushing the heart for '{Title}' to {Server} failed", row.Title, profile.Name);
            }
        }
        return pushed;
    }
}
