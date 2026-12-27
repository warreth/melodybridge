using System.Text.Json;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Reading, listing, lifecycle and settings for stored playlists, plus the
/// two maintenance passes (recompute audio facts and re-tag the library).
/// Owns its own database contexts; no download or source logic lives here.
/// </summary>
internal sealed class PlaylistQueries
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SettingsStore _settings;
    private readonly CoverArtFetcher? _coverArt;
    private readonly LyricsResolver? _lyrics;
    private readonly ILogger _logger;
    private readonly DataChangeTracker _changes;
    /// <summary>Quality-check options; the recompute pass re-runs the
    /// spectrum verdict with them so a check that was skipped or ran with
    /// older rules can be settled from the UI.</summary>
    private readonly Func<Audio.VerificationOptions> _verification;
    private readonly ArchiveCopyService? _archiveCopies;

    public PlaylistQueries(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        CoverArtFetcher? coverArt,
        LyricsResolver? lyrics,
        ILogger logger,
        DataChangeTracker? changes = null,
        Func<Audio.VerificationOptions>? verification = null,
        ArchiveCopyService? archiveCopies = null)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _coverArt = coverArt;
        _lyrics = lyrics;
        _logger = logger;
        _changes = changes ?? new DataChangeTracker();
        _verification = verification ?? (() => new Audio.VerificationOptions(Audio.SpectrumMode.Off));
        _archiveCopies = archiveCopies;
    }

    /// <summary>All persisted playlists (without tracks), newest sync first.
    /// The track count comes from the rows on every read; a stale stored
    /// value from an older version or an interrupted import is corrected on
    /// the returned entities, so a page can never show zero for a full list.
    /// The read does not write the stored column.</summary>
    public async Task<List<PlaylistEntity>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlists = await db.Playlists
            .AsNoTracking()
            .OrderByDescending(p => p.LastSyncAt ?? DateTime.MinValue)
            .ToListAsync(ct);
        await RefreshTrackCountsAsync(db, playlists, ct);
        return playlists;
    }

    private async Task RefreshTrackCountsAsync(
        MelodyBridgeDbContext db, IReadOnlyList<PlaylistEntity> playlists,
        CancellationToken ct)
    {
        if (playlists.Count == 0) return;
        var ids = playlists.Select(playlist => playlist.Id).ToList();
        var counts = (await db.Tracks.AsNoTracking()
                .Where(track => track.PlaylistEntityId != null
                    && ids.Contains(track.PlaylistEntityId))
                .GroupBy(track => track.PlaylistEntityId!)
                .Select(group => new { Id = group.Key, Count = group.Count() })
                .ToListAsync(ct))
            .ToDictionary(row => row.Id, row => row.Count, StringComparer.Ordinal);
        foreach (var playlist in playlists)
        {
            var actual = counts.GetValueOrDefault(playlist.Id);
            if (playlist.TrackCount == actual
                || KeepsDeclaredPartialCount(playlist, actual))
            {
                continue;
            }
            playlist.TrackCount = actual;
        }
    }

    /// <summary>A partial fetch stores the source's declared total on
    /// purpose, so the badge shows what is still missing. That value is
    /// not stale and must survive a read.</summary>
    private static bool KeepsDeclaredPartialCount(PlaylistEntity playlist, int actual)
        => playlist.TrackCount > actual
           && playlist.LastSyncStatus == SyncStatus.CompletedWithWarning
           && !string.IsNullOrWhiteSpace(playlist.SyncWarning);

    /// <summary>
    /// Download counters and the bytes the finished files take on disk,
    /// per playlist id, for the playlist cards.
    /// </summary>
    public async Task<Dictionary<string, (int downloaded, int failed, int total, long sizeBytes, int attention)>> GetDownloadStatsAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Tracks.AsNoTracking()
            .GroupBy(t => t.PlaylistEntityId)
            .Select(g => new
            {
                Id = g.Key,
                Downloaded = g.Count(t => t.DownloadStatus == "downloaded"),
                Failed = g.Count(t => t.DownloadStatus == "failed"),
                Total = g.Count(),
                SizeBytes = g.Where(t => t.DownloadStatus == "downloaded")
                    .Sum(t => t.FileSizeBytes ?? 0),
                // The same rows the playlist page's Needs attention filter
                // shows: failed downloads and open quality or dedup reviews.
                Attention = g.Count(t => t.DownloadStatus == "failed"
                    || t.DownloadStatus == "needs-review"
                    || (t.DownloadStatus == "downloaded" && t.ReviewKind != null)),
            })
            .ToListAsync(ct);

        return rows
            .Where(r => r.Id is not null)
            .ToDictionary(r => r.Id!, r => (r.Downloaded, r.Failed, r.Total, r.SizeBytes, r.Attention));
    }

    /// <summary>
    /// Pins or unpins one playlist. The list order is a view concern;
    /// the row keeps the choice across visits and sorts above the others.
    /// </summary>
    public async Task SetPinnedAsync(string playlistId, bool pinned, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (playlist is null || playlist.IsPinned == pinned) return;
        playlist.IsPinned = pinned;
        await db.SaveChangesAsync(ct);
        _changes.Bump();
    }

    /// <summary>
    /// The ids of the playlists already saved locally, for marking
    /// imports as duplicates. Matched on source platform + external id,
    /// the same pair a re-import updates instead of duplicating.
    /// </summary>
    public async Task<HashSet<string>> GetSavedExternalIdsAsync(
        Platform platform, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var ids = await db.Playlists.AsNoTracking()
            .Where(p => p.SourcePlatform == platform && p.ExternalId != null)
            .Select(p => p.ExternalId!)
            .ToListAsync(ct);
        return ids.ToHashSet();
    }

    /// <summary>
    /// Removes one track from a playlist snapshot and, when asked,
    /// deletes its files (the primary download and its archive copy).
    /// Hard link aware: a dedup file is one name of possibly several,
    /// so the delete removes this playlist's name only; another playlist
    /// still holding the same bytes (its own name, its own row) keeps a
    /// working file and an untouched database entry. When no other row
    /// still points at the exact path, the last name goes and the bytes
    /// are freed with it.
    /// </summary>
    public async Task<bool> RemoveTrackAsync(string playlistId, int trackId, bool deleteFile, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks
            .FirstOrDefaultAsync(t => t.Id == trackId && t.PlaylistEntityId == playlistId, ct);
        if (track is null) return false;

        var extraCopies = await db.TrackArchiveCopies
            .Where(copy => copy.TrackId == trackId)
            .ToListAsync(ct);
        if (deleteFile)
        {
            var paths = OwnPaths([track])
                .Concat(extraCopies
                    .Where(copy => !string.IsNullOrWhiteSpace(copy.Path))
                    .Select(copy => copy.Path!))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
            {
                // Another row on the same path (primary or archive) means
                // the name is shared: the file must survive for that row,
                // only this row disappears.
                if (await PathReferencedByOthersAsync(db, track.Id, path, ct)) continue;
                try { System.IO.File.Delete(path); } catch { /* best effort */ }
            }
        }
        db.TrackArchiveCopies.RemoveRange(extraCopies);
        var claims = await db.PlaylistTrackSources
            .Where(link => link.TrackId == trackId)
            .ToListAsync(ct);
        db.PlaylistTrackSources.RemoveRange(claims);
        var playlist = await db.Playlists.FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (playlist is not null)
        {
            playlist.TrackCount = await db.Tracks.CountAsync(
                t => t.PlaylistEntityId == playlistId && t.Id != trackId, ct);
        }
        var melodyId = track.MelodyId;
        db.Tracks.Remove(track);
        await db.SaveChangesAsync(ct);
        if (_archiveCopies is not null && !string.IsNullOrWhiteSpace(melodyId))
            await _archiveCopies.ReconcileCanonicalManagedLinksAsync([melodyId], ct);
        _changes.Bump();
        return true;
    }

    /// <summary>The distinct, non-empty file paths a set of rows points at.</summary>
    private static IEnumerable<string> OwnPaths(IEnumerable<TrackEntity> tracks)
        => tracks
            .SelectMany(t => new[] { t.CurrentPath, t.ArchivePath })
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Deletes one track's local files (the primary download and its
    /// archive copy) but keeps the row: it returns to "pending" so a later
    /// download restores it, with every measured fact cleared. Name-wise
    /// like every delete, so a path another row still references (a hard
    /// link twin) survives for that row. The deletion is verified: a file
    /// that cannot be deleted leaves the row exactly as it was, because
    /// resetting it would let the next scan re-adopt the same bytes as a
    /// fresh download.
    /// </summary>
    public async Task<TrackFileDeleteResult> DeleteTrackFilesAsync(
        string playlistId, int trackId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks
            .FirstOrDefaultAsync(t => t.Id == trackId && t.PlaylistEntityId == playlistId, ct);
        if (track is null) return new TrackFileDeleteResult(false, null);

        var hadFiles = false;
        var deleted = new List<string>();
        var extraCopies = await db.TrackArchiveCopies
            .Where(copy => copy.TrackId == trackId)
            .ToListAsync(ct);
        // Archive copies first: when one of them cannot be deleted, the
        // primary file the row points at is still on disk and the row stays
        // honest. The primary goes last.
        var pathsToDelete = OwnPaths([track])
            .Concat(extraCopies
                .Where(copy => !string.IsNullOrWhiteSpace(copy.Path))
                .Select(copy => copy.Path!))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var path in pathsToDelete
                     .OrderBy(p => string.Equals(p, track.CurrentPath, StringComparison.Ordinal) ? 1 : 0))
        {
            hadFiles = true;
            // Another row on the same path owns the name now: nothing of
            // this row's is left there, so the reset below is still honest.
            if (await PathReferencedByOthersAsync(db, track.Id, path, ct)) continue;
            if (!System.IO.File.Exists(path)) continue;
            try
            {
                System.IO.File.Delete(path);
                deleted.Add(path);
            }
            catch (Exception ex)
            {
                // The primary only fails after its archive copies went, so
                // clear the pointer to the copy that is gone: the row must
                // not claim an archive it no longer has.
                if (string.Equals(path, track.CurrentPath, StringComparison.Ordinal)
                    && deleted.Count > 0)
                {
                    // Only the archive pointer is stale: IsHardLink
                    // describes the primary file, which is still on disk.
                    track.ArchivePath = null;
                    track.ArchiveSizeBytes = null;
                    await db.SaveChangesAsync(ct);
                    _changes.Bump();
                }
                _logger.LogWarning(
                    "Could not delete {Path} of '{Title}': {Reason}", path, track.Title, ex.Message);
                return new TrackFileDeleteResult(false, $"could not delete {path}: {ex.Message}");
            }
        }

        var melodyId = track.MelodyId;
        db.TrackArchiveCopies.RemoveRange(extraCopies);
        track.CurrentPath = null;
        track.ArchivePath = null;
        track.ArchiveSizeBytes = null;
        track.IsHardLink = false;
        track.DownloadStatus = "pending";
        track.DownloadError = null;
        track.Warning = null;
        track.ReviewKind = null;
        track.ReviewText = null;
        track.SpectrumAccepted = false;
        track.SourcePluginId = null;
        track.AvoidPluginId = null;
        track.SkipDedup = false;
        track.Bitrate = null;
        track.SampleRateHz = null;
        track.FileSizeBytes = null;
        track.MediaType = null;
        track.LastSeenAt = null;
        await db.SaveChangesAsync(ct);
        if (_archiveCopies is not null && !string.IsNullOrWhiteSpace(melodyId))
            await _archiveCopies.ReconcileCanonicalManagedLinksAsync([melodyId], ct);
        _changes.Bump();
        return new TrackFileDeleteResult(hadFiles, null);
    }

    /// <summary>True when any other row still references the exact path,
    /// as its primary file or as its archive copy.</summary>
    private static async Task<bool> PathReferencedByOthersAsync(
        MelodyBridgeDbContext db, int trackId, string path, CancellationToken ct)
        => await db.Tracks.AsNoTracking()
               .AnyAsync(t => t.Id != trackId
                   && (t.CurrentPath == path || t.ArchivePath == path), ct)
           || await db.TrackArchiveCopies.AsNoTracking()
               .AnyAsync(copy => copy.TrackId != trackId && copy.Path == path, ct);

    /// <summary>
    /// What deleting a playlist with its files touches: the distinct
    /// primary and archive paths its tracks reference, and the bytes it
    /// knows for them. The rows already carry both sizes (the download and
    /// archive paths write them), so the dialog opens without statting
    /// every file; only a path from before sizes were stored is read from
    /// disk. The delete itself skips files that are already gone.
    /// </summary>
    public async Task<(int Files, long Bytes)> GetDeleteImpactAsync(
        string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var tracks = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == playlistId)
            .Select(t => new
            {
                t.CurrentPath, t.FileSizeBytes,
                t.ArchivePath, t.ArchiveSizeBytes,
            })
            .ToListAsync(ct);

        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path, long? size)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (sizes.TryGetValue(path, out var known) && known > 0) return;
            sizes[path] = size is > 0 ? size.Value : 0;
        }
        foreach (var track in tracks)
        {
            Add(track.CurrentPath, track.FileSizeBytes);
            Add(track.ArchivePath, track.ArchiveSizeBytes);
        }

        // A row from before sizes were stored: one stat, never the whole
        // playlist. A missing file keeps its zero and the delete skips it.
        foreach (var unknown in sizes.Where(entry => entry.Value <= 0).Select(e => e.Key).ToList())
        {
            try
            {
                var info = new FileInfo(unknown);
                if (info.Exists) sizes[unknown] = info.Length;
            }
            catch (Exception)
            {
                // An unreadable path cannot be judged: leave it at zero.
            }
        }

        return (sizes.Count, sizes.Values.Sum());
    }

    /// <summary>
    /// One persisted playlist including its current track snapshot, with
    /// only the columns the pages and the exports read. The track rows
    /// carry the resolved lyrics and the cover url, and a playlist of a
    /// few thousand tracks would drag megabytes of text into memory for
    /// a table that never shows them. Add a column here when a page
    /// starts to show it.
    /// </summary>
    public async Task<PlaylistEntity?> GetForDisplayAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists
            .AsNoTracking()
            .Where(p => p.Id == id)
            .Select(p => new PlaylistEntity
            {
                Id = p.Id,
                Name = p.Name,
                Description = p.Description,
                SourceUrl = p.SourceUrl,
                SourcePlatform = p.SourcePlatform,
                ExternalId = p.ExternalId,
                CoverImageUrl = p.CoverImageUrl,
                CoverImagePath = p.CoverImagePath,
                CoverIsCustom = p.CoverIsCustom,
                CoverUpdatedAt = p.CoverUpdatedAt,
                Owner = p.Owner,
                TrackCount = p.TrackCount,
                AutoSyncEnabled = p.AutoSyncEnabled,
                AutoSyncIntervalMinutes = p.AutoSyncIntervalMinutes,
                ScheduleCron = p.ScheduleCron,
                AutoDownloadEnabled = p.AutoDownloadEnabled,
                SyncMode = p.SyncMode,
                LastSyncAt = p.LastSyncAt,
                LastSyncStatus = p.LastSyncStatus,
                SyncWarning = p.SyncWarning,
                TargetDirectory = p.TargetDirectory,
                UsePlaylistSubfolder = p.UsePlaylistSubfolder,
                PublishToMediaServer = p.PublishToMediaServer,
                AllowCrossDiskPublishCopy = p.AllowCrossDiskPublishCopy,
                CachedSourceCoverUrl = p.CachedSourceCoverUrl,
                ArchiveDirectory = p.ArchiveDirectory,
                ArchiveFormat = p.ArchiveFormat,
                PreferredFormat = p.PreferredFormat,
                StrictQuality = p.StrictQuality,
                AllowContainerChange = p.AllowContainerChange,
                ArchiveEnabled = p.ArchiveEnabled,
                ArchiveProfileIds = p.ArchiveProfileIds,
                LastAttemptAt = p.LastAttemptAt,
                IsPinned = p.IsPinned,
                IsSystemDownloads = p.IsSystemDownloads,
                IsSystemLiked = p.IsSystemLiked,
                DownloadsRetentionDays = p.DownloadsRetentionDays,
                DownloadsMaxSizeBytes = p.DownloadsMaxSizeBytes,
                DownloadsManagedConnectionId = p.DownloadsManagedConnectionId,
                PreferredDownloaderId = p.PreferredDownloaderId,
                TwoWaySyncEnabled = p.TwoWaySyncEnabled,
                Tracks = p.Tracks
                    .OrderBy(t => t.Position)
                    .Select(t => new TrackEntity
                    {
                        Id = t.Id,
                        MelodyId = t.MelodyId,
                        ExternalId = t.ExternalId,
                        Title = t.Title,
                        Artist = t.Artist,
                        Album = t.Album,
                        MediaType = t.MediaType,
                        Bitrate = t.Bitrate,
                        SampleRateHz = t.SampleRateHz,
                        FileSizeBytes = t.FileSizeBytes,
                        DurationMs = t.DurationMs,
                        Position = t.Position,
                        AddedAt = t.AddedAt,
                        CurrentPath = t.CurrentPath,
                        ArchivePath = t.ArchivePath,
                        DownloadStatus = t.DownloadStatus,
                        DownloadError = t.DownloadError,
                        Warning = t.Warning,
                        SourcePluginId = t.SourcePluginId,
                        ReviewKind = t.ReviewKind,
                        ReviewText = t.ReviewText,
                        IsHardLink = t.IsHardLink,
                        SkipDedup = t.SkipDedup,
                        PlaylistEntityId = t.PlaylistEntityId,
                    })
                    .ToList(),
            })
            .FirstOrDefaultAsync(ct);
        if (playlist is not null)
        {
            var actual = playlist.Tracks.Count;
            if (!KeepsDeclaredPartialCount(playlist, actual))
                playlist.TrackCount = actual;
        }
        return playlist;
    }

    public async Task UpdateSettingsAsync(string playlistId, string? name, bool autoSync, int? intervalMinutes, string? targetDirectory, CancellationToken ct = default)
        => await UpdateSettingsAsync(playlistId, name, autoSync, intervalMinutes, targetDirectory, null, null, ct);

    public async Task UpdateSettingsAsync(string playlistId, string? name, bool autoSync, int? intervalMinutes, string? targetDirectory, PlaylistSyncMode? syncMode, string? preferredFormat = null, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Playlists.FindAsync(new object[] { playlistId }, ct)
            ?? throw new InvalidOperationException($"Playlist '{playlistId}' not found");
        if (!entity.IsSystem && name is { Length: > 0 } n) entity.Name = n;
        entity.AutoSyncEnabled = autoSync;
        entity.AutoSyncIntervalMinutes = autoSync ? intervalMinutes : null;
        // Empty clears the per-playlist override, null leaves it alone.
        // Downloads stays constrained inside the music path; Liked Songs
        // keeps its managed folder untouched.
        if (targetDirectory is not null)
        {
            if (entity.IsSystemDownloads)
                await DownloadsPlaylistService.ApplyTargetDirectoryAsync(
                    db, _settings, entity, targetDirectory, ct);
            else if (!entity.IsSystem)
                entity.TargetDirectory = targetDirectory.Length == 0 ? null : targetDirectory;
        }
        var previousFormat = entity.PreferredFormat;
        if (syncMode is not null) entity.SyncMode = syncMode.Value.ToString();
        if (preferredFormat is { Length: > 0 } fmt)
            entity.PreferredFormat = PlaylistStore.IsValidFormat(fmt) ? fmt : "auto";
        await db.SaveChangesAsync(ct);
        if (!string.Equals(previousFormat, entity.PreferredFormat, StringComparison.OrdinalIgnoreCase))
        {
            await SqliteDatabase.RetryBusyAsync(() => db.Tracks
                .Where(t => t.PlaylistEntityId == playlistId && t.AutoUpgradeAttempted)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.AutoUpgradeAttempted, false), ct), ct: ct);
        }
        _changes.Bump();
    }

    /// <summary>
    /// Schedule-based variant: the schedule string (empty or a cron
    /// expression, as ScanSchedule stores it) is the single source of
    /// truth; the legacy boolean and minutes columns are kept in sync so
    /// nothing reading them sees a lie.
    /// </summary>
    public async Task UpdateScheduleAsync(
        string playlistId, string? name, ScanSchedule schedule,
        string? targetDirectory = null, PlaylistSyncMode? syncMode = null,
        string? preferredFormat = null, string? archiveDirectory = null,
        string? archiveFormat = null, bool? autoDownload = null,
        bool? strictQuality = null, bool? allowContainerChange = null,
        bool? archiveEnabled = null, IReadOnlyList<string>? archiveProfileIds = null,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Playlists.FindAsync(new object[] { playlistId }, ct)
            ?? throw new InvalidOperationException($"Playlist '{playlistId}' not found");
        var previousName = entity.Name;
        var previousTarget = entity.TargetDirectory;
        var previousFormat = entity.PreferredFormat;
        var previousStrict = entity.StrictQuality;
        var previousAllowContainer = entity.AllowContainerChange;
        if (!entity.IsSystem && name is { Length: > 0 } n) entity.Name = n;
        entity.ScheduleCron = schedule.ToString();
        entity.AutoSyncEnabled = schedule.Mode != ScanScheduleMode.Manual;
        entity.AutoSyncIntervalMinutes = schedule.Mode == ScanScheduleMode.Interval
            ? schedule.IntervalMinutes
            : null;
        // Empty clears the per-playlist override (the default music path
        // takes over again), null leaves the stored value.
        if (targetDirectory is not null)
        {
            if (entity.IsSystemDownloads)
                await DownloadsPlaylistService.ApplyTargetDirectoryAsync(
                    db, _settings, entity, targetDirectory, ct);
            else if (!entity.IsSystem)
                entity.TargetDirectory = targetDirectory.Length == 0 ? null : targetDirectory;
        }
        if (syncMode is not null) entity.SyncMode = syncMode.Value.ToString();
        if (preferredFormat is { Length: > 0 } fmt)
            entity.PreferredFormat = PlaylistStore.IsValidFormat(fmt) ? fmt : "auto";
        // Downloads is a temporary holding folder; archive copies are always disabled on it.
        if (entity.IsSystemDownloads)
        {
            if (archiveEnabled == true
                || (archiveProfileIds is { Count: > 0 })
                || !string.IsNullOrWhiteSpace(archiveDirectory))
            {
                throw new ArgumentException(
                    "Archive copies are disabled for the Downloads playlist. Permanent tracks belong in Liked Songs or regular playlists.");
            }
            entity.ArchiveDirectory = null;
            entity.ArchiveFormat = null;
            entity.ArchiveEnabled = false;
            entity.ArchiveProfileIds = null;
        }
        else
        {
            // Archive copy: empty string clears the override (the global
            // default takes over again), null leaves the stored value. The
            // same rule as targetDirectory above. "default" is the explicit
            // UI form of clearing; "auto" means copy as-is for this playlist.
            if (archiveDirectory is not null)
                entity.ArchiveDirectory = archiveDirectory.Length == 0 ? null : archiveDirectory;
            if (archiveFormat is not null)
                entity.ArchiveFormat = archiveFormat.Length == 0 || archiveFormat == "default"
                    ? null
                    : archiveFormat;
            // Per-playlist archive switch: null leaves the stored value.
            if (archiveEnabled is { } archiveOn)
                entity.ArchiveEnabled = archiveOn;
            // An explicit profile selection owns the archive destinations from
            // now on. The old per-playlist folder/format overrides and the
            // master switch are no longer edited by the UI.
            if (archiveProfileIds is not null)
            {
                var keepLegacy = archiveProfileIds.Contains(
                    PlaylistArchiveSelection.LegacyId, StringComparer.Ordinal);
                entity.ArchiveProfileIds = PlaylistArchiveSelection.Serialize(archiveProfileIds);
                if (!keepLegacy)
                {
                    entity.ArchiveDirectory = null;
                    entity.ArchiveFormat = null;
                }
                entity.ArchiveEnabled = archiveProfileIds.Count > 0;
            }
        }
        // Auto-download toggle: null leaves the stored value, so callers
        // that only touch the schedule never reset it.
        if (autoDownload is { } ad)
            entity.AutoDownloadEnabled = ad;
        // Quality strictness: null leaves the stored value too.
        if (strictQuality is { } strict)
            entity.StrictQuality = strict;
        if (allowContainerChange is { } change)
            entity.AllowContainerChange = change;
        if (archiveEnabled is not null || archiveProfileIds is not null
            || archiveDirectory is not null || archiveFormat is not null)
        {
            var globalArchivePath = await _settings.GetAsync("archive_path", "", ct);
            await ArchiveWarningPolicy.ClearDisabledArchiveWarningsAsync(
                db, globalArchivePath, playlistId, ct);
        }

        // A normal library or archive destination folder where downloads land
        // joins ScanLocations so local scans and reconcilers find its tracks.
        var folderChanged = !PlaylistRules.PathEquals(previousTarget, entity.TargetDirectory)
            || !string.Equals(previousName, entity.Name, StringComparison.Ordinal);
        if (folderChanged && !entity.IsSystem)
        {
            var musicPath = await _settings.GetAsync("music_path", "/music", ct);
            var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
            var scanLocation = PlaylistRules.ResolveScanLocation(entity, musicPath, playlistFolders);
            if (!string.IsNullOrWhiteSpace(scanLocation) && Path.IsPathFullyQualified(scanLocation))
                await EnsureScanLocationAsync(db, scanLocation, ct);
        }

        await db.SaveChangesAsync(ct);
        if (!string.Equals(previousFormat, entity.PreferredFormat, StringComparison.OrdinalIgnoreCase)
            || previousStrict != entity.StrictQuality
            || previousAllowContainer != entity.AllowContainerChange)
        {
            await SqliteDatabase.RetryBusyAsync(() => db.Tracks
                .Where(t => t.PlaylistEntityId == playlistId && t.AutoUpgradeAttempted)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.AutoUpgradeAttempted, false), ct), ct: ct);
        }
        _changes.Bump();
    }

    public async Task UpdateStoragePolicyAsync(
        string playlistId, bool? usePlaylistSubfolder,
        bool? publishToMediaServer, bool? allowCrossDiskPublishCopy,
        CancellationToken ct = default,
        string? jellyfinSourceArchiveProfileId = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Playlists.FindAsync(new object[] { playlistId }, ct)
            ?? throw new InvalidOperationException($"Playlist '{playlistId}' not found");

        if (!entity.IsSystem)
        {
            if (usePlaylistSubfolder is { } sub)
                entity.UsePlaylistSubfolder = sub;
            if (publishToMediaServer is { } pub)
                entity.PublishToMediaServer = pub;
            if (allowCrossDiskPublishCopy is { } copy)
                entity.AllowCrossDiskPublishCopy = copy;

            var musicPath = await _settings.GetAsync("music_path", "/music", ct);
            var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
            var scanLocation = PlaylistRules.ResolveScanLocation(entity, musicPath, playlistFolders);
            if (!string.IsNullOrWhiteSpace(scanLocation) && Path.IsPathFullyQualified(scanLocation))
                await EnsureScanLocationAsync(db, scanLocation, ct);
        }
        else if (entity.IsSystemLiked)
        {
            if (usePlaylistSubfolder is { } sub)
                entity.UsePlaylistSubfolder = sub;
            if (publishToMediaServer is { } pub)
                entity.PublishToMediaServer = pub;
            if (allowCrossDiskPublishCopy is { } copy)
                entity.AllowCrossDiskPublishCopy = copy;
        }
        else if (entity.IsSystemDownloads)
        {
            entity.UsePlaylistSubfolder = false;
            if (publishToMediaServer is { } pub)
            {
                entity.PublishToMediaServer = pub;
                if (pub && string.IsNullOrWhiteSpace(entity.DownloadsManagedConnectionId))
                {
                    var managedOwner = await db.ArchiveProfiles.AsNoTracking()
                        .Where(p => p.Enabled && p.ManagedBy != null && p.ManagedBy.StartsWith("jellyfin:"))
                        .OrderBy(p => p.Priority)
                        .ThenBy(p => p.Name)
                        .Select(p => p.ManagedBy)
                        .FirstOrDefaultAsync(ct);
                    if (managedOwner is { Length: > 9 })
                        entity.DownloadsManagedConnectionId = managedOwner["jellyfin:".Length..];
                }
            }
            if (allowCrossDiskPublishCopy is { } copy)
                entity.AllowCrossDiskPublishCopy = copy;
        }

        if (jellyfinSourceArchiveProfileId is not null)
        {
            var trimmed = jellyfinSourceArchiveProfileId.Trim();
            entity.JellyfinSourceArchiveProfileId = trimmed.Length == 0 ? null : trimmed;
        }

        await db.SaveChangesAsync(ct);
        _changes.Bump();
    }

    /// <summary>
    /// Writes the Downloads-only policy. A null leaves the stored value
    /// alone; zero is an explicit "off" for either rule.
    /// </summary>
    public async Task UpdateDownloadsSettingsAsync(
        string playlistId, int? retentionDays, long? maxBytes,
        string? managedConnectionId, bool? twoWaySync, CancellationToken ct = default,
        string? preferredDownloaderId = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Playlists.FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (entity is null || !entity.IsSystemDownloads) return;
        if (retentionDays is { } days)
            entity.DownloadsRetentionDays = Math.Clamp(days, 0, 3650);
        if (maxBytes is { } bytes)
            entity.DownloadsMaxSizeBytes = Math.Max(0, bytes);
        if (managedConnectionId is not null)
        {
            entity.DownloadsManagedConnectionId = managedConnectionId.Length == 0
                ? null
                : managedConnectionId;
            entity.PublishToMediaServer = managedConnectionId.Length > 0;
        }
        if (preferredDownloaderId is not null)
            entity.PreferredDownloaderId = preferredDownloaderId.Length == 0
                ? null
                : preferredDownloaderId.Trim();
        if (twoWaySync is { } enabled)
            entity.TwoWaySyncEnabled = enabled;
        await db.SaveChangesAsync(ct);
        _changes.Bump();
    }

    /// <summary>Turns the 2-way poller on or off for one playlist.</summary>
    public async Task SetTwoWaySyncAsync(
        string playlistId, bool enabled, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Playlists.FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (entity is null || entity.IsSystem || entity.TwoWaySyncEnabled == enabled) return;
        entity.TwoWaySyncEnabled = enabled;
        await db.SaveChangesAsync(ct);
        _changes.Bump();
    }

    /// <summary>
    /// Stamps the auto-sync attempt. Called after every try, success or
    /// failure, so a failing source waits for its next interval.
    /// </summary>
    public async Task RecordSyncAttemptAsync(string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.Playlists.FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (row is null) return;
        row.LastAttemptAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        _changes.Bump();
    }

    /// <summary>
    /// All playlists whose auto-sync schedule is due. The schedule is the
    /// shared ScanSchedule string; the legacy boolean is still honoured for
    /// rows that predate it (converted by the schema patcher, but a row
    /// saved by an older build in between gets one more interval run).
    /// Used by the background scheduler.
    /// </summary>
    public async Task<List<PlaylistEntity>> GetDueForAutoSyncAsync(
        CancellationToken ct = default, bool forceAll = false)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var candidates = await db.Playlists
            .AsNoTracking()
            .Where(p => (p.ScheduleCron != null && p.ScheduleCron != ""
                        || p.AutoSyncEnabled)
                        // File imports have no live source to pull: never due.
                        && !p.SourceUrl.StartsWith("spotify:import:"))
            .ToListAsync(ct);

        if (forceAll) return candidates;

        return candidates
            .Where(p =>
            {
                var schedule = p.ScheduleCron is { Length: > 0 }
                    ? ScanSchedule.Parse(p.ScheduleCron)
                    : ScanSchedule.FromInterval(p.AutoSyncIntervalMinutes ?? 60);
                // A failed attempt stamps LastAttemptAt: the playlist then
                // waits for the next interval instead of retrying every
                // minute. Never attempted: due immediately.
                var last = (p.LastAttemptAt ?? p.LastSyncAt) is { } at
                    ? new DateTimeOffset(at, TimeSpan.Zero)
                    : DateTimeOffset.MinValue;
                return schedule.IsDue(last, now);
            })
            .ToList();
    }

    /// <summary>
    /// Inserts a ScanLocation for <paramref name="path"/> when none exists
    /// (case-insensitive, no duplicates). Manual defaults: live monitoring
    /// off (it spams rescans on big folders), no interval, no cron.
    /// </summary>
    internal static Task EnsureScanLocationAsync(MelodyBridgeDbContext db, string path, CancellationToken ct)
        => ScanLocations.EnsureAsync(db, path, ct);

    /// <summary>
    /// Fills missing tags on already-downloaded files: the cover art from the
    /// row's CoverUrl, the lyrics (resolved from LRCLIB and stored when the
    /// row has none), the release credit and the album name. Only missing
    /// fields are written, so art and lyrics a plugin embedded are never
    /// overwritten. Archive copies get the primary's cover when they have
    /// none, which repairs files written before ArchiveCopier kept the art.
    /// One unreadable or vanished file counts as failed and never stops the
    /// run. Returns (updated, skipped, failed).
    /// </summary>
    public async Task<(int updated, int skipped, int failed)> RetagLibraryAsync(CancellationToken ct = default)
    {
        List<TrackEntity> rows;
        Dictionary<int, List<string>> archivePaths;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            rows = await db.Tracks.AsNoTracking()
                .Where(t => t.DownloadStatus == "downloaded"
                    && t.CurrentPath != null
                    && (t.CoverUrl != null || t.Album != null || t.AlbumArtist != null
                        || (t.Lyrics == null && t.Title != null)
                        || t.ArchivePath != null
                        || db.TrackArchiveCopies.Any(copy =>
                            copy.TrackId == t.Id && copy.Path != null)))
                .ToListAsync(ct);

            var selectedIds = rows.Select(row => row.Id).ToHashSet();
            var copies = await db.TrackArchiveCopies.AsNoTracking()
                .Where(copy => copy.Path != null && copy.Path != "")
                .Select(copy => new { copy.TrackId, copy.Path })
                .ToListAsync(ct);
            archivePaths = copies
                .Where(copy => selectedIds.Contains(copy.TrackId))
                .GroupBy(copy => copy.TrackId)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(copy => copy.Path!).ToList());
        }

        var updated = 0;
        var skipped = 0;
        var failed = 0;
        // Bounded parallelism: the lyrics resolver paces its own requests and
        // cover art is cached per album, so a handful of workers is plenty and
        // keeps a large library from opening hundreds of file handles.
        await Parallel.ForEachAsync(rows,
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (row, token) =>
            {
                try
                {
                    if (!File.Exists(row.CurrentPath))
                    {
                        Interlocked.Increment(ref failed);
                        return;
                    }

                    var archives = new List<string>();
                    if (!string.IsNullOrWhiteSpace(row.ArchivePath))
                        archives.Add(row.ArchivePath);
                    if (archivePaths.TryGetValue(row.Id, out var extra))
                        archives.AddRange(extra);

                    if (await RetagRowAsync(row, archives, token))
                        Interlocked.Increment(ref updated);
                    else
                        Interlocked.Increment(ref skipped);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Re-tag failed for '{Title}'", row.Title);
                    Interlocked.Increment(ref failed);
                }
            });

        _logger.LogInformation(
            "Re-tag: {Updated} file(s) updated, {Skipped} already complete, {Failed} failed",
            updated, skipped, failed);
        return (updated, skipped, failed);
    }

    /// <summary>
    /// One row's re-tag: what the file is missing decides what is fetched.
    /// Returns true when the file changed.
    /// </summary>
    private async Task<bool> RetagRowAsync(
        TrackEntity row, IReadOnlyList<string> archivePaths, CancellationToken ct)
    {
        var path = row.CurrentPath!;
        var (needsAlbum, needsAlbumArtist, needsLyrics, needsCover) = PlaylistRules.MissingTags(path);

        var cover = needsCover && _coverArt is not null && !string.IsNullOrWhiteSpace(row.CoverUrl)
            ? await _coverArt.FetchAsync(row.CoverUrl, ct)
            : null;

        var lyrics = row.Lyrics;
        if (needsLyrics && string.IsNullOrWhiteSpace(lyrics) && _lyrics is not null
            && !string.IsNullOrWhiteSpace(row.Title))
        {
            lyrics = await _lyrics.ResolveAsync(
                row.Artist, row.Title, row.Album,
                row.DurationMs is > 0 ? TimeSpan.FromMilliseconds(row.DurationMs.Value) : null,
                ct);
            if (!string.IsNullOrWhiteSpace(lyrics))
                await StoreLyricsAsync(row.Id, lyrics, ct);
        }

        var changeAlbum = needsAlbum && !string.IsNullOrWhiteSpace(row.Album);
        var changeAlbumArtist = needsAlbumArtist && !string.IsNullOrWhiteSpace(row.AlbumArtist);
        var changeLyrics = needsLyrics && !string.IsNullOrWhiteSpace(lyrics);
        var changeCover = needsCover && cover is { Length: > 0 };
        var changed = changeAlbum || changeAlbumArtist || changeLyrics || changeCover;
        if (changed)
        {
            Tagging.TaglibHelper.WriteTags(path,
                album: changeAlbum ? row.Album : null,
                albumArtist: changeAlbumArtist ? row.AlbumArtist : null,
                coverArt: changeCover ? cover : null,
                lyrics: changeLyrics ? lyrics : null);
        }

        // Archive copies are what a media server like Jellyfin reads. They
        // predate the cover handover in ArchiveCopier, so an existing install
        // needs this pass to become self-contained too.
        var archiveChanged = BackfillArchiveCovers(row, archivePaths, ct);
        return changed || archiveChanged;
    }

    /// <summary>
    /// Copies the primary's first embedded picture into every archive copy
    /// that has none. A hardlink or an auto copy already carries it and is
    /// skipped. Returns true when at least one archive file changed.
    /// </summary>
    private static bool BackfillArchiveCovers(
        TrackEntity row, IReadOnlyList<string> archivePaths, CancellationToken ct)
    {
        if (archivePaths.Count == 0 || string.IsNullOrWhiteSpace(row.CurrentPath))
            return false;

        var cover = Tagging.TaglibHelper.ReadFirstPicture(row.CurrentPath);
        if (cover is not { Length: > 0 })
            return false;

        var changed = false;
        foreach (var path in archivePaths.Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path)
                || PlaylistRules.PathEquals(path, row.CurrentPath)
                || !File.Exists(path)
                || Tagging.TaglibHelper.HasPictures(path))
                continue;

            Tagging.TaglibHelper.WriteTags(path, coverArt: cover);
            if (Tagging.TaglibHelper.HasPictures(path))
                changed = true;
        }
        return changed;
    }

    /// <summary>Persists a resolved lyrics text on the row, without a shared context.</summary>
    private async Task StoreLyricsAsync(int trackId, string lyrics, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await db.Tracks
            .Where(t => t.Id == trackId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Lyrics, lyrics), ct);
    }

    /// <summary>
    /// The library maintenance pass: every downloaded row gets its audio
    /// facts backfilled when missing (bitrate, sample rate, file size),
    /// the spectrum verdict is re-run so a check that ran with older rules
    /// (or was skipped) can flag a file now, and a row whose file vanished
    /// is queued for a re-download. Returns (recomputed, missing, flagged):
    /// files read, files gone, and rows that ended the pass with a fresh
    /// quality review.
    ///
    /// The work runs in small batches off the circuit, each with its own
    /// DbContext and only ids carried across: a big library does not block
    /// the UI for minutes, and a download that lands between batches is
    /// seen as it is instead of being overwritten from a stale snapshot.
    /// </summary>
    public async Task<(int recomputed, int missing, int flagged)> RecomputeMissingFactsAsync(
        CancellationToken ct = default)
    {
        List<int> ids;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            ids = await db.Tracks
                .Where(t => t.DownloadStatus == "downloaded" && t.CurrentPath != null)
                .Select(t => t.Id)
                .ToListAsync(ct);
        }

        var verification = _verification();
        var recomputed = 0;
        var missing = 0;
        var flagged = 0;

        foreach (var batch in ids.Chunk(25))
        {
            ct.ThrowIfCancellationRequested();
            var batchIds = batch.ToList();
            var counts = await Task.Run(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var rows = await db.Tracks
                    .Where(t => batchIds.Contains(t.Id))
                    .ToListAsync(ct);

                var localRecomputed = 0;
                var localMissing = 0;
                var localFlagged = 0;
                foreach (var track in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!File.Exists(track.CurrentPath))
                    {
                        // Same wording LibraryReconciler uses: the UI explains it once.
                        track.DownloadStatus = "pending";
                        track.Warning = "file missing on disk, will re-download";
                        track.ReviewKind = null;
                        track.ReviewText = null;
                        track.SpectrumAccepted = false;
                        track.SourcePluginId = null;
                        localMissing++;
                        continue;
                    }

                    if (track.Bitrate == null || track.SampleRateHz == null || track.FileSizeBytes == null)
                    {
                        track.Bitrate = Audio.BitrateProbe.MeasureKbps(track.CurrentPath!);
                        AudioProbe.Fill(track, track.CurrentPath!);
                        localRecomputed++;
                    }

                    if (ApplySpectrumVerdict(track, verification)) localFlagged++;
                }

                if (rows.Count > 0) await db.SaveChangesAsync(ct);
                return (localRecomputed, localMissing, localFlagged);
            }, ct);

            recomputed += counts.Item1;
            missing += counts.Item2;
            flagged += counts.Item3;
        }

        if (ids.Count > 0) _changes.Bump();
        return (recomputed, missing, flagged);
    }

    /// <summary>
    /// Re-runs the spectrum verdict for one downloaded row: an inflated
    /// file gains the spectrum review, a stale one is cleared when the
    /// current file no longer looks inflated, and the informational hint
    /// is refreshed. Other warning segments (an archive failure, a dedup
    /// note) are never touched. A file the user settled with Keep is not
    /// reopened for the same verdict. Returns true when the row ends with
    /// the spectrum review open.
    /// </summary>
    private static bool ApplySpectrumVerdict(TrackEntity track, Audio.VerificationOptions verification)
    {
        var result = Audio.SpectrumAnalyzer.Verify(
            track.CurrentPath!, verification.Spectrum, verification.SpectrumClassGap);
        if (result is null) return TrackReview.Has(track.ReviewKind, TrackReview.Spectrum);

        var accepted = track.SpectrumAccepted;
        if (!result.LooksInflated) track.SpectrumAccepted = false;

        // Rebuild only the spectrum parts: the length review, the dedup
        // warning and everything else stay exactly as they were.
        var kinds = (track.ReviewKind ?? "")
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(k => k != TrackReview.Spectrum)
            .ToList();
        var texts = (track.ReviewText ?? "")
            .Split("; ", StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !t.StartsWith("bitrate looks inflated:", StringComparison.Ordinal))
            .ToList();

        if (result.LooksInflated && !accepted)
        {
            kinds.Add(TrackReview.Spectrum);
            texts.Add($"bitrate looks inflated: {result.Note}");
        }

        track.ReviewKind = kinds.Count == 0 ? null : TrackReview.Join(kinds);
        track.ReviewText = texts.Count == 0 ? null : string.Join("; ", texts);

        var warnings = (track.Warning ?? "")
            .Split("; ", StringSplitOptions.RemoveEmptyEntries)
            // Drop both the advisory hint and a legacy claim an older
            // checker wrote into the warning: the fresh verdict decides
            // what stays on the row.
            .Where(w => !w.StartsWith("quality hint:", StringComparison.Ordinal)
                     && !w.StartsWith("bitrate looks inflated:", StringComparison.Ordinal))
            .ToList();
        if (!result.LooksInflated && result.CodecCutoff && result.EffectiveKbpsClass is > 0 and < 320)
            warnings.Add($"quality hint: {result.Note}");
        track.Warning = warnings.Count == 0 ? null : string.Join("; ", warnings);

        return result.LooksInflated && !accepted;
    }
}
