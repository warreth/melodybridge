using System.Diagnostics;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Writes and repairs the named extra archive copies. The original single
/// archive (Tracks.ArchivePath) is still owned by TrackLinker; this service
/// adds one copy per enabled profile and keeps those rows true when files
/// move or disappear. A failed profile copy is a warning, never a failed
/// download.
/// </summary>
public sealed class ArchiveCopyService
{
    private const string WarningPrefix = "archive copy failed";
    private const string UnverifiedPrefix = "archive copy unverified";
    private static readonly HardLinkService HardLinks = new();

    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SettingsStore _settings;
    private readonly ILogger<ArchiveCopyService> _logger;
    private readonly DownloadThrottle? _throttle;
    private readonly DataChangeTracker? _changes;

    public ArchiveCopyService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        ILogger<ArchiveCopyService> logger,
        DownloadThrottle? throttle = null,
        DataChangeTracker? changes = null)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _logger = logger;
        _throttle = throttle;
        _changes = changes;
    }

    /// <summary>Effective archive source id for a managed Jellyfin profile and
    /// playlist: a playlist override wins over the connection default;
    /// <see cref="SyncSourceVariants.Primary"/> forces the playlist's own files.</summary>
    public static string? EffectiveSourceProfileId(ArchiveProfileEntity profile, PlaylistEntity? playlist)
    {
        var raw = playlist?.JellyfinSourceArchiveProfileId?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            if (playlist is { IsSystemDownloads: true })
                return null;
            raw = profile.SourceProfileId?.Trim();
        }
        if (string.IsNullOrWhiteSpace(raw)
            || string.Equals(raw, SyncSourceVariants.Primary, StringComparison.Ordinal))
        {
            return null;
        }
        return raw;
    }

    public sealed record BackfillProgress(
        int Total, int Done, int Failed, string? Current, bool Running, string? Message,
        TimeSpan? Eta = null);

    /// <summary>Whether the profile applied and whether a file on disk was created, replaced, or deleted.</summary>
    public readonly record struct ArchiveCopyResult(bool Applied, bool FileSystemChanged);

    /// <summary>
    /// Ensures every selected profile has a copy for this track. The rows
    /// are saved before the per-track lock is released, so a concurrent
    /// writer sees them; the caller can still save its own changes in the
    /// same context. Returns false when the playlist does not use the
    /// requested profile, so a one-profile backfill can tell "not selected"
    /// from "written".
    /// </summary>
    public async Task<bool> ArchiveExtraCopiesAsync(
        TrackEntity track, MelodyBridgeDbContext db,
        string? onlyProfileId = null, CancellationToken ct = default)
        => (await ArchiveExtraCopiesDetailedAsync(track, db, onlyProfileId, ct)).Applied;

    /// <summary>
    /// Same as <see cref="ArchiveExtraCopiesAsync"/>, additionally reporting whether
    /// any file or hardlink on disk was actually written or removed.
    /// </summary>
    public Task<ArchiveCopyResult> ArchiveExtraCopiesDetailedAsync(
        TrackEntity track, MelodyBridgeDbContext db,
        string? onlyProfileId = null, CancellationToken ct = default)
        => ArchiveExtraCopiesCoreAsync(track, db, onlyProfileId, reconcileManaged: true, ct);

    /// <summary>
    /// The sequential-pass form of <see cref="ArchiveExtraCopiesAsync"/>:
    /// every track sees the same playlist, settings and enabled-profile
    /// resolution, loaded once, and every track's existing copy rows are
    /// loaded in one query. Per-track work is unchanged (row locks and
    /// the saves under them stay), and the managed-link reconcile runs
    /// once at the end over every touched recording instead of once per
    /// track. A track whose refresh throws is logged and skipped, the
    /// same isolation the per-track callers applied. Callers own the
    /// context and save it as they did before.
    /// </summary>
    public async Task ArchiveExtraCopiesForTracksAsync(
        IReadOnlyList<TrackEntity> tracks, MelodyBridgeDbContext db,
        CancellationToken ct = default)
    {
        if (tracks.Count == 0) return;
        var pass = new ArchivePassContext();
        var trackIds = tracks.Select(track => track.Id).Distinct().ToList();
        foreach (var trackId in trackIds)
            pass.CopyRowsByTrack[trackId] = [];
        var copyRows = await db.TrackArchiveCopies
            .Where(copy => trackIds.Contains(copy.TrackId))
            .ToListAsync(ct);
        foreach (var copy in copyRows)
            pass.CopyRowsByTrack[copy.TrackId].Add(copy);

        var melodyIds = new List<string>();
        var seenMelodyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await ArchiveExtraCopiesCoreAsync(
                    track, db, onlyProfileId: null, reconcileManaged: false, ct, pass);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Archive copies refresh skipped for track {TrackId}", track.Id);
            }

            if (!string.IsNullOrWhiteSpace(track.MelodyId)
                && seenMelodyIds.Add(track.MelodyId))
            {
                melodyIds.Add(track.MelodyId);
            }
        }

        if (melodyIds.Count > 0)
        {
            try
            {
                await ReconcileCanonicalManagedLinksCoreAsync(db, melodyIds, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Managed archive link reconcile skipped after batch refresh");
            }
        }
    }

    /// <summary>What one sequential pass resolved once: the playlist and
    /// settings facts per playlist id, the enabled profiles, and the
    /// existing copy rows by track. Only the batch entry point fills it;
    /// single-track calls resolve per call as before.</summary>
    private sealed class ArchivePassContext
    {
        public Dictionary<string, PlaylistResolution> Playlists { get; } = new(StringComparer.Ordinal);
        public List<ArchiveProfileEntity>? EnabledProfiles { get; set; }
        public Dictionary<int, List<TrackArchiveCopyEntity>> CopyRowsByTrack { get; } = new();
    }

    private sealed record PlaylistResolution(
        PlaylistEntity? Playlist,
        bool PlaylistFolders,
        string MusicPath,
        string DownloadFolder,
        IReadOnlyList<string>? Selection,
        bool ArchivesOff,
        bool PublishEnabled);

    private async Task<ArchiveCopyResult> ArchiveExtraCopiesCoreAsync(
        TrackEntity track, MelodyBridgeDbContext db,
        string? onlyProfileId, bool reconcileManaged, CancellationToken ct,
        ArchivePassContext? pass = null)
    {
        PlaylistEntity? playlist;
        bool playlistFolders;
        string downloadFolder;
        IReadOnlyList<string>? selection;
        bool archivesOff;
        bool publishEnabled;
        List<ArchiveProfileEntity> profiles;
        HashSet<string> skippedSelfProfileIds;
        if (pass is not null)
        {
            // Batch pass: onlyProfileId is always null here (only the
            // batch entry point sets a pass), so the per-call profile
            // probes do not apply. Playlist, settings and profiles come
            // from the pass resolution, loaded once per pass.
            var resolution = await ResolvePlaylistForPassAsync(
                pass, db, track.PlaylistEntityId, ct);
            playlist = resolution.Playlist;
            playlistFolders = resolution.PlaylistFolders;
            downloadFolder = resolution.DownloadFolder;
            selection = resolution.Selection;
            archivesOff = resolution.ArchivesOff;
            publishEnabled = resolution.PublishEnabled;
            pass.EnabledProfiles ??= await LoadEnabledProfilesAsync(db, ct);
            var enabledForPlaylist = FilterEnabledForPlaylist(pass.EnabledProfiles, playlist);
            (profiles, skippedSelfProfileIds) = SelectProfilesForTrack(
                enabledForPlaylist, playlist, selection, archivesOff, publishEnabled,
                onlyProfileId: null, track, downloadFolder, playlistFolders);
        }
        else
        {
            playlist = track.PlaylistEntityId is { Length: > 0 } playlistId
                ? await db.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == playlistId, ct)
                : null;
            playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
            var musicPath = await _settings.GetAsync("music_path", "/music", ct);
            downloadFolder = PlaylistRules.ResolvePlaylistFolder(
                playlist, musicPath, playlistFolders);
            selection = PlaylistArchiveSelection.Parse(playlist?.ArchiveProfileIds);
            archivesOff = selection is null && playlist is { ArchiveEnabled: false };
            publishEnabled = playlist?.PublishToMediaServer ?? true;
            if (archivesOff && onlyProfileId is not null)
            {
                var alwaysInclude = await db.ArchiveProfiles.AsNoTracking()
                    .AnyAsync(profile => profile.Id == onlyProfileId
                        && profile.AlwaysInclude, ct);
                if (!alwaysInclude) return new ArchiveCopyResult(false, false);
            }

            if (onlyProfileId is not null
                && selection is not null
                && !selection.Contains(onlyProfileId, StringComparer.Ordinal))
            {
                var alwaysInclude = await db.ArchiveProfiles.AsNoTracking()
                    .AnyAsync(profile => profile.Id == onlyProfileId && profile.AlwaysInclude, ct);
                if (!alwaysInclude) return new ArchiveCopyResult(false, false);
            }

            var enabledProfiles = FilterEnabledForPlaylist(
                await LoadEnabledProfilesAsync(db, ct), playlist, onlyProfileId);
            (profiles, skippedSelfProfileIds) = SelectProfilesForTrack(
                enabledProfiles, playlist, selection, archivesOff, publishEnabled,
                onlyProfileId, track, downloadFolder, playlistFolders);
        }

        var sourceProfileIds = profiles
            .Select(profile => EffectiveSourceProfileId(profile, playlist))
            .Where(id => !string.IsNullOrWhiteSpace(id)
                && !string.Equals(id, SyncSourceVariants.DefaultArchive,
                    StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var sourcePaths = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (sourceProfileIds.Count > 0)
        {
            var sourceRows = await db.TrackArchiveCopies.AsNoTracking()
                .Where(copy => copy.TrackId == track.Id
                    && sourceProfileIds.Contains(copy.ProfileId))
                .Select(copy => new { copy.ProfileId, copy.Path })
                .ToListAsync(ct);
            foreach (var sourceRow in sourceRows)
                sourcePaths[sourceRow.ProfileId] = sourceRow.Path;
        }

        // A batch pass preloaded every track's rows in one query; the
        // list is the tracked rows for this track, mutated in place by
        // the stale-row and ensure-row steps below exactly as the
        // per-track query result was.
        List<TrackArchiveCopyEntity> existingRows;
        if (pass is not null
            && pass.CopyRowsByTrack.TryGetValue(track.Id, out var preloadedRows))
        {
            existingRows = preloadedRows;
        }
        else
        {
            existingRows = await db.TrackArchiveCopies
                .Where(copy => copy.TrackId == track.Id)
                .ToListAsync(ct);
        }

        // An explicit playlist selection owns the profile rows. Drop rows
        // for profiles that are no longer selected, but keep their files:
        // changing the configuration must not delete a library. The same
        // applies when the playlist turned archive copies off, except for
        // the always-included managed Jellyfin library.
        if ((selection is not null || archivesOff || !publishEnabled) && onlyProfileId is null)
        {
            var allowed = profiles.Select(profile => profile.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var stale = existingRows
                .Where(row => !allowed.Contains(row.ProfileId)
                    && !skippedSelfProfileIds.Contains(row.ProfileId))
                .ToList();
            if (stale.Count > 0)
            {
                await ClearWarningsForProfilesAsync(
                    db, track, stale.Select(row => row.ProfileId), ct);
                db.TrackArchiveCopies.RemoveRange(stale);
                existingRows.RemoveAll(row => !allowed.Contains(row.ProfileId)
                    && !skippedSelfProfileIds.Contains(row.ProfileId));
            }
        }

        if (profiles.Count == 0)
        {
            if (skippedSelfProfileIds.Count > 0) return new ArchiveCopyResult(false, false);
            var stale = onlyProfileId is null
                ? existingRows
                : existingRows.Where(row => string.Equals(
                    row.ProfileId, onlyProfileId, StringComparison.OrdinalIgnoreCase)).ToList();
            await ClearWarningsForProfilesAsync(
                db, track, stale.Select(row => row.ProfileId), ct);
            db.TrackArchiveCopies.RemoveRange(stale);
            // Nothing to persist when no rows were dropped and this call
            // left no other pending change: an unconditional save here
            // costs one commit per track in batch passes over playlists
            // without any profile. Dropped rows and pending changes
            // (the selection branch above, cleared warnings on a tracked
            // row) still save.
            if (stale.Count > 0 || db.ChangeTracker.HasChanges())
                await SaveWithRetryAsync(db, ct);
            return new ArchiveCopyResult(true, false);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanup = new List<(ArchiveProfileEntity Profile, string PreviousPath, string SourcePath, string NewPath)>();
        var fileSystemChanged = false;
        foreach (var profile in profiles)
        {
            ct.ThrowIfCancellationRequested();
            // One row per track and profile. This lock serializes the
            // row creation and save for every branch, including the
            // error branches that have no target path.
            using var rowLock = await PathLockTable.Shared.AcquireAsync(
                RowKey(track.Id, profile.Id), foldCase: false, ct);
            var folder = PlaylistRules.ResolveProfileFolder(
                profile.RootPath, profile.Layout, playlist?.Name, playlistFolders,
                track.AlbumArtist, track.Artist, track.Album);
            if (folder.Length == 0)
            {
                var failed = await EnsureRowAsync(db, existingRows, track, profile, ct);
                Fail(failed, track, profile, "the archive folder is empty");
                await SaveWithRetryAsync(db, ct);
                continue;
            }

            var effectiveSourceId = EffectiveSourceProfileId(profile, playlist);
            var sourcePath = ResolveSourcePath(track, profile, effectiveSourceId, sourcePaths);
            if (profile.AlwaysInclude && profile.ManagedBy is not null
                && (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)))
            {
                if (!string.IsNullOrWhiteSpace(effectiveSourceId)
                    && !string.IsNullOrWhiteSpace(track.MelodyId))
                {
                    sourcePath = await FindSiblingSourcePathAsync(
                        db, track, effectiveSourceId, ct) ?? sourcePath;
                }
                if ((string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                    && !string.IsNullOrWhiteSpace(effectiveSourceId))
                {
                    // Avoid leaking a lossless (.flac) file into a lossy archive-backed
                    // managed Jellyfin library when the playlist's own folder overlaps
                    // the source archive root; only fall back to track.CurrentPath if
                    // it already matches the source profile format (or no format mismatch).
                    var sourceFormat = await ResolveExpectedFormatAsync(db, effectiveSourceId, ct);
                    var trackFormat = FormatOf(track);
                    var formatCompatible = string.IsNullOrWhiteSpace(sourceFormat)
                        || string.Equals(sourceFormat, "auto", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(sourceFormat, trackFormat, StringComparison.OrdinalIgnoreCase)
                        || (!DedupQuality.IsLosslessFormat(trackFormat) && !DedupQuality.IsLosslessFormat(sourceFormat));
                    var canFallbackToPrimary = skippedSelfProfileIds.Contains(effectiveSourceId)
                        || playlist is { IsSystemDownloads: true }
                        || (string.Equals(effectiveSourceId, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal)
                            && !string.IsNullOrWhiteSpace(downloadFolder));
                    if (canFallbackToPrimary && formatCompatible)
                    {
                        sourcePath = track.CurrentPath;
                    }
                    else if (!formatCompatible && !string.IsNullOrWhiteSpace(track.CurrentPath) && File.Exists(track.CurrentPath))
                    {
                        var targetFormat = sourceFormat!;
                        var targetFolder = folder;
                        var transcoded = ArchiveCopier.Copy(
                            track.CurrentPath, targetFolder, targetFormat,
                            melodyId: track.MelodyId,
                            title: track.Title, artist: track.Artist, album: track.Album,
                            trackNumber: (uint?)(track.Position + 1),
                            expectedDuration: track.DurationMs is > 0
                                ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
                                : null,
                            albumArtist: track.AlbumArtist,
                            lyrics: track.Lyrics,
                            isrc: track.Isrc,
                            recordingMbid: track.RecordingMbid);
                        if (transcoded.Ok && !string.IsNullOrWhiteSpace(transcoded.ArchivePath))
                        {
                            sourcePath = transcoded.ArchivePath;
                            fileSystemChanged = true;
                        }
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(sourcePath)
                && !string.IsNullOrWhiteSpace(effectiveSourceId)
                && !string.Equals(effectiveSourceId, SyncSourceVariants.DefaultArchive,
                    StringComparison.Ordinal))
            {
                // The source profile may have been written earlier in this
                // same pass, after the initial lookup.
                sourcePath = await db.TrackArchiveCopies.AsNoTracking()
                    .Where(copy => copy.TrackId == track.Id
                        && copy.ProfileId == effectiveSourceId)
                    .Select(copy => copy.Path)
                    .FirstOrDefaultAsync(ct);
            }
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                if (string.IsNullOrWhiteSpace(effectiveSourceId)) continue;
                var failed = await EnsureRowAsync(db, existingRows, track, profile, ct);
                Fail(failed, track, profile,
                    "the selected source archive copy is missing");
                await SaveWithRetryAsync(db, ct);
                continue;
            }

            var preferred = ArchiveCopier.EffectiveTargetPath(sourcePath, folder, profile.Format);
            if (!seen.Add(preferred))
            {
                var failed = await EnsureRowAsync(db, existingRows, track, profile, ct);
                Fail(failed, track, profile, "another profile already writes this file");
                await SaveWithRetryAsync(db, ct);
                continue;
            }

            // One writer per name, shared with the legacy archive path and
            // the download workers. The name decision, the copy, the row
            // update and the row save must see each other.
            using var targetLock = await PathLockTable.Shared.AcquireAsync(preferred, ct);

            // The row is created under the row lock: a concurrent writer
            // for the same track and profile finds it instead of adding a
            // second row that the unique index would reject.
            var row = await EnsureRowAsync(db, existingRows, track, profile, ct);
            var previousPath = row.Path;
            var sourceId = NormalizeSourceId(effectiveSourceId);
            var sourceChanged = !string.Equals(
                row.SourceProfileId, sourceId, StringComparison.Ordinal);
            var isSourceSwitch = sourceChanged
                && previousPath is { Length: > 0 };

            var rowChanged = true;
            if (row.Path is { Length: > 0 } current
                && PlaylistRules.PathEquals(current, preferred)
                && !isSourceSwitch
                && string.IsNullOrEmpty(row.Warning)
                && File.Exists(current)
                && new FileInfo(current).Length > 0)
            {
                var size = new FileInfo(current).Length;
                var isHardLink = HardLinks.SameFile(sourcePath, current);
                var hadTrackWarning = !string.IsNullOrWhiteSpace(track.Warning);
                rowChanged = row.SizeBytes != size
                    || row.IsHardLink != isHardLink
                    || !string.Equals(row.SourceProfileId, sourceId, StringComparison.Ordinal)
                    || row.Warning != null;
                if (rowChanged)
                {
                    row.SizeBytes = size;
                    row.IsHardLink = isHardLink;
                    row.SourceProfileId = sourceId;
                    row.Warning = null;
                    row.UpdatedAt = DateTime.UtcNow;
                }
                if (hadTrackWarning)
                    ClearWarning(track, profile.Name);
            }
            else
            {
                // The same name may already belong to another song in a
                // flat archive folder. This song then takes the next
                // numbered variant instead of reporting the same failure
                // on every pass.
                var resolution = await TrackFileNamePolicy.ResolveArchiveAsync(
                    db, track, preferred, HardLinks, ct);
                if (resolution is null)
                {
                    Fail(row, track, profile,
                        "no free archive name; the folder holds too many songs with this name");
                }
                else
                {
                    var target = resolution.Path;
                    var adopted = false;
                    // The same song already wrote this file (a duplicate
                    // playlist row, a hardlink twin or another platform's
                    // copy). Adopt it instead of transcoding the same
                    // bytes again, but check it first: a row with a
                    // warning is not adopted, and an unverified file
                    // stays unverified on the adopting row too.
                    if (string.IsNullOrEmpty(row.Warning) && File.Exists(target)
                        && !isSourceSwitch)
                    {
                        var existingId = TaglibHelper.ReadMelodyId(target);
                        if (!string.IsNullOrEmpty(existingId)
                            && (string.Equals(existingId, track.MelodyId, StringComparison.Ordinal)
                                || await TrackFileNamePolicy.IsSameSongCopyAsync(
                                    db, track, existingId, HardLinks, ct)))
                        {
                            var integrity = VerifyCopy(sourcePath, target);
                            if (integrity.Ok)
                            {
                                Adopt(row, track, profile, target, null,
                                    HardLinks.SameFile(sourcePath, target), effectiveSourceId);
                                adopted = true;
                            }
                            else if (integrity.ToolMissing || integrity.ToolFailed)
                            {
                                Adopt(row, track, profile, target,
                                    $"could not verify the archive copy: {integrity.Reason}",
                                    HardLinks.SameFile(sourcePath, target), effectiveSourceId);
                                adopted = true;
                            }
                            // A real defect falls through to a rebuild.
                        }
                    }

                    // A profile that asks for hardlinks (a Jellyfin library)
                    // uses the primary's bytes directly when it can; a
                    // cross-device target falls through to the normal copy.
                    if (!adopted
                        && profile.HardLink
                        && ArchiveCopier.NormalizeFormat(profile.Format) == "auto"
                        && TryHardLinkArchive(sourcePath, target, out var createdNewLink))
                    {
                        Adopt(row, track, profile, target, null, true, effectiveSourceId);
                        adopted = true;
                        fileSystemChanged |= createdNewLink;
                    }

                    if (!adopted)
                    {
                        var crossDiskDenied = false;
                        if (profile.ManagedBy is not null
                            && profile.HardLink
                            && ArchiveCopier.NormalizeFormat(profile.Format) == "auto"
                            && !HardLinks.SameFileSystem(sourcePath, folder)
                            && !await IsCrossDiskCopyAllowedAsync(profile, playlist, ct))
                        {
                            crossDiskDenied = true;
                        }

                        if (crossDiskDenied)
                        {
                            Fail(row, track, profile,
                                "different disk than managed Jellyfin library; allow cross-disk copies on this playlist or point Jellyfin directly at its folder");
                            await SaveWithRetryAsync(db, ct);
                            continue;
                        }

                        if (isSourceSwitch
                            && PlaylistRules.PathEquals(target, previousPath)
                            && File.Exists(target)
                            && !CanReplaceOldTarget(target, sourcePath, track))
                        {
                            Fail(row, track, profile,
                                "source change skipped: the old managed file is protected (last link or current source); keep or relocate it, then run Build missing");
                            await SaveWithRetryAsync(db, ct);
                            continue;
                        }

                        var result = ArchiveCopier.Copy(
                            sourcePath, folder, profile.Format,
                            melodyId: track.MelodyId,
                            title: track.Title, artist: track.Artist, album: track.Album,
                            trackNumber: (uint?)(track.Position + 1),
                            expectedDuration: track.DurationMs is > 0
                                ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
                                : null,
                            targetPath: target,
                            albumArtist: track.AlbumArtist,
                            lyrics: track.Lyrics,
                            isrc: track.Isrc,
                            recordingMbid: track.RecordingMbid);

                        if (result.Ok)
                        {
                            fileSystemChanged = true;
                            row.Path = result.ArchivePath;
                            row.IsHardLink = false;
                            row.SourceProfileId = NormalizeSourceId(effectiveSourceId);
                            row.SizeBytes = new FileInfo(result.ArchivePath).Length;
                            row.UpdatedAt = DateTime.UtcNow;
                            if (result.Unverified)
                            {
                                row.Warning = result.Reason ?? "could not verify the copy";
                                WarnUnverified(track, profile.Name, row.Warning);
                            }
                            else
                            {
                                row.Warning = null;
                                ClearWarning(track, profile.Name);
                            }
                        }
                        else
                        {
                            // Keep an earlier copy that is still on disk;
                            // otherwise the row points nowhere and the next
                            // attempt starts clean.
                            var previous = new[] { result.ArchivePath, row.Path }
                                .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path)
                                    && File.Exists(path)
                                    && !PlaylistRules.PathEquals(path, sourcePath)
                                    && !PlaylistRules.PathEquals(path, track.CurrentPath));
                            row.Path = previous;
                            row.IsHardLink = previous is not null
                                && HardLinks.SameFile(sourcePath, previous);
                            row.SizeBytes = previous is null ? 0 : new FileInfo(previous).Length;
                            Fail(row, track, profile, result.Reason ?? "unknown error");
                        }
                    }
                }
            }

            // Saved under the row lock, so the next writer sees the row
            // instead of creating a duplicate.
            if (rowChanged || db.ChangeTracker.HasChanges())
                await SaveWithRetryAsync(db, ct);

            if (profile.ManagedBy is not null
                && row.Path is { Length: > 0 } newPath
                && previousPath is { Length: > 0 }
                && !PlaylistRules.PathEquals(newPath, previousPath)
                && string.IsNullOrEmpty(row.Warning)
                && File.Exists(newPath))
            {
                cleanup.Add((profile, previousPath, sourcePath, newPath));
            }
        }

        if (db.ChangeTracker.HasChanges())
            await SaveWithRetryAsync(db, ct);
        foreach (var item in cleanup)
        {
            using var oldLock = await PathLockTable.Shared.AcquireAsync(
                item.PreviousPath, ct);
            if (await CleanupManagedPreviousAsync(
                db, track, item.Profile, item.PreviousPath, item.SourcePath,
                item.NewPath, ct))
            {
                fileSystemChanged = true;
            }
        }
        if (reconcileManaged && track.MelodyId is { Length: > 0 } melodyId)
        {
            if (await ReconcileCanonicalManagedLinksCoreAsync(db, [melodyId], ct))
                fileSystemChanged = true;
        }
        return new ArchiveCopyResult(true, fileSystemChanged);
    }

    /// <summary>The playlist fact set one batch pass reuses per playlist:
    /// the playlist row, the two settings reads and everything derived
    /// from them. Settings changes mid-pass apply from the next pass, as
    /// they do for the other per-pass caches.</summary>
    private async Task<PlaylistResolution> ResolvePlaylistForPassAsync(
        ArchivePassContext pass, MelodyBridgeDbContext db,
        string? playlistId, CancellationToken ct)
    {
        var key = playlistId ?? string.Empty;
        if (pass.Playlists.TryGetValue(key, out var cached)) return cached;

        var playlist = playlistId is { Length: > 0 }
            ? await db.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == playlistId, ct)
            : null;

        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var selection = PlaylistArchiveSelection.Parse(playlist?.ArchiveProfileIds);
        var resolution = new PlaylistResolution(
            playlist,
            playlistFolders,
            musicPath,
            PlaylistRules.ResolvePlaylistFolder(playlist, musicPath, playlistFolders),
            selection,
            selection is null && playlist is { ArchiveEnabled: false },
            playlist?.PublishToMediaServer ?? true);
        pass.Playlists[key] = resolution;
        return resolution;
    }

    private static async Task<List<ArchiveProfileEntity>> LoadEnabledProfilesAsync(
        MelodyBridgeDbContext db, CancellationToken ct)
        => await db.ArchiveProfiles.AsNoTracking()
            .Where(profile => profile.Enabled)
            .OrderBy(profile => profile.Priority)
            .ThenBy(profile => profile.Name)
            .ToListAsync(ct);

    /// <summary>The enabled profiles one playlist may use. Downloads only
    /// ever publishes to its chosen managed library, so its list narrows
    /// to that owner; every other playlist sees the full enabled list.</summary>
    private static List<ArchiveProfileEntity> FilterEnabledForPlaylist(
        List<ArchiveProfileEntity> enabledProfiles, PlaylistEntity? playlist, string? onlyProfileId = null)
    {
        if (playlist is not { IsSystemDownloads: true }) return enabledProfiles;
        if (!playlist.PublishToMediaServer && onlyProfileId is null)
            return new List<ArchiveProfileEntity>();
        var wantedOwner = playlist.DownloadsManagedConnectionId is { Length: > 0 } connectionId
            ? "jellyfin:" + connectionId
            : null;
        return enabledProfiles
            .Where(profile =>
                (wantedOwner is not null
                    && string.Equals(profile.ManagedBy, wantedOwner, StringComparison.Ordinal))
                || (wantedOwner is null
                    && onlyProfileId is not null
                    && string.Equals(profile.Id, onlyProfileId, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>One track's profile list: the selection, publish and
    /// archive-off filters, source-profile additions, the self-folder
    /// exclusion and the source-first ordering. Extracted unchanged from
    /// the per-track path so single calls and batch passes select the
    /// same profiles in the same order.</summary>
    private static (List<ArchiveProfileEntity> Profiles, HashSet<string> SkippedSelfProfileIds)
        SelectProfilesForTrack(
            List<ArchiveProfileEntity> enabledProfiles, PlaylistEntity? playlist,
            IReadOnlyList<string>? selection, bool archivesOff, bool publishEnabled,
            string? onlyProfileId, TrackEntity track, string downloadFolder,
            bool playlistFolders)
    {
        var profiles = onlyProfileId is null
            ? enabledProfiles.ToList()
            : enabledProfiles.Where(profile => profile.Id == onlyProfileId).ToList();
        if (selection is not null)
            profiles = profiles
                .Where(profile => profile.AlwaysInclude
                    || selection.Contains(profile.Id, StringComparer.Ordinal))
                .ToList();
        else if (archivesOff)
            profiles = profiles.Where(profile => profile.AlwaysInclude).ToList();

        if (!publishEnabled && onlyProfileId is null)
        {
            profiles = profiles
                .Where(profile => !profile.AlwaysInclude && profile.ManagedBy is null)
                .ToList();
        }

        var sourceIds = profiles
            .Select(profile => EffectiveSourceProfileId(profile, playlist))
            .Where(id => !string.IsNullOrWhiteSpace(id)
                && !string.Equals(id, SyncSourceVariants.DefaultArchive,
                    StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Where(id => profiles.All(profile =>
                !string.Equals(profile.Id, id, StringComparison.Ordinal)))
            .ToList();
        foreach (var sourceId in sourceIds)
        {
            var source = enabledProfiles.FirstOrDefault(profile =>
                string.Equals(profile.Id, sourceId, StringComparison.Ordinal));
            if (source is not null) profiles.Add(source);
        }

        var skippedSelfProfileIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        profiles = profiles
            .Where(profile =>
            {
                var folder = PlaylistRules.ResolveProfileFolder(
                    profile.RootPath, profile.Layout, playlist?.Name, playlistFolders,
                    track.AlbumArtist, track.Artist, track.Album);
                var isSelf = !string.IsNullOrWhiteSpace(downloadFolder)
                    && ((!string.IsNullOrWhiteSpace(profile.RootPath)
                            && PlaylistRules.PathIsUnder(downloadFolder, new[] { profile.RootPath }))
                        || (!string.IsNullOrWhiteSpace(folder)
                            && PlaylistRules.PathIsUnder(folder, new[] { downloadFolder })));
                if (isSelf)
                {
                    skippedSelfProfileIds.Add(profile.Id);
                    return false;
                }
                if (profile.AlwaysInclude && profile.ManagedBy is not null && folder.Length == 0)
                    return false;
                return true;
            })
            .ToList();

        // A source archive must be written before the profile that links
        // from it, regardless of the order the user created them in.
        profiles = profiles
            .OrderBy(profile => string.IsNullOrWhiteSpace(profile.SourceProfileId) ? 0 : 1)
            .ThenBy(profile => profile.Priority)
            .ThenBy(profile => profile.Name)
            .ToList();
        return (profiles, skippedSelfProfileIds);
    }

    /// <summary>
    /// Ensures each active managed media server library holds at most one
    /// canonical link/copy per recording (<c>MelodyId</c>), choosing the
    /// highest-quality surviving published track and restoring the best
    /// surviving lower-quality copy if a higher-quality file was removed.
    /// </summary>
    public async Task<bool> ReconcileCanonicalManagedLinksAsync(
        IEnumerable<string> melodyIds, CancellationToken ct = default)
    {
        var ids = melodyIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0) return false;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var changed = await ReconcileCanonicalManagedLinksCoreAsync(db, ids, ct);
        if (changed) _changes?.Bump();
        return changed;
    }

    private async Task<bool> ReconcileCanonicalManagedLinksCoreAsync(
        MelodyBridgeDbContext db, IReadOnlyList<string> melodyIds, CancellationToken ct)
    {
        var ids = melodyIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0) return false;

        var managedProfiles = await db.ArchiveProfiles.AsNoTracking()
            .Where(profile => profile.Enabled && profile.ManagedBy != null && profile.RootPath != "")
            .OrderBy(profile => profile.Priority)
            .ThenBy(profile => profile.Name)
            .ToListAsync(ct);
        if (managedProfiles.Count == 0) return false;

        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var changed = false;

        foreach (var melodyId in ids)
        {
            ct.ThrowIfCancellationRequested();

            var tracks = await db.Tracks
                .Where(t => t.MelodyId == melodyId)
                .ToListAsync(ct);
            if (tracks.Count == 0) continue;

            var playlistIds = tracks
                .Where(t => !string.IsNullOrWhiteSpace(t.PlaylistEntityId))
                .Select(t => t.PlaylistEntityId!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var playlists = playlistIds.Count == 0
                ? new Dictionary<string, PlaylistEntity>(StringComparer.Ordinal)
                : await db.Playlists.AsNoTracking()
                    .Where(p => playlistIds.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id, StringComparer.Ordinal, ct);

            var trackIds = tracks.Select(t => t.Id).ToList();
            var managedIds = managedProfiles.Select(p => p.Id).ToList();

            foreach (var profile in managedProfiles)
            {
                var defaultSourceProfileId = profile.SourceProfileId?.Trim();
                var namedSourceProfileIds = tracks
                    .Select(t =>
                    {
                        playlists.TryGetValue(t.PlaylistEntityId ?? string.Empty, out var pl);
                        return EffectiveSourceProfileId(profile, pl);
                    })
                    .Where(id => !string.IsNullOrWhiteSpace(id)
                        && !string.Equals(id, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var namedSourceReadyByTrackAndProfile = new HashSet<(int TrackId, string ProfileId)>();
                if (namedSourceProfileIds.Count > 0)
                {
                    var sourceRows = await db.TrackArchiveCopies.AsNoTracking()
                        .Where(copy => trackIds.Contains(copy.TrackId)
                            && namedSourceProfileIds.Contains(copy.ProfileId)
                            && copy.Path != null
                            && (copy.Warning == null || copy.Warning == ""))
                        .Select(copy => new { copy.TrackId, copy.ProfileId, copy.Path })
                        .ToListAsync(ct);
                    foreach (var sourceRow in sourceRows)
                    {
                        if (!string.IsNullOrWhiteSpace(sourceRow.Path) && File.Exists(sourceRow.Path))
                            namedSourceReadyByTrackAndProfile.Add((sourceRow.TrackId, sourceRow.ProfileId));
                    }
                }
                var expectedFormatsByProfile = new Dictionary<string, string?>(StringComparer.Ordinal);
                var distinctSourceIds = tracks
                    .Select(t =>
                    {
                        playlists.TryGetValue(t.PlaylistEntityId ?? string.Empty, out var pl);
                        return EffectiveSourceProfileId(profile, pl);
                    })
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                foreach (var sid in distinctSourceIds)
                    expectedFormatsByProfile[sid] = await ResolveExpectedFormatAsync(db, sid, ct);

                bool HasConfiguredSource(TrackEntity candidate, PlaylistEntity? candidatePlaylist)
                {
                    var effId = EffectiveSourceProfileId(profile, candidatePlaylist);
                    if (string.IsNullOrWhiteSpace(effId))
                        return true;
                    if (string.Equals(effId, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
                        return !string.IsNullOrWhiteSpace(candidate.ArchivePath) && File.Exists(candidate.ArchivePath);
                    return namedSourceReadyByTrackAndProfile.Contains((candidate.Id, effId));
                }

                bool MatchesTargetFormat(TrackEntity candidate, PlaylistEntity? candidatePlaylist)
                {
                    var effId = EffectiveSourceProfileId(profile, candidatePlaylist);
                    if (string.IsNullOrWhiteSpace(effId)
                        || !expectedFormatsByProfile.TryGetValue(effId, out var expectedFmt)
                        || string.IsNullOrWhiteSpace(expectedFmt))
                        return false;
                    if (string.Equals(expectedFmt, "auto", StringComparison.OrdinalIgnoreCase))
                        return false;
                    return string.Equals(FormatOf(candidate), expectedFmt, StringComparison.OrdinalIgnoreCase);
                }

                var eligible = tracks
                    .Where(track => (track.DownloadStatus == "downloaded" || track.DownloadStatus == "upgradeable")
                        && !string.IsNullOrWhiteSpace(track.CurrentPath)
                        && File.Exists(track.CurrentPath))
                    .Select(track =>
                    {
                        playlists.TryGetValue(track.PlaylistEntityId ?? string.Empty, out var playlist);
                        return (Track: track, Playlist: playlist);
                    })
                    .Where(item => IsEligibleForManagedProfile(
                        item.Playlist, profile, musicPath, playlistFolders))
                    .OrderByDescending(item => HasConfiguredSource(item.Track, item.Playlist))
                    .ThenByDescending(item => MatchesTargetFormat(item.Track, item.Playlist))
                    .ThenByDescending(item => DedupQuality.QualityRank(
                        FormatOf(item.Track), item.Track.Bitrate))
                    .ThenByDescending(item => item.Track.IsHardLink == false)
                    .ThenByDescending(item => item.Track.LastSeenAt ?? DateTime.MinValue)
                    .ToList();

                var existingCopies = await db.TrackArchiveCopies
                    .Where(copy => trackIds.Contains(copy.TrackId)
                        && copy.ProfileId == profile.Id)
                    .ToListAsync(ct);

                var winnerItem = eligible.FirstOrDefault();
                var winner = winnerItem.Track;
                if (winner is null)
                {
                    // No eligible published playlist still holds this recording:
                    // drop stale managed rows and remove redundant hardlinks
                    // (never removing or detaching the sole remaining copy on disk).
                    if (existingCopies.Count > 0)
                    {
                        var tracksById = tracks.ToDictionary(t => t.Id);
                        var rowsChanged = false;
                        foreach (var stale in existingCopies.ToList())
                        {
                            var oldPath = stale.Path;
                            if (string.IsNullOrWhiteSpace(oldPath) || !File.Exists(oldPath))
                            {
                                db.TrackArchiveCopies.Remove(stale);
                                rowsChanged = true;
                                continue;
                            }
                            if (HardLinks.LinkCount(oldPath) is not > 1)
                            {
                                // Keep the row pointing at the last copy on disk so we never orphan it.
                                continue;
                            }
                            db.TrackArchiveCopies.Remove(stale);
                            rowsChanged = true;
                            string? fullOld;
                            string? fullRoot;
                            try
                            {
                                fullOld = Path.GetFullPath(oldPath);
                                fullRoot = Path.GetFullPath(profile.RootPath);
                            }
                            catch { continue; }
                            if (!IsUnder(fullOld, fullRoot)) continue;
                            if (tracksById.TryGetValue(stale.TrackId, out var ownerTrack)
                                && (PlaylistRules.PathEquals(oldPath, ownerTrack.CurrentPath)
                                    || PlaylistRules.PathEquals(oldPath, ownerTrack.ArchivePath)))
                            {
                                continue;
                            }
                            if (await OwnedElsewhereAsync(db, stale.TrackId, oldPath, ct)) continue;
                            using var oldLock = await PathLockTable.Shared.AcquireAsync(oldPath, ct);
                            try
                            {
                                File.Delete(oldPath);
                                changed = true;
                                PruneManagedEmptyParents(oldPath, profile.RootPath);
                                _logger.LogInformation(
                                    "Managed library removed orphaned link {OldPath} (no published playlist includes this recording)",
                                    oldPath);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex,
                                    "Could not remove orphaned managed library link {Path}", oldPath);
                            }
                        }
                        if (rowsChanged) await SaveWithRetryAsync(db, ct);
                    }
                    continue;
                }

                var winnerCopy = existingCopies.FirstOrDefault(copy => copy.TrackId == winner.Id);
                var expectedSourceId = NormalizeSourceId(EffectiveSourceProfileId(profile, winnerItem.Playlist));
                var winnerSourcePath = await ResolveManagedSourceForWinnerAsync(
                    db, winner, winnerItem.Playlist, profile, ct);
                string? expectedWinnerPath = null;
                if (!string.IsNullOrWhiteSpace(winnerSourcePath) && File.Exists(winnerSourcePath))
                {
                    playlists.TryGetValue(winner.PlaylistEntityId ?? string.Empty, out var winnerPlaylist);
                    var winnerFolder = PlaylistRules.ResolveProfileFolder(
                        profile.RootPath, profile.Layout, winnerPlaylist?.Name, playlistFolders,
                        winner.AlbumArtist, winner.Artist, winner.Album);
                    if (winnerFolder.Length > 0)
                        expectedWinnerPath = ArchiveCopier.EffectiveTargetPath(
                            winnerSourcePath, winnerFolder, profile.Format);
                }
                var winnerReady = winnerCopy is not null
                    && !string.IsNullOrWhiteSpace(winnerCopy.Path)
                    && string.IsNullOrEmpty(winnerCopy.Warning)
                    && string.Equals(winnerCopy.SourceProfileId, expectedSourceId, StringComparison.Ordinal)
                    && (expectedWinnerPath is null
                        || string.Equals(
                            Path.GetExtension(winnerCopy.Path),
                            Path.GetExtension(expectedWinnerPath),
                            StringComparison.OrdinalIgnoreCase))
                    && File.Exists(winnerCopy.Path)
                    && new FileInfo(winnerCopy.Path).Length > 0;

                if (!winnerReady)
                {
                    var result = await ArchiveExtraCopiesCoreAsync(
                        winner, db, onlyProfileId: profile.Id, reconcileManaged: false, ct);
                    changed |= result.FileSystemChanged;

                    winnerCopy = await db.TrackArchiveCopies
                        .FirstOrDefaultAsync(copy => copy.TrackId == winner.Id
                            && copy.ProfileId == profile.Id, ct);
                }

                var winnerPath = winnerCopy?.Path;
                if (string.IsNullOrWhiteSpace(winnerPath)
                    || !string.IsNullOrEmpty(winnerCopy?.Warning)
                    || !File.Exists(winnerPath))
                {
                    continue;
                }

                var staleCopies = existingCopies
                    .Where(copy => copy.TrackId != winner.Id
                        && !PlaylistRules.PathEquals(copy.Path, winnerPath))
                    .ToList();
                if (staleCopies.Count > 0)
                {
                    foreach (var stale in staleCopies)
                    {
                        db.TrackArchiveCopies.Remove(stale);
                    }
                    await SaveWithRetryAsync(db, ct);

                    var tracksById = tracks.ToDictionary(t => t.Id);
                    foreach (var stale in staleCopies)
                    {
                        var oldPath = stale.Path;
                        if (string.IsNullOrWhiteSpace(oldPath)
                            || PlaylistRules.PathEquals(oldPath, winnerPath)
                            || !File.Exists(oldPath))
                        {
                            continue;
                        }

                        string? fullOld = null;
                        string? fullRoot = null;
                        try
                        {
                            fullOld = Path.GetFullPath(oldPath);
                            fullRoot = Path.GetFullPath(profile.RootPath);
                        }
                        catch
                        {
                            continue;
                        }
                        if (!IsUnder(fullOld, fullRoot)) continue;

                        if (tracksById.TryGetValue(stale.TrackId, out var ownerTrack)
                            && (PlaylistRules.PathEquals(oldPath, ownerTrack.CurrentPath)
                                || PlaylistRules.PathEquals(oldPath, ownerTrack.ArchivePath)))
                        {
                            continue;
                        }

                        if (await OwnedElsewhereAsync(db, stale.TrackId, oldPath, ct))
                            continue;
                        if (HardLinks.LinkCount(oldPath) is not > 1)
                            continue;

                        using var oldLock = await PathLockTable.Shared.AcquireAsync(oldPath, ct);
                        try
                        {
                            File.Delete(oldPath);
                            changed = true;
                            PruneManagedEmptyParents(oldPath, profile.RootPath);
                            _logger.LogInformation(
                                "Canonical managed library removed lower-quality link {OldPath} (superseded by {WinnerPath})",
                                oldPath, winnerPath);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex,
                                "Could not remove superseded managed library link {Path}", oldPath);
                        }
                    }
                }

                // Sweep any orphaned redundant hardlinks in the winner's album
                // directory that share the same MELODY_ID (for example an older
                // .flac duplicate next to the canonical .opus link). Only files
                // with LinkCount > 1 and zero DB references are eligible.
                changed |= await SweepRedundantManagedHardlinksAsync(
                    db, profile, melodyId, winner.Id, winnerPath, ct);
            }
        }

        return changed;
    }

    private async Task<string?> ResolveManagedSourceForWinnerAsync(
        MelodyBridgeDbContext db, TrackEntity winner, PlaylistEntity? winnerPlaylist,
        ArchiveProfileEntity profile, CancellationToken ct)
    {
        var sourceProfileId = EffectiveSourceProfileId(profile, winnerPlaylist);
        if (string.IsNullOrWhiteSpace(sourceProfileId))
            return winner.CurrentPath;
        if (string.Equals(sourceProfileId, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(winner.ArchivePath) && File.Exists(winner.ArchivePath))
                return winner.ArchivePath;
            return await FindSiblingSourcePathAsync(db, winner, sourceProfileId, ct) ?? winner.CurrentPath;
        }
        var namedPath = await db.TrackArchiveCopies.AsNoTracking()
            .Where(copy => copy.TrackId == winner.Id
                && copy.ProfileId == sourceProfileId
                && copy.Path != null
                && (copy.Warning == null || copy.Warning == ""))
            .Select(copy => copy.Path)
            .FirstOrDefaultAsync(ct);
        if (!string.IsNullOrWhiteSpace(namedPath) && File.Exists(namedPath))
            return namedPath;
        return await FindSiblingSourcePathAsync(db, winner, sourceProfileId, ct) ?? winner.CurrentPath;
    }

    private async Task<string?> ResolveExpectedFormatAsync(
        MelodyBridgeDbContext db, string? sourceProfileId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourceProfileId))
            return null;
        if (string.Equals(sourceProfileId, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
        {
            var fmt = await _settings.GetAsync("archive_format", "auto", ct);
            return string.IsNullOrWhiteSpace(fmt) ? null : ArchiveCopier.NormalizeFormat(fmt);
        }
        var profileFmt = await db.ArchiveProfiles.AsNoTracking()
            .Where(p => p.Id == sourceProfileId)
            .Select(p => p.Format)
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(profileFmt) ? null : ArchiveCopier.NormalizeFormat(profileFmt);
    }

    private async Task<bool> SweepRedundantManagedHardlinksAsync(
        MelodyBridgeDbContext db, ArchiveProfileEntity profile,
        string melodyId, int winnerTrackId, string winnerPath, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(winnerPath);
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return false;

        string fullRoot;
        try { fullRoot = Path.GetFullPath(profile.RootPath); }
        catch { return false; }

        var removedAny = false;
        string[] siblings;
        try { siblings = Directory.GetFiles(folder); }
        catch { return false; }

        foreach (var candidate in siblings)
        {
            ct.ThrowIfCancellationRequested();
            if (PlaylistRules.PathEquals(candidate, winnerPath)) continue;
            string fullCandidate;
            try { fullCandidate = Path.GetFullPath(candidate); }
            catch { continue; }
            if (!IsUnder(fullCandidate, fullRoot)) continue;

            var ext = Path.GetExtension(candidate);
            if (!ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".flac", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".opus", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".aac", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".wav", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.Equals(TaglibHelper.ReadMelodyId(candidate), melodyId, StringComparison.Ordinal))
                continue;
            if (HardLinks.LinkCount(candidate) is not > 1)
                continue;
            if (await OwnedElsewhereAsync(db, winnerTrackId, candidate, ct))
                continue;
            if (await db.Tracks.AsNoTracking().AnyAsync(
                    t => t.Id == winnerTrackId && (t.CurrentPath == candidate || t.ArchivePath == candidate), ct))
            {
                continue;
            }

            using var lockScope = await PathLockTable.Shared.AcquireAsync(candidate, ct);
            if (!File.Exists(candidate) || HardLinks.LinkCount(candidate) is not > 1)
                continue;
            try
            {
                File.Delete(candidate);
                removedAny = true;
                _logger.LogInformation(
                    "Managed library removed redundant duplicate link {OldPath} (superseded by {WinnerPath})",
                    candidate, winnerPath);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not remove redundant managed duplicate {Path}", candidate);
            }
        }
        return removedAny;
    }

    private static async Task<string?> FindSiblingSourcePathAsync(
        MelodyBridgeDbContext db,
        TrackEntity track,
        string sourceProfileId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(track.MelodyId))
            return null;

        var siblings = await db.Tracks.AsNoTracking()
            .Where(t => t.Id != track.Id
                && t.MelodyId == track.MelodyId
                && (t.DownloadStatus == "downloaded" || t.DownloadStatus == "upgradeable")
                && t.ReviewKind == null)
            .OrderByDescending(t => t.IsHardLink == false)
            .ThenByDescending(t => t.LastSeenAt ?? DateTime.MinValue)
            .ThenBy(t => t.Id)
            .Select(t => new { t.Id, t.ArchivePath })
            .ToListAsync(ct);
        if (siblings.Count == 0)
            return null;

        if (string.Equals(sourceProfileId, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
        {
            foreach (var sibling in siblings)
            {
                if (!string.IsNullOrWhiteSpace(sibling.ArchivePath) && File.Exists(sibling.ArchivePath))
                    return sibling.ArchivePath;
            }
            return null;
        }

        var siblingIds = siblings.Select(s => s.Id).ToList();
        var copies = await db.TrackArchiveCopies.AsNoTracking()
            .Where(copy => siblingIds.Contains(copy.TrackId)
                && copy.ProfileId == sourceProfileId
                && copy.Path != null
                && (copy.Warning == null || copy.Warning == ""))
            .OrderBy(copy => copy.TrackId)
            .Select(copy => copy.Path)
            .ToListAsync(ct);
        foreach (var path in copies)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                return path;
        }
        return null;
    }

    private static string FormatOf(TrackEntity track)
        => !string.IsNullOrWhiteSpace(track.MediaType)
            ? track.MediaType.Trim().TrimStart('.').ToLowerInvariant()
            : Path.GetExtension(track.CurrentPath ?? string.Empty).TrimStart('.').ToLowerInvariant();

    private static bool IsEligibleForManagedProfile(
        PlaylistEntity? playlist, ArchiveProfileEntity profile,
        string musicPath, bool playlistFolders)
    {
        if (playlist is { IsSystemDownloads: true })
        {
            if (!playlist.PublishToMediaServer)
                return false;
            if (playlist.DownloadsManagedConnectionId is { Length: > 0 } cid)
                return string.Equals(profile.ManagedBy, "jellyfin:" + cid, StringComparison.Ordinal);
            return profile.ManagedBy is not null;
        }

        if (playlist is not null && !playlist.PublishToMediaServer)
            return false;

        var selection = PlaylistArchiveSelection.Parse(playlist?.ArchiveProfileIds);
        if (selection is not null && !profile.AlwaysInclude
            && !selection.Contains(profile.Id, StringComparer.Ordinal))
        {
            return false;
        }
        if (selection is null && playlist is { ArchiveEnabled: false } && !profile.AlwaysInclude)
            return false;

        var downloadFolder = PlaylistRules.ResolvePlaylistFolder(
            playlist, musicPath, playlistFolders);
        if (!string.IsNullOrWhiteSpace(downloadFolder)
            && !string.IsNullOrWhiteSpace(profile.RootPath)
            && PlaylistRules.PathIsUnder(downloadFolder, new[] { profile.RootPath }))
        {
            return false;
        }
        return true;
    }

    private static void PruneManagedEmptyParents(string filePath, string rootPath)
    {
        try
        {
            var fullRoot = Path.GetFullPath(rootPath);
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            while (!string.IsNullOrEmpty(dir)
                && !PlaylistRules.PathEquals(dir, fullRoot)
                && IsUnder(dir, fullRoot))
            {
                if (Directory.EnumerateFileSystemEntries(dir).Any())
                    break;
                Directory.Delete(dir);
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>
    /// Creates a hardlink for a profile that asks for one. A cross-device
    /// target or a filesystem without links returns false and the caller
    /// falls back to the normal copy.
    /// </summary>
    private bool TryHardLinkArchive(string primaryPath, string targetPath, out bool createdNewLink)
    {
        createdNewLink = false;
        try
        {
            var directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(directory)) return false;
            Directory.CreateDirectory(directory);
            if (File.Exists(targetPath))
                return HardLinks.SameFile(primaryPath, targetPath);
            HardLinks.Create(targetPath, primaryPath);
            createdNewLink = true;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Hardlink archive copy failed for {Path}", targetPath);
            return false;
        }
    }

    /// <summary>Removes extra copy rows and, when asked, their files.</summary>
    public async Task<int> DeleteForTrackAsync(
        int trackId, MelodyBridgeDbContext db, bool deleteFiles, CancellationToken ct = default)
    {
        var copies = await db.TrackArchiveCopies
            .Where(copy => copy.TrackId == trackId)
            .ToListAsync(ct);
        var removed = 0;
        foreach (var copy in copies)
        {
            if (deleteFiles && copy.Path is { Length: > 0 } path
                && File.Exists(path)
                && !await OwnedElsewhereAsync(db, trackId, path, ct))
            {
                try { File.Delete(path); }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not delete extra archive {Path}", path);
                }
            }
            db.TrackArchiveCopies.Remove(copy);
            removed++;
        }
        return removed;
    }

    /// <summary>Follows a primary rename in every extra archive folder.</summary>
    public async Task RenameForTrackAsync(
        int trackId, string newPrimaryPath, MelodyBridgeDbContext db, CancellationToken ct = default)
    {
        var copies = await db.TrackArchiveCopies
            .Where(copy => copy.TrackId == trackId && copy.Path != null)
            .ToListAsync(ct);
        foreach (var copy in copies)
        {
            if (copy.Path is not { Length: > 0 } path) continue;
            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory)) continue;

            var baseName = Path.GetFileNameWithoutExtension(newPrimaryPath) + Path.GetExtension(path);
            var target = Path.Combine(directory, baseName);
            if (PlaylistRules.PathEquals(target, path)) continue;

            if (File.Exists(path) && !PlaylistRules.PathEquals(path, newPrimaryPath))
            {
                if (File.Exists(target)) target = FileMove.UniqueTarget(directory, baseName);
                FileMove.MoveAcrossDevices(path, target);
                copy.SizeBytes = new FileInfo(target).Length;
            }

            copy.Path = target;
            copy.UpdatedAt = DateTime.UtcNow;
        }
    }

    /// <summary>Moves every extra copy when a profile root changes.</summary>
    public async Task MoveRootAsync(
        string oldRoot, string newRoot, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(oldRoot) || string.IsNullOrWhiteSpace(newRoot)) return;
        var oldFull = Path.GetFullPath(oldRoot);
        var newFull = Path.GetFullPath(newRoot);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var copies = await db.TrackArchiveCopies
            .Where(copy => copy.Path != null)
            .ToListAsync(ct);
        var moved = 0;
        foreach (var copy in copies)
        {
            if (copy.Path is not { Length: > 0 } path) continue;
            string full;
            try { full = Path.GetFullPath(path); }
            catch { continue; }
            if (!IsUnder(full, oldFull)) continue;

            var relative = Path.GetRelativePath(oldFull, full);
            var target = Path.Combine(newFull, relative);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(full) && !PlaylistRules.PathEquals(full, target))
                {
                    if (File.Exists(target))
                        target = FileMove.UniqueTarget(Path.GetDirectoryName(target)!, Path.GetFileName(target));
                    FileMove.MoveVerifiedAcrossDevices(full, target);
                    copy.SizeBytes = new FileInfo(target).Length;
                    moved++;
                }
                copy.Path = target;
                copy.UpdatedAt = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                copy.Warning = "archive move failed: " + ex.Message;
                _logger.LogWarning(ex, "Could not move extra archive {Path}", full);
            }
        }
        await SaveWithRetryAsync(db, ct);
        if (moved > 0)
            _logger.LogInformation("Moved {Count} extra archive copies to {Root}", moved, newFull);
    }

    /// <summary>Builds every missing copy for one profile.</summary>
    /// <remarks>
    /// Only tracks that need work are visited: a copy that is already on
    /// disk is skipped before any context is opened, and copies for
    /// different files run in parallel. Two tracks that would write the
    /// same archive file are serialized on that target, so the name check
    /// and the write still see each other.
    /// </remarks>
    public async Task BuildMissingAsync(
        string profileId,
        IProgress<BackfillProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArchiveProfileEntity? profile;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            profile = await db.ArchiveProfiles.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == profileId, ct);
        }
        if (profile is null) return;

        var candidates = await MissingCandidatesAsync(profile, ct);
        var total = candidates.Count;
        var done = 0;
        var failed = 0;
        var touchedMelodyIds = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var started = Stopwatch.StartNew();

        void Report(string? current, bool running, string? message)
        {
            var finished = Volatile.Read(ref done);
            TimeSpan? eta = null;
            if (running && finished > 0 && total > finished)
            {
                var perItem = started.Elapsed.Ticks / (double)finished;
                eta = TimeSpan.FromTicks((long)(perItem * (total - finished)));
            }
            progress?.Report(new BackfillProgress(
                total, finished, Volatile.Read(ref failed), current, running, message, eta));
        }

        if (total == 0)
        {
            Report(null, false, "Every archive copy is present.");
            return;
        }

        Report(null, true, "Preparing…");
        var lastUiReport = Stopwatch.GetTimestamp();
        // With a shared throttle, downloads and the backfill compete for
        // the same slots: the setting bounds the whole box, not each pass.
        // Without one (tests, direct callers), keep the old setting cap.
        var maxParallel = 8;
        if (_throttle is null)
        {
            var configured = await _settings.GetAsync(
                "download_max_concurrent", DownloadThrottle.DefaultLimit.ToString(), ct);
            maxParallel = int.TryParse(configured, out var parsed)
                ? Math.Clamp(parsed, 1, 8)
                : DownloadThrottle.DefaultLimit;
        }
        await Parallel.ForEachAsync(candidates,
            new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct },
            async (candidate, token) =>
            {
                IDisposable? slot = null;
                try
                {
                    if (_throttle is not null)
                        slot = await _throttle.AcquireAsync(token);
                    await using var db = await _dbFactory.CreateDbContextAsync(token);
                    var track = await db.Tracks.FirstOrDefaultAsync(t => t.Id == candidate.Id, token);
                    if (track is not null)
                    {
                        var applied = await ArchiveExtraCopiesCoreAsync(
                            track, db, profileId, reconcileManaged: false, token);
                        if (applied.Applied)
                        {
                            if (!string.IsNullOrWhiteSpace(track.MelodyId))
                                touchedMelodyIds.TryAdd(track.MelodyId, 0);
                            var copy = await db.TrackArchiveCopies.AsNoTracking()
                                .FirstOrDefaultAsync(c => c.TrackId == candidate.Id
                                    && c.ProfileId == profileId, token);
                            if (copy?.Warning is { Length: > 0 } || copy is null)
                                Interlocked.Increment(ref failed);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    _logger.LogDebug(ex, "Archive backfill failed for track {Id}", candidate.Id);
                }
                finally
                {
                    slot?.Dispose();
                }

                var finished = Interlocked.Increment(ref done);
                var now = Stopwatch.GetTimestamp();
                if (finished == total
                    || now - Volatile.Read(ref lastUiReport) >= Stopwatch.Frequency / 4)
                {
                    Volatile.Write(ref lastUiReport, now);
                    Report(candidate.Title, true, null);
                }
            });

        if (profile.ManagedBy is not null && !touchedMelodyIds.IsEmpty)
        {
            await ReconcileCanonicalManagedLinksAsync(touchedMelodyIds.Keys, ct);
        }
        _changes?.Bump();

        Report(null, false,
            failed == 0 ? "Every archive copy is present." : $"{failed} copies need another try.");
    }

    private sealed record BackfillCandidate(int Id, string? Title);

    private static bool IsPresent(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Tracks whose primary file is on disk, whose playlist selects this
    /// profile, and whose copy is not already there. Reading the primary
    /// and copy paths once keeps a repeat pass cheap: nothing that is done
    /// is opened in a context again.
    /// </summary>
    private async Task<List<BackfillCandidate>> MissingCandidatesAsync(
        ArchiveProfileEntity profile, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var tracks = await db.Tracks.AsNoTracking()
            .Where(track => (track.CurrentPath != null && track.CurrentPath != "")
                || (track.ArchivePath != null && track.ArchivePath != ""))
            .Select(track => new
            {
                track.Id,
                track.MelodyId,
                track.Title,
                track.CurrentPath,
                track.ArchivePath,
                track.PlaylistEntityId,
                track.Artist,
                track.Album,
                track.AlbumArtist,
                track.DownloadStatus,
                track.ReviewKind,
                track.IsHardLink,
                track.LastSeenAt,
            })
            .OrderBy(track => track.Id)
            .ToListAsync(ct);
        if (tracks.Count == 0) return new List<BackfillCandidate>();

        var playlistRows = await db.Playlists.AsNoTracking()
            .Select(playlist => new
            {
                playlist.Id,
                playlist.Name,
                playlist.TargetDirectory,
                playlist.UsePlaylistSubfolder,
                playlist.PublishToMediaServer,
                playlist.JellyfinSourceArchiveProfileId,
                playlist.ArchiveProfileIds,
                playlist.ArchiveEnabled,
                playlist.IsSystemDownloads,
                playlist.DownloadsManagedConnectionId,
            })
            .ToListAsync(ct);
        var playlists = playlistRows.ToDictionary(playlist => playlist.Id, StringComparer.Ordinal);
        var musicPath = await _settings.GetAsync("music_path", "/music", ct);

        var copyRows = await db.TrackArchiveCopies.AsNoTracking()
            .Where(copy => copy.ProfileId == profile.Id)
            .Select(copy => new { copy.TrackId, copy.Path, copy.Warning })
            .ToListAsync(ct);
        var copies = copyRows.ToDictionary(copy => copy.TrackId);

        string? EffectiveSourceIdForOverride(string? overrideId)
        {
            var raw = overrideId?.Trim();
            if (string.IsNullOrWhiteSpace(raw))
                raw = profile.SourceProfileId?.Trim();
            if (string.IsNullOrWhiteSpace(raw)
                || string.Equals(raw, SyncSourceVariants.Primary, StringComparison.Ordinal))
            {
                return null;
            }
            return raw;
        }

        var defaultSourceProfileId = EffectiveSourceIdForOverride(null);
        var referencedNamedSourceIds = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(defaultSourceProfileId)
            && !string.Equals(defaultSourceProfileId, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
        {
            referencedNamedSourceIds.Add(defaultSourceProfileId);
        }
        var usesDefaultArchive = string.Equals(
            defaultSourceProfileId, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal);
        if (profile.AlwaysInclude && profile.ManagedBy is not null)
        {
            foreach (var pl in playlistRows)
            {
                var eff = EffectiveSourceIdForOverride(pl.JellyfinSourceArchiveProfileId);
                if (string.IsNullOrWhiteSpace(eff)) continue;
                if (string.Equals(eff, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
                    usesDefaultArchive = true;
                else
                    referencedNamedSourceIds.Add(eff);
            }
        }

        var sourcePathsByProfile = new Dictionary<string, Dictionary<int, string?>>(StringComparer.Ordinal);
        if (referencedNamedSourceIds.Count > 0)
        {
            var allSourceRows = await db.TrackArchiveCopies.AsNoTracking()
                .Where(copy => referencedNamedSourceIds.Contains(copy.ProfileId))
                .Select(copy => new { copy.ProfileId, copy.TrackId, copy.Path })
                .ToListAsync(ct);
            foreach (var row in allSourceRows)
            {
                if (!sourcePathsByProfile.TryGetValue(row.ProfileId, out var map))
                {
                    map = new Dictionary<int, string?>();
                    sourcePathsByProfile[row.ProfileId] = map;
                }
                map[row.TrackId] = row.Path;
            }
        }

        var siblingDefaultArchiveByMelody = new Dictionary<string, string>(StringComparer.Ordinal);
        var siblingNamedSourceByProfileAndMelody = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        if (profile.AlwaysInclude && profile.ManagedBy is not null)
        {
            if (usesDefaultArchive)
            {
                foreach (var t in tracks
                    .Where(t => !string.IsNullOrWhiteSpace(t.MelodyId)
                        && (t.DownloadStatus == "downloaded" || t.DownloadStatus == "upgradeable")
                        && t.ReviewKind == null
                        && !string.IsNullOrWhiteSpace(t.ArchivePath)
                        && File.Exists(t.ArchivePath))
                    .OrderByDescending(t => t.IsHardLink == false)
                    .ThenByDescending(t => t.LastSeenAt ?? DateTime.MinValue))
                {
                    siblingDefaultArchiveByMelody.TryAdd(t.MelodyId!, t.ArchivePath!);
                }
            }
            if (referencedNamedSourceIds.Count > 0)
            {
                var allNamedSources = await db.TrackArchiveCopies.AsNoTracking()
                    .Where(copy => referencedNamedSourceIds.Contains(copy.ProfileId)
                        && copy.Path != null
                        && (copy.Warning == null || copy.Warning == ""))
                    .OrderBy(copy => copy.TrackId)
                    .Select(copy => new { copy.ProfileId, copy.TrackId, copy.Path })
                    .ToListAsync(ct);
                var trackById = tracks.ToDictionary(t => t.Id);
                foreach (var src in allNamedSources)
                {
                    if (string.IsNullOrWhiteSpace(src.Path) || !File.Exists(src.Path)) continue;
                    if (!trackById.TryGetValue(src.TrackId, out var owner)
                        || string.IsNullOrWhiteSpace(owner.MelodyId)
                        || owner.ReviewKind != null)
                        continue;
                    if (!siblingNamedSourceByProfileAndMelody.TryGetValue(src.ProfileId, out var sibMap))
                    {
                        sibMap = new Dictionary<string, string>(StringComparer.Ordinal);
                        siblingNamedSourceByProfileAndMelody[src.ProfileId] = sibMap;
                    }
                    sibMap.TryAdd(owner.MelodyId, src.Path);
                }
            }
        }

        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var candidates = new List<BackfillCandidate>();
        foreach (var track in tracks)
        {
            playlists.TryGetValue(track.PlaylistEntityId ?? "", out var playlist);
            if (playlist is { PublishToMediaServer: false }
                && (profile.AlwaysInclude || profile.ManagedBy is not null))
            {
                continue;
            }
            var downloadFolder = playlist is null
                ? string.Empty
                : playlist.IsSystemDownloads
                    ? (!string.IsNullOrWhiteSpace(playlist.TargetDirectory)
                        ? PlaylistRules.TrimTrailingSeparators(playlist.TargetDirectory)
                        : Path.Combine(PlaylistRules.TrimTrailingSeparators(musicPath),
                            PlaylistRules.FolderNameFor(playlist.Name)))
                    : PlaylistRules.ResolvePlaylistFolderWithSubfolder(
                        playlist.TargetDirectory, musicPath, playlist.Name, playlist.UsePlaylistSubfolder);
            if (!string.IsNullOrWhiteSpace(downloadFolder)
                && !string.IsNullOrWhiteSpace(profile.RootPath)
                && PlaylistRules.PathIsUnder(downloadFolder, new[] { profile.RootPath }))
            {
                continue;
            }
            // The managed library of a connection other than Downloads'
            // target is not this playlist's destination.
            if (playlist is { IsSystemDownloads: true } && profile.ManagedBy is not null)
            {
                var wantedOwner = playlist.DownloadsManagedConnectionId is { Length: > 0 } connectionId
                    ? "jellyfin:" + connectionId
                    : null;
                if (wantedOwner is null
                    || !string.Equals(profile.ManagedBy, wantedOwner, StringComparison.Ordinal))
                {
                    continue;
                }
            }
            var selection = PlaylistArchiveSelection.Parse(playlist?.ArchiveProfileIds);
            if (playlist is { IsSystemDownloads: true })
            {
                // Downloads only publishes to its chosen managed library; user
                // archive profiles are disabled on this temporary playlist.
                var wantedOwner = playlist.DownloadsManagedConnectionId is { Length: > 0 } connectionId
                    ? "jellyfin:" + connectionId
                    : null;
                if (profile.ManagedBy is null || wantedOwner is null
                    || !string.Equals(profile.ManagedBy, wantedOwner, StringComparison.Ordinal))
                {
                    continue;
                }
            }
            if (selection is null)
            {
                if (playlist is { ArchiveEnabled: false } && !profile.AlwaysInclude)
                    continue;
            }
            else if (!profile.AlwaysInclude
                && !selection.Contains(profile.Id, StringComparer.Ordinal))
            {
                continue;
            }

            var sourceProfileId = profile.AlwaysInclude && profile.ManagedBy is not null
                ? EffectiveSourceIdForOverride(playlist?.JellyfinSourceArchiveProfileId)
                : defaultSourceProfileId;

            if (string.IsNullOrWhiteSpace(track.CurrentPath)
                && string.IsNullOrWhiteSpace(track.ArchivePath)
                && string.IsNullOrWhiteSpace(sourceProfileId))
            {
                continue;
            }

            string? sourcePath;
            if (string.IsNullOrWhiteSpace(sourceProfileId))
            {
                sourcePath = track.CurrentPath;
            }
            else if (string.Equals(sourceProfileId, SyncSourceVariants.DefaultArchive,
                StringComparison.Ordinal))
            {
                sourcePath = !string.IsNullOrWhiteSpace(track.ArchivePath)
                    ? track.ArchivePath
                    : !string.IsNullOrWhiteSpace(track.MelodyId)
                        && siblingDefaultArchiveByMelody.TryGetValue(track.MelodyId, out var sibDefault)
                        ? sibDefault
                        : (profile.AlwaysInclude && profile.ManagedBy is not null ? track.CurrentPath : null);
            }
            else
            {
                string? namedSource = null;
                sourcePathsByProfile.TryGetValue(sourceProfileId, out var mapForProfile);
                if (mapForProfile is not null)
                    mapForProfile.TryGetValue(track.Id, out namedSource);
                if (namedSource is not null)
                {
                    sourcePath = namedSource;
                }
                else if (!string.IsNullOrWhiteSpace(track.MelodyId)
                    && siblingNamedSourceByProfileAndMelody.TryGetValue(sourceProfileId, out var sibMap)
                    && sibMap.TryGetValue(track.MelodyId, out var sibNamed))
                {
                    sourcePath = sibNamed;
                }
                else
                {
                    sourcePath = profile.AlwaysInclude && profile.ManagedBy is not null
                        ? track.CurrentPath
                        : null;
                }
            }
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                if (string.IsNullOrWhiteSpace(sourceProfileId)) continue;
                candidates.Add(new BackfillCandidate(track.Id, track.Title));
                continue;
            }

            var folder = PlaylistRules.ResolveProfileFolder(
                profile.RootPath, profile.Layout, playlist?.Name, playlistFolders,
                track.AlbumArtist, track.Artist, track.Album);
            var target = ArchiveCopier.EffectiveTargetPath(sourcePath, folder, profile.Format);
            if (copies.TryGetValue(track.Id, out var copy)
                && copy.Path is { Length: > 0 } existing
                && PlaylistRules.PathEquals(existing, target)
                && string.IsNullOrEmpty(copy.Warning)
                && IsPresent(existing))
            {
                continue;
            }

            candidates.Add(new BackfillCandidate(track.Id, track.Title));
        }

        return candidates;
    }

    private static async Task ClearRowsAsync(
        int trackId, MelodyBridgeDbContext db, CancellationToken ct)
    {
        var rows = await db.TrackArchiveCopies
            .Where(copy => copy.TrackId == trackId)
            .ToListAsync(ct);
        db.TrackArchiveCopies.RemoveRange(rows);
    }

    private static Task<bool> NameIsFreeAsync(
        MelodyBridgeDbContext db, TrackEntity track, string path, CancellationToken ct)
        => TrackFileNamePolicy.IsFreeAsync(
            db, track, path, HardLinks, allowPrimaryOwner: false, ct);

    private static async Task<bool> OwnedElsewhereAsync(
        MelodyBridgeDbContext db, int trackId, string path, CancellationToken ct)
    {
        if (await db.TrackArchiveCopies.AsNoTracking().AnyAsync(
                copy => copy.TrackId != trackId && copy.Path == path, ct))
            return true;
        return await db.Tracks.AsNoTracking().AnyAsync(
            track => track.Id != trackId
                && (track.CurrentPath == path || track.ArchivePath == path), ct);
    }

    /// <summary>The lock key for one track/profile row, never a file path.</summary>
    private static Task SaveWithRetryAsync(MelodyBridgeDbContext db, CancellationToken ct)
        => SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);

    private static string RowKey(int trackId, string profileId)
        => $"archive-row:{trackId}:{profileId}";

    /// <summary>
    /// The row for this track and profile, created under the row lock
    /// when it does not exist yet. A concurrent writer that already saved
    /// the row is found by the query instead of adding a second one.
    /// </summary>
    private static async Task<TrackArchiveCopyEntity> EnsureRowAsync(
        MelodyBridgeDbContext db,
        List<TrackArchiveCopyEntity> existingRows,
        TrackEntity track,
        ArchiveProfileEntity profile,
        CancellationToken ct)
    {
        var row = existingRows.FirstOrDefault(existing =>
            string.Equals(existing.ProfileId, profile.Id, StringComparison.OrdinalIgnoreCase));
        if (row is not null) return row;

        row = await db.TrackArchiveCopies.FirstOrDefaultAsync(
            copy => copy.TrackId == track.Id && copy.ProfileId == profile.Id, ct);
        if (row is not null)
        {
            existingRows.Add(row);
            return row;
        }

        row = new TrackArchiveCopyEntity
        {
            TrackId = track.Id,
            ProfileId = profile.Id,
        };
        db.TrackArchiveCopies.Add(row);
        existingRows.Add(row);
        return row;
    }

    private static string? NormalizeSourceId(string? source)
        => string.IsNullOrWhiteSpace(source) ? null : source.Trim();

    /// <summary>
    /// The file a profile mirrors: the primary download, the legacy default
    /// archive, or one named archive copy. Null when that source is missing.
    /// </summary>
    private static string? ResolveSourcePath(
        TrackEntity track, ArchiveProfileEntity profile, string? effectiveSourceId,
        IReadOnlyDictionary<string, string?> sourcePaths)
    {
        var source = effectiveSourceId;
        if (string.IsNullOrWhiteSpace(source)) return track.CurrentPath;
        if (string.Equals(source, SyncSourceVariants.DefaultArchive,
                StringComparison.Ordinal))
        {
            return track.ArchivePath;
        }
        return sourcePaths.TryGetValue(source, out var path) ? path : null;
    }

    /// <summary>
    /// Checks an archive file against its source with the same window the
    /// copier uses: the source's measured length is the yardstick.
    /// </summary>
    private static IntegrityResult VerifyCopy(string sourcePath, string path)
    {
        var sourceDuration = FileIntegrity.MeasureDuration(sourcePath);
        var tolerance = sourceDuration is { } source
            ? TimeSpan.FromSeconds(Math.Max(2, source.TotalSeconds * 0.02))
            : (TimeSpan?)null;
        return FileIntegrity.Check(path, sourceDuration, tolerance);
    }

    /// <summary>
    /// True when replacing this target cannot remove the last copy of the
    /// old bytes: it still has another link, or it is one of the known
    /// sources and that source exists.
    /// </summary>
    private bool CanReplaceOldTarget(
        string targetPath, string sourcePath, TrackEntity track)
    {
        if (PlaylistRules.PathEquals(targetPath, sourcePath)
            || PlaylistRules.PathEquals(targetPath, track.CurrentPath)
            || PlaylistRules.PathEquals(targetPath, track.ArchivePath))
        {
            return false;
        }
        if (HardLinks.LinkCount(targetPath) is > 1) return true;
        if (track.CurrentPath is { Length: > 0 } primary
            && File.Exists(primary)
            && HardLinks.SameFile(targetPath, primary))
        {
            return true;
        }
        if (track.ArchivePath is { Length: > 0 } archive
            && File.Exists(archive)
            && HardLinks.SameFile(targetPath, archive))
        {
            return true;
        }
        return File.Exists(sourcePath)
            && HardLinks.SameFile(targetPath, sourcePath);
    }

    /// <summary>
    /// Removes the previous file of a managed Jellyfin copy once its
    /// replacement is on disk. Only a file that still has another hardlink
    /// is removed: the last link, a real copy, and the primary, default
    /// archive or selected source are always kept.
    /// </summary>
    private async Task<bool> CleanupManagedPreviousAsync(
        MelodyBridgeDbContext db, TrackEntity track, ArchiveProfileEntity profile,
        string previousPath, string sourcePath, string newPath,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(previousPath)
            || PlaylistRules.PathEquals(previousPath, newPath)
            || PlaylistRules.PathEquals(previousPath, track.CurrentPath)
            || PlaylistRules.PathEquals(previousPath, track.ArchivePath)
            || PlaylistRules.PathEquals(previousPath, sourcePath)
            || !File.Exists(previousPath))
        {
            return false;
        }

        if (await OwnedElsewhereAsync(db, track.Id, previousPath, ct)) return false;
        if (await db.TrackArchiveCopies.AsNoTracking().AnyAsync(
                copy => copy.TrackId == track.Id
                    && copy.ProfileId != profile.Id
                    && copy.Path == previousPath, ct))
        {
            return false;
        }

        if (HardLinks.LinkCount(previousPath) is not > 1)
        {
            _logger.LogInformation(
                "Kept old Jellyfin file {Path}: it is the last link", previousPath);
            return false;
        }

        try
        {
            File.Delete(previousPath);
            _logger.LogInformation("Removed old Jellyfin link {Path}", previousPath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove old Jellyfin link {Path}", previousPath);
            return false;
        }
    }

    private static void Adopt(
        TrackArchiveCopyEntity row, TrackEntity track, ArchiveProfileEntity profile,
        string target, string? warning, bool isHardLink, string? effectiveSourceId)
    {
        row.Path = target;
        row.IsHardLink = isHardLink;
        row.SourceProfileId = NormalizeSourceId(effectiveSourceId);
        row.SizeBytes = new FileInfo(target).Length;
        row.Warning = warning;
        row.UpdatedAt = DateTime.UtcNow;
        if (warning is null)
            ClearWarning(track, profile.Name);
        else
            WarnUnverified(track, profile.Name, warning);
    }

    private static async Task ClearWarningsForProfilesAsync(
        MelodyBridgeDbContext db, TrackEntity track,
        IEnumerable<string> profileIds, CancellationToken ct)
    {
        var ids = profileIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) return;
        var names = await db.ArchiveProfiles.AsNoTracking()
            .Where(profile => ids.Contains(profile.Id))
            .Select(profile => profile.Name)
            .ToListAsync(ct);
        foreach (var name in names)
            ClearWarning(track, name);
    }

    private void Fail(
        TrackArchiveCopyEntity row, TrackEntity track, ArchiveProfileEntity profile, string reason)
    {
        row.Warning = reason;
        row.UpdatedAt = DateTime.UtcNow;
        ReplaceWarning(track, WarningPrefix, profile.Name, reason);
        _logger.LogWarning(
            "Archive copy failed for '{Artist} - {Title}' in '{Profile}': {Reason}",
            track.Artist ?? "Unknown", track.Title ?? track.MelodyId ?? "Unknown", profile.Name, reason);
    }

    private static void WarnUnverified(TrackEntity track, string profileName, string reason)
        => ReplaceWarning(track, UnverifiedPrefix, profileName, reason);

    /// <summary>
    /// Replaces this profile's verdict on the track warning, whichever
    /// state it was in: a failed copy and an unverified copy are two
    /// answers to the same question.
    /// </summary>
    private static void ReplaceWarning(
        TrackEntity track, string prefix, string profileName, string reason)
    {
        var segment = $"{prefix} ({profileName}): {reason}";
        var segments = ProfileSegments(track, profileName).ToList();
        segments.Add(segment);
        track.Warning = string.Join("; ", segments);
    }

    internal static void ClearWarning(TrackEntity track, string profileName)
    {
        if (string.IsNullOrWhiteSpace(track.Warning)) return;
        var segments = ProfileSegments(track, profileName).ToList();
        track.Warning = segments.Count == 0 ? null : string.Join("; ", segments);
    }

    /// <summary>
    /// Every warning segment except this profile's own failed and
    /// unverified verdicts. Both belong to the same row, so a new answer
    /// replaces the old one.
    /// </summary>
    private static IEnumerable<string> ProfileSegments(TrackEntity track, string profileName)
    {
        var failed = $"{WarningPrefix} ({profileName}):";
        var unverified = $"{UnverifiedPrefix} ({profileName}):";
        return (track.Warning ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(existing => !existing.StartsWith(failed, StringComparison.Ordinal)
                && !existing.StartsWith(unverified, StringComparison.Ordinal));
    }

    private async Task<bool> IsCrossDiskCopyAllowedAsync(
        ArchiveProfileEntity profile, PlaylistEntity? playlist, CancellationToken ct)
    {
        if (playlist?.AllowCrossDiskPublishCopy == true)
            return true;
        if (profile.ManagedBy is { Length: > 0 } managedBy
            && managedBy.StartsWith("jellyfin:", StringComparison.Ordinal))
        {
            var connectionId = managedBy["jellyfin:".Length..];
            var server = await new MediaServerProfileStore(_settings).FindAsync(connectionId, ct);
            if (server?.JellyfinLibraryAllowCopies == true)
                return true;
        }
        return false;
    }

    private static bool IsUnder(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !Path.IsPathRooted(relative);
    }
}
