using System.Collections.Concurrent;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.AppleMusic;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>One external playlist source attached to a playlist, with provenance counts.</summary>
public sealed record PlaylistSourceSummary(
    PlaylistSourceEntity Source,
    int ClaimedTracks,
    int ExclusiveTracks,
    int SharedTracks);

/// <summary>Compact provenance badge shown on tracks in multi-source playlists.</summary>
public sealed record PlaylistSourceBadge(
    string SourceId,
    string Provider,
    string DisplayName);

/// <summary>Outcome of syncing a single source into a playlist.</summary>
public sealed record PlaylistSourceSyncResult(
    string SourceId,
    string DisplayName,
    int Added,
    int Merged,
    int Removed,
    int FilesReused,
    bool Complete,
    string? Warning);

/// <summary>Aggregated outcome of syncing every source linked to a playlist.</summary>
public sealed record PlaylistMultiSourceSyncResult(
    int SourcesSynced,
    int SourcesFailed,
    int Added,
    int Merged,
    int Removed,
    int FilesReused,
    IReadOnlyList<string> Errors);

/// <summary>Impact preview shown before removing a source from a playlist.</summary>
public sealed record PlaylistSourceRemovePreview(
    string SourceId,
    string DisplayName,
    int ClaimedTracks,
    int ExclusiveTracks,
    int SharedTracks);

/// <summary>Result of removing a source from a playlist.</summary>
public sealed record PlaylistSourceRemoveResult(
    bool Removed,
    int DetachedClaims,
    int RemovedTracks);

