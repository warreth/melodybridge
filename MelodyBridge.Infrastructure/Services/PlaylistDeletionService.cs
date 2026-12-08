using MelodyBridge.Core;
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
    IReadOnlyList<string> SyncJobNames)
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

    public PlaylistDeletionService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        IHardLinkService hardLinks,
        DataChangeTracker? changes = null,
        ILogger? logger = null)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _hardLinks = hardLinks;
        _changes = changes ?? new DataChangeTracker();
        _logger = logger ?? NullLogger.Instance;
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
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var entity = await db.Playlists
            .Include(playlist => playlist.Tracks)
            .FirstOrDefaultAsync(playlist => playlist.Id == playlistId, ct);
        if (entity is null || entity.IsSystem)
        {
            return new PlaylistDeleteResult(
                playlistId, string.Empty, 0, 0, 0, 0, Array.Empty<string>())
            {
                Removed = false,
            };
        }

        var plan = await BuildPlanAsync(db, entity, ct);
        var failed = new List<string>();
        var transferred = 0;
        var deleting = new List<PlaylistDeleteFile>();
        foreach (var file in plan.Files)
        {
            if (file.IsArchive ? !options.DeleteArchiveFiles : !options.DeletePrimaryFiles)
                continue;
            if (file.ExactShared || file.Unreadable) continue;
            if (file.Transfer && file.TransferTrackId is { } targetId)
            {
                if (await TransferAsync(db, file, targetId, ct)) transferred++;
                else failed.Add(file.Path);
                continue;
            }
            deleting.Add(file);
        }

        // A file that changes state between the plan and this write is kept,
        // never deleted on a stale decision. The transfer helper re-reads
        // its target row inside the transaction for the same reason.
        var ownTrackIds = entity.Tracks.Select(track => track.Id).ToList();
        var copies = await db.TrackArchiveCopies
            .Where(copy => ownTrackIds.Contains(copy.TrackId))
            .ToListAsync(ct);
        var claims = await db.PlaylistTrackSources
            .Where(claim => ownTrackIds.Contains(claim.TrackId))
            .ToListAsync(ct);
        db.TrackArchiveCopies.RemoveRange(copies);
        db.PlaylistTrackSources.RemoveRange(claims);
        db.Tracks.RemoveRange(entity.Tracks);
        db.Playlists.Remove(entity);

        var guard = await ReadGuardAsync(db, entity, ct);
        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch
        {
            await transaction.RollbackAsync(ct);
            throw;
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

        _changes.Bump();
        return new PlaylistDeleteResult(
            playlistId, plan.Name, plan.TrackCount, deleted, transferred, pruned, failed)
        {
            Removed = true,
        };
    }

    private async Task<bool> TransferAsync(
        MelodyBridgeDbContext db, PlaylistDeleteFile file, int targetTrackId, CancellationToken ct)
    {
        var target = await db.Tracks.FirstOrDefaultAsync(track => track.Id == targetTrackId, ct);
        if (target is null) return false;
        if (!File.Exists(file.Path)) return false;
        // Another pass may have filled the row in the meantime. The kept file
        // then has an owner already, so this one is not the last copy.
        if (!string.IsNullOrWhiteSpace(target.CurrentPath) && File.Exists(target.CurrentPath))
            return false;

        if (file.IsArchive && !string.IsNullOrWhiteSpace(file.CopyProfileId))
        {
            var copy = await db.TrackArchiveCopies.FirstOrDefaultAsync(row =>
                row.TrackId == target.Id && row.ProfileId == file.CopyProfileId, ct);
            if (copy is not null && !string.IsNullOrWhiteSpace(copy.Path) && File.Exists(copy.Path))
                return false;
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
            target.ArchivePath = file.Path;
            target.ArchiveSizeBytes = file.SizeBytes;
        }
        else
        {
            target.CurrentPath = file.Path;
            target.FileSizeBytes = file.SizeBytes;
            target.IsHardLink = false;
        }
        target.DownloadStatus = "downloaded";
        target.DownloadError = null;
        target.Warning = null;
        return true;
    }

    private async Task<PlaylistDeletePlan> BuildPlanAsync(
        MelodyBridgeDbContext db, PlaylistEntity entity, CancellationToken ct)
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
            .Select(copy => new OtherCopy(copy.TrackId, copy.Path!))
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

        var files = new List<PlaylistDeleteFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assignedTargets = new HashSet<int>();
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
                int? targetId = null;
                if (!exactShared && !unreadable && !sharedName)
                {
                    targetId = FindDependent(otherTracks, owner, assignedTargets);
                    if (targetId is { } id) assignedTargets.Add(id);
                }

                files.Add(new PlaylistDeleteFile(
                    path, size, isArchive,
                    SharedName: sharedName,
                    Transfer: targetId is not null,
                    Unreadable: unreadable,
                    ExactShared: exactShared,
                    TransferTrackId: targetId,
                    CopyProfileId: copyProfileId));
            }
        }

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
            entity.TargetDirectory, musicPath, entity.Name, playlistFolders);

        return new PlaylistDeletePlan(
            entity.Id, entity.Name, entity.Tracks.Count, downloadFolder,
            files, profileNames, syncJobs);
    }

    private static int? FindDependent(
        IReadOnlyList<OtherTrack> others, TrackEntity owner, HashSet<int> assigned)
    {
        var isrc = MelodyIds.NormalizeIsrc(owner.Isrc);
        foreach (var other in others)
        {
            if (assigned.Contains(other.Id)) continue;
            if (other.DownloadStatus == "in_progress") continue;
            if (!string.IsNullOrWhiteSpace(other.CurrentPath) && File.Exists(other.CurrentPath))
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
            .Select(playlist => new { playlist.TargetDirectory, playlist.Name })
            .ToListAsync(ct);
        var resolvedOwn = PlaylistRules.ResolvePlaylistFolder(
            entity.TargetDirectory, musicPath, entity.Name, playlistFolders);

        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in new[] { musicPath, archivePath }
                     .Concat(profileRoots)
                     .Concat(scanLocations)
                     .Concat(otherTargets.Select(target => PlaylistRules.ResolvePlaylistFolder(
                         target.TargetDirectory, musicPath, target.Name, playlistFolders))))
        {
            if (!string.IsNullOrWhiteSpace(path)) protectedPaths.Add(path);
        }

        return new Guard(
            protectedPaths,
            PlaylistRules.ResolvePlaylistFolder(
                entity.TargetDirectory, musicPath, entity.Name, playlistFolders),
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

    private sealed record OtherTrack(
        int Id, string PlaylistEntityId, string? MelodyId, string? Isrc, string? RecordingMbid,
        string? CurrentPath, string? ArchivePath, string? DownloadStatus, long? FileSizeBytes);

    private sealed record OtherCopy(int TrackId, string Path);

    private sealed record Guard(
        HashSet<string> ProtectedPaths, string PlaylistFolder, IReadOnlyList<string> ArchiveRoots);
}
