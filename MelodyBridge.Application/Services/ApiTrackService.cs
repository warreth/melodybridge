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
public sealed record ApiJobLiveStage(string Stage, string? MelodyId = null, string? Plugin = null, string? Warning = null);

public sealed class ApiJobQueue
{
    public const int Capacity = 100;

    private readonly object _lock = new();
    private readonly Queue<string>[] _queues =
    {
        new(), // High
        new(), // Normal
        new(), // Low
    };
    private int _count;
    private readonly SemaphoreSlim _signal = new(0);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ApiJobLiveStage> _liveStages =
        new(StringComparer.Ordinal);

    public bool TryEnqueue(string jobId) => TryEnqueue(jobId, DownloadPriority.Normal);

    public bool TryEnqueue(string jobId, DownloadPriority priority)
    {
        lock (_lock)
        {
            if (_count >= Capacity) return false;
            _queues[(int)priority].Enqueue(jobId);
            _count++;
        }
        _signal.Release();
        return true;
    }

    public async ValueTask<string> DequeueAsync(CancellationToken ct)
    {
        while (true)
        {
            await _signal.WaitAsync(ct).ConfigureAwait(false);
            lock (_lock)
            {
                for (var i = 0; i < _queues.Length; i++)
                {
                    if (_queues[i].Count > 0)
                    {
                        _count--;
                        return _queues[i].Dequeue();
                    }
                }
            }
        }
    }

    public void SetStage(string jobId, string stage, string? melodyId = null, string? plugin = null, string? warning = null)
        => _liveStages[jobId] = new ApiJobLiveStage(stage, melodyId, plugin, warning);

    public void ClearStage(string jobId)
        => _liveStages.TryRemove(jobId, out _);

    public IReadOnlyDictionary<string, ApiJobLiveStage> SnapshotStages()
        => new Dictionary<string, ApiJobLiveStage>(_liveStages, StringComparer.Ordinal);
}

/// <summary>Processes queued API jobs one at a time.</summary>
public sealed class ApiJobWorker : BackgroundService
{
    private readonly ApiJobQueue _queue;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ApiJobWorker> _logger;
    private readonly LoopHeartbeatStore? _heartbeats;

