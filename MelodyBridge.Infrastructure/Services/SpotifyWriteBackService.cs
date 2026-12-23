using System.Collections.Concurrent;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>Result of a dry-run preview or live write-back push to Spotify via sp_dc.</summary>
public sealed record SpotifyWriteBackResult(
    bool Succeeded,
    bool DryRun,
    bool BlockedBySafetyGuard,
    bool RequiresBulkDeleteConfirm,
    string? SpotifyPlaylistId,
    string? SpotifyPlaylistName,
    int LocalTotal,
    int ResolvedCount,
    int RemoteTotal,
    int AddedCount,
    int RemovedCount,
    IReadOnlyList<string> UnresolvedTracks,
    string Summary,
    string? Error);

/// <summary>Outcome of a scheduled or manual sweep across enabled Spotify write-back targets.</summary>
public sealed record SpotifyWriteBackCycleResult(
    int Pushed,
    int Blocked,
    int Failed,
    int SkippedNoCookie);

/// <summary>
/// Strictly opt-in 2-way write-back that pushes a MelodyBridge playlist or Liked Songs
/// back to Spotify using the saved <c>sp_dc</c> session cookie.
/// Completely separated from pull Sources and protected against partial reads, zero
/// matches, and accidental bulk deletions (25% or 50-track hard threshold).
/// </summary>
public sealed class SpotifyWriteBackService
{
    public const int BulkDeleteMaxAbsolute = 50;
    public const double BulkDeleteMaxFraction = 0.25;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SpotifyWebWriteClient _client;
    private readonly DataChangeTracker? _changes;
    private readonly ILogger<SpotifyWriteBackService> _logger;

