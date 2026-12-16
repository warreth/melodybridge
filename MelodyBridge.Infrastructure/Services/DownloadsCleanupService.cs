using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.MediaServers;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>What one Downloads cleanup pass removed.</summary>
public sealed record DownloadsCleanupResult(
    int TracksRemoved,
    int FilesRemoved,
    long BytesFreed,
    bool ScanTriggered,
    int KeptUsedElsewhere = 0);

/// <summary>
/// Enforces the Downloads retention and size policy. A track that no other
/// playlist references loses its Downloads file, its archive copies and its
/// managed Jellyfin link. A track another playlist still uses keeps the
/// managed link and transfers ownership of that copy to the other row.
/// </summary>
public sealed class DownloadsCleanupService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly DownloadsPlaylistService _downloads;
    private readonly ArchiveProfileStore _archiveProfiles;
    private readonly MediaServerProfileStore _profiles;
    private readonly IMediaServerLibraryReaderFactory _readers;
    private readonly SettingsStore _settings;
    private readonly LiveTrackClaims _claims;
    private readonly DataChangeTracker? _changes;
    private readonly ILogger<DownloadsCleanupService> _logger;
    private readonly ArchiveCopyService? _archiveCopies;

    public DownloadsCleanupService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        DownloadsPlaylistService downloads,
        ArchiveProfileStore archiveProfiles,
        MediaServerProfileStore profiles,
        IMediaServerLibraryReaderFactory readers,
        SettingsStore settings,
        ILogger<DownloadsCleanupService> logger,
        LiveTrackClaims? claims = null,
        DataChangeTracker? changes = null,
        ArchiveCopyService? archiveCopies = null)
    {
        _dbFactory = dbFactory;
        _downloads = downloads;
        _archiveProfiles = archiveProfiles;
        _profiles = profiles;
        _readers = readers;
        _settings = settings;
        _claims = claims ?? new LiveTrackClaims();
        _changes = changes;
        _logger = logger;
        _archiveCopies = archiveCopies;
    }

    // One cleanup pass at a time, process-wide: the hourly scheduler and
    // a manual run from the Tasks page must never delete side by side.
    // A caller that loses the gate gets an empty result, not a queue wait.
    private static readonly SemaphoreSlim RunGate = new(1, 1);

    /// <summary>True while a cleanup pass (scheduled or manual) holds the run gate.</summary>
    public static bool IsRunning => RunGate.CurrentCount == 0;

    public async Task<DownloadsCleanupResult> RunAsync(CancellationToken ct = default)
    {
        if (!await RunGate.WaitAsync(0, ct)) return new DownloadsCleanupResult(0, 0, 0, false);
        try
        {
            return await RunCoreAsync(ct);
        }
        finally
        {
            RunGate.Release();
        }
    }

    private async Task<DownloadsCleanupResult> RunCoreAsync(CancellationToken ct)
    {
        var playlist = await _downloads.GetAsync(ct);
        if (playlist is null) return new DownloadsCleanupResult(0, 0, 0, false);
        var retentionDays = DownloadsPlaylistService.EffectiveRetentionDays(playlist);
        var maxBytes = DownloadsPlaylistService.EffectiveMaxBytes(playlist);
        if (retentionDays == 0 && maxBytes == 0)
            return new DownloadsCleanupResult(0, 0, 0, false);

        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var downloadsFolder = PlaylistRules.ResolvePlaylistFolder(
            playlist, musicPath, playlistFolders);
        var managed = await _downloads.GetManagedConnectionAsync(ct);
        var managedProfile = managed is null
            ? null
            : await _archiveProfiles.GetManagedAsync(managed.Id, ct);
        var roots = await BuildRootsAsync(
            playlist, musicPath, downloadsFolder, managedProfile, ct);

        List<TrackEntity> rows;
        List<TrackEntity> otherTracks;
        List<TrackArchiveCopyEntity> otherCopies;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            rows = await db.Tracks.AsNoTracking()
                .Where(track => track.PlaylistEntityId == playlist.Id)
                .OrderBy(track => track.AddedAt ?? DateTime.MaxValue)
                .ThenBy(track => track.Id)
                .ToListAsync(ct);
            if (rows.Count == 0) return new DownloadsCleanupResult(0, 0, 0, false);

            otherTracks = await db.Tracks.AsNoTracking()
                .Where(track => track.PlaylistEntityId != playlist.Id)
                .ToListAsync(ct);
            otherCopies = await db.TrackArchiveCopies.AsNoTracking().ToListAsync(ct);
        }

        var now = DateTime.UtcNow;
        var candidates = new HashSet<int>();
        // A half-finished delete must always be retried, even after the
        // size cap has already dropped below its limit.
        foreach (var track in rows.Where(track => track.DownloadStatus == "deleting"))
            candidates.Add(track.Id);
        if (retentionDays > 0)
        {
            var cutoff = now.AddDays(-retentionDays);
            foreach (var track in rows)
            {
                if (IsActive(track.Id, track.DownloadStatus)) continue;
                var stamp = track.AddedAt;
                if (stamp is { } at && at < cutoff) candidates.Add(track.Id);
            }
        }

        if (maxBytes > 0)
        {
            var total = rows
                .Where(track => track.DownloadStatus == "downloaded")
                .Sum(EffectiveSizeBytes);
            foreach (var track in rows)
            {
                if (total <= maxBytes) break;
                if (track.DownloadStatus != "downloaded"
                    || IsActive(track.Id, track.DownloadStatus))
                {
                    continue;
                }
                var size = EffectiveSizeBytes(track);
                // A row that frees nothing does not belong in a size pass:
                // deleting it only loses the track without moving the total.
                if (size == 0) continue;
                total -= size;
                candidates.Add(track.Id);
            }
        }
        if (candidates.Count == 0) return new DownloadsCleanupResult(0, 0, 0, false);

        var scanNeeded = false;
        var removedTracks = 0;
        var removedFiles = 0;
        var keptUsedElsewhere = 0;
        long bytesFreed = 0;
        var affectedMelodyIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var candidate in rows.Where(row => candidates.Contains(row.Id)))
        {
            ct.ThrowIfCancellationRequested();
            if (IsActive(candidate.Id, candidate.DownloadStatus)) continue;
            if (!await MarkDeletingAsync(candidate.Id, ct)) continue;

            var outcome = await ProcessDeletingAsync(
                candidate.Id, roots, managedProfile, otherTracks, otherCopies, ct);
            if (outcome is null) continue;
            if (outcome.KeptUsedElsewhere) keptUsedElsewhere++;
            if (outcome.Removed)
            {
                removedTracks++;
                removedFiles += outcome.FilesRemoved;
                bytesFreed += outcome.BytesFreed;
                scanNeeded |= outcome.ManagedFileDeleted;
                if (!string.IsNullOrWhiteSpace(candidate.MelodyId))
                    affectedMelodyIds.Add(candidate.MelodyId);
                otherTracks.RemoveAll(track => track.Id == candidate.Id);
                otherCopies.RemoveAll(copy => copy.TrackId == candidate.Id);
            }
        }

        if (_archiveCopies is not null && affectedMelodyIds.Count > 0)
        {
            if (await _archiveCopies.ReconcileCanonicalManagedLinksAsync(affectedMelodyIds, ct))
                scanNeeded = true;
        }

        if (removedTracks > 0)
        {
            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var playlistRow = await db.Playlists.FirstAsync(p => p.Id == playlist.Id, ct);
                playlistRow.TrackCount = await db.Tracks.CountAsync(
                    track => track.PlaylistEntityId == playlist.Id, ct);
                await db.SaveChangesAsync(ct);
                return true;
            }, ct: ct);
            _logger.LogInformation(
                "Downloads cleanup: {Tracks} track(s), {Files} file(s), {Bytes} bytes freed",
                removedTracks, removedFiles, bytesFreed);
        }

        if (scanNeeded && managed is not null)
        {
            var reader = _readers.For(managed.Kind);
            if (reader is not null)
            {
                var user = MediaServerKinds.IsSubsonic(managed.Kind)
                    ? managed.Username
                    : null;
                await reader.TriggerScanAsync(
                    new MediaServerConnection(managed.BaseUrl, managed.ApiKey, user), ct);
            }
        }

        if (removedTracks > 0) _changes?.Bump();
        return new DownloadsCleanupResult(
            removedTracks, removedFiles, bytesFreed, scanNeeded, keptUsedElsewhere);
    }

    private bool IsActive(int trackId, string? status)
    {
        if (_claims.IsLive(trackId)) return true;
        return status is "pending" or "in_progress" or "downloading" or "needs-review";
    }

    private async Task<bool> MarkDeletingAsync(int trackId, CancellationToken ct)
    {
        if (_claims.IsLive(trackId)) return false;
        return await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            // One conditional write closes the read-then-write window: a
            // pipeline that claims the row between our snapshot and this
            // update changes the status first, so the predicate no longer
            // matches and the cleanup leaves it alone.
            var changed = await db.Tracks
                .Where(track => track.Id == trackId
                    && (track.DownloadStatus == null
                        || track.DownloadStatus == "failed"
                        || track.DownloadStatus == "downloaded"
                        || track.DownloadStatus == "deleting"))
                .ExecuteUpdateAsync(
                    setters => setters.SetProperty(track => track.DownloadStatus, "deleting"),
                    ct);
            if (changed == 1 && _claims.IsLive(trackId))
            {
                await db.Tracks
                    .Where(track => track.Id == trackId
                        && track.DownloadStatus == "deleting")
                    .ExecuteUpdateAsync(
                        setters => setters.SetProperty(track => track.DownloadStatus, "downloaded"),
                        ct);
                return false;
            }
            return changed == 1;
        }, ct: ct);
    }

    private async Task<TrackCleanupOutcome?> ProcessDeletingAsync(
        int trackId, CleanupRoots roots, ArchiveProfileEntity? managedProfile,
        List<TrackEntity> otherTracks, List<TrackArchiveCopyEntity> otherCopies,
        CancellationToken ct)
    {
        List<TrackArchiveCopyEntity> copies;
        TrackEntity? track;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            track = await db.Tracks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == trackId, ct);
            if (track is null) return new TrackCleanupOutcome(true, 0, 0, false);
            copies = await db.TrackArchiveCopies.AsNoTracking()
                .Where(copy => copy.TrackId == trackId)
                .ToListAsync(ct);
        }

        var ownedPaths = new List<string>();
        var current = track.CurrentPath;
        if (current is { Length: > 0 })
            ownedPaths.Add(current);
        if (track.ArchivePath is { Length: > 0 } archive
            && !PlaylistRules.PathEquals(archive, current))
        {
            ownedPaths.Add(archive);
        }
        ownedPaths.AddRange(copies
            .Where(copy => copy.Path is { Length: > 0 })
            .Select(copy => copy.Path!));
        ownedPaths = ownedPaths.Distinct(PathComparer).ToList();

        var outside = ownedPaths.FirstOrDefault(
            path => File.Exists(path) && !roots.IsAllowed(path));
        if (outside is not null)
        {
            _logger.LogWarning(
                "Downloads cleanup skipped '{Title}': {Path} is outside the music, Downloads and managed library roots",
                track.Title, outside);
            await SetTrackStateAsync(trackId, "downloaded",
                "cleanup skipped: the file is outside the managed library roots", ct);
            return null;
        }

        var owner = FindOwner(track, ownedPaths, otherTracks, otherCopies);
        var locks = new List<IDisposable>();
        try
        {
            foreach (var path in ownedPaths.OrderBy(path => path, PathComparer))
                locks.Add(await PathLockTable.Shared.AcquireAsync(path, ct));

            var removedFiles = 0;
            long bytesFreed = 0;
            var managedDeleted = false;

            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                if (owner is not null)
                {
                    var ownerRow = await db.Tracks.FirstAsync(t => t.Id == owner.Id, ct);
                    var ownerCopies = await db.TrackArchiveCopies
                        .Where(copy => copy.TrackId == owner.Id)
                        .ToListAsync(ct);
                    var downloadCopies = await db.TrackArchiveCopies
                        .Where(copy => copy.TrackId == trackId)
                        .ToListAsync(ct);
                    var keepPaths = new HashSet<string>(PathComparer);
                    if (ownerRow.CurrentPath is { Length: > 0 } ownerPath)
                        keepPaths.Add(ownerPath);
                    if (ownerRow.ArchivePath is { Length: > 0 } ownerArchive)
                        keepPaths.Add(ownerArchive);
                    foreach (var ownerCopy in ownerCopies.Where(copy => copy.Path != null))
                        keepPaths.Add(ownerCopy.Path!);

                    // The other playlist still uses this recording but has no
                    // usable primary file of its own, for example a liked
                    // track whose one higher-quality download failed, or a
                    // row holding only an archive copy. Deleting the Downloads
                    // copy would leave the user without the track, so the
                    // owner adopts the file it already has and stays playable.
                    if (!OwnerHasPrimaryFile(ownerRow)
                        && track.CurrentPath is { Length: > 0 } adopted
                        && File.Exists(adopted))
                    {
                        ownerRow.CurrentPath = adopted;
                        ownerRow.MediaType = track.MediaType;
                        ownerRow.Bitrate = track.Bitrate;
                        ownerRow.SampleRateHz = track.SampleRateHz;
                        ownerRow.FileSizeBytes = track.FileSizeBytes;
                        if (ownerRow.DownloadStatus is "failed" or "pending")
                            ownerRow.DownloadStatus = "downloaded";
                        keepPaths.Add(adopted);
                        _logger.LogInformation(
                            "Downloads cleanup kept '{Title}' for another playlist that had no copy of its own",
                            track.Title);
                    }

                    foreach (var copy in downloadCopies)
                    {
                        var path = copy.Path;
                        var existing = ownerCopies.FirstOrDefault(candidate =>
                            string.Equals(candidate.ProfileId, copy.ProfileId,
                                StringComparison.Ordinal));
                        if (existing is not null)
                        {
                            if (string.IsNullOrWhiteSpace(existing.Path)
                                && path is { Length: > 0 })
                            {
                                existing.Path = path;
                                existing.UpdatedAt = DateTime.UtcNow;
                            }
                            else if (path is { Length: > 0 }
                                && !PlaylistRules.PathEquals(existing.Path, path)
                                && !IsReferenced(path, trackId, otherTracks, otherCopies))
                            {
                                if (!TryDeleteFile(path, managedProfile?.RootPath, roots, ct,
                                        out var size, out var deleted, out var wasManaged))
                                {
                                    await SetTrackStateAsync(trackId, "deleting",
                                        "cleanup could not delete a managed copy; the next pass retries", ct);
                                    return null;
                                }
                                removedFiles += deleted;
                                bytesFreed += size;
                                managedDeleted |= wasManaged;
                            }
                            db.TrackArchiveCopies.Remove(copy);
                        }
                        else
                        {
                            copy.TrackId = owner.Id;
                            copy.UpdatedAt = DateTime.UtcNow;
                        }
                    }

                    if (ownerRow.ArchivePath is not { Length: > 0 }
                        && track.ArchivePath is { Length: > 0 } archivePath)
                    {
                        ownerRow.ArchivePath = archivePath;
                        ownerRow.ArchiveSizeBytes = track.ArchiveSizeBytes;
                        keepPaths.Add(archivePath);
                    }

                    if (track.CurrentPath is { Length: > 0 } primary
                        && !keepPaths.Any(path => PlaylistRules.PathEquals(path, primary))
                        && !IsReferenced(primary, trackId, otherTracks, otherCopies))
                    {
                        if (!TryDeleteFile(primary, null, roots, ct,
                                out var size, out var deleted, out var wasManaged))
                        {
                            await SetTrackStateAsync(trackId, "deleting",
                                "cleanup could not delete the Downloads file; the next pass retries", ct);
                            return null;
                        }
                        removedFiles += deleted;
                        bytesFreed += size;
                        managedDeleted |= wasManaged;
                    }

                    if (track.ArchivePath is { Length: > 0 } oldArchive
                        && !keepPaths.Any(path => PlaylistRules.PathEquals(path, oldArchive))
                        && !IsReferenced(oldArchive, trackId, otherTracks, otherCopies))
                    {
                        if (!TryDeleteFile(oldArchive, null, roots, ct,
                                out var size, out var deleted, out var wasManaged))
                        {
                            await SetTrackStateAsync(trackId, "deleting",
                                "cleanup could not delete the archive copy; the next pass retries", ct);
                            return null;
                        }
                        removedFiles += deleted;
                        bytesFreed += size;
                        managedDeleted |= wasManaged;
                    }

                    await SqliteDatabase.RetryBusyAsync(async () =>
                    {
                        await db.SaveChangesAsync(ct);
                        return true;
                    }, ct: ct);
                }
                else
                {
                    foreach (var path in ownedPaths)
                    {
                        if (!IsReferenced(path, trackId, otherTracks, otherCopies))
                        {
                            if (!TryDeleteFile(path, managedProfile?.RootPath, roots, ct,
                                    out var size, out var deleted, out var wasManaged))
                            {
                                await SetTrackStateAsync(trackId, "deleting",
                                    "cleanup could not delete a file; the next pass retries", ct);
                                return null;
                            }
                            removedFiles += deleted;
                            bytesFreed += size;
                            managedDeleted |= wasManaged;
                        }
                    }
                }
            }

            var removed = await RemoveRowsAsync(trackId, ct);
            if (!removed) return null;
            return new TrackCleanupOutcome(
                true, removedFiles, bytesFreed, managedDeleted, owner is not null);
        }
        finally
        {
            foreach (var pathLock in locks) pathLock.Dispose();
        }
    }

    private static TrackEntity? FindOwner(
        TrackEntity track, IReadOnlyList<string> ownedPaths,
        IReadOnlyList<TrackEntity> otherTracks,
        IReadOnlyList<TrackArchiveCopyEntity> otherCopies)
    {
        var path = ownedPaths.FirstOrDefault(File.Exists);
        var melody = track.MelodyId;
        if (path is not null)
        {
            var tag = TaglibHelper.ReadMelodyId(path);
            if (!string.IsNullOrWhiteSpace(tag)) melody = tag;
        }
        var isrc = MelodyIds.NormalizeIsrc(track.Isrc);
        var mbid = track.RecordingMbid;
        if (path is not null)
        {
            var tagIsrc = TaglibHelper.ReadExternalId(path, "ISRC");
            if (!string.IsNullOrWhiteSpace(tagIsrc))
                isrc = MelodyIds.NormalizeIsrc(tagIsrc);
            var tagMbid = TaglibHelper.ReadExternalId(path, "MUSICBRAINZ_TRACKID");
            if (!string.IsNullOrWhiteSpace(tagMbid)) mbid = tagMbid;
        }

        foreach (var other in otherTracks)
        {
            if (!string.IsNullOrWhiteSpace(melody)
                && string.Equals(other.MelodyId, melody, StringComparison.OrdinalIgnoreCase))
            {
                return other;
            }
            if (isrc.Length > 0
                && string.Equals(MelodyIds.NormalizeIsrc(other.Isrc), isrc,
                    StringComparison.Ordinal))
            {
                return other;
            }
            if (!string.IsNullOrWhiteSpace(mbid)
                && string.Equals(other.RecordingMbid, mbid,
                    StringComparison.OrdinalIgnoreCase))
            {
                return other;
            }
            if (SameTitle(track, other) && PathsTouch(ownedPaths, other))
                return other;
            if (PathsTouch(ownedPaths, other)) return other;
        }

        foreach (var copy in otherCopies)
        {
            var owner = otherTracks.FirstOrDefault(candidate => candidate.Id == copy.TrackId);
            if (owner is null || copy.Path is null) continue;
            if (ownedPaths.Any(path => PathTouches(path, copy.Path))) return owner;
        }
        return null;
    }

    // An archive copy alone does not count: sync needs a usable primary
    // file, so an owner with only archive copies still adopts the Downloads
    // primary instead of losing the last playable copy.
    private static bool OwnerHasPrimaryFile(TrackEntity owner)
        => owner.CurrentPath is { Length: > 0 } current && File.Exists(current);

    /// <summary>The size the cap counts: the measured DB size, or the real
    /// file size when the row was never measured. A missing file counts 0.</summary>
    private static long EffectiveSizeBytes(TrackEntity track)
    {
        if (track.FileSizeBytes is > 0) return track.FileSizeBytes.Value;
        if (track.CurrentPath is { Length: > 0 } path)
        {
            try
            {
                var info = new FileInfo(path);
                if (info.Exists) return info.Length;
            }
            catch
            {
                // An unreadable path counts as no size, like a missing file.
            }
        }
        return 0;
    }

    private static bool SameTitle(TrackEntity first, TrackEntity second)
    {
        if (!string.Equals(Normalize(first.Title), Normalize(second.Title),
                StringComparison.Ordinal)
            || !string.Equals(Normalize(first.Artist), Normalize(second.Artist),
                StringComparison.Ordinal))
        {
            return false;
        }
        if (first.DurationMs is not > 0 || second.DurationMs is not > 0) return true;
        return Math.Abs(first.DurationMs.Value - second.DurationMs.Value) <= 5000;
    }

    private static bool PathsTouch(IEnumerable<string> paths, TrackEntity other)
    {
        foreach (var path in paths)
        {
            if (PathTouches(path, other.CurrentPath)
                || PathTouches(path, other.ArchivePath))
            {
                return true;
            }
        }
        return false;
    }

    private static bool PathTouches(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
        if (PlaylistRules.PathEquals(first, second)) return true;
        if (!File.Exists(first) || !File.Exists(second)) return false;
        try { return new HardLinkService().SameFile(first, second); }
        catch { return false; }
    }

    private static bool IsReferenced(
        string path, int trackId, IReadOnlyList<TrackEntity> otherTracks,
        IReadOnlyList<TrackArchiveCopyEntity> otherCopies)
    {
        if (otherTracks.Any(track => track.Id != trackId
                && (PlaylistRules.PathEquals(track.CurrentPath, path)
                    || PlaylistRules.PathEquals(track.ArchivePath, path))))
        {
            return true;
        }
        return otherCopies.Any(copy => copy.TrackId != trackId
            && PlaylistRules.PathEquals(copy.Path, path));
    }

    private bool TryDeleteFile(
        string path, string? pruneRoot, CleanupRoots roots, CancellationToken ct,
        out long size, out int removed, out bool wasManaged)
    {
        size = 0;
        removed = 0;
        wasManaged = false;
        if (!File.Exists(path))
        {
            return true;
        }
        if (!roots.IsAllowed(path))
        {
            _logger.LogWarning("Downloads cleanup refused to delete {Path}: outside the managed roots", path);
            return false;
        }
        try
        {
            size = new FileInfo(path).Length;
            wasManaged = pruneRoot is not null
                && PlaylistRules.PathIsUnder(path, new[] { pruneRoot });
            File.Delete(path);
            removed = 1;
            if (wasManaged && pruneRoot is not null)
                PruneEmptyParents(path, pruneRoot, roots.MusicPath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex,
                "Downloads cleanup could not delete {Path}; the next pass retries", path);
            return false;
        }
    }

    private async Task<bool> RemoveRowsAsync(int trackId, CancellationToken ct)
    {
        return await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var track = await db.Tracks.FirstOrDefaultAsync(t => t.Id == trackId, ct);
            if (track is null) return true;
            var copies = await db.TrackArchiveCopies
                .Where(copy => copy.TrackId == trackId)
                .ToListAsync(ct);
            db.TrackArchiveCopies.RemoveRange(copies);
            db.Tracks.Remove(track);
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
    }

    private async Task SetTrackStateAsync(
        int trackId, string status, string warning, CancellationToken ct)
    {
        try
        {
            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var track = await db.Tracks.FirstOrDefaultAsync(t => t.Id == trackId, ct);
                if (track is not null)
                {
                    track.DownloadStatus = status;
                    track.Warning = warning;
                    await db.SaveChangesAsync(ct);
                }
                return true;
            }, ct: ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Downloads cleanup could not record its state for track {TrackId}", trackId);
        }
    }

    private async Task<CleanupRoots> BuildRootsAsync(
        PlaylistEntity playlist, string musicPath, string downloadsFolder,
        ArchiveProfileEntity? managed, CancellationToken ct)
    {
        var fileRoots = new List<string>();
        var pruneRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(musicPath))
        {
            fileRoots.Add(musicPath);
            pruneRoots.Add(musicPath);
        }
        if (SafeRoot(downloadsFolder) && !PlaylistRules.PathEquals(downloadsFolder, musicPath))
        {
            fileRoots.Add(downloadsFolder);
        }
        if (managed is not null && SafeRoot(managed.RootPath))
        {
            fileRoots.Add(managed.RootPath);
            if (PlaylistRules.PathIsUnder(managed.RootPath, new[] { musicPath })
                || PlaylistRules.PathEquals(managed.RootPath, musicPath))
            {
                pruneRoots.Add(managed.RootPath);
            }
        }

        var globalArchive = await _settings.GetAsync("archive_path", "", ct);
        if (SafeRoot(globalArchive)) fileRoots.Add(globalArchive);
        if (!string.IsNullOrWhiteSpace(playlist.ArchiveDirectory)
            && SafeRoot(playlist.ArchiveDirectory))
        {
            fileRoots.Add(playlist.ArchiveDirectory);
        }
        var archiveProfiles = await _archiveProfiles.GetAllIncludingManagedAsync(ct);
        foreach (var profile in archiveProfiles)
        {
            if (SafeRoot(profile.RootPath)) fileRoots.Add(profile.RootPath);
        }

        return new CleanupRoots(
            fileRoots.Distinct(PathComparer).ToList(),
            pruneRoots.Distinct(PathComparer).ToList(),
            musicPath);
    }

    private static bool SafeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        if (!Path.IsPathFullyQualified(root)) return false;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return !string.Equals(full, Path.GetPathRoot(full), StringComparison.Ordinal);
    }

    private static void PruneEmptyParents(string path, string root, string musicPath)
    {
        if (string.IsNullOrWhiteSpace(root)
            || string.IsNullOrWhiteSpace(musicPath)
            || !PlaylistRules.PathIsUnder(root, new[] { musicPath })
            || string.Equals(root, Path.GetPathRoot(root), StringComparison.Ordinal))
        {
            return;
        }
        var directory = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(directory)
               && PlaylistRules.PathIsUnder(directory, new[] { root })
               && !PlaylistRules.PathEquals(directory, root))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(directory).Any()) return;
                Directory.Delete(directory);
            }
            catch
            {
                return;
            }
            directory = Path.GetDirectoryName(directory);
        }
    }

    private static string Normalize(string? value)
        => (value ?? string.Empty).Trim().ToLowerInvariant();

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private sealed record CleanupRoots(
        IReadOnlyList<string> FileRoots, IReadOnlyList<string> PruneRoots,
        string MusicPath)
    {
        public bool IsAllowed(string path)
            => FileRoots.Any(root => PlaylistRules.PathIsUnder(path, new[] { root }));
    }

    private sealed record TrackCleanupOutcome(
        bool Removed, int FilesRemoved, long BytesFreed, bool ManagedFileDeleted,
        bool KeptUsedElsewhere = false);
}