    public ApiJobWorker(
        ApiJobQueue queue, IServiceScopeFactory scopes, ILogger<ApiJobWorker> logger,
        LoopHeartbeatStore? heartbeats = null)
    {
        _queue = queue;
        _scopes = scopes;
        _logger = logger;
        _heartbeats = heartbeats;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _heartbeats?.Beat(LoopHeartbeatStore.Keys.ApiJobWorker);
        using var concurrency = new SemaphoreSlim(3, 3);
        var inFlight = new List<Task>();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await concurrency.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            string jobId;
            try
            {
                jobId = await _queue.DequeueAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                concurrency.Release();
                break;
            }

            var task = Task.Run(async () =>
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<ApiTrackService>();
                    await service.ProcessJobAsync(jobId, stoppingToken);
                    _heartbeats?.Beat(LoopHeartbeatStore.Keys.ApiJobWorker);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    // Normal shutdown.
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "API job {JobId} failed", jobId);
                }
                finally
                {
                    concurrency.Release();
                }
            }, CancellationToken.None);

            inFlight.RemoveAll(t => t.IsCompleted);
            inFlight.Add(task);
        }
        if (inFlight.Count > 0)
        {
            await Task.WhenAll(inFlight);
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
            if ((playlist.IsSystem || playlist.PublishToMediaServer) && HasUsablePath(row))
                await _library.PublishTrackAsync(row.Id, connectionId: null, fileJustChanged: true, ct);
            if (HasUsablePath(row))
            {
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
                    RecordingKey = RecordingKey(request),
                    DurationSeconds = request.DurationSeconds,
                    TargetPlaylistId = playlist.Id,
                    RequestJson = null,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    CompletedAt = DateTime.UtcNow,
                };
                await SqliteDatabase.RetryBusyAsync(async () =>
                {
                    await using var completedDb = await _dbFactory.CreateDbContextAsync(ct);
                    completedDb.ApiJobs.Add(completed);
                    await completedDb.SaveChangesAsync(ct);
                    return true;
                }, ct: ct);
                return new ApiTrackOutcome(200, true, completed.Id, "completed",
                    row.CurrentPath, row.MelodyId);
            }
        }

        var (job, created) = await CreateOrFindOpenJobAsync(playlist, request, ct);
        if (!created)
        {
            return new ApiTrackOutcome(202, false, job.Id, job.Status, null, null);
        }
        var priority = DownloadPriorities.Parse(request.Priority);
        if (!_queue.TryEnqueue(job.Id, priority))
        {
            await MarkQueueFullAsync(job.Id, ct);
            return new ApiTrackOutcome(
                429, false, job.Id, "failed", null, null,
                "The API download queue is full; retry later.");
        }
        return new ApiTrackOutcome(202, false, job.Id, "queued", null, null);
    }

    private async Task<(ApiJobEntity Job, bool Created)> CreateOrFindOpenJobAsync(
        PlaylistEntity playlist, ApiTrackRequest request, CancellationToken ct)
    {
        var key = RecordingKey(request);
        return await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var existing = await db.ApiJobs.AsNoTracking().FirstOrDefaultAsync(job =>
                job.TargetPlaylistId == playlist.Id
                && job.RecordingKey == key
                && (job.Status == "queued" || job.Status == "downloading"), ct);
            if (existing is not null)
            {
                await transaction.CommitAsync(ct);
                return (existing, false);
            }
            var job = new ApiJobEntity
            {
                Status = "queued",
                AlreadyExists = false,
                Artist = request.Artist,
                Title = request.Title,
                Isrc = request.Isrc,
                RecordingMbid = request.RecordingMbid,
                RecordingKey = key,
                DurationSeconds = request.DurationSeconds,
                Format = NormalizeFormat(request.Format),
                Priority = DownloadPriorities.Normalize(request.Priority),
                TargetPlaylistId = playlist.Id,
                RequestJson = JsonSerializer.Serialize(request),
            };
            db.ApiJobs.Add(job);
            try
            {
                await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
            }
            catch (DbUpdateException)
            {
                // Another request won the unique open-job key. Return its
                // row instead of surfacing a 500 or a duplicate job.
                try { await transaction.RollbackAsync(ct); } catch { }
                var winner = await db.ApiJobs.AsNoTracking().FirstOrDefaultAsync(existingJob =>
                    existingJob.TargetPlaylistId == playlist.Id
                    && existingJob.RecordingKey == key
                    && (existingJob.Status == "queued"
                        || existingJob.Status == "downloading"), ct);
                if (winner is not null) return (winner, false);
                throw;
            }
            await transaction.CommitAsync(ct);
            return (job, true);
        }, ct: ct);
    }

    private async Task MarkQueueFullAsync(string jobId, CancellationToken ct)
    {
        try
        {
            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var job = await db.ApiJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
                if (job is not null)
                {
                    job.Status = "failed";
                    job.Error = "The API download queue is full; retry later.";
                    job.UpdatedAt = DateTime.UtcNow;
                    job.CompletedAt = DateTime.UtcNow;
                    job.RequestJson = null;
                    await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
                }
                return true;
            }, ct: ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not mark API job {JobId} as queue-full", jobId);
        }
    }

    /// <summary>Runs one stored job. The controller never waits for a download.</summary>
    public async Task ProcessJobAsync(string jobId, CancellationToken ct = default)
    {
        ApiJobEntity? job;
        try
        {
            job = await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var row = await db.ApiJobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
                if (row is null || row.Status is "completed" or "failed") return null;
                row.Status = "downloading";
                row.UpdatedAt = DateTime.UtcNow;
                await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
                return row;
            }, ct: ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "API job {JobId} could not move from queued to downloading", jobId);
            await FailAsync(jobId, "could not start the download job", ct);
            return;
        }
        if (job is null) return;
        _queue.SetStage(job.Id, "searching");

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
                if (HasUsablePath(linked))
                {
                    if (playlist.IsSystem || playlist.PublishToMediaServer)
                        await _library.PublishTrackAsync(linked.Id, connectionId: null, fileJustChanged: true, ct);
                    await CompleteAsync(job.Id, linked, alreadyExists: true, plugin: match.SourcePluginId, ct);
                    return;
                }
            }

            var melodyId = MelodyIds.ForExternal(
                job.RecordingMbid, job.Isrc, job.Artist, job.Title,
                job.DurationSeconds is > 0
                    ? TimeSpan.FromSeconds(job.DurationSeconds.Value)
                    : null);
            var row = await AddRequestedRowAsync(playlist, job, melodyId, ct);
            var explicitFormat = !string.IsNullOrWhiteSpace(job.Format)
                && !string.Equals(job.Format, "default", StringComparison.OrdinalIgnoreCase);
            bool? strictOverride = explicitFormat ? true : null;
            _queue.SetStage(job.Id, "downloading", melodyId);
            var priority = DownloadPriorities.Parse(job.Priority);
            var result = await _store.DownloadTrackAsync(
                row.Id, requested, strictOverride, ct, priority);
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
                    failed.RequestJson = null;
                    await failedDb.SaveChangesAsync(ct);
                }
                return;
            }

            await using (var doneDb = await _dbFactory.CreateDbContextAsync(ct))
            {
                var rowNow = await doneDb.Tracks.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.Id == row.Id, ct);
                if (!HasUsablePath(rowNow))
                {
                    await FailAsync(jobId, "the download completed without a readable file", ct);
                    return;
                }
                // The pipeline already linked the result into any managed
                // Jellyfin library and requested its scan.
                var plugin = rowNow?.SourcePluginId ?? _downloadManager.LastPluginId(row.MelodyId ?? "");
                await CompleteAsync(jobId, rowNow, alreadyExists: false, plugin: plugin, ct);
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
        finally
        {
            _queue.ClearStage(jobId);
        }
    }

    private async Task<TrackEntity> AddRequestedRowAsync(
        PlaylistEntity playlist, ApiJobEntity job, string melodyId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var title = Normalize(job.Title);
        var artist = Normalize(job.Artist);
        var candidates = await db.Tracks
            .Where(t => t.PlaylistEntityId == playlist.Id
                && (t.MelodyId == melodyId
                    || (!string.IsNullOrWhiteSpace(job.Isrc) && t.Isrc == job.Isrc)
                    || (!string.IsNullOrWhiteSpace(job.RecordingMbid)
                        && t.RecordingMbid == job.RecordingMbid)
                    || (t.Title != null && t.Artist != null
                        && t.Title.ToLower() == title
                        && t.Artist.ToLower() == artist)))
            .ToListAsync(ct);
        var row = candidates.FirstOrDefault(t =>
            string.Equals(t.MelodyId, melodyId, StringComparison.Ordinal)
            || (!string.IsNullOrWhiteSpace(job.Isrc)
                && string.Equals(MelodyIds.NormalizeIsrc(t.Isrc),
                    MelodyIds.NormalizeIsrc(job.Isrc), StringComparison.Ordinal))
            || (!string.IsNullOrWhiteSpace(job.RecordingMbid)
                && string.Equals(t.RecordingMbid, job.RecordingMbid,
                    StringComparison.OrdinalIgnoreCase))
            || (Normalize(t.Title) == title && Normalize(t.Artist) == artist
                && DurationsClose(t.DurationMs,
                    job.DurationSeconds is > 0
                        ? TimeSpan.FromSeconds(job.DurationSeconds.Value)
                        : null)));
        if (row is not null)
        {
            // The existing row did not satisfy this request's quality (it
            // would have answered already), so fetch a fresh file instead
            // of pausing on the same dedup candidate.
            row.SkipDedup = true;
            row.DownloadStatus = "pending";
            row.DownloadError = null;
            row.Warning = null;
            await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
            return row;
        }

        // Shift existing rows down so newly requested downloads always appear at the top.
        await SqliteDatabase.RetryBusyAsync(() => db.Tracks
            .Where(t => t.PlaylistEntityId == playlist.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Position, t => (t.Position ?? 0) + 1), ct), ct: ct);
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
            Position = 0,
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
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
        return row;
    }

    private async Task CompleteAsync(
        string jobId, TrackEntity? row, bool alreadyExists, string? plugin, CancellationToken ct)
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
        job.Plugin = string.IsNullOrWhiteSpace(plugin) ? row?.SourcePluginId : plugin;
        job.Error = null;
        job.UpdatedAt = DateTime.UtcNow;
        job.CompletedAt = DateTime.UtcNow;
        job.RequestJson = null;
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
    }

    private async Task FailAsync(string jobId, string error, CancellationToken ct)
    {
        try
        {
            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(CancellationToken.None);
                var job = await db.ApiJobs.FirstOrDefaultAsync(
                    j => j.Id == jobId, CancellationToken.None);
                if (job is not null)
                {
                    job.Status = "failed";
                    job.Error = error.Length <= 2000 ? error : error[..2000];
                    job.UpdatedAt = DateTime.UtcNow;
                    job.CompletedAt = DateTime.UtcNow;
                    job.RequestJson = null;
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                return true;
            }, ct: CancellationToken.None);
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

        // Keep the job log useful instead of growing forever. Finished
        // jobs older than 30 days and everything beyond the newest 5000
        // rows are removed; open jobs are never touched here.
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var old = await db.ApiJobs
            .Where(job => (job.Status == "completed" || job.Status == "failed")
                && job.UpdatedAt < cutoff)
            .ToListAsync(ct);
        if (old.Count > 0) db.ApiJobs.RemoveRange(old);

        var finished = await db.ApiJobs.AsNoTracking()
            .Where(job => job.Status == "completed" || job.Status == "failed")
            .OrderByDescending(job => job.CreatedAt)
            .Skip(5000)
            .Select(job => job.Id)
            .ToListAsync(ct);
        if (finished.Count > 0)
        {
            var extra = await db.ApiJobs.Where(job => finished.Contains(job.Id)).ToListAsync(ct);
            db.ApiJobs.RemoveRange(extra);
        }
        if (old.Count > 0 || finished.Count > 0) await db.SaveChangesAsync(ct);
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
            .Where(track =>
                track.MelodyId == melodyId
                || (!string.IsNullOrWhiteSpace(request.Isrc)
                    && (track.Isrc == request.Isrc
                        || track.Isrc == MelodyIds.NormalizeIsrc(request.Isrc)))
                || (!string.IsNullOrWhiteSpace(request.RecordingMbid)
                    && track.RecordingMbid == request.RecordingMbid)
                || (track.Title != null && track.Artist != null
                    && track.Title.ToLower() == title
                    && track.Artist.ToLower() == artist))
            .ToListAsync(ct);
        var archiveRoots = await TrackLinker.ArchiveRootsAsync(db, ct);
        var primaryFolders = await TrackLinker.ResolvePlaylistFoldersByIdAsync(db, ct);
        return rows
            .Where(track => track.CurrentPath is { Length: > 0 } && File.Exists(track.CurrentPath))
            .Where(track => !TrackLinker.IsSecondaryArchivePath(track, archiveRoots, primaryFolders))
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
        if (request.Title.Length > 512)
            return "title must be at most 512 characters.";
        if (request.Artist.Length > 256)
            return "artist must be at most 256 characters.";
        if (request.Isrc is { Length: > 32 })
            return "isrc must be at most 32 characters.";
        if (request.RecordingMbid is { Length: > 64 })
            return "recording_mbid must be at most 64 characters.";
        if (request.TargetPlaylist is { Length: > 64 })
            return "target_playlist must be at most 64 characters.";
        if (HasControlCharacters(request.Title)
            || HasControlCharacters(request.Artist)
            || HasControlCharacters(request.Isrc)
            || HasControlCharacters(request.RecordingMbid)
            || HasControlCharacters(request.TargetPlaylist))
        {
            return "metadata fields cannot contain control characters or newlines.";
        }
        if (!string.IsNullOrWhiteSpace(request.Isrc))
        {
            var normalized = MelodyIds.NormalizeIsrc(request.Isrc);
            if (normalized.Length != 12
                || !normalized.All(char.IsAsciiLetterOrDigit))
            {
                return "isrc must contain 12 letters or digits after stripping separators.";
            }
        }
        if (!string.IsNullOrWhiteSpace(request.RecordingMbid)
            && !Guid.TryParse(request.RecordingMbid, out _))
        {
            return "recording_mbid must be a UUID.";
        }
        return null;
    }

    private static bool HasControlCharacters(string? value)
        => !string.IsNullOrEmpty(value) && value.Any(char.IsControl);

    private static bool HasUsablePath(TrackEntity? row)
        => row?.CurrentPath is { Length: > 0 } path && File.Exists(path);

    private static string RecordingKey(ApiTrackRequest request)
        => MelodyIds.ForExternal(
            request.RecordingMbid, request.Isrc, request.Artist, request.Title,
            request.DurationSeconds is > 0
                ? TimeSpan.FromSeconds(request.DurationSeconds.Value)
                : null);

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

    /// <summary>Public status shape for the controller and its tests.</summary>
    public static ApiJobStatus ToStatus(ApiJobEntity job) => new(
        job.Id, job.Status, job.AlreadyExists, job.Path, job.MelodyId,
        job.Format, job.Bitrate, job.Error, job.CreatedAt, job.UpdatedAt, job.CompletedAt);
}