    public SpotifyWriteBackService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SpotifyWebWriteClient client,
        ILogger<SpotifyWriteBackService> logger,
        DataChangeTracker? changes = null)
    {
        _dbFactory = dbFactory;
        _client = client;
        _logger = logger;
        _changes = changes;
    }

    private static SemaphoreSlim GateFor(string playlistId)
        => Gates.GetOrAdd(playlistId, _ => new SemaphoreSlim(1, 1));

    public Task<bool> HasCookieAsync(CancellationToken ct = default)
        => _client.HasCookieAsync(ct);

    public Task<IReadOnlyList<SpotifyOwnedPlaylist>> GetOwnedPlaylistsAsync(CancellationToken ct = default)
        => _client.GetOwnedPlaylistsAsync(ct);

    public async Task<int> GetEnabledCountAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.SpotifyWriteBackTargets.AsNoTracking()
            .CountAsync(t => t.Enabled, ct);
    }

    public async Task<SpotifyWriteBackTargetEntity?> GetTargetAsync(
        string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.SpotifyWriteBackTargets.AsNoTracking()
            .FirstOrDefaultAsync(t => t.PlaylistEntityId == playlistId, ct);
    }

    public async Task<SpotifyWriteBackTargetEntity> SaveTargetAsync(
        string playlistId,
        bool enabled,
        string targetMode,
        string? spotifyPlaylistId,
        string? spotifyPlaylistName,
        string pushMode,
        bool allowLargeRemovals = false,
        bool autoPushEnabled = true,
        int pushIntervalMinutes = 60,
        CancellationToken ct = default)
    {
        return await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var playlist = await db.Playlists.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == playlistId, ct)
                ?? throw new InvalidOperationException($"Playlist '{playlistId}' was not found.");
            if (playlist.IsSystemDownloads)
                throw new InvalidOperationException("Downloads is temporary and cannot write back to Spotify.");

            var row = await db.SpotifyWriteBackTargets
                .FirstOrDefaultAsync(t => t.PlaylistEntityId == playlistId, ct);
            if (row is null)
            {
                row = new SpotifyWriteBackTargetEntity
                {
                    PlaylistEntityId = playlistId,
                    CreatedAt = DateTime.UtcNow,
                };
                db.SpotifyWriteBackTargets.Add(row);
            }

            row.Enabled = enabled;
            row.TargetMode = playlist.IsSystemLiked
                ? SpotifyWriteBackModes.LikedSongs
                : NormalizeTargetMode(targetMode);
            row.PushMode = NormalizePushMode(pushMode);
            row.AllowLargeRemovals = allowLargeRemovals;
            row.AutoPushEnabled = autoPushEnabled;
            row.PushIntervalMinutes = Math.Clamp(pushIntervalMinutes, 15, 10080);
            row.UpdatedAt = DateTime.UtcNow;

            if (row.TargetMode == SpotifyWriteBackModes.ExistingPlaylist)
            {
                var parsed = SpotifyWebWriteClient.ParseSpotifyPlaylistId(spotifyPlaylistId);
                row.SpotifyPlaylistId = parsed;
                row.SpotifyPlaylistName = string.IsNullOrWhiteSpace(spotifyPlaylistName)
                    ? row.SpotifyPlaylistName
                    : spotifyPlaylistName.Trim();
            }
            else if (row.TargetMode == SpotifyWriteBackModes.CreatePrivate)
            {
                row.SpotifyPlaylistName = string.IsNullOrWhiteSpace(spotifyPlaylistName)
                    ? playlist.Name
                    : spotifyPlaylistName.Trim();
                // Keep already-created playlist id so we keep pushing to it instead of duplicating.
                if (!string.IsNullOrWhiteSpace(spotifyPlaylistId))
                    row.SpotifyPlaylistId = SpotifyWebWriteClient.ParseSpotifyPlaylistId(spotifyPlaylistId);
            }
            else
            {
                row.SpotifyPlaylistId = null;
                row.SpotifyPlaylistName = "Liked Songs";
            }

            await db.SaveChangesAsync(ct);
            _changes?.Bump();
            return row;
        }, ct: ct);
    }

    public Task<SpotifyWriteBackResult> PreviewAsync(
        string playlistId, CancellationToken ct = default)
        => RunCoreAsync(playlistId, dryRun: true, allowLargeRemovalsOnce: false, ct);

    public Task<SpotifyWriteBackResult> PushAsync(
        string playlistId, bool allowLargeRemovalsOnce = false, CancellationToken ct = default)
        => RunCoreAsync(playlistId, dryRun: false, allowLargeRemovalsOnce, ct);

    /// <summary>
    /// Pushes all enabled Spotify write-back targets whose schedule interval has elapsed
    /// (or every enabled target when <paramref name="forceAll"/> is true). Never overrides
    /// bulk-deletion safety guards automatically.
    /// </summary>
    public async Task<SpotifyWriteBackCycleResult> PushDueTargetsAsync(
        CancellationToken ct = default, bool forceAll = false)
    {
        List<SpotifyWriteBackTargetEntity> enabledTargets;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            enabledTargets = await db.SpotifyWriteBackTargets.AsNoTracking()
                .Where(t => t.Enabled)
                .OrderBy(t => t.LastPushedAt ?? DateTime.MinValue)
                .ToListAsync(ct);
        }

        if (enabledTargets.Count == 0)
            return new SpotifyWriteBackCycleResult(0, 0, 0, 0);

        if (!await HasCookieAsync(ct))
            return new SpotifyWriteBackCycleResult(0, 0, 0, enabledTargets.Count);

        var now = DateTime.UtcNow;
        var pushed = 0;
        var blocked = 0;
        var failed = 0;

        foreach (var target in enabledTargets)
        {
            ct.ThrowIfCancellationRequested();
            if (!forceAll)
            {
                if (!target.AutoPushEnabled)
                    continue;
                var interval = TimeSpan.FromMinutes(Math.Clamp(target.PushIntervalMinutes, 15, 10080));
                var anchor = target.LastPushedAt is { } lp && target.LastAttemptAt is { } la
                    ? (lp > la ? lp : la)
                    : (target.LastPushedAt ?? target.LastAttemptAt);
                if (anchor is not null && now - anchor.Value < interval)
                    continue;
            }

            var res = await PushAsync(target.PlaylistEntityId, allowLargeRemovalsOnce: false, ct);
            if (res.Succeeded)
                pushed++;
            else if (res.BlockedBySafetyGuard)
                blocked++;
            else
                failed++;
        }

        return new SpotifyWriteBackCycleResult(pushed, blocked, failed, 0);
    }

    /// <summary>Best-effort automatic push immediately after a playlist pull finishes.</summary>
    public async Task<SpotifyWriteBackResult?> PushIfEnabledAsync(
        string playlistId, CancellationToken ct = default)
    {
        var target = await GetTargetAsync(playlistId, ct);
        if (target is null || !target.Enabled || !target.AutoPushEnabled)
            return null;
        if (!await HasCookieAsync(ct))
            return null;
        return await PushAsync(playlistId, allowLargeRemovalsOnce: false, ct);
    }

    private async Task<SpotifyWriteBackResult> RunCoreAsync(
        string playlistId,
        bool dryRun,
        bool allowLargeRemovalsOnce,
        CancellationToken ct)
    {
        var gate = GateFor(playlistId);
        await gate.WaitAsync(ct);
        try
        {
            PlaylistEntity? playlist;
            SpotifyWriteBackTargetEntity? target;
            List<TrackEntity> tracks;
            Dictionary<int, List<string>> sourceSpotifyIds;
            Dictionary<string, string> cachedMatches;

            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                playlist = await db.Playlists.AsNoTracking()
                    .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
                if (playlist is null || playlist.IsSystemDownloads)
                {
                    return FailResult(dryRun, null, null, 0, 0, 0,
                        "This playlist cannot write back to Spotify.");
                }

                target = await db.SpotifyWriteBackTargets.AsNoTracking()
                    .FirstOrDefaultAsync(t => t.PlaylistEntityId == playlistId, ct);
                if (target is null)
                {
                    return FailResult(dryRun, null, null, 0, 0, 0,
                        "Configure Spotify write-back settings first.");
                }
                if (!dryRun && !target.Enabled)
                {
                    return FailResult(dryRun, target.SpotifyPlaylistId, target.SpotifyPlaylistName, 0, 0, 0,
                        "Spotify write-back is turned off for this playlist.");
                }
                if (!await _client.HasCookieAsync(ct))
                {
                    return await RecordFailureAsync(playlistId, dryRun, target, 0, 0, 0,
                        Array.Empty<string>(), false, false,
                        "No sp_dc session cookie is configured in Settings, Accounts.", ct);
                }

                tracks = await db.Tracks.AsNoTracking()
                    .Where(t => t.PlaylistEntityId == playlistId
                        && t.DownloadStatus != "removed-from-source"
                        && t.DownloadStatus != "deleting")
                    .OrderBy(t => t.Position ?? int.MaxValue)
                    .ThenBy(t => t.Id)
                    .ToListAsync(ct);

                var trackIds = tracks.Select(t => t.Id).ToList();
                var spotifySources = await db.PlaylistSources.AsNoTracking()
                    .Where(s => s.PlaylistEntityId == playlistId && s.Provider == "spotify")
                    .Select(s => s.Id)
                    .ToListAsync(ct);
                sourceSpotifyIds = new Dictionary<int, List<string>>();
                if (trackIds.Count > 0 && spotifySources.Count > 0)
                {
                    var links = await db.PlaylistTrackSources.AsNoTracking()
                        .Where(l => spotifySources.Contains(l.PlaylistSourceId)
                            && l.ExternalId != null)
                        .Select(l => new { l.TrackId, l.ExternalId })
                        .ToListAsync(ct);
                    foreach (var link in links)
                    {
                        var parsed = SpotifyWebWriteClient.ParseSpotifyTrackId(link.ExternalId);
                        if (parsed is null) continue;
                        if (!sourceSpotifyIds.TryGetValue(link.TrackId, out var list))
                        {
                            list = new List<string>();
                            sourceSpotifyIds[link.TrackId] = list;
                        }
                        list.Add(parsed);
                    }
                }

                var melodies = tracks
                    .Select(t => t.MelodyId)
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .Select(m => m!)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                cachedMatches = melodies.Count == 0
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : await db.SpotifyTrackMatches.AsNoTracking()
                        .Where(m => melodies.Contains(m.MelodyId))
                        .ToDictionaryAsync(m => m.MelodyId, m => m.SpotifyTrackId, StringComparer.Ordinal, ct);
            }

            var desiredOrder = new List<string>();
            var seenDesired = new HashSet<string>(StringComparer.Ordinal);
            var unresolved = new List<string>();
            var newCacheMatches = new Dictionary<string, string>(StringComparer.Ordinal);

            try
            {
                foreach (var track in tracks)
                {
                    ct.ThrowIfCancellationRequested();
                    string? spotifyId = null;

                    if (string.Equals(track.ExternalPlatform, nameof(Platform.Spotify), StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(track.ExternalId))
                    {
                        spotifyId = SpotifyWebWriteClient.ParseSpotifyTrackId(track.ExternalId);
                    }

                    if (spotifyId is null && sourceSpotifyIds.TryGetValue(track.Id, out var fromClaim) && fromClaim.Count > 0)
                        spotifyId = fromClaim[0];

                    if (spotifyId is null && !string.IsNullOrWhiteSpace(track.MelodyId)
                        && cachedMatches.TryGetValue(track.MelodyId, out var cachedId))
                    {
                        spotifyId = cachedId;
                    }

                    if (spotifyId is null)
                    {
                        spotifyId = await _client.SearchTrackIdAsync(
                            track.Isrc, track.Title, track.Artist, track.DurationMs, ct);
                        if (spotifyId is not null && !string.IsNullOrWhiteSpace(track.MelodyId))
                            newCacheMatches[track.MelodyId] = spotifyId;
                    }

                    if (spotifyId is null)
                    {
                        unresolved.Add(FormatTrackLabel(track));
                        continue;
                    }

                    if (seenDesired.Add(spotifyId))
                        desiredOrder.Add(spotifyId);
                }
            }
            finally
            {
                if (newCacheMatches.Count > 0)
                    await PersistTrackMatchCacheAsync(newCacheMatches, CancellationToken.None);
            }

            // Zero-match safety guard: never wipe or push when zero tracks could be resolved.
            if (tracks.Count > 0 && desiredOrder.Count == 0)
            {
                _logger.LogWarning(
                    "Spotify write-back aborted for '{Playlist}': 0 of {Total} tracks matched Spotify",
                    playlist.Name, tracks.Count);
                return await RecordFailureAsync(
                    playlistId, dryRun, target, tracks.Count, 0, 0,
                    unresolved, blocked: true, bulkConfirm: false,
                    $"Safety guard aborted push: 0 of {tracks.Count} tracks matched Spotify.", ct);
            }

            var isLikedTarget = playlist.IsSystemLiked
                || string.Equals(target.TargetMode, SpotifyWriteBackModes.LikedSongs, StringComparison.Ordinal);
            var targetPlaylistId = target.SpotifyPlaylistId;
            var targetPlaylistName = target.SpotifyPlaylistName ?? playlist.Name;
            SpotifyRemoteTrackSet remote;

            if (isLikedTarget)
            {
                targetPlaylistName = "Liked Songs";
                remote = await _client.GetLikedTrackIdsAsync(ct);
            }
            else if (string.Equals(target.TargetMode, SpotifyWriteBackModes.CreatePrivate, StringComparison.Ordinal)
                && string.IsNullOrWhiteSpace(targetPlaylistId))
            {
                if (dryRun)
                {
                    remote = new SpotifyRemoteTrackSet(new HashSet<string>(StringComparer.Ordinal), 0, true);
                }
                else
                {
                    var userId = await _client.GetCurrentUserIdAsync(ct);
                    var created = await _client.CreatePrivatePlaylistAsync(userId, targetPlaylistName, null, ct);
                    targetPlaylistId = created.Id;
                    targetPlaylistName = created.Name;
                    await BindCreatedPlaylistAsync(playlistId, targetPlaylistId, targetPlaylistName, ct);
                    _logger.LogInformation(
                        "Spotify write-back created private playlist '{Name}' ({SpotifyId}) for '{Playlist}'",
                        targetPlaylistName, targetPlaylistId, playlist.Name);
                    remote = new SpotifyRemoteTrackSet(new HashSet<string>(StringComparer.Ordinal), 0, true);
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(targetPlaylistId))
                {
                    return await RecordFailureAsync(
                        playlistId, dryRun, target, tracks.Count, desiredOrder.Count, 0,
                        unresolved, blocked: false, bulkConfirm: false,
                        "Choose an existing Spotify playlist or switch to Create new private playlist.", ct);
                }
                remote = await _client.GetPlaylistTrackIdsAsync(targetPlaylistId, ct);
            }

            var mirror = string.Equals(target.PushMode, "Mirror", StringComparison.OrdinalIgnoreCase);
            var toAdd = desiredOrder.Where(id => !remote.TrackIds.Contains(id)).ToList();
            var toRemove = mirror
                ? remote.TrackIds.Where(id => !seenDesired.Contains(id)).ToList()
                : new List<string>();

            // Incomplete remote read guard: never compute Mirror deletions from a truncated fetch.
            if (mirror && !remote.Complete)
            {
                _logger.LogWarning(
                    "Spotify write-back Mirror push aborted for '{Playlist}': incomplete remote read",
                    playlist.Name);
                return await RecordFailureAsync(
                    playlistId, dryRun, target, tracks.Count, desiredOrder.Count, remote.TrackIds.Count,
                    unresolved, blocked: true, bulkConfirm: false,
                    "Safety guard aborted Mirror push: Spotify returned an incomplete remote playlist read.", ct);
            }

            // Bulk-deletion safety threshold: > 50 tracks OR > 25% of remote playlist.
            if (mirror && toRemove.Count > 0)
            {
                var fraction = remote.TrackIds.Count > 0
                    ? (double)toRemove.Count / remote.TrackIds.Count
                    : 1.0;
                var overLimit = toRemove.Count > BulkDeleteMaxAbsolute || fraction > BulkDeleteMaxFraction;
                if (overLimit && !(allowLargeRemovalsOnce || target.AllowLargeRemovals))
                {
                    var pct = (int)Math.Round(fraction * 100);
                    var msg = $"Safety guard blocked removing {toRemove.Count} of {remote.TrackIds.Count} remote Spotify tracks ({pct}%). Threshold is {BulkDeleteMaxAbsolute} tracks or 25%.";
                    _logger.LogWarning("Spotify write-back blocked for '{Playlist}': {Message}", playlist.Name, msg);
                    return await RecordFailureAsync(
                        playlistId, dryRun, target, tracks.Count, desiredOrder.Count, remote.TrackIds.Count,
                        unresolved, blocked: true, bulkConfirm: true, msg, ct);
                }
            }

            if (!dryRun)
            {
                if (toAdd.Count > 0)
                {
                    if (isLikedTarget)
                        await _client.AddLikedTracksAsync(toAdd, ct);
                    else
                        await _client.AddPlaylistTracksAsync(targetPlaylistId!, toAdd, ct);
                }
                if (mirror && toRemove.Count > 0)
                {
                    if (isLikedTarget)
                        await _client.RemoveLikedTracksAsync(toRemove, ct);
                    else
                        await _client.RemovePlaylistTracksAsync(targetPlaylistId!, toRemove, remote.TrackUidsByTrackId, ct);
                }
                _logger.LogInformation(
                    "Spotify write-back pushed '{Playlist}' -> '{Target}' ({Mode}): +{Added} added, -{Removed} removed ({Matched}/{Total} matched)",
                    playlist.Name, targetPlaylistName, mirror ? "Mirror" : "Additive",
                    toAdd.Count, toRemove.Count, desiredOrder.Count, tracks.Count);
            }

            var summary = BuildSummary(dryRun, toAdd.Count, toRemove.Count, unresolved.Count);
            if (!dryRun)
                await RecordSuccessAsync(playlistId, targetPlaylistId, targetPlaylistName, toAdd.Count, toRemove.Count, unresolved.Count, summary, ct);

            return new SpotifyWriteBackResult(
                Succeeded: true,
                DryRun: dryRun,
                BlockedBySafetyGuard: false,
                RequiresBulkDeleteConfirm: false,
                SpotifyPlaylistId: targetPlaylistId,
                SpotifyPlaylistName: targetPlaylistName,
                LocalTotal: tracks.Count,
                ResolvedCount: desiredOrder.Count,
                RemoteTotal: remote.TrackIds.Count,
                AddedCount: toAdd.Count,
                RemovedCount: toRemove.Count,
                UnresolvedTracks: unresolved,
                Summary: summary,
                Error: null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Spotify write-back failed for playlist {Playlist}", playlistId);
            await TryStampErrorAsync(playlistId, dryRun, ex.Message, ct);
            return FailResult(dryRun, null, null, 0, 0, 0, ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task PersistTrackMatchCacheAsync(
        Dictionary<string, string> matches, CancellationToken ct)
    {
        try
        {
            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var keys = matches.Keys.ToList();
                var existing = await db.SpotifyTrackMatches
                    .Where(m => keys.Contains(m.MelodyId))
                    .ToDictionaryAsync(m => m.MelodyId, StringComparer.Ordinal, ct);
                var now = DateTime.UtcNow;
                foreach (var (melodyId, spotifyId) in matches)
                {
                    if (existing.TryGetValue(melodyId, out var row))
                    {
                        row.SpotifyTrackId = spotifyId;
                        row.UpdatedAt = now;
                    }
                    else
                    {
                        db.SpotifyTrackMatches.Add(new SpotifyTrackMatchEntity
                        {
                            MelodyId = melodyId,
                            SpotifyTrackId = spotifyId,
                            UpdatedAt = now,
                        });
                    }
                }
                await db.SaveChangesAsync(ct);
                return true;
            }, ct: ct);
        }
        catch
        {
            // Match caching is best-effort only.
        }
    }

    private async Task BindCreatedPlaylistAsync(
        string playlistId, string spotifyPlaylistId, string spotifyPlaylistName, CancellationToken ct)
    {
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var row = await db.SpotifyWriteBackTargets
                .FirstOrDefaultAsync(t => t.PlaylistEntityId == playlistId, ct);
            if (row is not null)
            {
                row.SpotifyPlaylistId = spotifyPlaylistId;
                row.SpotifyPlaylistName = spotifyPlaylistName;
                row.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct: ct);
    }

    private async Task RecordSuccessAsync(
        string playlistId,
        string? spotifyPlaylistId,
        string? spotifyPlaylistName,
        int added,
        int removed,
        int unresolved,
        string summary,
        CancellationToken ct)
    {
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var row = await db.SpotifyWriteBackTargets
                .FirstOrDefaultAsync(t => t.PlaylistEntityId == playlistId, ct);
            if (row is not null)
            {
                if (!string.IsNullOrWhiteSpace(spotifyPlaylistId))
                    row.SpotifyPlaylistId = spotifyPlaylistId;
                if (!string.IsNullOrWhiteSpace(spotifyPlaylistName))
                    row.SpotifyPlaylistName = spotifyPlaylistName;
                row.LastPushedAt = DateTime.UtcNow;
                row.LastAttemptAt = DateTime.UtcNow;
                row.LastStatus = "succeeded";
                row.LastSummary = summary;
                row.LastError = null;
                row.LastAddedCount = added;
                row.LastRemovedCount = removed;
                row.LastUnresolvedCount = unresolved;
                row.UpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct: ct);
        _changes?.Bump();
    }

    private async Task<SpotifyWriteBackResult> RecordFailureAsync(
        string playlistId,
        bool dryRun,
        SpotifyWriteBackTargetEntity target,
        int localTotal,
        int resolvedCount,
        int remoteTotal,
        IReadOnlyList<string> unresolved,
        bool blocked,
        bool bulkConfirm,
        string error,
        CancellationToken ct)
    {
        if (!dryRun)
        {
            await TryStampErrorAsync(playlistId, dryRun, error, ct, blocked ? "blocked" : "failed");
        }
        return new SpotifyWriteBackResult(
            Succeeded: false,
            DryRun: dryRun,
            BlockedBySafetyGuard: blocked,
            RequiresBulkDeleteConfirm: bulkConfirm,
            SpotifyPlaylistId: target.SpotifyPlaylistId,
            SpotifyPlaylistName: target.SpotifyPlaylistName,
            LocalTotal: localTotal,
            ResolvedCount: resolvedCount,
            RemoteTotal: remoteTotal,
            AddedCount: 0,
            RemovedCount: 0,
            UnresolvedTracks: unresolved,
            Summary: error,
            Error: error);
    }

    private async Task TryStampErrorAsync(
        string playlistId, bool dryRun, string error, CancellationToken ct, string status = "failed")
    {
        if (dryRun) return;
        try
        {
            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var row = await db.SpotifyWriteBackTargets
                    .FirstOrDefaultAsync(t => t.PlaylistEntityId == playlistId, ct);
                if (row is not null)
                {
                    row.LastAttemptAt = DateTime.UtcNow;
                    row.LastStatus = status;
                    row.LastError = error.Length <= 2000 ? error : error[..2000];
                    row.UpdatedAt = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }
                return true;
            }, ct: ct);
            _changes?.Bump();
        }
        catch
        {
            // Keep original failure visible.
        }
    }

    private static SpotifyWriteBackResult FailResult(
        bool dryRun, string? spotifyId, string? spotifyName,
        int localTotal, int resolved, int remoteTotal, string error)
        => new(
            Succeeded: false,
            DryRun: dryRun,
            BlockedBySafetyGuard: false,
            RequiresBulkDeleteConfirm: false,
            SpotifyPlaylistId: spotifyId,
            SpotifyPlaylistName: spotifyName,
            LocalTotal: localTotal,
            ResolvedCount: resolved,
            RemoteTotal: remoteTotal,
            AddedCount: 0,
            RemovedCount: 0,
            UnresolvedTracks: Array.Empty<string>(),
            Summary: error,
            Error: error);

    private static string BuildSummary(bool dryRun, int added, int removed, int unresolved)
    {
        var verb = dryRun ? "Preview:" : "Pushed:";
        var parts = new List<string> { $"{added} to add", $"{removed} to remove" };
        if (!dryRun)
            parts = new List<string> { $"{added} added", $"{removed} removed" };
        if (unresolved > 0)
            parts.Add($"{unresolved} unmatched");
        return $"{verb} {string.Join(", ", parts)}";
    }

    private static string FormatTrackLabel(TrackEntity track)
    {
        var artist = string.IsNullOrWhiteSpace(track.Artist) ? "Unknown artist" : track.Artist.Trim();
        var title = string.IsNullOrWhiteSpace(track.Title) ? "Untitled" : track.Title.Trim();
        return $"{artist} - {title}";
    }

    private static string NormalizeTargetMode(string? mode) => mode switch
    {
        SpotifyWriteBackModes.LikedSongs => SpotifyWriteBackModes.LikedSongs,
        SpotifyWriteBackModes.ExistingPlaylist => SpotifyWriteBackModes.ExistingPlaylist,
        _ => SpotifyWriteBackModes.CreatePrivate,
    };

    private static string NormalizePushMode(string? mode)
        => string.Equals(mode, "Mirror", StringComparison.OrdinalIgnoreCase)
            ? "Mirror"
            : "Additive";
}
