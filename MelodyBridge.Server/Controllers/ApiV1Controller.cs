using System.Text.Json.Serialization;
using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Server.Controllers;

/// <summary>
/// The clean external surface for discovery tools (MelodyFlow,
/// MelodyBrain): request a track, read its status and manage the
/// Downloads policy. Thin on purpose: every decision lives in an
/// Application or Infrastructure service.
/// </summary>
[ApiController]
[Route("api/v1")]
public sealed class ApiV1Controller : ControllerBase
{
    private readonly ApiTrackService _tracks;
    private readonly PlaylistStore _store;
    private readonly DownloadsPlaylistService _downloads;
    private readonly MediaServerProfileStore _profiles;
    private readonly SettingsStore _settings;
    private readonly LikedPlaylistService? _liked;
    private readonly TwoWaySyncService? _twoWaySync;
    private readonly DownloadsCleanupService? _cleanup;
    private readonly IDownloadManager? _downloadManager;
    private readonly ArchiveCopyService? _archiveCopies;
    private readonly ArchiveProfileStore? _archiveProfiles;
    private readonly DownloadsLibraryService? _downloadsLibrary;
    private readonly AutoPublishService? _autoPublish;
    private readonly ApiJobQueue? _jobQueue;
    private readonly StartupPreflightService? _preflight;
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly ILogger<ApiV1Controller> _logger;

    public ApiV1Controller(
        ApiTrackService tracks,
        PlaylistStore store,
        DownloadsPlaylistService downloads,
        MediaServerProfileStore profiles,
        SettingsStore settings,
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        ILogger<ApiV1Controller> logger,
        LikedPlaylistService? liked = null,
        TwoWaySyncService? twoWaySync = null,
        DownloadsCleanupService? cleanup = null,
        IDownloadManager? downloadManager = null,
        ArchiveCopyService? archiveCopies = null,
        ArchiveProfileStore? archiveProfiles = null,
        DownloadsLibraryService? downloadsLibrary = null,
        AutoPublishService? autoPublish = null,
        ApiJobQueue? jobQueue = null,
        StartupPreflightService? preflight = null)
    {
        _tracks = tracks;
        _store = store;
        _downloads = downloads;
        _profiles = profiles;
        _settings = settings;
        _liked = liked;
        _twoWaySync = twoWaySync;
        _cleanup = cleanup;
        _downloadManager = downloadManager;
        _archiveCopies = archiveCopies;
        _archiveProfiles = archiveProfiles;
        _downloadsLibrary = downloadsLibrary;
        _autoPublish = autoPublish;
        _jobQueue = jobQueue;
        _preflight = preflight;
        _dbFactory = dbFactory;
        _logger = logger;
    }

    [HttpGet("health")]
    public async Task<IActionResult> Health(CancellationToken ct)
    {
        await _downloads.EnsureAsync(ct);
        if (_liked is not null) await _liked.EnsureAsync(ct);
        var warnings = _preflight?.Latest.Warnings
            .Select(w => new
            {
                code = w.Code,
                title = w.Title,
                message = w.Message,
                path = w.Path,
                secondary_path = w.SecondaryPath,
            })
            .ToArray();
        return Ok(new
        {
            status = "ok",
            app = "MelodyBridge",
            version = AppInfo.Version,
            downloads_playlist_id = SystemPlaylists.DownloadsId,
            liked_playlist_id = SystemPlaylists.LikedId,
            features = new[]
            {
                "tracks", "downloads_settings",
                "two_way_sync", "liked_songs", "liked_sources",
                "jellyfin_sync",
            },
            preflight_warnings = warnings ?? Array.Empty<object>(),
        });
    }

