using System.Text.Json;
using System.Threading.Channels;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Application.Services;

/// <summary>
/// In-memory hand-off between the v1 controller and the download worker.
/// The job row is already in SQLite, so a restart never loses the request;
/// the queue only decides which process picks it up.
/// </summary>
public sealed class ApiJobQueue
{
    private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();

    public void Enqueue(string jobId) => _channel.Writer.TryWrite(jobId);

    public ValueTask<string> DequeueAsync(CancellationToken ct)
        => _channel.Reader.ReadAsync(ct);
}

/// <summary>Processes queued API jobs one at a time.</summary>
public sealed class ApiJobWorker : BackgroundService
{
    private readonly ApiJobQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ApiJobWorker> _logger;

    public ApiJobWorker(
        ApiJobQueue queue, IServiceScopeFactory scopes, ILogger<ApiJobWorker> logger)
    {
        _queue = queue;
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            string jobId;
            try
            {
                jobId = await _queue.DequeueAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                using var scope = _scopes.CreateScope();
                var service = scope.ServiceProvider.GetRequiredService<ApiTrackService>();
                await service.ProcessJobAsync(jobId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "API job {JobId} failed", jobId);
            }
        }
    }
}

/// <summary>
/// The v1 request logic: idempotency, the persistent job row, and the
/// normal download pipeline with the track placed in the chosen playlist.
/// </summary>
public sealed class ApiTrackService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly PlaylistStore _store;
    private readonly DownloadsPlaylistService _downloads;
    private readonly DownloadsLibraryService _library;
    private readonly ApiJobQueue _queue;
    private readonly IDownloadManager _downloadManager;
    private readonly ILogger<ApiTrackService> _logger;

    public ApiTrackService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        PlaylistStore store,
        DownloadsPlaylistService downloads,
        DownloadsLibraryService library,
        ApiJobQueue queue,
        IDownloadManager downloadManager,
        ILogger<ApiTrackService> logger)
    {
        _dbFactory = dbFactory;
        _store = store;
        _downloads = downloads;
        _library = library;
        _queue = queue;
        _downloadManager = downloadManager;
        _logger = logger;
    }

    /// <summary>
    /// Answers a request now when the song is already present in matching
    /// quality; otherwise records a queued job and lets the worker run it.
    /// </summary>
    public async Task<ApiTrackOutcome> RequestAsync(
        ApiTrackRequest request, CancellationToken ct = default)
    {
        var validation = Validate(request);
        if (validation is not null) return new ApiTrackOutcome(400, false, null, null, null, null, validation);

        await _downloads.EnsureAsync(ct);
        var playlist = await ResolvePlaylistAsync(request.TargetPlaylist, ct);
        if (playlist is null)
            return new ApiTrackOutcome(404, false, null, null, null, null,
                "The target playlist was not found.");

        var requested = ApiTrackFormats.ToQuality(request.Format)
            ?? PlaylistStore.ParseQuality(playlist.PreferredFormat);
        var match = await FindLocalAsync(request, requested, ct);
        if (match is not null && QualityMatches(match, requested))
        {
            var row = await _store.ImportExistingFileAsync(
                playlist.Id, ToTrack(match), match.MelodyId!, match.CurrentPath!,
                requested, TrackOrigins.Api, ct);
            if (playlist.IsSystemDownloads)
                await _library.PublishTrackAsync(row.Id, ct);
            var completed = new ApiJobEntity
            {
                Status = "completed",
                AlreadyExists = true,
                Path = row.CurrentPath,
                MelodyId = row.MelodyId,
                Format = row.MediaType,
                Bitrate = row.Bitrate,
                Artist = request.Artist,
                Title = request.Title,
                Isrc = request.Isrc,
                RecordingMbid = request.RecordingMbid,
                DurationSeconds = request.DurationSeconds,
                TargetPlaylistId = playlist.Id,
                RequestJson = JsonSerializer.Serialize(request),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                CompletedAt = DateTime.UtcNow,
            };
            await using (var completedDb = await _dbFactory.CreateDbContextAsync(ct))
            {
                completedDb.ApiJobs.Add(completed);
                await completedDb.SaveChangesAsync(ct);
            }
            return new ApiTrackOutcome(200, true, completed.Id, "completed",
                row.CurrentPath, row.MelodyId);
        }

        var job = new ApiJobEntity
        {
            Status = "queued",
            AlreadyExists = false,
            Artist = request.Artist,
            Title = request.Title,
            Isrc = request.Isrc,
            RecordingMbid = request.RecordingMbid,
            DurationSeconds = request.DurationSeconds,
            Format = NormalizeFormat(request.Format),
            TargetPlaylistId = playlist.Id,
            RequestJson = JsonSerializer.Serialize(request),
        };
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            db.ApiJobs.Add(job);
            await db.SaveChangesAsync(ct);
        }
        _queue.Enqueue(job.Id);
        return new ApiTrackOutcome(202, false, job.Id, "queued", null, null);
    }

    /// <summary>Runs one stored job. The controller never waits for a download.</summary>
    public async Task ProcessJobAsync(string jobId, CancellationToken ct = default)
    {
        ApiJobEntity? job;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            job = await db.ApiJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
            if (job is null || job.Status is "completed" or "failed") return;
            job.Status = "downloading";
            job.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        Report(job.Id, job.Artist, job.Title, "searching", null, null, null);

        try
        {
            var request = new ApiTrackRequest
            {
                Isrc = job.Isrc,
                RecordingMbid = job.RecordingMbid,
                Artist = job.Artist,
                Title = job.Title,
                DurationSeconds = job.DurationSeconds,
                Format = job.Format,
                TargetPlaylist = job.TargetPlaylistId,
            };
            await _downloads.EnsureAsync(ct);
            var playlist = await ResolvePlaylistAsync(job.TargetPlaylistId, ct)
                ?? throw new InvalidOperationException("The target playlist was not found.");
            var requested = ApiTrackFormats.ToQuality(job.Format)
                ?? PlaylistStore.ParseQuality(playlist.PreferredFormat);

            // A second request that arrived while this one queued may have
            // produced the file already.
            var match = await FindLocalAsync(request, requested, ct);
            if (match is not null && QualityMatches(match, requested))
            {
                var linked = await _store.ImportExistingFileAsync(
                    playlist.Id, ToTrack(match), match.MelodyId!, match.CurrentPath!,
                    requested, TrackOrigins.Api, ct);
                if (playlist.IsSystemDownloads)
                    await _library.PublishTrackAsync(linked.Id, ct);
                await CompleteAsync(job.Id, linked, alreadyExists: true, ct);
                return;
            }

            var melodyId = MelodyIds.ForExternal(
                job.RecordingMbid, job.Isrc, job.Artist, job.Title,
                job.DurationSeconds is > 0
                    ? TimeSpan.FromSeconds(job.DurationSeconds.Value)
                    : null);
            var row = await AddRequestedRowAsync(playlist, job, melodyId, ct);
            var explicitFormat = !string.IsNullOrWhiteSpace(job.Format)
                && !string.Equals(job.Format, "default", StringComparison.OrdinalIgnoreCase);
            Report(job.Id, job.Artist, job.Title, "downloading", null, null, null);
            var result = await _store.DownloadTrackAsync(row.Id, requested, explicitFormat, ct);
            if (result != "downloaded")
            {
                await using var failedDb = await _dbFactory.CreateDbContextAsync(ct);
                var failed = await failedDb.ApiJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
                var rowNow = await failedDb.Tracks.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == row.Id, ct);
                if (failed is not null)
                {
                    failed.Status = "failed";
                    failed.Error = rowNow?.DownloadError ?? result;
                    failed.Path = rowNow?.CurrentPath;
                    failed.MelodyId = rowNow?.MelodyId;
                    failed.UpdatedAt = DateTime.UtcNow;
                    failed.CompletedAt = DateTime.UtcNow;
                    await failedDb.SaveChangesAsync(ct);
                }
                Report(job.Id, job.Artist, job.Title, "failed",
                    rowNow?.CurrentPath is { Length: > 0 } p ? p : null,
                    _downloadManager.LastPluginId(row.MelodyId ?? ""),
                    rowNow?.DownloadError ?? result);
                return;
            }

            await using (var doneDb = await _dbFactory.CreateDbContextAsync(ct))
            {
                var rowNow = await doneDb.Tracks.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == row.Id, ct);
                // The pipeline already linked a Downloads result into the
                // managed library and requested its scan.
                await CompleteAsync(jobId, rowNow, alreadyExists: false, ct);
                Report(job.Id, job.Artist, job.Title, "done", rowNow?.CurrentPath,
                    _downloadManager.LastPluginId(row.MelodyId ?? ""), null);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await FailAsync(jobId, "cancelled", ct);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "API job {JobId} failed", jobId);
            await FailAsync(jobId, ex.Message, ct);
        }
    }

    private async Task<TrackEntity> AddRequestedRowAsync(
        PlaylistEntity playlist, ApiJobEntity job, string melodyId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.Tracks.FirstOrDefaultAsync(t =>
            t.PlaylistEntityId == playlist.Id && t.MelodyId == melodyId, ct);
        if (row is not null)
        {
            // The existing row did not satisfy this request's quality (it
            // would have answered already), so fetch a fresh file instead
            // of pausing on the same dedup candidate.
            row.SkipDedup = true;
            row.DownloadStatus = "pending";
            row.DownloadError = null;
            await db.SaveChangesAsync(ct);
            return row;
        }

        var count = await db.Tracks.CountAsync(t => t.PlaylistEntityId == playlist.Id, ct);
        row = new TrackEntity
        {
            MelodyId = melodyId,
            Title = job.Title,
            Artist = job.Artist,
            Isrc = job.Isrc,
            RecordingMbid = job.RecordingMbid,
            DurationMs = job.DurationSeconds is > 0
                ? (long)TimeSpan.FromSeconds(job.DurationSeconds.Value).TotalMilliseconds
                : null,
            Position = count,
            DownloadStatus = "pending",
            PlaylistEntityId = playlist.Id,
            Origin = TrackOrigins.Api,
            PinnedLocal = true,
            // The request names the wanted quality; an existing lower
            // quality file must not pause this as a dedup review.
            SkipDedup = true,
            AddedAt = DateTime.UtcNow,
            Platform = "External",
        };
        db.Tracks.Add(row);
        var playlistRow = await db.Playlists.FirstAsync(p => p.Id == playlist.Id, ct);
        playlistRow.TrackCount = await db.Tracks.CountAsync(t => t.PlaylistEntityId == playlist.Id, ct) + 1;
        await db.SaveChangesAsync(ct);
        return row;
    }

    private async Task CompleteAsync(
        string jobId, TrackEntity? row, bool alreadyExists, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var job = await db.ApiJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return;
        job.Status = "completed";
        job.AlreadyExists = alreadyExists;
        job.Path = row?.CurrentPath;
        job.MelodyId = row?.MelodyId;
        job.Format = row?.MediaType;
        job.Bitrate = row?.Bitrate;
        job.Error = null;
        job.UpdatedAt = DateTime.UtcNow;
        job.CompletedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task FailAsync(string jobId, string error, CancellationToken ct)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
            var job = await db.ApiJobs.FirstOrDefaultAsync(j => j.Id == jobId, CancellationToken.None);
            if (job is null) return;
            job.Status = "failed";
            job.Error = error.Length <= 2000 ? error : error[..2000];
            job.UpdatedAt = DateTime.UtcNow;
            job.CompletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch
        {
            // The next status read still shows the queued/downloading row;
            // startup cleanup marks it failed.
        }
    }

    /// <summary>
    /// Marks jobs a crash left queued or downloading as failed. A caller
    /// then gets a real answer instead of polling forever.
    /// </summary>
    public static async Task<int> CleanupStaleAsync(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var stale = await db.ApiJobs
            .Where(job => job.Status == "queued" || job.Status == "downloading")
            .ToListAsync(ct);
        foreach (var job in stale)
        {
            job.Status = "failed";
            job.Error = "interrupted by a restart";
            job.UpdatedAt = DateTime.UtcNow;
            job.CompletedAt = DateTime.UtcNow;
        }
        if (stale.Count > 0) await db.SaveChangesAsync(ct);
        return stale.Count;
    }

    private async Task<PlaylistEntity?> ResolvePlaylistAsync(
        string? target, CancellationToken ct)
    {
        var wanted = (target ?? "").Trim();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        if (wanted.Length == 0
            || wanted.Equals("downloads", StringComparison.OrdinalIgnoreCase)
            || wanted.Equals(SystemPlaylists.DownloadsId, StringComparison.OrdinalIgnoreCase))
        {
            return await db.Playlists.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.DownloadsId, ct);
        }
        return await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == wanted || p.Name == wanted, ct);
    }

    private async Task<TrackEntity?> FindLocalAsync(
        ApiTrackRequest request, DownloadQuality requested, CancellationToken ct)
    {
        var isrc = MelodyIds.NormalizeIsrc(request.Isrc);
        var title = Normalize(request.Title);
        var artist = Normalize(request.Artist);
        var duration = request.DurationSeconds is > 0
            ? TimeSpan.FromSeconds(request.DurationSeconds.Value)
            : (TimeSpan?)null;
        var melodyId = MelodyIds.ForExternal(
            request.RecordingMbid, request.Isrc, request.Artist, request.Title, duration);

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.Tracks.AsNoTracking()
            .Where(track => track.CurrentPath != null && track.DownloadStatus == "downloaded"
                && track.ReviewKind == null)
            .ToListAsync(ct);
        var archiveRoots = await TrackLinker.ArchiveRootsAsync(db, ct);
        return rows
            .Where(track => track.CurrentPath is { Length: > 0 } && File.Exists(track.CurrentPath))
            .Where(track => !TrackLinker.IsArchivePath(track.CurrentPath, archiveRoots))
            .Where(track =>
                string.Equals(track.MelodyId, melodyId, StringComparison.Ordinal)
                || (isrc.Length > 0 && MelodyIds.NormalizeIsrc(track.Isrc) == isrc)
                || (!string.IsNullOrWhiteSpace(request.RecordingMbid)
                    && string.Equals(track.RecordingMbid, request.RecordingMbid,
                        StringComparison.OrdinalIgnoreCase))
                || (Normalize(track.Title) == title && Normalize(track.Artist) == artist
                    && DurationsClose(track.DurationMs, duration)))
            .OrderByDescending(track => QualityMatches(track, requested))
            .ThenByDescending(track => track.IsHardLink == false)
            .ThenByDescending(track => track.LastSeenAt ?? DateTime.MinValue)
            .FirstOrDefault();
    }

    private static bool QualityMatches(TrackEntity track, DownloadQuality requested)
    {
        var format = track.MediaType;
        if (string.IsNullOrWhiteSpace(format) && track.CurrentPath is { Length: > 0 } path)
            format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return DedupQuality.Matches(format, track.Bitrate, requested);
    }

    private static bool DurationsClose(long? localMs, TimeSpan? wanted)
    {
        if (localMs is not > 0 || wanted is not { TotalMilliseconds: > 0 }) return false;
        return Math.Abs(localMs.Value - wanted.Value.TotalMilliseconds) <= 5000;
    }

    private static string Normalize(string? value)
        => (value ?? "").Trim().ToLowerInvariant();

    private static string? NormalizeFormat(string? format)
    {
        var value = (format ?? "").Trim().ToLowerInvariant();
        return value is "opus" or "flac" or "mp3" ? value : "default";
    }

    private static string? Validate(ApiTrackRequest request)
    {
        if (!ApiTrackFormats.IsKnown(request.Format))
            return "format must be default, mp3, opus or flac.";
        if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Artist))
            return "artist and title are required.";
        if (request.DurationSeconds is < 0)
            return "duration_seconds cannot be negative.";
        if (!string.IsNullOrWhiteSpace(request.RecordingMbid)
            && !Guid.TryParse(request.RecordingMbid, out _))
        {
            return "recording_mbid must be a UUID.";
        }
        return null;
    }

    private static Track ToTrack(TrackEntity row) => new()
    {
        Title = row.Title,
        Artist = row.Artist,
        Album = row.Album,
        AlbumArtist = row.AlbumArtist,
        CoverUrl = row.CoverUrl,
        Isrc = row.Isrc,
        RecordingMbid = row.RecordingMbid,
        Duration = row.DurationMs is > 0
            ? TimeSpan.FromMilliseconds(row.DurationMs.Value)
            : null,
        SourcePlatform = Platform.Unknown,
        IsLiked = row.IsLiked,
    };

    private void Report(
        string jobId, string? artist, string? title, string status,
        string? path, string? plugin, string? warning)
        => _downloadManager.ReportProgress(new DownloadProgress(
            "api:" + jobId,
            string.Join(" - ", new[] { artist, title }.Where(part => !string.IsNullOrWhiteSpace(part))),
            status, plugin, path, MatchConfidence.High, warning));

    /// <summary>Public status shape for the controller and its tests.</summary>
    public static ApiJobStatus ToStatus(ApiJobEntity job) => new(
        job.Id, job.Status, job.AlreadyExists, job.Path, job.MelodyId,
        job.Format, job.Bitrate, job.Error, job.CreatedAt, job.UpdatedAt, job.CompletedAt);
}
