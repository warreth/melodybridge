using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// One file the delete dialog can act on. SharedName means the file has
/// more than one link, so removing this playlist's name frees no bytes.
/// Transfer means the file is the last copy for another playlist row and
/// ownership moves there instead of the file going away.
/// </summary>
public sealed record PlaylistDeleteFile(
    string Path,
    long SizeBytes,
    bool IsArchive,
    bool SharedName,
    bool Transfer,
    bool Unreadable,
    bool ExactShared,
    int? TransferTrackId,
    string? CopyProfileId);

/// <summary>
/// What deleting one playlist would touch. The counts are real filesystem
/// names, not database rows: a missing file is not in the lists, and a
/// hardlinked name never adds to the estimated free space.
/// </summary>
public sealed record PlaylistDeletePlan(
    string PlaylistId,
    string Name,
    int TrackCount,
    string DownloadFolder,
    IReadOnlyList<PlaylistDeleteFile> Files,
    IReadOnlyList<string> ArchiveProfileNames,
    IReadOnlyList<string> SyncJobNames,
    IReadOnlyList<string> CoverFiles)
{
    public IReadOnlyList<PlaylistDeleteFile> PrimaryFiles
        => Files.Where(file => !file.IsArchive).ToList();

    public IReadOnlyList<PlaylistDeleteFile> ArchiveFiles
        => Files.Where(file => file.IsArchive).ToList();

    public int PrimaryFileCount => PrimaryFiles.Count;
    public int ArchiveFileCount => ArchiveFiles.Count;
    public long PrimaryBytes => PrimaryFiles.Sum(file => file.SizeBytes);
    public long ArchiveBytes => ArchiveFiles.Sum(file => file.SizeBytes);
    public int HardlinkCount => Files.Count(file => file.SharedName);
    public int TransferCount => Files.Count(file => file.Transfer);
    public int UnreadableCount => Files.Count(file => file.Unreadable);

    /// <summary>Bytes that really come back: last links with no dependent row.</summary>
    public long EstimatedFreeBytes => Files
        .Where(file => !file.SharedName && !file.Transfer && !file.Unreadable && !file.ExactShared)
        .Sum(file => file.SizeBytes);
}

/// <summary>The two independent file choices in the delete dialog.</summary>
public sealed record PlaylistDeleteOptions(bool DeletePrimaryFiles, bool DeleteArchiveFiles);

/// <summary>Outcome of a playlist delete. Failed paths are the leftovers.</summary>
public sealed record PlaylistDeleteResult(
    string PlaylistId,
    string Name,
    int TrackCount,
    int DeletedFiles,
    int TransferredFiles,
    int PrunedFolders,
    IReadOnlyList<string> FailedPaths)
{
    public bool Removed { get; init; }
}