    [HttpGet("playlists")]
    public async Task<IActionResult> Playlists(CancellationToken ct)
    {
        await _downloads.EnsureAsync(ct);
        if (_liked is not null) await _liked.EnsureAsync(ct);
        var playlists = await _store.GetAllAsync(ct);
        return Ok(playlists
            .OrderByDescending(p => p.IsSystemDownloads)
            .ThenByDescending(p => p.IsSystemLiked)
            .ThenBy(p => p.Name)
            .Select(p => new
            {
                id = p.Id,
                name = p.Name,
                is_system_downloads = p.IsSystemDownloads,
                is_system_liked = p.IsSystemLiked,
                track_count = p.TrackCount,
                quality = ApiTrackFormats.QualityName(p.PreferredFormat),
                quality_stored = p.PreferredFormat,
                publish_to_media_server = p.PublishToMediaServer,
                jellyfin_source_archive_profile_id = p.JellyfinSourceArchiveProfileId,
            }));
    }

    [HttpPost("tracks/request")]
    public async Task<IActionResult> RequestTrack(
        [FromBody] ApiTrackRequest request, CancellationToken ct)
    {
        var outcome = await _tracks.RequestAsync(request, ct);
        if (outcome.StatusCode == 200)
        {
            return Ok(new
            {
                job_id = outcome.JobId,
                status = "completed",
                already_exists = true,
                path = outcome.Path,
                melody_id = outcome.MelodyId,
            });
        }
        if (outcome.StatusCode == 202)
        {
            return Accepted(new
            {
                job_id = outcome.JobId,
                status = "queued",
                already_exists = false,
            });
        }
        return StatusCode(outcome.StatusCode, new { error = outcome.Error });
    }

