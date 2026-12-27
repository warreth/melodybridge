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
                PreferredDownloaderId = SystemPlaylists.DownloadsPreferredDownloaderId,
                StrictQuality = false,
                AllowContainerChange = true,
                DownloadsRetentionDays = SystemPlaylists.DownloadsRetentionDays,
                DownloadsMaxSizeBytes = (long)(SystemPlaylists.DownloadsMaxGigabytes * 1024 * 1024 * 1024),
                DownloadsManagedConnectionId = await ResolveManagedConnectionIdAsync(ct),
                PublishToMediaServer = true,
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
            if (playlist.ArchiveEnabled
                || playlist.ArchiveProfileIds is not null
                || playlist.ArchiveDirectory is not null
                || playlist.ArchiveFormat is not null)
            {
                playlist.ArchiveEnabled = false;
                playlist.ArchiveProfileIds = null;
                playlist.ArchiveDirectory = null;
                playlist.ArchiveFormat = null;
                changed = true;
            }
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
            // Custom folders anywhere in a writable container directory are
            // valid; only invalid or system-root paths are reset to default.
            if (playlist.TargetDirectory is { Length: > 0 } target)
            {
                try
                {
                    var normalized = ValidateTargetDirectory(target, musicPath);
                    if (!string.Equals(normalized, target, StringComparison.Ordinal))
                    {
                        playlist.TargetDirectory = normalized;
                        changed = true;
                    }
                }
                catch (ArgumentException)
                {
                    playlist.TargetDirectory = null;
                    changed = true;
                    _logger.LogWarning(
                        "Downloads target folder '{Path}' is not a valid writable path; using the default folder",
                        target);
                }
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
            // created is adopted while the field is still empty and the
            // playlist is still enabled for the structured media library.
            if (playlist.PublishToMediaServer
                && string.IsNullOrWhiteSpace(playlist.DownloadsManagedConnectionId))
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
            playlist, musicPath, playlistFolders);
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

    private static readonly string[] DisallowedSystemRoots =
    [
        "/bin", "/boot", "/dev", "/etc", "/lib", "/lib64",
        "/proc", "/root", "/run", "/sbin", "/sys", "/usr", "/var",
    ];

    /// <summary>
    /// Validates and normalizes an optional custom folder for the built-in
    /// Downloads playlist. An empty value clears the override (using the
    /// default folder under the music path); any non-empty absolute path
    /// outside dangerous OS system roots is allowed.
    /// </summary>
    public static string? ValidateTargetDirectory(string? raw, string musicPath)
    {
        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return null;
        if (!Path.IsPathRooted(trimmed))
            throw new ArgumentException("Downloads folder must be an absolute path.");

        string normalized;
        try
        {
            normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException("Downloads folder is not a valid path.", ex);
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(normalized) ?? string.Empty);
        var musicFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(musicPath));
        if (normalized.Length == 0
            || (string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase)
                && !PlaylistRules.PathEquals(normalized, musicFull)))
        {
            throw new ArgumentException("Downloads folder cannot be a filesystem root.");
        }

        if (!PlaylistRules.PathEquals(normalized, musicFull) && IsSystemRootPath(normalized))
        {
            throw new ArgumentException("Downloads folder cannot be a system root directory.");
        }

        return normalized;
    }

    private static bool IsSystemRootPath(string normalized)
    {
        foreach (var sys in DisallowedSystemRoots)
        {
            if (PlaylistRules.PathEquals(normalized, sys))
                return true;
        }
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(winDir)
            && PlaylistRules.PathEquals(normalized, Path.TrimEndingDirectorySeparator(Path.GetFullPath(winDir))))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Returns non-blocking informational hints for a Downloads folder (for
    /// example when hardlinks may fall back to copies across filesystems or
    /// when the path overlaps an archive folder).
    /// </summary>
    public async Task<IReadOnlyList<string>> GetTargetDirectoryHintsAsync(
        string? targetDirectory, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await GetTargetDirectoryHintsAsync(db, _settings, targetDirectory, ct);
    }

    public static async Task<IReadOnlyList<string>> GetTargetDirectoryHintsAsync(
        MelodyBridgeDbContext db,
        SettingsStore settings,
        string? targetDirectory,
        CancellationToken ct = default)
    {
        var trimmed = targetDirectory?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) return Array.Empty<string>();

        var musicPath = await settings.GetAsync("music_path", "/music", ct);
        string normalized;
        try
        {
            normalized = ValidateTargetDirectory(trimmed, musicPath) ?? string.Empty;
        }
        catch (ArgumentException)
        {
            return Array.Empty<string>();
        }
        if (normalized.Length == 0) return Array.Empty<string>();

        var hints = new List<string>();
        var musicFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(musicPath));
        if (!PlaylistRules.PathIsUnder(normalized, new[] { musicFull })
            && !PlaylistRules.PathEquals(normalized, musicFull))
        {
            hints.Add("This folder is outside your main music path. If it is on a different filesystem from your managed library, hardlinks will fall back to file copies.");
        }

        var archivePaths = new List<string>();
        var globalArchive = await settings.GetAsync("archive_path", "", ct);
        if (!string.IsNullOrWhiteSpace(globalArchive))
            archivePaths.Add(globalArchive);
        var userArchiveRoots = await db.ArchiveProfiles.AsNoTracking()
            .Where(p => p.Enabled && p.ManagedBy == null)
            .Select(p => p.RootPath)
            .ToListAsync(ct);
        archivePaths.AddRange(userArchiveRoots);

        foreach (var archiveRoot in archivePaths)
        {
            if (string.IsNullOrWhiteSpace(archiveRoot)) continue;
            if (PlaylistRules.PathEquals(normalized, archiveRoot)
                || PlaylistRules.PathIsUnder(normalized, new[] { archiveRoot })
                || PlaylistRules.PathIsUnder(archiveRoot, new[] { normalized }))
            {
                hints.Add("This folder overlaps an archive folder. Auto-cleanup only deletes tracked temporary Downloads items, but keeping Downloads separate from permanent archives is recommended.");
                break;
            }
        }

        return hints;
    }

    public static async Task<string?> ApplyTargetDirectoryAsync(
        MelodyBridgeDbContext db,
        SettingsStore settings,
        PlaylistEntity playlist,
        string? targetDirectory,
        CancellationToken ct = default)
    {
        if (targetDirectory is null || !playlist.IsSystemDownloads)
            return playlist.TargetDirectory;

        var musicPath = await settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await settings.GetBoolAsync("playlist_folders", true, ct);
        var validated = ValidateTargetDirectory(targetDirectory, musicPath);
        if (validated is not null)
        {
            var managedRoots = await db.ArchiveProfiles.AsNoTracking()
                .Where(p => p.ManagedBy != null && p.ManagedBy != ArchiveProfileStore.RetiredOwner)
                .Select(p => new { p.Name, p.RootPath })
                .ToListAsync(ct);
            foreach (var managed in managedRoots)
            {
                if (PlaylistRules.PathEquals(validated, managed.RootPath)
                    || PlaylistRules.PathIsUnder(validated, new[] { managed.RootPath })
                    || PlaylistRules.PathIsUnder(managed.RootPath, new[] { validated }))
                {
                    throw new ArgumentException(
                        $"Downloads folder cannot overlap the managed Jellyfin library '{managed.Name}'.");
                }
            }
        }

        playlist.TargetDirectory = validated;
        var effective = PlaylistRules.ResolvePlaylistFolder(
            playlist, musicPath, playlistFolders);
        await ScanLocations.EnsureAsync(db, effective, ct);
        return validated;
    }

    /// <summary>
    /// Writes the Downloads settings and two-way toggle. Null leaves a value
    /// alone, so a caller that only changes one field does not reset the others.
    /// </summary>
    public async Task UpdateSettingsAsync(
        int? retentionDays = null,
        long? maxBytes = null,
        string? quality = null,
        string? managedConnectionId = null,
        bool? twoWaySync = null,
        string? targetDirectory = null,
        string? preferredDownloaderId = null,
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
        var previousFormat = playlist.PreferredFormat;
        if (!string.IsNullOrWhiteSpace(quality) && PlaylistStore.IsValidFormat(quality))
            playlist.PreferredFormat = quality;
        if (preferredDownloaderId is not null)
            playlist.PreferredDownloaderId = preferredDownloaderId.Length == 0
                ? null
                : preferredDownloaderId.Trim();
        if (managedConnectionId is not null)
        {
            playlist.DownloadsManagedConnectionId = managedConnectionId.Length == 0
                ? null
                : managedConnectionId;
            playlist.PublishToMediaServer = managedConnectionId.Length > 0;
        }
        if (twoWaySync is { } enabled)
            playlist.TwoWaySyncEnabled = enabled;
        if (targetDirectory is not null)
            await ApplyTargetDirectoryAsync(db, _settings, playlist, targetDirectory, ct);
        await db.SaveChangesAsync(ct);
        if (!string.Equals(previousFormat, playlist.PreferredFormat, StringComparison.OrdinalIgnoreCase))
        {
            await SqliteDatabase.RetryBusyAsync(() => db.Tracks
                .Where(t => t.PlaylistEntityId == SystemPlaylists.DownloadsId && t.AutoUpgradeAttempted)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.AutoUpgradeAttempted, false), ct), ct: ct);
        }
        _changes?.Bump();
    }
}
