using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Automatically keeps media servers in sync for playlists whose explicit
/// PublishToMediaServer toggle is enabled. Runs best-effort after downloads
/// or local scans so playlists stored in Main library, an Archive, or a
/// Custom folder publish out of the box without manual Sync Job wiring.
/// </summary>
public sealed class AutoPublishService
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly MediaServerProfileStore _serverProfiles;
    private readonly SyncRuleProfileStore _ruleProfiles;
    private readonly ISyncJobRunner _jobRunner;
    private readonly ArchiveProfileStore _archiveProfiles;
    private readonly IMediaServerLibraryReaderFactory _readers;
    private readonly JellyfinSync? _jellyfinSync;
    private readonly ILogger<AutoPublishService> _logger;

    public AutoPublishService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        MediaServerProfileStore serverProfiles,
        SyncRuleProfileStore ruleProfiles,
        ISyncJobRunner jobRunner,
        ArchiveProfileStore archiveProfiles,
        IMediaServerLibraryReaderFactory readers,
        ILogger<AutoPublishService> logger,
        JellyfinSync? jellyfinSync = null)
    {
        _dbFactory = dbFactory;
        _serverProfiles = serverProfiles;
        _ruleProfiles = ruleProfiles;
        _jobRunner = jobRunner;
        _archiveProfiles = archiveProfiles;
        _readers = readers;
        _logger = logger;
        _jellyfinSync = jellyfinSync;
    }

    /// <summary>
    /// Ensures managed library scans are requested and runs configured (or
    /// default media-server) sync jobs for the playlist when
    /// PublishToMediaServer is enabled. Never throws on unreachable servers.
    /// </summary>
    public async Task PublishIfEnabledAsync(string playlistId, CancellationToken ct = default)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var playlist = await db.Playlists.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
            if (playlist is null || playlist.IsSystem || !playlist.PublishToMediaServer)
                return;

            var hasDownloaded = await db.Tracks.AsNoTracking()
                .AnyAsync(t => t.PlaylistEntityId == playlistId
                    && (t.DownloadStatus == "downloaded" || t.DownloadStatus == "upgradeable")
                    && t.CurrentPath != null, ct);
            if (!hasDownloaded) return;

            var servers = (await _serverProfiles.GetAllAsync(ct))
                .Where(s => !string.IsNullOrWhiteSpace(s.BaseUrl) && !string.IsNullOrWhiteSpace(s.ApiKey))
                .ToList();
            if (servers.Count == 0) return;

            // Ask connected servers with managed Jellyfin libraries to scan so
            // newly linked tracks are indexed before playlist upsert.
            foreach (var server in servers)
            {
                if (!string.Equals(server.Kind, MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase))
                    continue;
                var managed = await _archiveProfiles.GetManagedAsync(server.Id, ct);
                if (managed is null) continue;
                var reader = _readers.For(server.Kind);
                if (reader is null) continue;
                try
                {
                    await reader.TriggerScanAsync(new MediaServerConnection(
                        server.BaseUrl, server.ApiKey,
                        DownloadsLibraryService.UserIdFor(server), server.Id, server.Name), ct);
                    _jellyfinSync?.InvalidateLibraryCache();
                    _logger.LogInformation("Auto-publish triggered library scan on {Server} for '{Playlist}'",
                        server.Name, playlist.Name);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Auto-publish scan trigger failed for {Server}", server.Name);
                }
            }

            var ruleProfiles = await _ruleProfiles.EnsureDefaultsAsync("/app/playlists", servers, ct);
            var jobs = await db.SyncJobs.AsNoTracking()
                .Where(j => j.SourceId == playlistId)
                .ToListAsync(ct);

            if (jobs.Count == 0)
            {
                var mediaProfileIds = ruleProfiles
                    .Where(p => p.Kind != OutputTargetType.M3uFile && !string.IsNullOrWhiteSpace(p.MediaServerProfileId))
                    .Select(p => p.Id)
                    .ToList();
                if (mediaProfileIds.Count == 0) return;

                var created = await QuickSyncJobs.CreateAsync(
                    _dbFactory, _ruleProfiles,
                    new[] { (playlist.Id, playlist.Name) },
                    mediaProfileIds,
                    ScanSchedule.Manual,
                    ct);
                jobs = created.Created.ToList();
            }

            foreach (var jobEntity in jobs)
            {
                ct.ThrowIfCancellationRequested();
                var domainJob = SyncJobMapping.MapToDomain(jobEntity, ruleProfiles);
                var run = await _jobRunner.RunJobAsync(domainJob, ct);
                _logger.LogInformation(
                    "Auto-publish ran '{Job}' for '{Playlist}': {Status} ({Resolved}/{Total} resolved)",
                    domainJob.Name, playlist.Name, run.Status, run.ResolvedTracks, run.TotalTracks);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-publish failed for playlist {PlaylistId}", playlistId);
        }
    }
}