    [HttpGet("tracks/status/{jobId}")]
    public async Task<IActionResult> TrackStatus(string jobId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var job = await db.ApiJobs.AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == jobId, ct);
        return job is null
            ? NotFound(new { error = "job not found" })
            : Ok(ToStatusBody(job));
    }

    [HttpGet("tracks/jobs")]
    public async Task<IActionResult> TrackJobs([FromQuery] int limit = 50, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var jobs = await db.ApiJobs.AsNoTracking()
            .OrderByDescending(job => job.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);
        return Ok(jobs.Select(ToStatusBody));
    }

    [HttpGet("downloads/status")]
    [HttpGet("requests/status")]
    public async Task<IActionResult> DownloadsStatus(
        [FromQuery] string? ids = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var idList = string.IsNullOrWhiteSpace(ids)
            ? new List<string>()
            : ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .Take(200)
                .ToList();

        List<ApiJobEntity> jobs;
        if (idList.Count > 0)
        {
            jobs = await db.ApiJobs.AsNoTracking()
                .Where(job => idList.Contains(job.Id))
                .OrderByDescending(job => job.CreatedAt)
                .ToListAsync(ct);
        }
        else
        {
            jobs = await db.ApiJobs.AsNoTracking()
                .OrderByDescending(job => job.CreatedAt)
                .Take(limit)
                .ToListAsync(ct);
        }

        var liveStages = _jobQueue?.SnapshotStages();
        var liveByMelody = (_downloadManager?.SnapshotProgress() ?? Array.Empty<DownloadProgress>())
            .GroupBy(p => p.MelodyId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.At ?? DateTimeOffset.MinValue).First(), StringComparer.Ordinal);

        var items = jobs.Select(job =>
        {
            ApiJobLiveStage? trackerStage = null;
            liveStages?.TryGetValue(job.Id, out trackerStage);
            var lookupMelodyId = trackerStage?.MelodyId ?? job.MelodyId;
            DownloadProgress? progress = null;
            if (!string.IsNullOrWhiteSpace(lookupMelodyId))
                liveByMelody.TryGetValue(lookupMelodyId, out progress);

            var stage = job.Status switch
            {
                "completed" => "done",
                "failed" => "failed",
                "downloading" => progress?.Status is { Length: > 0 } st ? st
                    : trackerStage?.Stage is { Length: > 0 } ts ? ts
                    : "downloading",
                _ => "queued",
            };
            var percent = job.Status switch
            {
                "completed" => 100,
                "failed" => 0,
                "downloading" => stage == "searching" ? 30 : 60,
                _ => 10,
            };
            return new
            {
                job_id = job.Id,
                status = job.Status,
                stage,
                progress_percent = percent,
                artist = job.Artist,
                title = job.Title,
                recording_mbid = job.RecordingMbid,
                target_playlist_id = job.TargetPlaylistId,
                already_exists = job.AlreadyExists,
                path = job.Path,
                melody_id = job.MelodyId,
                format = job.Format,
                bitrate = job.Bitrate,
                plugin = string.IsNullOrWhiteSpace(job.Plugin) ? (progress?.Plugin ?? trackerStage?.Plugin) : job.Plugin,
                error = job.Error ?? progress?.Warning ?? trackerStage?.Warning,
                created_at = job.CreatedAt,
                updated_at = job.UpdatedAt,
                completed_at = job.CompletedAt,
            };
        }).ToList();

        return Ok(new
        {
            summary = new
            {
                queued = items.Count(i => i.status == "queued"),
                downloading = items.Count(i => i.status == "downloading"),
                completed = items.Count(i => i.status == "completed"),
                failed = items.Count(i => i.status == "failed"),
                total = items.Count,
            },
            items,
        });
    }

    [HttpGet("downloads-playlist/settings")]
    public async Task<IActionResult> DownloadsSettings(CancellationToken ct)
    {
        var playlist = await _downloads.EnsureAsync(ct);
        return Ok(await SettingsBodyAsync(playlist, ct));
    }

    [HttpPut("downloads-playlist/settings")]
    public async Task<IActionResult> UpdateDownloadsSettings(
        [FromBody] DownloadsSettingsRequest request, CancellationToken ct)
    {
        if (request.RetentionDays is < 0 or > 3650)
            return BadRequest(new { error = "retention_days must be between 0 and 3650." });
        if (request.MaxGb is < 0 or > 100000)
            return BadRequest(new { error = "max_gb must be between 0 and 100000." });
        if (request.Quality is { Length: > 0 } quality && !PlaylistStore.IsValidFormat(quality))
            return BadRequest(new { error = "quality is not a known preset or format." });
        if (request.ManagedConnectionId is { Length: > 0 } connectionId)
        {
            var profile = await _profiles.FindAsync(connectionId, ct);
            if (profile is null
                || !string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new { error = "managed_connection_id must be a Jellyfin connection." });
            }
        }

        var playlist = await _downloads.EnsureAsync(ct);
        try
        {
            await _downloads.UpdateSettingsAsync(
                request.RetentionDays,
                request.MaxGb is { } gb ? (long)(gb * 1024 * 1024 * 1024) : null,
                request.Quality,
                request.ManagedConnectionId,
                targetDirectory: request.TargetDirectory,
                preferredDownloaderId: request.PreferredDownloader,
                ct: ct);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        var updated = await _downloads.GetAsync(ct) ?? playlist;
        return Ok(await SettingsBodyAsync(updated, ct));
    }

    /// <summary>
    /// The built-in Liked Songs policy: its quality target and the Jellyfin
    /// connections that read or push hearts. A trusted tool can configure
    /// it without opening the UI, the same way Downloads is configured.
    /// </summary>
    [HttpGet("liked-playlist/settings")]
    public async Task<IActionResult> LikedSettings(CancellationToken ct)
    {
        if (_liked is null) return NotFound(new { error = "Liked Songs is not available" });
        var playlist = await _liked.EnsureAsync(ct);
        var connections = await _liked.GetConnectionsAsync(ct);
        return Ok(LikedSettingsBody(playlist, connections));
    }

    [HttpPut("liked-playlist/settings")]
    public async Task<IActionResult> UpdateLikedSettings(
        [FromBody] LikedSettingsRequest request, CancellationToken ct)
    {
        if (_liked is null) return NotFound(new { error = "Liked Songs is not available" });
        if (request.Quality is { Length: > 0 } quality && !PlaylistStore.IsValidFormat(quality))
            return BadRequest(new { error = "quality is not a known preset or format." });

        var playlist = await _liked.EnsureAsync(ct);
        if (request.Quality is { Length: > 0 })
        {
            await _store.UpdateSettingsAsync(
                playlist.Id, playlist.Name, playlist.AutoSyncEnabled,
                playlist.AutoSyncIntervalMinutes, targetDirectory: null,
                syncMode: null, preferredFormat: request.Quality, ct: ct);
        }

        if (request.TwoWaySync is not null || request.PushFavorites is not null
            || request.ConnectionId is { Length: > 0 })
        {
            var connections = await _liked.GetConnectionsAsync(ct);
            var connectionId = request.ConnectionId is { Length: > 0 } id
                ? id
                : connections.FirstOrDefault()?.MediaServerProfileId
                  ?? await _downloads.ResolveDefaultConnectionIdAsync(ct);
            if (string.IsNullOrWhiteSpace(connectionId))
                return BadRequest(new { error = "No Jellyfin connection is configured." });
            var profile = await _profiles.FindAsync(connectionId, ct);
            if (profile is null
                || !string.Equals(profile.Kind, "Jellyfin", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new { error = "connection_id must be a Jellyfin connection." });
            }
            var current = connections.FirstOrDefault(row =>
                string.Equals(row.MediaServerProfileId, connectionId, StringComparison.Ordinal));
            await _liked.SetConnectionAsync(
                connectionId,
                request.PushFavorites ?? current?.PushFavorites ?? true,
                request.TwoWaySync ?? current?.TwoWaySyncEnabled ?? true,
                ct);
        }

        playlist = await _liked.EnsureAsync(ct);
        return Ok(LikedSettingsBody(playlist, await _liked.GetConnectionsAsync(ct)));
    }

    /// <summary>
    /// Runs one real 2-way poll on demand. The background poll uses the
    /// same service; this entry point is for automation and for a user who
    /// does not want to wait for the next interval.
    /// </summary>
    [HttpPost("maintenance/two-way-sync")]
    public async Task<IActionResult> RunTwoWaySync(CancellationToken ct)
    {
        if (_twoWaySync is null) return NotFound(new { error = "2-way sync is not available" });
        await _twoWaySync.PollAsync(ct);
        return Ok(new { status = "completed" });
    }

    /// <summary>Runs one real Downloads cleanup pass on demand.</summary>
    [HttpPost("maintenance/downloads-cleanup")]
    public async Task<IActionResult> RunDownloadsCleanup(CancellationToken ct)
    {
        if (_cleanup is null) return NotFound(new { error = "Downloads cleanup is not available" });
        var result = await _cleanup.RunAsync(ct);
        return Ok(new
        {
            tracks_removed = result.TracksRemoved,
            files_removed = result.FilesRemoved,
            bytes_freed = result.BytesFreed,
            scan_triggered = result.ScanTriggered,
            kept_used_elsewhere = result.KeptUsedElsewhere,
        });
    }

    /// <summary>
    /// Refreshes managed Jellyfin archive links, triggers a Jellyfin library
    /// scan, and optionally publishes matching playlists. Designed so
    /// MelodyBrain can refresh the full chain after downloads complete.
    /// </summary>
    [HttpPost("maintenance/jellyfin-sync")]
    public async Task<IActionResult> RunJellyfinSync(
        [FromBody] JellyfinSyncRequest? request, CancellationToken ct)
    {
        request ??= new JellyfinSyncRequest();
        var warnings = new List<string>();
        var linked = 0;
        var scanTriggered = false;
        var playlistsPublished = 0;

        var profiles = (await _profiles.GetAllAsync(ct))
            .Where(p => string.Equals(p.Kind, MelodyBridge.Infrastructure.MediaServers.MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase))
            .Where(p => string.IsNullOrWhiteSpace(request.ConnectionId)
                || string.Equals(p.Id, request.ConnectionId, StringComparison.Ordinal))
            .ToList();

        if (_archiveCopies is not null && _archiveProfiles is not null)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var targetPlaylistId = request.PlaylistId?.Trim();
            if (string.Equals(targetPlaylistId, "downloads", StringComparison.OrdinalIgnoreCase))
                targetPlaylistId = SystemPlaylists.DownloadsId;
            else if (string.Equals(targetPlaylistId, "liked", StringComparison.OrdinalIgnoreCase))
                targetPlaylistId = SystemPlaylists.LikedId;

            var managedPaths = new List<string>();
            if (request.BackfillMissing != false)
            {
                var query = db.Tracks
                    .Where(t => (t.DownloadStatus == "downloaded" || t.DownloadStatus == "upgradeable")
                        && t.CurrentPath != null);
                if (!string.IsNullOrWhiteSpace(targetPlaylistId))
                    query = query.Where(t => t.PlaylistEntityId == targetPlaylistId);
                var tracks = await query.ToListAsync(ct);
                if (tracks.Count > 0)
                {
                    await _archiveCopies.ArchiveExtraCopiesForTracksAsync(tracks, db, ct);
                    linked = tracks.Count;
                    var trackIds = tracks.Select(t => t.Id).ToList();
                    var managedProfileIds = await db.ArchiveProfiles.AsNoTracking()
                        .Where(p => p.Enabled && p.ManagedBy != null)
                        .Select(p => p.Id)
                        .ToListAsync(ct);
                    if (managedProfileIds.Count > 0)
                    {
                        managedPaths = await db.TrackArchiveCopies.AsNoTracking()
                            .Where(c => trackIds.Contains(c.TrackId)
                                && managedProfileIds.Contains(c.ProfileId)
                                && c.Path != null)
                            .Select(c => c.Path!)
                            .Distinct()
                            .Take(50)
                            .ToListAsync(ct);
                    }
                }
            }

            if (request.TriggerScan != false && _downloadsLibrary is not null)
            {
                foreach (var profile in profiles)
                {
                    try
                    {
                        await _downloadsLibrary.TriggerScanAsync(profile.Id, managedPaths, ct);
                        scanTriggered = true;
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"{profile.Name}: {ex.Message}");
                        _logger.LogWarning(ex, "Jellyfin sync API scan failed for {Server}", profile.Name);
                    }
                }
            }

            if (request.PublishPlaylists == true && _autoPublish is not null)
            {
                var playlistIds = !string.IsNullOrWhiteSpace(targetPlaylistId)
                    ? new List<string> { targetPlaylistId }
                    : await db.Playlists.AsNoTracking()
                        .Where(p => p.PublishToMediaServer && !p.IsSystemDownloads && !p.IsSystemLiked)
                        .Select(p => p.Id)
                        .ToListAsync(ct);
                foreach (var plId in playlistIds)
                {
                    await _autoPublish.PublishIfEnabledAsync(plId, ct);
                    playlistsPublished++;
                }
            }
        }

        _logger.LogInformation(
            "Jellyfin sync API finished: {Linked} tracks checked, scan={ScanTriggered}, {Published} playlists published, {Warnings} warnings",
            linked, scanTriggered, playlistsPublished, warnings.Count);

        return Ok(new
        {
            status = "completed",
            linked,
            scan_triggered = scanTriggered,
            playlists_published = playlistsPublished,
            warnings,
        });
    }

    [HttpGet("playlists/{id}/jellyfin")]
    public async Task<IActionResult> GetPlaylistJellyfin(string id, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(new { error = "playlist not found" });
        return Ok(new
        {
            playlist_id = playlist.Id,
            name = playlist.Name,
            publish_to_media_server = playlist.PublishToMediaServer,
            jellyfin_source_archive_profile_id = playlist.JellyfinSourceArchiveProfileId,
            archive_profile_ids = PlaylistArchiveSelection.Parse(playlist.ArchiveProfileIds),
        });
    }

    [HttpPut("playlists/{id}/jellyfin")]
    public async Task<IActionResult> UpdatePlaylistJellyfin(
        string id, [FromBody] PlaylistJellyfinRequest request, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
            return NotFound(new { error = "playlist not found" });

        if (request.JellyfinSourceArchiveProfileId is { Length: > 0 } src
            && !string.Equals(src, SyncSourceVariants.Primary, StringComparison.Ordinal))
        {
            var defaultArchivePath = await _settings.GetAsync("archive_path", "", ct);
            var enabledProfileIds = (await db.ArchiveProfiles.AsNoTracking()
                .Where(p => p.Enabled && p.ManagedBy == null)
                .Select(p => p.Id)
                .ToListAsync(ct))
                .ToHashSet(StringComparer.Ordinal);
            if (string.Equals(src, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
            {
                if (!PlaylistArchiveSelection.BuildsDefaultArchive(
                    playlist.ArchiveProfileIds, playlist.ArchiveEnabled, playlist.IsSystemDownloads, defaultArchivePath))
                {
                    return BadRequest(new { error = "This playlist does not build into the default archive." });
                }
            }
            else if (!enabledProfileIds.Contains(src))
            {
                return BadRequest(new { error = "jellyfin_source_archive_profile_id does not exist or is disabled." });
            }
            else if (!PlaylistArchiveSelection.BuildsProfile(
                playlist.ArchiveProfileIds, playlist.ArchiveEnabled, playlist.IsSystemDownloads, src))
            {
                return BadRequest(new { error = "This playlist does not build into the selected archive profile." });
            }
        }

        await _store.UpdateStoragePolicyAsync(
            id,
            usePlaylistSubfolder: null,
            publishToMediaServer: request.PublishToMediaServer,
            allowCrossDiskPublishCopy: request.AllowCrossDiskPublishCopy,
            jellyfinSourceArchiveProfileId: request.JellyfinSourceArchiveProfileId,
            ct: ct);

        if (_archiveCopies is not null)
        {
            var melodyIds = await db.Tracks.AsNoTracking()
                .Where(t => t.PlaylistEntityId == id && t.MelodyId != null)
                .Select(t => t.MelodyId!)
                .Distinct()
                .ToListAsync(ct);
            if (melodyIds.Count > 0)
                await _archiveCopies.ReconcileCanonicalManagedLinksAsync(melodyIds, ct);
        }

        playlist = await db.Playlists.AsNoTracking().FirstAsync(p => p.Id == id, ct);
        return Ok(new
        {
            playlist_id = playlist.Id,
            name = playlist.Name,
            publish_to_media_server = playlist.PublishToMediaServer,
            allow_cross_disk_publish_copy = playlist.AllowCrossDiskPublishCopy,
            jellyfin_source_archive_profile_id = playlist.JellyfinSourceArchiveProfileId,
        });
    }

    private static object LikedSettingsBody(
        PlaylistEntity playlist, IReadOnlyList<LikedPlaylistConnectionEntity> connections) => new
    {
        playlist_id = playlist.Id,
        name = playlist.Name,
        quality = playlist.PreferredFormat,
        quality_name = ApiTrackFormats.QualityName(playlist.PreferredFormat),
        connections = connections.Select(connection => new
        {
            connection_id = connection.MediaServerProfileId,
            push_favorites = connection.PushFavorites,
            two_way_sync = connection.TwoWaySyncEnabled,
        }),
    };

    private async Task<object> SettingsBodyAsync(PlaylistEntity playlist, CancellationToken ct)
    {
        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var effectiveDirectory = PlaylistStore.EffectivePlaylistFolder(
            playlist, musicPath, playlistFolders);
        long usedBytes = 0;
        int trackCount = 0;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var downloadedSizes = await db.Tracks.AsNoTracking()
                .Where(t => t.PlaylistEntityId == playlist.Id && t.DownloadStatus == "downloaded")
                .Select(t => t.FileSizeBytes ?? 0L)
                .ToListAsync(ct);
            trackCount = downloadedSizes.Count;
            usedBytes = downloadedSizes.Sum();
        }
        return new
        {
            playlist_id = playlist.Id,
            name = playlist.Name,
            retention_days = DownloadsPlaylistService.EffectiveRetentionDays(playlist),
            max_gb = Math.Round(
                DownloadsPlaylistService.EffectiveMaxBytes(playlist) / 1024d / 1024d / 1024d, 2),
            max_bytes = DownloadsPlaylistService.EffectiveMaxBytes(playlist),
            used_bytes = usedBytes,
            track_count = trackCount,
            eviction_policy = "fifo_oldest_unliked",
            quality = playlist.PreferredFormat,
            quality_name = ApiTrackFormats.QualityName(playlist.PreferredFormat),
            preferred_downloader = playlist.PreferredDownloaderId,
            managed_connection_id = playlist.DownloadsManagedConnectionId,
            target_directory = playlist.TargetDirectory,
            effective_directory = effectiveDirectory,
        };
    }

    private static object ToStatusBody(ApiJobEntity job) => new
    {
        job_id = job.Id,
        status = job.Status,
        already_exists = job.AlreadyExists,
        path = job.Path,
        melody_id = job.MelodyId,
        format = job.Format,
        bitrate = job.Bitrate,
        plugin = job.Plugin,
        error = job.Error,
        created_at = job.CreatedAt,
        updated_at = job.UpdatedAt,
        completed_at = job.CompletedAt,
    };
}

