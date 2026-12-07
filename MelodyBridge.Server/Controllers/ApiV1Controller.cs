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
        IDownloadManager? downloadManager = null)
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
        _dbFactory = dbFactory;
        _logger = logger;
    }

    [HttpGet("health")]
    public async Task<IActionResult> Health(CancellationToken ct)
    {
        await _downloads.EnsureAsync(ct);
        if (_liked is not null) await _liked.EnsureAsync(ct);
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
            },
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

        var live = (_downloadManager?.SnapshotProgress() ?? Array.Empty<DownloadProgress>())
            .Where(p => p.MelodyId.StartsWith("api:", StringComparison.Ordinal))
            .ToDictionary(p => p.MelodyId[4..], StringComparer.Ordinal);

        var items = jobs.Select(job =>
        {
            live.TryGetValue(job.Id, out var progress);
            var stage = job.Status switch
            {
                "completed" => "done",
                "failed" => "failed",
                "downloading" => progress?.Status is { Length: > 0 } st ? st : "downloading",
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
                plugin = progress?.Plugin,
                error = job.Error ?? progress?.Warning,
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
            playlist.TargetDirectory, musicPath, playlist.Name, playlistFolders);
        return new
        {
            playlist_id = playlist.Id,
            name = playlist.Name,
            retention_days = DownloadsPlaylistService.EffectiveRetentionDays(playlist),
            max_gb = Math.Round(
                DownloadsPlaylistService.EffectiveMaxBytes(playlist) / 1024d / 1024d / 1024d, 2),
            max_bytes = DownloadsPlaylistService.EffectiveMaxBytes(playlist),
            quality = playlist.PreferredFormat,
            quality_name = ApiTrackFormats.QualityName(playlist.PreferredFormat),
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
        error = job.Error,
        created_at = job.CreatedAt,
        updated_at = job.UpdatedAt,
        completed_at = job.CompletedAt,
    };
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
    [JsonPropertyName("managed_connection_id")]
    public string? ManagedConnectionId { get; set; }
    [JsonPropertyName("target_directory")]
    public string? TargetDirectory { get; set; }
}
