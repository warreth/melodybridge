using System.Security.Cryptography;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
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
                && t.DownloadStatus == "downloaded"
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
                && t.DownloadStatus == "downloaded")
            .ToListAsync(ct);

        var canRelocatePrimary = moveFiles && FileRelocator.CanMove(oldFolder, newFolder);
        var relocatedTracks = new List<TrackEntity>();

        if (canRelocatePrimary && tracks.Count > 0)
        {
            Directory.CreateDirectory(newFolder!);

            var otherPaths = (await db.Tracks.AsNoTracking()
                    .Where(t => t.PlaylistEntityId != playlistId && t.CurrentPath != null)
                    .Select(t => t.CurrentPath!)
                    .ToListAsync(ct))
                .ToHashSet(FileRelocator.PathComparer);

            // Track already-moved primary paths within this playlist so duplicate rows
            // inside the same playlist follow the single relocated file.
            var samePlaylistMoved = new Dictionary<string, string>(FileRelocator.PathComparer);

            const int SaveEvery = 20;
            var unsaved = 0;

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

                if (!File.Exists(oldPath))
                {
                    skipped++;
                    continue;
                }

                try
                {
                    var relative = Path.GetRelativePath(oldFolder!, oldPath);
                    var candidate = Path.Combine(newFolder!, relative);
                    var destDir = Path.GetDirectoryName(candidate) ?? newFolder!;
                    Directory.CreateDirectory(destDir);
                    var destination = File.Exists(candidate)
                        ? FileMove.UniqueTarget(destDir, Path.GetFileName(candidate))
                        : candidate;

                    if (otherPaths.Contains(oldPath))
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

                    samePlaylistMoved[oldPath] = destination;
                    track.CurrentPath = destination;
                    relocatedTracks.Add(track);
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

            if (unsaved > 0)
                await db.SaveChangesAsync(ct);

            CleanupEmptyFolders(oldFolder!);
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
            foreach (var track in relocatedTracks)
            {
                try
                {
                    await _archiveCopies.ArchiveExtraCopiesDetailedAsync(track, db, ct: ct);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex,
                        "Post-move archive/Jellyfin refresh skipped for track {TrackId}", track.Id);
                }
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

        var relocatedCount = 0;

        foreach (var root in roots.Distinct(FileRelocator.PathComparer))
        {
            var oldSub = Path.Combine(root, oldFolderName);
            var newSub = Path.Combine(root, newFolderName);
            if (!Directory.Exists(oldSub) || FileRelocator.PathsEqual(oldSub, newSub))
                continue;

            foreach (var track in tracks)
            {
                if (track.ArchivePath is { Length: > 0 } ap && FileRelocator.IsUnder(ap, oldSub) && File.Exists(ap))
                {
                    try
                    {
                        var target = FileMove.UniqueTarget(newSub, Path.GetFileName(ap));
                        FileMove.MoveVerifiedAcrossDevices(ap, target);
                        track.ArchivePath = target;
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
                    var target = File.Exists(candidate)
                        ? FileMove.UniqueTarget(Path.GetDirectoryName(candidate)!, Path.GetFileName(candidate))
                        : candidate;
                    FileMove.MoveVerifiedAcrossDevices(cp, target);
                    copy.Path = target;
                    copy.UpdatedAt = DateTime.UtcNow;
                    relocatedCount++;
                }
                catch (Exception ex)
                {
                    errors.Add($"Archive {Path.GetFileName(cp)}: {ex.Message}");
                }
            }

            CleanupEmptyFolders(oldSub);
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

    private void CleanupEmptyFolders(string root)
    {
        if (!Directory.Exists(root)) return;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                .OrderByDescending(p => p.Length))
            {
                try { Directory.Delete(dir, recursive: false); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (!Directory.EnumerateFileSystemEntries(root).Any())
            {
                try { Directory.Delete(root, recursive: false); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not clean up empty directory {Root}", root);
        }
    }
}
