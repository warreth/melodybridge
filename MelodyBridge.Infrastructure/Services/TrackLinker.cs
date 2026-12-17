using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Links a playlist row to a copy of the same track that already exists
/// elsewhere in the library: the bytes are hardlinked into the playlist's
/// own folder and into its archive folder, so a shared track is never
/// downloaded twice. The download claim uses it before any network call
/// (a quality mismatch pauses the track for a human decision); the
/// playlist add/refresh and the library reconciliation passes run it
/// unprompted, where a mismatch is simply left for a later download.
/// Copying is never a fallback here: when a hard link is impossible the
/// honest options are a real download or a user decision.
/// </summary>
/// <summary>What one archive attempt produced: no configured target,
/// a written copy, or a failure recorded as a track warning.</summary>
public enum ArchiveOutcome
{
    Skipped,
    Written,
    Failed,
}

public sealed class TrackLinker
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SettingsStore _settings;
    private readonly HardLinkService _hardLinks;
    private readonly ILogger<TrackLinker> _logger;
    private readonly ITrackClaimRegistry _claims;
    private readonly DataChangeTracker? _changes;
    private readonly PathLockTable _pathLocks;
    private readonly ArchiveCopyService? _archiveCopies;

    public TrackLinker(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        HardLinkService hardLinks,
        ILogger<TrackLinker> logger,
        DataChangeTracker? changes = null,
        ITrackClaimRegistry? claims = null,
        PathLockTable? pathLocks = null,
        ArchiveCopyService? archiveCopies = null)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _hardLinks = hardLinks;
        _logger = logger;
        _changes = changes;
        _archiveCopies = archiveCopies;
        // The claims that are live in this process: a linking pass holds
        // its row, so a batch that starts now leaves it alone.
        _claims = claims ?? new LiveTrackClaims();
        // One writer per file name, shared by every worker in the process.
        _pathLocks = pathLocks ?? PathLockTable.Shared;
    }

    /// <summary>
    /// Best existing file for every melody id of a set of tracks, found in
    /// one query. The reconciliation asks this for every pending track of
    /// every playlist, and a query per track turned a startup pass over a
    /// big library into minutes.
    /// </summary>
    public async Task<Dictionary<string, DedupMatch>> FindCandidatesAsync(
        IReadOnlyCollection<TrackEntity> tracks, CancellationToken ct = default)
    {
        var result = new Dictionary<string, DedupMatch>(StringComparer.Ordinal);
        var ids = tracks
            .Where(t => t.MelodyId is { Length: > 0 })
            .Select(t => t.MelodyId!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (ids.Count == 0) return result;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Tracks.AsNoTracking()
            .Where(t => ids.Contains(t.MelodyId!)
                && t.DownloadStatus == "downloaded"
                && t.ReviewKind == null
                && t.CurrentPath != null)
            .OrderByDescending(t => t.IsHardLink == false)
            .ThenByDescending(t => t.LastSeenAt ?? DateTime.MinValue)
            .ToListAsync(ct);
        if (rows.Count == 0) return result;

        var archiveRoots = await ArchiveRootsAsync(db, ct);
        var primaryFolders = await ResolvePlaylistFoldersByIdAsync(db, ct);
        var ownIds = tracks.Select(t => t.Id).ToHashSet();
        var grouped = rows
            .Where(row => row.MelodyId is { Length: > 0 }
                && !ownIds.Contains(row.Id)
                && File.Exists(row.CurrentPath)
                && !IsSecondaryArchivePath(row, archiveRoots, primaryFolders))
            .Select(row => (Row: row, Match: ToMatch(row)))
            .GroupBy(item => item.Row.MelodyId!, StringComparer.Ordinal);
        foreach (var group in grouped)
        {
            var best = group
                .OrderByDescending(item => DedupQuality.QualityRank(
                    item.Match.ExistingFormat, item.Match.ExistingBitrateKbps))
                .ThenByDescending(item => item.Row.IsHardLink == false)
                .ThenByDescending(item => item.Row.LastSeenAt ?? DateTime.MinValue)
                .First();
            result[group.Key] = best.Match;
        }
        return result;
    }

    /// <summary>
    /// Best existing file for the melody id: a downloaded row in another
    /// playlist (or another row of this one), whose file is still on disk.
    /// Higher quality (or matching quality when <paramref name="requested"/>
    /// is specified) wins over lower quality, originals win over hardlinks,
    /// and newer rows win over stale ones.
    /// </summary>
    public async Task<DedupMatch?> FindCandidateAsync(
        string melodyId, int excludingTrackId, CancellationToken ct = default,
        DownloadQuality? requested = null)
    {
        if (string.IsNullOrWhiteSpace(melodyId)) return null;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.Tracks.AsNoTracking()
            .Where(t => t.MelodyId == melodyId
                && t.Id != excludingTrackId
                && t.DownloadStatus == "downloaded"
                && t.ReviewKind == null
                && t.CurrentPath != null)
            .OrderByDescending(t => t.IsHardLink == false)
            .ThenByDescending(t => t.LastSeenAt ?? DateTime.MinValue)
            .ToListAsync(ct);
        if (existing.Count == 0) return null;

        var archiveRoots = await ArchiveRootsAsync(db, ct);
        var primaryFolders = await ResolvePlaylistFoldersByIdAsync(db, ct);
        var best = existing
            .Where(row => File.Exists(row.CurrentPath)
                && !IsSecondaryArchivePath(row, archiveRoots, primaryFolders))
            .Select(row => (Row: row, Match: ToMatch(row)))
            .OrderByDescending(item => requested is { } req
                && (DedupQuality.Matches(item.Match.ExistingFormat, item.Match.ExistingBitrateKbps, req)
                    || DedupQuality.IsHigherQualityLosslessForUncappedLossy(item.Match.ExistingFormat, req)))
            .ThenByDescending(item => DedupQuality.QualityRank(
                item.Match.ExistingFormat, item.Match.ExistingBitrateKbps))
            .ThenByDescending(item => item.Row.IsHardLink == false)
            .ThenByDescending(item => item.Row.LastSeenAt ?? DateTime.MinValue)
            .FirstOrDefault();
        return best.Row is null ? null : best.Match;
    }

    /// <summary>Resolved primary download folder per playlist id.</summary>
    public static async Task<Dictionary<string, string>> ResolvePlaylistFoldersByIdAsync(
        MelodyBridgeDbContext db, CancellationToken ct)
    {
        var settings = await db.DownloaderSettings.AsNoTracking()
            .Where(s => s.Key == "music_path" || s.Key == "playlist_folders")
            .ToDictionaryAsync(s => s.Key, s => s.Value, StringComparer.Ordinal, ct);
        var musicPath = settings.TryGetValue("music_path", out var mp) && !string.IsNullOrWhiteSpace(mp)
            ? mp
            : "/music";
        var playlistFolders = !settings.TryGetValue("playlist_folders", out var pf)
            || !string.Equals(pf, "false", StringComparison.OrdinalIgnoreCase);

        var playlists = await db.Playlists.AsNoTracking()
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.TargetDirectory,
                p.UsePlaylistSubfolder,
                p.IsSystemDownloads,
            })
            .ToListAsync(ct);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in playlists)
        {
            var stub = new PlaylistEntity
            {
                Id = p.Id,
                Name = p.Name,
                TargetDirectory = p.TargetDirectory,
                UsePlaylistSubfolder = p.UsePlaylistSubfolder,
                IsSystemDownloads = p.IsSystemDownloads,
            };
            var resolved = PlaylistRules.ResolvePlaylistFolder(stub, musicPath, playlistFolders);
            if (!string.IsNullOrWhiteSpace(resolved))
                map[p.Id] = resolved;
        }
        return map;
    }

    /// <summary>
    /// True when <paramref name="row"/> points at a secondary archive copy
    /// rather than a playlist's own primary download folder (including when
    /// that playlist's primary destination happens to live under an archive
    /// root).
    /// </summary>
    public static bool IsSecondaryArchivePath(
        TrackEntity row,
        IReadOnlyList<string> archiveRoots,
        IReadOnlyDictionary<string, string> primaryFolders)
    {
        if (string.IsNullOrWhiteSpace(row.CurrentPath))
            return false;
        if (!string.IsNullOrWhiteSpace(row.ArchivePath)
            && PlaylistRules.PathEquals(row.CurrentPath, row.ArchivePath))
        {
            return true;
        }
        if (row.PlaylistEntityId is { Length: > 0 } playlistId
            && primaryFolders.TryGetValue(playlistId, out var ownFolder)
            && !string.IsNullOrWhiteSpace(ownFolder))
        {
            var secondary = PlaylistRules.SecondaryArchiveRoots(ownFolder, archiveRoots);
            return PlaylistRules.PathIsUnder(row.CurrentPath, secondary);
        }
        return PlaylistRules.PathIsUnder(row.CurrentPath, archiveRoots);
    }

    /// <summary>Every configured archive root: the app-wide archive path
    /// plus each playlist's own archive folder. Public so the API and
    /// 2-way finders can apply the same rule as the download claim.</summary>
    public static async Task<List<string>> ArchiveRootsAsync(
        MelodyBridgeDbContext db, CancellationToken ct)
    {
        var roots = await db.Playlists.AsNoTracking()
            .Where(p => p.ArchiveDirectory != null && p.ArchiveDirectory != "")
            .Select(p => p.ArchiveDirectory!)
            .ToListAsync(ct);
        var global = await db.DownloaderSettings.AsNoTracking()
            .Where(setting => setting.Key == "archive_path")
            .Select(setting => setting.Value)
            .FirstOrDefaultAsync(ct);
        if (!string.IsNullOrWhiteSpace(global)) roots.Add(global);
        roots.AddRange(await db.ArchiveProfiles.AsNoTracking()
            .Where(profile => profile.RootPath != "")
            .Select(profile => profile.RootPath)
            .ToListAsync(ct));
        return roots;
    }

    /// <summary>True when a primary path really sits in an archive folder.</summary>
    public static bool IsArchivePath(string? path, IReadOnlyList<string> archiveRoots)
        => !string.IsNullOrWhiteSpace(path)
           && PlaylistRules.PathIsUnder(path, archiveRoots);

    /// <summary>
    /// Links this row to an existing copy when the quality matches. The
    /// row's playlist folder and its configured archive format decide
    /// where the names land. Every caller saves the context afterwards.
    /// </summary>
    /// <param name="pauseOnQualityMismatch">
    /// true for a download claim: a mismatch pauses the row as
    /// "needs-review" with the conflict spelled out. false for the
    /// unprompted passes: the row is left untouched for a later download.
    /// </param>
    /// <param name="candidate">
    /// A pre-fetched candidate (batch passes); null looks it up.
    /// </param>
    /// <param name="acceptQualityDifference">
    /// true only for the user's explicit "Hardlink existing" choice:
    /// the different quality is linked anyway.
    /// </param>
    /// <param name="warning">Row warning text for the linked state.</param>
    /// <param name="resolvedFolder">
    /// The playlist folder, when the caller already knows it. Reading it
    /// again costs a query per track.
    /// </param>
    /// <param name="dedupEnabled">
    /// The dedup setting, when the caller already read it.
    /// </param>
    public async Task<TrackLinkOutcome> TryLinkAsync(
        TrackEntity track, MelodyBridgeDbContext db, DownloadQuality requested,
        bool pauseOnQualityMismatch, CancellationToken ct,
        DedupMatch? candidate = null, bool acceptQualityDifference = false,
        string? warning = null, string? resolvedFolder = null, bool? dedupEnabled = null)
        => await TryLinkCoreAsync(track, db, requested, pauseOnQualityMismatch, ct,
            candidate, acceptQualityDifference, warning, resolvedFolder, dedupEnabled,
            archiveTarget: null, deferArchiveExtraCopies: false);

    /// <summary>The linking pass form: the caller resolved the playlist
    /// archive target once for the whole pass and collects the extra
    /// archive copies into one batch after the loop, instead of paying
    /// the per-track resolution and refresh per linked row.</summary>
    private async Task<TrackLinkOutcome> TryLinkCoreAsync(
        TrackEntity track, MelodyBridgeDbContext db, DownloadQuality requested,
        bool pauseOnQualityMismatch, CancellationToken ct,
        DedupMatch? candidate, bool acceptQualityDifference,
        string? warning, string? resolvedFolder, bool? dedupEnabled,
        ArchiveTarget? archiveTarget, bool deferArchiveExtraCopies)
    {
        if (track.MelodyId is null) return TrackLinkOutcome.NoCandidate;
        if (!(dedupEnabled ?? await _settings.GetBoolAsync(PlaylistStore.DedupSettingKey, true, ct)))
            return TrackLinkOutcome.NoCandidate;

        candidate ??= await FindCandidateAsync(track.MelodyId, track.Id, ct, requested);
        if (candidate is null) return TrackLinkOutcome.NoCandidate;

        // The candidate is fetched without a target profile (the UI can
        // ask for one before it knows which playlist is linking). Give the
        // verdict the real requested quality here, so Describe() only says
        // "different" when it actually is.
        var qualityMatches = DedupQuality.Matches(
            candidate.ExistingFormat, candidate.ExistingBitrateKbps, requested)
            || DedupQuality.IsHigherQualityLosslessForUncappedLossy(
                candidate.ExistingFormat, requested);
        candidate = candidate with { QualityMatches = qualityMatches };

        if (!acceptQualityDifference && !qualityMatches)
        {
            if (DedupQuality.IsStrictUpgrade(
                candidate.ExistingFormat, candidate.ExistingBitrateKbps, requested))
            {
                _logger.LogInformation(
                    "Dedup upgrade for '{Title}': existing {Existing} vs requested {Requested}; downloading higher quality",
                    track.Title, candidate.Describe(), PlaylistRules.DescribeQuality(requested));
                return TrackLinkOutcome.UpgradeNeeded;
            }
            if (pauseOnQualityMismatch)
            {
                // Pause for a human: the requested quality differs from the
                // file another playlist owns. Both options are spelled out
                // for the UI; nothing is guessed, nothing is overwritten.
                track.DownloadStatus = "needs-review";
                track.DownloadError = null;
                track.Warning = $"dedup conflict: playlist wants {PlaylistRules.DescribeQuality(requested)}, "
                    + $"existing file is {candidate.Describe()}. Choose hardlink existing or download new.";
                _logger.LogInformation(
                    "Dedup conflict for '{Title}': existing {Existing} vs requested {Requested}; paused for review",
                    track.Title, candidate.Describe(), PlaylistRules.DescribeQuality(requested));
            }
            return TrackLinkOutcome.QualityMismatch;
        }

        var folder = resolvedFolder ?? await ResolvePlaylistFolderAsync(track.PlaylistEntityId, db, ct);
        if (string.IsNullOrWhiteSpace(folder)) return TrackLinkOutcome.LinkFailed;

        // Link the existing file under its own name into this playlist's
        // folder. A link failure (cross-device EXDEV, read-only target,
        // ...) leaves the row for the caller: a real download or a user
        // decision, never a silent copy.
        var linkPath = Path.Combine(folder, Path.GetFileName(candidate.ExistingPath));
        var alreadyOwnName = PlaylistRules.PathEquals(linkPath, candidate.ExistingPath);
        if (!alreadyOwnName)
        {
            // One writer per name: the decision (is the name free, may I
            // replace what is there) and the link itself happen under the
            // same lock the writers take. Without it, two linking passes
            // that picked the same free name in the same moment link over
            // each other and a row ends on the other song's bytes.
            using (var scope = await _pathLocks.AcquireAsync(linkPath, ct))
            {
                var replaceExisting = File.Exists(linkPath)
                    && !_hardLinks.SameFile(linkPath, candidate.ExistingPath)
                    && await NameIsFreeAsync(db, track, linkPath, ct);
                if (!TryHardLink(linkPath, candidate.ExistingPath, replaceExisting, out var linkFailure))
                {
                    _logger.LogInformation(
                        "Hard link for '{Title}' failed ({Source} -> {Target}): {Reason}; leaving the track for a real download",
                        track.Title, candidate.ExistingPath, linkPath, linkFailure ?? "unknown error");
                    return TrackLinkOutcome.LinkFailed;
                }
            }
        }

        track.DownloadStatus = "downloaded";
        track.IsHardLink = !alreadyOwnName;
        track.CurrentPath = linkPath;
        track.LastSeenAt = DateTime.UtcNow;
        track.Bitrate = candidate.ExistingBitrateKbps is > 0
            ? candidate.ExistingBitrateKbps
            : Audio.BitrateProbe.MeasureKbps(linkPath);
        track.MediaType = candidate.ExistingFormat;
        AudioProbe.Fill(track, linkPath);
        // The linked file was verified where it came from; no review
        // carries over, and there is no provider to avoid.
        track.ReviewKind = null;
        track.ReviewText = null;
        track.SpectrumAccepted = false;
        track.SourcePluginId = null;
        track.Warning = warning;

        await LinkArchiveAsync(track, candidate, db, ct, archiveTarget, deferArchiveExtraCopies);

        _logger.LogInformation(
            alreadyOwnName
                ? "Linked '{Title}' to its existing file name in {Folder} (zero new bytes)"
                : "Dedup: hardlinked '{Title}' from {Source} into {Target} (zero new bytes)",
            track.Title, candidate.ExistingPath, linkPath);
        return TrackLinkOutcome.Linked;
    }

    /// <summary>
    /// Links the tracks of a playlist that already exist elsewhere in the
    /// library, without a network call and without writing an unsolicited
    /// review. Called right after a playlist is added or refreshed, so a
    /// playlist whose tracks the library already holds owns its own file
    /// names (and archive copies) from the first moment; the per-track
    /// download claim then has nothing left to do for them.
    /// </summary>
    public async Task<int> LinkSharedTracksAsync(string playlistId, CancellationToken ct = default)
    {
        if (!await _settings.GetBoolAsync(PlaylistStore.DedupSettingKey, true, ct)) return 0;

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists
            .Include(p => p.Tracks)
            .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (playlist is null) return 0;

        var linked = await LinkPendingTracksAsync(playlist, db, ct);
        if (linked > 0)
        {
            await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);
            _changes?.Bump();
            _logger.LogInformation(
                "Linked {Count} shared {Word} of '{Playlist}' to existing files (zero new bytes)",
                linked, linked == 1 ? "track" : "tracks", playlist.Name);
        }
        return linked;
    }

    /// <summary>
    /// The linking pass over an already loaded playlist, in the caller's
    /// context: used by the add/refresh path and by library
    /// reconciliation, which both save the context themselves. One
    /// candidate query covers the whole playlist; only exact matches are
    /// linked, everything else stays exactly as it was.
    /// </summary>
    public async Task<int> LinkPendingTracksAsync(
        PlaylistEntity playlist, MelodyBridgeDbContext db, CancellationToken ct = default)
    {
        var pending = playlist.Tracks
            .Where(t => t.MelodyId is not null
                && !t.SkipDedup
                && t.DownloadStatus is null or "pending" or "failed")
            .ToList();
        if (pending.Count == 0) return 0;

        if (!await _settings.GetBoolAsync(PlaylistStore.DedupSettingKey, true, ct)) return 0;

        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var folder = PlaylistRules.ResolvePlaylistFolder(
            playlist, musicPath, playlistFolders);
        if (string.IsNullOrWhiteSpace(folder)) return 0;

        var preferredFormat = playlist.PreferredFormat;
        if (string.IsNullOrWhiteSpace(preferredFormat))
            preferredFormat = await _settings.GetAsync("default_quality", "auto", ct);
        var requested = PlaylistRules.ParseQuality(preferredFormat);

        var byMelodyId = await LoadCandidatesAsync(pending, ct);

        // Only a row without a database candidate needs the folder walk.
        // A playlist whose tracks are all shared with another playlist
        // must not pay for reading every tag in its folder again.
        var needsFolder = pending.Any(track =>
            !byMelodyId.TryGetValue(track.MelodyId!, out var rows)
            || PickFor(track, rows, requested) is null);
        MelodyFileIndex? folderIndex = null;
        HashSet<string>? ownedIds = null;
        HashSet<string>? ownedPaths = null;
        if (needsFolder)
        {
            var archiveRoots = PlaylistRules.SecondaryArchiveRoots(
                folder, await ArchiveRootsAsync(db, ct));
            var directIds = pending.Select(t => t.MelodyId!).ToHashSet(StringComparer.Ordinal);
            folderIndex = MelodyFileIndex.Build(folder, archiveRoots, directIds);

            // A legacy tag may still be owned by a row that survived: never
            // rewrite another song's id. The sets are loaded once per pass.
            ownedIds = (await db.Tracks.AsNoTracking()
                    .Where(t => t.MelodyId != null)
                    .Select(t => t.MelodyId!)
                    .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            ownedPaths = (await db.Tracks.AsNoTracking()
                    .Where(t => t.CurrentPath != null || t.ArchivePath != null)
                    .Select(t => new { t.CurrentPath, t.ArchivePath })
                    .ToListAsync(ct))
                .SelectMany(t => new[] { t.CurrentPath, t.ArchivePath })
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path!)
                .ToHashSet(FileRelocator.PathComparer);
        }

        var linked = 0;
        var adopted = 0;
        var rewritten = 0;
        var linkedTracks = new List<TrackEntity>();
        var heldClaims = new List<IDisposable>();
        // One archive target resolution for the whole pass: every track
        // here belongs to this playlist, so the per-track resolution in
        // the archive half would only repeat the same reads.
        var archiveTarget = await ResolveArchiveTargetAsync(playlist.Id, db, ct);
        try
        {
            foreach (var track in pending)
            {
                ct.ThrowIfCancellationRequested();

                DedupMatch? candidate = null;
                if (byMelodyId.TryGetValue(track.MelodyId!, out var rows))
                    candidate = PickFor(track, rows, requested)?.Match;

                var adoptedThisTrack = false;
                if (candidate is null && folderIndex is not null)
                {
                    var path = folderIndex.Find(track.MelodyId!);
                    if (path is null)
                    {
                        var legacy = folderIndex.FindByMetadata(
                            track.Artist, track.Title, DurationOf(track),
                            id => id is { Length: > 0 } && ownedIds!.Contains(id),
                            path => ownedPaths!.Contains(path));
                        if (legacy is not null)
                        {
                            // The file already exists and no other row owns its
                            // old id: give it the deterministic id so this and
                            // every later scan agree on which track it is.
                            TaglibHelper.WriteMelodyId(legacy, track.MelodyId!);
                            path = legacy;
                            rewritten++;
                        }
                    }

                    if (path is not null)
                    {
                        candidate = MatchFor(path);
                        adoptedThisTrack = true;
                    }
                }

                if (candidate is null) continue;

                // The same claim the download pipeline uses: a concurrent run
                // and this pass never link the same row twice; the claim stays
                // active until the batch save lands (or is released on failure).
                var previousStatus = track.DownloadStatus;
                var claim = _claims.Claim(track.Id);
                int claimed;
                try
                {
                    claimed = await SqliteDatabase.RetryBusyAsync(() => db.Tracks
                        .Where(t => t.Id == track.Id
                            && (t.DownloadStatus == null || t.DownloadStatus == "pending" || t.DownloadStatus == "failed"))
                        .ExecuteUpdateAsync(s => s.SetProperty(t => t.DownloadStatus, "in_progress"), ct), ct: ct);
                }
                catch
                {
                    claim.Dispose();
                    throw;
                }
                if (claimed != 1)
                {
                    claim.Dispose();
                    continue;
                }

                var linkedThisTrack = false;
                try
                {
                    var outcome = await TryLinkCoreAsync(track, db, requested,
                        pauseOnQualityMismatch: false, ct, candidate: candidate,
                        acceptQualityDifference: false, warning: null,
                        resolvedFolder: folder, dedupEnabled: true,
                        archiveTarget: archiveTarget,
                        deferArchiveExtraCopies: _archiveCopies is not null);
                    linkedThisTrack = outcome == TrackLinkOutcome.Linked;
                    if (linkedThisTrack)
                    {
                        linked++;
                        linkedTracks.Add(track);
                        heldClaims.Add(claim);
                        if (adoptedThisTrack) adopted++;
                    }
                }
                finally
                {
                    if (!linkedThisTrack)
                    {
                        // Leave the row exactly as it was: no review, no error.
                        await RestoreStatusAsync(db, track.Id, previousStatus);
                        claim.Dispose();
                    }
                }
            }

            // The extra archive copies the links deferred: one batch pass
            // over the linked tracks, after every primary archive in this
            // pass is on disk (the named profiles may mirror it).
            if (linkedTracks.Count > 0 && _archiveCopies is not null)
                await _archiveCopies.ArchiveExtraCopiesForTracksAsync(linkedTracks, db, ct);

            if (linked > 0 || db.ChangeTracker.HasChanges())
                await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);
        }
        finally
        {
            foreach (var held in heldClaims) held.Dispose();
        }

        if (linked > 0 || rewritten > 0)
        {
            _logger.LogInformation(
                "Linked {Count} track(s) of '{Playlist}' from existing files ({Adopted} from this folder, {Rewritten} legacy tag(s) rewritten)",
                linked, playlist.Name, adopted, rewritten);
        }
        return linked;
    }

    private static TimeSpan? DurationOf(TrackEntity track)
        => track.DurationMs is > 0
            ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
            : null;

    /// <summary>A candidate backed by one file on disk, with its measured facts.</summary>
    private static DedupMatch MatchFor(string path)
    {
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var facts = Audio.AudioFactsProbe.Probe(path);
        var format = !string.IsNullOrWhiteSpace(facts.Codec)
            ? facts.Codec.Trim().ToLowerInvariant()
            : ext;
        var bitrate = facts.BitrateKbps ?? Audio.BitrateProbe.MeasureKbps(path);
        return new(
            path,
            format,
            bitrate,
            SourcePlaylistId: null,
            // TryLinkAsync replaces this with the real quality verdict.
            QualityMatches: true);
    }

    /// <summary>The claim release: back to the status the row had before.</summary>
    private static async Task RestoreStatusAsync(
        MelodyBridgeDbContext db, int trackId, string? previousStatus)
    {
        try
        {
            await SqliteDatabase.RetryBusyAsync(() => db.Tracks.Where(t => t.Id == trackId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.DownloadStatus, previousStatus), CancellationToken.None),
                ct: CancellationToken.None);
        }
        catch (Exception)
        {
            // Best effort: the startup stale-claim recovery is the safety
            // net, and swallowing here keeps the original failure visible.
        }
    }

    /// <summary>One query for every candidate row of the pending tracks.</summary>
    private async Task<Dictionary<string, List<CandidateRow>>> LoadCandidatesAsync(
        List<TrackEntity> pending, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var melodyIds = pending.Select(t => t.MelodyId!).Distinct().ToList();
        var rows = await db.Tracks.AsNoTracking()
            .Where(t => t.MelodyId != null && melodyIds.Contains(t.MelodyId)
                && t.DownloadStatus == "downloaded"
                && t.ReviewKind == null
                && t.CurrentPath != null)
            .OrderByDescending(t => t.IsHardLink == false)
            .ThenByDescending(t => t.LastSeenAt ?? DateTime.MinValue)
            .ToListAsync(ct);

        // The eager add/refresh pass must skip archive-sitting rows just
        // like FindCandidateAsync does, or an archive copy becomes the
        // linked primary before the next reconcile can clear the pointer.
        var archiveRoots = await ArchiveRootsAsync(db, ct);
        var primaryFolders = await ResolvePlaylistFoldersByIdAsync(db, ct);
        var map = new Dictionary<string, List<CandidateRow>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (IsSecondaryArchivePath(row, archiveRoots, primaryFolders)) continue;
            if (!map.TryGetValue(row.MelodyId!, out var list))
                map[row.MelodyId!] = list = new List<CandidateRow>();
            list.Add(new CandidateRow(row.Id, ToMatch(row)));
        }
        return map;
    }

    /// <summary>A candidate row: the row id lets a pass skip the track's own row.</summary>
    private sealed record CandidateRow(int TrackId, DedupMatch Match);

    /// <summary>
    /// The highest-quality (or matching-quality when requested is given)
    /// candidate that is not this row and whose file still exists.
    /// Candidates already preserve original-over-hardlink and newest-first ordering.
    /// </summary>
    private static CandidateRow? PickFor(
        TrackEntity track, List<CandidateRow> candidates, DownloadQuality? requested = null)
    {
        return candidates
            .Where(candidate => candidate.TrackId != track.Id && File.Exists(candidate.Match.ExistingPath))
            .OrderByDescending(candidate => requested is { } req
                && (DedupQuality.Matches(candidate.Match.ExistingFormat, candidate.Match.ExistingBitrateKbps, req)
                    || DedupQuality.IsHigherQualityLosslessForUncappedLossy(candidate.Match.ExistingFormat, req)))
            .ThenByDescending(candidate => DedupQuality.QualityRank(
                candidate.Match.ExistingFormat, candidate.Match.ExistingBitrateKbps))
            .FirstOrDefault();
    }

    private static DedupMatch ToMatch(TrackEntity row)
    {
        var path = row.CurrentPath!;
        var format = !string.IsNullOrWhiteSpace(row.MediaType)
            ? row.MediaType.Trim().TrimStart('.').ToLowerInvariant()
            : Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return new(
            path,
            format,
            row.Bitrate,
            row.PlaylistEntityId,
            // Placeholder: TryLinkAsync knows the target and replaces this with
            // the real verdict.
            row.Bitrate is > 0,
            row.ArchivePath);
    }

    private async Task<string> ResolvePlaylistFolderAsync(
        string? playlistId, MelodyBridgeDbContext db, CancellationToken ct)
    {
        PlaylistEntity? playlist = null;
        if (playlistId is { Length: > 0 })
        {
            playlist = await db.Playlists.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        }
        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        return PlaylistRules.ResolvePlaylistFolder(
            playlist, musicPath, playlistFolders);
    }

    /// <summary>
    /// The archive half of a link: the copy belongs to the track, but each
    /// playlist keeps its own archive folder. When the original already
    /// has one in the format this playlist wants, its bytes are linked
    /// under this playlist's archive name instead of writing a second
    /// copy. A different format (or no copy yet) gets this playlist's own
    /// copy from its primary, so the configured format is never silently
    /// bypassed.
    /// </summary>
    private async Task LinkArchiveAsync(
        TrackEntity track, DedupMatch candidate, MelodyBridgeDbContext db, CancellationToken ct,
        ArchiveTarget? preResolvedTarget, bool deferExtraCopies)
    {
        async Task FinishAsync()
        {
            if (_archiveCopies is not null && !deferExtraCopies)
                await _archiveCopies.ArchiveExtraCopiesAsync(track, db, ct: ct);
        }

        var archiveTarget = preResolvedTarget
            ?? await ResolveArchiveTargetAsync(track.PlaylistEntityId, db, ct);
        if (!archiveTarget.Enabled || archiveTarget.Folder is null)
        {
            track.ArchivePath = null;
            track.ArchiveSizeBytes = null;
            ClearArchiveWarning(track);
            await FinishAsync();
            return;
        }

        if (candidate.ExistingArchivePath is { Length: > 0 } existingArchive
            && File.Exists(existingArchive)
            && Path.GetExtension(existingArchive).Equals(
                ArchiveCopier.TargetExtension(track.CurrentPath ?? existingArchive, archiveTarget.Format),
                StringComparison.OrdinalIgnoreCase))
        {
            var archiveFileName = Path.GetFileName(existingArchive);
            var archiveLink = Path.Combine(archiveTarget.Folder, archiveFileName);
            // One writer per name, the same rule the archive copy follows:
            // the second worker waits and then sees what the first one
            // left there.
            var linked = false;
            using (var scope = await _pathLocks.AcquireAsync(archiveLink, ct))
            {
                var replaceExisting = !PlaylistRules.PathEquals(archiveLink, existingArchive)
                    && File.Exists(archiveLink)
                    && !_hardLinks.SameFile(archiveLink, existingArchive)
                    && await NameIsFreeAsync(
                        db, track, archiveLink, ct, allowPrimaryOwner: false);
                if (PlaylistRules.PathEquals(archiveLink, existingArchive)
                    || TryHardLink(archiveLink, existingArchive, replaceExisting, out _))
                {
                    track.ArchivePath = archiveLink;
                    track.ArchiveSizeBytes = FileSizeOf(archiveLink);
                    linked = true;
                }
            }
            if (linked)
            {
                await FinishAsync();
                return;
            }
        }
        await ArchiveDownloadedTrackCoreAsync(track, db, ct, preResolvedTarget, deferExtraCopies);
    }

    /// <summary>
    /// Produces the secondary archive copy of a just-downloaded track:
    /// the playlist's archive folder (its own override or the app-wide
    /// default plus a folder named after the playlist), a plain copy for
    /// format auto, a local ffmpeg transcode otherwise. A playlist with
    /// the archive switched off, or no archive path anywhere, gets no
    /// copy and no archive path. Never throws and never touches the
    /// primary: a failed archive becomes a track warning the next run can
    /// repair, while the download stays "downloaded". Runs after the
    /// integrity gate, so the archive path persists with the track row in
    /// the same SaveChanges.
    /// </summary>
    public Task<ArchiveOutcome> ArchiveDownloadedTrackAsync(
        TrackEntity track, MelodyBridgeDbContext db, CancellationToken ct)
        => ArchiveDownloadedTrackCoreAsync(track, db, ct, targetOverride: null, deferExtraCopies: false);

    private async Task<ArchiveOutcome> ArchiveDownloadedTrackCoreAsync(
        TrackEntity track, MelodyBridgeDbContext db, CancellationToken ct,
        ArchiveTarget? targetOverride, bool deferExtraCopies)
    {
        async Task<ArchiveOutcome> FinishAsync(ArchiveOutcome outcome)
        {
            // The default archive is the named profiles' source when a
            // Jellyfin connection mirrors it, so it must be on disk first.
            // A deferring pass runs the extra copies in one batch after
            // every primary archive in the pass is on disk, which keeps
            // that ordering.
            if (_archiveCopies is not null && !deferExtraCopies)
                await _archiveCopies.ArchiveExtraCopiesAsync(track, db, ct: ct);
            return outcome;
        }

        var target = targetOverride
            ?? await ResolveArchiveTargetAsync(track.PlaylistEntityId, db, ct);
        if (!target.Enabled || target.Folder is null)
        {
            // No archive target (or the playlist switched it off): clear
            // a stale archive path and verdict from an earlier
            // configuration so the UI never shows a file or a problem
            // that no longer belongs to this setup.
            track.ArchivePath = null;
            track.ArchiveSizeBytes = null;
            ClearArchiveWarning(track);
            return await FinishAsync(ArchiveOutcome.Skipped);
        }

        // The copy lands on the primary's name, or the next free variant
        // when another song already owns that name in a flat archive
        // folder. The name decision and the write happen under the same
        // lock, so a second worker sees what the first one left.
        var preferredPath = ArchiveCopier.TargetPath(track.CurrentPath!, target.Folder, target.Format);
        var resolution = await ResolveNameAsync(db, track, preferredPath, ct);
        if (resolution is null)
        {
            SetArchiveWarning(track,
                $"no free archive name for {Path.GetFileName(preferredPath)}; "
                + "the folder holds too many songs with this name");
            _logger.LogInformation(
                "Archive copy for '{Title}' skipped: every archive name for {Path} is taken",
                track.Title, preferredPath);
            return await FinishAsync(ArchiveOutcome.Failed);
        }
        using var nameLock = resolution.Value.Lock;
        var targetPath = resolution.Value.Path;

        // The same song already wrote this file (a duplicate playlist row,
        // a hardlink twin, or the same recording from another platform).
        // Adopt it instead of transcoding the same bytes again, but check
        // it first: an unverified copy stays unverified, and a real defect
        // is rebuilt below.
        if (File.Exists(targetPath)
            && !PlaylistRules.PathEquals(targetPath, track.CurrentPath!))
        {
            var existingId = ReadMelodyId(targetPath);
            if (!string.IsNullOrEmpty(existingId)
                && (string.Equals(existingId, track.MelodyId, StringComparison.Ordinal)
                    || await TrackFileNamePolicy.IsSameSongCopyAsync(
                        db, track, existingId, _hardLinks, ct)))
            {
                var integrity = VerifyArchiveCopy(track, targetPath);
                if (integrity.Ok)
                {
                    track.ArchivePath = targetPath;
                    track.ArchiveSizeBytes = FileSizeOf(targetPath);
                    ClearArchiveWarning(track);
                    nameLock.Dispose();
                    return await FinishAsync(ArchiveOutcome.Written);
                }
                if (integrity.ToolMissing || integrity.ToolFailed)
                {
                    track.ArchivePath = targetPath;
                    track.ArchiveSizeBytes = FileSizeOf(targetPath);
                    SetArchiveWarning(track,
                        $"archive copy unverified: {integrity.Reason}");
                    nameLock.Dispose();
                    return await FinishAsync(ArchiveOutcome.Written);
                }
            }
        }

        var result = ArchiveCopier.Copy(
            track.CurrentPath!, target.Folder, target.Format,
            melodyId: track.MelodyId,
            title: track.Title, artist: track.Artist, album: track.Album,
            trackNumber: (uint?)(track.Position + 1),
            expectedDuration: track.DurationMs is > 0
                ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
                : null,
            targetPath: targetPath,
            albumArtist: track.AlbumArtist,
            lyrics: track.Lyrics,
            isrc: track.Isrc,
            recordingMbid: track.RecordingMbid);

        if (result.Ok)
        {
            track.ArchivePath = result.ArchivePath;
            // The app just wrote that file, so it knows its size: the
            // Library page does not have to stat every archive copy again.
            track.ArchiveSizeBytes = FileSizeOf(result.ArchivePath);
            if (result.Unverified)
            {
                // The file is there but ffprobe could not check it. Say
                // so; the archive retry checks it again.
                SetArchiveWarning(track, $"archive copy unverified: {result.Reason}");
            }
            else
            {
                ClearArchiveWarning(track);
            }
            nameLock.Dispose();
            return await FinishAsync(ArchiveOutcome.Written);
        }

        // Failure isolation: the primary download stands. The copier writes
        // through a temp file, so a failed rebuild leaves an earlier archive
        // (same target or the previous format's file) untouched. Keep the
        // row pointing at it when it is still on disk: the UI, the delete
        // impact and the delete-files action must still see that file.
        var keptPrevious = new[] { result.ArchivePath, track.ArchivePath }
            .FirstOrDefault(path => !string.IsNullOrWhiteSpace(path)
                && File.Exists(path)
                && !PlaylistRules.PathEquals(path, track.CurrentPath));
        track.ArchivePath = keptPrevious;
        var failure = keptPrevious is null
            ? $"archive copy failed: {result.Reason}"
            : $"archive copy failed: {result.Reason} (the previous copy was kept)";
        SetArchiveWarning(track, failure);
        nameLock.Dispose();
        return await FinishAsync(ArchiveOutcome.Failed);
    }

    /// <summary>
    /// Replaces the default archive's verdict on the track warning. The
    /// old verdict is stale once a new attempt has an answer, and a
    /// reconciliation can run the same attempt again.
    /// </summary>
    private static void SetArchiveWarning(TrackEntity track, string segment)
    {
        var kept = WithoutArchiveVerdict(track.Warning).ToList();
        kept.Add(segment);
        track.Warning = string.Join("; ", kept);
    }

    /// <summary>Removes the default archive's old verdict after a verified copy.</summary>
    private static void ClearArchiveWarning(TrackEntity track)
    {
        if (string.IsNullOrWhiteSpace(track.Warning)) return;
        var kept = WithoutArchiveVerdict(track.Warning).ToList();
        track.Warning = kept.Count == 0 ? null : string.Join("; ", kept);
    }

    private static IEnumerable<string> WithoutArchiveVerdict(string? warning)
        => (warning ?? string.Empty)
            .Split("; ", StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("archive copy failed:", StringComparison.Ordinal)
                && !part.StartsWith("archive copy unverified:", StringComparison.Ordinal)
                // The legacy wording from before the split, plus the
                // "no archive copy was made" tail it carried. Older rows
                // repeated it on every pass; cleaning it here lets one
                // retry heal them.
                && !part.StartsWith("another track already owns the archive file", StringComparison.Ordinal)
                && !string.Equals(part, "no archive copy was made", StringComparison.Ordinal));

    /// <summary>
    /// Checks an existing archive file against its primary with the same
    /// window the copier uses: the primary's measured length is the
    /// yardstick.
    /// </summary>
    private static IntegrityResult VerifyArchiveCopy(TrackEntity track, string path)
    {
        var primaryDuration = FileIntegrity.MeasureDuration(track.CurrentPath!);
        var tolerance = primaryDuration is { } source
            ? TimeSpan.FromSeconds(Math.Max(2, source.TotalSeconds * 0.02))
            : (TimeSpan?)null;
        return FileIntegrity.Check(path, primaryDuration, tolerance);
    }

    /// <summary>
    /// The playlist's effective archive target: whether the archive is on,
    /// which folder (own override or the app-wide path plus a folder named
    /// after the playlist) and which format (own override or the app-wide
    /// default).
    /// </summary>
    private sealed record ArchiveTarget(bool Enabled, string? Folder, string? Format);

    private async Task<ArchiveTarget> ResolveArchiveTargetAsync(
        string? playlistId, MelodyBridgeDbContext db, CancellationToken ct)
    {
        PlaylistEntity? playlist = null;
        if (playlistId is { Length: > 0 })
        {
            playlist = await db.Playlists.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        }
        // Downloads is temporary storage: archive copies are disabled on it.
        // It only gets the managed Jellyfin link, never the global archive path.
        if (playlist is { IsSystemDownloads: true })
            return new ArchiveTarget(false, null, null);

        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var downloadFolder = PlaylistRules.ResolvePlaylistFolder(
            playlist, musicPath, playlistFolders);

        var selection = PlaylistArchiveSelection.Parse(playlist?.ArchiveProfileIds);
        if (selection is null && playlist is { ArchiveEnabled: false })
            return new ArchiveTarget(false, null, null);

        var legacySelected = selection is null
            ? playlist is not null
            : selection.Contains(PlaylistArchiveSelection.LegacyId, StringComparer.Ordinal);
        var defaultSelected = selection is null
            ? playlist is not null
            : selection.Contains(PlaylistArchiveSelection.DefaultId, StringComparer.Ordinal);
        if (selection is not null && !legacySelected && !defaultSelected)
            return new ArchiveTarget(false, null, null);

        var globalPath = await _settings.GetAsync("archive_path", "", ct);
        // Legacy keeps its old folder and format. A selected default archive
        // uses the app-wide folder and format. If both are selected, the
        // legacy override wins, exactly as it did before the migration.
        var useLegacy = legacySelected;
        var folder = PlaylistRules.ResolveArchiveFolder(
            useLegacy ? playlist?.ArchiveDirectory : null,
            globalPath, playlist?.Name, playlistFolders);
        if (!string.IsNullOrWhiteSpace(downloadFolder))
        {
            var selfRoot = useLegacy && !string.IsNullOrWhiteSpace(playlist?.ArchiveDirectory)
                ? playlist!.ArchiveDirectory!
                : globalPath;
            if (!string.IsNullOrWhiteSpace(selfRoot)
                && PlaylistRules.PathIsUnder(downloadFolder, new[] { selfRoot }))
            {
                return new ArchiveTarget(false, null, null);
            }
        }
        var format = useLegacy && !string.IsNullOrWhiteSpace(playlist?.ArchiveFormat)
            ? playlist!.ArchiveFormat!
            : await _settings.GetAsync("archive_format", "auto", ct);
        return new ArchiveTarget(true, folder.Length == 0 ? null : folder, format);
    }

    /// <summary>
    /// True when a copy or a link may take this name. The database says
    /// which rows claim the name. The same song may share one archive
    /// copy, and a hardlink twin is the same bytes even when the source
    /// ids differ. A different song keeps its file, and an archive copy
    /// never takes another track's primary.
    /// </summary>
    private Task<bool> NameIsFreeAsync(
        MelodyBridgeDbContext db, TrackEntity track, string path,
        CancellationToken ct, bool allowPrimaryOwner = true)
        => TrackFileNamePolicy.IsFreeAsync(
            db, track, path, _hardLinks, allowPrimaryOwner, ct);

    /// <summary>
    /// Picks the archive name for this track and holds its lock until the
    /// caller disposes it. The lock is always taken on the preferred name
    /// first, so two writers that want the same song serialize on the same
    /// lock even when one of them ends up on a numbered variant. Returns
    /// null when every variant is taken.
    /// </summary>
    private async Task<(string Path, IDisposable Lock)?> ResolveNameAsync(
        MelodyBridgeDbContext db, TrackEntity track, string preferredPath, CancellationToken ct)
    {
        var nameLock = await _pathLocks.AcquireAsync(preferredPath, ct);
        try
        {
            var resolved = await TrackFileNamePolicy.ResolveArchiveAsync(
                db, track, preferredPath, _hardLinks, ct);
            if (resolved is null)
            {
                nameLock.Dispose();
                return null;
            }
            return (resolved.Path, nameLock);
        }
        catch
        {
            nameLock.Dispose();
            throw;
        }
    }

    /// <summary>Size of a file the linker just made or found, or null when it
    /// cannot be read. The archive row keeps it so the Library page does not
    /// stat every copy on every visit.</summary>
    private static long? FileSizeOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The MELODY_ID in a file, or null when it has none.</summary>
    private static string? ReadMelodyId(string path)
    {
        try
        {
            return TaglibHelper.ReadMelodyId(path);
        }
        catch
        {
            // A file that cannot be read carries no id we can judge by.
            return null;
        }
    }

    /// <summary>One hard link, best effort: false on any link failure.
    /// The failure family is wider than IOException: read-only targets and
    /// unsupported filesystems surface as UnauthorizedAccessException or
    /// NotSupportedException, and none of them may take the caller down.</summary>
    public bool TryHardLink(string linkPath, string targetPath)
        => TryHardLink(linkPath, targetPath, replaceExisting: false, out _);

    /// <summary>
    /// The same link attempt, with the OS failure spelled out. A pending
    /// row often finds its own file already in place, or an earlier pass
    /// already made this exact link; that is success, not EEXIST. The
    /// caller decides whether an existing name may be replaced, after
    /// checking that no other row still points at it.
    /// </summary>
    public bool TryHardLink(
        string linkPath, string targetPath, bool replaceExisting, out string? failure)
    {
        failure = null;
        try
        {
            if (File.Exists(linkPath))
            {
                if (_hardLinks.SameFile(linkPath, targetPath))
                    return true;
                if (!replaceExisting)
                    throw new IOException($"destination already exists: {linkPath}");
                File.Delete(linkPath);
            }
            var folder = Path.GetDirectoryName(linkPath);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            _hardLinks.Create(linkPath, targetPath);
            return true;
        }
        catch (Exception ex)
        {
            // A concurrent attempt may have made the link between the
            // check and Create; accept the desired end state.
            if (File.Exists(linkPath) && _hardLinks.SameFile(linkPath, targetPath))
                return true;
            failure = ex.Message;
            return false;
        }
    }

    /// <summary>The same attempt without the replacement decision.</summary>
    public bool TryHardLink(string linkPath, string targetPath, out string? failure)
        => TryHardLink(linkPath, targetPath, replaceExisting: false, out failure);
}

/// <summary>What a linking attempt did with the row.</summary>
public enum TrackLinkOutcome
{
    /// <summary>The row now points at its own file name in its folder.</summary>
    Linked,
    /// <summary>No copy elsewhere, or dedup is off, or no melody id.</summary>
    NoCandidate,
    /// <summary>A copy exists, but its quality does not satisfy the request.</summary>
    QualityMismatch,
    /// <summary>A lower-quality copy exists, so the playlist should automatically download a higher-quality upgrade.</summary>
    UpgradeNeeded,
    /// <summary>A copy exists, but its bytes could not be linked here.</summary>
    LinkFailed,
}
