using System.Text.RegularExpressions;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>Summary of a quality-aware local file scan for a playlist or whole library.</summary>
public readonly record struct LocalScanResult(
    int ScannedFiles,
    int LinkedReady,
    int LinkedUpgradeable,
    int AlreadyLinked,
    int MissingReset,
    int UnmatchedFiles);

/// <summary>
/// Quality-aware local file scanner for individual playlists and across all
/// configured scan/library roots. Links existing files via MELODY_ID, ISRC,
/// RecordingMbid, Artist + Title + Duration (with modifier guards), or strict
/// unique untagged filename, probing real audio codec/bitrate via ffprobe so
/// matching quality links as "downloaded" and lower quality links as
/// "upgradeable" without losing track of the local file. Works even when
/// dedup_enabled is off.
/// </summary>
public sealed class LocalScanService
{
    private static readonly string[] AudioExtensions =
    {
        ".mp3", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wav", ".webm",
    };

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex NonAlnum = new(@"[^\p{L}\p{N}\s]", RegexOptions.Compiled);

    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SettingsStore _settings;
    private readonly DataChangeTracker _changes;
    private readonly ArchiveCopyService? _archiveCopies;
    private readonly ILogger<LocalScanService> _logger;

    public LocalScanService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        DataChangeTracker changes,
        ILogger<LocalScanService> logger,
        ArchiveCopyService? archiveCopies = null)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _changes = changes;
        _logger = logger;
        _archiveCopies = archiveCopies;
    }

    public Task<LocalScanResult> ScanPlaylistAsync(string playlistId, CancellationToken ct = default)
        => ScanCoreAsync(playlistId, ct);

    public Task<LocalScanResult> ScanAllAsync(CancellationToken ct = default)
        => ScanCoreAsync(null, ct);

    private async Task<LocalScanResult> ScanCoreAsync(string? onlyPlaylistId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var query = db.Playlists.Include(p => p.Tracks).AsQueryable();
        if (!string.IsNullOrWhiteSpace(onlyPlaylistId))
            query = query.Where(p => p.Id == onlyPlaylistId);
        var playlists = await query.ToListAsync(ct);
        if (playlists.Count == 0)
            return new LocalScanResult(0, 0, 0, 0, 0, 0);

        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var archivePath = await _settings.GetAsync("archive_path", "", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var defaultQuality = await _settings.GetAsync("default_quality", "auto", ct);

        var allArchiveRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(archivePath))
            allArchiveRoots.Add(archivePath);
        allArchiveRoots.AddRange(await db.ArchiveProfiles.AsNoTracking()
            .Where(p => p.RootPath != "")
            .Select(p => p.RootPath)
            .ToListAsync(ct));

        var scanRoots = await db.ScanLocations.AsNoTracking()
            .Where(s => s.Path != "")
            .Select(s => s.Path)
            .ToListAsync(ct);

        var allPlaylistDirs = await db.Playlists.AsNoTracking()
            .Select(p => new { p.Name, p.TargetDirectory, p.UsePlaylistSubfolder, p.IsSystemDownloads })
            .ToListAsync(ct);
        var resolvedPlaylistFolders = allPlaylistDirs
            .Select(p => PlaylistRules.ResolvePlaylistFolder(
                new PlaylistEntity
                {
                    Name = p.Name,
                    TargetDirectory = p.TargetDirectory,
                    UsePlaylistSubfolder = p.UsePlaylistSubfolder,
                    IsSystemDownloads = p.IsSystemDownloads,
                },
                musicPath,
                playlistFolders))
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToList();

        var archiveCopyPaths = (await db.TrackArchiveCopies.AsNoTracking()
                .Where(c => c.Path != null)
                .Select(c => c.Path!)
                .ToListAsync(ct))
            .ToHashSet(FileRelocator.PathComparer);

        var cache = new Dictionary<string, ScannedFile>(FileRelocator.PathComparer);
        var enumeratedRoots = new Dictionary<string, List<ScannedFile>>(FileRelocator.PathComparer);

        var linkedReady = 0;
        var linkedUpgradeable = 0;
        var alreadyLinked = 0;
        var missingReset = 0;
        var matchedFiles = new HashSet<string>(FileRelocator.PathComparer);
        var relinkedMelodyIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var playlist in playlists)
        {
            ct.ThrowIfCancellationRequested();

            var ownFolder = PlaylistRules.ResolvePlaylistFolder(playlist, musicPath, playlistFolders);
            var scanLoc = PlaylistRules.ResolveScanLocation(playlist, musicPath, playlistFolders);
            var forbiddenArchives = PlaylistRules.SecondaryArchiveRoots(
                ownFolder, allArchiveRoots.Concat(
                    string.IsNullOrWhiteSpace(playlist.ArchiveDirectory)
                        ? Array.Empty<string>()
                        : new[] { playlist.ArchiveDirectory! }));

            var rootsToWalk = new List<string>();
            if (!string.IsNullOrWhiteSpace(ownFolder) && Directory.Exists(ownFolder))
                rootsToWalk.Add(ownFolder);
            if (!string.IsNullOrWhiteSpace(scanLoc) && Directory.Exists(scanLoc))
                rootsToWalk.Add(scanLoc);
            if (!string.IsNullOrWhiteSpace(musicPath) && Directory.Exists(musicPath))
                rootsToWalk.Add(musicPath);
            foreach (var r in scanRoots)
            {
                if (!string.IsNullOrWhiteSpace(r) && Directory.Exists(r))
                    rootsToWalk.Add(r);
            }
            foreach (var folder in resolvedPlaylistFolders)
            {
                if (Directory.Exists(folder))
                    rootsToWalk.Add(folder);
            }

            var candidateFiles = new List<ScannedFile>();
            var seenInPlaylist = new HashSet<string>(FileRelocator.PathComparer);
            foreach (var root in rootsToWalk.Distinct(FileRelocator.PathComparer))
            {
                if (!enumeratedRoots.TryGetValue(root, out var list))
                {
                    list = EnumerateAudioFiles(root, cache, ct);
                    enumeratedRoots[root] = list;
                }
                foreach (var sf in list)
                {
                    if (archiveCopyPaths.Contains(sf.Path)) continue;
                    if (forbiddenArchives.Count > 0 && PlaylistRules.PathIsUnder(sf.Path, forbiddenArchives))
                        continue;
                    if (seenInPlaylist.Add(sf.Path))
                        candidateFiles.Add(sf);
                }
            }

            var preferredFormat = string.IsNullOrWhiteSpace(playlist.PreferredFormat)
                ? defaultQuality
                : playlist.PreferredFormat;
            var requested = PlaylistRules.ParseQuality(preferredFormat);
            var isAutoQuality = string.IsNullOrWhiteSpace(preferredFormat)
                || string.Equals(preferredFormat, "auto", StringComparison.OrdinalIgnoreCase);

            foreach (var track in playlist.Tracks)
            {
                if (track.DownloadStatus == "deleting"
                    || track.DownloadStatus == "needs-review"
                    || track.DownloadStatus == "in_progress")
                    continue;

                // Verify currently linked track file first.
                if (track.CurrentPath is { Length: > 0 } currentPath)
                {
                    ScannedFile? probed = null;
                    var identityMismatch = false;
                    if (File.Exists(currentPath)
                        && !(forbiddenArchives.Count > 0 && PlaylistRules.PathIsUnder(currentPath, forbiddenArchives)))
                    {
                        probed = GetOrProbeFile(currentPath, cache);
                        // The file at the remembered path may have been
                        // replaced by another song. Its tag decides, not
                        // the path: a mismatch means this row has no file.
                        identityMismatch = !string.IsNullOrWhiteSpace(track.MelodyId)
                            && !string.IsNullOrWhiteSpace(probed.Identity.MelodyId)
                            && !string.Equals(probed.Identity.MelodyId, track.MelodyId,
                                StringComparison.Ordinal);
                    }
                    if (probed is not null && !identityMismatch)
                    {
                        matchedFiles.Add(currentPath);
                        ApplyFacts(track, probed);
                        PlaylistRules.ClearStaleMissingFileWarning(track);
                        if (isAutoQuality || track.SpectrumAccepted || FileSatisfies(probed, requested))
                        {
                            PlaylistRules.ClearStaleLocalQualityWarning(track);
                            if (track.DownloadStatus != "downloaded")
                            {
                                track.DownloadStatus = "downloaded";
                                track.DownloadError = null;
                                track.AutoUpgradeAttempted = false;
                                if (!string.IsNullOrWhiteSpace(track.MelodyId))
                                    relinkedMelodyIds.Add(track.MelodyId);
                                linkedReady++;
                            }
                            else
                            {
                                alreadyLinked++;
                            }
                        }
                        else
                        {
                            if (track.DownloadStatus != "upgradeable")
                            {
                                track.DownloadStatus = "upgradeable";
                                track.DownloadError = null;
                                track.Warning = BuildUpgradeWarning(probed, preferredFormat);
                                linkedUpgradeable++;
                            }
                            else
                            {
                                alreadyLinked++;
                            }
                        }
                        continue;
                    }

                    // Remembered path is missing, sits in a forbidden secondary
                    // archive, or now holds a file tagged for another song.
                    track.CurrentPath = null;
                    if (track.DownloadStatus is "downloaded" or "upgradeable")
                    {
                        track.DownloadStatus = "pending";
                        track.Warning = "file missing on disk, will re-download";
                        missingReset++;
                    }
                }

                if (track.DownloadStatus is not (null or "pending" or "failed" or "upgradeable"))
                    continue;

                var match = FindBestMatch(track, playlist.Tracks, candidateFiles, ownFolder, requested, isAutoQuality);
                if (match is null) continue;

                matchedFiles.Add(match.Path);
                track.CurrentPath = match.Path;
                track.LastSeenAt = DateTime.UtcNow;
                track.DownloadError = null;
                track.ReviewKind = null;
                track.ReviewText = null;
                PlaylistRules.ClearStaleMissingFileWarning(track);
                ApplyFacts(track, match);

                if (!string.IsNullOrWhiteSpace(track.MelodyId))
                    relinkedMelodyIds.Add(track.MelodyId);

                if (isAutoQuality || track.SpectrumAccepted || FileSatisfies(match, requested))
                {
                    track.DownloadStatus = "downloaded";
                    track.AutoUpgradeAttempted = false;
                    PlaylistRules.ClearStaleLocalQualityWarning(track);
                    linkedReady++;
                }
                else
                {
                    track.DownloadStatus = "upgradeable";
                    track.Warning = BuildUpgradeWarning(match, preferredFormat);
                    linkedUpgradeable++;
                }
            }
        }

        await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);
        if (_archiveCopies is not null && relinkedMelodyIds.Count > 0)
        {
            try
            {
                await _archiveCopies.ReconcileCanonicalManagedLinksAsync(relinkedMelodyIds, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Managed link reconcile after local scan skipped");
            }
        }
        _changes.Bump();

        var totalFiles = cache.Count;
        var unmatched = Math.Max(0, totalFiles - matchedFiles.Count);
        _logger.LogInformation(
            "Local scan complete ({Scope}): {Scanned} scanned, {Ready} ready, {Upgradeable} lower quality, {Already} unchanged, {Missing} missing reset",
            onlyPlaylistId ?? "all playlists", totalFiles, linkedReady, linkedUpgradeable, alreadyLinked, missingReset);

        return new LocalScanResult(
            totalFiles, linkedReady, linkedUpgradeable, alreadyLinked, missingReset, unmatched);
    }

    private static ScannedFile? FindBestMatch(
        TrackEntity track,
        IReadOnlyList<TrackEntity> playlistTracks,
        IReadOnlyList<ScannedFile> candidates,
        string ownFolder,
        DownloadQuality requested,
        bool isAutoQuality)
    {
        var ownClaimedPaths = playlistTracks
            .Where(t => t.Id != track.Id && t.CurrentPath != null)
            .Select(t => t.CurrentPath!)
            .ToHashSet(FileRelocator.PathComparer);

        // 1. MELODY_ID tag match.
        if (!string.IsNullOrWhiteSpace(track.MelodyId))
        {
            var byMelody = candidates
                .Where(f => string.Equals(f.Identity.MelodyId, track.MelodyId, StringComparison.Ordinal))
                .ToList();
            if (byMelody.Count > 0)
                return PickBestCandidate(byMelody, ownFolder, requested, isAutoQuality);
        }

        // 2. ISRC / RecordingMbid tag match. ISRCs compare in normalized
        // form, so NL-B93-11-00460 and NLB931100460 are the same code.
        var trackIsrc = MelodyIds.NormalizeIsrc(track.Isrc);
        if (trackIsrc.Length > 0 || !string.IsNullOrWhiteSpace(track.RecordingMbid))
        {
            var byExternal = candidates
                .Where(f => (trackIsrc.Length > 0
                             && string.Equals(MelodyIds.NormalizeIsrc(f.Isrc), trackIsrc,
                                 StringComparison.Ordinal))
                         || (!string.IsNullOrWhiteSpace(track.RecordingMbid)
                             && string.Equals(f.Mbid, track.RecordingMbid, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (byExternal.Count > 0)
                return PickBestCandidate(byExternal, ownFolder, requested, isAutoQuality);
        }

        // 3. Normalized Artist + Title + Duration (within +/-5s) with modifier guard.
        if (!string.IsNullOrWhiteSpace(track.Artist) && !string.IsNullOrWhiteSpace(track.Title))
        {
            var expectedDuration = track.DurationMs is > 0
                ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
                : (TimeSpan?)null;
            var byMeta = new List<ScannedFile>();
            foreach (var f in candidates)
            {
                if (string.IsNullOrWhiteSpace(f.Identity.Title) || string.IsNullOrWhiteSpace(f.Identity.Artist))
                    continue;
                if (FuzzyMatcher.Confidence(track.Artist, track.Title, f.Identity.Artist, f.Identity.Title)
                    != MatchConfidence.High)
                    continue;
                if (FuzzyMatcher.AddsUnrequestedModifier(track.Title, f.Identity.Title)
                    || FuzzyMatcher.DropsRequestedMarker(track.Title, f.Identity.Title))
                    continue;
                if (expectedDuration is { } exp && f.Identity.Duration is { } actual
                    && Math.Abs((exp - actual).TotalSeconds) > 5.0)
                    continue;
                byMeta.Add(f);
            }
            if (byMeta.Count > 0)
                return PickBestCandidate(byMeta, ownFolder, requested, isAutoQuality);
        }

        // 4. Strict unique untagged filename match inside this playlist's folder.
        if (!string.IsNullOrWhiteSpace(ownFolder) && !string.IsNullOrWhiteSpace(track.Title))
        {
            var normTitle = NormalizeToken(track.Title);
            if (normTitle.Length >= 3)
            {
                var untaggedMatches = candidates
                    .Where(f => FileRelocator.IsUnder(f.Path, ownFolder)
                        && !ownClaimedPaths.Contains(f.Path)
                        && string.IsNullOrWhiteSpace(f.Identity.Title)
                        && string.IsNullOrWhiteSpace(f.Identity.MelodyId)
                        && NormalizeToken(Path.GetFileNameWithoutExtension(f.Path)).Contains(normTitle, StringComparison.Ordinal))
                    .ToList();
                if (untaggedMatches.Count == 1)
                {
                    var onlyMatch = untaggedMatches[0];
                    // Ensure this filename wouldn't ambiguously match multiple tracks in the same playlist.
                    var otherMatches = playlistTracks.Count(other =>
                        other.Id != track.Id
                        && !string.IsNullOrWhiteSpace(other.Title)
                        && NormalizeToken(other.Title).Length >= 3
                        && NormalizeToken(Path.GetFileNameWithoutExtension(onlyMatch.Path))
                            .Contains(NormalizeToken(other.Title), StringComparison.Ordinal));
                    if (otherMatches == 0)
                        return onlyMatch;
                }
            }
        }

        return null;
    }

    private static ScannedFile PickBestCandidate(
        List<ScannedFile> matches, string ownFolder, DownloadQuality requested, bool isAutoQuality)
    {
        return matches
            .OrderByDescending(f => isAutoQuality || FileSatisfies(f, requested) ? 1 : 0)
            .ThenByDescending(f => ownFolder.Length > 0 && FileRelocator.IsUnder(f.Path, ownFolder) ? 1 : 0)
            .ThenByDescending(f => QualityRank(f))
            .ThenBy(f => Path.GetFileName(f.Path).Contains(" (", StringComparison.Ordinal) ? 1 : 0)
            .First();
    }

    private static int QualityRank(ScannedFile f)
    {
        var fmt = (f.Format ?? "").ToLowerInvariant();
        if (fmt is "flac" or "alac" or "wav") return 10_000 + (f.BitrateKbps ?? 1000);
        return (f.BitrateKbps ?? 0) + (fmt == "opus" ? 50 : 0);
    }

    private static bool FileSatisfies(ScannedFile f, DownloadQuality requested)
    {
        if (requested.Format == AudioFormat.Auto && requested.MinKbps is null && requested.MaxKbps is null)
            return true;
        return DedupQuality.MeetsOrExceeds(f.Format, f.BitrateKbps, requested);
    }

    private static string BuildUpgradeWarning(ScannedFile f, string? preferredFormat)
    {
        var actualDesc = f.BitrateKbps is > 0
            ? $"{f.Format ?? "unknown"} {f.BitrateKbps} kbps"
            : f.Format ?? "unknown format";
        return $"Local file is {actualDesc}, below requested {QualityPresets.LabelFor(preferredFormat ?? "auto")}.";
    }

    private static void ApplyFacts(TrackEntity track, ScannedFile f)
    {
        if (!string.IsNullOrWhiteSpace(f.Format)) track.MediaType = f.Format;
        if (f.BitrateKbps is > 0) track.Bitrate = f.BitrateKbps;
        if (f.SampleRateHz is > 0) track.SampleRateHz = f.SampleRateHz;
        if (f.SizeBytes > 0) track.FileSizeBytes = f.SizeBytes;
    }

    private List<ScannedFile> EnumerateAudioFiles(
        string root, Dictionary<string, ScannedFile> cache, CancellationToken ct)
    {
        var list = new List<ScannedFile>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (!AudioExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                    continue;
                list.Add(GetOrProbeFile(file, cache));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Local scan could not enumerate {Root}", root);
        }
        return list;
    }

    private static ScannedFile GetOrProbeFile(string path, Dictionary<string, ScannedFile> cache)
    {
        if (cache.TryGetValue(path, out var existing))
            return existing;

        var identity = TaglibHelper.ReadIdentity(path);
        var isrc = TaglibHelper.ReadExternalId(path, "ISRC");
        var mbid = TaglibHelper.ReadExternalId(path, "MUSICBRAINZ_TRACKID");
        var probed = AudioFactsProbe.Probe(path);
        var ext = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var format = !string.IsNullOrWhiteSpace(probed.Codec) ? probed.Codec : ext;
        var kbps = probed.BitrateKbps;
        long size = 0;
        try
        {
            var info = new FileInfo(path);
            if (info.Exists) size = info.Length;
        }
        catch { }

        if (kbps is null or <= 0)
        {
            try
            {
                using var tf = TagLib.File.Create(path);
                if (tf.Properties?.AudioBitrate > 0) kbps = tf.Properties.AudioBitrate;
            }
            catch { }
        }

        var sf = new ScannedFile(
            path, identity, isrc, mbid, format, kbps, probed.SampleRateHz, size);
        cache[path] = sf;
        return sf;
    }

    private static string NormalizeToken(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var cleaned = NonAlnum.Replace(input.ToLowerInvariant(), " ");
        return Whitespace.Replace(cleaned, " ").Trim();
    }

    private sealed record ScannedFile(
        string Path,
        AudioFileIdentity Identity,
        string? Isrc,
        string? Mbid,
        string? Format,
        int? BitrateKbps,
        int? SampleRateHz,
        long SizeBytes);
}
