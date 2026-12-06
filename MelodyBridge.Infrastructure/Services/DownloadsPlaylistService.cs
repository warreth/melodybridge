using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Owns the built-in Downloads playlist: creates it on startup, reads and
/// writes its cleanup policy, and resolves which media connection gets the
/// managed hard link. One small service so the pages, the API and the
/// background passes never disagree about the defaults.
/// </summary>
public sealed class DownloadsPlaylistService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly MediaServerProfileStore _profiles;
    private readonly SettingsStore _settings;
    private readonly ILogger<DownloadsPlaylistService> _logger;
    private readonly DataChangeTracker? _changes;

    public DownloadsPlaylistService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        MediaServerProfileStore profiles,
        SettingsStore settings,
        ILogger<DownloadsPlaylistService> logger,
        DataChangeTracker? changes = null)
    {
        _dbFactory = dbFactory;
        _profiles = profiles;
        _settings = settings;
        _logger = logger;
        _changes = changes;
    }

    /// <summary>
    /// Creates the Downloads row on first start. Existing rows keep every
    /// user setting; only a missing flag is healed.
    /// </summary>
    public async Task<PlaylistEntity> EnsureAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);

        // A user playlist may already carry the display name. The system
        // row owns that name, so the other row gets a distinct name and
        // keeps all its tracks and settings.
        var conflict = await db.Playlists.FirstOrDefaultAsync(
            p => p.Id != SystemPlaylists.DownloadsId
                 && p.Name == SystemPlaylists.DownloadsName, ct);
        if (conflict is not null)
        {
            conflict.Name = await UniquePlaylistNameAsync(
                db, SystemPlaylists.DownloadsName + " (user)", conflict.Id, ct);
            _logger.LogInformation(
                "Renamed the existing user playlist 'Downloads' to '{Name}' for the built-in playlist",
                conflict.Name);
            await db.SaveChangesAsync(ct);
        }

        var playlist = await db.Playlists
            .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.DownloadsId, ct);
        if (playlist is null)
        {
            playlist = new PlaylistEntity
            {
                Id = SystemPlaylists.DownloadsId,
                Name = SystemPlaylists.DownloadsName,
                SourceUrl = SystemPlaylists.DownloadsSourceUrl,
                SourcePlatform = Platform.Unknown,
                IsSystemDownloads = true,
                PreferredFormat = SystemPlaylists.DownloadsQuality,
                StrictQuality = false,
                AllowContainerChange = true,
                DownloadsRetentionDays = SystemPlaylists.DownloadsRetentionDays,
                DownloadsMaxSizeBytes = (long)(SystemPlaylists.DownloadsMaxGigabytes * 1024 * 1024 * 1024),
                DownloadsManagedConnectionId = await ResolveManagedConnectionIdAsync(ct),
                ArchiveEnabled = false,
                TwoWaySyncEnabled = false,
                LastSyncStatus = SyncStatus.Completed,
            };
            db.Playlists.Add(playlist);
            await db.SaveChangesAsync(ct);
            _logger.LogInformation(
                "Created the built-in Downloads playlist (quality {Quality}, retention {Days} days)",
                playlist.PreferredFormat, playlist.DownloadsRetentionDays);
        }
        else
        {
            var changed = false;
            var globalArchivePath = await _settings.GetAsync("archive_path", "", ct);
            await ArchiveWarningPolicy.ClearDisabledArchiveWarningsAsync(
                db, globalArchivePath, SystemPlaylists.DownloadsId, ct);
            if (db.ChangeTracker.HasChanges())
                changed = true;
            if (!playlist.IsSystemDownloads)
            {
                playlist.IsSystemDownloads = true;
                changed = true;
            }
            // A renamed dashboard row must not hide the system playlist.
            if (!string.Equals(playlist.Name, SystemPlaylists.DownloadsName, StringComparison.Ordinal))
            {
                playlist.Name = SystemPlaylists.DownloadsName;
                changed = true;
            }
            // A system row may never point outside the music root. Cleanup
            // refuses such a path anyway, but normalizing it here keeps
            // every new download in the expected folder.
            if (playlist.TargetDirectory is { Length: > 0 } target
                && !PlaylistRules.PathIsUnder(target, new[] { musicPath })
                && !PlaylistRules.PathEquals(target, musicPath))
            {
                playlist.TargetDirectory = null;
                changed = true;
                _logger.LogWarning(
                    "Downloads target folder '{Path}' is outside the music root; using the default folder",
                    target);
            }
            // An older build could store the app's Subsonic or Plex
            // default here. The managed link is Jellyfin-only, so a target
            // that cannot be used is cleared instead of shown in the UI.
            if (playlist.DownloadsManagedConnectionId is { Length: > 0 } managedId)
            {
                var managed = await _profiles.FindAsync(managedId, ct);
                if (managed is null
                    || !string.Equals(managed.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))
                {
                    playlist.DownloadsManagedConnectionId = null;
                    changed = true;
                }
            }
            // A default Jellyfin connection added after the system row was
            // created is adopted while the field is still empty.
            if (string.IsNullOrWhiteSpace(playlist.DownloadsManagedConnectionId))
            {
                var adopted = await ResolveManagedConnectionIdAsync(ct);
                if (!string.IsNullOrWhiteSpace(adopted))
                {
                    playlist.DownloadsManagedConnectionId = adopted;
                    changed = true;
                }
            }
            if (changed) await db.SaveChangesAsync(ct);
        }

        // Existing Downloads rows predate AddedAt. Backfill it once from
        // the oldest fact available so retention starts from a real stamp
        // instead of treating the row as immortal.
        var missingAdded = await db.Tracks
            .Where(track => track.PlaylistEntityId == playlist.Id && track.AddedAt == null)
            .ToListAsync(ct);
        if (missingAdded.Count > 0)
        {
            foreach (var track in missingAdded)
                track.AddedAt = track.LastSeenAt ?? DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        // The Downloads folder is where manual and API files land; the
        // scanner must know it so a rebuilt database can adopt them by
        // MELODY_ID like any other playlist folder.
        var folder = PlaylistRules.ResolvePlaylistFolder(
            playlist.TargetDirectory, musicPath, playlist.Name, playlistFolders);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            await PlaylistQueries.EnsureScanLocationAsync(db, folder, ct);
            await db.SaveChangesAsync(ct);
        }

        return playlist;
    }

    private static async Task<string> UniquePlaylistNameAsync(
        MelodyBridgeDbContext db, string preferred, string excludeId, CancellationToken ct)
    {
        var name = preferred;
        var suffix = 2;
        while (await db.Playlists.AnyAsync(
                   p => p.Id != excludeId && p.Name == name, ct))
        {
            name = $"{preferred} {suffix++}";
        }
        return name;
    }

    /// <summary>
    /// A database created before two-way sync existed starts with the
    /// global poller off. A setting the user already saved is never
    /// overwritten.
    /// </summary>
    public static async Task ApplyUpgradeDefaultsAsync(
        SettingsStore settings, bool databaseExistedAtStartup,
        CancellationToken ct = default)
    {
        if (!databaseExistedAtStartup) return;
        if (string.IsNullOrWhiteSpace(
                await settings.GetAsync("two_way_sync_enabled", "", ct)))
        {
            await settings.SetAsync("two_way_sync_enabled", "false", ct);
        }
    }

    /// <summary>The Downloads row, or null on a database that never booted.</summary>
    public async Task<PlaylistEntity?> GetAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.DownloadsId, ct);
    }

    /// <summary>
    /// The app-default media connection: the explicit setting first, then
    /// a profile that matches the legacy jellyfin_* rows, then the first
    /// Jellyfin profile. Null when the app has no Jellyfin connection.
    /// </summary>
    public Task<string?> ResolveDefaultConnectionIdAsync(CancellationToken ct = default)
        => ResolveConnectionIdAsync(jellyfinOnly: false, ct);

    /// <summary>
    /// The connection whose managed Jellyfin library can receive Downloads
    /// links. Unlike the app default this never returns Subsonic or Plex.
    /// </summary>
    public Task<string?> ResolveManagedConnectionIdAsync(CancellationToken ct = default)
        => ResolveConnectionIdAsync(jellyfinOnly: true, ct);

    private async Task<string?> ResolveConnectionIdAsync(
        bool jellyfinOnly, CancellationToken ct)
    {
        var profiles = await _profiles.GetAllAsync(ct);
        var explicitId = await _settings.GetAsync("default_media_server_profile_id", "", ct);
        var explicitProfile = explicitId.Length > 0
            ? profiles.FirstOrDefault(profile =>
                string.Equals(profile.Id, explicitId, StringComparison.Ordinal))
            : null;
        if (explicitProfile is not null
            && (!jellyfinOnly
                || string.Equals(explicitProfile.Kind, "Jellyfin",
                    StringComparison.OrdinalIgnoreCase)))
        {
            return explicitProfile.Id;
        }

        var legacyUrl = (await _settings.GetAsync("jellyfin_url", "", ct)).TrimEnd('/');
        if (legacyUrl.Length > 0)
        {
            var match = profiles.FirstOrDefault(profile =>
                string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase)
                && string.Equals(profile.BaseUrl.TrimEnd('/'), legacyUrl, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match.Id;
        }

        return profiles.FirstOrDefault(profile =>
            string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))?.Id;
    }

    /// <summary>The connection whose managed library receives Downloads links.</summary>
    public async Task<MediaServerProfile?> GetManagedConnectionAsync(CancellationToken ct = default)
    {
        var playlist = await GetAsync(ct);
        if (playlist?.DownloadsManagedConnectionId is not { Length: > 0 } id) return null;
        var profile = await _profiles.FindAsync(id, ct);
        return profile is { } found
            && string.Equals(found.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase)
                ? found
                : null;
    }

    /// <summary>Points Downloads at a new Jellyfin default when it had no
    /// usable target yet. An explicit other Jellyfin target is kept.</summary>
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
        var playlist = await db.Playlists
            .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.DownloadsId, ct);
        if (playlist is null) return;
        var current = playlist.DownloadsManagedConnectionId;
        if (!string.IsNullOrWhiteSpace(current))
        {
            var existing = await _profiles.FindAsync(current, ct);
            if (existing is not null
                && string.Equals(existing.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        playlist.DownloadsManagedConnectionId = connectionId;
        await db.SaveChangesAsync(ct);
        _changes?.Bump();
    }

    /// <summary>Clears the managed target when its connection is deleted.</summary>
    public async Task ClearManagedConnectionAsync(
        string connectionId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists
            .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.DownloadsId, ct);
        if (playlist is null
            || !string.Equals(playlist.DownloadsManagedConnectionId, connectionId,
                StringComparison.Ordinal))
        {
            return;
        }
        playlist.DownloadsManagedConnectionId = null;
        await db.SaveChangesAsync(ct);
        _changes?.Bump();
    }

    /// <summary>Effective retention in days; 0 disables the day rule.</summary>
    public static int EffectiveRetentionDays(PlaylistEntity playlist)
        => Math.Max(0, playlist.DownloadsRetentionDays ?? SystemPlaylists.DownloadsRetentionDays);

    /// <summary>Effective size cap in bytes; 0 disables the size rule.</summary>
    public static long EffectiveMaxBytes(PlaylistEntity playlist)
        => Math.Max(0, playlist.DownloadsMaxSizeBytes
            ?? (long)(SystemPlaylists.DownloadsMaxGigabytes * 1024 * 1024 * 1024));

    /// <summary>
    /// Writes the three Downloads settings and the two-way toggle. Null
    /// leaves a value alone, so a caller that only changes one field does
    /// not reset the others.
    /// </summary>
    public async Task UpdateSettingsAsync(
        int? retentionDays = null,
        long? maxBytes = null,
        string? quality = null,
        string? managedConnectionId = null,
        bool? twoWaySync = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists
            .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.DownloadsId, ct)
            ?? throw new InvalidOperationException("The Downloads playlist does not exist.");
        if (retentionDays is { } days)
            playlist.DownloadsRetentionDays = Math.Clamp(days, 0, 3650);
        if (maxBytes is { } bytes)
            playlist.DownloadsMaxSizeBytes = Math.Clamp(bytes, 0, long.MaxValue / 2);
        if (!string.IsNullOrWhiteSpace(quality) && PlaylistStore.IsValidFormat(quality))
            playlist.PreferredFormat = quality;
        if (managedConnectionId is not null)
            playlist.DownloadsManagedConnectionId = managedConnectionId.Length == 0
                ? null
                : managedConnectionId;
        if (twoWaySync is { } enabled)
            playlist.TwoWaySyncEnabled = enabled;
        await db.SaveChangesAsync(ct);
        _changes?.Bump();
    }
}
