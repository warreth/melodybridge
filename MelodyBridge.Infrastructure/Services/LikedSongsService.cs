using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>What one merge into Liked Songs changed.</summary>
public sealed record LikedMergeResult(
    int Added,
    int Merged,
    int Removed,
    int FilesReused,
    IReadOnlyList<int>? ChangedTrackIds = null);

/// <summary>What one account import changed.</summary>
public sealed record LikedImportResult(
    string PlaylistId, string PlaylistName, int Tracks, int Added, int Merged,
    int FilesReused, string? SourceId);

/// <summary>One live report of a liked import or migration. A zero total
/// means the fetch is still running and the bar is indeterminate.</summary>
public readonly record struct LikedImportProgress(
    int Done, int Total, int Failed, string? Current, string? Phase = null);

/// <summary>
/// Merges external liked-song sources and media-server hearts into the
/// built-in Liked Songs playlist. Every incoming track is matched against
/// the tracks already there (MELODY_ID, ISRC, recording MBID, or artist
/// plus title with a duration tolerance), so two services that know the
/// same recording produce one row and one download.
/// </summary>
public sealed class LikedSongsService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly LikedPlaylistService _liked;
    private readonly PlaylistStore _store;
    private readonly TrackLinker _linker;
    /// <summary>One Liked merge at a time, across all sources. A download
    /// run waits while this is held, so neither side walks a changing list.</summary>
    private static readonly SemaphoreSlim MergeGate = new(1, 1);
    private static int _activeMerges;

    public static bool IsMergeActive => Volatile.Read(ref _activeMerges) > 0;

    private readonly IEnumerable<IAccountSourceProvider> _accounts;
    private readonly DownloadsLibraryService? _library;
    private readonly DataChangeTracker? _changes;
    private readonly IDownloadTrigger? _trigger;
    private readonly ILogger<LikedSongsService> _logger;

    public LikedSongsService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        LikedPlaylistService liked,
        PlaylistStore store,
        TrackLinker linker,
        IEnumerable<IAccountSourceProvider> accounts,
        ILogger<LikedSongsService> logger,
        DownloadsLibraryService? library = null,
        DataChangeTracker? changes = null,
        IDownloadTrigger? trigger = null)
    {
        _dbFactory = dbFactory;
        _liked = liked;
        _store = store;
        _linker = linker;
        _accounts = accounts;
        _library = library;
        _changes = changes;
        _trigger = trigger;
        _logger = logger;
    }

    /// <summary>
    /// Imports the logged-in account's liked songs. With
    /// <paramref name="mergeIntoLiked"/> the tracks join the built-in
    /// playlist; otherwise the old separate-playlist import runs.
    /// </summary>
    public async Task<LikedImportResult> ImportLikedAsync(
        string providerName, bool mergeIntoLiked = true, string? targetDirectory = null,
        IProgress<LikedImportProgress>? progress = null, CancellationToken ct = default)
    {
        var account = FindAccount(providerName)
            ?? throw new InvalidOperationException($"No account provider '{providerName}'.");
        if (!mergeIntoLiked)
        {
            var separate = await AddSeparateAsync(providerName, targetDirectory, ct);
            return new LikedImportResult(
                separate.Id, separate.Name, separate.TrackCount, separate.TrackCount,
                0, 0, null);
        }

        progress?.Report(new LikedImportProgress(0, 0, 0, null, "fetching"));
        var fetched = await account.GetLikedPlaylistAsync(ct);
        var incoming = fetched.Tracks ?? new();
        progress?.Report(new LikedImportProgress(0, incoming.Count, 0, null, "merging"));
        var provider = ProviderKey(account.Name);
        var platform = PlatformFor(provider);
        var sourceUrl = string.IsNullOrWhiteSpace(fetched.SourceUrl)
            ? $"{provider}:liked"
            : fetched.SourceUrl;
        var source = await _liked.UpsertSourceAsync(
            provider, account.Name, sourceUrl, DisplayName(provider),
            syncMode: "Additive", autoSync: false, ct);
        try
        {
            var merge = await MergeTracksAsync(
                source, incoming, platform,
                complete: IsComplete(fetched), progress: progress, ct: ct);
            await MarkSourceAsync(source.Id, null, ct);
            var playlist = await _liked.EnsureAsync(ct);
            if (merge.ChangedTrackIds is { Count: > 0 } changedIds)
                await PublishTracksAsync(changedIds, pushFavorites: true, ct);
            return new LikedImportResult(
                playlist.Id, playlist.Name, playlist.TrackCount,
                merge.Added, merge.Merged, merge.FilesReused, source.Id);
        }
        catch (Exception ex)
        {
            await MarkSourceAsync(source.Id, ex.Message, ct);
            throw;
        }
    }

    /// <summary>Re-fetches one linked account source and merges again.</summary>
    public async Task<LikedMergeResult?> SyncSourceAsync(
        string sourceId, IProgress<LikedImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        PlaylistSourceEntity? source;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            source = await db.PlaylistSources.AsNoTracking()
                .FirstOrDefaultAsync(row => row.Id == sourceId, ct);
        }
        if (source is null) return null;
        var account = FindAccount(source.AccountId)
            ?? _accounts.FirstOrDefault(candidate =>
                string.Equals(ProviderKey(candidate.Name), source.Provider,
                    StringComparison.OrdinalIgnoreCase));
        if (account is null)
        {
            await MarkSourceAsync(sourceId,
                "The account for this source is not connected.", ct);
            return null;
        }
        try
        {
            progress?.Report(new LikedImportProgress(0, 0, 0, null, "fetching"));
            var fetched = await account.GetLikedPlaylistAsync(ct);
            var incoming = fetched.Tracks ?? new();
            progress?.Report(new LikedImportProgress(0, incoming.Count, 0, null, "merging"));
            var result = await MergeTracksAsync(
                source, incoming, PlatformFor(source.Provider),
                complete: IsComplete(fetched), progress: progress, ct: ct);
            await MarkSourceAsync(sourceId, null, ct);
            var playlist = await _liked.EnsureAsync(ct);
            if (result.ChangedTrackIds is { Count: > 0 } changedIds)
                await PublishTracksAsync(changedIds, pushFavorites: true, ct);
            return result;
        }
        catch (Exception ex)
        {
            await MarkSourceAsync(sourceId, ex.Message, ct);
            throw;
        }
    }

    /// <summary>
    /// A clean fetch is complete when it has no warning and did not return
    /// fewer tracks than the source declares.
    /// </summary>
    internal static bool IsComplete(Playlist playlist)
        => string.IsNullOrWhiteSpace(playlist.Warning)
           && (playlist.TrackCount is not > 0
               || (playlist.Tracks?.Count ?? 0) >= playlist.TrackCount);

    /// <summary>
    /// The merge itself. Public for the migration service and the tests:
    /// the caller owns the source row and the fetched track list.
    /// </summary>
    public async Task<LikedMergeResult> MergeTracksAsync(
        PlaylistSourceEntity source, IReadOnlyList<Track> incoming,
        Platform platform, bool complete = true,
        IProgress<LikedImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (_trigger?.IsActive(SystemPlaylists.LikedId) == true)
        {
            throw new InvalidOperationException(
                "Liked Songs is downloading. Sync again when the run finishes.");
        }
        await MergeGate.WaitAsync(ct);
        try
        {
            // A run can start between the first check and this point.
            if (_trigger?.IsActive(SystemPlaylists.LikedId) == true)
            {
                throw new InvalidOperationException(
                    "Liked Songs is downloading. Sync again when the run finishes.");
            }
            Interlocked.Increment(ref _activeMerges);
            try
            {
                return await MergeTracksCoreAsync(
                    source, incoming, platform, complete, progress, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _activeMerges);
            }
        }
        finally
        {
            MergeGate.Release();
        }
    }

    private async Task<LikedMergeResult> MergeTracksCoreAsync(
        PlaylistSourceEntity source, IReadOnlyList<Track> incoming,
        Platform platform, bool complete,
        IProgress<LikedImportProgress>? progress, CancellationToken ct)
    {
        await _liked.EnsureAsync(ct);
        var added = 0;
        var merged = 0;
        var removed = 0;
        var incomingIds = new HashSet<string>(StringComparer.Ordinal);
        var incomingMelodies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in incoming)
        {
            ct.ThrowIfCancellationRequested();
            var externalId = track.PlatformSongID?.ID ?? track.SongID?.ID;
            if (!string.IsNullOrWhiteSpace(externalId)) incomingIds.Add(externalId);
            var mapped = PlaylistRules.MapTrack(
                track, platform, SystemPlaylists.LikedId, 0);
            if (!string.IsNullOrWhiteSpace(mapped.MelodyId))
                incomingMelodies.Add(mapped.MelodyId);
        }

        HashSet<int> beforeDownloadedIds;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            beforeDownloadedIds = (await db.Tracks.AsNoTracking()
                    .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId
                        && track.DownloadStatus == "downloaded"
                        && track.CurrentPath != null)
                    .Select(track => track.Id)
                    .ToListAsync(ct))
                .ToHashSet();

            var rows = await db.Tracks
                .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId)
                .ToListAsync(ct);
            var rowsById = rows.Where(row => row.Id != 0)
                .ToDictionary(row => row.Id);
            var byMelody = rows.Where(row => !string.IsNullOrWhiteSpace(row.MelodyId))
                .GroupBy(row => row.MelodyId!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var byIsrc = rows.Where(row => !string.IsNullOrWhiteSpace(row.Isrc))
                .GroupBy(row => MelodyIds.NormalizeIsrc(row.Isrc), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var byMbid = rows.Where(row => !string.IsNullOrWhiteSpace(row.RecordingMbid))
                .GroupBy(row => NormalizeMbid(row.RecordingMbid), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
            var byTitleArtist = rows
                .GroupBy(row => TitleArtistKey(row.Artist, row.Title), StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
            var linked = await db.PlaylistTrackSources
                .Where(link => link.PlaylistSourceId == source.Id)
                .ToListAsync(ct);
            var linkedByTrack = linked.ToDictionary(link => link.TrackId);
            var matchedRowIds = new HashSet<int>();
            var newlyAddedRows = new List<TrackEntity>();
            var existingOrdered = rows.OrderBy(r => r.Position ?? int.MaxValue).ThenBy(r => r.Id).ToList();

            for (var index = 0; index < incoming.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var mapped = PlaylistRules.MapTrack(
                    incoming[index], platform, SystemPlaylists.LikedId, index);
                // MapTrack leaves the owner unset; the snapshot pipeline
                // attaches it through the relationship instead.
                mapped.PlaylistEntityId = SystemPlaylists.LikedId;
                var match = FindMatch(mapped, byMelody, byIsrc, byMbid, byTitleArtist);
                if (match is null)
                {
                    mapped.IsLiked = true;
                    mapped.PinnedLocal = false;
                    mapped.Origin = TrackOrigins.Source;
                    mapped.AddedAt = incoming[index].AddedAt ?? DateTime.UtcNow;
                    db.Tracks.Add(mapped);
                    AddIndex(mapped, byMelody, byIsrc, byMbid, byTitleArtist);
                    rows.Add(mapped);
                    newlyAddedRows.Add(mapped);
                    match = mapped;
                    added++;
                }
                else
                {
                    match.IsLiked = true;
                    match.MelodyId ??= mapped.MelodyId;
                    match.Isrc ??= mapped.Isrc;
                    match.RecordingMbid ??= mapped.RecordingMbid;
                    match.Album ??= mapped.Album;
                    match.AlbumArtist ??= mapped.AlbumArtist;
                    match.CoverUrl ??= mapped.CoverUrl;
                    match.ExternalId ??= mapped.ExternalId;
                    match.AddedAt ??= incoming[index].AddedAt;
                    merged++;
                }

                // A new row has no database id until SaveChanges. Its
                // source claim is added by LinkNewClaimsAsync below.
                if (match.Id != 0)
                {
                    matchedRowIds.Add(match.Id);
                    if (linkedByTrack.TryGetValue(match.Id, out var existingLink))
                    {
                        // The source may have learned a new platform id
                        // after an earlier import. Keep the claim in step.
                        if (!string.IsNullOrWhiteSpace(mapped.ExternalId))
                            existingLink.ExternalId = mapped.ExternalId;
                    }
                    else
                    {
                        var addedLink = new PlaylistTrackSourceEntity
                        {
                            TrackId = match.Id,
                            PlaylistSourceId = source.Id,
                            ExternalId = mapped.ExternalId,
                        };
                        db.PlaylistTrackSources.Add(addedLink);
                        linked.Add(addedLink);
                        linkedByTrack[match.Id] = addedLink;
                    }
                }

                progress?.Report(new LikedImportProgress(
                    index + 1, incoming.Count, 0,
                    string.Join(" - ", new[] { mapped.Artist, mapped.Title }
                        .Where(part => !string.IsNullOrWhiteSpace(part))),
                    "merging"));
            }

            if (newlyAddedRows.Count > 0)
            {
                var pos = 0;
                foreach (var newRow in newlyAddedRows)
                    newRow.Position = pos++;
                foreach (var oldRow in existingOrdered)
                    oldRow.Position = pos++;
            }

            if (complete
                && string.Equals(source.SyncMode, "Mirror", StringComparison.OrdinalIgnoreCase))
            {
                // An id-less claim is proven absent through its row's
                // deterministic MELODY_ID. Partial reads never remove.
                var staleLinks = linked
                    .Where(link =>
                    {
                        // A row this read matched by title, ISRC or MBID is
                        // present even when the source changed or dropped
                        // its platform id.
                        if (matchedRowIds.Contains(link.TrackId)) return false;
                        if (!string.IsNullOrWhiteSpace(link.ExternalId))
                            return !incomingIds.Contains(link.ExternalId);
                        return !rowsById.TryGetValue(link.TrackId, out var row)
                            || string.IsNullOrWhiteSpace(row.MelodyId)
                            || !incomingMelodies.Contains(row.MelodyId);
                    })
                    .ToList();
                db.PlaylistTrackSources.RemoveRange(staleLinks);
                // Save the detached claims first: the orphan check reads
                // the database, and the link it is judging still exists
                // there until this write lands.
                await SqliteDatabase.RetryBusyAsync(async () =>
                {
                    await db.SaveChangesAsync(ct);
                    return true;
                }, ct: ct);
                foreach (var link in staleLinks)
                {
                    if (await LikedPlaylistService.RemoveIfUnclaimedAsync(db, link.TrackId, ct))
                        removed++;
                }
            }

            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await SqliteDatabase.RetryBusyAsync(async () =>
                {
                    await db.SaveChangesAsync(ct);
                    return true;
                }, ct: ct);
                return true;
            }, ct: ct);
        }

        progress?.Report(new LikedImportProgress(
            incoming.Count, incoming.Count, 0, null, "saving"));

        // New rows did not have database ids while the merge ran. Link any
        // source claim that is still missing now that the ids exist.
        await LinkNewClaimsAsync(source.Id, incoming, platform, ct);
        await LinkExistingFilesAsync(ct);
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await LikedPlaylistService.UpdateTrackCountAsync(db, ct);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);

        try
        {
            await _linker.LinkSharedTracksAsync(SystemPlaylists.LikedId, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Linking existing files for Liked Songs failed");
        }

        var filesReused = await CountLinkedFilesAsync(ct);
        List<int> changedTrackIds;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var afterDownloadedIds = await db.Tracks.AsNoTracking()
                .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId
                    && track.DownloadStatus == "downloaded"
                    && track.CurrentPath != null)
                .Select(track => track.Id)
                .ToListAsync(ct);
            changedTrackIds = afterDownloadedIds
                .Where(id => !beforeDownloadedIds.Contains(id))
                .ToList();
        }
        await MarkSourceAsync(source.Id, null, ct);
        _changes?.Bump();
        _logger.LogInformation(
            "Liked Songs merge: {Added} new, {Merged} merged, {Removed} removed, {Files} files reused ({Changed} newly linked)",
            added, merged, removed, filesReused, changedTrackIds.Count);
        return new LikedMergeResult(added, merged, removed, filesReused, changedTrackIds);
    }

    private async Task LinkNewClaimsAsync(
        string sourceId, IReadOnlyList<Track> incoming, Platform platform,
        CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId)
            .ToListAsync(ct);
        var byExternalId = rows
            .Where(row => !string.IsNullOrWhiteSpace(row.ExternalId))
            .GroupBy(row => row.ExternalId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var byMelody = rows
            .Where(row => !string.IsNullOrWhiteSpace(row.MelodyId))
            .GroupBy(row => row.MelodyId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var existing = await db.PlaylistTrackSources
            .Where(link => link.PlaylistSourceId == sourceId)
            .ToListAsync(ct);
        var linked = existing.Select(link => link.TrackId).ToHashSet();
        foreach (var track in incoming)
        {
            var externalId = track.PlatformSongID?.ID ?? track.SongID?.ID;
            TrackEntity? row;
            if (!string.IsNullOrWhiteSpace(externalId))
            {
                byExternalId.TryGetValue(externalId, out row);
            }
            else
            {
                // No platform id: the deterministic MELODY_ID is the only
                // stable identity. A null ExternalId claim still lets a
                // detach or mirror pass attribute the row to this source.
                var mapped = PlaylistRules.MapTrack(
                    track, platform, SystemPlaylists.LikedId, 0);
                if (mapped.MelodyId is { } melodyId)
                    byMelody.TryGetValue(melodyId, out row);
                else
                    row = null;
            }
            if (row is null || linked.Contains(row.Id)) continue;
            db.PlaylistTrackSources.Add(new PlaylistTrackSourceEntity
            {
                TrackId = row.Id,
                PlaylistSourceId = sourceId,
                ExternalId = externalId,
            });
            linked.Add(row.Id);
        }
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
    }

    /// <summary>
    /// Links a pending Liked row to a downloaded file in another playlist
    /// even when the two rows use different MELODY_ID values. Multi-source
    /// imports create one row per recording, not per platform id, so the
    /// MelodyId-only shared-file pass alone would miss the match.
    /// </summary>
    private async Task LinkExistingFilesAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == SystemPlaylists.LikedId, ct);
        if (playlist is null) return;
        var pending = await db.Tracks
            .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId
                && (track.DownloadStatus == null
                    || track.DownloadStatus == "pending"
                    || track.DownloadStatus == "failed"))
            .ToListAsync(ct);
        if (pending.Count == 0) return;
        var candidates = await db.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntityId != SystemPlaylists.LikedId
                && track.DownloadStatus == "downloaded"
                && track.ReviewKind == null
                && track.CurrentPath != null)
            .ToListAsync(ct);
        if (candidates.Count == 0) return;
        var archiveRoots = await TrackLinker.ArchiveRootsAsync(db, ct);
        var primaryFolders = await TrackLinker.ResolvePlaylistFoldersByIdAsync(db, ct);
        var requested = PlaylistRules.ParseQuality(
            string.IsNullOrWhiteSpace(playlist.PreferredFormat)
                ? "auto"
                : playlist.PreferredFormat);
        static string FormatOf(TrackEntity candidate, string path)
            => !string.IsNullOrWhiteSpace(candidate.MediaType)
                ? candidate.MediaType.Trim().TrimStart('.').ToLowerInvariant()
                : Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        foreach (var row in pending)
        {
            var other = candidates.FirstOrDefault(candidate =>
                RecordingMatches(row, candidate)
                && candidate.CurrentPath is { Length: > 0 } path
                && File.Exists(path)
                && !TrackLinker.IsSecondaryArchivePath(candidate, archiveRoots, primaryFolders)
                && DedupQuality.Matches(
                    FormatOf(candidate, path),
                    candidate.Bitrate, requested));
            if (other?.CurrentPath is not { Length: > 0 } existing) continue;
            var match = new DedupMatch(
                existing,
                FormatOf(other, existing),
                other.Bitrate,
                other.PlaylistEntityId,
                QualityMatches: true);
            var outcome = await _linker.TryLinkAsync(
                row, db, requested, pauseOnQualityMismatch: false, ct,
                candidate: match, dedupEnabled: true);
            if (outcome == TrackLinkOutcome.Linked)
            {
                await SqliteDatabase.RetryBusyAsync(async () =>
                {
                    await SqliteDatabase.RetryBusyAsync(async () =>
                {
                    await db.SaveChangesAsync(ct);
                    return true;
                }, ct: ct);
                    return true;
                }, ct: ct);
            }
        }
    }

    private static bool RecordingMatches(TrackEntity first, TrackEntity second)
    {
        if (!string.IsNullOrWhiteSpace(first.MelodyId)
            && string.Equals(first.MelodyId, second.MelodyId, StringComparison.Ordinal))
        {
            return true;
        }
        var firstIsrc = MelodyIds.NormalizeIsrc(first.Isrc);
        var secondIsrc = MelodyIds.NormalizeIsrc(second.Isrc);
        if (firstIsrc.Length > 0 && firstIsrc == secondIsrc) return true;
        if (!string.IsNullOrWhiteSpace(first.RecordingMbid)
            && !string.IsNullOrWhiteSpace(second.RecordingMbid)
            && string.Equals(first.RecordingMbid, second.RecordingMbid,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return Normalize(first.Title) == Normalize(second.Title)
            && Normalize(first.Artist) == Normalize(second.Artist)
            && DurationsClose(first.DurationMs, second.DurationMs);
    }

    private async Task<int> CountLinkedFilesAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var paths = await db.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId
                && track.CurrentPath != null)
            .Select(track => track.CurrentPath!)
            .ToListAsync(ct);
        return paths.Count(File.Exists);
    }

    /// <summary>Runs managed-link and heart-push steps only for newly changed rows.</summary>
    private async Task PublishTracksAsync(
        IReadOnlyList<int> trackIds, bool pushFavorites, CancellationToken ct)
    {
        if (_library is null || trackIds.Count == 0) return;
        await _library.PublishBatchAsync(trackIds, pushFavorites: pushFavorites, ct: ct);
    }

    private Task<PlaylistEntity> AddSeparateAsync(
        string providerName, string? targetDirectory, CancellationToken ct)
        => _store.AddOrRefreshLikedAsync(providerName, targetDirectory, ct: ct);

    private async Task MarkSourceAsync(string sourceId, string? error, CancellationToken ct)
    {
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var source = await db.PlaylistSources.FirstOrDefaultAsync(
                row => row.Id == sourceId, ct);
            if (source is not null)
            {
                var now = DateTime.UtcNow;
                source.LastAttemptAt = now;
                if (error is null)
                {
                    source.LastSyncedAt = now;
                    source.LastError = null;
                }
                else
                {
                    source.LastError = error.Length <= 2000 ? error : error[..2000];
                }
                await SqliteDatabase.RetryBusyAsync(async () =>
                {
                    await db.SaveChangesAsync(ct);
                    return true;
                }, ct: ct);
            }
            return true;
        }, ct: ct);
    }

    public IAccountSourceProvider? FindAccount(string? provider)
        => _accounts.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, provider, StringComparison.OrdinalIgnoreCase)
            || string.Equals(ProviderKey(candidate.Name), provider, StringComparison.OrdinalIgnoreCase));

    public static string ProviderKey(string providerName) => providerName switch
    {
        "Spotify" => "spotify",
        "Spotify (unofficial)" => "spotify",
        "YouTube" => "youtube",
        "Apple Music" => "applemusic",
        _ => providerName.Trim().ToLowerInvariant().Replace(" ", ""),
    };

    public static Platform PlatformFor(string provider) => provider switch
    {
        "spotify" => Platform.Spotify,
        "youtube" => Platform.YouTubeMusic,
        "applemusic" => Platform.AppleMusic,
        _ => Platform.Unknown,
    };

    public static string DisplayName(string provider) => provider switch
    {
        "spotify" => "Spotify liked songs",
        "youtube" => "YouTube liked songs",
        "applemusic" => "Apple Music library songs",
        _ => provider + " liked songs",
    };

    internal static TrackEntity? FindMatch(
        TrackEntity mapped,
        Dictionary<string, TrackEntity> byMelody,
        Dictionary<string, TrackEntity> byIsrc,
        Dictionary<string, TrackEntity> byMbid,
        Dictionary<string, List<TrackEntity>> byTitleArtist)
    {
        if (!string.IsNullOrWhiteSpace(mapped.MelodyId)
            && byMelody.TryGetValue(mapped.MelodyId, out var byId))
        {
            return byId;
        }
        var isrc = MelodyIds.NormalizeIsrc(mapped.Isrc);
        if (isrc.Length > 0 && byIsrc.TryGetValue(isrc, out var byCode)) return byCode;
        var mbid = NormalizeMbid(mapped.RecordingMbid);
        if (mbid.Length > 0 && byMbid.TryGetValue(mbid, out var byRecording))
            return byRecording;
        var normTitle = CleanMatchTitle(mapped.Title);
        if (normTitle.Length == 0) return null;
        foreach (var artistKey in MatchArtistKeys(mapped.Artist))
        {
            var key = artistKey + "\u0000" + normTitle;
            if (!byTitleArtist.TryGetValue(key, out var rows)) continue;
            var hit = rows.FirstOrDefault(row =>
                DurationsClose(row.DurationMs, mapped.DurationMs)
                && !FuzzyMatcher.AddsUnrequestedModifier(row.Title ?? string.Empty, mapped.Title)
                && !FuzzyMatcher.DropsRequestedMarker(row.Title ?? string.Empty, mapped.Title));
            if (hit is not null) return hit;
        }
        return null;
    }

    internal static void AddIndex(
        TrackEntity row,
        Dictionary<string, TrackEntity> byMelody,
        Dictionary<string, TrackEntity> byIsrc,
        Dictionary<string, TrackEntity> byMbid,
        Dictionary<string, List<TrackEntity>> byTitleArtist)
    {
        if (!string.IsNullOrWhiteSpace(row.MelodyId)) byMelody.TryAdd(row.MelodyId, row);
        var isrc = MelodyIds.NormalizeIsrc(row.Isrc);
        if (isrc.Length > 0) byIsrc.TryAdd(isrc, row);
        var mbid = NormalizeMbid(row.RecordingMbid);
        if (mbid.Length > 0) byMbid.TryAdd(mbid, row);
        var normTitle = CleanMatchTitle(row.Title);
        if (normTitle.Length == 0) return;
        foreach (var artistKey in MatchArtistKeys(row.Artist))
        {
            var key = artistKey + "\u0000" + normTitle;
            if (!byTitleArtist.TryGetValue(key, out var rows))
            {
                rows = new List<TrackEntity>();
                byTitleArtist[key] = rows;
            }
            if (!rows.Contains(row)) rows.Add(row);
        }
    }

    internal static bool DurationsClose(long? first, long? second)
    {
        if (first is not > 0 || second is not > 0) return true;
        return Math.Abs(first.Value - second.Value) <= 15000;
    }

    internal static string TitleArtistKey(string? artist, string? title)
        => Normalize(artist) + "\u0000" + CleanMatchTitle(title);

    private static string CleanMatchTitle(string? title)
    {
        var raw = (title ?? string.Empty).Trim();
        if (raw.Length == 0) return string.Empty;
        // Strip leading "Artist - " prefix common on YouTube uploads.
        var sep = raw.IndexOf(" - ", StringComparison.Ordinal);
        if (sep > 0 && sep + 3 < raw.Length)
        {
            var after = raw[(sep + 3)..].Trim();
            if (after.Length > 0) raw = after;
        }
        var cleaned = SearchTerms.CleanTitle(raw);
        return Normalize(cleaned.Length > 0 ? cleaned : raw);
    }

    private static IReadOnlyList<string> MatchArtistKeys(string? artist)
    {
        var raw = (artist ?? string.Empty).Trim();
        if (raw.Length == 0) return new[] { string.Empty };
        var keys = new List<string>();
        void AddKey(string? value)
        {
            var norm = Normalize(value);
            if (norm.Length > 0 && !keys.Contains(norm, StringComparer.Ordinal))
                keys.Add(norm);
        }
        AddKey(raw);
        AddKey(SearchTerms.CleanArtist(raw));
        // Split on raw artist separators before Normalize() converts punctuation like '&' to spaces.
        var replaced = System.Text.RegularExpressions.Regex.Replace(
            raw,
            @"\s+(?:feat\.?|ft\.?|featuring|with|x)\s+|\s*&\s*",
            ",",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var part in replaced.Split(new[] { ';', '/', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            AddKey(part);
        }
        return keys.Count > 0 ? keys : new[] { string.Empty };
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Trim().Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(decomposed.Length);
        var lastSpace = false;
        foreach (var ch in decomposed)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch)
                == System.Globalization.UnicodeCategory.NonSpacingMark)
                continue;
            var mapped = char.IsPunctuation(ch) && ch != '\'' ? ' ' : char.ToLowerInvariant(ch);
            if (mapped == '\'') continue;
            if (char.IsWhiteSpace(mapped))
            {
                if (!lastSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            else
            {
                sb.Append(mapped);
                lastSpace = false;
            }
        }
        return sb.ToString().TrimEnd();
    }

    internal static string NormalizeMbid(string? value)
        => string.IsNullOrWhiteSpace(value) ? "" : value.Trim().ToLowerInvariant();
}