/// <summary>
/// Manages multi-source provenance for regular playlists, mirroring the SQLite
/// <c>PlaylistSources</c> and <c>PlaylistTrackSources</c> design used by Liked Songs.
/// Shared tracks deduplicate into one row claiming multiple sources; removing a source
/// lets the user keep all tracks or remove only tracks exclusive to that source.
/// </summary>
public sealed class PlaylistSourcesService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PlaylistGates = new(StringComparer.Ordinal);

    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly PlaylistStore _store;
    private readonly TrackLinker? _linker;
    private readonly ArchiveCopyService? _archiveCopies;
    private readonly DataChangeTracker? _changes;
    private readonly IDownloadTrigger? _trigger;
    private readonly ILogger<PlaylistSourcesService> _logger;

    public PlaylistSourcesService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        PlaylistStore store,
        ILogger<PlaylistSourcesService> logger,
        TrackLinker? linker = null,
        ArchiveCopyService? archiveCopies = null,
        DataChangeTracker? changes = null,
        IDownloadTrigger? trigger = null)
    {
        _dbFactory = dbFactory;
        _store = store;
        _logger = logger;
        _linker = linker;
        _archiveCopies = archiveCopies;
        _changes = changes;
        _trigger = trigger;
    }

    private static SemaphoreSlim GateFor(string playlistId)
        => PlaylistGates.GetOrAdd(playlistId, _ => new SemaphoreSlim(1, 1));

    /// <summary>True when this playlist currently has multi-source provenance rows.</summary>
    public async Task<bool> HasSourcesAsync(string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.PlaylistSources.AsNoTracking()
            .AnyAsync(source => source.PlaylistEntityId == playlistId, ct);
    }

    /// <summary>Newest source sync timestamp for a playlist, used when the parent row has none yet.</summary>
    public async Task<DateTime?> GetLastSourceSyncedAtAsync(string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.PlaylistSources.AsNoTracking()
            .Where(s => s.PlaylistEntityId == playlistId && s.LastSyncedAt != null)
            .MaxAsync(s => (DateTime?)s.LastSyncedAt, ct);
    }

    /// <summary>
    /// Ensures a regular single-source playlist has Source #1 seeded in <c>PlaylistSources</c>
    /// and its existing source-origin tracks attributed in <c>PlaylistTrackSources</c>.
    /// </summary>
    public async Task EnsurePrimarySourceSeededAsync(string playlistId, CancellationToken ct = default)
    {
        var gate = GateFor(playlistId);
        await gate.WaitAsync(ct);
        try
        {
            await EnsurePrimarySourceSeededCoreAsync(playlistId, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task EnsurePrimarySourceSeededCoreAsync(string playlistId, CancellationToken ct)
    {
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var playlist = await db.Playlists
                .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
            if (playlist is null
                || playlist.IsSystem
                || playlist.IsManualImport
                || string.IsNullOrWhiteSpace(playlist.SourceUrl))
            {
                return true;
            }

            if (await db.PlaylistSources.AnyAsync(s => s.PlaylistEntityId == playlistId, ct))
                return true;

            var primarySource = new PlaylistSourceEntity
            {
                PlaylistEntityId = playlistId,
                Provider = ProviderKeyFor(playlist.SourcePlatform, playlist.SourceUrl),
                SourceUrl = playlist.SourceUrl.Trim(),
                DisplayName = playlist.Name,
                SyncMode = NormalizeSyncMode(playlist.SyncMode),
                AutoSyncEnabled = playlist.AutoSyncEnabled,
                LastSyncedAt = playlist.LastSyncAt,
                LastAttemptAt = playlist.LastAttemptAt,
                LastError = playlist.SyncWarning,
            };
            db.PlaylistSources.Add(primarySource);
            await db.SaveChangesAsync(ct);

            var existingTracks = await db.Tracks
                .Where(t => t.PlaylistEntityId == playlistId
                    && !t.PinnedLocal
                    && (t.Origin == null || t.Origin == TrackOrigins.Source))
                .Select(t => new { t.Id, t.ExternalId })
                .ToListAsync(ct);

            foreach (var track in existingTracks)
            {
                await LikedPlaylistService.AddTrackSourceCoreAsync(
                    db, track.Id, primarySource.Id, track.ExternalId, ct);
            }
            if (db.ChangeTracker.HasChanges())
                await db.SaveChangesAsync(ct);

            _changes?.Bump();
            return true;
        }, ct: ct);
    }

    /// <summary>Returns every attached source for a playlist with claimed, exclusive, and shared track counts.</summary>
    public async Task<List<PlaylistSourceSummary>> GetSourcesAsync(
        string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (playlist is null || playlist.IsSystem)
            return new List<PlaylistSourceSummary>();

        var sources = await db.PlaylistSources.AsNoTracking()
            .Where(s => s.PlaylistEntityId == playlistId && !s.SourceUrl.StartsWith("media:"))
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.DisplayName)
            .ToListAsync(ct);

        if (sources.Count == 0 && !playlist.IsManualImport && !string.IsNullOrWhiteSpace(playlist.SourceUrl))
        {
            var claimedCount = await db.Tracks.AsNoTracking()
                .CountAsync(t => t.PlaylistEntityId == playlistId
                    && !t.PinnedLocal
                    && (t.Origin == null || t.Origin == TrackOrigins.Source), ct);
            var virtualSource = new PlaylistSourceEntity
            {
                Id = "virtual:" + playlistId,
                PlaylistEntityId = playlistId,
                Provider = ProviderKeyFor(playlist.SourcePlatform, playlist.SourceUrl),
                SourceUrl = playlist.SourceUrl,
                DisplayName = playlist.Name,
                SyncMode = NormalizeSyncMode(playlist.SyncMode),
                AutoSyncEnabled = playlist.AutoSyncEnabled,
                LastSyncedAt = playlist.LastSyncAt,
                LastAttemptAt = playlist.LastAttemptAt,
                LastError = playlist.SyncWarning,
            };
            return new List<PlaylistSourceSummary>
            {
                new(virtualSource, claimedCount, claimedCount, 0),
            };
        }

        if (sources.Count == 0)
            return new List<PlaylistSourceSummary>();

        return await BuildSummariesAsync(db, playlistId, sources, ct);
    }

    /// <summary>Maps track ids to their provenance source badges for UI display.</summary>
    public async Task<Dictionary<int, IReadOnlyList<PlaylistSourceBadge>>> GetTrackSourceBadgesAsync(
        string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var sources = await db.PlaylistSources.AsNoTracking()
            .Where(s => s.PlaylistEntityId == playlistId && !s.SourceUrl.StartsWith("media:"))
            .OrderBy(s => s.CreatedAt)
            .ToDictionaryAsync(s => s.Id, StringComparer.Ordinal, ct);

        if (sources.Count == 0)
            return new Dictionary<int, IReadOnlyList<PlaylistSourceBadge>>();

        var sourceIds = sources.Keys.ToList();
        var links = await db.PlaylistTrackSources.AsNoTracking()
            .Where(l => sourceIds.Contains(l.PlaylistSourceId))
            .Select(l => new { l.TrackId, l.PlaylistSourceId })
            .ToListAsync(ct);

        var result = new Dictionary<int, IReadOnlyList<PlaylistSourceBadge>>();
        foreach (var group in links.GroupBy(l => l.TrackId))
        {
            var badges = new List<PlaylistSourceBadge>();
            foreach (var link in group.DistinctBy(l => l.PlaylistSourceId))
            {
                if (sources.TryGetValue(link.PlaylistSourceId, out var source))
                {
                    badges.Add(new PlaylistSourceBadge(
                        source.Id,
                        source.Provider,
                        string.IsNullOrWhiteSpace(source.DisplayName) ? source.Provider : source.DisplayName));
                }
            }
            if (badges.Count > 0)
                result[group.Key] = badges;
        }
        return result;
    }

    /// <summary>
    /// Attaches a new external playlist URL as an additional pull source and immediately merges
    /// its tracks into the playlist without duplicating already-present recordings.
    /// </summary>
    public async Task<PlaylistSourceSyncResult> AddSourceAsync(
        string playlistId,
        string sourceUrl,
        string? displayNameOverride = null,
        IProgress<LikedImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var trimmedUrl = (sourceUrl ?? string.Empty).Trim();
        if (trimmedUrl.Length == 0)
            throw new InvalidOperationException("Enter a playlist URL or source link first.");

        if (_trigger?.IsActive(playlistId) == true)
            throw new InvalidOperationException("Wait for the active download run to finish before adding a source.");

        var gate = GateFor(playlistId);
        await gate.WaitAsync(ct);
        try
        {
            await EnsurePrimarySourceSeededCoreAsync(playlistId, ct);

            await using (var checkDb = await _dbFactory.CreateDbContextAsync(ct))
            {
                var playlist = await checkDb.Playlists.AsNoTracking()
                    .FirstOrDefaultAsync(p => p.Id == playlistId, ct)
                    ?? throw new InvalidOperationException($"Playlist '{playlistId}' was not found.");
                if (playlist.IsSystem)
                    throw new InvalidOperationException("Built-in system playlists use their dedicated Sources panel.");

                var duplicate = await checkDb.PlaylistSources.AsNoTracking()
                    .AnyAsync(s => s.PlaylistEntityId == playlistId
                        && s.SourceUrl.ToLower() == trimmedUrl.ToLower(), ct);
                if (duplicate)
                    throw new InvalidOperationException("That playlist source is already linked here.");
            }

            progress?.Report(new LikedImportProgress(0, 0, 0, null, "fetching"));
            var (fetched, platform) = await _store.FetchLiveAsync(trimmedUrl, ct);
            var incoming = fetched.Tracks ?? new List<Track>();
            var displayName = !string.IsNullOrWhiteSpace(displayNameOverride)
                ? displayNameOverride.Trim()
                : !string.IsNullOrWhiteSpace(fetched.Name)
                    ? fetched.Name.Trim()
                    : trimmedUrl;

            PlaylistSourceEntity source;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                var playlist = await db.Playlists.FirstAsync(p => p.Id == playlistId, ct);
                source = new PlaylistSourceEntity
                {
                    PlaylistEntityId = playlistId,
                    Provider = ProviderKeyFor(platform, trimmedUrl),
                    SourceUrl = trimmedUrl,
                    DisplayName = displayName,
                    SyncMode = NormalizeSyncMode(playlist.SyncMode),
                    AutoSyncEnabled = playlist.AutoSyncEnabled,
                };
                db.PlaylistSources.Add(source);
                await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);
            }

            try
            {
                return await SyncLoadedSourceAsync(playlistId, source, fetched, platform, incoming, progress, ct);
            }
            catch (Exception ex)
            {
                await MarkSourceAsync(source.Id, ex.Message, ct);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Refreshes a single attached source and merges its tracks into the playlist.</summary>
    public async Task<PlaylistSourceSyncResult> SyncSourceAsync(
        string playlistId,
        string sourceId,
        IProgress<LikedImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (_trigger?.IsActive(playlistId) == true)
            throw new InvalidOperationException("Wait for the active download run to finish before syncing a source.");

        var gate = GateFor(playlistId);
        await gate.WaitAsync(ct);
        try
        {
            await EnsurePrimarySourceSeededCoreAsync(playlistId, ct);

            PlaylistSourceEntity? source;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                source = await db.PlaylistSources.AsNoTracking()
                    .FirstOrDefaultAsync(s => s.PlaylistEntityId == playlistId && s.Id == sourceId, ct);
                if (source is null && sourceId.StartsWith("virtual:", StringComparison.Ordinal))
                {
                    source = await db.PlaylistSources.AsNoTracking()
                        .Where(s => s.PlaylistEntityId == playlistId)
                        .OrderBy(s => s.CreatedAt)
                        .FirstOrDefaultAsync(ct);
                }
            }
            if (source is null)
                throw new InvalidOperationException("The requested playlist source no longer exists.");

            progress?.Report(new LikedImportProgress(0, 0, 0, null, "fetching"));
            try
            {
                var (fetched, platform) = await _store.FetchLiveAsync(source.SourceUrl, ct);
                var incoming = fetched.Tracks ?? new List<Track>();
                return await SyncLoadedSourceAsync(playlistId, source, fetched, platform, incoming, progress, ct);
            }
            catch (Exception ex)
            {
                await MarkSourceAsync(source.Id, ex.Message, ct);
                await MarkPlaylistWarningAsync(playlistId, SyncStatus.Failed, ex.Message, ct);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Refreshes every source attached to a playlist sequentially and aggregates results.</summary>
    public async Task<PlaylistMultiSourceSyncResult> SyncAllSourcesAsync(
        string playlistId,
        IProgress<LikedImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (_trigger?.IsActive(playlistId) == true)
            throw new InvalidOperationException("Wait for the active download run to finish before refreshing.");

        var gate = GateFor(playlistId);
        await gate.WaitAsync(ct);
        try
        {
            await EnsurePrimarySourceSeededCoreAsync(playlistId, ct);

            List<PlaylistSourceEntity> sources;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                sources = await db.PlaylistSources.AsNoTracking()
                    .Where(s => s.PlaylistEntityId == playlistId && !s.SourceUrl.StartsWith("media:"))
                    .OrderBy(s => s.CreatedAt)
                    .ToListAsync(ct);
            }
            if (sources.Count == 0)
                return new PlaylistMultiSourceSyncResult(0, 0, 0, 0, 0, 0, Array.Empty<string>());

            var synced = 0;
            var failed = 0;
            var added = 0;
            var merged = 0;
            var removed = 0;
            var filesReused = 0;
            var errors = new List<string>();
            var warnings = new List<string>();

            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new LikedImportProgress(0, 0, 0, source.DisplayName, "fetching"));
                try
                {
                    var (fetched, platform) = await _store.FetchLiveAsync(source.SourceUrl, ct);
                    var incoming = fetched.Tracks ?? new List<Track>();
                    var res = await SyncLoadedSourceAsync(
                        playlistId, source, fetched, platform, incoming, progress, ct);
                    synced++;
                    added += res.Added;
                    merged += res.Merged;
                    removed += res.Removed;
                    filesReused += res.FilesReused;
                    if (!string.IsNullOrWhiteSpace(res.Warning))
                        warnings.Add($"{res.DisplayName}: {res.Warning}");
                    _logger.LogInformation(
                        "Multi-source sync '{Source}' on playlist {Playlist}: +{Added} added, {Merged} merged, -{Removed} removed, {Reused} reused",
                        res.DisplayName, playlistId, res.Added, res.Merged, res.Removed, res.FilesReused);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    var msg = $"{source.DisplayName}: {ex.Message}";
                    errors.Add(msg);
                    await MarkSourceAsync(source.Id, ex.Message, ct);
                    _logger.LogWarning(ex,
                        "Multi-source sync failed for source {Source} on playlist {Playlist}",
                        source.DisplayName, playlistId);
                }
            }

            var status = failed > 0 && synced == 0 ? SyncStatus.Failed : SyncStatus.Completed;
            var combinedWarning = errors.Concat(warnings).ToList();
            await MarkPlaylistWarningAsync(
                playlistId,
                status,
                combinedWarning.Count == 0 ? null : string.Join("; ", combinedWarning),
                ct);

            return new PlaylistMultiSourceSyncResult(
                synced, failed, added, merged, removed, filesReused, errors);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Computes exclusive vs shared track counts before removing a source.</summary>
    public async Task<PlaylistSourceRemovePreview?> PreviewRemoveSourceAsync(
        string playlistId, string sourceId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var source = await db.PlaylistSources.AsNoTracking()
            .FirstOrDefaultAsync(s => s.PlaylistEntityId == playlistId && s.Id == sourceId, ct);
        if (source is null) return null;

        var summary = (await BuildSummariesAsync(db, playlistId, new[] { source }, ct)).Single();
        return new PlaylistSourceRemovePreview(
            source.Id,
            source.DisplayName,
            summary.ClaimedTracks,
            summary.ExclusiveTracks,
            summary.SharedTracks);
    }

    /// <summary>
    /// Removes a source from a playlist. When <paramref name="removeExclusiveTracks"/> is false,
    /// all tracks remain in the playlist and only the provenance claim rows are removed.
    /// When true, non-pinned tracks claimed exclusively by the removed source are dropped
    /// from the playlist (shared tracks and audio files on disk always remain untouched).
    /// </summary>
    public async Task<PlaylistSourceRemoveResult> RemoveSourceAsync(
        string playlistId,
        string sourceId,
        bool removeExclusiveTracks,
        CancellationToken ct = default)
    {
        if (_trigger?.IsActive(playlistId) == true)
            throw new InvalidOperationException("Wait for the active download run to finish before removing a source.");

        var gate = GateFor(playlistId);
        await gate.WaitAsync(ct);
        try
        {
            var removedTracks = 0;
            var detachedClaims = 0;
            var removed = false;
            var removedMelodyIds = new List<string>();

            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                removedTracks = 0;
                detachedClaims = 0;
                removed = false;
                removedMelodyIds.Clear();

                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var source = await db.PlaylistSources
                    .FirstOrDefaultAsync(s => s.PlaylistEntityId == playlistId && s.Id == sourceId, ct);
                if (source is null) return true;

                var links = await db.PlaylistTrackSources
                    .Where(l => l.PlaylistSourceId == sourceId)
                    .ToListAsync(ct);
                var trackIds = links.Select(l => l.TrackId).Distinct().ToList();
                detachedClaims = links.Count;

                db.PlaylistTrackSources.RemoveRange(links);
                db.PlaylistSources.Remove(source);
                await db.SaveChangesAsync(ct);

                if (removeExclusiveTracks && trackIds.Count > 0)
                {
                    var remainingClaimedIds = (await db.PlaylistTrackSources.AsNoTracking()
                        .Where(l => trackIds.Contains(l.TrackId))
                        .Select(l => l.TrackId)
                        .ToListAsync(ct))
                        .ToHashSet();

                    var tracks = await db.Tracks
                        .Where(t => t.PlaylistEntityId == playlistId && trackIds.Contains(t.Id))
                        .ToListAsync(ct);

                    var toDelete = tracks
                        .Where(t => !t.PinnedLocal && !remainingClaimedIds.Contains(t.Id))
                        .ToList();

                    if (toDelete.Count > 0)
                    {
                        var deleteIds = toDelete.Select(t => t.Id).ToList();
                        var copies = await db.TrackArchiveCopies
                            .Where(c => deleteIds.Contains(c.TrackId))
                            .ToListAsync(ct);
                        db.TrackArchiveCopies.RemoveRange(copies);
                        removedMelodyIds.AddRange(toDelete
                            .Select(t => t.MelodyId)
                            .Where(id => !string.IsNullOrWhiteSpace(id))
                            .Select(id => id!));
                        db.Tracks.RemoveRange(toDelete);
                        removedTracks = toDelete.Count;
                        await db.SaveChangesAsync(ct);
                    }
                }

                var playlist = await db.Playlists.FirstOrDefaultAsync(p => p.Id == playlistId, ct);
                if (playlist is not null)
                {
                    playlist.TrackCount = await db.Tracks.CountAsync(t => t.PlaylistEntityId == playlistId, ct);
                    if (string.Equals(playlist.SourceUrl, source.SourceUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        var nextSource = await db.PlaylistSources.AsNoTracking()
                            .Where(s => s.PlaylistEntityId == playlistId && !s.SourceUrl.StartsWith("media:"))
                            .OrderBy(s => s.CreatedAt)
                            .FirstOrDefaultAsync(ct);
                        if (nextSource is not null)
                        {
                            playlist.SourceUrl = nextSource.SourceUrl;
                            playlist.SourcePlatform = LikedSongsService.PlatformFor(nextSource.Provider);
                        }
                    }
                    await db.SaveChangesAsync(ct);
                }

                removed = true;
                return true;
            }, ct: ct);

            if (removed)
            {
                if (_archiveCopies is not null && removedMelodyIds.Count > 0)
                {
                    try
                    {
                        await _archiveCopies.ReconcileCanonicalManagedLinksAsync(
                            removedMelodyIds.Distinct(StringComparer.Ordinal).ToList(), ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Managed link reconcile after source removal skipped");
                    }
                }
                _changes?.Bump();
            }

            return new PlaylistSourceRemoveResult(removed, detachedClaims, removedTracks);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<PlaylistSourceSyncResult> SyncLoadedSourceAsync(
        string playlistId,
        PlaylistSourceEntity source,
        Playlist fetched,
        Platform platform,
        IReadOnlyList<Track> incoming,
        IProgress<LikedImportProgress>? progress,
        CancellationToken ct)
    {
        var complete = LikedSongsService.IsComplete(fetched);
        var added = 0;
        var merged = 0;
        var removed = 0;
        var removedMelodyIds = new HashSet<string>(StringComparer.Ordinal);

        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var playlist = await db.Playlists.FirstAsync(p => p.Id == playlistId, ct);
            var effectiveSyncMode = NormalizeSyncMode(playlist.SyncMode);

            var rows = await db.Tracks
                .Where(t => t.PlaylistEntityId == playlistId)
                .ToListAsync(ct);
            var rowsById = rows.Where(r => r.Id != 0).ToDictionary(r => r.Id);
            var byMelody = rows.Where(r => !string.IsNullOrWhiteSpace(r.MelodyId))
                .GroupBy(r => r.MelodyId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var byIsrc = rows.Where(r => !string.IsNullOrWhiteSpace(r.Isrc))
                .GroupBy(r => MelodyIds.NormalizeIsrc(r.Isrc), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var byMbid = rows.Where(r => !string.IsNullOrWhiteSpace(r.RecordingMbid))
                .GroupBy(r => LikedSongsService.NormalizeMbid(r.RecordingMbid), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var byTitleArtist = rows
                .GroupBy(r => LikedSongsService.TitleArtistKey(r.Artist, r.Title), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            var linked = await db.PlaylistTrackSources
                .Where(l => l.PlaylistSourceId == source.Id)
                .ToListAsync(ct);
            var linkedByTrack = linked
                .GroupBy(l => l.TrackId)
                .ToDictionary(g => g.Key, g => g.First());
            var bySourceExternalId = new Dictionary<string, TrackEntity>(StringComparer.Ordinal);
            foreach (var link in linked)
            {
                if (!string.IsNullOrWhiteSpace(link.ExternalId) && rowsById.TryGetValue(link.TrackId, out var linkedTrack))
                    bySourceExternalId.TryAdd(link.ExternalId, linkedTrack);
            }

            var incomingIds = incoming
                .Select(t => t.PlatformSongID?.ID ?? t.SongID?.ID)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .ToHashSet(StringComparer.Ordinal);
            var incomingMelodies = incoming
                .Select(t => PlaylistRules.MapTrack(t, platform, playlistId, 0).MelodyId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .ToHashSet(StringComparer.Ordinal);

            var matchedRowIds = new HashSet<int>();
            var position = rows.Count == 0 ? 0 : rows.Max(r => r.Position ?? 0) + 1;

            for (var index = 0; index < incoming.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var mapped = PlaylistRules.MapTrack(incoming[index], platform, playlistId, position++);
                mapped.PlaylistEntityId = playlistId;

                TrackEntity? match = null;
                if (!string.IsNullOrWhiteSpace(mapped.ExternalId))
                    bySourceExternalId.TryGetValue(mapped.ExternalId, out match);
                match ??= LikedSongsService.FindMatch(mapped, byMelody, byIsrc, byMbid, byTitleArtist);

                if (match is null)
                {
                    mapped.IsLiked = playlist.IsSystemLiked || mapped.IsLiked;
                    mapped.PinnedLocal = false;
                    mapped.Origin = TrackOrigins.Source;
                    mapped.AddedAt = DateTime.UtcNow;
                    db.Tracks.Add(mapped);
                    LikedSongsService.AddIndex(mapped, byMelody, byIsrc, byMbid, byTitleArtist);
                    rows.Add(mapped);
                    match = mapped;
                    added++;
                }
                else
                {
                    if (playlist.IsSystemLiked) match.IsLiked = true;
                    match.MelodyId ??= mapped.MelodyId;
                    match.Isrc ??= mapped.Isrc;
                    match.RecordingMbid ??= mapped.RecordingMbid;
                    match.Album ??= mapped.Album;
                    match.AlbumArtist ??= mapped.AlbumArtist;
                    match.CoverUrl ??= mapped.CoverUrl;
                    match.ExternalId ??= mapped.ExternalId;
                    match.DurationMs ??= mapped.DurationMs;
                    merged++;
                }

                if (match.Id != 0)
                {
                    matchedRowIds.Add(match.Id);
                    if (linkedByTrack.TryGetValue(match.Id, out var existingLink))
                    {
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

            if (complete && string.Equals(effectiveSyncMode, "Mirror", StringComparison.OrdinalIgnoreCase))
            {
                var staleLinks = linked
                    .Where(link =>
                    {
                        if (matchedRowIds.Contains(link.TrackId)) return false;
                        if (!string.IsNullOrWhiteSpace(link.ExternalId))
                            return !incomingIds.Contains(link.ExternalId);
                        return !rowsById.TryGetValue(link.TrackId, out var row)
                            || string.IsNullOrWhiteSpace(row.MelodyId)
                            || !incomingMelodies.Contains(row.MelodyId);
                    })
                    .ToList();

                if (staleLinks.Count > 0)
                {
                    db.PlaylistTrackSources.RemoveRange(staleLinks);
                    await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);

                    var staleTrackIds = staleLinks.Select(l => l.TrackId).Distinct().ToList();
                    var remainingClaimed = (await db.PlaylistTrackSources.AsNoTracking()
                        .Where(l => staleTrackIds.Contains(l.TrackId))
                        .Select(l => l.TrackId)
                        .ToListAsync(ct))
                        .ToHashSet();

                    foreach (var trackId in staleTrackIds)
                    {
                        if (remainingClaimed.Contains(trackId)) continue;
                        var candidate = await db.Tracks.FirstOrDefaultAsync(
                            t => t.Id == trackId && t.PlaylistEntityId == playlistId, ct);
                        if (candidate is null || candidate.PinnedLocal) continue;

                        var copies = await db.TrackArchiveCopies
                            .Where(c => c.TrackId == candidate.Id)
                            .ToListAsync(ct);
                        db.TrackArchiveCopies.RemoveRange(copies);
                        if (!string.IsNullOrWhiteSpace(candidate.MelodyId))
                            removedMelodyIds.Add(candidate.MelodyId);
                        db.Tracks.Remove(candidate);
                        removed++;
                    }
                }
            }

            await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);

            // Attach claims for newly inserted tracks (which now have primary keys).
            await LinkNewClaimsAsync(db, playlistId, source.Id, incoming, platform, ct);

            playlist.TrackCount = await db.Tracks.CountAsync(t => t.PlaylistEntityId == playlistId, ct);
            playlist.LastSyncAt = DateTime.UtcNow;
            playlist.LastSyncStatus = SyncStatus.Completed;
            playlist.SyncWarning = fetched.Warning;
            await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);
        }

        if (_archiveCopies is not null && removedMelodyIds.Count > 0)
        {
            try
            {
                await _archiveCopies.ReconcileCanonicalManagedLinksAsync(
                    removedMelodyIds.ToList(), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Managed link reconcile after multi-source mirror skipped");
            }
        }

        var filesReused = 0;
        if (_linker is not null)
        {
            try
            {
                filesReused = await _linker.LinkSharedTracksAsync(playlistId, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Linking shared tracks after source sync failed on {Playlist}", playlistId);
            }
        }

        await MarkSourceAsync(source.Id, fetched.Warning, ct);
        _changes?.Bump();
        return new PlaylistSourceSyncResult(
            source.Id, source.DisplayName, added, merged, removed, filesReused, complete, fetched.Warning);
    }

    private static async Task LinkNewClaimsAsync(
        MelodyBridgeDbContext db,
        string playlistId,
        string sourceId,
        IReadOnlyList<Track> incoming,
        Platform platform,
        CancellationToken ct)
    {
        var rows = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == playlistId)
            .ToListAsync(ct);
        var byExternal = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.ExternalId))
            .GroupBy(r => r.ExternalId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var byMelody = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.MelodyId))
            .GroupBy(r => r.MelodyId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var byIsrc = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Isrc))
            .GroupBy(r => MelodyIds.NormalizeIsrc(r.Isrc), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var byMbid = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.RecordingMbid))
            .GroupBy(r => r.RecordingMbid!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var byTitleArtist = rows
            .Where(r => !string.IsNullOrWhiteSpace(r.Title) && !string.IsNullOrWhiteSpace(r.Artist))
            .GroupBy(r => $"{r.Artist!.Trim().ToLowerInvariant()}|{r.Title!.Trim().ToLowerInvariant()}", StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var existingLinks = (await db.PlaylistTrackSources.AsNoTracking()
            .Where(l => l.PlaylistSourceId == sourceId)
            .Select(l => l.TrackId)
            .ToListAsync(ct))
            .ToHashSet();

        foreach (var track in incoming)
        {
            var extId = track.PlatformSongID?.ID ?? track.SongID?.ID;
            TrackEntity? row = null;
            if (!string.IsNullOrWhiteSpace(extId))
                byExternal.TryGetValue(extId, out row);
            if (row is null)
            {
                var mapped = PlaylistRules.MapTrack(track, platform, playlistId, 0);
                if (!string.IsNullOrWhiteSpace(mapped.MelodyId))
                    byMelody.TryGetValue(mapped.MelodyId, out row);
                if (row is null && !string.IsNullOrWhiteSpace(mapped.Isrc))
                    byIsrc.TryGetValue(MelodyIds.NormalizeIsrc(mapped.Isrc), out row);
                if (row is null && !string.IsNullOrWhiteSpace(mapped.RecordingMbid))
                    byMbid.TryGetValue(mapped.RecordingMbid.Trim(), out row);
                if (row is null && !string.IsNullOrWhiteSpace(mapped.Title) && !string.IsNullOrWhiteSpace(mapped.Artist))
                    byTitleArtist.TryGetValue($"{mapped.Artist.Trim().ToLowerInvariant()}|{mapped.Title.Trim().ToLowerInvariant()}", out row);
            }
            if (row is null || existingLinks.Contains(row.Id)) continue;

            db.PlaylistTrackSources.Add(new PlaylistTrackSourceEntity
            {
                TrackId = row.Id,
                PlaylistSourceId = sourceId,
                ExternalId = extId,
            });
            existingLinks.Add(row.Id);
        }

        if (db.ChangeTracker.HasChanges())
            await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);
    }

    private static async Task<List<PlaylistSourceSummary>> BuildSummariesAsync(
        MelodyBridgeDbContext db,
        string playlistId,
        IReadOnlyList<PlaylistSourceEntity> sources,
        CancellationToken ct)
    {
        var allPlaylistSources = await db.PlaylistSources.AsNoTracking()
            .Where(s => s.PlaylistEntityId == playlistId && !s.SourceUrl.StartsWith("media:"))
            .Select(s => s.Id)
            .ToListAsync(ct);

        var allLinks = allPlaylistSources.Count == 0
            ? new List<PlaylistTrackSourceEntity>()
            : await db.PlaylistTrackSources.AsNoTracking()
                .Where(l => allPlaylistSources.Contains(l.PlaylistSourceId))
                .ToListAsync(ct);

        var pinnedTrackIds = (await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == playlistId && t.PinnedLocal)
            .Select(t => t.Id)
            .ToListAsync(ct))
            .ToHashSet();

        var claimsPerTrack = allLinks
            .GroupBy(l => l.TrackId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.PlaylistSourceId).Distinct(StringComparer.Ordinal).Count());

        var result = new List<PlaylistSourceSummary>(sources.Count);
        foreach (var source in sources)
        {
            var sourceTrackIds = allLinks
                .Where(l => l.PlaylistSourceId == source.Id)
                .Select(l => l.TrackId)
                .Distinct()
                .ToList();
            var shared = 0;
            var exclusive = 0;
            foreach (var trackId in sourceTrackIds)
            {
                var claimCount = claimsPerTrack.GetValueOrDefault(trackId);
                if (claimCount > 1)
                    shared++;
                else if (!pinnedTrackIds.Contains(trackId))
                    exclusive++;
            }
            result.Add(new PlaylistSourceSummary(source, sourceTrackIds.Count, exclusive, shared));
        }
        return result;
    }

    private async Task MarkSourceAsync(string sourceId, string? error, CancellationToken ct)
    {
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var source = await db.PlaylistSources.FirstOrDefaultAsync(s => s.Id == sourceId, ct);
            if (source is not null)
            {
                var now = DateTime.UtcNow;
                source.LastAttemptAt = now;
                if (string.IsNullOrWhiteSpace(error))
                {
                    source.LastSyncedAt = now;
                    source.LastError = null;
                }
                else
                {
                    source.LastError = error.Length <= 2000 ? error : error[..2000];
                }
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct: ct);
    }

    private async Task MarkPlaylistWarningAsync(
        string playlistId, SyncStatus status, string? warning, CancellationToken ct)
    {
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var playlist = await db.Playlists.FirstOrDefaultAsync(p => p.Id == playlistId, ct);
            if (playlist is not null)
            {
                playlist.LastSyncAt = DateTime.UtcNow;
                playlist.LastSyncStatus = status;
                playlist.SyncWarning = warning;
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct: ct);
        _changes?.Bump();
    }

    public static string ProviderKeyFor(Platform platform, string sourceUrl)
    {
        if (platform != Platform.Unknown)
        {
            return platform switch
            {
                Platform.Spotify => "spotify",
                Platform.YouTubeMusic => "youtube",
                Platform.AppleMusic => "applemusic",
                _ => platform.ToString().ToLowerInvariant(),
            };
        }
        if (sourceUrl.Contains("spotify", StringComparison.OrdinalIgnoreCase)) return "spotify";
        if (sourceUrl.Contains("youtube", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            return "youtube";
        }
        if (sourceUrl.Contains("music.apple.com", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.StartsWith(AppleMusicUrls.LibraryPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return "applemusic";
        }
        return "playlist";
    }

    private static string NormalizeSyncMode(string? mode)
        => string.Equals(mode, "Mirror", StringComparison.OrdinalIgnoreCase)
            ? "Mirror"
            : "Additive";
}
