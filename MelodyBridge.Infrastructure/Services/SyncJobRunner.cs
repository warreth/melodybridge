using System.Text.Json;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Playlists;
using MelodyBridge.Infrastructure.MediaServers;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

public class SyncJobRunner : ISyncJobRunner
{
    /// <summary>Human name of a target for messages and the run summary.</summary>
    private static string TargetLabel(SyncTarget target) => target.Kind switch
    {
        OutputTargetType.JellyfinApi => "Jellyfin",
        OutputTargetType.PlexApi => "Plex",
        OutputTargetType.SubsonicApi => "Subsonic",
        _ => "M3U file",
    };

    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly M3uGenerator _m3uGenerator;
    private readonly IEnumerable<IMediaServerSync> _mediaServers;
    private readonly ILogger<SyncJobRunner> _logger;
    private readonly MediaServerProfileStore? _profiles;
    private readonly PlaylistCoverStore? _covers;
    private readonly DataChangeTracker? _changes;

    public SyncJobRunner(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        M3uGenerator m3uGenerator,
        IEnumerable<IMediaServerSync> mediaServers,
        ILogger<SyncJobRunner> logger,
        MediaServerProfileStore? profiles = null,
        PlaylistCoverStore? covers = null,
        DataChangeTracker? changes = null)
    {
        _dbFactory = dbFactory;
        _m3uGenerator = m3uGenerator;
        _mediaServers = mediaServers;
        _logger = logger;
        _profiles = profiles;
        _covers = covers;
        _changes = changes;
    }

    public async Task<SyncJobRunLog> RunJobAsync(SyncJob job, CancellationToken ct = default)
    {
        var totalTracks = 0;
        var resolvedTracks = 0;
        var skippedTracks = 0;
        var errors = new List<string>();
        var warnings = new List<string>();

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);

            var searchPaths = job.SearchLocationPaths.Select(p => new ScanLocation(p));