/// <summary>
/// Plans and performs a playlist delete without guessing about hardlinks.
/// The database rows go first in one transaction, then only the selected
/// files are removed. A file that is the last link for another playlist
/// row moves its ownership instead of being deleted; an unreadable link
/// count keeps the file.
/// </summary>
public sealed class PlaylistDeletionService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SettingsStore _settings;
    private readonly IHardLinkService _hardLinks;
    private readonly DataChangeTracker _changes;
    private readonly ILogger _logger;
    private readonly PlaylistCoverStore? _covers;
    private readonly ArchiveCopyService? _archiveCopies;

    public PlaylistDeletionService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        IHardLinkService hardLinks,
        DataChangeTracker? changes = null,
        ILogger? logger = null,
        PlaylistCoverStore? covers = null,
        ArchiveCopyService? archiveCopies = null)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _hardLinks = hardLinks;
        _changes = changes ?? new DataChangeTracker();
        _logger = logger ?? NullLogger.Instance;
        _covers = covers;
        _archiveCopies = archiveCopies;
    }

    public async Task<PlaylistDeletePlan?> PlanAsync(
        string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Playlists.AsNoTracking()
            .Include(playlist => playlist.Tracks)
            .FirstOrDefaultAsync(playlist => playlist.Id == playlistId, ct);
        if (entity is null || entity.IsSystem) return null;
        return await BuildPlanAsync(db, entity, ct);
    }

    public async Task<PlaylistDeleteResult> DeleteAsync(
        string playlistId, PlaylistDeleteOptions options, CancellationToken ct = default)
    {
        PlaylistDeletePlan plan;
        Guard guard;
        await using (var readDb = await _dbFactory.CreateDbContextAsync(ct))
        {
            var snapshot = await readDb.Playlists.AsNoTracking()
                .Include(playlist => playlist.Tracks)
                .FirstOrDefaultAsync(playlist => playlist.Id == playlistId, ct);
            if (snapshot is null || snapshot.IsSystem)
            {
                return new PlaylistDeleteResult(
                    playlistId, string.Empty, 0, 0, 0, 0, Array.Empty<string>())
                {
                    Removed = false,
                };
            }

            plan = await BuildPlanAsync(readDb, snapshot, ct, options);
            guard = await ReadGuardAsync(readDb, snapshot, ct);
        }

        // Pre-probe audio bitrates before opening the SQLite write transaction
        // so ffprobe disk I/O never holds the database lock.
        var preProbedBitrates = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var file in plan.Files)
        {
            if (file.ExactShared || file.Unreadable || !file.Transfer || file.TransferTrackId is null || file.IsArchive)
                continue;
            if (!preProbedBitrates.ContainsKey(file.Path) && File.Exists(file.Path))
                preProbedBitrates[file.Path] = Audio.BitrateProbe.MeasureKbps(file.Path);
        }

        var failed = new List<string>();
        var transferred = 0;
        var deleting = new List<PlaylistDeleteFile>();
        var affectedMelodyIds = new List<string>();
        var removed = false;

        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            failed = new List<string>();
            transferred = 0;
            deleting = new List<PlaylistDeleteFile>();
            affectedMelodyIds = new List<string>();

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var entity = await db.Playlists
                .Include(playlist => playlist.Tracks)
                .FirstOrDefaultAsync(playlist => playlist.Id == playlistId, ct);
            if (entity is null || entity.IsSystem)
            {
                removed = false;
                return true;
            }

            foreach (var file in plan.Files)
            {
                if (file.ExactShared || file.Unreadable) continue;
                var selected = file.IsArchive
                    ? options.DeleteArchiveFiles
                    : options.DeletePrimaryFiles;
                // A planned last-copy transfer runs whatever the file choices
                // say: the dialog promises the dependent playlist keeps the
                // bytes, and removing the row otherwise leaves them unowned.
                if (file.Transfer && file.TransferTrackId is { } targetId)
                {
                    var outcome = await TransferAsync(db, file, targetId, preProbedBitrates, ct);
                    if (outcome == TransferOutcome.Transferred)
                    {
                        transferred++;
                        continue;
                    }
                    // The dependent row already owns a usable copy, so this
                    // file is redundant. The choice for its role decides, and
                    // nothing failed.
                    if (outcome == TransferOutcome.AlreadyOwned)
                    {
                        if (selected) deleting.Add(file);
                        continue;
                    }
                    failed.Add(file.Path);
                    continue;
                }
                if (!selected) continue;
                deleting.Add(file);
            }

            // The transfer helper re-reads its target row inside the transaction,
            // so a copy that arrives after the plan becomes a redundant file
            // instead of a failed transfer.
            var ownTrackIds = entity.Tracks.Select(track => track.Id).ToList();
            var copies = await db.TrackArchiveCopies
                .Where(copy => ownTrackIds.Contains(copy.TrackId))
                .ToListAsync(ct);
            var claims = await db.PlaylistTrackSources
                .Where(claim => ownTrackIds.Contains(claim.TrackId))
                .ToListAsync(ct);
            affectedMelodyIds = entity.Tracks
                .Select(track => track.MelodyId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            db.TrackArchiveCopies.RemoveRange(copies);
            db.PlaylistTrackSources.RemoveRange(claims);
            var playlistSources = await db.PlaylistSources
                .Where(source => source.PlaylistEntityId == playlistId)
                .ToListAsync(ct);
            db.PlaylistSources.RemoveRange(playlistSources);
            var writeBackTargets = await db.SpotifyWriteBackTargets
                .Where(target => target.PlaylistEntityId == playlistId)
                .ToListAsync(ct);
            db.SpotifyWriteBackTargets.RemoveRange(writeBackTargets);
            var coverUploads = await db.PlaylistCoverUploads
                .Where(upload => upload.PlaylistId == playlistId)
                .ToListAsync(ct);
            db.PlaylistCoverUploads.RemoveRange(coverUploads);
            db.Tracks.RemoveRange(entity.Tracks);
            db.Playlists.Remove(entity);

            try
            {
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                removed = true;
            }
            catch
            {
                await transaction.RollbackAsync(ct);
                throw;
            }
            return true;
        }, ct: ct);

        if (!removed)
        {
            return new PlaylistDeleteResult(
                playlistId, string.Empty, 0, 0, 0, 0, Array.Empty<string>())
            {
                Removed = false,
            };
        }

        var deletedPaths = new List<string>();
        var deleted = 0;
        foreach (var file in deleting)
        {
            try
            {
                if (!File.Exists(file.Path)) continue;
                File.Delete(file.Path);
                deleted++;
                deletedPaths.Add(file.Path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete playlist file {Path}", file.Path);
                failed.Add(file.Path);
            }
        }

        var pruned = PruneEmptyFolders(deletedPaths, guard);

        // The local cover cache belongs to the playlist. Remote Jellyfin
        // items and their images are intentionally untouched.
        if (_covers is not null)
        {
            failed.AddRange(await _covers.DeleteFilesAsync(playlistId, ct));
        }
        else
        {
            foreach (var path in plan.CoverFiles)
            {
                try { if (File.Exists(path)) File.Delete(path); }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not delete playlist cover {Path}", path);
                    failed.Add(path);
                }
            }
        }

        if (_archiveCopies is not null && affectedMelodyIds.Count > 0)
            await _archiveCopies.ReconcileCanonicalManagedLinksAsync(affectedMelodyIds, ct);

        _changes.Bump();
        return new PlaylistDeleteResult(
            playlistId, plan.Name, plan.TrackCount, deleted, transferred, pruned, failed)
        {
            Removed = true,
        };
    }

    /// <summary>
    /// Moves one last-copy file to the dependent row. AlreadyOwned means the
    /// row got a usable copy first, so the file is redundant rather than
    /// failed. Failed means no usable copy was moved: the source is missing,
    /// the target row is gone, or the write fails.
    /// </summary>
    private async Task<TransferOutcome> TransferAsync(
        MelodyBridgeDbContext db, PlaylistDeleteFile file, int targetTrackId,
        IReadOnlyDictionary<string, int?> preProbedBitrates, CancellationToken ct)
    {
        try
        {
            return await TransferCoreAsync(db, file, targetTrackId, preProbedBitrates, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not transfer playlist file {Path}", file.Path);
            return TransferOutcome.Failed;
        }
    }

    private async Task<TransferOutcome> TransferCoreAsync(
        MelodyBridgeDbContext db, PlaylistDeleteFile file, int targetTrackId,
        IReadOnlyDictionary<string, int?> preProbedBitrates, CancellationToken ct)
    {
        var target = await db.Tracks.FirstOrDefaultAsync(track => track.Id == targetTrackId, ct);
        if (target is null) return TransferOutcome.Failed;
        if (!File.Exists(file.Path)) return TransferOutcome.Failed;
        // Another pass may have filled the row in the meantime. The kept file
        // then has an owner already, so this one is not the last copy.
        if (!string.IsNullOrWhiteSpace(target.CurrentPath) && File.Exists(target.CurrentPath))
            return TransferOutcome.AlreadyOwned;

        if (file.IsArchive && !string.IsNullOrWhiteSpace(file.CopyProfileId))
        {
            var copy = await db.TrackArchiveCopies.FirstOrDefaultAsync(row =>
                row.TrackId == target.Id && row.ProfileId == file.CopyProfileId, ct);
            if (copy is not null && !string.IsNullOrWhiteSpace(copy.Path) && File.Exists(copy.Path))
                return TransferOutcome.AlreadyOwned;
            if (copy is null)
            {
                copy = new TrackArchiveCopyEntity
                {
                    TrackId = target.Id,
                    ProfileId = file.CopyProfileId,
                };
                db.TrackArchiveCopies.Add(copy);
            }
            copy.Path = file.Path;
            copy.SizeBytes = file.SizeBytes;
            copy.IsHardLink = false;
            copy.Warning = null;
            copy.UpdatedAt = DateTime.UtcNow;
        }
        else if (file.IsArchive)
        {
            // An existing archive is that row's own copy; replacing the
            // path would leave the file on disk untracked.
            if (!string.IsNullOrWhiteSpace(target.ArchivePath)
                && !PlaylistRules.PathEquals(target.ArchivePath, file.Path)
                && File.Exists(target.ArchivePath))
            {
                return TransferOutcome.AlreadyOwned;
            }
            target.ArchivePath = file.Path;
            target.ArchiveSizeBytes = file.SizeBytes;
        }
        else
        {
            var quality = await RequestedQualityAsync(db, target, ct);
            var existingFormat = Path.GetExtension(file.Path).TrimStart('.').ToLowerInvariant();
            var bitrate = preProbedBitrates.TryGetValue(file.Path, out var cachedBitrate)
                ? cachedBitrate
                : Audio.BitrateProbe.MeasureKbps(file.Path);
            var qualityMatches = DedupQuality.Matches(existingFormat, bitrate, quality);
            target.CurrentPath = file.Path;
            target.FileSizeBytes = file.SizeBytes;
            target.IsHardLink = false;
            if (bitrate is > 0) target.Bitrate = bitrate;
            if (existingFormat.Length > 0) target.MediaType = existingFormat;
            if (!qualityMatches)
            {
                // Keep the bytes owned by the dependent row, but do not
                // pretend they satisfy its playlist: pending work and the
                // quality review stay exactly as they were.
                var kept = existingFormat.Length == 0
                    ? "an unknown format"
                    : existingFormat.ToUpperInvariant();
                target.Warning = $"the kept file is {kept} but this playlist wants " +
                    $"{PlaylistRules.DescribeQuality(quality)}; it stays pending for a fresh download";
                return TransferOutcome.Transferred;
            }
        }

        // Only a usable primary completes the dependent row; an archive
        // path alone is not a local library file the sync can publish.
        if (!string.IsNullOrWhiteSpace(target.CurrentPath) && File.Exists(target.CurrentPath))
        {
            target.DownloadStatus = "downloaded";
            target.DownloadError = null;
            target.Warning = null;
        }
        return TransferOutcome.Transferred;
    }

    private async Task<DownloadQuality> RequestedQualityAsync(
        MelodyBridgeDbContext db, TrackEntity target, CancellationToken ct)
    {
        var playlist = target.PlaylistEntityId is { Length: > 0 } playlistId
            ? await db.Playlists.AsNoTracking().FirstOrDefaultAsync(row => row.Id == playlistId, ct)
            : null;
        var preferred = playlist?.PreferredFormat;
        if (string.IsNullOrWhiteSpace(preferred))
            preferred = await _settings.GetAsync("default_quality", "auto", ct);
        return PlaylistRules.ParseQuality(preferred);
    }

    private async Task<PlaylistDeletePlan> BuildPlanAsync(
        MelodyBridgeDbContext db, PlaylistEntity entity, CancellationToken ct,
        PlaylistDeleteOptions? options = null)
    {
        var ownIds = entity.Tracks.Select(track => track.Id).ToHashSet();
        var otherTracks = await db.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntityId != entity.Id)
            .Select(track => new OtherTrack(
                track.Id, track.PlaylistEntityId ?? string.Empty, track.MelodyId, track.Isrc, track.RecordingMbid,
                track.CurrentPath, track.ArchivePath, track.DownloadStatus, track.FileSizeBytes))
            .ToListAsync(ct);
        var allCopies = await db.TrackArchiveCopies.AsNoTracking()
            .Select(copy => new { copy.TrackId, copy.ProfileId, copy.Path })
            .ToListAsync(ct);
        var otherCopies = allCopies
            .Where(copy => !ownIds.Contains(copy.TrackId) && !string.IsNullOrWhiteSpace(copy.Path))
            .Select(copy => new OtherCopy(copy.TrackId, copy.ProfileId, copy.Path!))
            .ToList();
        var ownCopies = allCopies
            .Where(copy => ownIds.Contains(copy.TrackId)
                && !string.IsNullOrWhiteSpace(copy.Path))
            .GroupBy(copy => copy.TrackId)
            .ToDictionary(group => group.Key, group => group.ToList());
        var referencedPaths = otherTracks
            .SelectMany(track => new[] { track.CurrentPath, track.ArchivePath })
            .Concat(otherCopies.Select(copy => copy.Path))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var candidates = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in entity.Tracks.OrderBy(track => track.Position))
        {
            if (ownCopies.TryGetValue(track.Id, out var copies))
            {
                foreach (var copy in copies)
                    AddCandidate(copy.Path, null, isArchive: true, copy.ProfileId, track);
            }
            AddCandidate(track.CurrentPath, track.FileSizeBytes, isArchive: false, null, track);
            AddCandidate(track.ArchivePath, track.ArchiveSizeBytes, isArchive: true, null, track);

            void AddCandidate(string? path, long? storedSize, bool isArchive,
                string? copyProfileId, TrackEntity owner)
            {
                if (string.IsNullOrWhiteSpace(path) || !seen.Add(path)) return;
                long size;
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists) return;
                    size = info.Length;
                }
                catch (Exception)
                {
                    return;
                }
                if (size <= 0 && storedSize is > 0) size = storedSize.Value;

                var exactShared = referencedPaths.Contains(path);
                var linkCount = _hardLinks.LinkCount(path);
                var unreadable = linkCount is null;
                var sharedName = linkCount is > 1;
                candidates.Add(new Candidate(
                    path, size, isArchive, copyProfileId, owner,
                    sharedName, unreadable, exactShared, candidates.Count));
            }
        }

        // Allocate transfer targets after every candidate is known, so an
        // unselected archive cannot claim the dependent row ahead of the
        // primary the user is about to delete. Selected files come first,
        // then primaries before archives, then the source order.
        var assignedTargets = new HashSet<int>();
        var assignments = new Dictionary<int, int?>();
        foreach (var candidate in candidates
                     .Where(candidate => !candidate.ExactShared
                         && !candidate.Unreadable && !candidate.SharedName)
                     .OrderBy(candidate => options is not null && IsSelected(options, candidate) ? 0 : 1)
                     .ThenBy(candidate => candidate.IsArchive ? 1 : 0)
                     .ThenBy(candidate => candidate.Order))
        {
            var targetId = FindDependent(
                otherTracks, otherCopies, candidate, assignedTargets);
            if (targetId is { } id) assignedTargets.Add(id);
            assignments[candidate.Order] = targetId;
        }

        var files = candidates
            .Select(candidate => new PlaylistDeleteFile(
                candidate.Path, candidate.SizeBytes, candidate.IsArchive,
                SharedName: candidate.SharedName,
                Transfer: assignments.TryGetValue(candidate.Order, out var targetId)
                    && targetId is not null,
                Unreadable: candidate.Unreadable,
                ExactShared: candidate.ExactShared,
                TransferTrackId: assignments.GetValueOrDefault(candidate.Order),
                CopyProfileId: candidate.CopyProfileId))
            .ToList();

        var syncJobs = await db.SyncJobs.AsNoTracking()
            .Where(job => job.SourceId == entity.Id)
            .OrderBy(job => job.Name)
            .Select(job => job.Name)
            .ToListAsync(ct);

        var profileIds = files
            .Where(file => file.CopyProfileId is { Length: > 0 })
            .Select(file => file.CopyProfileId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var profileNames = profileIds.Count == 0
            ? new List<string>()
            : await db.ArchiveProfiles.AsNoTracking()
                .Where(profile => profileIds.Contains(profile.Id))
                .OrderBy(profile => profile.Priority)
                .ThenBy(profile => profile.Name)
                .Select(profile => profile.Name)
                .ToListAsync(ct);

        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var downloadFolder = PlaylistRules.ResolvePlaylistFolder(
            entity, musicPath, playlistFolders);

        var coverFiles = _covers is not null
            ? _covers.AllPaths(entity.Id).ToList()
            : (string.IsNullOrWhiteSpace(entity.CoverImagePath)
                ? new List<string>()
                : new List<string> { entity.CoverImagePath });

        return new PlaylistDeletePlan(
            entity.Id, entity.Name, entity.Tracks.Count, downloadFolder,
            files, profileNames, syncJobs, coverFiles);
    }

    private static bool IsSelected(PlaylistDeleteOptions options, Candidate candidate)
        => candidate.IsArchive ? options.DeleteArchiveFiles : options.DeletePrimaryFiles;

    private static int? FindDependent(
        IReadOnlyList<OtherTrack> others, IReadOnlyList<OtherCopy> otherCopies,
        Candidate candidate, HashSet<int> assigned)
    {
        var owner = candidate.Owner;
        var isrc = MelodyIds.NormalizeIsrc(owner.Isrc);
        foreach (var other in others)
        {
            if (assigned.Contains(other.Id)) continue;
            if (other.DownloadStatus == "in_progress") continue;
            if (!string.IsNullOrWhiteSpace(other.CurrentPath) && File.Exists(other.CurrentPath))
                continue;
            if (candidate.IsArchive && !TargetArchiveAvailable(other, candidate, otherCopies))
                continue;
            var same = !string.IsNullOrWhiteSpace(owner.MelodyId)
                       && string.Equals(other.MelodyId, owner.MelodyId,
                           StringComparison.OrdinalIgnoreCase)
                       || isrc.Length > 0
                       && string.Equals(MelodyIds.NormalizeIsrc(other.Isrc), isrc,
                           StringComparison.Ordinal)
                       || !string.IsNullOrWhiteSpace(owner.RecordingMbid)
                       && string.Equals(other.RecordingMbid, owner.RecordingMbid,
                           StringComparison.OrdinalIgnoreCase);
            if (same) return other.Id;
        }
        return null;
    }

    private static bool TargetArchiveAvailable(
        OtherTrack other, Candidate candidate, IReadOnlyList<OtherCopy> otherCopies)
    {
        if (candidate.CopyProfileId is { Length: > 0 } profileId)
        {
            return !otherCopies.Any(copy => copy.TrackId == other.Id
                && string.Equals(copy.ProfileId, profileId, StringComparison.OrdinalIgnoreCase)
                && File.Exists(copy.Path));
        }
        return string.IsNullOrWhiteSpace(other.ArchivePath) || !File.Exists(other.ArchivePath);
    }

    /// <summary>
    /// Roots and folders this delete must never remove: every configured
    /// root, every scan location, and every other playlist's target. The
    /// deleted playlist's own folder is not automatically protected; it is
    /// removed only when it is empty.
    /// </summary>
    private async Task<Guard> ReadGuardAsync(
        MelodyBridgeDbContext db, PlaylistEntity entity, CancellationToken ct)
    {
        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var archivePath = await _settings.GetAsync("archive_path", "", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var profileRoots = await db.ArchiveProfiles.AsNoTracking()
            .Where(profile => profile.RootPath != "")
            .Select(profile => profile.RootPath)
            .ToListAsync(ct);
        var scanLocations = await db.ScanLocations.AsNoTracking()
            .Select(location => location.Path)
            .ToListAsync(ct);
        var otherTargets = await db.Playlists.AsNoTracking()
            .Where(playlist => playlist.Id != entity.Id)
            .ToListAsync(ct);
        var resolvedOwn = PlaylistRules.ResolvePlaylistFolder(
            entity, musicPath, playlistFolders);

        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in new[] { musicPath, archivePath }
                     .Concat(profileRoots)
                     .Concat(scanLocations)
                     .Concat(otherTargets.Select(target => PlaylistRules.ResolvePlaylistFolder(
                         target, musicPath, playlistFolders))))
        {
            if (!string.IsNullOrWhiteSpace(path))
                protectedPaths.Add(PlaylistRules.TrimTrailingSeparators(path));
        }

        return new Guard(
            protectedPaths,
            resolvedOwn,
            profileRoots
                .Append(archivePath)
                .Where(root => !string.IsNullOrWhiteSpace(root))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList());
    }

    private int PruneEmptyFolders(IEnumerable<string> deletedPaths, Guard guard)
    {
        var pruned = 0;
        foreach (var path in deletedPaths)
        {
            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(directory)) continue;
            directory = PlaylistRules.TrimTrailingSeparators(directory);
            var boundary = guard.ArchiveRoots
                .FirstOrDefault(root => PlaylistRules.PathIsUnder(path, new[] { root }))
                ?? guard.PlaylistFolder;
            if (string.IsNullOrWhiteSpace(boundary)) continue;

            while (!string.IsNullOrWhiteSpace(directory)
                   && PlaylistRules.PathIsUnder(directory, new[] { boundary }))
            {
                if (guard.ProtectedPaths.Contains(directory)) break;
                try
                {
                    if (!Directory.Exists(directory)) break;
                    var info = new DirectoryInfo(directory);
                    if (info.LinkTarget is not null) break;
                    if (Directory.EnumerateFileSystemEntries(directory).Any()) break;
                    Directory.Delete(directory, recursive: false);
                    pruned++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not prune empty folder {Path}", directory);
                    break;
                }
                if (PlaylistRules.PathEquals(directory, boundary)) break;
                directory = Path.GetDirectoryName(directory);
            }
        }
        return pruned;
    }

    private enum TransferOutcome
    {
        Transferred,
        AlreadyOwned,
        Failed,
    }

    private sealed record OtherTrack(
        int Id, string PlaylistEntityId, string? MelodyId, string? Isrc, string? RecordingMbid,
        string? CurrentPath, string? ArchivePath, string? DownloadStatus, long? FileSizeBytes);

    private sealed record OtherCopy(int TrackId, string ProfileId, string Path);

    private sealed record Candidate(
        string Path, long SizeBytes, bool IsArchive, string? CopyProfileId, TrackEntity Owner,
        bool SharedName, bool Unreadable, bool ExactShared, int Order);

    private sealed record Guard(
        HashSet<string> ProtectedPaths, string PlaylistFolder, IReadOnlyList<string> ArchiveRoots);
}
