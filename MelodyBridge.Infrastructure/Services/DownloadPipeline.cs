using MelodyBridge.Core;
using MelodyBridge.Core.Logging;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// The per-track download pipeline: claim, dedup, waterfall, tagging,
/// integrity gate, archive copy and the final status write. This is where
/// the store's download logic lives; the store itself only delegates.
/// </summary>
internal sealed class DownloadPipeline
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly IDownloadManager _downloadManager;
    private readonly SettingsStore _settings;
    private readonly TrackLinker _linker;
    private readonly IsrcResolver? _isrcResolver;
    private readonly CoverArtFetcher? _coverArt;
    private readonly LyricsResolver? _lyrics;
    private readonly ILogger _logger;
    private readonly Func<VerificationOptions> _verification;
    private readonly DataChangeTracker _changes;
    private readonly ITrackClaimRegistry _claims;
    private readonly PathLockTable _pathLocks;
    private readonly IRowClaimer _rowClaims;
    private readonly DownloadThrottle? _throttle;
    private readonly ArchiveCopyService? _archiveCopies;
    private readonly DownloadsLibraryService? _downloadsLibrary;

    public DownloadPipeline(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        IDownloadManager downloadManager,
        SettingsStore settings,
        TrackLinker linker,
        IsrcResolver? isrcResolver,
        CoverArtFetcher? coverArt,
        LyricsResolver? lyrics,
        ILogger logger,
        Func<VerificationOptions> verification,
        DataChangeTracker? changes = null,
        ITrackClaimRegistry? claims = null,
        PathLockTable? pathLocks = null,
        IRowClaimer? rowClaims = null,
        DownloadThrottle? throttle = null,
        ArchiveCopyService? archiveCopies = null,
        DownloadsLibraryService? downloadsLibrary = null)
    {
        _dbFactory = dbFactory;
        _downloadManager = downloadManager;
        _settings = settings;
        _linker = linker;
        _isrcResolver = isrcResolver;
        _coverArt = coverArt;
        _lyrics = lyrics;
        _logger = logger;
        _verification = verification;
        _changes = changes ?? new DataChangeTracker();
        // The claims that are live in this process. A batch that starts
        // while a single-track download is running must not mistake that
        // download for a crashed one.
        _claims = claims ?? new LiveTrackClaims();
        // One writer per file name, shared with the linker, so a delete
        // never pulls a file away from a worker that is writing it.
        _pathLocks = pathLocks ?? PathLockTable.Shared;
        _throttle = throttle;
        _archiveCopies = archiveCopies;
        _downloadsLibrary = downloadsLibrary;
        // One claimer per pipeline: who reads pending rows and flips one
        // to in-progress atomically. The default reads the real rows.
        _rowClaims = rowClaims ?? new RowClaimer(_dbFactory, _claims);
    }

    /// <summary>
    /// Download every track of a playlist that has no local file yet, into the
    /// playlist's TargetDirectory (or override). Updates DownloadStatus/
    /// CurrentPath per track as it goes. Returns (downloaded, failed).
    ///
    /// Tracks are claimed one at a time (atomically, status pending ->
    /// in_progress) so several concurrent callers never race on the same
    /// track: that is what makes the coordinator's max-concurrent
    /// workers safe.
    /// </summary>
    public async Task<(int downloaded, int failed)> DownloadMissingAsync(
        string playlistId, string? outputDirectoryOverride = null, int limit = int.MaxValue, CancellationToken ct = default)
    {
        // Prologue: read the run-wide settings (folder, format) once, then
        // let go of the context. Each track below runs in its own fresh
        // context so nothing stale survives between claims.
        string dir, playlistName, preferredFormat;
        bool strict, allowContainerChange;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var entity = await db.Playlists.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == playlistId, ct)
                ?? throw new InvalidOperationException($"Playlist '{playlistId}' not found");

            // Folder precedence: an explicit override wins outright;
            // otherwise the playlist's own folder under the default music
            // path (one subfolder per playlist, so dedup links and archive
            // copies stay separated per playlist).
            var musicPath = await _settings.GetAsync("music_path", "/music", ct);
            var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
            dir = outputDirectoryOverride is not null
                ? outputDirectoryOverride
                : PlaylistRules.ResolvePlaylistFolder(entity, musicPath, playlistFolders);
            if (string.IsNullOrWhiteSpace(dir))
                throw new InvalidOperationException(
                    "No download folder configured. Set one in the playlist settings.");
            playlistName = entity.Name;
            preferredFormat = entity.PreferredFormat;
            if (string.IsNullOrWhiteSpace(preferredFormat))
                preferredFormat = await _settings.GetAsync("default_quality", "auto", ct);
            strict = entity.StrictQuality;
            allowContainerChange = entity.AllowContainerChange;
        }

        var downloaded = 0;
        var failed = 0;
        var verification = _verification();
        var primaryQuality = PlaylistRules.ParseQuality(
            string.IsNullOrWhiteSpace(preferredFormat) ? "auto" : preferredFormat);
        // Tracks already attempted in this call: failed tracks stay
        // claimable (so later runs retry them), but never twice in one call.
        var attempted = new HashSet<int>();

        for (var attempt = 0; attempt < limit; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // The claim scope covers the claim and the download: the row
            // is in_progress and the registry knows it, so nothing can
            // read the row as a leftover from a crashed run.
            var (claim, lostRace) = await _rowClaims.ClaimNextPendingAsync(playlistId, attempted, ct);
            if (claim is null)
            {
                // Another caller just won the row that was picked here:
                // that is not the end of the work, the playlist may hold
                // more rows. The runner looks again (the attempt counter
                // eats one slot for the race, which is what keeps this
                // loop bounded).
                if (lostRace) continue;
                break; // nothing left to claim
            }
            using var claimScope = claim;

            var result = await DownloadClaimedTrackAsync(
                claim.Id, dir, primaryQuality, strict, allowContainerChange, verification, ct,
                preserveLocalOnFailure: claim.PreserveLocalOnFailure);
            if (result == "downloaded") downloaded++;
            else if (result == "failed") failed++;
            // "needs-review" tracks are neither downloaded nor failed:
            // they wait for the user's dedup decision and the run moves on.
        }

        _logger.LogInformation("Download run for '{Playlist}' ({Quality}): {Downloaded} downloaded, {Failed} failed",
            playlistName, preferredFormat, downloaded, failed);

        return (downloaded, failed);
    }

    /// <summary>
    /// Downloads exactly one track (the per-track button). Claims that
    /// track atomically, runs the same pipeline as a full run, and
    /// returns "downloaded", "failed" or "claimed-by-another-run",
    /// never touching any other track of the playlist.
    /// </summary>
    public async Task<string> DownloadTrackAsync(
        int trackId, CancellationToken ct = default, bool avoidLastProvider = false,
        DownloadQuality? qualityOverride = null, bool? strictOverride = null,
        DownloadPriority priority = DownloadPriority.Normal)
    {
        using var slot = _throttle is null ? null : await _throttle.AcquireAsync(priority, ct);
        int id;
        string? avoidPluginId = null;
        string dir;
        DownloadQuality primary;
        bool strict, allowContainerChange;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var track = await db.Tracks.AsNoTracking()
                .FirstOrDefaultAsync(t => t.Id == trackId, ct);
            if (track is null) return "not-found";
            id = track.Id;

            if (avoidLastProvider && track.DownloadStatus == "failed"
                && !string.IsNullOrWhiteSpace(track.MelodyId))
            {
                avoidPluginId = _downloadManager.LastAttemptedPluginId(track.MelodyId);
            }

            var playlist = await db.Playlists.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == track.PlaylistEntityId, ct);
            var musicPath = await _settings.GetAsync("music_path", "/music", ct);
            var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
            dir = PlaylistRules.ResolvePlaylistFolder(playlist, musicPath, playlistFolders);
            var preferredFormat = playlist?.PreferredFormat ?? "";
            if (string.IsNullOrWhiteSpace(preferredFormat))
                preferredFormat = await _settings.GetAsync("default_quality", "auto", ct);
            primary = qualityOverride ?? PlaylistRules.ParseQuality(preferredFormat);
            strict = strictOverride ?? playlist?.StrictQuality ?? true;
            allowContainerChange = playlist?.AllowContainerChange ?? true;
        }
        if (string.IsNullOrWhiteSpace(dir))
            throw new InvalidOperationException(
                "No download folder configured. Set one in the playlist settings.");

        // Claim exactly this track: same conditional UPDATE as the
        // full-run claim, so a single-track click and a running batch
        // never download the same track twice. The claim is registered
        // before the row is claimed, so a batch that starts right now
        // sees a live download and leaves the row alone.
        using var claim = _claims.Claim(id);
        var preserveLocalOnFailure = false;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var claimedUpgradeable = await SqliteDatabase.RetryBusyAsync(() => db.Tracks
                .Where(t => t.Id == id && t.DownloadStatus == "upgradeable")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.DownloadStatus, "in_progress")
                    .SetProperty(t => t.AutoUpgradeAttempted, true), ct));
            if (claimedUpgradeable == 1)
            {
                preserveLocalOnFailure = true;
                _logger.LogInformation("Auto-upgrade started for track {TrackId}", id);
            }
            else
            {
                var claimed = await SqliteDatabase.RetryBusyAsync(() => db.Tracks
                    .Where(t => t.Id == id
                        && (t.DownloadStatus == null || t.DownloadStatus == "pending"
                            || t.DownloadStatus == "failed"
                            || (t.DownloadStatus == "downloaded"
                                && t.Warning != null
                                && (t.Warning.Contains("file missing on disk")
                                    || t.Warning.Contains("the file lived in the archive folder")))))
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(t => t.DownloadStatus, "in_progress"), ct));
                if (claimed != 1) return "claimed-by-another-run";
            }
        }

        // The hint is consumed by the claimed-track step, so it must be
        // on the row before that step reads it.
        if (!string.IsNullOrWhiteSpace(avoidPluginId))
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await SqliteDatabase.RetryBusyAsync(() => db.Tracks
                .Where(t => t.Id == id)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(t => t.AvoidPluginId, avoidPluginId), ct));
        }

        return await DownloadClaimedTrackAsync(
            id, dir, primary, strict, allowContainerChange, _verification(), ct,
            preserveLocalOnFailure: preserveLocalOnFailure);
    }

    /// <summary>
    /// The per-track pipeline shared by the full run and the single-track
    /// button: search, download, tag, integrity-check, write status.
    /// The caller has already claimed the track.
    /// </summary>
    private async Task<string> DownloadClaimedTrackAsync(
        int trackId, string dir, DownloadQuality primary,
        bool strict, bool allowContainerChange, VerificationOptions verification, CancellationToken ct,
        bool preserveLocalOnFailure = false)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
        // The lookup uses CancellationToken.None: a cancel arriving between
        // the claim and this call must still reach the status write below,
        // otherwise the claimed row stays in_progress forever.
        var track = await db.Tracks.FindAsync(new object[] { trackId }, CancellationToken.None);
        if (track is null) return "skipped";

        using var correlation = LogCorrelation.Begin(
            $"Track: {track.Artist ?? "Unknown artist"} - {track.Title ?? track.MelodyId ?? "Unknown track"}");

        // The retry hint is one-shot: consume it now, whatever happens
        // next, so a failed attempt never locks the provider out forever.
        var avoidPluginId = track.AvoidPluginId;
        track.AvoidPluginId = null;

        var hasExistingLocalFile = preserveLocalOnFailure
            && !string.IsNullOrWhiteSpace(track.CurrentPath)
            && File.Exists(track.CurrentPath);
        var previousWarning = track.Warning;

        if (string.IsNullOrWhiteSpace(track.Artist) || string.IsNullOrWhiteSpace(track.Title))
        {
            if (hasExistingLocalFile)
            {
                track.DownloadStatus = "upgradeable";
                track.AutoUpgradeAttempted = true;
                track.DownloadError = null;
                track.Warning = previousWarning;
                await SaveQuietlyAsync(db);
                return "upgradeable";
            }
            track.DownloadStatus = "failed";
            track.DownloadError = "missing artist/title metadata";
            // The same busy-tolerant save as every other status write: a
            // locked database must not turn a missing tag into a crash.
            await SaveQuietlyAsync(db);
            return "failed";
        }

        try
        {
            var expectedDuration = track.DurationMs is > 0
                ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
                : (TimeSpan?)null;

            // ISRC: the source may know it (Spotify account path) or not
            // (embed scrape, YouTube, CSV). The resolver fills the gap via
            // Deezer so ISRC-indexed catalogs can match exactly; the result
            // persists with the track row in the finally below.
            if (string.IsNullOrWhiteSpace(track.Isrc) && _isrcResolver is not null)
            {
                track.Isrc = await _isrcResolver.ResolveAsync(
                    track.Artist!, track.Title!, expectedDuration, ct);
            }

            // Dedup first: when the same track already exists in another
            // playlist folder, no network call is needed at all. Exact
            // quality matches hardlink instantly; a mismatch pauses the
            // track for a human decision instead of guessing.
            if (await TryDeduplicateAsync(
                    track, primary, db, ct, pauseOnQualityMismatch: !hasExistingLocalFile) is { } verdict)
            {
                if (verdict == "downloaded")
                {
                    // The publisher reads the row in its own context; the
                    // linked path and status must be on disk first.
                    await SaveQuietlyAsync(db);
                    await PublishDownloadsTrackAsync(track.Id, ct);
                }
                return verdict;
            }

            string? preferredDownloaderId = null;
            if (string.Equals(track.PlaylistEntityId, SystemPlaylists.DownloadsId, StringComparison.Ordinal))
            {
                preferredDownloaderId = await db.Playlists.AsNoTracking()
                    .Where(p => p.Id == SystemPlaylists.DownloadsId)
                    .Select(p => p.PreferredDownloaderId)
                    .FirstOrDefaultAsync(ct);
            }
            var query = new TrackQuery(track.Artist!, track.Title!, primary, expectedDuration, track.Isrc,
                track.RecordingMbid, preferredDownloaderId);
            // Strict: exactly this quality or nothing. Non-strict: the
            // manager walks the ladder the enabled plugins declare, and
            // the playlist decides whether a step may change container.
            // A "Retry" review left one provider out: the attempt honors
            // it and the provider may come back on a later plain attempt.
            var journal = new DownloadJournal();
            var path = await _downloadManager.DownloadTrackAsync(
                query, dir, track.MelodyId!,
                strict ? null : new DownloadFallback(allowContainerChange), avoidPluginId, ct,
                journal: journal);

            if (path is null)
            {
                if (hasExistingLocalFile)
                {
                    track.DownloadStatus = "upgradeable";
                    track.AutoUpgradeAttempted = true;
                    track.DownloadError = null;
                    track.Warning = string.IsNullOrWhiteSpace(previousWarning)
                        ? "Local file kept after one upgrade attempt: no higher-quality source found."
                        : previousWarning;
                    _logger.LogWarning(
                        "Auto-upgrade kept existing file for '{Artist} - {Title}': no higher-quality source found",
                        track.Artist, track.Title);
                    return "upgradeable";
                }
                track.DownloadStatus = "failed";
                // Say why: filter misses can be fixed by the user,
                // missing tracks cannot.
                track.DownloadError = _downloadManager.LastFailure(track.MelodyId!)
                    ?? "no plugin could download this track";
                return "failed";
            }

            var outcome = await CompleteDownloadAsync(
                track, db, path, expectedDuration, verification, journal, ct);
            if (outcome == "downloaded" && hasExistingLocalFile)
            {
                _logger.LogInformation(
                    "Auto-upgrade succeeded for '{Artist} - {Title}' -> {Format} {Bitrate} kbps ({Path})",
                    track.Artist, track.Title, track.MediaType, track.Bitrate, track.CurrentPath);
            }
            if (outcome != "downloaded" && hasExistingLocalFile && File.Exists(track.CurrentPath!))
            {
                track.DownloadStatus = "upgradeable";
                track.AutoUpgradeAttempted = true;
                track.DownloadError = null;
                track.Warning = string.IsNullOrWhiteSpace(previousWarning)
                    ? "Local file kept after one upgrade attempt: replacement download could not be verified."
                    : previousWarning;
                _logger.LogWarning(
                    "Auto-upgrade kept existing file for '{Artist} - {Title}': replacement download could not be verified",
                    track.Artist, track.Title);
                return "upgradeable";
            }
            return outcome;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (hasExistingLocalFile)
            {
                track.DownloadStatus = "upgradeable";
                track.AutoUpgradeAttempted = false;
                track.DownloadError = null;
                track.Warning = previousWarning;
                await SaveQuietlyAsync(db);
                throw;
            }
            // Cooperative cancel: the claim must not stick. Save with a
            // non-cancelled token, otherwise the row stays "in_progress"
            // and no later run can ever claim it again.
            track.DownloadStatus = "failed";
            track.DownloadError = "cancelled";
            await SaveQuietlyAsync(db);
            throw;
        }
        catch (OperationCanceledException)
        {
            if (hasExistingLocalFile)
            {
                track.DownloadStatus = "upgradeable";
                track.AutoUpgradeAttempted = true;
                track.DownloadError = null;
                track.Warning = previousWarning;
                return "upgradeable";
            }
            // A provider or HTTP client cancelled its own call while the
            // run is still alive. That is a failed track, not a reason to
            // stop the worker (and the rest of the run with it). The
            // failure is written here and the cancellation is passed on,
            // so the caller can retry this track once with a fresh
            // attempt: swallowing it here would cost the retry.
            track.DownloadStatus = "failed";
            track.DownloadError = "the provider cancelled the download";
            throw;
        }
        catch (Exception ex)
        {
            if (hasExistingLocalFile)
            {
                track.DownloadStatus = "upgradeable";
                track.AutoUpgradeAttempted = true;
                track.DownloadError = null;
                track.Warning = previousWarning;
                return "upgradeable";
            }
            track.DownloadStatus = "failed";
            track.DownloadError = ex.Message.Truncate(1000);
            return "failed";
        }
        finally
        {
            // A cancelled token must not swallow the status write: the
            // claimed row has to leave "in_progress" whatever happened.
            await SaveQuietlyAsync(db);
        }
    }

    /// <summary>
    /// The post-download half shared by the waterfall and a hand-picked
    /// source: write-through tags, the integrity verdict, metadata
    /// enrichment, the archive copy and the final row state. Returns
    /// "downloaded" or "failed" (corrupt bytes are deleted).
    /// </summary>
    private async Task<string> CompleteDownloadAsync(
        TrackEntity track, MelodyBridgeDbContext db, string path,
        TimeSpan? expectedDuration, VerificationOptions verification,
        DownloadJournal journal, CancellationToken ct)
    {
        // Write-through: the file always ends up with full tags,
        // whatever the plugin could or could not read from the source.
        Tagging.TaglibHelper.WriteTags(
            path,
            title: track.Title,
            artist: track.Artist,
            album: track.Album,
            albumArtist: track.AlbumArtist,
            // Position is 0-based; the tag and the UI are 1-based.
            track: (uint?)(track.Position + 1),
            lyrics: track.Lyrics);
        // The identifiers an external tool or a media server matches on.
        // A request may supply them; a source mostly does not.
        Tagging.TaglibHelper.WriteExternalIds(path, track.Isrc, track.RecordingMbid);

        // Verification, not rejection: broken bytes fail the track
        // (deleted, retried on a later run), a wrong length or an
        // inflated bitrate flags the file and keeps it, so the user
        // can keep it or retry it at another provider. DurationMs is
        // what the source platform advertised for the track.
        var integrity = Audio.FileIntegrity.Check(
            path, expectedDuration,
            expectedDuration is { } expected ? verification.ToleranceFor(expected) : null);
        if (integrity.Issue == Audio.IntegrityIssue.Corrupt && !integrity.ToolFailed)
        {
            try { System.IO.File.Delete(path); } catch { /* best effort */ }
            track.DownloadStatus = "failed";
            track.DownloadError = $"corrupt download: {integrity.Reason}";
            return "failed";
        }

        // Media-server metadata: cover art and lyrics, both optional and
        // both isolated. They run after the integrity gate so a corrupt
        // file never costs a network call.
        await EnrichMetadataAsync(track, path, ct);

        // The library's file name pattern: plugins write their own names
        // (video ids, jumo_..., dd_<guid>), which are correct but ugly in a
        // music folder. An empty pattern keeps the plugin's name.
        path = await ApplyFileNameAsync(track, path, db, ct);
        if (track.MelodyId is { Length: > 0 } melodyId)
            _downloadManager.UpdateProgressPath(melodyId, path);

        // The fresh file replaces what the row held: delete the previous
        // primary and archive copy by name first (a hardlink twin in
        // another playlist keeps its bytes), so a retry that lands under a
        // new name cannot leave orphans and the archive copy below always
        // matches this download.
        await DeleteReplacedFilesAsync(db, track, path, ct);
        track.DownloadStatus = "downloaded";
        track.CurrentPath = path;
        track.LastSeenAt = DateTime.UtcNow;
        // Fresh bytes on their own name are never a link, whatever the row
        // said about the file they replace.
        track.IsHardLink = false;
        track.Bitrate = Audio.BitrateProbe.MeasureKbps(path);
        AudioProbe.Fill(track, path);
        // The row's provider comes from this run's own journal, not from
        // the manager's shared memory: two runs of the same song must not
        // stamp each other's rows.
        track.SourcePluginId = journal.ProducingPluginId
            ?? _downloadManager.LastPluginId(track.MelodyId!);
        ApplyQualityReview(track, path, integrity, verification);
        // No ffprobe means the check could not run at all. The file is
        // kept (deleting a good download because a tool is missing is
        // worse), and the row says it was not verified.
        if (integrity.ToolMissing)
        {
            const string unverified = "could not verify the download: ffprobe is not installed";
            track.Warning = string.IsNullOrEmpty(track.Warning)
                ? unverified : $"{track.Warning}; {unverified}";
        }
        else if (integrity.ToolFailed)
        {
            const string unverified = "could not verify the download: ffprobe failed";
            track.Warning = string.IsNullOrEmpty(track.Warning)
                ? unverified : $"{track.Warning}; {unverified}";
        }
        await ArchiveDownloadedTrackAsync(track, db, ct);
        // Persist before the publisher reads the row in its own context.
        await SaveQuietlyAsync(db);
        await PublishDownloadsTrackAsync(track.Id, ct);
        return "downloaded";
    }

    /// <summary>Links a finished Downloads row and asks for a scan. The
    /// scan itself is queued inside the publisher, so a slow media server
    /// never holds the download throttle.</summary>
    private async Task PublishDownloadsTrackAsync(int trackId, CancellationToken ct)
    {
        if (_downloadsLibrary is null) return;
        try
        {
            await _downloadsLibrary.PublishTrackAsync(
                trackId, connectionId: null, fileJustChanged: true, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Managed Jellyfin library link for track {TrackId} failed; the row stays downloaded",
                trackId);
        }
    }

    /// <summary>
    /// Renames a fresh download to the library's file name pattern, inside
    /// its own folder and under the same name lock the writers take. A
    /// pattern that expands to nothing, or a file that cannot be renamed,
    /// keeps the name the plugin chose.
    /// </summary>
    private async Task<string> ApplyFileNameAsync(
        TrackEntity track, string path, MelodyBridgeDbContext db, CancellationToken ct)
    {
        var pattern = await _settings.GetAsync(
            FileNamePattern.SettingKey, FileNamePattern.Default, ct);
        var baseName = FileNamePattern.Expand(
            pattern, track.Artist, track.Title, track.Album, track.Position + 1);
        if (baseName is null) return path;

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory)) return path;
        var extension = Path.GetExtension(path);

        // Try the plain name first, then the numbered suffixes. A stat per
        // attempt is cheap; when a name looks free on case-sensitive disks
        // we also check once for a case-insensitive twin so Linux never creates
        // "Song.flac" next to "song.flac".
        Dictionary<string, string>? caseInsensitiveFiles = null;
        for (var suffix = 1; suffix < 100; suffix++)
        {
            var candidate = suffix == 1
                ? Path.Combine(directory, baseName + extension)
                : Path.Combine(directory, $"{baseName} ({suffix}){extension}");
            if (PlaylistStore.PathsEqual(candidate, path)) return path;

            using var scope = await _pathLocks.AcquireAsync(candidate, ct);
            var existing = File.Exists(candidate)
                ? candidate
                : FindCaseTwin(directory, candidate, path, ref caseInsensitiveFiles);
            if (existing is not null)
            {
                // The same track's old file, no longer owned by any row
                // (a playlist that was removed and re-added). Replacing it
                // keeps the plain name instead of creating " (2)" next to
                // it. A file another row still points at is left alone.
                if (!await IsSameTrackOrphanAsync(db, track, existing, ct)) continue;

                var backup = existing + ".mb-old-" + Guid.NewGuid().ToString("N");
                File.Move(existing, backup);
                try
                {
                    File.Move(path, candidate);
                    File.Delete(backup);
                }
                catch
                {
                    if (!File.Exists(existing)) File.Move(backup, existing);
                    throw;
                }
                _logger.LogInformation(
                    "Replaced the orphaned file of '{Title}' at {Path} instead of creating a numbered duplicate",
                    track.Title, candidate);
                return candidate;
            }
            try
            {
                File.Move(path, candidate);
                return candidate;
            }
            catch (IOException) when (suffix < 99)
            {
                // The name appeared between the check and the move: try
                // the next suffix.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(
                    "Could not rename {Path} to the file name pattern: {Reason}", path, ex.Message);
                return path;
            }
        }
        return path;
    }

    private static string? FindCaseTwin(
        string directory,
        string candidate,
        string sourcePath,
        ref Dictionary<string, string>? map)
    {
        if (OperatingSystem.IsWindows()) return null;
        if (map is null)
        {
            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var entry in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(entry);
                    if (!string.IsNullOrEmpty(name))
                        map.TryAdd(name, entry);
                }
            }
            catch
            {
                // Best effort only: fall through to exact move check.
            }
        }
        var targetName = Path.GetFileName(candidate);
        if (map.TryGetValue(targetName, out var twin) && !PlaylistStore.PathsEqual(twin, sourcePath))
            return twin;
        return null;
    }

    /// <summary>
    /// True when the path holds this track's own file (same MELODY_ID) and
    /// no other row points at it. The orphan left by a removed playlist
    /// fits; another playlist's primary or archive copy does not.
    /// </summary>
    private static async Task<bool> IsSameTrackOrphanAsync(
        MelodyBridgeDbContext db, TrackEntity track, string path, CancellationToken ct)
    {
        if (track.MelodyId is not { Length: > 0 } melodyId) return false;
        if (!string.Equals(TaglibHelper.ReadMelodyId(path), melodyId, StringComparison.Ordinal))
            return false;
        return !await db.Tracks.AsNoTracking()
            .AnyAsync(t => t.Id != track.Id
                && (t.CurrentPath == path || t.ArchivePath == path), ct);
    }

    /// <summary>
    /// Deletes the files a rerun replaced. Name-wise and reference-checked:
    /// a path another row still points at (a hardlink twin or a shared
    /// archive) survives, and a failed delete only warns on the row.
    /// </summary>
    private async Task DeleteReplacedFilesAsync(
        MelodyBridgeDbContext db, TrackEntity track, string newPath, CancellationToken ct)
    {
        var oldPaths = new[] { track.CurrentPath, track.ArchivePath }
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => !PlaylistStore.PathsEqual(p, newPath))
            .ToList();
        foreach (var oldPath in oldPaths)
        {
            if (await db.Tracks.AsNoTracking()
                .AnyAsync(t => t.Id != track.Id
                    && (t.CurrentPath == oldPath || t.ArchivePath == oldPath), ct)
                || await db.TrackArchiveCopies.AsNoTracking()
                    .AnyAsync(c => c.TrackId != track.Id && c.Path == oldPath, ct))
            {
                continue;
            }
            if (!File.Exists(oldPath)) continue;
            // The same name lock the writers take. A worker that is
            // writing this name right now keeps its file: the delete
            // waits until the writer is done.
            using var scope = await _pathLocks.AcquireAsync(oldPath, ct);
            if (!File.Exists(oldPath)) continue;
            try
            {
                File.Delete(oldPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Could not delete the replaced file {Path}: {Reason}",
                    oldPath, ex.Message);
                track.Warning = string.IsNullOrEmpty(track.Warning)
                    ? $"could not remove the previous file {oldPath}: {ex.Message}"
                    : $"{track.Warning}; could not remove the previous file {oldPath}: {ex.Message}";
            }
        }

        // The named profile copies follow the same lifecycle: the fresh
        // download recreates them below, so stale files must not survive a
        // replacement under a different name or format.
        if (_archiveCopies is not null)
            await _archiveCopies.DeleteForTrackAsync(track.Id, db, deleteFiles: true, ct);
    }

    /// <summary>
    /// Candidates every enabled plugin offers for a track, for the manual
    /// source picker. A read-only search: no claim, no row change.
    /// </summary>
    public Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(
        int trackId, CancellationToken ct = default)
        => SearchCandidatesAsync(trackId, onCandidate: null, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(
        int trackId, Action<DownloadCandidate>? onCandidate, CancellationToken ct = default)
        => (await SearchCandidatesDetailedAsync(trackId, onCandidate, ct)).Candidates;

    /// <summary>The same search, with the plugins that could not run.</summary>
    public async Task<SourceSearchOutcome> SearchCandidatesDetailedAsync(
        int trackId, Action<DownloadCandidate>? onCandidate, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == trackId, ct);
        if (track is null
            || string.IsNullOrWhiteSpace(track.Artist)
            || string.IsNullOrWhiteSpace(track.Title))
        {
            return new SourceSearchOutcome(
                Array.Empty<DownloadCandidate>(), Array.Empty<SourceSearchProblem>());
        }

        var playlist = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == track.PlaylistEntityId, ct);
        var preferred = playlist?.PreferredFormat ?? "";
        if (string.IsNullOrWhiteSpace(preferred))
            preferred = await _settings.GetAsync("default_quality", "auto", ct);
        var expectedDuration = track.DurationMs is > 0
            ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
            : (TimeSpan?)null;

        var query = new TrackQuery(
            track.Artist!, track.Title!, PlaylistRules.ParseQuality(preferred),
            expectedDuration, track.Isrc);
        return await _downloadManager.SearchCandidatesDetailedAsync(query, onCandidate, ct);
    }

    /// <summary>
    /// The exact audio facts one candidate's plugin can read before a
    /// download, for the picker's quality line. Best effort: null when
    /// the plugin cannot know or the probe fails.
    /// </summary>
    public Task<CandidateAudioQuality?> ProbeCandidateQualityAsync(
        string pluginId, string sourceUrl, CancellationToken ct = default)
        => _downloadManager.ProbeQualityAsync(pluginId, sourceUrl, ct);

    /// <summary>
    /// Downloads one candidate a human picked for a track, replacing any
    /// existing file. The pick overrides the ranking, not the pipeline:
    /// the old primary and archive are parked next to their spot while the
    /// download runs (name-wise, so a hardlink twin elsewhere survives),
    /// the row is claimed like any download, and the result goes through
    /// the same tagging, integrity, enrichment and archive steps. A pick
    /// that fails or is cancelled puts the previous copies back and points
    /// the row at them again; only a real replacement deletes them.
    /// Returns "downloaded", "failed", "claimed-by-another-run" or
    /// "not-found".
    /// </summary>
    public async Task<string> DownloadChosenTrackAsync(
        int trackId, DownloadCandidate candidate,
        IProgress<SourcePickPhase>? phases = null, CancellationToken ct = default)
    {
        using var slot = _throttle is null ? null : await _throttle.AcquireAsync(DownloadPriority.High, ct);
        int id;
        string dir, preferredFormat;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var track = await db.Tracks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == trackId, ct);
            if (track is null) return "not-found";
            id = track.Id;

            var playlist = await db.Playlists.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == track.PlaylistEntityId, ct);
            var musicPath = await _settings.GetAsync("music_path", "/music", ct);
            var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
            dir = PlaylistRules.ResolvePlaylistFolder(playlist, musicPath, playlistFolders);
            preferredFormat = playlist?.PreferredFormat ?? "";
            if (string.IsNullOrWhiteSpace(preferredFormat))
                preferredFormat = await _settings.GetAsync("default_quality", "auto", ct);
        }
        if (string.IsNullOrWhiteSpace(dir))
        {
            throw new InvalidOperationException(
                "No download folder configured. Set one in the playlist settings.");
        }

        // The pick holds the row while it runs: a batch that starts now
        // sees a live claim and leaves the track alone.
        using var claim = _claims.Claim(id);
        // The parked copies of the old files, alive across the pick.
        var parked = new List<(string Original, string Parked)>();
        await using (var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None))
        {
            var track = await db.Tracks.FindAsync(new object[] { id }, CancellationToken.None);
            if (track is null) return "not-found";

            // The old names the pick is about to replace.
            var oldPaths = new[] { track.CurrentPath, track.ArchivePath }
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Claim in one conditional UPDATE; a running batch that
            // already holds the row wins, the pick waits for a later
            // moment instead of racing it. Paths and file facts stay:
            // they describe the copies that are still the user's, and a
            // failed pick must leave the row pointing at them.
            var claimed = await db.Tracks
                .Where(t => t.Id == id && t.DownloadStatus != "in_progress")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.DownloadStatus, "in_progress")
                    .SetProperty(t => t.DownloadError, (string?)null)
                    .SetProperty(t => t.Warning, (string?)null)
                    .SetProperty(t => t.ReviewKind, (string?)null)
                    .SetProperty(t => t.ReviewText, (string?)null)
                    .SetProperty(t => t.SpectrumAccepted, false), CancellationToken.None);
            if (claimed != 1) return "claimed-by-another-run";

            // Replace: the old files move beside their spot while the pick
            // runs, name-wise. A path another row still references is a
            // shared name and is left alone. The copies parked above come
            // back when the pick fails or is cancelled, and go when a real
            // replacement committed: wiping them up front lost the track's
            // only copy whenever the pick could not produce a file.
            foreach (var path in oldPaths)
            {
                if (await db.Tracks.AsNoTracking()
                    .AnyAsync(t => t.Id != id && (t.CurrentPath == path || t.ArchivePath == path),
                        CancellationToken.None))
                {
                    continue;
                }
                if (!File.Exists(path)) continue;

                var parkingSpot = ParkingSpot(path);
                try
                {
                    File.Move(path, parkingSpot);
                    parked.Add((path, parkingSpot));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        "Could not park the old file {Path} for the picked source ({Reason}); the pick is refused",
                        path, ex.Message);
                    foreach (var (original, spot) in parked) TryRestore(original, spot);
                    track.DownloadStatus = "failed";
                    track.DownloadError = $"could not replace the existing file {path}: {ex.Message}";
                    await SaveQuietlyAsync(db);
                    return "failed";
                }
            }
        }

        string result;
        try
        {
            result = await DownloadPickedTrackAsync(id, candidate, dir, preferredFormat, phases, ct);
        }
        catch (Exception)
        {
            // Anything that unwinds around the pick (a cancelled pick, an
            // unexpected failure) puts the parked copies back: the row
            // kept its paths and facts, so the user keeps what they had.
            RestoreParked(parked);
            throw;
        }

        if (result == "downloaded")
        {
            // The replacement committed: the parked copies have no owner
            // anymore and go.
            DeleteParked(parked);
        }
        else
        {
            RestoreParked(parked);
        }
        return result;
    }

    /// <summary>
    /// The hidden spot a file waits at during a pick: a dot-name with a
    /// nonce extension, parked inside the same folder (same volume, so the
    /// move is a rename). The extension is deliberately not an audio one,
    /// so a scan that runs while the pick is going ignores it.
    /// </summary>
    private static string ParkingSpot(string path)
        => Path.Combine(
            Path.GetDirectoryName(path) ?? "",
            "." + Path.GetFileName(path) + ".mb-previous-" + Guid.NewGuid().ToString("N")[..8]);

    /// <summary>The parked copy is preferred over losing a file: restore.</summary>
    private bool TryRestore(string original, string parked)
    {
        try
        {
            File.Move(parked, original);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "Could not restore the previous file {Parked} to {Original}: {Reason}",
                parked, original, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// The pick did not produce a replacement: the parked copies still on
    /// their spot go back to their names. The row was never rewritten, so
    /// its paths and facts already describe what the user keeps.
    /// </summary>
    private void RestoreParked(List<(string Original, string Parked)> parked)
    {
        foreach (var (original, spot) in parked) TryRestore(original, spot);
    }

    /// <summary>The parked copies go once a real replacement committed.</summary>
    private void DeleteParked(List<(string Original, string Parked)> parked)
    {
        foreach (var (original, spot) in parked)
        {
            try { File.Delete(spot); }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Could not remove the parked copy {Parked} after the pick replaced {Original}: {Reason}",
                    spot, original, ex.Message);
            }
        }
    }

    /// <summary>
    /// The claimed half of a hand-picked download: builds the query,
    /// downloads exactly the chosen candidate and runs the shared
    /// post-download steps.
    /// </summary>
    private async Task<string> DownloadPickedTrackAsync(
        int trackId, DownloadCandidate candidate, string dir, string preferredFormat,
        IProgress<SourcePickPhase>? phases, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
        var track = await db.Tracks.FindAsync(new object[] { trackId }, CancellationToken.None);
        if (track is null) return "skipped";

        if (string.IsNullOrWhiteSpace(track.Artist) || string.IsNullOrWhiteSpace(track.Title))
        {
            track.DownloadStatus = "failed";
            track.DownloadError = "missing artist/title metadata";
            // The same busy-tolerant save as every other status write: a
            // locked database must not turn a missing tag into a crash.
            await SaveQuietlyAsync(db);
            return "failed";
        }

        try
        {
            var primary = PlaylistRules.ParseQuality(preferredFormat);
            var expectedDuration = track.DurationMs is > 0
                ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
                : (TimeSpan?)null;
            string? preferredDownloaderId = null;
            if (string.Equals(track.PlaylistEntityId, SystemPlaylists.DownloadsId, StringComparison.Ordinal))
            {
                preferredDownloaderId = await db.Playlists.AsNoTracking()
                    .Where(p => p.Id == SystemPlaylists.DownloadsId)
                    .Select(p => p.PreferredDownloaderId)
                    .FirstOrDefaultAsync(ct);
            }
            var query = new TrackQuery(track.Artist!, track.Title!, primary, expectedDuration, track.Isrc,
                track.RecordingMbid, preferredDownloaderId);

            phases?.Report(SourcePickPhase.Downloading);
            var path = await _downloadManager.DownloadCandidateAsync(
                candidate, query, dir, track.MelodyId!, ct);
            if (path is null)
            {
                track.DownloadStatus = "failed";
                track.DownloadError = _downloadManager.LastFailure(track.MelodyId!)
                    ?? $"'{candidate.PluginName}' produced nothing for this pick";
                return "failed";
            }

            phases?.Report(SourcePickPhase.Verifying);

            // A picked download is always produced by the candidate's
            // plugin: that fact lands on the row through its own journal.
            var journal = new DownloadJournal { ProducingPluginId = candidate.PluginId };
            return await CompleteDownloadAsync(
                track, db, path, expectedDuration, _verification(), journal, ct);
        }
        catch (OperationCanceledException)
        {
            track.DownloadStatus = "failed";
            track.DownloadError = "cancelled";
            await SaveQuietlyAsync(db);
            throw;
        }
        catch (Exception ex)
        {
            track.DownloadStatus = "failed";
            track.DownloadError = ex.Message.Truncate(1000);
            return "failed";
        }
        finally
        {
            await SaveQuietlyAsync(db);
        }
    }

    /// <summary>
    /// Fills the two metadata extras a downloaded file can carry: the cover
    /// art and the lyrics. Both are best effort: a missing fetcher, a
    /// missing URL, a timeout or a miss leaves the file exactly as it was,
    /// and nothing here can fail the track.
    /// </summary>
    private async Task EnrichMetadataAsync(TrackEntity track, string path, CancellationToken ct)
    {
        try
        {
            if (_coverArt is not null
                && !string.IsNullOrWhiteSpace(track.CoverUrl)
                && !Tagging.TaglibHelper.HasPictures(path))
            {
                var cover = await _coverArt.FetchAsync(track.CoverUrl, ct);
                if (cover is { Length: > 0 })
                    Tagging.TaglibHelper.WriteTags(path, coverArt: cover);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Cover embed failed for '{Title}'", track.Title);
        }

        try
        {
            if (_lyrics is not null
                && string.IsNullOrWhiteSpace(track.Lyrics)
                && !string.IsNullOrWhiteSpace(track.Title))
            {
                var lyrics = await _lyrics.ResolveAsync(
                    track.Artist, track.Title, track.Album,
                    track.DurationMs is > 0 ? TimeSpan.FromMilliseconds(track.DurationMs.Value) : null,
                    ct);
                if (!string.IsNullOrWhiteSpace(lyrics))
                {
                    track.Lyrics = lyrics;
                    Tagging.TaglibHelper.WriteTags(path, lyrics: lyrics);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lyrics embed failed for '{Title}'", track.Title);
        }
    }

    /// <summary>
    /// SaveChanges that survives a cancelled caller token and a short
    /// overlap with another writer. A write that still fails leaves the
    /// row in its claimed state; the next run's stale-claim recovery is
    /// the safety net, so this never takes the run down.
    /// </summary>
    private async Task SaveQuietlyAsync(MelodyBridgeDbContext db)
    {
        try
        {
            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await db.SaveChangesAsync(CancellationToken.None);
                return true;
            });
            _changes.Bump();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not persist track status after the download attempt");
        }
    }

    /// <summary>
    /// The dedup decision for one claimed track, made before any network
    /// call: an exact quality match links the existing file into this
    /// playlist's folder (and its archive, see <see cref="TrackLinker"/>),
    /// a quality mismatch pauses the track as "needs-review" with the
    /// conflict spelled out, and no usable existing file (or dedup off, or
    /// a cross-device link) returns null so the normal waterfall runs.
    /// </summary>
    private async Task<string?> TryDeduplicateAsync(
        TrackEntity track, DownloadQuality quality, MelodyBridgeDbContext db,
        CancellationToken ct, bool pauseOnQualityMismatch = true)
    {
        // A user decision to download a fresh copy trumps the conflict:
        // consume the one-shot flag and let the waterfall run.
        if (track.SkipDedup)
        {
            track.SkipDedup = false;
            return null;
        }

        return await _linker.TryLinkAsync(track, db, quality, pauseOnQualityMismatch, ct) switch
        {
            TrackLinkOutcome.Linked => "downloaded",
            TrackLinkOutcome.QualityMismatch => "needs-review",
            // No usable existing file or an impossible link: download.
            _ => null,
        };
    }

    /// <summary>
    /// Tries to satisfy one row from a file another playlist already has.
    /// Used by the global attention page for a selected failed track: no
    /// network call, no quality review, and false when no usable copy
    /// exists.
    /// </summary>
    public async Task<bool> LinkTrackAsync(int trackId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks.FindAsync(new object[] { trackId }, ct);
        if (track is null || track.MelodyId is null) return false;
        if (!string.IsNullOrWhiteSpace(track.CurrentPath) && File.Exists(track.CurrentPath))
            return false;

        var playlist = track.PlaylistEntityId is { Length: > 0 } playlistId
            ? await db.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == playlistId, ct)
            : null;
        var preferred = playlist?.PreferredFormat;
        if (string.IsNullOrWhiteSpace(preferred))
            preferred = await _settings.GetAsync("default_quality", "auto", ct);
        var quality = PlaylistRules.ParseQuality(preferred);

        var outcome = await _linker.TryLinkAsync(
            track, db, quality, pauseOnQualityMismatch: false, ct);
        if (outcome != TrackLinkOutcome.Linked) return false;

        track.DownloadError = null;
        track.AvoidPluginId = null;
        await db.SaveChangesAsync(ct);
        _changes.Bump();
        return true;
    }

    /// <summary>See <see cref="TrackLinker.FindCandidateAsync"/>.</summary>
    public Task<DedupMatch?> FindDedupCandidateAsync(
        string melodyId, int excludingTrackId, CancellationToken ct = default)
        => _linker.FindCandidateAsync(melodyId, excludingTrackId, ct);

    /// <summary>
    /// Resolves a paused dedup conflict the way the user picked.
    /// "download-new": clears the pause so the next run downloads a
    /// fresh file in the playlist's own quality. "hardlink-existing":
    /// links the other playlist's file as-is, accepting that this one
    /// track differs from the playlist's target quality.
    /// Returns false when the track is not in review or the existing
    /// file vanished meanwhile.
    /// </summary>
    public async Task<bool> ResolveReviewAsync(int trackId, bool hardlinkExisting, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks.FindAsync(new object[] { trackId }, ct);
        if (track is null || track.DownloadStatus != "needs-review" || track.MelodyId is null)
            return false;

        if (!hardlinkExisting)
        {
            track.DownloadStatus = "pending";
            // The next attempt must skip dedup: the user chose a fresh
            // file and the alternative is the same pause again.
            track.SkipDedup = true;
            track.Warning = null;
            await db.SaveChangesAsync(ct);
            _changes.Bump();
            return true;
        }

        var candidate = await _linker.FindCandidateAsync(track.MelodyId, track.Id, ct);
        if (candidate is null) return false;

        var playlist = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == track.PlaylistEntityId, ct);
        var requested = PlaylistRules.ParseQuality(playlist?.PreferredFormat);
        var candidateVerdict = candidate with
        {
            QualityMatches = DedupQuality.Matches(
                candidate.ExistingFormat, candidate.ExistingBitrateKbps, requested),
        };
        var outcome = await _linker.TryLinkAsync(track, db,
            requested, pauseOnQualityMismatch: false, ct,
            candidate: candidateVerdict,
            acceptQualityDifference: true,
            warning: $"hardlinked from {candidateVerdict.SourcePlaylistId}: "
                + $"{candidateVerdict.Describe()} (user accepted the quality difference)");
        if (outcome != TrackLinkOutcome.Linked)
        {
            _logger.LogInformation(
                "Hard link for review '{Title}' failed; leaving the track in review", track.Title);
            return false;
        }
        await db.SaveChangesAsync(ct);
        _changes.Bump();
        return true;
    }

    /// <summary>
    /// One claimed row: the row id plus the in-process claim scope the
    /// caller disposes when the download is done.
    /// </summary>
    internal sealed class ClaimedRow(int id, IDisposable scope, bool preserveLocalOnFailure = false) : IDisposable
    {
        public int Id { get; } = id;
        public bool PreserveLocalOnFailure { get; } = preserveLocalOnFailure;

        public void Dispose() => scope.Dispose();
    }

    /// <summary>
    /// Who reads the playlist's pending rows and flips one to in-progress
    /// atomically. Separate from the rest of the pipeline because
    /// concurrent runners collide exactly here, and a test drives the
    /// collision with its own claimer.
    /// </summary>
    internal interface IRowClaimer
    {
        /// <summary>
        /// Atomically claims the next pending track of a playlist (status
        /// pending/failed/null -> in_progress): null plus LostRace=false
        /// when nothing is left, null plus LostRace=true when another
        /// caller won the row this caller selected mid-flight, so the run
        /// can look again instead of quitting with work left. The
        /// conditional UPDATE is what makes concurrent claimers safe.
        /// The returned scope holds the in-process claim until the caller
        /// finishes with the track.
        /// </summary>
        Task<(ClaimedRow? Claim, bool LostRace)> ClaimNextPendingAsync(
            string playlistId, HashSet<int> exclude, CancellationToken ct);
    }

    /// <summary>The production claimer: the real rows, the real claims.</summary>
    internal sealed class RowClaimer(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        ITrackClaimRegistry claims) : IRowClaimer
    {
        public async Task<(ClaimedRow? Claim, bool LostRace)> ClaimNextPendingAsync(
            string playlistId, HashSet<int> exclude, CancellationToken ct)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var candidate = await db.Tracks
                .Where(t => t.PlaylistEntityId == playlistId
                    && !exclude.Contains(t.Id)
                    && (t.DownloadStatus == null || t.DownloadStatus == "pending"
                        || t.DownloadStatus == "failed"
                        || (t.DownloadStatus == "upgradeable" && !t.AutoUpgradeAttempted)))
                .OrderBy(t => t.Position)
                .Select(t => new { t.Id, t.DownloadStatus })
                .FirstOrDefaultAsync(ct);
            if (candidate is null) return (null, false);

            var isUpgrade = candidate.DownloadStatus == "upgradeable";

            // Register before the row is claimed: a reader must never see an
            // in_progress row that the registry does not know about yet.
            var scope = claims.Claim(candidate.Id);
            try
            {
                var claimed = await SqliteDatabase.RetryBusyAsync(
                    () => isUpgrade
                        ? db.Tracks
                            .Where(t => t.Id == candidate.Id
                                && t.DownloadStatus == "upgradeable"
                                && !t.AutoUpgradeAttempted)
                            .ExecuteUpdateAsync(s => s
                                .SetProperty(t => t.DownloadStatus, "in_progress")
                                .SetProperty(t => t.AutoUpgradeAttempted, true), ct)
                        : db.Tracks
                            .Where(t => t.Id == candidate.Id
                                && (t.DownloadStatus == null || t.DownloadStatus == "pending"
                                    || t.DownloadStatus == "failed"))
                            .ExecuteUpdateAsync(s => s.SetProperty(t => t.DownloadStatus, "in_progress"), ct),
                    ct: ct);
                if (claimed != 1)
                {
                    scope.Dispose(); // lost the race: another caller won it
                    return (null, true);
                }

                exclude.Add(candidate.Id);
                return (new ClaimedRow(candidate.Id, scope, isUpgrade), false);
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }
    }

    /// <summary>See <see cref="TrackLinker.ArchiveDownloadedTrackAsync"/>.</summary>
    private Task ArchiveDownloadedTrackAsync(
        TrackEntity track, MelodyBridgeDbContext db, CancellationToken ct)
        => _linker.ArchiveDownloadedTrackAsync(track, db, ct);

    /// <summary>
    /// Re-runs the integrity and spectrum checks on an existing downloaded
    /// file. This is the repair for an "unverified" row: it clears that
    /// warning when ffprobe can now read the file, and turns a real defect
    /// into a normal review or a failed row instead of leaving the same
    /// unverified state in place.
    /// </summary>
    public async Task<(bool Ok, string? Reason)> ReverifyAsync(
        int trackId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks.FindAsync(new object[] { trackId }, ct);
        if (track is null) return (false, "track not found");
        if (track.DownloadStatus != "downloaded" || string.IsNullOrWhiteSpace(track.CurrentPath))
            return (false, "the track has no downloaded file yet");
        if (!File.Exists(track.CurrentPath))
            return (false, "the downloaded file is gone; download the track again");

        var verification = _verification();
        var expected = track.DurationMs is > 0
            ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
            : (TimeSpan?)null;
        var integrity = Audio.FileIntegrity.Check(
            track.CurrentPath, expected,
            expected is { } duration ? verification.ToleranceFor(duration) : null);
        if (integrity.ToolMissing)
            return (false, "ffprobe is still not installed");
        if (integrity.Issue == Audio.IntegrityIssue.Corrupt)
        {
            // A re-probe is a second opinion on a file the user already
            // has. Unlike the post-download gate, a failed or timed-out
            // probe is not proof that the bytes are broken, so the file
            // stays on disk and the row stays unverified.
            var reason = integrity.Reason ?? "the audio check failed";
            var kept = (track.Warning ?? "")
                .Split("; ", StringSplitOptions.RemoveEmptyEntries)
                .Where(part => !part.StartsWith(
                    "could not verify the download", StringComparison.Ordinal))
                .Append($"could not verify the download: {reason}");
            track.Warning = string.Join("; ", kept);
            await db.SaveChangesAsync(ct);
            _changes.Bump();
            return (false, $"the file was left in place: {reason}");
        }

        track.Bitrate = Audio.BitrateProbe.MeasureKbps(track.CurrentPath);
        AudioProbe.Fill(track, track.CurrentPath);
        ApplyQualityReview(track, track.CurrentPath, integrity, verification);
        await db.SaveChangesAsync(ct);
        _changes.Bump();
        return (true, null);
    }

    /// <summary>
    /// Rebuilds the archive copy of one downloaded track from its primary
    /// file, on demand from the row's archive action. A previous archive
    /// failure is dropped from the warning first, so the new verdict is the
    /// only one on the row. Returns (ok, reason): reason is null on success
    /// and the failure text otherwise.
    /// </summary>
    public async Task<(bool Ok, string? Reason)> RetryArchiveAsync(
        int trackId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks.FindAsync(new object[] { trackId }, ct);
        if (track is null) return (false, "track not found");
        if (track.DownloadStatus != "downloaded" || string.IsNullOrWhiteSpace(track.CurrentPath))
            return (false, "the track has no downloaded file yet");
        if (!File.Exists(track.CurrentPath))
            return (false, "the downloaded file is gone; download the track again");

        track.Warning = StripArchiveFailures(track.Warning);
        var outcome = await _linker.ArchiveDownloadedTrackAsync(track, db, ct);
        await db.SaveChangesAsync(ct);
        _changes.Bump();
        return outcome switch
        {
            ArchiveOutcome.Written => (true, null),
            ArchiveOutcome.Skipped => (false, "no archive folder is set up for this playlist"),
            _ => (false, track.Warning ?? "the archive copy could not be written"),
        };
    }

    /// <summary>
    /// Removes every archive verdict from a warning, keeping the other
    /// segments (a warning can be several facts joined with "; "). The
    /// archive verdict is rebuilt by the retry itself. The legacy
    /// "another track already owns the archive file" wording is removed
    /// too: older builds appended it on every pass, and rows have to be
    /// able to shed it.
    /// </summary>
    internal static string? StripArchiveFailures(string? warning)
    {
        if (warning is not { Length: > 0 }) return warning;
        var kept = warning
            .Split("; ", StringSplitOptions.RemoveEmptyEntries)
            .Where(part => !part.StartsWith("archive copy failed:", StringComparison.Ordinal)
                && !part.StartsWith("archive copy failed (", StringComparison.Ordinal)
                && !part.StartsWith("archive copy unverified:", StringComparison.Ordinal)
                && !part.StartsWith("archive copy unverified (", StringComparison.Ordinal)
                && !part.StartsWith("managed Jellyfin link failed", StringComparison.OrdinalIgnoreCase)
                && !part.StartsWith("managed Jellyfin republish failed", StringComparison.OrdinalIgnoreCase)
                && !part.StartsWith("another track already owns the archive file", StringComparison.Ordinal)
                // The tail of the legacy sentence, split off on the ";" it
                // carried.
                && !string.Equals(part, "no archive copy was made", StringComparison.Ordinal))
            .ToList();
        return kept.Count == 0 ? null : string.Join("; ", kept);
    }

    /// <summary>
    /// Settles a flagged quality review (length mismatch, inflated
    /// bitrate) for one track the way the user picked. Keep: the file
    /// stays and the flag is cleared. Retry: the flagged primary and its
    /// archive copy are deleted, the track goes back to pending with a
    /// one-shot hint to avoid the plugin that delivered the flagged file,
    /// and the caller runs the download. Returns false when the track is
    /// not in a flagged state.
    /// </summary>
    public async Task<bool> ResolveQualityReviewAsync(
        int trackId, QualityReviewAction action, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var track = await db.Tracks.FindAsync(new object[] { trackId }, ct);
        if (track is null) return false;

        if (action == QualityReviewAction.Keep && track.DownloadStatus == "upgradeable")
        {
            track.DownloadStatus = "downloaded";
            track.SpectrumAccepted = true;
            PlaylistRules.ClearStaleLocalQualityWarning(track);
            track.ReviewKind = null;
            track.ReviewText = null;
            await db.SaveChangesAsync(ct);
            _changes.Bump();
            return true;
        }

        if (track.DownloadStatus != "downloaded" || track.ReviewKind is null)
            return false;

        if (action == QualityReviewAction.Keep)
        {
            _logger.LogInformation(
                "Quality review for '{Title}': file kept as it is ({Reason})", track.Title, track.ReviewText);
            // Remember a settled spectrum verdict so the next recompute
            // does not reopen the same decision for the same file.
            if (TrackReview.Has(track.ReviewKind, TrackReview.Spectrum))
                track.SpectrumAccepted = true;
            track.ReviewKind = null;
            track.ReviewText = null;
            await db.SaveChangesAsync(ct);
            _changes.Bump();
            return true;
        }

        // Retry: replace the flagged file. The archive copy mirrors it, so
        // it goes too; the next download produces a fresh one. Deleting
        // first keeps the folder clean and stops plugins that refuse to
        // overwrite an existing file. The deletion is verified: when the
        // flagged bytes stay on disk, the library passes would re-link
        // them as if a fresh download had landed, so the retry refuses
        // instead and the row keeps its open review.
        // A path another row still points at is a shared name (dedup
        // links two rows to one file when the folders line up): the retry
        // refuses rather than stripping the sibling's copy, and the row
        // says why.
        if (track.CurrentPath is not null && File.Exists(track.CurrentPath))
        {
            if (await db.Tracks.AsNoTracking()
                .AnyAsync(t => t.Id != track.Id
                    && (t.CurrentPath == track.CurrentPath || t.ArchivePath == track.CurrentPath), ct))
            {
                _logger.LogInformation(
                    "Quality review for '{Title}': the flagged file {Path} is shared with another track; retry refused",
                    track.Title, track.CurrentPath);
                track.Warning = "this file is shared with another track, so replacing it was skipped; keep the file or remove the duplicate first";
                await db.SaveChangesAsync(ct);
                return false;
            }

            try
            {
                File.Delete(track.CurrentPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    "Quality review for '{Title}': could not delete the flagged file {Path} ({Reason}); retry refused",
                    track.Title, track.CurrentPath, ex.Message);
                return false;
            }
        }
        if (track.ArchivePath is not null
            && !await db.Tracks.AsNoTracking()
                .AnyAsync(t => t.Id != track.Id
                    && (t.CurrentPath == track.ArchivePath || t.ArchivePath == track.ArchivePath), ct))
        {
            FileCleanup.DeleteQuietly(track.ArchivePath);
        }
        if (_archiveCopies is not null)
            await _archiveCopies.DeleteForTrackAsync(track.Id, db, deleteFiles: true, ct);

        var avoid = track.SourcePluginId;
        track.DownloadStatus = "pending";
        track.DownloadError = null;
        track.CurrentPath = null;
        track.ArchivePath = null;
        track.ArchiveSizeBytes = null;
        track.IsHardLink = false;
        track.Warning = null;
        track.ReviewKind = null;
        track.ReviewText = null;
        track.SpectrumAccepted = false;
        track.Bitrate = null;
        track.SampleRateHz = null;
        track.FileSizeBytes = null;
        track.MediaType = null;
        track.AutoUpgradeAttempted = false;
        track.AvoidPluginId = string.IsNullOrEmpty(avoid) ? null : avoid;
        await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);
        _changes.Bump();
        _logger.LogInformation(
            "Quality review for '{Title}': retrying{Elsewhere}",
            track.Title,
            avoid is null ? "" : $", avoiding provider {avoid}");
        return true;
    }

    /// <summary>
    /// Fills the review and warning columns of a just-downloaded file from
    /// the post-download verdicts: a wrong length and an inflated bitrate
    /// become one review the user settles (Keep or Retry), a low but
    /// honest bandwidth stays a plain informational warning. The file
    /// itself always stays; only broken bytes are deleted one gate above.
    /// </summary>
    private static void ApplyQualityReview(
        TrackEntity track, string path, Audio.IntegrityResult integrity, VerificationOptions verification)
    {
        var kinds = new List<string>();
        var texts = new List<string>();
        string? warning = null;

        // This file is new: a Keep decision for a previous file does not
        // carry over to it.
        track.SpectrumAccepted = false;

        if (integrity.Issue == Audio.IntegrityIssue.DurationMismatch && integrity.Reason is { } lengthReason)
        {
            kinds.Add(TrackReview.Length);
            texts.Add(lengthReason);
        }

        if (SpectrumAnalyzer.Verify(path, verification.Spectrum, verification.SpectrumClassGap) is { } spectrum)
        {
            if (spectrum.LooksInflated)
            {
                kinds.Add(TrackReview.Spectrum);
                texts.Add($"bitrate looks inflated: {spectrum.Note}");
            }
            else if (spectrum.CodecCutoff && spectrum.EffectiveKbpsClass is > 0 and < 320)
            {
                warning = $"quality hint: {spectrum.Note}";
            }
        }

        track.ReviewKind = kinds.Count == 0 ? null : TrackReview.Join(kinds);
        track.ReviewText = texts.Count == 0 ? null : string.Join("; ", texts);
        track.Warning = warning;
    }
}
