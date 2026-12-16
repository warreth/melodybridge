using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Owns the built-in Liked Songs playlist and its links: the external
/// liked-song sources and the media-server connections whose favorites
/// sync with it. One small service so the pages, the 2-way poller and the
/// migration agree about the same rows.
/// </summary>
public sealed class LikedPlaylistService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly MediaServerProfileStore _profiles;
    private readonly SettingsStore _settings;
    private readonly ILogger<LikedPlaylistService> _logger;
    private readonly DataChangeTracker? _changes;

    public LikedPlaylistService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        MediaServerProfileStore profiles,
        SettingsStore settings,
        ILogger<LikedPlaylistService> logger,
        DataChangeTracker? changes = null)
    {
        _dbFactory = dbFactory;
        _profiles = profiles;
        _settings = settings;
        _logger = logger;
        _changes = changes;
    }

    /// <summary>
    /// Creates the system row on first start and heals its safe defaults
    /// on every later start. A user playlist that already carries the
    /// display name keeps its tracks but gives up the name.
    /// </summary>
    public async Task<PlaylistEntity> EnsureAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);

        var conflict = await db.Playlists.FirstOrDefaultAsync(
            p => p.Id != SystemPlaylists.LikedId
                 && p.Name == SystemPlaylists.LikedName, ct);
        if (conflict is not null)
        {
            conflict.Name = await UniquePlaylistNameAsync(
                db, SystemPlaylists.LikedName + " (user)", conflict.Id, ct);
            _logger.LogInformation(
                "Renamed the existing user playlist 'Liked Songs' to '{Name}' for the built-in playlist",
                conflict.Name);
            await db.SaveChangesAsync(ct);
        }

        var playlist = await db.Playlists
            .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.LikedId, ct);
        var created = playlist is null;
        if (playlist is null)
        {
            var defaultQuality = await _settings.GetAsync("default_quality", "auto", ct);
            var quality = PlaylistRules.IsValidFormat(defaultQuality)
                          && !string.Equals(defaultQuality, "auto", StringComparison.OrdinalIgnoreCase)
                ? defaultQuality
                : SystemPlaylists.LikedQuality;
            playlist = new PlaylistEntity
            {
                Id = SystemPlaylists.LikedId,
                Name = SystemPlaylists.LikedName,
                SourceUrl = SystemPlaylists.LikedSourceUrl,
                SourcePlatform = Platform.Unknown,
                IsSystemLiked = true,
                PreferredFormat = quality,
                StrictQuality = true,
                AllowContainerChange = false,
                TwoWaySyncEnabled = false,
                LastSyncStatus = SyncStatus.Completed,
            };
            db.Playlists.Add(playlist);
            await db.SaveChangesAsync(ct);
            _logger.LogInformation(
                "Created the built-in Liked Songs playlist (quality {Quality})", quality);
        }
        else
        {
            var changed = false;
            if (!playlist.IsSystemLiked)
            {
                playlist.IsSystemLiked = true;
                changed = true;
            }
            if (!string.Equals(playlist.Name, SystemPlaylists.LikedName, StringComparison.Ordinal))
            {
                playlist.Name = SystemPlaylists.LikedName;
                changed = true;
            }
            // The folder is fixed to the music root, like Downloads. A
            // stored path outside it is cleared so the default applies.
            if (playlist.TargetDirectory is { Length: > 0 } target
                && !PlaylistRules.PathIsUnder(target, new[] { musicPath })
                && !PlaylistRules.PathEquals(target, musicPath))
            {
                playlist.TargetDirectory = null;
                changed = true;
                _logger.LogWarning(
                    "Liked Songs target folder '{Path}' is outside the music root; using the default folder",
                    target);
            }
            if (string.IsNullOrWhiteSpace(playlist.PreferredFormat)
                || !PlaylistRules.IsValidFormat(playlist.PreferredFormat))
            {
                playlist.PreferredFormat = SystemPlaylists.LikedQuality;
                changed = true;
            }
            if (changed) await db.SaveChangesAsync(ct);
        }

        var missingAdded = await db.Tracks
            .Where(track => track.PlaylistEntityId == playlist.Id && track.AddedAt == null)
            .ToListAsync(ct);
        if (missingAdded.Count > 0)
        {
            foreach (var track in missingAdded)
                track.AddedAt = track.LastSeenAt ?? DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        var folder = PlaylistRules.ResolvePlaylistFolder(
            playlist, musicPath, playlistFolders);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            await PlaylistQueries.EnsureScanLocationAsync(db, folder, ct);
            await db.SaveChangesAsync(ct);
        }

        if (created && await ResolveDefaultJellyfinAsync(ct) is { } defaultId)
            await AdoptDefaultConnectionAsync(defaultId, ct);
        return playlist;
    }

    public async Task<PlaylistEntity?> GetAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.LikedId, ct);
    }

    private async Task<string?> ResolveDefaultJellyfinAsync(CancellationToken ct)
    {
        var profiles = await _profiles.GetAllAsync(ct);
        var explicitId = await _settings.GetAsync("default_media_server_profile_id", "", ct);
        var explicitProfile = explicitId.Length > 0
            ? profiles.FirstOrDefault(profile =>
                string.Equals(profile.Id, explicitId, StringComparison.Ordinal))
            : null;
        if (explicitProfile is not null
            && string.Equals(explicitProfile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))
        {
            return explicitProfile.Id;
        }
        var legacyUrl = (await _settings.GetAsync("jellyfin_url", "", ct)).TrimEnd('/');
        if (legacyUrl.Length > 0)
        {
            var match = profiles.FirstOrDefault(profile =>
                string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase)
                && string.Equals(profile.BaseUrl.TrimEnd('/'), legacyUrl,
                    StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match.Id;
        }
        return profiles.FirstOrDefault(profile =>
            string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>
    /// A fresh install with a default Jellyfin connection starts with its
    /// hearts linked. An upgraded database with legacy Liked playlists is
    /// left alone until the user chooses.
    /// </summary>
    public async Task AdoptDefaultConnectionAsync(
        string connectionId, CancellationToken ct = default)
    {
        var profile = await _profiles.FindAsync(connectionId, ct);
        if (profile is null
            || !string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.LikedId, ct);
        if (playlist is null) return;
        if (await db.LikedPlaylistConnections.AnyAsync(
                row => row.PlaylistEntityId == SystemPlaylists.LikedId, ct))
        {
            return;
        }
        var hasLegacy = await db.Playlists.AsNoTracking()
            .Where(p => p.Id != SystemPlaylists.LikedId && !p.IsSystemDownloads && !p.IsSystemLiked)
            .ToListAsync(ct);
        if (hasLegacy.Any(IsLegacyLikedSource)) return;

        db.LikedPlaylistConnections.Add(new LikedPlaylistConnectionEntity
        {
            PlaylistEntityId = SystemPlaylists.LikedId,
            MediaServerProfileId = connectionId,
            PushFavorites = true,
            TwoWaySyncEnabled = true,
        });
        await db.SaveChangesAsync(ct);
        _changes?.Bump();
    }

    /// <summary>
    /// External liked-song sources for the system playlist. Media-server
    /// claim rows (`media:<connection id>`) stay internal: they are not
    /// user accounts and cannot be synced or disconnected from this list.
    /// </summary>
    public async Task<List<PlaylistSourceEntity>> GetSourcesAsync(
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.PlaylistSources.AsNoTracking()
            .Where(source => source.PlaylistEntityId == SystemPlaylists.LikedId
                && !source.SourceUrl.StartsWith("media:"))
            .OrderBy(source => source.DisplayName)
            .ToListAsync(ct);
    }

    /// <summary>Source refresh cadence for the background scheduler.</summary>
    public static readonly TimeSpan SourceAutoSyncInterval = TimeSpan.FromHours(1);

    /// <summary>Sources whose automatic refresh is due. ForceAll (a manual
    /// pass from the Tasks page) drops the due check but keeps every other
    /// rule, so a manual run syncs the same sources a due cycle would.</summary>
    public async Task<List<PlaylistSourceEntity>> GetDueAutoSyncSourcesAsync(
        DateTime now, CancellationToken ct = default, bool forceAll = false)
    {
        var cutoff = now - SourceAutoSyncInterval;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var query = db.PlaylistSources.AsNoTracking()
            .Where(source => source.PlaylistEntityId == SystemPlaylists.LikedId
                && source.AutoSyncEnabled
                && !source.SourceUrl.StartsWith("media:"));
        if (!forceAll)
            query = query.Where(source =>
                (source.LastAttemptAt ?? source.LastSyncedAt ?? source.CreatedAt) <= cutoff);
        return await query.ToListAsync(ct);
    }

    /// <summary>Media-server connections whose hearts sync with Liked Songs.</summary>
    public async Task<List<LikedPlaylistConnectionEntity>> GetConnectionsAsync(
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.LikedPlaylistConnections.AsNoTracking()
            .Where(connection => connection.PlaylistEntityId == SystemPlaylists.LikedId)
            .ToListAsync(ct);
    }

    /// <summary>Adds or updates one external source by provider and URL.</summary>
    public async Task<PlaylistSourceEntity> UpsertSourceAsync(
        string provider, string? accountId, string sourceUrl, string displayName,
        string syncMode = "Additive", bool autoSync = false,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var source = await db.PlaylistSources.FirstOrDefaultAsync(
            row => row.PlaylistEntityId == SystemPlaylists.LikedId
                && row.Provider == provider
                && row.SourceUrl == sourceUrl, ct);
        if (source is null)
        {
            source = new PlaylistSourceEntity
            {
                PlaylistEntityId = SystemPlaylists.LikedId,
                Provider = provider,
                AccountId = accountId,
                SourceUrl = sourceUrl,
                DisplayName = displayName,
                SyncMode = syncMode,
                AutoSyncEnabled = autoSync,
            };
            db.PlaylistSources.Add(source);
        }
        else
        {
            source.AccountId = accountId ?? source.AccountId;
            source.DisplayName = displayName;
            source.SyncMode = syncMode;
            // A re-import must not silently switch off the source's Auto
            // setting; the panel toggle is the explicit control.
            source.AutoSyncEnabled |= autoSync;
        }
        await db.SaveChangesAsync(ct);
        _changes?.Bump();
        return source;
    }

    /// <summary>
    /// Finds or creates the media-server source row that tracks favorite
    /// claims for one connection. The row is an identity, not a visible
    /// import source.
    /// </summary>
    public async Task<PlaylistSourceEntity> EnsureServerSourceAsync(
        MediaServerProfile profile, CancellationToken ct = default)
    {
        var provider = MediaServerKinds.Canonical(profile.Kind).ToLowerInvariant();
        var sourceUrl = "media:" + profile.Id;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var source = await db.PlaylistSources.FirstOrDefaultAsync(
            row => row.PlaylistEntityId == SystemPlaylists.LikedId
                && row.Provider == provider
                && row.SourceUrl == sourceUrl, ct);
        if (source is null)
        {
            source = new PlaylistSourceEntity
            {
                PlaylistEntityId = SystemPlaylists.LikedId,
                Provider = provider,
                AccountId = profile.Id,
                SourceUrl = sourceUrl,
                DisplayName = profile.Name,
                SyncMode = "Additive",
            };
            db.PlaylistSources.Add(source);
            await db.SaveChangesAsync(ct);
        }
        return source;
    }

    /// <summary>
    /// Links one track to an external source. The unique index makes a
    /// repeated link a no-op instead of a second claim.
    /// </summary>
    public async Task AddTrackSourceAsync(
        int trackId, string sourceId, string? externalId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await AddTrackSourceCoreAsync(db, trackId, sourceId, externalId, ct);
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
    }

    internal static async Task AddTrackSourceCoreAsync(
        MelodyBridgeDbContext db, int trackId, string sourceId, string? externalId,
        CancellationToken ct = default)
    {
        // A merge can claim the same track and source several times before
        // the first row is saved. The unique index only sees the database,
        // so a pending duplicate would fail the whole transaction.
        var pending = db.ChangeTracker.Entries<PlaylistTrackSourceEntity>()
            .Any(entry => entry.State != EntityState.Deleted
                && entry.Entity.TrackId == trackId
                && entry.Entity.PlaylistSourceId == sourceId);
        if (pending) return;
        var exists = await db.PlaylistTrackSources.AnyAsync(
            link => link.TrackId == trackId && link.PlaylistSourceId == sourceId, ct);
        if (exists) return;
        db.PlaylistTrackSources.Add(new PlaylistTrackSourceEntity
        {
            TrackId = trackId,
            PlaylistSourceId = sourceId,
            ExternalId = externalId,
        });
    }

    /// <summary>
    /// Removes one source and its claims. A track leaves the playlist only
    /// when no other source claims it and no local pin keeps it; its file
    /// is never deleted here.
    /// </summary>
    public async Task<PlaylistSourceDetachResult> DetachSourceAsync(
        string sourceId, CancellationToken ct = default)
    {
        return await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var source = await db.PlaylistSources.FirstOrDefaultAsync(
                row => row.Id == sourceId
                    && row.PlaylistEntityId == SystemPlaylists.LikedId, ct);
            if (source is null) return new PlaylistSourceDetachResult(false, 0, 0);
            var links = await db.PlaylistTrackSources
                .Where(link => link.PlaylistSourceId == sourceId)
                .ToListAsync(ct);
            var trackIds = links.Select(link => link.TrackId).Distinct().ToList();
            db.PlaylistTrackSources.RemoveRange(links);
            db.PlaylistSources.Remove(source);
            await db.SaveChangesAsync(ct);

            var removed = 0;
            foreach (var trackId in trackIds)
            {
                if (await RemoveIfUnclaimedAsync(db, trackId, ct)) removed++;
            }
            await db.SaveChangesAsync(ct);
            await UpdateTrackCountAsync(db, ct);
            await db.SaveChangesAsync(ct);
            _changes?.Bump();
            return new PlaylistSourceDetachResult(true, trackIds.Count, removed);
        }, ct: ct);
    }

    /// <summary>Sets the favorite toggles for one media connection.</summary>
    public async Task SetConnectionAsync(
        string profileId, bool pushFavorites, bool twoWaySync,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var connection = await db.LikedPlaylistConnections.FirstOrDefaultAsync(
            row => row.PlaylistEntityId == SystemPlaylists.LikedId
                && row.MediaServerProfileId == profileId, ct);
        if (connection is null)
        {
            connection = new LikedPlaylistConnectionEntity
            {
                PlaylistEntityId = SystemPlaylists.LikedId,
                MediaServerProfileId = profileId,
            };
            db.LikedPlaylistConnections.Add(connection);
        }
        connection.PushFavorites = pushFavorites;
        connection.TwoWaySyncEnabled = twoWaySync;
        await db.SaveChangesAsync(ct);
        _changes?.Bump();
    }

    /// <summary>Turns the automatic refresh of one external source on or off.</summary>
    public async Task SetSourceAutoSyncAsync(
        string sourceId, bool enabled, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var source = await db.PlaylistSources.FirstOrDefaultAsync(
            row => row.Id == sourceId
                && row.PlaylistEntityId == SystemPlaylists.LikedId, ct);
        if (source is null || source.SourceUrl.StartsWith("media:")) return;
        source.AutoSyncEnabled = enabled;
        if (enabled) source.LastAttemptAt = null;
        await db.SaveChangesAsync(ct);
        _changes?.Bump();
    }

    /// <summary>Legacy playlists that imported a liked source before the
    /// built-in Liked Songs row existed.</summary>
    public async Task<List<PlaylistEntity>> GetLegacyLikedPlaylistsAsync(
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Playlists.AsNoTracking()
            .Where(p => p.Id != SystemPlaylists.LikedId && !p.IsSystemDownloads && !p.IsSystemLiked)
            .ToListAsync(ct);
        return rows.Where(IsLegacyLikedSource).ToList();
    }

    public static bool IsLegacyLikedSource(PlaylistEntity playlist)
    {
        var source = playlist.SourceUrl ?? string.Empty;
        if (source.Equals(SystemPlaylists.LikedSourceUrl, StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("migrated:copy:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return source.StartsWith("spotify:liked", StringComparison.OrdinalIgnoreCase)
               || source.StartsWith("spotify:web-liked", StringComparison.OrdinalIgnoreCase)
               || source.StartsWith("youtube:liked", StringComparison.OrdinalIgnoreCase)
               || source.Equals("applemusic:library-songs", StringComparison.OrdinalIgnoreCase)
               || source.Equals("spotify:import:liked", StringComparison.OrdinalIgnoreCase)
               || source.Contains(":liked", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when another source or a local pin still claims the row.</summary>
    internal static async Task<bool> IsClaimedAsync(
        MelodyBridgeDbContext db, int trackId, CancellationToken ct)
    {
        var track = await db.Tracks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == trackId, ct);
        if (track is null) return false;
        // A user pin (Local, Api or a deliberately pinned source row)
        // survives source removal. A media-server row is different: its
        // claim is the server link itself, so an unlike removes it once
        // no other source claims it.
        if (track.PinnedLocal
            && !string.Equals(track.Origin, TrackOrigins.MediaServer, StringComparison.Ordinal))
        {
            return true;
        }
        if (await db.PlaylistTrackSources.AnyAsync(link => link.TrackId == trackId, ct))
            return true;
        return false;
    }

    internal static async Task<bool> RemoveIfUnclaimedAsync(
        MelodyBridgeDbContext db, int trackId, CancellationToken ct)
    {
        if (await IsClaimedAsync(db, trackId, ct)) return false;
        var track = await db.Tracks.FirstOrDefaultAsync(t => t.Id == trackId, ct);
        if (track is null) return false;
        // A pure source or media-server row with no claim left goes. A
        // manually added row (Local/Api) is protected by IsClaimedAsync.
        var copies = await db.TrackArchiveCopies
            .Where(copy => copy.TrackId == trackId)
            .ToListAsync(ct);
        db.TrackArchiveCopies.RemoveRange(copies);
        db.Tracks.Remove(track);
        return true;
    }

    internal static async Task UpdateTrackCountAsync(
        MelodyBridgeDbContext db, CancellationToken ct)
    {
        var row = await db.Playlists.FirstOrDefaultAsync(
            p => p.Id == SystemPlaylists.LikedId, ct);
        if (row is null) return;
        row.TrackCount = await db.Tracks.CountAsync(
            track => track.PlaylistEntityId == SystemPlaylists.LikedId, ct);
    }

    private static async Task<string> UniquePlaylistNameAsync(
        MelodyBridgeDbContext db, string preferred, string excludeId, CancellationToken ct)
    {
        var name = preferred;
        var suffix = 2;
        while (await db.Playlists.AnyAsync(p => p.Id != excludeId && p.Name == name, ct))
            name = $"{preferred} {suffix++}";
        return name;
    }
}

public sealed record PlaylistSourceDetachResult(
    bool Removed, int LinkedTracks, int TracksRemoved);
