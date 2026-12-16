using System.Security.Cryptography;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>Summary of relocating one playlist's files and derived links/jobs.</summary>
public readonly record struct PlaylistFileMoveResult(
    int Moved,
    int CopiedShared,
    int Skipped,
    int Failed,
    int ArchiveMoved,
    int SyncJobsRenamed,
    IReadOnlyList<string> Errors)
{
    public bool AnyChange => Moved > 0 || CopiedShared > 0 || ArchiveMoved > 0 || SyncJobsRenamed > 0;
}

/// <summary>
/// Relocates a single playlist's downloaded files when its destination folder or
/// playlist subfolder name changes, protecting files shared with other playlists
/// (via hardlink or verified copy instead of moving them out from under another
/// playlist), updating managed Jellyfin/archive links and matching SyncJobs.
/// </summary>
public sealed class PlaylistFileMover
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly HardLinkService _hardLinks;
    private readonly ArchiveCopyService _archiveCopies;
    private readonly DataChangeTracker _changes;
    private readonly ILogger<PlaylistFileMover> _logger;

    public PlaylistFileMover(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        HardLinkService hardLinks,
        ArchiveCopyService archiveCopies,
        DataChangeTracker changes,
        ILogger<PlaylistFileMover> logger)
    {
        _dbFactory = dbFactory;
        _hardLinks = hardLinks;
        _archiveCopies = archiveCopies;
        _changes = changes;
        _logger = logger;
    }

    /// <summary>
    /// Counts how many downloaded tracks in <paramref name="playlistId"/> currently
    /// reside on disk inside <paramref name="oldFolder"/>.
    /// </summary>
    public static bool CanMove(string? oldFolder, string? newFolder)
        => FileRelocator.CanMove(oldFolder, newFolder);

    public async Task<int> CountMovableTracksAsync(
        string playlistId, string? oldFolder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId) || string.IsNullOrWhiteSpace(oldFolder))
            return 0;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var paths = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == playlistId
                && (t.DownloadStatus == "downloaded" || t.DownloadStatus == "upgradeable")
                && t.CurrentPath != null)
            .Select(t => t.CurrentPath!)
            .ToListAsync(ct);

        var count = 0;
        foreach (var path in paths)
        {
            if (!FileRelocator.IsUnder(path, oldFolder)) continue;
            if (File.Exists(path)) count++;
        }
        return count;
    }

    /// <summary>
    /// Moves or clones (for shared paths) a playlist's files from
    /// <paramref name="oldFolder"/> to <paramref name="newFolder"/> when
    /// <paramref name="moveFiles"/> is true, refreshes archive/Jellyfin links,
    /// relocates playlist-layout archive subfolders on rename, and renames
    /// matching SyncJobs.
    /// </summary>
    public async Task<PlaylistFileMoveResult> MovePlaylistFilesAsync(
        string playlistId,
        string? oldFolder,
        string? newFolder,
        string? oldName,
        string? newName,
        bool moveFiles,
        CancellationToken ct = default)
    {
        var moved = 0;
        var copiedShared = 0;
        var skipped = 0;
        var failed = 0;
        var archiveMoved = 0;
        var syncJobsRenamed = 0;
        var errors = new List<string>();

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var tracks = await db.Tracks
            .Where(t => t.PlaylistEntityId == playlistId
                && (t.DownloadStatus == "downloaded" || t.DownloadStatus == "upgradeable"))
            .ToListAsync(ct);

        var canRelocatePrimary = moveFiles && FileRelocator.CanMove(oldFolder, newFolder);
        var relocatedTracks = new List<TrackEntity>();

        if (canRelocatePrimary && tracks.Count > 0)
        {
            Directory.CreateDirectory(newFolder!);

            var otherPaths = await SharedPathsAsync(
                db, playlistId, tracks.Select(t => t.Id).ToHashSet(), ct);

            // Track already-moved primary paths within this playlist so duplicate rows
            // inside the same playlist follow the single relocated file.
            var samePlaylistMoved = new Dictionary<string, string>(FileRelocator.PathComparer);

            const int SaveEvery = 20;
            var unsaved = 0;
            var movedSourcePaths = new List<string>();

            try
            {
                foreach (var track in tracks)
                {
                    ct.ThrowIfCancellationRequested();
                    var oldPath = track.CurrentPath;
                    if (string.IsNullOrWhiteSpace(oldPath) || !FileRelocator.IsUnder(oldPath, oldFolder!))
                    {
                        skipped++;
                        continue;
                    }

                    if (samePlaylistMoved.TryGetValue(oldPath, out var existingTarget))
                    {
                        track.CurrentPath = existingTarget;
                        relocatedTracks.Add(track);
                        unsaved++;
                        continue;
                    }

                    try
                    {
                        var relative = Path.GetRelativePath(oldFolder!, oldPath);
                        var candidate = Path.Combine(newFolder!, relative);
                        var destDir = Path.GetDirectoryName(candidate) ?? newFolder!;
                        Directory.CreateDirectory(destDir);

                        var sourceExists = File.Exists(oldPath);
                        var candidateExists = File.Exists(candidate);
                        var isShared = otherPaths.Contains(oldPath);
                        string destination;
                        if (candidateExists && sourceExists && _hardLinks.SameFile(oldPath, candidate))
                        {
                            // An interrupted attempt already put the file at the
                            // destination (a link for a shared file): reuse it
                            // instead of creating a numbered duplicate.
                            destination = candidate;
                            if (isShared)
                            {
                                copiedShared++;
                            }
                            else
                            {
                                File.Delete(oldPath);
                                moved++;
                            }
                        }
                        else if (!sourceExists && candidateExists && TagMatches(track, candidate))
                        {
                            // An interrupted attempt moved the file but its row
                            // update was lost. The tag proves the destination
                            // holds this track, so the retry adopts it.
                            destination = candidate;
                            moved++;
                        }
                        else if (!sourceExists)
                        {
                            skipped++;
                            continue;
                        }
                        else
                        {
                            destination = candidateExists
                                ? FileMove.UniqueTarget(destDir, Path.GetFileName(candidate))
                                : candidate;

                            if (isShared)
                            {
                                // Shared with another playlist: never move out from under them.
                                LinkOrVerifiedCopy(oldPath, destination);
                                copiedShared++;
                            }
                            else
                            {
                                FileMove.MoveVerifiedAcrossDevices(oldPath, destination);
                                moved++;
                            }
                        }

                        samePlaylistMoved[oldPath] = destination;
                        track.CurrentPath = destination;
                        relocatedTracks.Add(track);
                        movedSourcePaths.Add(oldPath);
                        unsaved++;

                        if (unsaved >= SaveEvery)
                        {
                            await db.SaveChangesAsync(ct);
                            unsaved = 0;
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        errors.Add($"{Path.GetFileName(oldPath)}: {ex.Message}");
                        _logger.LogWarning(ex,
                            "Failed to relocate '{OldPath}' for playlist {PlaylistId}", oldPath, playlistId);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Files that already moved must not lose their row update just
                // because the batch save had not come due yet.
                if (unsaved > 0)
                {
                    try
                    {
                        await db.SaveChangesAsync(CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Could not save the moved rows of playlist {PlaylistId} after cancellation",
                            playlistId);
                    }
                }
                PruneEmptyChangedFolders(movedSourcePaths, oldFolder!);
                throw;
            }

            if (unsaved > 0)
                await db.SaveChangesAsync(ct);

            PruneEmptyChangedFolders(movedSourcePaths, oldFolder!);
        }

        // Rename secondary playlist-layout archive subfolders when the playlist is renamed and files move.
        var renamed = !string.IsNullOrWhiteSpace(oldName)
            && !string.IsNullOrWhiteSpace(newName)
            && !string.Equals(oldName.Trim(), newName.Trim(), StringComparison.Ordinal);

        if (renamed)
        {
            if (moveFiles)
            {
                archiveMoved += await RelocatePlaylistArchiveFoldersOnRenameAsync(
                    db, playlistId, oldName!, newName!, tracks, errors, ct);
            }
            syncJobsRenamed += await RenameMatchingSyncJobsAsync(db, playlistId, oldName!, newName!, ct);
        }

        if (relocatedTracks.Count > 0)
        {
            // Refresh secondary archives (including managed Jellyfin hardlinks) for relocated files.
            // One batch pass: the playlist, settings and profiles resolve
            // once, copy rows load in one query, and a track whose refresh
            // fails is skipped inside the batch.
            try
            {
                await _archiveCopies.ArchiveExtraCopiesForTracksAsync(relocatedTracks, db, ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Post-move archive/Jellyfin refresh skipped for playlist {PlaylistId}", playlistId);
            }
        }

        if (moved > 0 || copiedShared > 0 || archiveMoved > 0 || syncJobsRenamed > 0)
            _changes.Bump();

        return new PlaylistFileMoveResult(
            moved, copiedShared, skipped, failed, archiveMoved, syncJobsRenamed, errors);
    }

    private async Task<int> RelocatePlaylistArchiveFoldersOnRenameAsync(
        MelodyBridgeDbContext db,
        string playlistId,
        string oldName,
        string newName,
        List<TrackEntity> tracks,
        List<string> errors,
        CancellationToken ct)
    {
        var oldFolderName = PlaylistRules.FolderNameFor(oldName);
        var newFolderName = PlaylistRules.FolderNameFor(newName);
        if (string.Equals(oldFolderName, newFolderName, StringComparison.Ordinal))
            return 0;

        var defaultArchiveRoot = await db.DownloaderSettings.AsNoTracking()
            .Where(s => s.Key == "archive_path" && s.Value != "")
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);

        var playlistProfileRoots = await db.ArchiveProfiles.AsNoTracking()
            .Where(p => p.RootPath != "" && p.Layout != ArchiveProfileLayouts.Album)
            .Select(p => p.RootPath)
            .ToListAsync(ct);

        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(defaultArchiveRoot))
            roots.Add(defaultArchiveRoot);
        roots.AddRange(playlistProfileRoots);

        var trackIds = tracks.Select(t => t.Id).ToHashSet();
        var copies = await db.TrackArchiveCopies
            .Where(c => trackIds.Contains(c.TrackId) && c.Path != null)
            .ToListAsync(ct);
        var sharedPaths = await SharedPathsAsync(db, playlistId, trackIds, ct);

        var relocatedCount = 0;

        foreach (var root in roots.Distinct(FileRelocator.PathComparer))
        {
            var oldSub = Path.Combine(root, oldFolderName);
            var newSub = Path.Combine(root, newFolderName);
            if (!Directory.Exists(oldSub) || FileRelocator.PathsEqual(oldSub, newSub))
                continue;

            var movedSources = new List<string>();

            foreach (var track in tracks)
            {
                if (track.ArchivePath is { Length: > 0 } ap && FileRelocator.IsUnder(ap, oldSub) && File.Exists(ap))
                {
                    try
                    {
                        Directory.CreateDirectory(newSub);
                        var candidate = Path.Combine(newSub, Path.GetFileName(ap));
                        var target = File.Exists(candidate) && !_hardLinks.SameFile(ap, candidate)
                            ? FileMove.UniqueTarget(newSub, Path.GetFileName(candidate))
                            : candidate;
                        RelocateArchiveFile(ap, target, sharedPaths.Contains(ap));
                        track.ArchivePath = target;
                        movedSources.Add(ap);
                        relocatedCount++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"Archive {Path.GetFileName(ap)}: {ex.Message}");
                    }
                }
            }

            foreach (var copy in copies)
            {
                if (copy.Path is not { Length: > 0 } cp || !FileRelocator.IsUnder(cp, oldSub))
                    continue;
                if (!File.Exists(cp)) continue;
                try
                {
                    var relative = Path.GetRelativePath(oldSub, cp);
                    var candidate = Path.Combine(newSub, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
                    var target = File.Exists(candidate) && !_hardLinks.SameFile(cp, candidate)
                        ? FileMove.UniqueTarget(Path.GetDirectoryName(candidate)!, Path.GetFileName(candidate))
                        : candidate;
                    RelocateArchiveFile(cp, target, sharedPaths.Contains(cp));
                    copy.Path = target;
                    copy.UpdatedAt = DateTime.UtcNow;
                    movedSources.Add(cp);
                    relocatedCount++;
                }
                catch (Exception ex)
                {
                    errors.Add($"Archive {Path.GetFileName(cp)}: {ex.Message}");
                }
            }

            PruneEmptyChangedFolders(movedSources, oldSub);
        }

        if (relocatedCount > 0)
            await db.SaveChangesAsync(ct);
        return relocatedCount;
    }

    private static async Task<int> RenameMatchingSyncJobsAsync(
        MelodyBridgeDbContext db, string playlistId, string oldName, string newName, CancellationToken ct)
    {
        var jobs = await db.SyncJobs
            .Where(j => j.SourceId == playlistId)
            .ToListAsync(ct);

        var updated = 0;
        var trimmedOld = oldName.Trim();
        var trimmedNew = newName.Trim();
        foreach (var job in jobs)
        {
            if (string.Equals(job.Name, trimmedOld, StringComparison.Ordinal))
            {
                job.Name = trimmedNew;
                updated++;
            }
            else if (job.Name.StartsWith(trimmedOld + " -> ", StringComparison.Ordinal))
            {
                job.Name = trimmedNew + job.Name[trimmedOld.Length..];
                updated++;
            }
        }
        if (updated > 0)
            await db.SaveChangesAsync(ct);
        return updated;
    }

    private void LinkOrVerifiedCopy(string existingSource, string destination)
    {
        try
        {
            _hardLinks.Create(destination, existingSource);
            return;
        }
        catch (IOException)
        {
            // Cross-device link falls through to verified copy.
        }
        catch (PlatformNotSupportedException)
        {
            // Falls through to verified copy.
        }

        var temp = destination + $".mb-copy-{Guid.NewGuid():N}";
        try
        {
            File.Copy(existingSource, temp, overwrite: false);
            var srcInfo = new FileInfo(existingSource);
            var tmpInfo = new FileInfo(temp);
            if (srcInfo.Length != tmpInfo.Length
                || !HashFile(existingSource).AsSpan().SequenceEqual(HashFile(temp)))
            {
                throw new IOException($"Verified copy mismatch copying '{existingSource}' to '{destination}'.");
            }
            File.Move(temp, destination);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
            throw;
        }
    }

    private static byte[] HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }

    /// <summary>
    /// Every path another playlist still references: primary paths, legacy
    /// archive paths and named archive copies. A file found here must never
    /// be moved out from under the row that references it.
    /// </summary>
    private static async Task<HashSet<string>> SharedPathsAsync(
        MelodyBridgeDbContext db, string playlistId, IReadOnlyCollection<int> ownTrackIds,
        CancellationToken ct)
    {
        var paths = new HashSet<string>(FileRelocator.PathComparer);
        var others = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId != playlistId)
            .Select(t => new { t.CurrentPath, t.ArchivePath })
            .ToListAsync(ct);
        foreach (var other in others)
        {
            if (!string.IsNullOrWhiteSpace(other.CurrentPath)) paths.Add(other.CurrentPath);
            if (!string.IsNullOrWhiteSpace(other.ArchivePath)) paths.Add(other.ArchivePath);
        }

        var copies = await db.TrackArchiveCopies.AsNoTracking()
            .Where(c => c.Path != null)
            .Select(c => new { c.TrackId, c.Path })
            .ToListAsync(ct);
        foreach (var copy in copies)
        {
            if (ownTrackIds.Contains(copy.TrackId)) continue;
            if (!string.IsNullOrWhiteSpace(copy.Path)) paths.Add(copy.Path!);
        }
        return paths;
    }

    private static bool TagMatches(TrackEntity track, string candidate)
    {
        if (string.IsNullOrWhiteSpace(track.MelodyId)) return false;
        var tag = TaglibHelper.ReadMelodyId(candidate);
        return string.Equals(tag, track.MelodyId, StringComparison.Ordinal);
    }

    /// <summary>Moves one archive file to its renamed home, or links it there
    /// when another row still references the source path.</summary>
    private void RelocateArchiveFile(string source, string target, bool isShared)
    {
        if (FileRelocator.PathsEqual(source, target)) return;
        if (_hardLinks.SameFile(source, target))
        {
            // The destination already names the same bytes. An unshared move
            // still owes the old folder its cleanup; a shared one keeps it.
            if (!isShared) File.Delete(source);
            return;
        }
        if (isShared)
            LinkOrVerifiedCopy(source, target);
        else
            FileMove.MoveVerifiedAcrossDevices(source, target);
    }

    /// <summary>
    /// Prunes the folders the given moved files came from, bottom up, up to
    /// and including the stop folder. Only ancestors of a moved file are
    /// touched: an unrelated empty folder under the old folder stays put,
    /// and a folder that still holds files stops the climb.
    /// </summary>
    private static void PruneEmptyChangedFolders(IEnumerable<string> changedFiles, string stopFolder)
    {
        foreach (var file in changedFiles.Distinct(FileRelocator.PathComparer))
            PruneEmptyAncestors(file, stopFolder);
    }

    private static void PruneEmptyAncestors(string filePath, string stopFolder)
    {
        var stop = PlaylistRules.TrimTrailingSeparators(Path.GetFullPath(stopFolder));
        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        while (!string.IsNullOrEmpty(dir))
        {
            if (!FileRelocator.PathsEqual(dir, stop) && !FileRelocator.IsUnder(dir, stop))
                return;
            try
            {
                Directory.Delete(dir, recursive: false);
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
            if (FileRelocator.PathsEqual(dir, stop)) return;
            dir = Path.GetDirectoryName(dir);
        }
    }
}
