using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Scanning;

/// <summary>
/// Reconciles playlist tracks with files on disk after a restart: a track
/// whose file still exists (at CurrentPath or anywhere under the playlist's
/// TargetDirectory, matched by MELODY_ID tag) goes back to "downloaded"
/// with fresh audio facts. Tracks whose file vanished flip to "pending" so
/// the next download run picks them up again. Downloaded files that sit
/// loose under the playlist's base folder (from before playlists had
/// their own folder) are moved into the playlist's folder, archive copies
/// included; files outside the base folder are left alone.
/// </summary>
public class LibraryReconciler
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly ILogger<LibraryReconciler> _logger;
    private readonly SettingsStore? _settings;
    private readonly TrackLinker? _linker;
    private readonly DataChangeTracker? _changes;
    private readonly ITrackClaimRegistry? _claims;

    public LibraryReconciler(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        ILogger<LibraryReconciler> logger,
        SettingsStore? settings = null,
        TrackLinker? linker = null,
        DataChangeTracker? changes = null,
        ITrackClaimRegistry? claims = null)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _settings = settings;
        _linker = linker;
        _changes = changes;
        _claims = claims;
    }

    /// <summary>Run once at startup or after a live rescan. Returns (relinked, markedPending).</summary>
    public async Task<(int relinked, int lost)> ReconcileAllAsync(CancellationToken ct = default, bool isStartup = true)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        // Only the columns this pass reads. A track row also carries its
        // lyrics and cover url, and a library with tens of thousands of
        // tracks would drag megabytes of text into memory for a pass that
        // never looks at them.
        var playlists = await db.Playlists
            .Select(p => new PlaylistEntity
            {
                Id = p.Id,
                Name = p.Name,
                TargetDirectory = p.TargetDirectory,
                UsePlaylistSubfolder = p.UsePlaylistSubfolder,
                IsSystemDownloads = p.IsSystemDownloads,
                PublishToMediaServer = p.PublishToMediaServer,
                JellyfinSourceArchiveProfileId = p.JellyfinSourceArchiveProfileId,
                ArchiveDirectory = p.ArchiveDirectory,
                ArchiveEnabled = p.ArchiveEnabled,
                ArchiveProfileIds = p.ArchiveProfileIds,
                PreferredFormat = p.PreferredFormat,
                Tracks = p.Tracks.Select(t => new TrackEntity
                {
                    Id = t.Id,
                    MelodyId = t.MelodyId,
                    Title = t.Title,
                    Artist = t.Artist,
                    Album = t.Album,
                    MediaType = t.MediaType,
                    Bitrate = t.Bitrate,
                    SampleRateHz = t.SampleRateHz,
                    FileSizeBytes = t.FileSizeBytes,
                    DurationMs = t.DurationMs,
                    Position = t.Position,
                    Isrc = t.Isrc,
                    RecordingMbid = t.RecordingMbid,
                    CurrentPath = t.CurrentPath,
                    ArchivePath = t.ArchivePath,
                    ArchiveSizeBytes = t.ArchiveSizeBytes,
                    DownloadStatus = t.DownloadStatus,
                    DownloadError = t.DownloadError,
                    Warning = t.Warning,
                    SourcePluginId = t.SourcePluginId,
                    ReviewKind = t.ReviewKind,
                    ReviewText = t.ReviewText,
                    IsHardLink = t.IsHardLink,
                    SpectrumAccepted = t.SpectrumAccepted,
                    AutoUpgradeAttempted = t.AutoUpgradeAttempted,
                    LastSeenAt = t.LastSeenAt,
                    PlaylistEntityId = t.PlaylistEntityId,
                }).ToList(),
            })
            .ToListAsync(ct);

        // A projection is not tracked, so a row this pass changes would
        // never be written. Attach a row when it really changes: only the
        // rows that move enter the change tracker, and the columns the
        // pass does not touch stay as they are in the database.
        void Touch(TrackEntity track)
        {
            if (db.Entry(track).State == EntityState.Detached) db.Attach(track);
        }

        // The relink index needs the same base the folder rules use: a
        // playlist without its own folder lives under the music path, so
        // its files must still be found there by MELODY_ID. Indexing only
        // the raw TargetDirectory made every such row re-download after a
        // manual file move once the page normalized the stored default to
        // null.
        var musicPath = _settings is null
            ? string.Empty
            : await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = _settings is null
            || await _settings.GetBoolAsync("playlist_folders", true, ct);

        // Archive copies never satisfy a track: a playlist whose primary
        // file vanished must not count as downloaded just because the
        // archive mirror is still there. Both the configured archive
        // folders and every remembered archive path stay out of the index.
        var archivePath = _settings is null
            ? string.Empty
            : await _settings.GetAsync("archive_path", "", ct);
        var archiveRoots = playlists
            .Select(p => FirstNonEmpty(p.ArchiveDirectory, archivePath))
            .Append(archivePath)
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Distinct(FileRelocator.PathComparer)
            .ToList();
        archiveRoots.AddRange(await db.ArchiveProfiles.AsNoTracking()
            .Where(profile => profile.RootPath != "")
            .Select(profile => profile.RootPath)
            .ToListAsync(ct));
        var archivePaths = playlists
            .SelectMany(p => p.Tracks)
            .Select(t => t.ArchivePath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
            .ToHashSet(FileRelocator.PathComparer);
        foreach (var copyPath in await db.TrackArchiveCopies.AsNoTracking()
                     .Where(copy => copy.Path != null)
                     .Select(copy => copy.Path!)
                     .ToListAsync(ct))
        {
            archivePaths.Add(copyPath);
        }

        var scanRoots = await db.ScanLocations.AsNoTracking()
            .Where(location => location.Path != "")
            .Select(location => location.Path)
            .ToListAsync(ct);

        var relinked = 0;
        var lost = 0;

        // One index per physical directory, built only when a track in
        // that directory actually needs it. With every remembered file in
        // place, startup no longer walks the library and reads the tag of
        // every audio file; with a missing file, several playlists that
        // share a folder reuse the same scan.
        var directoryIndexes = new Dictionary<string, DirectoryIndex>(
            FileRelocator.PathComparer);

        // The dedup switch and the candidates of a playlist are read once
        // per playlist, not once per track: a query per pending track
        // turned a startup pass over a big library into minutes.
        var dedupEnabled = _settings is null
            || await _settings.GetBoolAsync(PlaylistStore.DedupSettingKey, true, ct);

        foreach (var playlist in playlists)
        {
            var ownFolder = PlaylistRules.ResolvePlaylistFolder(
                playlist, musicPath, playlistFolders);
            var dir = PlaylistRules.ResolveScanLocation(
                playlist, musicPath, playlistFolders);
            if (string.IsNullOrWhiteSpace(dir))
                dir = FirstNonEmpty(playlist.TargetDirectory, musicPath);
            var forbiddenArchives = PlaylistRules.SecondaryArchiveRoots(ownFolder, archiveRoots);
            // Only a pending or upgradeable row can be linked.
            var mayNeedLinking = playlist.Tracks.Any(t =>
                t.MelodyId is not null
                && t.DownloadStatus is null or "pending" or "failed" or "upgradeable");
            var dedupCandidates = _linker is not null && dedupEnabled && mayNeedLinking
                ? await _linker.FindCandidatesAsync(playlist.Tracks, ct)
                : new Dictionary<string, DedupMatch>();

            var preferred = playlist.PreferredFormat;
            if (string.IsNullOrWhiteSpace(preferred) && _settings is not null)
                preferred = await _settings.GetAsync("default_quality", "auto", ct);
            var quality = PlaylistRules.ParseQuality(preferred);
            var isAutoQuality = string.IsNullOrWhiteSpace(preferred)
                || string.Equals(preferred, "auto", StringComparison.OrdinalIgnoreCase);

            foreach (var track in playlist.Tracks)
            {
                // A paused dedup conflict is a pending human decision: no
                // library pass may settle it behind the user's back.
                if (track.DownloadStatus == "needs-review") continue;
                // Cleanup or an active live download owns this row: never rewrite it
                // while the cleanup pass or an in-process worker owns it. Dead
                // startup claims without a live claim still recover normally.
                if (track.DownloadStatus == "deleting") continue;
                if (track.DownloadStatus == "in_progress"
                    && (_claims?.IsLive(track.Id) ?? false))
                {
                    continue;
                }

                // Fast path: the remembered path still exists, unless it
                // points into an archive folder that is NOT this playlist's primary destination.
                if (track.CurrentPath is not null && File.Exists(track.CurrentPath))
                {
                    if (forbiddenArchives.Count > 0 && PlaylistRules.PathIsUnder(track.CurrentPath, forbiddenArchives))
                    {
                        Touch(track);
                        if (string.Equals(track.CurrentPath, track.ArchivePath, StringComparison.OrdinalIgnoreCase))
                        {
                            track.ArchivePath = null;
                            track.ArchiveSizeBytes = null;
                        }
                        track.CurrentPath = null;
                        track.DownloadStatus = "pending";
                        track.Warning = string.IsNullOrEmpty(track.Warning)
                            ? "the file lived in the archive folder; download it again or link another playlist's copy"
                            : track.Warning;
                        lost++;
                        continue;
                    }
                    if (track.DownloadStatus == "upgradeable")
                    {
                        if (isAutoQuality || track.SpectrumAccepted || FileSatisfiesQuality(track.CurrentPath, track, quality))
                        {
                            Touch(track);
                            track.DownloadStatus = "downloaded";
                            track.DownloadError = null;
                            track.AutoUpgradeAttempted = false;
                            PlaylistRules.ClearStaleMissingFileWarning(track);
                            PlaylistRules.ClearStaleLocalQualityWarning(track);
                            relinked++;
                        }
                        else if (track.Warning is not null
                            && (track.Warning.Contains("file missing on disk", StringComparison.OrdinalIgnoreCase)
                                || track.Warning.Contains("the file lived in the archive folder", StringComparison.OrdinalIgnoreCase)))
                        {
                            Touch(track);
                            if (PlaylistRules.ClearStaleMissingFileWarning(track))
                                relinked++;
                        }
                        continue;
                    }
                    if (track.DownloadStatus != "downloaded")
                    {
                        Touch(track);
                        ApplyProbedLocalStatus(track, track.CurrentPath, quality, isAutoQuality, preferred, allowSpectrumAccepted: true);
                        track.DownloadError = null;
                        relinked++;
                    }
                    else if (!string.IsNullOrWhiteSpace(track.Warning)
                        && (track.Warning.Contains("file missing on disk", StringComparison.OrdinalIgnoreCase)
                            || track.Warning.Contains("the file lived in the archive folder", StringComparison.OrdinalIgnoreCase)
                            || track.Warning.StartsWith("Local file is ", StringComparison.Ordinal)
                            || track.Warning.StartsWith("Local file kept after one upgrade attempt", StringComparison.Ordinal)))
                    {
                        Touch(track);
                        var cleared = PlaylistRules.ClearStaleMissingFileWarning(track);
                        if (isAutoQuality || track.SpectrumAccepted || FileSatisfiesQuality(track.CurrentPath, track, quality))
                            cleared |= PlaylistRules.ClearStaleLocalQualityWarning(track);
                        if (cleared) relinked++;
                    }
                    continue;
                }

                // The file found under any configured library or scan folder:
                // this playlist's own folder wins, and another folder's copy
                // is adopted when the file moved on disk.
                var searchRoots = new List<string>();
                if (!string.IsNullOrWhiteSpace(ownFolder) && Directory.Exists(ownFolder))
                    searchRoots.Add(ownFolder);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                    searchRoots.Add(dir);
                if (!string.IsNullOrWhiteSpace(musicPath) && Directory.Exists(musicPath))
                    searchRoots.Add(musicPath);
                foreach (var scanRoot in scanRoots)
                {
                    if (!string.IsNullOrWhiteSpace(scanRoot) && Directory.Exists(scanRoot))
                        searchRoots.Add(scanRoot);
                }

                string? found = null;
                var candidates = new List<string>();
                foreach (var searchRoot in searchRoots.Distinct(FileRelocator.PathComparer))
                {
                    var indexKey = $"{searchRoot}\n{string.Join("|", forbiddenArchives)}";
                    if (!directoryIndexes.TryGetValue(indexKey, out var index))
                    {
                        index = IndexDirectory(searchRoot, forbiddenArchives.ToList());
                        directoryIndexes[indexKey] = index;
                    }
                    CollectCandidates(index, track, candidates);
                }
                if (candidates.Count > 0)
                {
                    found = PickCandidate(
                        candidates.Distinct(FileRelocator.PathComparer).ToList(),
                        ownFolder, archivePaths, quality, isAutoQuality);
                }
                var foundIsOwn = found is not null
                    && ownFolder.Length > 0
                    && FileRelocator.IsUnder(found, ownFolder);

                // Another playlist already holds this track: link its
                // bytes into this playlist's own folder (archive copy
                // included) instead of adopting a foreign path.
                var foreignQualityDiffers = false;
                if (!foundIsOwn
                    && _linker is not null
                    && track.MelodyId is not null
                    && track.DownloadStatus is null or "pending" or "failed" or "upgradeable"
                    && dedupCandidates.TryGetValue(track.MelodyId, out var candidate))
                {
                    Touch(track);
                    var outcome = await _linker.TryLinkAsync(
                        track, db, quality, pauseOnQualityMismatch: false, ct, candidate,
                        resolvedFolder: ownFolder, dedupEnabled: dedupEnabled);
                    if (outcome == TrackLinkOutcome.Linked)
                    {
                        relinked++;
                        continue;
                    }
                    foreignQualityDiffers = outcome is TrackLinkOutcome.QualityMismatch or TrackLinkOutcome.UpgradeNeeded;
                }

                // Slow path: the file found by its MELODY_ID tag under the
                // playlist folder (files move, ids do not). An archive copy
                // is not the track; it stays out.
                if (found is not null && !foreignQualityDiffers)
                {
                    Touch(track);
                    track.CurrentPath = found;
                    track.DownloadError = null;
                    track.LastSeenAt = DateTime.UtcNow;
                    track.ReviewKind = null;
                    track.ReviewText = null;
                    track.SpectrumAccepted = false;
                    ApplyProbedLocalStatus(track, found, quality, isAutoQuality, preferred, allowSpectrumAccepted: false);
                    relinked++;
                    continue;
                }

                // Nothing on disk: schedule a re-download.
                if (track.DownloadStatus is "downloaded" or "upgradeable")
                {
                    Touch(track);
                    track.DownloadStatus = "pending";
                    track.CurrentPath = null;
                    track.Warning = "file missing on disk, will re-download";
                    track.ReviewKind = null;
                    track.ReviewText = null;
                    track.SpectrumAccepted = false;
                    track.SourcePluginId = null;
                    lost++;
                }
            }
        }

        var moved = await RelocateLooseFilesAsync(playlists, Touch, ct);

        if (relinked > 0 || lost > 0 || moved > 0)
        {
            await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);
            _changes?.Bump();
        }

        if (isStartup || relinked > 0 || lost > 0 || moved > 0)
        {
            _logger.LogInformation(
                "{Pass} reconciliation: {Relinked} tracks relinked, {Lost} missing files queued for re-download, {Moved} files moved into their playlist folder",
                isStartup ? "Startup" : "Live rescan", relinked, lost, moved);
        }
        return (relinked, lost);
    }

    /// <summary>
    /// Moves downloaded files that sit loose under a playlist's base folder
    /// (the layout from before playlists had their own folder) into the
    /// playlist's own folder; archive copies follow the same rule under the
    /// archive path. The decision is made once per physical path: a file
    /// several playlists share (the old shared-folder layout) moves once and
    /// every referencing row follows it, and a file that already sits in the
    /// folder of any playlist that references it stays there, so repeated
    /// passes never rename the same file between two playlist folders.
    /// Files outside the base folder, and destinations that already hold a
    /// file, are left alone: nothing is overwritten and nothing the user
    /// organized elsewhere moves. One failed move never stops the pass; its
    /// rows simply keep the old path.
    /// </summary>
    private async Task<int> RelocateLooseFilesAsync(
        List<PlaylistEntity> playlists, Action<TrackEntity> touch, CancellationToken ct)
    {
        if (_settings is null) return 0;

        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var archivePath = await _settings.GetAsync("archive_path", "", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);

        var layout = new Dictionary<string, PlaylistLayout>(StringComparer.Ordinal);
        foreach (var playlist in playlists)
        {
            var selection = PlaylistArchiveSelection.Parse(playlist.ArchiveProfileIds);
            var legacySelected = selection is null
                ? playlist.ArchiveEnabled
                : selection.Contains(PlaylistArchiveSelection.LegacyId, StringComparer.Ordinal);
            var defaultSelected = selection is null
                ? playlist.ArchiveEnabled
                : selection.Contains(PlaylistArchiveSelection.DefaultId, StringComparer.Ordinal);
            var archiveSelected = legacySelected || defaultSelected;
            var legacyArchiveDirectory = legacySelected ? playlist.ArchiveDirectory : null;
            var hasExplicitCustomTarget = !string.IsNullOrWhiteSpace(playlist.TargetDirectory)
                && !PlaylistRules.PathEquals(playlist.TargetDirectory, musicPath);
            layout[playlist.Id] = new PlaylistLayout(
                Base: FirstNonEmpty(playlist.TargetDirectory, musicPath),
                Folder: hasExplicitCustomTarget && !PlaylistRules.HasPlaylistToken(playlist.TargetDirectory)
                    ? PlaylistRules.TrimTrailingSeparators(playlist.TargetDirectory!)
                    : PlaylistRules.ResolvePlaylistFolder(
                        playlist, musicPath, playlistFolders),
                ArchiveBase: archiveSelected
                    ? FirstNonEmpty(legacyArchiveDirectory, archivePath)
                    : string.Empty,
                ArchiveFolder: archiveSelected
                    ? PlaylistRules.ResolveArchiveFolder(
                        legacyArchiveDirectory, archivePath, playlist.Name, playlistFolders)
                    : string.Empty);
        }

        var moved = 0;

        foreach (var (path, refs) in CollectRefs(playlists, track => track.CurrentPath))
        {
            ct.ThrowIfCancellationRequested();
            var owner = PickOwner(path, refs, layout, archive: false);
            if (owner is null) continue;
            if (refs.Any(r => layout[r.PlaylistId].Folder is { Length: > 0 } folder
                              && FileRelocator.IsUnder(path, folder)))
            {
                continue; // already home in the folder of a playlist that owns it
            }

            var destination = Path.Combine(layout[owner.PlaylistId].Folder, Path.GetFileName(path));
            if (!FileRelocator.TryMove(path, destination, _logger)) continue;
            foreach (var (track, _) in refs) { touch(track); track.CurrentPath = destination; }
            moved++;
        }

        foreach (var (path, refs) in CollectRefs(playlists, track => track.ArchivePath))
        {
            ct.ThrowIfCancellationRequested();
            var owner = PickOwner(path, refs, layout, archive: true);
            if (owner is null) continue;
            if (refs.Any(r => layout[r.PlaylistId].ArchiveFolder is { Length: > 0 } folder
                              && FileRelocator.IsUnder(path, folder)))
            {
                continue;
            }

            var destination = Path.Combine(layout[owner.PlaylistId].ArchiveFolder, Path.GetFileName(path));
            if (!FileRelocator.TryMove(path, destination, _logger)) continue;
            foreach (var (track, _) in refs) { touch(track); track.ArchivePath = destination; }
            moved++;
        }

        return moved;
    }

    /// <summary>Every existing file referenced by a track path, grouped by
    /// the exact path, with the playlist each referencing row belongs to.</summary>
    private static Dictionary<string, List<PathRef>> CollectRefs(
        List<PlaylistEntity> playlists, Func<TrackEntity, string?> pathSelector)
    {
        var refs = new Dictionary<string, List<PathRef>>(FileRelocator.PathComparer);
        foreach (var playlist in playlists)
        {
            foreach (var track in playlist.Tracks)
            {
                if (pathSelector(track) is not { Length: > 0 } path || !File.Exists(path)) continue;
                if (!refs.TryGetValue(path, out var list)) refs[path] = list = new List<PathRef>();
                list.Add(new PathRef(track, playlist.Id));
            }
        }
        return refs;
    }

    /// <summary>The playlist whose own folder receives a loose file: the
    /// first referencing playlist (stable id order) that has such a folder
    /// and whose base contains the file. Null when no referencing playlist
    /// wants or owns it, which leaves the file where it is.</summary>
    private static PathRef? PickOwner(
        string path, List<PathRef> refs, Dictionary<string, PlaylistLayout> layout, bool archive)
        => refs
            .Where(r => archive
                ? layout[r.PlaylistId].ArchiveFolder is { Length: > 0 }
                  && FileRelocator.IsUnder(path, layout[r.PlaylistId].ArchiveBase)
                : layout[r.PlaylistId].Folder is { Length: > 0 }
                  && FileRelocator.IsUnder(path, layout[r.PlaylistId].Base))
            .OrderBy(r => r.PlaylistId, StringComparer.Ordinal)
            .FirstOrDefault();

    private static string FirstNonEmpty(string? first, string second)
        => string.IsNullOrWhiteSpace(first) ? second : first;

    private sealed record PathRef(TrackEntity Track, string PlaylistId);

    private readonly record struct PlaylistLayout(
        string Base, string Folder, string ArchiveBase, string ArchiveFolder);

    private sealed record IndexedFile(string Path, AudioFileIdentity Identity);

    private sealed class DirectoryIndex
    {
        public Dictionary<string, List<string>> ByMelody { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> ByIsrc { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> ByMbid { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<IndexedFile> Files { get; } = new();
    }

    private static void CollectCandidates(
        DirectoryIndex index, TrackEntity track, List<string> target)
    {
        if (!string.IsNullOrWhiteSpace(track.MelodyId)
            && index.ByMelody.TryGetValue(track.MelodyId, out var byMelody))
        {
            target.AddRange(byMelody);
            return;
        }

        var isrc = MelodyIds.NormalizeIsrc(track.Isrc);
        if (isrc.Length > 0 && index.ByIsrc.TryGetValue(isrc, out var byIsrc))
            target.AddRange(byIsrc);

        if (!string.IsNullOrWhiteSpace(track.RecordingMbid)
            && index.ByMbid.TryGetValue(track.RecordingMbid, out var byMbid))
        {
            target.AddRange(byMbid);
        }

        if (target.Count > 0 || string.IsNullOrWhiteSpace(track.Artist) || string.IsNullOrWhiteSpace(track.Title))
            return;

        var expectedDuration = track.DurationMs is > 0
            ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
            : (TimeSpan?)null;
        foreach (var file in index.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Identity.Artist) || string.IsNullOrWhiteSpace(file.Identity.Title))
                continue;
            if (FuzzyMatcher.Confidence(track.Artist, track.Title, file.Identity.Artist, file.Identity.Title)
                != MatchConfidence.High)
            {
                continue;
            }
            if (FuzzyMatcher.AddsUnrequestedModifier(track.Title, file.Identity.Title)
                || FuzzyMatcher.DropsRequestedMarker(track.Title, file.Identity.Title))
            {
                continue;
            }
            if (expectedDuration is { } exp && file.Identity.Duration is { } actual
                && Math.Abs((exp - actual).TotalSeconds) > 5.0)
            {
                continue;
            }
            target.Add(file.Path);
        }
    }

    /// <summary>
    /// Audio file index for one tree (MELODY_ID, normalized ISRC, MBID,
    /// and metadata). Files under an archive folder never enter the index.
    /// The per-playlist choice (its own folder first) happens in
    /// <see cref="PickCandidate"/>, so playlists that share a base directory
    /// share this scan.
    /// </summary>
    private static DirectoryIndex IndexDirectory(
        string dir, List<string> excludedRoots)
    {
        var index = new DirectoryIndex();
        var extensions = new[] { ".mp3", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wav", ".webm" };
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                if (!extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    continue;
                if (excludedRoots.Any(root => FileRelocator.IsUnder(file, root)))
                    continue;
                var identity = TaglibHelper.ReadIdentity(file);
                index.Files.Add(new IndexedFile(file, identity));
                if (!string.IsNullOrWhiteSpace(identity.MelodyId))
                {
                    if (!index.ByMelody.TryGetValue(identity.MelodyId, out var files))
                        index.ByMelody[identity.MelodyId] = files = new List<string>();
                    files.Add(file);
                }
                var isrc = MelodyIds.NormalizeIsrc(TaglibHelper.ReadExternalId(file, "ISRC"));
                if (isrc.Length > 0)
                {
                    if (!index.ByIsrc.TryGetValue(isrc, out var files))
                        index.ByIsrc[isrc] = files = new List<string>();
                    files.Add(file);
                }
                var mbid = TaglibHelper.ReadExternalId(file, "MUSICBRAINZ_TRACKID");
                if (!string.IsNullOrWhiteSpace(mbid))
                {
                    if (!index.ByMbid.TryGetValue(mbid, out var files))
                        index.ByMbid[mbid] = files = new List<string>();
                    files.Add(file);
                }
            }
        }
        catch (Exception)
        {
            // Unreadable folder: leave the index partial rather than failing the run.
        }
        return index;
    }

    /// <summary>
    /// The best path for one playlist: its own folder wins over a copy
    /// that merely sits under the shared base root; an archive copy never
    /// counts as the track.
    /// </summary>
    private static string? PickCandidate(
        List<string> candidates, string preferUnder, HashSet<string> archivePaths,
        DownloadQuality quality, bool isAutoQuality)
    {
        var eligible = candidates.Where(c => !archivePaths.Contains(c)).ToList();
        if (eligible.Count == 0) return null;
        if (isAutoQuality)
        {
            return eligible.FirstOrDefault(c => preferUnder.Length > 0 && FileRelocator.IsUnder(c, preferUnder))
                ?? eligible[0];
        }

        // Prefer own-folder files that satisfy quality, then any file satisfying quality, then own-folder fallback.
        string? best = null;
        var bestScore = -1;
        foreach (var candidate in eligible)
        {
            var isOwn = preferUnder.Length > 0 && FileRelocator.IsUnder(candidate, preferUnder);
            var matches = FileSatisfiesQuality(candidate, null, quality);
            var score = (matches ? 2 : 0) + (isOwn ? 1 : 0);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }
        return best;
    }

    private static bool FileSatisfiesQuality(string path, TrackEntity? track, DownloadQuality quality)
    {
        if (quality.Format == AudioFormat.Auto && quality.MinKbps is null && quality.MaxKbps is null)
            return true;
        var (format, kbps, _) = ProbeLocalFacts(path, track);
        return DedupQuality.MeetsOrExceeds(format, kbps, quality);
    }

    private static void ApplyProbedLocalStatus(
        TrackEntity track, string path, DownloadQuality quality, bool isAutoQuality, string? preferredFormat,
        bool allowSpectrumAccepted)
    {
        var (format, kbps, sampleRate) = ProbeLocalFacts(path, track);
        if (!string.IsNullOrWhiteSpace(format)) track.MediaType = format;
        if (kbps is > 0) track.Bitrate = kbps;
        if (sampleRate is > 0) track.SampleRateHz = sampleRate;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists) track.FileSizeBytes = info.Length;
        }
        catch { }

        PlaylistRules.ClearStaleMissingFileWarning(track);
        if (isAutoQuality || (allowSpectrumAccepted && track.SpectrumAccepted) || DedupQuality.MeetsOrExceeds(format, kbps, quality))
        {
            track.DownloadStatus = "downloaded";
            track.AutoUpgradeAttempted = false;
            PlaylistRules.ClearStaleLocalQualityWarning(track);
        }
        else
        {
            track.DownloadStatus = "upgradeable";
            var actualDesc = kbps is > 0 ? $"{format} {kbps} kbps" : format ?? "unknown format";
            track.Warning = $"Local file is {actualDesc}, below requested {QualityPresets.LabelFor(preferredFormat ?? "auto")}.";
        }
    }

    private static (string? Format, int? BitrateKbps, int? SampleRateHz) ProbeLocalFacts(string path, TrackEntity? track)
    {
        var probed = Audio.AudioFactsProbe.Probe(path);
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var format = !string.IsNullOrWhiteSpace(probed.Codec) ? probed.Codec : (ext.Length > 0 ? ext : track?.MediaType);
        var kbps = probed.BitrateKbps;
        if (kbps is null or <= 0)
        {
            try
            {
                using var tf = TagLib.File.Create(path);
                if (tf.Properties?.AudioBitrate > 0) kbps = tf.Properties.AudioBitrate;
            }
            catch { }
        }
        kbps ??= track?.Bitrate;
        var rate = probed.SampleRateHz ?? track?.SampleRateHz;
        return (format, kbps, rate);
    }
}
