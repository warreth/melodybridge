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
/// MelodyBrain): request a track, read its status, manage the Downloads
/// policy and share the default media connection. Thin on purpose: every
/// decision lives in an Application or Infrastructure service.
/// </summary>
[ApiController]
[Route("api/v1")]
[ApiKeyAuth]
public sealed class ApiV1Controller : ControllerBase
{
    private readonly ApiTrackService _tracks;
    private readonly PlaylistStore _store;
    private readonly DownloadsPlaylistService _downloads;
    private readonly DefaultConnectionService _connections;
    private readonly MediaServerProfileStore _profiles;
    private readonly SettingsStore _settings;
    private readonly LikedPlaylistService? _liked;
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly ILogger<ApiV1Controller> _logger;

    public ApiV1Controller(
        ApiTrackService tracks,
        PlaylistStore store,
        DownloadsPlaylistService downloads,
        DefaultConnectionService connections,
        MediaServerProfileStore profiles,
        SettingsStore settings,
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        ILogger<ApiV1Controller> logger,
        LikedPlaylistService? liked = null)
    {
        _tracks = tracks;
        _store = store;
        _downloads = downloads;
        _connections = connections;
        _profiles = profiles;
        _settings = settings;
        _liked = liked;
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
                "tracks", "downloads_settings", "shared_connections",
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

    [HttpGet("downloads-playlist/settings")]
    public async Task<IActionResult> DownloadsSettings(CancellationToken ct)
    {
        var playlist = await _downloads.EnsureAsync(ct);
        return Ok(SettingsBody(playlist));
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
        await _downloads.UpdateSettingsAsync(
            request.RetentionDays,
            request.MaxGb is { } gb ? (long)(gb * 1024 * 1024 * 1024) : null,
            request.Quality,
            request.ManagedConnectionId,
            ct: ct);
        var updated = await _downloads.GetAsync(ct) ?? playlist;
        return Ok(SettingsBody(updated));
    }

    [HttpGet("connections/default")]
    public async Task<IActionResult> DefaultConnection(
        [FromQuery] bool includeSecrets, CancellationToken ct)
    {
        var include = await ResolveSecretExportAsync(includeSecrets, ct);
        if (include is null)
            return StatusCode(403, new { error = "credential export is disabled" });

        var view = await _connections.GetAsync(ct);
        return view is null ? NotFound(new { error = "no default media connection is configured" })
            : Ok(ConnectionBody(view, include.Value));
    }

    [HttpPost("connections/default")]
    public async Task<IActionResult> SaveDefaultConnection(
        [FromBody] DefaultConnectionRequest request,
        [FromQuery] bool includeSecrets, CancellationToken ct)
    {
        var include = await ResolveSecretExportAsync(includeSecrets, ct);
        if (include is null)
            return StatusCode(403, new { error = "credential export is disabled" });

        try
        {
            var view = await _connections.SaveAsync(request, ct);
            return Ok(ConnectionBody(view, include.Value));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving the default media connection failed");
            return StatusCode(500, new { error = "internal server error" });
        }
    }

    private async Task<bool?> ResolveSecretExportAsync(
        bool requested, CancellationToken ct)
    {
        if (!requested) return false;
        return await ApiCredentialExport.IsAllowedAsync(_settings, ct) ? true : null;
    }

    private static object SettingsBody(PlaylistEntity playlist) => new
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
    };

    private static object ConnectionBody(
        DefaultConnectionView view, bool includeSecrets) => new
    {
        id = view.Id,
        name = view.Name,
        kind = view.Kind.ToLowerInvariant(),
        url = view.Url,
        username = view.Username,
        has_api_key = !string.IsNullOrWhiteSpace(view.ApiKey),
        has_token = !string.IsNullOrWhiteSpace(view.ApiKey),
        api_key = includeSecrets ? view.ApiKey : null,
        token = includeSecrets ? view.ApiKey : null,
        user_id = view.UserId,
        has_managed_library = view.HasManagedLibrary,
        library_path = view.LibraryPath,
        warning = view.Warning,
    };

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
}