            // SourceId refers to a PlaylistEntity (the wizard binds playlist
            // IDs). The whole playlist counts as the total: only tracks with
            // a local file are usable in an M3U / media-server playlist, so
            // the run says 20/50 when 30 tracks are not downloaded yet.
            // A null SourceId with search locations means "local folder":
            // every track whose CurrentPath lives under one of them.
            List<TrackEntity> allTracks;
            PlaylistEntity? sourcePlaylist = null;
            if (job.SourceId is { Length: > 0 } sourceId)
            {
                sourcePlaylist = await db.Playlists.AsNoTracking()
                    .FirstOrDefaultAsync(p => p.Id == sourceId, ct);
                if (sourcePlaylist is null)
                {
                    await RecordFailedRunAsync(job,
                        $"Playlist '{sourceId}' not found", 0, 0, ct);
                    return new SyncJobRunLog(DateTime.UtcNow, SyncStatus.Failed,
                        $"Playlist '{sourceId}' not found", 0, 0);
                }
                if (_covers is not null && !sourcePlaylist.CoverIsCustom)
                {
                    var needsEnsure = (sourcePlaylist.CoverImagePath is null && sourcePlaylist.CoverUpdatedAt is null)
                        || (!string.IsNullOrWhiteSpace(sourcePlaylist.CoverImagePath)
                            && !File.Exists(sourcePlaylist.CoverImagePath))
                        || (!string.IsNullOrWhiteSpace(sourcePlaylist.CoverImageUrl)
                            && !string.Equals(sourcePlaylist.CachedSourceCoverUrl,
                                sourcePlaylist.CoverImageUrl, StringComparison.Ordinal));
                    if (needsEnsure)
                    {
                        try
                        {
                            await _covers.EnsureSourceCachedAsync(sourcePlaylist.Id, ct: ct);
                            sourcePlaylist = await db.Playlists.AsNoTracking()
                                .FirstOrDefaultAsync(p => p.Id == sourceId, ct) ?? sourcePlaylist;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex,
                                "Cover auto-cache before publish failed for {PlaylistId}", sourceId);
                        }
                    }
                }
                // Only the columns the publication reads: the row's lyrics
                // and cover text can be several KB per track, and a sync
                // job never looks at them.
                allTracks = await db.Tracks.AsNoTracking()
                    .Where(t => t.PlaylistEntityId == sourceId)
                    .OrderBy(t => t.Position).ThenBy(t => t.Id)
                    .Select(SyncTrackColumns)
                    .ToListAsync(ct);
            }
            else if (job.SearchLocationPaths.Count > 0)
            {
                // The folder filter belongs in SQL when the job names a
                // handful of roots: one parameterized prefix per root,
                // OR-ed, all evaluated inside SQLite. StartsWith (no
                // comparison argument) translates to LIKE; SQLite's LIKE
                // folds ASCII case, the C# path folded every letter, so a
                // root whose casing matters beyond ASCII loses the fold
                // -- rare and spelled out here. A dozen or more roots
                // stay on the in-memory path instead of a huge OR chain.
                var roots = job.SearchLocationPaths;
                if (roots.Count <= 4)
                {
                    var filter = PredicateExpr(roots);
                    allTracks = await db.Tracks.AsNoTracking()
                        .Where(filter)
                        .Where(t => t.CurrentPath != null)
                        .OrderBy(t => t.Id)
                        .Select(SyncTrackColumns)
                        .ToListAsync(ct);
                }
                else
                {
                    var loaded = await db.Tracks.AsNoTracking()
                        .Where(t => t.CurrentPath != null)
                        .OrderBy(t => t.Id)
                        .Select(SyncTrackColumns)
                        .ToListAsync(ct);
                    allTracks = loaded
                        .Where(t => roots.Any(root => IsUnderRoot(t.CurrentPath!, root)))
                        .OrderBy(t => t.Id)
                        .ToList();
                }
            }
            else
            {
                allTracks = await db.Tracks.AsNoTracking()
                    .Where(t => t.PlaylistSnapshotId == null)
                    .OrderBy(t => t.Position).ThenBy(t => t.Id)
                    .Select(SyncTrackColumns)
                    .ToListAsync(ct);
            }

            totalTracks = allTracks.Count;
            var matchedTracks = new List<TrackEntity>();
            foreach (var t in allTracks)
            {
                if ((t.DownloadStatus is "downloaded" or "upgradeable") && !string.IsNullOrEmpty(t.CurrentPath))
                {
                    matchedTracks.Add(t);
                }
                else
                {
                    warnings.Add($"{t.Title ?? t.CurrentPath ?? "track"}: no local file");
                }
            }
            skippedTracks = totalTracks - matchedTracks.Count;

            // One publication per target: a job may write the M3U and push
            // to several media servers in the same run. A job stored before
            // multi-target support has no list and falls back to its one
            // legacy target.
            var targets = job.Targets.Count > 0
                ? job.Targets
                : job.HasExplicitTargets
                    ? new List<SyncTarget>()
                    : new List<SyncTarget>
                    {
                        new(job.OutputTarget,
                            job.OutputTarget == OutputTargetType.M3uFile ? null : job.MediaServerProfileId,
                            job.OutputTarget == OutputTargetType.M3uFile ? job.M3uOutputPath : null),
                    };

            if (targets.Count == 0)
                errors.Add("No publish targets configured");

            // Archive copies are loaded once for every target that publishes
            // one. Primary targets pay nothing for this query.
            var archiveCopies = await LoadArchiveCopiesAsync(db, matchedTracks, targets, ct);
            var siblingCopies = await LoadSiblingCopiesAsync(db, matchedTracks, targets, ct);
            var archiveProfileRoots = await db.ArchiveProfiles.AsNoTracking()
                .Where(p => p.RootPath != "")
                .ToDictionaryAsync(p => p.Id, p => p.RootPath, StringComparer.Ordinal, ct);
            var defaultArchiveRoot = await db.DownloaderSettings.AsNoTracking()
                .Where(s => s.Key == "archive_path")
                .Select(s => s.Value)
                .FirstOrDefaultAsync(ct);

            resolvedTracks = matchedTracks.Count;
            var targetLabels = new List<string>();

            foreach (var target in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (sourcePlaylist is { IsSystem: false, PublishToMediaServer: false }
                    && target.Kind != OutputTargetType.M3uFile)
                {
                    warnings.Add($"{TargetLabel(target)}: publishing is turned off on this playlist");
                    continue;
                }
                try
                {
                    var built = BuildPlaylist(
                        job, matchedTracks, target, archiveCopies, sourcePlaylist,
                        archiveProfileRoots, defaultArchiveRoot, siblingCopies);
                    var playlist = built.Playlist;
                    warnings.AddRange(built.Warnings);
                    if (playlist.Tracks is not { Count: > 0 } && matchedTracks.Count > 0)
                    {
                        errors.Add(
                            $"{TargetLabel(target)}: no tracks have a {SourceVariantLabel(target)} copy");
                        continue;
                    }

                    var result = await PublishTargetAsync(target, job, playlist, searchPaths, ct);
                    if (result.Label is not null) targetLabels.Add(result.Label);
                    warnings.AddRange(result.Warnings);
                    if (result.Error is not null) errors.Add(result.Error);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // A target that throws (an unwritable M3U path, a server
                    // client bug) must not cost the other targets their
                    // publication. Record it and keep going.
                    _logger.LogWarning(ex, "Sync target {Target} of job {Job} failed",
                        TargetLabel(target), job.Id);
                    errors.Add($"{TargetLabel(target)}: {ex.Message}");
                }
            }

            // Record the run
            await using (var db2 = await _dbFactory.CreateDbContextAsync(ct))
            {
                var targetWord = targets.Count == 1 ? "target" : "targets";
                var targetList = targetLabels.Count > 0 ? string.Join(", ", targetLabels) : "none";
                var summary = skippedTracks > 0
                    ? $"Synced {resolvedTracks}/{totalTracks} tracks to {targets.Count} {targetWord} ({targetList}), {skippedTracks} without a local file"
                    : $"Synced {resolvedTracks}/{totalTracks} tracks to {targets.Count} {targetWord} ({targetList})";

                var runEntity = new SyncJobRunEntity
                {
                    SyncJobId = job.Id,
                    Timestamp = DateTime.UtcNow,
                    Status = errors.Count == 0 ? "Completed" : "Failed",
                    Message = errors.Count > 0 ? string.Join("; ", errors) : summary,
                    ResolvedTracks = resolvedTracks,
                    TotalTracks = totalTracks,
                    WarningDetails = warnings.Count > 0
                        ? JsonSerializer.Serialize(warnings) : null,
                };
                db2.SyncJobRuns.Add(runEntity);

                // Update job
                var jobEntity = await db2.SyncJobs.FindAsync(job.Id);
                if (jobEntity != null)
                {
                    jobEntity.LastRunStatus = errors.Count == 0 ? "Completed" : "Failed";
                    jobEntity.LastRunAt = DateTime.UtcNow;
                    jobEntity.LastRunSummary = runEntity.Message;
                    jobEntity.LastRunResolvedTracks = resolvedTracks;
                    jobEntity.LastRunTotalTracks = totalTracks;
                }

                // Capture message before scope exits
                var runMessage = runEntity.Message ?? "";
                List<string>? runWarnings = null;
                try
                {
                    runWarnings = runEntity.WarningDetails is null
                        ? null
                        : JsonSerializer.Deserialize<List<string>>(runEntity.WarningDetails);
                }
                catch { /* tolerate unreadable warnings JSON */ }
                await db2.SaveChangesAsync(ct);
                _changes?.Bump();
                if (errors.Count == 0)
                    _logger.LogInformation("Sync job '{Job}' finished: {Summary}", job.Name, runMessage);
                else
                    _logger.LogWarning("Sync job '{Job}' finished with {Errors} error(s): {Summary}",
                        job.Name, errors.Count, runMessage);

                return new SyncJobRunLog(DateTime.UtcNow,
                    errors.Count == 0 ? SyncStatus.Completed : SyncStatus.Failed,
                    runMessage, resolvedTracks, totalTracks, runWarnings);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Sync job {id} failed", job.Id);
            // Record it like every other run: a run row and the job's
            // LastRun stamps are what keep the scheduler from treating an
            // unbuilt run as "never ran". The record is best effort: the
            // database being the failed thing must not mask the original
            // error.
            await RecordFailedRunAsync(job, ex.Message, 0, totalTracks, ct);
            return new SyncJobRunLog(DateTime.UtcNow, SyncStatus.Failed, ex.Message, 0, totalTracks);
        }
    }


    /// <summary>One root and the prefix that marks its directory boundary.</summary>
    private static (string Root, string Prefix) RootMatch(string root)
    {
        var normalized = root.TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // The filesystem root ("/" or "C:\") trims to nothing or a drive
        // letter: every path below it is inside by definition.
        var separator = normalized.Contains('/') && !normalized.Contains('\\')
            ? '/'
            : Path.DirectorySeparatorChar;
        var prefix = normalized.Length == 0
            ? root[..Math.Min(1, root.Length)]
            : normalized + separator;
        return (normalized, prefix);
    }

    /// <summary>
    /// True when the path sits inside the root at a directory boundary:
    /// "/music/List A" is inside "/music/List A", "/music/List AB" is not.
    /// </summary>
    private static bool IsUnderRoot(string path, string root)
    {
        var (normalized, prefix) = RootMatch(root);
        if (normalized.Length == 0) return path.StartsWith(prefix, StringComparison.Ordinal);
        return path.Equals(normalized, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The folder source filter, translated into one expression so SQLite
    /// does the work. Each root is compared at a directory boundary, the
    /// same rule <see cref="IsUnderRoot"/> uses for the in-memory path.
    /// </summary>
    /// <summary>The columns a sync run reads, so a run never loads lyrics or
    /// cover text it does not use.</summary>
    private static readonly Expression<Func<TrackEntity, TrackEntity>> SyncTrackColumns = t => new TrackEntity
    {
        Id = t.Id,
        Title = t.Title,
        Artist = t.Artist,
        DurationMs = t.DurationMs,
        MelodyId = t.MelodyId,
        MediaType = t.MediaType,
        CurrentPath = t.CurrentPath,
        ArchivePath = t.ArchivePath,
        IsLiked = t.IsLiked,
        DownloadStatus = t.DownloadStatus,
    };

    private static Expression<Func<TrackEntity, bool>> PredicateExpr(IReadOnlyList<string> roots)
    {
        if (roots.Count == 1)
        {
            var (r1, p1) = RootMatch(roots[0]);
            return t => t.CurrentPath != null
                && (t.CurrentPath == r1 || t.CurrentPath.StartsWith(p1));
        }
        if (roots.Count == 2)
        {
            var (r1, p1) = RootMatch(roots[0]);
            var (r2, p2) = RootMatch(roots[1]);
            return t => t.CurrentPath != null
                && (t.CurrentPath == r1 || t.CurrentPath.StartsWith(p1)
                    || t.CurrentPath == r2 || t.CurrentPath.StartsWith(p2));
        }
        if (roots.Count == 3)
        {
            var (r1, p1) = RootMatch(roots[0]);
            var (r2, p2) = RootMatch(roots[1]);
            var (r3, p3) = RootMatch(roots[2]);
            return t => t.CurrentPath != null
                && (t.CurrentPath == r1 || t.CurrentPath.StartsWith(p1)
                    || t.CurrentPath == r2 || t.CurrentPath.StartsWith(p2)
                    || t.CurrentPath == r3 || t.CurrentPath.StartsWith(p3));
        }
        {
            var (r1, p1) = RootMatch(roots[0]);
            var (r2, p2) = RootMatch(roots[1]);
            var (r3, p3) = RootMatch(roots[2]);
            var (r4, p4) = RootMatch(roots[3]);
            return t => t.CurrentPath != null
                && (t.CurrentPath == r1 || t.CurrentPath.StartsWith(p1)
                    || t.CurrentPath == r2 || t.CurrentPath.StartsWith(p2)
                    || t.CurrentPath == r3 || t.CurrentPath.StartsWith(p3)
                    || t.CurrentPath == r4 || t.CurrentPath.StartsWith(p4));
        }
    }

    /// <summary>
    /// Writes the run row and the job's LastRun stamps for a run that
    /// failed before its normal recording block ran. Best effort: when
    /// this write fails too, the original failure is the one to report.
    /// </summary>
    private async Task RecordFailedRunAsync(
        SyncJob job, string message, int resolvedTracks, int totalTracks, CancellationToken ct)
    {
        void Stamp(SyncJobEntity? jobEntity, SyncJobRunEntity runEntity)
        {
            if (jobEntity is null) return;
            jobEntity.LastRunStatus = "Failed";
            jobEntity.LastRunAt = DateTime.UtcNow;
            jobEntity.LastRunSummary = runEntity.Message;
            jobEntity.LastRunResolvedTracks = resolvedTracks;
            jobEntity.LastRunTotalTracks = totalTracks;
        }

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var runEntity = new SyncJobRunEntity
            {
                SyncJobId = job.Id,
                Timestamp = DateTime.UtcNow,
                Status = "Failed",
                Message = message.Truncate(1000),
                ResolvedTracks = resolvedTracks,
                TotalTracks = totalTracks,
            };
            db.SyncJobRuns.Add(runEntity);
            var jobEntity = await db.SyncJobs.FindAsync(new object[] { job.Id }, ct);
            Stamp(jobEntity, runEntity);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception recordFailure)
        {
            _logger.LogWarning(recordFailure,
                "Could not record the failed run of sync job {Id}", job.Id);
        }
    }
    /// <summary>
    /// Loads the archive copies the targets ask for, keyed by track and
    /// archive profile. The default archive lives in Tracks.ArchivePath,
    /// so only named profiles need this query.
    /// </summary>
    private static async Task<Dictionary<(int TrackId, string ProfileId), string>>
        LoadArchiveCopiesAsync(
            MelodyBridgeDbContext db,
            List<TrackEntity> tracks,
            List<SyncTarget> targets,
            CancellationToken ct)
    {
        var profileIds = targets
            .Select(t => t.SourceArchiveProfileId)
            .Where(id => !string.IsNullOrWhiteSpace(id)
                && !string.Equals(id, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (profileIds.Count == 0 || tracks.Count == 0)
            return new Dictionary<(int, string), string>();

        var trackIds = tracks.Select(t => t.Id).ToList();
        var rows = await db.TrackArchiveCopies.AsNoTracking()
            .Where(copy => trackIds.Contains(copy.TrackId)
                && profileIds.Contains(copy.ProfileId))
            .Select(copy => new { copy.TrackId, copy.ProfileId, copy.Path })
            .ToListAsync(ct);

        return rows
            .Where(row => !string.IsNullOrWhiteSpace(row.Path))
            .ToDictionary(
                row => (row.TrackId, row.ProfileId),
                row => row.Path!);
    }

    /// <summary>
    /// Archive copies of sibling rows: other tracks carrying the same
    /// <c>MelodyId</c>. The managed library keeps one canonical copy per
    /// recording, so a hardlinked loser row has no copy row of its own
    /// while the winner sibling holds the file Jellyfin publishes. A
    /// target with an archive source falls back to that sibling copy
    /// instead of dropping the track; with no sibling copy either, the
    /// track is skipped as before.
    /// </summary>
    private sealed record SiblingCopies(
        Dictionary<(string MelodyId, string ProfileId), string> NamedByMelody,
        Dictionary<string, string> DefaultByMelody,
        Dictionary<string, List<string>> CurrentPathsByMelody)
    {
        public static readonly SiblingCopies Empty = new(
            new Dictionary<(string, string), string>(),
            new Dictionary<string, string>(StringComparer.Ordinal),
            new Dictionary<string, List<string>>(StringComparer.Ordinal));
    }

    private static async Task<SiblingCopies> LoadSiblingCopiesAsync(
        MelodyBridgeDbContext db,
        List<TrackEntity> tracks,
        List<SyncTarget> targets,
        CancellationToken ct)
    {
        var variants = targets
            .Select(t => t.SourceArchiveProfileId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (variants.Count == 0 || tracks.Count == 0)
            return SiblingCopies.Empty;

        var melodyIds = tracks
            .Select(t => t.MelodyId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (melodyIds.Count == 0)
            return SiblingCopies.Empty;

        var siblings = await db.Tracks.AsNoTracking()
            .Where(t => t.MelodyId != null && melodyIds.Contains(t.MelodyId))
            .OrderBy(t => t.Id)
            .Select(t => new { t.Id, t.MelodyId, t.CurrentPath, t.ArchivePath })
            .ToListAsync(ct);
        if (siblings.Count == 0)
            return SiblingCopies.Empty;

        var melodyByTrack = siblings.ToDictionary(s => s.Id, s => s.MelodyId!);

        var defaultByMelody = new Dictionary<string, string>(StringComparer.Ordinal);
        var currentPathsByMelody = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var sibling in siblings)
        {
            if (!string.IsNullOrWhiteSpace(sibling.ArchivePath))
            {
                var exists = File.Exists(sibling.ArchivePath);
                if (!defaultByMelody.TryGetValue(sibling.MelodyId!, out var existingPath)
                    || (exists && !File.Exists(existingPath)))
                {
                    defaultByMelody[sibling.MelodyId!] = sibling.ArchivePath!;
                }
            }
            if (!string.IsNullOrWhiteSpace(sibling.CurrentPath))
            {
                if (!currentPathsByMelody.TryGetValue(sibling.MelodyId!, out var paths))
                    currentPathsByMelody[sibling.MelodyId!] = paths = new List<string>();
                if (File.Exists(sibling.CurrentPath))
                    paths.Insert(0, sibling.CurrentPath!);
                else
                    paths.Add(sibling.CurrentPath!);
            }
        }

        var namedByMelody = new Dictionary<(string, string), string>();
        var profileIds = variants
            .Where(id => !string.Equals(id, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
            .ToList();
        if (profileIds.Count > 0)
        {
            var siblingIds = siblings.Select(s => s.Id).ToList();
            var rows = await db.TrackArchiveCopies.AsNoTracking()
                .Where(copy => siblingIds.Contains(copy.TrackId)
                    && profileIds.Contains(copy.ProfileId)
                    && (copy.Warning == null || copy.Warning == ""))
                .OrderBy(copy => copy.TrackId)
                .Select(copy => new { copy.TrackId, copy.ProfileId, copy.Path })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.Path)) continue;
                if (!melodyByTrack.TryGetValue(row.TrackId, out var melodyId)) continue;
                var key = (melodyId, row.ProfileId);
                if (!namedByMelody.TryGetValue(key, out var existingPath)
                    || (File.Exists(row.Path) && !File.Exists(existingPath)))
                {
                    namedByMelody[key] = row.Path!;
                }
            }
        }

        return new SiblingCopies(namedByMelody, defaultByMelody, currentPathsByMelody);
    }

    /// <summary>
    /// Builds the playlist for one target. The metadata is shared; only the
    /// file location changes when the target publishes an archive copy.
    /// Tracks without the requested copy are left out, never replaced by
    /// the primary file, unless a sibling row with the same MelodyId holds
    /// the canonical archive copy (the managed library keeps one copy per
    /// recording).
    /// </summary>
    private static TargetPlaylist BuildPlaylist(
        SyncJob job,
        List<TrackEntity> tracks,
        SyncTarget target,
        Dictionary<(int TrackId, string ProfileId), string> archiveCopies,
        PlaylistEntity? sourcePlaylist = null,
        IReadOnlyDictionary<string, string>? archiveProfileRoots = null,
        string? defaultArchiveRoot = null,
        SiblingCopies? siblingCopies = null)
    {
        var playlistTracks = new List<Track>();
        var warnings = new List<string>();
        foreach (var track in tracks)
        {
            var path = SourcePath(track, target, archiveCopies, archiveProfileRoots, defaultArchiveRoot, siblingCopies);
            if (string.IsNullOrWhiteSpace(path))
            {
                warnings.Add(
                    $"{track.Title ?? track.CurrentPath ?? "track"}: no {SourceVariantLabel(target)} copy");
                continue;
            }

            playlistTracks.Add(new Track
            {
                Title = track.Title,
                Duration = track.DurationMs is > 0
                    ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
                    : null,
                Artist = track.Artist,
                SongID = !string.IsNullOrEmpty(track.MelodyId)
                    ? new SongID(Platform.Unknown, track.MelodyId)
                    : null,
                MediaType = Enum.TryParse<MediaType>(track.MediaType, true, out var mt)
                    ? mt : MediaType.UNKNOWN,
                CurrentTrackLocation = new FileLocation(path),
                IsLiked = track.IsLiked,
            });
        }

        return new TargetPlaylist(
            new Playlist
            {
                Id = sourcePlaylist?.Id,
                Name = string.IsNullOrWhiteSpace(target.PlaylistName)
                    ? job.Name : target.PlaylistName,
                CoverImageUrl = sourcePlaylist?.CoverImageUrl,
                CoverImagePath = sourcePlaylist?.CoverImagePath,
                CoverVersion = sourcePlaylist is null
                    ? null
                    : PlaylistCoverStatusStore.VersionOf(sourcePlaylist),
                Tracks = playlistTracks,
            },
            warnings);
    }

    private sealed record TargetPlaylist(Playlist Playlist, List<string> Warnings);

    /// <summary>The file a target publishes: primary, default archive or a
    /// named archive copy.</summary>
    private static string? SourcePath(
        TrackEntity track,
        SyncTarget target,
        Dictionary<(int TrackId, string ProfileId), string> archiveCopies,
        IReadOnlyDictionary<string, string>? archiveProfileRoots = null,
        string? defaultArchiveRoot = null,
        SiblingCopies? siblingCopies = null)
    {
        var variant = target.SourceArchiveProfileId;
        if (string.IsNullOrWhiteSpace(variant)) return track.CurrentPath;
        if (string.Equals(variant, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(track.ArchivePath)) return track.ArchivePath;
            if (!string.IsNullOrWhiteSpace(defaultArchiveRoot)
                && !string.IsNullOrWhiteSpace(track.CurrentPath)
                && PlaylistRules.PathIsUnder(track.CurrentPath, new[] { defaultArchiveRoot }))
            {
                return track.CurrentPath;
            }
            if (siblingCopies is not null && !string.IsNullOrWhiteSpace(track.MelodyId))
            {
                if (siblingCopies.DefaultByMelody.TryGetValue(track.MelodyId!, out var siblingPath))
                    return siblingPath;
                if (!string.IsNullOrWhiteSpace(defaultArchiveRoot)
                    && siblingCopies.CurrentPathsByMelody.TryGetValue(track.MelodyId!, out var siblingCurrent))
                {
                    foreach (var candidate in siblingCurrent)
                    {
                        if (PlaylistRules.PathIsUnder(candidate, new[] { defaultArchiveRoot }))
                            return candidate;
                    }
                }
            }
            return null;
        }
        if (archiveCopies.TryGetValue((track.Id, variant), out var path))
            return path;
        if (archiveProfileRoots is not null
            && archiveProfileRoots.TryGetValue(variant, out var profileRoot)
            && !string.IsNullOrWhiteSpace(profileRoot)
            && !string.IsNullOrWhiteSpace(track.CurrentPath)
            && PlaylistRules.PathIsUnder(track.CurrentPath, new[] { profileRoot }))
        {
            return track.CurrentPath;
        }
        if (siblingCopies is not null && !string.IsNullOrWhiteSpace(track.MelodyId))
        {
            if (siblingCopies.NamedByMelody.TryGetValue((track.MelodyId!, variant), out var siblingCopy))
                return siblingCopy;
            if (archiveProfileRoots is not null
                && archiveProfileRoots.TryGetValue(variant, out var siblingRoot)
                && !string.IsNullOrWhiteSpace(siblingRoot)
                && siblingCopies.CurrentPathsByMelody.TryGetValue(track.MelodyId!, out var siblingCurrentPaths))
            {
                foreach (var candidate in siblingCurrentPaths)
                {
                    if (PlaylistRules.PathIsUnder(candidate, new[] { siblingRoot }))
                        return candidate;
                }
            }
        }
        return null;
    }

    private static string SourceVariantLabel(SyncTarget target)
        => string.IsNullOrWhiteSpace(target.SourceArchiveProfileId)
            ? "primary"
            : string.Equals(target.SourceArchiveProfileId,
                SyncSourceVariants.DefaultArchive, StringComparison.Ordinal)
                ? "default archive"
                : "archive";

    /// <summary>A target with a publish profile owns its rules, even when
    /// they are empty. A target without one keeps the job-level fallback
    /// that direct callers and old rows rely on.</summary>
    private static bool HasTargetProfile(SyncTarget target)
        => !string.IsNullOrWhiteSpace(target.RuleProfileId);

    private static Dictionary<string, string>? PathRemapFor(SyncTarget target, SyncJob job)
    {
        var rules = target.PathRemapRules ?? job.PathRemapRules;
        return rules is { Count: > 0 } ? rules : null;
    }

    private static Dictionary<string, string>? ExtensionRemapFor(SyncTarget target, SyncJob job)
    {
        var rules = target.ExtensionRemapRules ?? job.ExtensionRemapRules;
        return rules is { Count: > 0 } ? rules : null;
    }

    private static bool M3uRelativeFor(SyncTarget target, SyncJob job)
        => HasTargetProfile(target)
            ? target.M3uRelativePaths
            : target.M3uRelativePaths || job.M3uRelativePaths;

    private static bool M3uCrlfFor(SyncTarget target, SyncJob job)
        => HasTargetProfile(target)
            ? target.M3uCrlf
            : target.M3uCrlf || job.M3uCrlf;

    private static bool M3uBackslashesFor(SyncTarget target, SyncJob job)
        => HasTargetProfile(target)
            ? target.M3uBackslashes
            : target.M3uBackslashes || job.M3uBackslashes;

    private static bool M3uBomFor(SyncTarget target, SyncJob job)
        => HasTargetProfile(target)
            ? target.M3uBom
            : target.M3uBom || job.M3uBom;

    /// <summary>
    /// Publishes the playlist to one target. Returns what to record instead
    /// of touching the run's error list, so the caller can survive a target
    /// that throws and still publish the others.
    /// </summary>
    private async Task<TargetRunResult> PublishTargetAsync(
        SyncTarget target, SyncJob job, Playlist playlist,
        IEnumerable<ScanLocation> searchPaths,
        CancellationToken ct)
    {
        if (target.Kind == OutputTargetType.M3uFile)
        {
            if (string.IsNullOrWhiteSpace(target.M3uPath))
                return new TargetRunResult(null, Array.Empty<string>(), "M3U file: no output path configured");
            var m3uPathRemap = PathRemapFor(target, job);
            var m3uExtensionRemap = ExtensionRemapFor(target, job);
            var options = new PlaylistOutputOptions(
                target.M3uPath, M3uRelativeFor(target, job),
                m3uPathRemap, ExtensionRemap: m3uExtensionRemap,
                M3uText: new M3uTextOptions(
                    M3uCrlfFor(target, job),
                    M3uBackslashesFor(target, job),
                    M3uBomFor(target, job)));
            await _m3uGenerator.GenerateM3uAsync(playlist, searchPaths, options, ct);
            return new TargetRunResult("M3U file", Array.Empty<string>(), null);
        }

        var serverName = target.Kind switch
        {
            OutputTargetType.JellyfinApi => "Jellyfin",
            OutputTargetType.PlexApi => "Plex",
            OutputTargetType.SubsonicApi => "Subsonic",
            _ => (string?)null,
        };
        var server = _mediaServers.FirstOrDefault(s =>
            s.Name.Equals(serverName, StringComparison.OrdinalIgnoreCase));
        if (server == null)
            return new TargetRunResult(null, Array.Empty<string>(),
                $"{TargetLabel(target)}: no {serverName} plugin registered");

        // Connection: a media server profile (Settings) is resolved fresh on
        // every run, so editing the profile applies here; legacy jobs with
        // inline values keep working. Without either, the app-wide settings
        // apply.
        MediaServerConnection? connection = null;
        string? profileName = null;
        if (!string.IsNullOrWhiteSpace(target.ProfileId))
        {
            if (_profiles is null)
                return new TargetRunResult(null, Array.Empty<string>(),
                    $"{TargetLabel(target)}: media server profile '{target.ProfileId}' cannot be resolved: no profile store is available.");
            var profile = await _profiles.FindAsync(target.ProfileId!, ct);
            if (profile is null)
                return new TargetRunResult(null, Array.Empty<string>(),
                    $"{TargetLabel(target)}: profile '{target.ProfileId}' no longer exists. Pick another one in the job's settings.");
            if (!MediaServerKinds.MatchesOutputTarget(profile.Kind, target.Kind))
            {
                // The profile kind can be edited after the job was created;
                // a Plex profile must not be fed to the Jellyfin client.
                return new TargetRunResult(null, Array.Empty<string>(),
                    $"{TargetLabel(target)}: profile '{profile.Name}' is a {profile.Kind} server, but this job targets {target.Kind}. Pick a matching profile in the job's settings.");
            }
            // Subsonic authenticates with the username stored on the
            // profile; the password comes from the same profile, so its
            // username wins over a legacy job's user field. Jellyfin keeps
            // the job's user id: it selects whose favorites get marked.
            var userId = string.IsNullOrWhiteSpace(job.JellyfinUserId)
                ? profile.UserId
                : job.JellyfinUserId;
            if (MediaServerKinds.IsSubsonic(profile.Kind)
                && !string.IsNullOrWhiteSpace(profile.Username))
            {
                userId = profile.Username;
            }
            connection = new MediaServerConnection(
                profile.BaseUrl, profile.ApiKey, userId, profile.Id, profile.Name);
            profileName = profile.Name;
        }
        else if (!string.IsNullOrWhiteSpace(job.JellyfinServerUrl))
        {
            connection = new MediaServerConnection(
                job.JellyfinServerUrl!, job.JellyfinApiKey ?? "", job.JellyfinUserId);
        }

        var label = profileName is { Length: > 0 }
            ? $"{TargetLabel(target)} ({profileName})"
            : TargetLabel(target);
        var serverOptions = new PlaylistOutputOptions(
            "/playlists/" + playlist.Name + ".m3u", false,
            PathRemapFor(target, job), connection, ExtensionRemapFor(target, job),
            AllowMetadataFallback: target.AllowMetadataFallback
                && string.IsNullOrWhiteSpace(target.SourceArchiveProfileId));
        await server.SyncPlaylistAsync(playlist, serverOptions, ct);

        var warnings = server.LastReport?.UnresolvedPaths is { Length: > 0 } unresolved
            ? unresolved.Select(p => $"{p}: not found on {label}").ToList()
            : new List<string>();
        // A sync that failed on the server (unreachable, rejected create or
        // update) must fail the job, not report success.
        var error = server.LastReport is { Succeeded: false } failedReport
            ? $"{label}: {failedReport.Message}"
            : null;
        return new TargetRunResult(label, warnings, error);
    }

    /// <summary>What one target publication produced: its name for the
    /// summary, warnings for the run log, and the failure when it reported
    /// one.</summary>
    private sealed record TargetRunResult(
        string? Label, IReadOnlyList<string> Warnings, string? Error);

}