/// <summary>POST body for on-demand Jellyfin archive + scan + publish refresh.</summary>
public sealed class JellyfinSyncRequest
{
    [JsonPropertyName("playlist_id")]
    public string? PlaylistId { get; set; }
    [JsonPropertyName("connection_id")]
    public string? ConnectionId { get; set; }
    [JsonPropertyName("backfill_missing")]
    public bool? BackfillMissing { get; set; }
    [JsonPropertyName("publish_playlists")]
    public bool? PublishPlaylists { get; set; }
    [JsonPropertyName("trigger_scan")]
    public bool? TriggerScan { get; set; }
}

/// <summary>PUT body for per-playlist Jellyfin inclusion and archive source.</summary>
public sealed class PlaylistJellyfinRequest
{
    [JsonPropertyName("publish_to_media_server")]
    public bool? PublishToMediaServer { get; set; }
    [JsonPropertyName("allow_cross_disk_publish_copy")]
    public bool? AllowCrossDiskPublishCopy { get; set; }
    [JsonPropertyName("jellyfin_source_archive_profile_id")]
    public string? JellyfinSourceArchiveProfileId { get; set; }
}

/// <summary>PUT body for the built-in Liked Songs policy.</summary>
public sealed class LikedSettingsRequest
{
    [JsonPropertyName("quality")]
    public string? Quality { get; set; }
    [JsonPropertyName("connection_id")]
    public string? ConnectionId { get; set; }
    [JsonPropertyName("push_favorites")]
    public bool? PushFavorites { get; set; }
    [JsonPropertyName("two_way_sync")]
    public bool? TwoWaySync { get; set; }
}

/// <summary>PUT body for the Downloads policy.</summary>
public sealed class DownloadsSettingsRequest
{
    [JsonPropertyName("retention_days")]
    public int? RetentionDays { get; set; }
    [JsonPropertyName("max_gb")]
    public double? MaxGb { get; set; }
    [JsonPropertyName("quality")]
    public string? Quality { get; set; }
    [JsonPropertyName("preferred_downloader")]
    public string? PreferredDownloader { get; set; }
    [JsonPropertyName("managed_connection_id")]
    public string? ManagedConnectionId { get; set; }
    [JsonPropertyName("target_directory")]
    public string? TargetDirectory { get; set; }
}
