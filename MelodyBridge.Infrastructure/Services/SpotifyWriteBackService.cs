using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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

/// <summary>Auto-detected sole Spotify playlist source for zero-API write-back defaults.</summary>
public sealed record SpotifySoleSourceInfo(
    string SpotifyPlaylistId,
    string DisplayName,
    string SourceUrl);

/// <summary>Outcome of a scheduled or manual sweep across enabled Spotify write-back targets.</summary>
public sealed record SpotifyWriteBackCycleResult(
    int Pushed,
    int Blocked,
    int Failed,
    int SkippedNoCookie,
    int SkippedUnchanged = 0,
    bool RateLimited = false);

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
    public const int DefaultPushIntervalMinutes = 1440;
    public static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromDays(7);
    public static readonly TimeSpan MirrorPeriodicRefreshInterval = TimeSpan.FromDays(7);

    /// <summary>Optional pause between targets during scheduled sweeps (set to zero in tests).</summary>
    internal TimeSpan InterTargetJitterMin { get; set; } = TimeSpan.FromSeconds(1);
    internal TimeSpan InterTargetJitterMax { get; set; } = TimeSpan.FromSeconds(3);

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
        => _client.GetOwnedPlaylistsAsync(forceRefresh: false, ct);

    public Task<IReadOnlyList<SpotifyOwnedPlaylist>> GetOwnedPlaylistsAsync(
        bool forceRefresh, CancellationToken ct = default)
        => _client.GetOwnedPlaylistsAsync(forceRefresh, ct);

    /// <summary>Returns the owned Spotify playlist whose name matches the MelodyBridge playlist name.</summary>
    public static SpotifyOwnedPlaylist? FindMatchingOwnedPlaylist(
        string? playlistName, IReadOnlyList<SpotifyOwnedPlaylist> owned)
    {
        var wanted = playlistName?.Trim();
        if (string.IsNullOrEmpty(wanted) || owned.Count == 0)
            return null;
        return owned.FirstOrDefault(p =>
            string.Equals(p.Name?.Trim(), wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns all saved Spotify write-back targets keyed by MelodyBridge playlist id.</summary>
    public async Task<Dictionary<string, SpotifyWriteBackTargetEntity>> GetAllTargetsAsync(
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.SpotifyWriteBackTargets.AsNoTracking()
            .ToDictionaryAsync(t => t.PlaylistEntityId, StringComparer.Ordinal, ct);
    }

    /// <summary>Detects if a playlist's sole pull source is a Spotify playlist (zero API calls).</summary>
    public async Task<SpotifySoleSourceInfo?> DetectSoleSpotifyPlaylistSourceAsync(
        string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == playlistId, ct);
        if (playlist is null || playlist.IsSystem || playlist.IsManualImport)
            return null;

        var rows = await db.PlaylistSources.AsNoTracking()
            .Where(s => s.PlaylistEntityId == playlistId && !s.SourceUrl.StartsWith("media:"))
            .ToListAsync(ct);
        return ResolveSoleSpotifySource(playlist, rows);
    }

    /// <summary>Batch-detects sole Spotify playlist sources across all eligible playlists (zero API calls).</summary>
    public async Task<Dictionary<string, SpotifySoleSourceInfo>> GetSoleSpotifyPlaylistSourcesAsync(
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlists = await db.Playlists.AsNoTracking()
            .Where(p => !p.IsSystemDownloads && !p.IsSystemLiked)
            .ToListAsync(ct);
        var sourcesByPlaylist = (await db.PlaylistSources.AsNoTracking()
                .Where(s => !s.SourceUrl.StartsWith("media:"))
                .ToListAsync(ct))
            .GroupBy(s => s.PlaylistEntityId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<PlaylistSourceEntity>)g.ToList(), StringComparer.Ordinal);

        var result = new Dictionary<string, SpotifySoleSourceInfo>(StringComparer.Ordinal);
        foreach (var pl in playlists)
        {
            if (pl.IsManualImport) continue;
            var rows = sourcesByPlaylist.TryGetValue(pl.Id, out var list)
                ? list
                : Array.Empty<PlaylistSourceEntity>();
            var info = ResolveSoleSpotifySource(pl, rows);
            if (info is not null)
                result[pl.Id] = info;
        }
        return result;
    }

    private static SpotifySoleSourceInfo? ResolveSoleSpotifySource(
        PlaylistEntity playlist, IReadOnlyList<PlaylistSourceEntity> nonMediaSources)
    {
        if (nonMediaSources.Count > 1)
            return null;

        string? provider;
        string? sourceUrl;
        string? displayName;
        if (nonMediaSources.Count == 1)
        {
            var src = nonMediaSources[0];
            provider = src.Provider;
            sourceUrl = src.SourceUrl;
            displayName = string.IsNullOrWhiteSpace(src.DisplayName) ? playlist.Name : src.DisplayName;
        }
        else
        {
            if (playlist.SourcePlatform != Platform.Spotify)
                return null;
            provider = "spotify";
            sourceUrl = playlist.SourceUrl;
            displayName = playlist.Name;
        }

        if (!string.Equals(provider, "spotify", StringComparison.OrdinalIgnoreCase))
            return null;
        if (string.IsNullOrWhiteSpace(sourceUrl))
            return null;
        if (sourceUrl.Equals("spotify:liked", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.Equals("spotify:web-liked", StringComparison.OrdinalIgnoreCase)
            || sourceUrl.Contains(":liked", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var id = SpotifyWebWriteClient.ParseSpotifyPlaylistId(sourceUrl)
            ?? (playlist.SourcePlatform == Platform.Spotify
                ? SpotifyWebWriteClient.ParseSpotifyPlaylistId(playlist.ExternalId)
                : null);
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return new SpotifySoleSourceInfo(id, displayName ?? playlist.Name, sourceUrl);
    }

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
        int pushIntervalMinutes = DefaultPushIntervalMinutes,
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
        => RunCoreAsync(playlistId, dryRun: true, allowLargeRemovalsOnce: false, isScheduled: false, ct);

    public Task<SpotifyWriteBackResult> PushAsync(
        string playlistId, bool allowLargeRemovalsOnce = false, CancellationToken ct = default)
        => RunCoreAsync(playlistId, dryRun: false, allowLargeRemovalsOnce, isScheduled: false, ct);

    /// <summary>
    /// Pushes all enabled Spotify write-back targets whose schedule interval has elapsed
    /// (or every enabled target when <paramref name="forceAll"/> is true). Never overrides
    /// bulk-deletion safety guards automatically. Stops the cycle early on HTTP 429.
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
        var skippedUnchanged = 0;
        var rateLimited = false;
        var attemptedAny = false;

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

            if (attemptedAny && InterTargetJitterMax > TimeSpan.Zero)
            {
                var minMs = Math.Max(0, (int)InterTargetJitterMin.TotalMilliseconds);
                var maxMs = Math.Max(minMs, (int)InterTargetJitterMax.TotalMilliseconds);
                var pauseMs = maxMs > minMs ? Random.Shared.Next(minMs, maxMs + 1) : minMs;
                if (pauseMs > 0)
                    await Task.Delay(pauseMs, ct);
            }
            attemptedAny = true;

            var res = await RunCoreAsync(
                target.PlaylistEntityId, dryRun: false, allowLargeRemovalsOnce: false, isScheduled: !forceAll, ct);
            if (res.Error is { Length: > 0 } err
                && err.Contains("rate limit (HTTP 429)", StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                rateLimited = true;
                _logger.LogWarning("Spotify write-back cycle paused early after HTTP 429 on playlist {Playlist}", target.PlaylistEntityId);
                break;
            }
            if (res.Summary.StartsWith("Skipped:", StringComparison.Ordinal))
                skippedUnchanged++;
            else if (res.Succeeded)
                pushed++;
            else if (res.BlockedBySafetyGuard)
                blocked++;
            else
                failed++;
        }

        return new SpotifyWriteBackCycleResult(pushed, blocked, failed, 0, skippedUnchanged, rateLimited);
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
        bool isScheduled,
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
            Dictionary<string, SpotifyTrackMatchEntity> cachedMatches;
            Dictionary<string, string> crossPlaylistByMelody;
            Dictionary<string, string> crossPlaylistByIsrc;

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

                var currentFingerprint = ComputeLocalFingerprint(tracks, target);
                if (isScheduled && !dryRun && !string.IsNullOrWhiteSpace(target.LastLocalFingerprint)
                    && string.Equals(target.LastStatus, "succeeded", StringComparison.Ordinal)
                    && string.Equals(target.LastLocalFingerprint, currentFingerprint, StringComparison.Ordinal))
                {
                    var isMirror = string.Equals(target.PushMode, "Mirror", StringComparison.OrdinalIgnoreCase);
                    var freshEnough = !isMirror
                        || (target.LastPushedAt is { } lp && DateTime.UtcNow - lp < MirrorPeriodicRefreshInterval);
                    if (freshEnough)
                    {
                        await StampSkippedAttemptAsync(playlistId, ct);
                        return new SpotifyWriteBackResult(
                            Succeeded: true,
                            DryRun: false,
                            BlockedBySafetyGuard: false,
                            RequiresBulkDeleteConfirm: false,
                            SpotifyPlaylistId: target.SpotifyPlaylistId,
                            SpotifyPlaylistName: target.SpotifyPlaylistName,
                            LocalTotal: tracks.Count,
                            ResolvedCount: Math.Max(0, tracks.Count - target.LastUnresolvedCount),
                            RemoteTotal: 0,
                            AddedCount: 0,
                            RemovedCount: 0,
                            UnresolvedTracks: Array.Empty<string>(),
                            Summary: "Skipped: no local changes since last push",
                            Error: null);
                    }
                }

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
                    ? new Dictionary<string, SpotifyTrackMatchEntity>(StringComparer.Ordinal)
                    : await db.SpotifyTrackMatches.AsNoTracking()
                        .Where(m => melodies.Contains(m.MelodyId))
                        .ToDictionaryAsync(m => m.MelodyId, StringComparer.Ordinal, ct);

                // Cross-playlist reuse: find known Spotify track IDs from any other playlist
                // by MelodyId or normalized ISRC before spending live Spotify search calls.
                crossPlaylistByMelody = new Dictionary<string, string>(StringComparer.Ordinal);
                crossPlaylistByIsrc = new Dictionary<string, string>(StringComparer.Ordinal);
                var isrcs = tracks
                    .Select(t => MelodyIds.NormalizeIsrc(t.Isrc))
                    .Where(i => i.Length > 0)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (melodies.Count > 0 || isrcs.Count > 0)
                {
                    var otherSpotifyTracks = await db.Tracks.AsNoTracking()
                        .Where(t => t.ExternalPlatform == nameof(Platform.Spotify)
                            && t.ExternalId != null
                            && ((t.MelodyId != null && melodies.Contains(t.MelodyId))
                                || (t.Isrc != null && isrcs.Contains(t.Isrc))))
                        .Select(t => new { t.MelodyId, t.Isrc, t.ExternalId })
                        .ToListAsync(ct);
                    foreach (var row in otherSpotifyTracks)
                    {
                        var parsed = SpotifyWebWriteClient.ParseSpotifyTrackId(row.ExternalId);
                        if (parsed is null) continue;
                        if (!string.IsNullOrWhiteSpace(row.MelodyId))
                            crossPlaylistByMelody.TryAdd(row.MelodyId, parsed);
                        var normIsrc = MelodyIds.NormalizeIsrc(row.Isrc);
                        if (normIsrc.Length > 0)
                            crossPlaylistByIsrc.TryAdd(normIsrc, parsed);
                    }
                }
            }

            var desiredOrder = new List<string>();
            var seenDesired = new HashSet<string>(StringComparer.Ordinal);
            var unresolved = new List<string>();
            var newCacheMatches = new Dictionary<string, (string SpotifyId, bool IsNotFound)>(StringComparer.Ordinal);
            var nowUtc = DateTime.UtcNow;

            try
            {
                foreach (var track in tracks)
                {
                    ct.ThrowIfCancellationRequested();
                    string? spotifyId = null;
                    var negativeHit = false;

                    if (string.Equals(track.ExternalPlatform, nameof(Platform.Spotify), StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(track.ExternalId))
                    {
                        spotifyId = SpotifyWebWriteClient.ParseSpotifyTrackId(track.ExternalId);
                    }

                    if (spotifyId is null && sourceSpotifyIds.TryGetValue(track.Id, out var fromClaim) && fromClaim.Count > 0)
                        spotifyId = fromClaim[0];

                    if (spotifyId is null && !string.IsNullOrWhiteSpace(track.MelodyId)
                        && cachedMatches.TryGetValue(track.MelodyId, out var cachedRow))
                    {
                        if (!cachedRow.IsNotFound && !string.IsNullOrWhiteSpace(cachedRow.SpotifyTrackId))
                            spotifyId = cachedRow.SpotifyTrackId;
                        else if (cachedRow.IsNotFound && nowUtc - cachedRow.UpdatedAt < NegativeCacheTtl)
                            negativeHit = true;
                    }

                    if (spotifyId is null && !string.IsNullOrWhiteSpace(track.MelodyId)
                        && crossPlaylistByMelody.TryGetValue(track.MelodyId, out var crossByMelody))
                    {
                        spotifyId = crossByMelody;
                        newCacheMatches[track.MelodyId] = (spotifyId, false);
                    }

                    if (spotifyId is null)
                    {
                        var normIsrc = MelodyIds.NormalizeIsrc(track.Isrc);
                        if (normIsrc.Length > 0 && crossPlaylistByIsrc.TryGetValue(normIsrc, out var crossByIsrc))
                        {
                            spotifyId = crossByIsrc;
                            if (!string.IsNullOrWhiteSpace(track.MelodyId))
                                newCacheMatches[track.MelodyId] = (spotifyId, false);
                        }
                    }

                    if (spotifyId is null && !negativeHit)
                    {
                        spotifyId = await _client.SearchTrackIdAsync(
                            track.Isrc, track.Title, track.Artist, track.DurationMs, ct);
                        if (!string.IsNullOrWhiteSpace(track.MelodyId))
                        {
                            newCacheMatches[track.MelodyId] = spotifyId is not null
                                ? (spotifyId, false)
                                : (string.Empty, true);
                        }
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
            {
                var updatedTarget = target;
                updatedTarget.SpotifyPlaylistId = targetPlaylistId;
                var fingerprint = ComputeLocalFingerprint(tracks, updatedTarget);
                await RecordSuccessAsync(playlistId, targetPlaylistId, targetPlaylistName, toAdd.Count, toRemove.Count, unresolved.Count, summary, fingerprint, ct);
            }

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
        Dictionary<string, (string SpotifyId, bool IsNotFound)> matches, CancellationToken ct)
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
                foreach (var (melodyId, entry) in matches)
                {
                    if (existing.TryGetValue(melodyId, out var row))
                    {
                        row.SpotifyTrackId = entry.SpotifyId;
                        row.IsNotFound = entry.IsNotFound;
                        row.UpdatedAt = now;
                    }
                    else
                    {
                        db.SpotifyTrackMatches.Add(new SpotifyTrackMatchEntity
                        {
                            MelodyId = melodyId,
                            SpotifyTrackId = entry.SpotifyId,
                            IsNotFound = entry.IsNotFound,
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

    private static string ComputeLocalFingerprint(
        IReadOnlyList<TrackEntity> tracks, SpotifyWriteBackTargetEntity target)
    {
        var sb = new StringBuilder();
        sb.Append(target.TargetMode).Append('|')
          .Append(target.PushMode).Append('|')
          .Append(target.SpotifyPlaylistId ?? string.Empty).Append('|')
          .Append(tracks.Count).Append('\n');
        foreach (var track in tracks)
        {
            sb.Append(track.Id).Append('|')
              .Append(track.MelodyId ?? string.Empty).Append('|')
              .Append(track.ExternalId ?? string.Empty).Append('|')
              .Append(track.Isrc ?? string.Empty).Append('\n');
        }
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }

    private async Task StampSkippedAttemptAsync(string playlistId, CancellationToken ct)
    {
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
                    await db.SaveChangesAsync(ct);
                }
                return true;
            }, ct: ct);
        }
        catch
        {
            // Best-effort stamp only.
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
        string localFingerprint,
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
                row.LastLocalFingerprint = localFingerprint;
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
