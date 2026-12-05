using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

public sealed record LikedMigrationResult(
    string LegacyPlaylistId, string LegacyName, int Migrated, int Merged,
    int FilesReused, bool LegacyRemoved);

/// <summary>
/// One-click merge of a pre-v1.15 playlist that imported a liked-songs
/// source into the built-in Liked Songs playlist. Tracks are moved or
/// cloned with their existing paths, so the merge never downloads a file
/// that is already on disk. Running it twice changes nothing.
/// </summary>
public sealed class LikedSongsMigrationService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly LikedPlaylistService _liked;
    private readonly TrackLinker _linker;
    private readonly MediaServerProfileStore _profiles;
    private readonly ILogger<LikedSongsMigrationService> _logger;

    public LikedSongsMigrationService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        LikedPlaylistService liked,
        TrackLinker linker,
        MediaServerProfileStore profiles,
        ILogger<LikedSongsMigrationService> logger)
    {
        _dbFactory = dbFactory;
        _liked = liked;
        _linker = linker;
        _profiles = profiles;
        _logger = logger;
    }

    public async Task<List<PlaylistEntity>> GetCandidatesAsync(CancellationToken ct = default)
        => (await _liked.GetLegacyLikedPlaylistsAsync(ct))
            .OrderBy(playlist => playlist.Name)
            .ToList();

    public async Task<LikedMigrationResult> MigrateAsync(
        string legacyPlaylistId, bool keepLegacyCopy, CancellationToken ct = default)
    {
        await _liked.EnsureAsync(ct);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var legacy = await db.Playlists
            .Include(playlist => playlist.Tracks)
            .FirstOrDefaultAsync(playlist => playlist.Id == legacyPlaylistId, ct);
        if (legacy is null || !LikedPlaylistService.IsLegacyLikedSource(legacy))
        {
            // A second run after a successful merge is a no-op, not an error.
            return new LikedMigrationResult(
                legacyPlaylistId, legacy?.Name ?? "", 0, 0, 0, legacy is null);
        }

        var system = await db.Playlists
            .FirstOrDefaultAsync(playlist => playlist.Id == SystemPlaylists.LikedId, ct)
            ?? throw new InvalidOperationException("The built-in Liked Songs playlist is missing.");

        var provider = ProviderForSource(legacy.SourceUrl);
        var sourceUrl = legacy.SourceUrl;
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
                AccountId = provider,
                SourceUrl = sourceUrl,
                DisplayName = LikedSongsService.DisplayName(provider),
                SyncMode = legacy.SyncMode,
                AutoSyncEnabled = legacy.AutoSyncEnabled,
                LastSyncedAt = legacy.LastSyncAt,
            };
            db.PlaylistSources.Add(source);
        }
        else
        {
            source.AutoSyncEnabled |= legacy.AutoSyncEnabled;
        }

        var rows = await db.Tracks
            .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId)
            .ToListAsync(ct);
        var byMelody = rows.Where(row => !string.IsNullOrWhiteSpace(row.MelodyId))
            .GroupBy(row => row.MelodyId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var byIsrc = rows.Where(row => !string.IsNullOrWhiteSpace(row.Isrc))
            .GroupBy(row => MelodyIds.NormalizeIsrc(row.Isrc), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var byMbid = rows.Where(row => !string.IsNullOrWhiteSpace(row.RecordingMbid))
            .GroupBy(row => row.RecordingMbid!.Trim().ToLowerInvariant(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var byTitleArtist = rows
            .GroupBy(row => Key(row.Artist, row.Title), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var nextPosition = rows.Count == 0 ? 0 : rows.Max(row => row.Position ?? 0) + 1;
        var migrated = 0;
        var merged = 0;
        var removed = 0;
        var filesReused = 0;

        foreach (var track in legacy.Tracks.OrderBy(row => row.Position).ToList())
        {
            var match = Match(track, byMelody, byIsrc, byMbid, byTitleArtist);
            if (match is not null)
            {
                var hadFile = !string.IsNullOrWhiteSpace(match.CurrentPath);
                AdoptFile(track, match);
                if (!hadFile && match.CurrentPath is { Length: > 0 } adopted
                    && File.Exists(adopted))
                {
                    filesReused++;
                }
                await AdoptCopiesAsync(db, track.Id, match.Id, ct);
                await LikedPlaylistService.AddTrackSourceCoreAsync(
                    db, match.Id, source.Id, track.ExternalId, ct);
                merged++;
                if (!keepLegacyCopy)
                {
                    var leftovers = await db.TrackArchiveCopies
                        .Where(copy => copy.TrackId == track.Id)
                        .ToListAsync(ct);
                    db.TrackArchiveCopies.RemoveRange(leftovers);
                    db.Tracks.Remove(track);
                    removed++;
                }
                continue;
            }

            if (keepLegacyCopy)
            {
                var clone = Clone(track, nextPosition++);
                db.Tracks.Add(clone);
                await db.SaveChangesAsync(ct);
                await LikedPlaylistService.AddTrackSourceCoreAsync(
                    db, clone.Id, source.Id, track.ExternalId, ct);
                foreach (var copy in await db.TrackArchiveCopies
                             .Where(copy => copy.TrackId == track.Id).ToListAsync(ct))
                {
                    var exists = await db.TrackArchiveCopies.AnyAsync(candidate =>
                        candidate.TrackId == clone.Id
                        && candidate.ProfileId == copy.ProfileId, ct);
                    if (!exists)
                    {
                        db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
                        {
                            TrackId = clone.Id,
                            ProfileId = copy.ProfileId,
                            Path = copy.Path,
                            IsHardLink = copy.IsHardLink,
                            SourceProfileId = copy.SourceProfileId,
                            SizeBytes = copy.SizeBytes,
                            Warning = copy.Warning,
                            UpdatedAt = DateTime.UtcNow,
                        });
                    }
                }
                if (clone.CurrentPath is { Length: > 0 } copyPath && File.Exists(copyPath))
                    filesReused++;
            }
            else
            {
                track.PlaylistEntityId = SystemPlaylists.LikedId;
                track.Position = nextPosition++;
                track.Origin = TrackOrigins.Source;
                track.IsLiked = true;
                track.PinnedLocal = false;
                track.AddedAt ??= DateTime.UtcNow;
                await LikedPlaylistService.AddTrackSourceCoreAsync(
                    db, track.Id, source.Id, track.ExternalId, ct);
                AddIndex(track, byMelody, byIsrc, byMbid, byTitleArtist);
                if (track.CurrentPath is { Length: > 0 } movedPath && File.Exists(movedPath))
                    filesReused++;
            }
            migrated++;
        }

        // Persist the moved rows before the cleanup query below: a query
        // still sees the old owner until the change is written.
        await db.SaveChangesAsync(ct);
        var jobs = await db.SyncJobs
            .Where(job => job.SourceId == legacy.Id)
            .ToListAsync(ct);
        await TransferMediaConnectionsAsync(db, jobs, ct);
        // Publish jobs keep working against the merged playlist. A job left
        // on the deleted id fails on every scheduled run, and a kept copy
        // must stay a plain manual copy.
        foreach (var job in jobs)
            job.SourceId = SystemPlaylists.LikedId;

        if (keepLegacyCopy)
        {
            // The old row becomes a plain, manual copy. Its old source URL
            // no longer exists, so a schedule would fail on every run.
            legacy.AutoSyncEnabled = false;
            legacy.AutoSyncIntervalMinutes = null;
            legacy.ScheduleCron = null;
            legacy.TwoWaySyncEnabled = false;
            legacy.AutoDownloadEnabled = false;
            legacy.LastSyncStatus = SyncStatus.Completed;
            legacy.SyncWarning = null;
            if (legacy.Name.StartsWith(SystemPlaylists.LikedName,
                    StringComparison.OrdinalIgnoreCase))
            {
                legacy.Name = SystemPlaylists.LikedName + " (old copy)";
            }
            // A plain snapshot marker: the migration card must not offer
            // this row again after the copy was kept.
            legacy.SourceUrl = "migrated:copy:" + legacy.Id;
            legacy.SourcePlatform = Platform.Unknown;
        }
        else
        {
            var remaining = await db.Tracks
                .Where(track => track.PlaylistEntityId == legacy.Id)
                .ToListAsync(ct);
            if (remaining.Count > 0)
            {
                var ids = remaining.Select(track => track.Id).ToHashSet();
                var copies = await db.TrackArchiveCopies
                    .Where(copy => ids.Contains(copy.TrackId))
                    .ToListAsync(ct);
                db.TrackArchiveCopies.RemoveRange(copies);
                db.Tracks.RemoveRange(remaining);
            }
            db.Playlists.Remove(legacy);
        }

        await LikedPlaylistService.UpdateTrackCountAsync(db, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        try
        {
            await _linker.LinkSharedTracksAsync(SystemPlaylists.LikedId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Linking existing files after the Liked Songs migration failed");
        }

        _logger.LogInformation(
            "Liked Songs migration '{Legacy}': {Migrated} moved, {Merged} merged, {Files} files reused",
            legacy.Name, migrated, merged, filesReused);
        return new LikedMigrationResult(
            legacy.Id, legacy.Name, migrated, merged, filesReused, !keepLegacyCopy);
    }

    private async Task TransferMediaConnectionsAsync(
        MelodyBridgeDbContext db, IReadOnlyList<SyncJobEntity> jobs,
        CancellationToken ct)
    {
        var profiles = await _profiles.GetAllAsync(ct);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            var domain = SyncJobMapping.MapToDomain(job, Array.Empty<SyncRuleProfile>());
            foreach (var target in domain.Targets)
            {
                if (target.Kind is not (OutputTargetType.JellyfinApi or OutputTargetType.SubsonicApi))
                    continue;
                if (!string.IsNullOrWhiteSpace(target.ProfileId))
                {
                    targets.Add(target.ProfileId!);
                    continue;
                }
                var match = profiles.FirstOrDefault(profile =>
                    string.Equals(profile.BaseUrl.TrimEnd('/'),
                        (job.JellyfinServerUrl ?? "").TrimEnd('/'),
                        StringComparison.OrdinalIgnoreCase));
                if (match is not null) targets.Add(match.Id);
            }
        }
        foreach (var profileId in targets)
        {
            var row = await db.LikedPlaylistConnections.FirstOrDefaultAsync(
                connection => connection.PlaylistEntityId == SystemPlaylists.LikedId
                    && connection.MediaServerProfileId == profileId, ct);
            if (row is null)
            {
                db.LikedPlaylistConnections.Add(new LikedPlaylistConnectionEntity
                {
                    PlaylistEntityId = SystemPlaylists.LikedId,
                    MediaServerProfileId = profileId,
                    PushFavorites = true,
                    TwoWaySyncEnabled = true,
                });
            }
            else
            {
                row.PushFavorites = true;
                row.TwoWaySyncEnabled = true;
            }
        }
    }

    private static void AdoptFile(TrackEntity legacy, TrackEntity target)
    {
        if (string.IsNullOrWhiteSpace(target.CurrentPath)
            && !string.IsNullOrWhiteSpace(legacy.CurrentPath))
        {
            target.CurrentPath = legacy.CurrentPath;
            target.DownloadStatus = legacy.DownloadStatus;
            target.MediaType = legacy.MediaType;
            target.Bitrate = legacy.Bitrate;
            target.SampleRateHz = legacy.SampleRateHz;
            target.FileSizeBytes = legacy.FileSizeBytes;
            target.IsHardLink = legacy.IsHardLink;
            target.ArchivePath = legacy.ArchivePath;
            target.ArchiveSizeBytes = legacy.ArchiveSizeBytes;
            target.DownloadError = legacy.DownloadError;
            target.Warning = legacy.Warning;
        }
        target.IsLiked = true;
        target.PinnedLocal |= legacy.PinnedLocal;
    }

    private static async Task AdoptCopiesAsync(
        MelodyBridgeDbContext db, int fromTrackId, int toTrackId, CancellationToken ct)
    {
        var copies = await db.TrackArchiveCopies
            .Where(copy => copy.TrackId == fromTrackId)
            .ToListAsync(ct);
        if (copies.Count == 0) return;
        // The target can already hold a copy from the database or from an
        // earlier legacy row in this same merge. Both count: a duplicate
        // insert would hit the unique (track, profile) index.
        var profiles = (await db.TrackArchiveCopies.AsNoTracking()
                .Where(copy => copy.TrackId == toTrackId)
                .Select(copy => copy.ProfileId)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        profiles.UnionWith(db.ChangeTracker.Entries<TrackArchiveCopyEntity>()
            .Where(entry => entry.State != EntityState.Deleted
                && entry.Entity.TrackId == toTrackId)
            .Select(entry => entry.Entity.ProfileId));
        foreach (var copy in copies)
        {
            if (!profiles.Add(copy.ProfileId)) continue;
            copy.TrackId = toTrackId;
            copy.UpdatedAt = DateTime.UtcNow;
        }
    }

    private static TrackEntity Clone(TrackEntity source, int position) => new()
    {
        MelodyId = source.MelodyId,
        ExternalId = source.ExternalId,
        ExternalPlatform = source.ExternalPlatform,
        Title = source.Title,
        Artist = source.Artist,
        Album = source.Album,
        AlbumArtist = source.AlbumArtist,
        CoverUrl = source.CoverUrl,
        Lyrics = source.Lyrics,
        Isrc = source.Isrc,
        RecordingMbid = source.RecordingMbid,
        DurationMs = source.DurationMs,
        MediaType = source.MediaType,
        Bitrate = source.Bitrate,
        SampleRateHz = source.SampleRateHz,
        FileSizeBytes = source.FileSizeBytes,
        CurrentPath = source.CurrentPath,
        ArchivePath = source.ArchivePath,
        ArchiveSizeBytes = source.ArchiveSizeBytes,
        DownloadStatus = source.DownloadStatus,
        DownloadError = source.DownloadError,
        Warning = source.Warning,
        SourcePluginId = source.SourcePluginId,
        ReviewKind = source.ReviewKind,
        ReviewText = source.ReviewText,
        IsHardLink = source.IsHardLink,
        PinnedLocal = false,
        Origin = TrackOrigins.Source,
        IsLiked = true,
        PlaylistEntityId = SystemPlaylists.LikedId,
        Position = position,
        AddedAt = source.AddedAt ?? DateTime.UtcNow,
        LastSeenAt = source.LastSeenAt,
    };

    private static TrackEntity? Match(
        TrackEntity track,
        Dictionary<string, TrackEntity> byMelody,
        Dictionary<string, TrackEntity> byIsrc,
        Dictionary<string, TrackEntity> byMbid,
        Dictionary<string, List<TrackEntity>> byTitleArtist)
    {
        if (!string.IsNullOrWhiteSpace(track.MelodyId)
            && byMelody.TryGetValue(track.MelodyId, out var melody))
        {
            return melody;
        }
        var isrc = MelodyIds.NormalizeIsrc(track.Isrc);
        if (isrc.Length > 0 && byIsrc.TryGetValue(isrc, out var code)) return code;
        var mbid = track.RecordingMbid?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(mbid) && byMbid.TryGetValue(mbid, out var recording))
            return recording;
        if (byTitleArtist.TryGetValue(Key(track.Artist, track.Title), out var rows))
        {
            return rows.FirstOrDefault(row => DurationsClose(row.DurationMs, track.DurationMs));
        }
        return null;
    }

    private static void AddIndex(
        TrackEntity row,
        Dictionary<string, TrackEntity> byMelody,
        Dictionary<string, TrackEntity> byIsrc,
        Dictionary<string, TrackEntity> byMbid,
        Dictionary<string, List<TrackEntity>> byTitleArtist)
    {
        if (!string.IsNullOrWhiteSpace(row.MelodyId)) byMelody.TryAdd(row.MelodyId, row);
        var isrc = MelodyIds.NormalizeIsrc(row.Isrc);
        if (isrc.Length > 0) byIsrc.TryAdd(isrc, row);
        var mbid = row.RecordingMbid?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(mbid)) byMbid.TryAdd(mbid, row);
        var key = Key(row.Artist, row.Title);
        if (!byTitleArtist.TryGetValue(key, out var rows))
        {
            rows = new List<TrackEntity>();
            byTitleArtist[key] = rows;
        }
        rows.Add(row);
    }

    private static string ProviderForSource(string? sourceUrl) => sourceUrl switch
    {
        var url when url?.StartsWith("spotify", StringComparison.OrdinalIgnoreCase) == true => "spotify",
        var url when url?.StartsWith("youtube", StringComparison.OrdinalIgnoreCase) == true => "youtube",
        var url when url?.StartsWith("applemusic", StringComparison.OrdinalIgnoreCase) == true => "applemusic",
        _ => "liked",
    };

    private static bool DurationsClose(long? first, long? second)
    {
        if (first is not > 0 || second is not > 0) return true;
        return Math.Abs(first.Value - second.Value) <= 5000;
    }

    private static string Key(string? artist, string? title)
        => (artist ?? "").Trim().ToLowerInvariant() + "\u0000"
           + (title ?? "").Trim().ToLowerInvariant();
}
