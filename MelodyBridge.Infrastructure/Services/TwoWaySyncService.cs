using System.Globalization;
using System.Text;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.MediaServers;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>One media server binding connecting a local playlist to a server list.</summary>
public sealed record TwoWaySyncBinding(
    string PlaylistId,
    string ConnectionId,
    string ConnectionName,
    string ConnectionKind,
    string ServerPlaylistName);

/// <summary>Read-only preview outcome for one playlist on one media server connection.</summary>
public sealed record TwoWaySyncPreviewItem(
    string PlaylistId,
    string PlaylistName,
    string ConnectionName,
    string ServerPlaylistName,
    int ToAddCount,
    int ToRemoveCount,
    IReadOnlyList<string> ToAddLabels,
    IReadOnlyList<string> ToRemoveLabels,
    bool Complete,
    bool SkippedUnchanged,
    string? Error);

/// <summary>Summary returned by an on-demand read-back poll.</summary>
public sealed record TwoWaySyncPollResult(
    int PlaylistsChecked,
    int Added,
    int Removed,
    IReadOnlyList<string> Warnings);

/// <summary>
/// The 2-way half of a published playlist: reads favorites and playlist
/// items from a media server, adds unseen tracks locally with
/// PinnedLocal, and promotes an existing file by linking it or, when its
/// quality is too low, by one automatic upgrade download.
/// </summary>
public sealed class TwoWaySyncService
{
    private static readonly SemaphoreSlim PollGate = new(1, 1);

    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SettingsStore _settings;
    private readonly MediaServerProfileStore _profiles;
    private readonly SyncRuleProfileStore _publishProfiles;
    private readonly IMediaServerLibraryReaderFactory _readers;
    private readonly IEnumerable<IMediaServerSync> _mediaSyncs;
    private readonly IEnumerable<IMediaServerFavoriteWriter> _favoriteWriters;
    private readonly ArchiveProfileStore _archiveProfiles;
    private readonly ArchiveCopyService _archiveCopies;
    private readonly TrackLinker _linker;
    private readonly PlaylistStore _store;
    private readonly ISyncJobRunner? _jobs;
    private readonly DownloadsLibraryService? _library;
    private readonly DataChangeTracker? _changes;
    private readonly ILogger<TwoWaySyncService> _logger;

    /// <summary>How long an upgrade waits for Jellyfin to index the new
    /// file before the republish is marked for attention. Tests shorten it.</summary>
    public static TimeSpan ScanWaitTimeout { get; set; } = TimeSpan.FromSeconds(25);

    public TwoWaySyncService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        MediaServerProfileStore profiles,
        SyncRuleProfileStore publishProfiles,
        IMediaServerLibraryReaderFactory readers,
        IEnumerable<IMediaServerSync> mediaSyncs,
        ArchiveProfileStore archiveProfiles,
        ArchiveCopyService archiveCopies,
        TrackLinker linker,
        PlaylistStore store,
        ILogger<TwoWaySyncService> logger,
        ISyncJobRunner? jobs = null,
        IEnumerable<IMediaServerFavoriteWriter>? favoriteWriters = null,
        DownloadsLibraryService? library = null,
        DataChangeTracker? changes = null)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _profiles = profiles;
        _publishProfiles = publishProfiles;
        _readers = readers;
        _mediaSyncs = mediaSyncs;
        _favoriteWriters = favoriteWriters ?? Array.Empty<IMediaServerFavoriteWriter>();
        _archiveProfiles = archiveProfiles;
        _archiveCopies = archiveCopies;
        _linker = linker;
        _store = store;
        _jobs = jobs;
        _library = library;
        _changes = changes;
        _logger = logger;
    }

    /// <summary>True while a poll (scheduled or manual) holds the poll gate.</summary>
    public static bool IsRunning => PollGate.CurrentCount == 0;

    /// <summary>Returns the Jellyfin and Subsonic/Navidrome sync-job bindings for playlists.</summary>
    public async Task<IReadOnlyList<TwoWaySyncBinding>> GetPublishBindingsAsync(
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var profiles = await _profiles.GetAllAsync(ct);
        var jobs = await db.SyncJobs.AsNoTracking().ToListAsync(ct);
        var publishProfiles = await _publishProfiles.GetAllAsync(ct);
        var connections = BuildConnections(profiles, jobs);
        if (connections.Count == 0) return Array.Empty<TwoWaySyncBinding>();

        var result = new List<TwoWaySyncBinding>();
        foreach (var job in jobs)
        {
            if (job.SourceId is not { Length: > 0 } playlistId) continue;
            var domain = SyncJobMapping.MapToDomain(job, publishProfiles);
            foreach (var target in domain.Targets)
            {
                if (target.Kind is not (OutputTargetType.JellyfinApi or OutputTargetType.SubsonicApi))
                    continue;
                var kind = target.Kind == OutputTargetType.JellyfinApi
                    ? MediaServerKinds.Jellyfin
                    : MediaServerKinds.Subsonic;
                var connection = FindConnection(target.ProfileId, job, kind, connections);
                if (connection is null) continue;
                var name = string.IsNullOrWhiteSpace(target.PlaylistName) ? job.Name : target.PlaylistName;
                if (!string.IsNullOrWhiteSpace(name))
                    result.Add(new TwoWaySyncBinding(playlistId, connection.Id, connection.Name, connection.Kind, name));
            }
        }
        return result
            .DistinctBy(b => (b.PlaylistId, b.ConnectionId, b.ServerPlaylistName))
            .ToList();
    }

    /// <summary>
    /// Strictly read-only preview of what two-way sync would add or remove from
    /// connected media servers. Never writes to SQLite, downloads, or scans.
    /// </summary>
    public async Task<IReadOnlyList<TwoWaySyncPreviewItem>> PreviewAsync(
        string? playlistId = null, CancellationToken ct = default)
    {
        List<PlaylistEntity> playlists;
        List<MediaServerProfile> connections;
        List<(PlaylistEntity Playlist, string ConnectionId, string ServerPlaylistName)> published;
        Dictionary<string, ServerPathMap> pathMaps;
        Dictionary<string, LikedPlaylistConnectionEntity> likedConnections;

        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var query = db.Playlists.AsNoTracking().Where(p => !p.IsSystemDownloads);
            if (!string.IsNullOrWhiteSpace(playlistId))
                query = query.Where(p => p.Id == playlistId);
            playlists = (await query.ToListAsync(ct))
                .Where(p => !p.IsManualImport)
                .ToList();
            if (playlists.Count == 0) return Array.Empty<TwoWaySyncPreviewItem>();

            var likedRows = await db.LikedPlaylistConnections.AsNoTracking()
                .Where(connection => connection.PlaylistEntityId == SystemPlaylists.LikedId)
                .ToListAsync(ct);
            likedConnections = likedRows.ToDictionary(
                connection => connection.MediaServerProfileId,
                connection => connection, StringComparer.Ordinal);

            var profiles = await _profiles.GetAllAsync(ct);
            var jobs = await db.SyncJobs.AsNoTracking().ToListAsync(ct);
            var publishProfiles = await _publishProfiles.GetAllAsync(ct);
            connections = BuildConnections(profiles, jobs);
            if (connections.Count == 0) return Array.Empty<TwoWaySyncPreviewItem>();

            pathMaps = BuildPathMaps(connections, publishProfiles);
            published = new();
            foreach (var job in jobs)
            {
                if (job.SourceId is not { Length: > 0 } jobPlaylistId) continue;
                var playlist = playlists.FirstOrDefault(p =>
                    string.Equals(p.Id, jobPlaylistId, StringComparison.Ordinal));
                if (playlist is null) continue;
                var domain = SyncJobMapping.MapToDomain(job, publishProfiles);
                foreach (var target in domain.Targets)
                {
                    if (target.Kind is not (OutputTargetType.JellyfinApi or OutputTargetType.SubsonicApi))
                        continue;
                    var kind = target.Kind == OutputTargetType.JellyfinApi
                        ? MediaServerKinds.Jellyfin
                        : MediaServerKinds.Subsonic;
                    var connection = FindConnection(target.ProfileId, job, kind, connections);
                    if (connection is null) continue;
                    var name = string.IsNullOrWhiteSpace(target.PlaylistName) ? job.Name : target.PlaylistName;
                    if (!string.IsNullOrWhiteSpace(name))
                        published.Add((playlist, connection.Id, name));
                }
            }
        }

        var items = new List<TwoWaySyncPreviewItem>();
        var states = new Dictionary<string, PlaylistPollState>(StringComparer.Ordinal);
        var likedPlaylists = playlists.Where(IsLikedPlaylist).ToList();

        foreach (var connection in connections)
        {
            ct.ThrowIfCancellationRequested();
            var reader = _readers.For(connection.Kind);
            if (reader is null) continue;
            var userId = await UserIdForAsync(connection, ct);
            var mediaConnection = new MediaServerConnection(connection.BaseUrl, connection.ApiKey, userId);
            var pathMap = pathMaps.TryGetValue(connection.Id, out var map) ? map : ServerPathMap.Empty;

            foreach (var liked in likedPlaylists)
            {
                if (liked.IsSystemLiked
                    && !(likedConnections.TryGetValue(connection.Id, out var setting) && setting.TwoWaySyncEnabled)
                    && string.IsNullOrWhiteSpace(playlistId))
                {
                    continue;
                }
                try
                {
                    var state = await GetStateAsync(liked, states, ct);
                    if (state is null) continue;
                    var read = await reader.ReadFavoritesAsync(mediaConnection, ct);
                    var toAdd = new List<string>();
                    foreach (var track in DeduplicateServerTracks(read.Tracks))
                    {
                        if (string.IsNullOrWhiteSpace(track.Title)) continue;
                        var extMelody = MelodyIds.ForExternal(track.RecordingMbid, track.Isrc, track.Artist, track.Title, track.Duration);
                        var mappedPath = pathMap.ToApp(track.Path);
                        if (state.Find(track, extMelody, mappedPath) is null)
                            toAdd.Add(FormatServerTrackLabel(track));
                    }
                    var toRemove = new List<string>();
                    if (read.Complete && liked.IsSystemLiked)
                    {
                        var serverSourceUrl = $"media:{connection.Id}";
                        await using var db = await _dbFactory.CreateDbContextAsync(ct);
                        var sourceId = await db.PlaylistSources.AsNoTracking()
                            .Where(s => s.PlaylistEntityId == liked.Id && s.SourceUrl == serverSourceUrl)
                            .Select(s => s.Id)
                            .FirstOrDefaultAsync(ct);
                        if (sourceId is not null)
                        {
                            var linked = (await db.PlaylistTrackSources.AsNoTracking()
                                    .Where(l => l.PlaylistSourceId == sourceId)
                                    .Select(l => l.TrackId)
                                    .ToListAsync(ct))
                                .ToHashSet();
                            var serverIndex = ServerTrackIndex.Build(read.Tracks, pathMap);
                            foreach (var row in state.Rows.Where(r => linked.Contains(r.Id) && !serverIndex.Has(r)))
                                toRemove.Add(FormatLocalTrackLabel(row));
                        }
                    }
                    items.Add(new TwoWaySyncPreviewItem(
                        liked.Id, liked.Name, connection.Name, "Favorites",
                        toAdd.Count, toRemove.Count,
                        toAdd.Take(25).ToList(), toRemove.Take(25).ToList(),
                        read.Complete, SkippedUnchanged: false, Error: null));
                }
                catch (Exception ex)
                {
                    items.Add(new TwoWaySyncPreviewItem(
                        liked.Id, liked.Name, connection.Name, "Favorites",
                        0, 0, Array.Empty<string>(), Array.Empty<string>(),
                        Complete: false, SkippedUnchanged: false, Error: ex.Message));
                }
            }

            foreach (var (playlist, connectionId, serverName) in published
                         .Where(e => string.Equals(e.ConnectionId, connection.Id, StringComparison.Ordinal))
                         .DistinctBy(e => (e.Playlist.Id, e.ServerPlaylistName)))
            {
                try
                {
                    var state = await GetStateAsync(playlist, states, ct);
                    if (state is null) continue;
                    var read = await reader.ReadPlaylistAsync(mediaConnection, serverName, ct);
                    var toAdd = new List<string>();
                    foreach (var track in DeduplicateServerTracks(read.Tracks))
                    {
                        if (string.IsNullOrWhiteSpace(track.Title)) continue;
                        var extMelody = MelodyIds.ForExternal(track.RecordingMbid, track.Isrc, track.Artist, track.Title, track.Duration);
                        var mappedPath = pathMap.ToApp(track.Path);
                        if (state.Find(track, extMelody, mappedPath) is null)
                            toAdd.Add(FormatServerTrackLabel(track));
                    }
                    var toRemove = new List<string>();
                    if (read.Complete)
                    {
                        var serverIndex = ServerTrackIndex.Build(read.Tracks, pathMap);
                        foreach (var row in state.Rows.Where(r => string.Equals(r.Origin, TrackOrigins.MediaServer, StringComparison.Ordinal) && !serverIndex.Has(r)))
                            toRemove.Add(FormatLocalTrackLabel(row));
                    }
                    items.Add(new TwoWaySyncPreviewItem(
                        playlist.Id, playlist.Name, connection.Name, serverName,
                        toAdd.Count, toRemove.Count,
                        toAdd.Take(25).ToList(), toRemove.Take(25).ToList(),
                        read.Complete, SkippedUnchanged: false, Error: null));
                }
                catch (Exception ex)
                {
                    items.Add(new TwoWaySyncPreviewItem(
                        playlist.Id, playlist.Name, connection.Name, serverName,
                        0, 0, Array.Empty<string>(), Array.Empty<string>(),
                        Complete: false, SkippedUnchanged: false, Error: ex.Message));
                }
            }
        }
        return items;
    }

    /// <summary>One poll over every enabled connection and playlist.</summary>
    public async Task PollAsync(CancellationToken ct = default)
    {
        if (!await _settings.GetBoolAsync("two_way_sync_enabled", true, ct)) return;
        if (!await PollGate.WaitAsync(0, ct)) return;
        try
        {
            await PollCoreAsync(onlyPlaylistId: null, bypassGlobalCheck: false, ct);
        }
        finally
        {
            PollGate.Release();
        }
    }

    /// <summary>Runs an explicit read-back poll for a single playlist on demand.</summary>
    public async Task<TwoWaySyncPollResult> PollPlaylistAsync(
        string playlistId, CancellationToken ct = default)
    {
        await PollGate.WaitAsync(ct);
        try
        {
            return await PollCoreAsync(onlyPlaylistId: playlistId, bypassGlobalCheck: true, ct);
        }
        finally
        {
            PollGate.Release();
        }
    }

    private async Task<TwoWaySyncPollResult> PollCoreAsync(
        string? onlyPlaylistId, bool bypassGlobalCheck, CancellationToken ct)
    {
        var warnings = new List<string>();
        var playlistsChecked = 0;
        var addedTotal = 0;
        var removedTotal = 0;

        List<PlaylistEntity> playlists;
        List<MediaServerProfile> connections;
        List<(PlaylistEntity Playlist, string ConnectionId, string ServerPlaylistName)> published;
        Dictionary<string, ServerPathMap> pathMaps;
        Dictionary<string, LikedPlaylistConnectionEntity> likedConnections;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var query = db.Playlists.AsNoTracking().Where(p => !p.IsSystemDownloads);
            if (!string.IsNullOrWhiteSpace(onlyPlaylistId))
            {
                query = query.Where(p => p.Id == onlyPlaylistId);
            }
            else
            {
                query = query.Where(p => p.TwoWaySyncEnabled || p.IsSystemLiked);
            }
            playlists = (await query.ToListAsync(ct))
                .Where(p => !p.IsManualImport && (bypassGlobalCheck || p.TwoWaySyncEnabled || p.IsSystemLiked))
                .ToList();
            if (playlists.Count == 0) return new TwoWaySyncPollResult(0, 0, 0, warnings);

            // The built-in Liked Songs playlist is polled only for the
            // media connections whose favorite sync is switched on.
            var likedRows = await db.LikedPlaylistConnections.AsNoTracking()
                .Where(connection => connection.PlaylistEntityId == SystemPlaylists.LikedId)
                .ToListAsync(ct);
            likedConnections = likedRows.ToDictionary(
                connection => connection.MediaServerProfileId,
                connection => connection, StringComparer.Ordinal);

            var profiles = await _profiles.GetAllAsync(ct);
            var jobs = await db.SyncJobs.AsNoTracking().ToListAsync(ct);
            var publishProfiles = await _publishProfiles.GetAllAsync(ct);
            connections = BuildConnections(profiles, jobs);
            if (connections.Count == 0) return new TwoWaySyncPollResult(0, 0, 0, warnings);

            pathMaps = BuildPathMaps(connections, publishProfiles);
            published = new();
            foreach (var job in jobs)
            {
                if (job.SourceId is not { Length: > 0 } playlistId) continue;
                var playlist = playlists.FirstOrDefault(p =>
                    string.Equals(p.Id, playlistId, StringComparison.Ordinal));
                if (playlist is null) continue;
                var domain = SyncJobMapping.MapToDomain(job, publishProfiles);
                foreach (var target in domain.Targets)
                {
                    if (target.Kind is not (OutputTargetType.JellyfinApi or OutputTargetType.SubsonicApi))
                        continue;
                    var kind = target.Kind == OutputTargetType.JellyfinApi
                        ? MediaServerKinds.Jellyfin
                        : MediaServerKinds.Subsonic;
                    var connection = FindConnection(target.ProfileId, job, kind, connections);
                    if (connection is null) continue;
                    var name = string.IsNullOrWhiteSpace(target.PlaylistName)
                        ? job.Name
                        : target.PlaylistName;
                    if (!string.IsNullOrWhiteSpace(name))
                        published.Add((playlist, connection.Id, name));
                }
            }
        }

        // Lazy library index: skip scanning all downloaded tracks in SQLite
        // when every playlist on this poll is unchanged.
        LocalLibraryIndex? cachedLibrary = null;
        async Task<LocalLibraryIndex> GetLibraryAsync()
        {
            if (cachedLibrary is not null) return cachedLibrary;
            await using var libDb = await _dbFactory.CreateDbContextAsync(ct);
            cachedLibrary = await BuildLibraryIndexAsync(libDb, ct);
            return cachedLibrary;
        }

        var states = new Dictionary<string, PlaylistPollState>(StringComparer.Ordinal);
        var likedPlaylists = playlists.Where(IsLikedPlaylist).ToList();
        var changedConnections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var connection in connections)
        {
            ct.ThrowIfCancellationRequested();
            var reader = _readers.For(connection.Kind);
            if (reader is null) continue;
            var userId = await UserIdForAsync(connection, ct);
            var mediaConnection = new MediaServerConnection(
                connection.BaseUrl, connection.ApiKey, userId);
            var pathMap = pathMaps.TryGetValue(connection.Id, out var map)
                ? map
                : ServerPathMap.Empty;

            foreach (var liked in likedPlaylists)
            {
                var systemLiked = liked.IsSystemLiked;
                var pollFavorites = !systemLiked
                    || (likedConnections.TryGetValue(connection.Id, out var setting)
                        && setting.TwoWaySyncEnabled);
                if (!pollFavorites) continue;
                try
                {
                    var source = systemLiked
                        ? await EnsureServerSourceAsync(connection, ct)
                        : null;
                    var skipUnchangedFav = string.IsNullOrWhiteSpace(onlyPlaylistId);
                    var read = reader is JellyfinLibraryReader jfFavReader
                        ? await jfFavReader.ReadFavoritesAsync(mediaConnection, skipIfUnchanged: skipUnchangedFav, ct)
                        : await reader.ReadFavoritesAsync(mediaConnection, ct);
                    playlistsChecked++;
                    var stateBefore = (await GetStateAsync(liked, states, ct))?.Rows.Count ?? 0;
                    if (read.Complete)
                    {
                        await RemoveMissingAsync(
                            liked, connection, read.Tracks, pathMap, states,
                            source, ct);
                        var afterRem = (await GetStateAsync(liked, states, ct))?.Rows.Count ?? 0;
                        removedTotal += Math.Max(0, stateBefore - afterRem);
                        stateBefore = afterRem;
                    }
                    var deduped = DeduplicateServerTracks(read.Tracks);
                    if (deduped.Count > 0)
                    {
                        var library = await GetLibraryAsync();
                        foreach (var track in deduped)
                        {
                            await PromoteAsync(
                                liked, connection, track, isLiked: true, library,
                                pathMap, states, source, changedConnections, ct);
                        }
                        var afterAdd = (await GetStateAsync(liked, states, ct))?.Rows.Count ?? 0;
                        addedTotal += Math.Max(0, afterAdd - stateBefore);
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"{connection.Name} ({liked.Name}): {ex.Message}");
                    _logger.LogWarning(ex,
                        "Reading favorites from {Name} for '{Playlist}' failed; the next poll retries",
                        connection.Name, liked.Name);
                }
            }

            foreach (var (playlist, connectionId, serverName) in published
                         .Where(entry => string.Equals(entry.ConnectionId, connection.Id,
                             StringComparison.Ordinal))
                         .DistinctBy(entry => (entry.Playlist.Id, entry.ServerPlaylistName)))
            {
                try
                {
                    var skipUnchanged = string.IsNullOrWhiteSpace(onlyPlaylistId);
                    var read = reader is JellyfinLibraryReader jfReader
                        ? await jfReader.ReadPlaylistAsync(mediaConnection, serverName, skipIfUnchanged: skipUnchanged, ct)
                        : await reader.ReadPlaylistAsync(mediaConnection, serverName, ct);
                    playlistsChecked++;
                    var stateBefore = (await GetStateAsync(playlist, states, ct))?.Rows.Count ?? 0;
                    if (read.Complete)
                    {
                        await RemoveMissingAsync(
                            playlist, connection, read.Tracks, pathMap, states,
                            source: null, ct);
                        var afterRem = (await GetStateAsync(playlist, states, ct))?.Rows.Count ?? 0;
                        removedTotal += Math.Max(0, stateBefore - afterRem);
                        stateBefore = afterRem;
                    }
                    var deduped = DeduplicateServerTracks(read.Tracks);
                    if (deduped.Count > 0)
                    {
                        var library = await GetLibraryAsync();
                        foreach (var track in deduped)
                        {
                            await PromoteAsync(
                                playlist, connection, track, isLiked: false, library,
                                pathMap, states, source: null, changedConnections, ct);
                        }
                        var afterAdd = (await GetStateAsync(playlist, states, ct))?.Rows.Count ?? 0;
                        addedTotal += Math.Max(0, afterAdd - stateBefore);
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"{connection.Name} ({serverName}): {ex.Message}");
                    _logger.LogWarning(ex,
                        "Reading playlist '{Playlist}' from {Name} failed; the next poll retries",
                        serverName, connection.Name);
                }
            }

            if (changedConnections.Contains(connection.Id) && _library is not null)
                await _library.TriggerScanAsync(connection.Id, ct);
        }

        return new TwoWaySyncPollResult(playlistsChecked, addedTotal, removedTotal, warnings);
    }

    private static string FormatServerTrackLabel(MediaServerLibraryTrack track)
        => string.IsNullOrWhiteSpace(track.Artist)
            ? (track.Title ?? "Untitled")
            : $"{track.Artist} - {track.Title}";

    private static string FormatLocalTrackLabel(TrackEntity track)
        => string.IsNullOrWhiteSpace(track.Artist)
            ? (track.Title ?? "Untitled")
            : $"{track.Artist} - {track.Title}";

    /// <summary>True for the Liked Songs row regardless of which account source made it.</summary>
    public static bool IsLikedPlaylist(PlaylistEntity playlist)
    {
        if (playlist.IsSystemLiked) return true;
        var source = playlist.SourceUrl ?? string.Empty;
        return source.Equals("spotify:liked", StringComparison.OrdinalIgnoreCase)
               || source.Equals("spotify:web-liked", StringComparison.OrdinalIgnoreCase)
               || source.Equals("youtube:liked", StringComparison.OrdinalIgnoreCase)
               || source.Equals("applemusic:library-songs", StringComparison.OrdinalIgnoreCase)
               || source.Contains(":liked", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> UserIdForAsync(
        MediaServerProfile connection, CancellationToken ct)
    {
        if (MediaServerKinds.IsSubsonic(connection.Kind)) return connection.Username;
        if (!string.IsNullOrWhiteSpace(connection.UserId)) return connection.UserId;
        var user = await _settings.GetAsync("jellyfin_user", "", ct);
        return string.IsNullOrWhiteSpace(user) ? null : user;
    }

    /// <summary>
    /// Adds or promotes one server track in one local playlist.
    /// </summary>
    private async Task PromoteAsync(
        PlaylistEntity playlist, MediaServerProfile connection,
        MediaServerLibraryTrack external, bool isLiked,
        LocalLibraryIndex library, ServerPathMap pathMap,
        Dictionary<string, PlaylistPollState> states,
        PlaylistSourceEntity? source,
        HashSet<string> changedConnections,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(external.Title)) return;

        var requested = PlaylistStore.ParseQuality(
            string.IsNullOrWhiteSpace(playlist.PreferredFormat) ? "auto" : playlist.PreferredFormat);
        var state = await GetStateAsync(playlist, states, ct);
        if (state is null) return;

        var externalMelodyId = MelodyIds.ForExternal(
            external.RecordingMbid, external.Isrc, external.Artist, external.Title,
            external.Duration);
        var recordingKey = RecordingKey(external);

        // The server listed the item again, so this is a deliberate re-add,
        // not the stale pull a tombstone protects against.
        if (state.HasTombstone(recordingKey, external.ItemId))
        {
            await ClearTombstoneAsync(playlist.Id, recordingKey, external.ItemId, ct);
            state.RemoveTombstone(recordingKey, external.ItemId);
        }

        var mappedExternalPath = pathMap.ToApp(external.Path);
        var existing = state.Find(
            external, externalMelodyId, mappedExternalPath);

        // Fast path in memory before opening a SQLite DbContext: unchanged
        // source rows that already satisfy quality or already tried one
        // automatic upgrade need zero DB round-trips per poll (including
        // Liked Songs once the server source claim is already loaded).
        if (existing is not null
            && (source is null || state.HasSourceClaim(source.Id, existing.Id)))
        {
            var nextOriginFast = existing.Origin ?? TrackOrigins.Source;
            var nextPinnedFast = isLiked
                ? (!playlist.IsSystemLiked || existing.PinnedLocal)
                : existing.PinnedLocal;
            var nextExternalIdFast = existing.ExternalId ?? external.ItemId;
            var nextIsLikedFast = existing.IsLiked | isLiked;
            var nextDownloadErrorFast = (existing.AutoUpgradeAttempted && existing.DownloadStatus == "failed")
                ? existing.DownloadError
                : null;
            var keepSourceMetaFast = string.Equals(nextOriginFast, TrackOrigins.Source, StringComparison.Ordinal);
            var nextTitleFast = keepSourceMetaFast && !string.IsNullOrWhiteSpace(existing.Title)
                ? existing.Title : external.Title;
            var nextArtistFast = keepSourceMetaFast && !string.IsNullOrWhiteSpace(existing.Artist)
                ? existing.Artist : external.Artist;
            var nextAlbumFast = external.Album ?? existing.Album;
            var nextDurationFast = (long?)external.Duration?.TotalMilliseconds ?? existing.DurationMs;
            var nextIsrcFast = external.Isrc ?? existing.Isrc;
            var nextMbidFast = external.RecordingMbid ?? existing.RecordingMbid;
            var unchanged = string.Equals(existing.Origin, nextOriginFast, StringComparison.Ordinal)
                && existing.PinnedLocal == nextPinnedFast
                && string.Equals(existing.ExternalId, nextExternalIdFast, StringComparison.Ordinal)
                && existing.IsLiked == nextIsLikedFast
                && existing.AddedAt is not null
                && string.Equals(existing.DownloadError, nextDownloadErrorFast, StringComparison.Ordinal)
                && string.Equals(existing.Title, nextTitleFast, StringComparison.Ordinal)
                && string.Equals(existing.Artist, nextArtistFast, StringComparison.Ordinal)
                && string.Equals(existing.Album, nextAlbumFast, StringComparison.Ordinal)
                && existing.DurationMs == nextDurationFast
                && string.Equals(existing.Isrc, nextIsrcFast, StringComparison.Ordinal)
                && string.Equals(existing.RecordingMbid, nextMbidFast, StringComparison.Ordinal);
            if (unchanged)
            {
                if (RowSatisfies(existing, requested))
                    return;
                if (existing.AutoUpgradeAttempted || state.HasAttempted(external, externalMelodyId, mappedExternalPath))
                {
                    _logger.LogDebug(
                        "2-way sync left '{Title}' in '{Playlist}': its one automatic upgrade was already attempted",
                        existing.Title, playlist.Name);
                    return;
                }
            }
        }

        var found = FindLocalFile(library, external, pathMap, requested);
        var melodyId = existing?.MelodyId
            ?? found.Row?.MelodyId
            ?? (found.Path is not null ? TaglibHelper.ReadMelodyId(found.Path) : null)
            ?? externalMelodyId;

        if (existing is null && !string.IsNullOrWhiteSpace(melodyId))
        {
            existing = state.Find(external, melodyId, found.Path ?? mappedExternalPath);
        }

        TrackEntity row;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            if (existing is not null)
            {
                row = await db.Tracks.FirstAsync(track => track.Id == existing.Id, ct);
                // A legacy source row predates the Origin column. Null is
                // a source row, not a server-created one; giving it the
                // server origin would let RemoveMissingAsync delete it.
                var nextOrigin = row.Origin ?? TrackOrigins.Source;
                // Only server additions and favorites pin existing source rows;
                // reading a regular Mirror playlist item back from the server
                // must keep the source row's existing PinnedLocal state so
                // future Mirror refreshes can still track source removals.
                var nextPinned = isLiked
                    ? (!playlist.IsSystemLiked || row.PinnedLocal)
                    : row.PinnedLocal;
                var nextExternalId = row.ExternalId ?? external.ItemId;
                var nextIsLiked = row.IsLiked | isLiked;
                var nextAddedAt = row.AddedAt ?? DateTime.UtcNow;
                var nextDownloadError = (row.AutoUpgradeAttempted && row.DownloadStatus == "failed")
                    ? row.DownloadError
                    : null;
                var nextAlbum = external.Album ?? row.Album;
                var nextDurationMs = (long?)external.Duration?.TotalMilliseconds ?? row.DurationMs;
                var nextIsrc = external.Isrc ?? row.Isrc;
                var nextMbid = external.RecordingMbid ?? row.RecordingMbid;

                // Preserve existing Title/Artist on upstream Source rows so a
                // server's truncated FirstArtist never clobbers multi-artist metadata.
                var keepSourceMeta = string.Equals(nextOrigin, TrackOrigins.Source, StringComparison.Ordinal);
                var nextTitle = keepSourceMeta && !string.IsNullOrWhiteSpace(row.Title)
                    ? row.Title : external.Title;
                var nextArtist = keepSourceMeta && !string.IsNullOrWhiteSpace(row.Artist)
                    ? row.Artist : external.Artist;

                var changed = !string.Equals(row.Origin, nextOrigin, StringComparison.Ordinal)
                    || row.PinnedLocal != nextPinned
                    || !string.Equals(row.ExternalId, nextExternalId, StringComparison.Ordinal)
                    || row.IsLiked != nextIsLiked
                    || row.AddedAt != nextAddedAt
                    || !string.Equals(row.DownloadError, nextDownloadError, StringComparison.Ordinal)
                    || !string.Equals(row.Title, nextTitle, StringComparison.Ordinal)
                    || !string.Equals(row.Artist, nextArtist, StringComparison.Ordinal)
                    || !string.Equals(row.Album, nextAlbum, StringComparison.Ordinal)
                    || row.DurationMs != nextDurationMs
                    || !string.Equals(row.Isrc, nextIsrc, StringComparison.Ordinal)
                    || !string.Equals(row.RecordingMbid, nextMbid, StringComparison.Ordinal);

                if (changed)
                {
                    row.Origin = nextOrigin;
                    row.PinnedLocal = nextPinned;
                    row.ExternalId = nextExternalId;
                    row.IsLiked = nextIsLiked;
                    row.AddedAt = nextAddedAt;
                    row.DownloadError = nextDownloadError;
                    row.Title = nextTitle;
                    row.Artist = nextArtist;
                    row.Album = nextAlbum;
                    row.DurationMs = nextDurationMs;
                    row.Isrc = nextIsrc;
                    row.RecordingMbid = nextMbid;
                    await SaveAsync(db, ct);
                }
            }
            else
            {
                // Shift existing rows down so newly added tracks sit at the top.
                await db.Tracks
                    .Where(t => t.PlaylistEntityId == playlist.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.Position, t => (t.Position ?? 0) + 1), ct);
                foreach (var existingRow in state.Rows)
                    existingRow.Position = (existingRow.Position ?? 0) + 1;

                row = new TrackEntity
                {
                    MelodyId = melodyId,
                    Title = external.Title,
                    Artist = external.Artist,
                    Album = external.Album,
                    DurationMs = (long?)external.Duration?.TotalMilliseconds,
                    MediaType = found.Format,
                    Position = 0,
                    DownloadStatus = "pending",
                    PlaylistEntityId = playlist.Id,
                    Isrc = external.Isrc,
                    RecordingMbid = external.RecordingMbid,
                    ExternalId = external.ItemId,
                    ExternalPlatform = connection.Kind,
                    SourceUrl = external.Path,
                    Platform = connection.Kind,
                    Origin = TrackOrigins.MediaServer,
                    PinnedLocal = true,
                    IsLiked = isLiked,
                    AddedAt = DateTime.UtcNow,
                };
                db.Tracks.Add(row);
                await SaveAsync(db, ct);
            }
            if (source is not null)
            {
                await LikedPlaylistService.AddTrackSourceCoreAsync(
                    db, row.Id, source.Id, external.ItemId, ct);
                if (db.ChangeTracker.HasChanges())
                    await SaveAsync(db, ct);
                state.AddSourceClaim(source.Id, row.Id);
            }
            if (existing is null)
            {
                var playlistRow = await db.Playlists.FirstAsync(p => p.Id == playlist.Id, ct);
                playlistRow.TrackCount = state.Rows.Count + 1;
                await SaveAsync(db, ct);
                state.Add(row);
            }
            else
            {
                state.Refresh(row);
            }
        }

        if (RowSatisfies(row, requested))
            return;

        // A previous automatic attempt is still visible in Needs attention.
        // A metadata edit that changed the title or artist must not start a
        // second download for the same recording.
        if (row.AutoUpgradeAttempted
            || state.HasAttempted(external, externalMelodyId, mappedExternalPath))
        {
            _logger.LogDebug(
                "2-way sync left '{Title}' in '{Playlist}': its one automatic upgrade was already attempted",
                row.Title, playlist.Name);
            return;
        }

        if (found.Path is not null && File.Exists(found.Path))
        {
            var match = new DedupMatch(
                found.Path,
                found.Format,
                found.Bitrate,
                found.Row?.PlaylistEntityId,
                DedupQuality.Matches(found.Format, found.Bitrate, requested));
            if (match.QualityMatches)
            {
                await using var linkDb = await _dbFactory.CreateDbContextAsync(ct);
                var linkedRow = await linkDb.Tracks.FirstAsync(track => track.Id == row.Id, ct);
                var outcome = await _linker.TryLinkAsync(
                    linkedRow, linkDb, requested, pauseOnQualityMismatch: false, ct,
                    candidate: match, dedupEnabled: true);
                if (outcome == TrackLinkOutcome.Linked)
                {
                    if (!playlist.IsSystemLiked
                        && string.Equals(linkedRow.Origin, TrackOrigins.MediaServer, StringComparison.Ordinal))
                    {
                        linkedRow.PinnedLocal = true;
                    }
                    linkedRow.ExternalId ??= external.ItemId;
                    await SaveAsync(linkDb, ct);
                    state.Refresh(linkedRow);
                    if (playlist.IsSystemLiked && _library is not null)
                    {
                        if (await _library.PublishWithoutScanAsync(
                                linkedRow.Id, connection.Id, ct))
                        {
                            changedConnections.Add(connection.Id);
                        }
                    }
                    _logger.LogInformation(
                        "2-way sync linked '{Title}' from {Path} into '{Playlist}' (no download)",
                        row.Title, found.Path, playlist.Name);
                    return;
                }
            }
        }

        await using (var upgradeDb = await _dbFactory.CreateDbContextAsync(ct))
        {
            var upgradeRow = await upgradeDb.Tracks.FirstAsync(track => track.Id == row.Id, ct);
            upgradeRow.SkipDedup = true;
            upgradeRow.AutoUpgradeAttempted = true;
            // A downloaded low-quality row must be claimable again.
            if (upgradeRow.DownloadStatus == "downloaded")
                upgradeRow.DownloadStatus = "pending";
            await SaveAsync(upgradeDb, ct);
            state.Refresh(upgradeRow);
        }

        string result;
        try
        {
            result = await _store.DownloadTrackAsync(row.Id, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await ResetTransientAutoUpgradeAttemptAsync(row.Id, state);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "2-way sync upgrade for '{Title}' into '{Playlist}' threw a transient error; will retry",
                row.Title, playlist.Name);
            await ResetTransientAutoUpgradeAttemptAsync(row.Id, state);
            return;
        }
        if (result != "downloaded")
        {
            await using var checkDb = await _dbFactory.CreateDbContextAsync(ct);
            var latest = await checkDb.Tracks.AsNoTracking()
                .FirstOrDefaultAsync(track => track.Id == row.Id, ct);
            if (IsTransientUpgradeFailure(result, latest?.DownloadError))
            {
                await ResetTransientAutoUpgradeAttemptAsync(row.Id, state, ct);
                _logger.LogInformation(
                    "2-way sync hit a transient failure upgrading '{Title}' into '{Playlist}' ({Result}); will retry on next poll",
                    row.Title, playlist.Name, result);
                return;
            }
            _logger.LogInformation(
                "2-way sync could not promote '{Title}' into '{Playlist}' ({Result}); it stays in Needs attention",
                row.Title, playlist.Name, result);
            return;
        }

        var linked = await ReplaceManagedLinkAsync(
            row.Id, connection, pathMap, ct);
        var republished = linked && await RepublishAsync(
            playlist, connection, row.Id, pathMap, ct);
        if (!republished)
        {
            var detail = linked
                ? "managed Jellyfin republish failed"
                : "managed Jellyfin link failed";
            await SetWarningAsync(row.Id,
                $"{detail}: the upgraded file was not confirmed by the server", ct);
        }
    }

    /// <summary>
    /// The existing local file for a server item. The index is built once
    /// per poll, so a library of ten thousand tracks is not loaded for
    /// every server item. File.Exists runs only on the candidates.
    /// </summary>
    private static (TrackEntity? Row, string? Path, string? Format, int? Bitrate) FindLocalFile(
        LocalLibraryIndex library, MediaServerLibraryTrack external,
        ServerPathMap pathMap, DownloadQuality requested)
    {
        var isrc = MelodyIds.NormalizeIsrc(external.Isrc);
        var normalizedTitle = Normalize(external.Title);
        var mappedPath = pathMap.ToApp(external.Path);
        var candidates = new HashSet<TrackEntity>();

        AddCandidates(library.ByMelody,
            MelodyIds.ForExternal(
                external.RecordingMbid, external.Isrc, external.Artist,
                external.Title, external.Duration), candidates);
        AddCandidates(library.ByIsrc, isrc, candidates);
        AddCandidates(library.ByMbid, NormalizeMbid(external.RecordingMbid), candidates);
        foreach (var artistKey in ArtistKeys(external.Artist))
            AddCandidates(library.ByTitleArtist, TitleArtistKey(artistKey, normalizedTitle), candidates);
        if (mappedPath is not null)
            AddCandidates(library.ByPath, PathKey(mappedPath), candidates);

        var matches = candidates
            .Where(track => track.CurrentPath is { Length: > 0 } path && File.Exists(path))
            .Where(track => !TrackLinker.IsSecondaryArchivePath(
                track, library.ArchiveRoots, library.PrimaryFolders))
            .Where(track => track.ReviewKind is null)
            .ToList();

        static string FormatOf(TrackEntity track)
            => !string.IsNullOrWhiteSpace(track.MediaType)
                ? track.MediaType.Trim().TrimStart('.').ToLowerInvariant()
                : Path.GetExtension(track.CurrentPath!).TrimStart('.').ToLowerInvariant();

        var match = matches
            .OrderByDescending(track => DedupQuality.Matches(
                FormatOf(track), track.Bitrate, requested))
            .ThenByDescending(track => DedupQuality.QualityRank(
                FormatOf(track), track.Bitrate))
            .ThenByDescending(track => track.IsHardLink == false)
            .ThenByDescending(track => track.LastSeenAt ?? DateTime.MinValue)
            .FirstOrDefault();
        if (match is not null)
        {
            var path = match.CurrentPath!;
            return (match, path, FormatOf(match), match.Bitrate);
        }

        if (mappedPath is not null && File.Exists(mappedPath))
        {
            var facts = Audio.AudioFactsProbe.Probe(mappedPath);
            var format = !string.IsNullOrWhiteSpace(facts.Codec)
                ? facts.Codec.Trim().ToLowerInvariant()
                : Path.GetExtension(mappedPath).TrimStart('.').ToLowerInvariant();
            var bitrate = facts.BitrateKbps ?? Audio.BitrateProbe.MeasureKbps(mappedPath);
            return (null, mappedPath, format, bitrate);
        }
        return (null, null, null, null);
    }

    private static bool IsTransientUpgradeFailure(string? result, string? downloadError)
    {
        if (string.Equals(result, "pending", StringComparison.OrdinalIgnoreCase)
            || string.Equals(result, "in_progress", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(downloadError))
            return false;
        return downloadError.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("timed out", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("429", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("500", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("502", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("503", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("504", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("temporarily unavailable", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("connection", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("network", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("cancelled", StringComparison.OrdinalIgnoreCase)
            || downloadError.Contains("canceled", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ResetTransientAutoUpgradeAttemptAsync(
        int trackId, PlaylistPollState state, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.Tracks.FirstOrDefaultAsync(track => track.Id == trackId, ct);
        if (row is null || !row.AutoUpgradeAttempted) return;
        row.AutoUpgradeAttempted = false;
        await SaveAsync(db, ct);
        state.Refresh(row);
    }

    private static void AddCandidates(
        Dictionary<string, List<TrackEntity>> index, string? key, HashSet<TrackEntity> candidates)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        if (index.TryGetValue(key, out var rows))
            foreach (var row in rows) candidates.Add(row);
    }

    private static async Task<LocalLibraryIndex> BuildLibraryIndexAsync(
        MelodyBridgeDbContext db, CancellationToken ct)
    {
        var archiveRoots = await TrackLinker.ArchiveRootsAsync(db, ct);
        var primaryFolders = await TrackLinker.ResolvePlaylistFoldersByIdAsync(db, ct);
        var rows = await db.Tracks.AsNoTracking()
            .Where(track => track.CurrentPath != null && track.DownloadStatus == "downloaded"
                && track.ReviewKind == null)
            .Select(track => new TrackEntity
            {
                Id = track.Id,
                PlaylistEntityId = track.PlaylistEntityId,
                MelodyId = track.MelodyId,
                ExternalId = track.ExternalId,
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album,
                Isrc = track.Isrc,
                RecordingMbid = track.RecordingMbid,
                DurationMs = track.DurationMs,
                CurrentPath = track.CurrentPath,
                ArchivePath = track.ArchivePath,
                MediaType = track.MediaType,
                Bitrate = track.Bitrate,
                IsHardLink = track.IsHardLink,
                ReviewKind = track.ReviewKind,
                LastSeenAt = track.LastSeenAt,
            })
            .ToListAsync(ct);

        var byMelody = new Dictionary<string, List<TrackEntity>>(StringComparer.Ordinal);
        var byIsrc = new Dictionary<string, List<TrackEntity>>(StringComparer.Ordinal);
        var byMbid = new Dictionary<string, List<TrackEntity>>(StringComparer.Ordinal);
        var byTitleArtist = new Dictionary<string, List<TrackEntity>>(StringComparer.Ordinal);
        var byPath = new Dictionary<string, List<TrackEntity>>(PathComparer);
        foreach (var row in rows)
        {
            Add(byMelody, row.MelodyId, row);
            Add(byIsrc, MelodyIds.NormalizeIsrc(row.Isrc), row);
            Add(byMbid, NormalizeMbid(row.RecordingMbid), row);
            var title = Normalize(row.Title);
            foreach (var artistKey in ArtistKeys(row.Artist))
                Add(byTitleArtist, TitleArtistKey(artistKey, title), row);
            if (row.CurrentPath is { Length: > 0 } path)
                Add(byPath, PathKey(path), row);
        }
        return new LocalLibraryIndex(
            byMelody, byIsrc, byMbid, byTitleArtist, byPath, archiveRoots, primaryFolders);

        static void Add(Dictionary<string, List<TrackEntity>> map, string? key, TrackEntity row)
        {
            if (string.IsNullOrWhiteSpace(key)) return;
            if (!map.TryGetValue(key, out var list))
            {
                list = new List<TrackEntity>();
                map[key] = list;
            }
            list.Add(row);
        }
    }

    private async Task<PlaylistPollState?> GetStateAsync(
        PlaylistEntity playlist, Dictionary<string, PlaylistPollState> states, CancellationToken ct)
    {
        if (states.TryGetValue(playlist.Id, out var existing)) return existing;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == playlist.Id, ct);
        if (row is null) return null;
        var tracks = await db.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntityId == playlist.Id)
            .Select(track => new TrackEntity
            {
                Id = track.Id,
                PlaylistEntityId = track.PlaylistEntityId,
                MelodyId = track.MelodyId,
                ExternalId = track.ExternalId,
                Title = track.Title,
                Artist = track.Artist,
                Album = track.Album,
                Isrc = track.Isrc,
                RecordingMbid = track.RecordingMbid,
                DurationMs = track.DurationMs,
                CurrentPath = track.CurrentPath,
                ArchivePath = track.ArchivePath,
                DownloadStatus = track.DownloadStatus,
                DownloadError = track.DownloadError,
                MediaType = track.MediaType,
                Bitrate = track.Bitrate,
                ReviewKind = track.ReviewKind,
                Origin = track.Origin,
                PinnedLocal = track.PinnedLocal,
                IsLiked = track.IsLiked,
                AutoUpgradeAttempted = track.AutoUpgradeAttempted,
                Position = track.Position,
                AddedAt = track.AddedAt,
                LastSeenAt = track.LastSeenAt,
            })
            .ToListAsync(ct);
        var tombstones = await db.SyncTombstones.AsNoTracking()
            .Where(tombstone => tombstone.PlaylistEntityId == playlist.Id)
            .ToListAsync(ct);
        var sourceIds = await db.PlaylistSources.AsNoTracking()
            .Where(s => s.PlaylistEntityId == playlist.Id)
            .Select(s => s.Id)
            .ToListAsync(ct);
        var sourceClaims = sourceIds.Count == 0
            ? new Dictionary<string, HashSet<int>>(StringComparer.Ordinal)
            : (await db.PlaylistTrackSources.AsNoTracking()
                .Where(l => sourceIds.Contains(l.PlaylistSourceId))
                .Select(l => new { l.PlaylistSourceId, l.TrackId })
                .ToListAsync(ct))
                .GroupBy(l => l.PlaylistSourceId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(x => x.TrackId).ToHashSet(), StringComparer.Ordinal);
        var trackIds = tracks.Select(t => t.Id).ToList();
        var managedPathsByTrack = trackIds.Count == 0
            ? new Dictionary<int, List<string>>()
            : (await db.TrackArchiveCopies.AsNoTracking()
                .Where(c => trackIds.Contains(c.TrackId) && c.Path != null)
                .Select(c => new { c.TrackId, c.Path })
                .ToListAsync(ct))
                .GroupBy(c => c.TrackId)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Path!).ToList());
        var state = new PlaylistPollState(row, tracks, tombstones, sourceClaims, managedPathsByTrack);
        states[playlist.Id] = state;
        return state;
    }

    private async Task RemoveMissingAsync(
        PlaylistEntity playlist, MediaServerProfile connection,
        IReadOnlyList<MediaServerLibraryTrack> serverTracks,
        ServerPathMap pathMap, Dictionary<string, PlaylistPollState> states,
        PlaylistSourceEntity? source, CancellationToken ct)
    {
        var state = await GetStateAsync(playlist, states, ct);
        if (state is null) return;
        var serverIndex = ServerTrackIndex.Build(serverTracks, pathMap);

        if (playlist.IsSystemLiked && source is not null)
        {
            HashSet<int> linked;
            await using (var db = await _dbFactory.CreateDbContextAsync(ct))
            {
                linked = (await db.PlaylistTrackSources.AsNoTracking()
                        .Where(link => link.PlaylistSourceId == source.Id)
                        .Select(link => link.TrackId)
                        .ToListAsync(ct))
                    .ToHashSet();
            }
            var missing = state.Rows
                .Where(track => linked.Contains(track.Id))
                .Where(track => !serverIndex.Has(track))
                .ToList();
            foreach (var track in missing)
            {
                ct.ThrowIfCancellationRequested();
                var key = RecordingKey(track);
                await RemoveSourceLinkAsync(source.Id, track.Id, ct);
                await AddTombstoneAsync(playlist.Id, key, track.ExternalId, ct);
                state.AddTombstone(key, track.ExternalId);
                var removed = await RemoveIfUnclaimedAsync(track.Id, ct);
                if (removed)
                {
                    state.Remove(track);
                    _logger.LogInformation(
                        "2-way sync removed '{Title}' from '{Playlist}' after the server read no longer lists it",
                        track.Title, playlist.Name);
                }
            }
            return;
        }

        var legacyCandidates = state.Rows
            .Where(track => string.Equals(track.Origin, TrackOrigins.MediaServer, StringComparison.Ordinal))
            .Where(track => !serverIndex.Has(track))
            .ToList();
        var streamingClaimedIds = new HashSet<int>();
        if (legacyCandidates.Count > 0)
        {
            var candidateIds = legacyCandidates.Select(t => t.Id).ToList();
            await using var claimDb = await _dbFactory.CreateDbContextAsync(ct);
            streamingClaimedIds = (await claimDb.PlaylistTrackSources.AsNoTracking()
                .Join(claimDb.PlaylistSources.AsNoTracking(),
                    link => link.PlaylistSourceId,
                    src => src.Id,
                    (link, src) => new { link.TrackId, src.SourceUrl })
                .Where(row => candidateIds.Contains(row.TrackId) && !row.SourceUrl.StartsWith("media:"))
                .Select(row => row.TrackId)
                .ToListAsync(ct))
                .ToHashSet();
        }
        var legacyMissing = legacyCandidates
            .Where(track => !streamingClaimedIds.Contains(track.Id))
            .ToList();
        foreach (var track in legacyMissing)
        {
            ct.ThrowIfCancellationRequested();
            var key = RecordingKey(track);
            await AddTombstoneAsync(playlist.Id, key, track.ExternalId, ct);
            state.AddTombstone(key, track.ExternalId);
            var removed = await _store.RemoveTrackAsync(
                playlist.Id, track.Id, deleteFile: false, ct);
            if (removed)
            {
                state.Remove(track);
                _logger.LogInformation(
                    "2-way sync removed '{Title}' from '{Playlist}' after the server read no longer lists it",
                    track.Title, playlist.Name);
            }
        }
    }

    private async Task RemoveSourceLinkAsync(
        string sourceId, int trackId, CancellationToken ct)
    {
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var link = await db.PlaylistTrackSources.FirstOrDefaultAsync(
                row => row.PlaylistSourceId == sourceId && row.TrackId == trackId, ct);
            if (link is not null)
            {
                db.PlaylistTrackSources.Remove(link);
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct: ct);
    }

    private async Task<bool> RemoveIfUnclaimedAsync(int trackId, CancellationToken ct)
    {
        return await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var removed = await LikedPlaylistService.RemoveIfUnclaimedAsync(db, trackId, ct);
            await db.SaveChangesAsync(ct);
            await LikedPlaylistService.UpdateTrackCountAsync(db, ct);
            await db.SaveChangesAsync(ct);
            return removed;
        }, ct: ct);
    }

    /// <summary>The server source row that records which tracks this
    /// connection's hearts claim.</summary>
    private async Task<PlaylistSourceEntity> EnsureServerSourceAsync(
        MediaServerProfile connection, CancellationToken ct)
    {
        var provider = MediaServerKinds.Canonical(connection.Kind).ToLowerInvariant();
        var sourceUrl = "media:" + connection.Id;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var source = await db.PlaylistSources.FirstOrDefaultAsync(
            row => row.PlaylistEntityId == SystemPlaylists.LikedId
                && row.Provider == provider
                && row.SourceUrl == sourceUrl, ct);
        if (source is not null) return source;
        source = new PlaylistSourceEntity
        {
            PlaylistEntityId = SystemPlaylists.LikedId,
            Provider = provider,
            AccountId = connection.Id,
            SourceUrl = sourceUrl,
            DisplayName = connection.Name,
            SyncMode = "Additive",
        };
        db.PlaylistSources.Add(source);
        await SaveAsync(db, ct);
        return source;
    }

    private sealed class ServerTrackIndex
    {
        private readonly HashSet<string> _items = new(StringComparer.Ordinal);
        private readonly HashSet<string> _recordings = new(StringComparer.Ordinal);
        private readonly HashSet<string> _isrcs = new(StringComparer.Ordinal);
        private readonly HashSet<string> _mbids = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<TimeSpan?>> _titles =
            new(StringComparer.Ordinal);
        private readonly HashSet<string> _paths;

        private ServerTrackIndex()
        {
            _paths = new HashSet<string>(
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal);
        }

        public static ServerTrackIndex Build(
            IReadOnlyList<MediaServerLibraryTrack> tracks, ServerPathMap pathMap)
        {
            var index = new ServerTrackIndex();
            foreach (var track in tracks)
            {
                if (!string.IsNullOrWhiteSpace(track.ItemId))
                    index._items.Add(track.ItemId);
                index._recordings.Add(RecordingKey(track));
                var isrc = MelodyIds.NormalizeIsrc(track.Isrc);
                if (isrc.Length > 0) index._isrcs.Add(isrc);
                var mbid = NormalizeMbid(track.RecordingMbid);
                if (mbid is not null) index._mbids.Add(mbid);
                var title = Normalize(track.Title);
                foreach (var artistKey in ArtistKeys(track.Artist))
                {
                    var key = TitleArtistKey(artistKey, title);
                    if (!index._titles.TryGetValue(key, out var durations))
                    {
                        durations = new List<TimeSpan?>();
                        index._titles[key] = durations;
                    }
                    durations.Add(track.Duration);
                }
                var appPath = pathMap.ToApp(track.Path);
                if (appPath is not null) index._paths.Add(PathKey(appPath));
            }
            return index;
        }

        public bool Has(TrackEntity local)
        {
            if (!string.IsNullOrWhiteSpace(local.ExternalId)
                && _items.Contains(local.ExternalId))
            {
                return true;
            }
            if (_recordings.Contains(RecordingKey(local))) return true;
            var isrc = MelodyIds.NormalizeIsrc(local.Isrc);
            if (isrc.Length > 0 && _isrcs.Contains(isrc)) return true;
            var mbid = NormalizeMbid(local.RecordingMbid);
            if (mbid is not null && _mbids.Contains(mbid)) return true;
            if (local.CurrentPath is { Length: > 0 }
                && _paths.Contains(PathKey(local.CurrentPath)))
            {
                return true;
            }
            var title = Normalize(local.Title);
            foreach (var artistKey in ArtistKeys(local.Artist))
            {
                var key = TitleArtistKey(artistKey, title);
                if (_titles.TryGetValue(key, out var durations)
                    && durations.Any(duration => DurationsClose(local.DurationMs, duration)))
                {
                    return true;
                }
            }
            return false;
        }
    }

    private async Task AddTombstoneAsync(
        string playlistId, string recordingKey, string? serverItemId, CancellationToken ct)
    {
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var row = await db.SyncTombstones.FirstOrDefaultAsync(
                tombstone => tombstone.PlaylistEntityId == playlistId
                    && tombstone.RecordingKey == recordingKey, ct);
            if (row is null)
            {
                db.SyncTombstones.Add(new SyncTombstoneEntity
                {
                    PlaylistEntityId = playlistId,
                    RecordingKey = recordingKey,
                    ServerItemId = serverItemId,
                    CreatedAt = DateTime.UtcNow,
                });
            }
            else
            {
                row.ServerItemId = serverItemId ?? row.ServerItemId;
                row.CreatedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);
    }

    private async Task ClearTombstoneAsync(
        string playlistId, string recordingKey, string? serverItemId, CancellationToken ct)
    {
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var rows = await db.SyncTombstones
                .Where(tombstone => tombstone.PlaylistEntityId == playlistId
                    && (tombstone.RecordingKey == recordingKey
                        || (serverItemId != null && tombstone.ServerItemId == serverItemId)))
                .ToListAsync(ct);
            if (rows.Count > 0)
            {
                db.SyncTombstones.RemoveRange(rows);
                await db.SaveChangesAsync(ct);
            }
            return true;
        }, ct: ct);
    }

    /// <summary>
    /// After an upgrade, create the new managed link first and only then
    /// remove the old copies. A failed new link leaves the old file and
    /// its database row intact.
    /// </summary>
    private async Task<bool> ReplaceManagedLinkAsync(
        int promotedTrackId, MediaServerProfile connection,
        ServerPathMap pathMap, CancellationToken ct)
    {
        if (!string.Equals(MediaServerKinds.Canonical(connection.Kind),
                MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var managed = await _archiveProfiles.GetManagedAsync(connection.Id, ct);
        if (managed is null) return true;

        string newPath;
        string expectedSourcePath;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var promoted = await db.Tracks.FirstOrDefaultAsync(t => t.Id == promotedTrackId, ct);
            if (promoted is null || promoted.CurrentPath is not { Length: > 0 } path
                || !File.Exists(path))
            {
                await SetWarningAsync(promotedTrackId,
                    "managed Jellyfin link failed: the upgraded file is missing", ct);
                return false;
            }
            newPath = path;
            expectedSourcePath = path;
            var promotedPlaylist = promoted.PlaylistEntityId is { Length: > 0 } plId
                ? await db.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == plId, ct)
                : null;
            var sourceProfileId = ArchiveCopyService.EffectiveSourceProfileId(managed, promotedPlaylist);
            if (string.Equals(sourceProfileId, SyncSourceVariants.DefaultArchive, StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(promoted.ArchivePath) && File.Exists(promoted.ArchivePath))
                    expectedSourcePath = promoted.ArchivePath;
            }
            else if (!string.IsNullOrWhiteSpace(sourceProfileId))
            {
                var namedSource = await db.TrackArchiveCopies.AsNoTracking()
                    .Where(copy => copy.TrackId == promotedTrackId
                        && copy.ProfileId == sourceProfileId
                        && copy.Path != null
                        && (copy.Warning == null || copy.Warning == ""))
                    .Select(copy => copy.Path)
                    .FirstOrDefaultAsync(ct);
                if (!string.IsNullOrWhiteSpace(namedSource) && File.Exists(namedSource))
                    expectedSourcePath = namedSource;
            }
            try
            {
                await _archiveCopies.ArchiveExtraCopiesAsync(promoted, db, managed.Id, ct);
                await SaveAsync(db, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Managed Jellyfin link for upgraded track {TrackId} could not be rebuilt",
                    promotedTrackId);
                await SetWarningAsync(promotedTrackId,
                    "managed Jellyfin link failed: the new link could not be written", ct);
                return false;
            }
        }

        string? newCopyPath;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            newCopyPath = await db.TrackArchiveCopies.AsNoTracking()
                .Where(copy => copy.TrackId == promotedTrackId
                    && copy.ProfileId == managed.Id
                    && copy.Path != null
                    && copy.Warning == null)
                .Select(copy => copy.Path)
                .FirstOrDefaultAsync(ct);
            var expectedExt = ArchiveCopier.TargetExtension(
                expectedSourcePath,
                ArchiveCopier.ShouldCopyDirectlyInsteadOfTranscode(expectedSourcePath, managed.Format, out _)
                    ? "auto"
                    : managed.Format);
            var sameBytes = !string.IsNullOrWhiteSpace(newCopyPath)
                && File.Exists(newCopyPath)
                && new FileInfo(newCopyPath).Length > 0
                && (new HardLinkService().SameFile(expectedSourcePath, newCopyPath)
                    || string.Equals(Path.GetExtension(newCopyPath), expectedExt, StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrWhiteSpace(newCopyPath) || !sameBytes)
            {
                await SetWarningAsync(promotedTrackId,
                    "managed Jellyfin link failed: the new hard link was not created", ct);
                return false;
            }
        }

        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            var promoted = await db.Tracks.FirstAsync(t => t.Id == promotedTrackId, ct);
            var candidateQuery = db.TrackArchiveCopies
                .Join(db.Tracks, copy => copy.TrackId, track => track.Id,
                    (copy, track) => new { Copy = copy, Track = track })
                .Where(entry => entry.Copy.ProfileId == managed.Id
                    && entry.Copy.Path != null);
            if (!string.IsNullOrWhiteSpace(promoted.MelodyId))
            {
                var melodyId = promoted.MelodyId;
                var titleLower = (promoted.Title ?? string.Empty).ToLower();
                candidateQuery = candidateQuery.Where(entry =>
                    entry.Track.MelodyId == melodyId
                    || (titleLower != "" && entry.Track.Title != null && entry.Track.Title.ToLower() == titleLower));
            }
            else if (!string.IsNullOrWhiteSpace(promoted.Title))
            {
                var titleLower = promoted.Title.ToLower();
                candidateQuery = candidateQuery.Where(entry =>
                    entry.Track.Title != null && entry.Track.Title.ToLower() == titleLower);
            }
            var copies = await candidateQuery.ToListAsync(ct);
            var candidatePaths = copies
                .Select(c => c.Copy.Path!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var nonManagedCopyPaths = candidatePaths.Count == 0
                ? new List<string>()
                : await db.TrackArchiveCopies.AsNoTracking()
                    .Where(copy => copy.ProfileId != managed.Id
                        && copy.Path != null
                        && candidatePaths.Contains(copy.Path))
                    .Select(copy => copy.Path!)
                    .ToListAsync(ct);
            var trackPaths = candidatePaths.Count == 0
                ? new List<(int Id, string? CurrentPath, string? ArchivePath)>()
                : (await db.Tracks.AsNoTracking()
                    .Where(track => (track.CurrentPath != null && candidatePaths.Contains(track.CurrentPath))
                        || (track.ArchivePath != null && candidatePaths.Contains(track.ArchivePath)))
                    .Select(track => new { track.Id, track.CurrentPath, track.ArchivePath })
                    .ToListAsync(ct))
                    .Select(x => (x.Id, x.CurrentPath, x.ArchivePath))
                    .ToList();
            var managedRoot = managed.RootPath;

            foreach (var entry in copies)
            {
                if (!RecordingMatches(entry.Track, promoted)
                    && !FileTagMatches(entry.Copy.Path, promoted))
                {
                    continue;
                }
                var path = entry.Copy.Path!;
                if (PlaylistRules.PathEquals(path, newCopyPath)) continue;

                var referenced = copies.Any(other =>
                        other.Copy.TrackId != entry.Copy.TrackId
                        && PlaylistRules.PathEquals(other.Copy.Path, path))
                    || nonManagedCopyPaths.Any(other => PlaylistRules.PathEquals(other, path))
                    || trackPaths.Any(track =>
                        track.Id != promotedTrackId
                        && (PlaylistRules.PathEquals(track.CurrentPath, path)
                            || PlaylistRules.PathEquals(track.ArchivePath, path)));
                if (referenced)
                {
                    // Another row still points at this name. Keep the row
                    // and the file; the old link is not ours to delete.
                    continue;
                }

                if (File.Exists(path)
                    && !string.IsNullOrWhiteSpace(managedRoot)
                    && PlaylistRules.PathIsUnder(path, new[] { managedRoot }))
                {
                    using var pathLock = await PathLockTable.Shared.AcquireAsync(path, ct);
                    try
                    {
                        File.Delete(path);
                        await PruneEmptyParentsAsync(path, managed.RootPath, ct);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex,
                            "Old managed Jellyfin link {Path} could not be removed", path);
                        continue;
                    }
                }
                db.TrackArchiveCopies.Remove(entry.Copy);
            }
            await SaveAsync(db, ct);
        }

        var reader = _readers.For(connection.Kind);
        if (reader is null) return false;
        var user = await UserIdForAsync(connection, ct);
        var mediaConnection = new MediaServerConnection(
            connection.BaseUrl, connection.ApiKey, user);
        foreach (var sync in _mediaSyncs.OfType<JellyfinSync>())
            sync.InvalidateLibraryCache();
        var cooldownDeferred = reader is JellyfinLibraryReader
            && JellyfinLibraryReader.IsScanCooldownActive(mediaConnection);
        await reader.TriggerScanAsync(mediaConnection, ct);
        var serverPath = pathMap.ToServer(newCopyPath!) ?? newCopyPath!;
        // A deferred scan runs after the remaining cooldown. Wait through
        // that window before republishing: if the old item is still the only
        // one indexed, the favorite writer can put the heart on the file
        // that is about to disappear.
        var waitTimeout = cooldownDeferred
            ? JellyfinLibraryReader.ScanCooldown + ScanWaitTimeout
            : ScanWaitTimeout;
        if (cooldownDeferred)
        {
            _logger.LogInformation(
                "Jellyfin scan cooldown active for upgraded track {TrackId}; waiting for the deferred scan before republishing",
                promotedTrackId);
        }
        var ready = await reader.WaitForPathAsync(
            mediaConnection, serverPath, waitTimeout, ct);
        if (!ready)
        {
            if (cooldownDeferred)
            {
                _logger.LogInformation(
                    "Jellyfin scan cooldown active for upgraded track {TrackId}; deferred library refresh scheduled",
                    promotedTrackId);
                return true;
            }
            await SetWarningAsync(promotedTrackId,
                "managed Jellyfin link failed: the server did not index the upgraded file in time", ct);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Runs only the jobs that publish to this connection. For Liked Songs
    /// without a job, move just the changed heart through the favorite-only
    /// writer so no "Liked Songs" playlist is created.
    /// </summary>
    private async Task<bool> RepublishAsync(
        PlaylistEntity playlist, MediaServerProfile connection, int promotedTrackId,
        ServerPathMap pathMap, CancellationToken ct)
    {
        if (_jobs is not null)
        {
            var publishProfiles = await _publishProfiles.GetAllAsync(ct);
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var jobs = await db.SyncJobs.AsNoTracking()
                .Where(job => job.SourceId == playlist.Id)
                .ToListAsync(ct);
            var matching = jobs
                .Select(job => SyncJobMapping.MapToDomain(job, publishProfiles))
                .Where(job => JobTargetsConnection(job, connection))
                .ToList();
            if (matching.Count > 0)
            {
                var success = true;
                foreach (var job in matching)
                {
                    try
                    {
                        var log = await _jobs.RunJobAsync(job, ct);
                        success &= log.Status != SyncStatus.Failed;
                    }
                    catch (Exception ex)
                    {
                        success = false;
                        _logger.LogWarning(ex,
                            "Quick republish of playlist {PlaylistId} failed", playlist.Id);
                    }
                }
                return success;
            }
        }

        if (!IsLikedPlaylist(playlist) && !playlist.IsSystemLiked) return false;
        var writer = _favoriteWriters.FirstOrDefault(candidate =>
            string.Equals(candidate.Kind,
                MediaServerKinds.Canonical(connection.Kind),
                StringComparison.OrdinalIgnoreCase));
        if (writer is null) return false;

        await using var doneDb = await _dbFactory.CreateDbContextAsync(ct);
        var row = await doneDb.Tracks.AsNoTracking()
            .FirstOrDefaultAsync(track => track.Id == promotedTrackId, ct);
        if (row is null || row.CurrentPath is not { Length: > 0 } path) return false;

        // The row's own file lives in Liked Songs (or another playlist
        // folder), while Jellyfin sees the managed hard link. Resolve the
        // managed path first: after a quality upgrade the server can still
        // list the old item for a scan, and a metadata lookup could then
        // put the heart on the file that is about to disappear.
        var favoritePath = path;
        var managed = await _archiveProfiles.GetManagedAsync(connection.Id, ct);
        if (managed is not null)
        {
            var copyPath = await doneDb.TrackArchiveCopies.AsNoTracking()
                .Where(copy => copy.TrackId == promotedTrackId
                    && copy.ProfileId == managed.Id
                    && copy.Path != null
                    && copy.Warning == null)
                .Select(copy => copy.Path)
                .FirstOrDefaultAsync(ct);
            if (copyPath is { Length: > 0 } && File.Exists(copyPath))
                favoritePath = copyPath;
        }

        var track = new Track
        {
            Title = row.Title,
            Artist = row.Artist,
            Duration = row.DurationMs is > 0
                ? TimeSpan.FromMilliseconds(row.DurationMs.Value)
                : null,
            CurrentTrackLocation = new FileLocation(favoritePath),
            IsLiked = true,
        };
        var user = await UserIdForAsync(connection, ct);
        return await writer.SetFavoriteAsync(
            new MediaServerConnection(connection.BaseUrl, connection.ApiKey, user),
            favoritePath, track, pathMap.ToRemap(), ct);
    }

    private static bool JobTargetsConnection(SyncJob job, MediaServerProfile connection)
    {
        var canonical = MediaServerKinds.Canonical(connection.Kind);
        foreach (var target in job.Targets)
        {
            var kind = target.Kind switch
            {
                OutputTargetType.JellyfinApi => MediaServerKinds.Jellyfin,
                OutputTargetType.SubsonicApi => MediaServerKinds.Subsonic,
                _ => null,
            };
            if (kind is null
                || !string.Equals(kind, canonical, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(target.ProfileId))
            {
                if (string.Equals(target.ProfileId, connection.Id, StringComparison.Ordinal))
                    return true;
                continue;
            }
            if (!string.IsNullOrWhiteSpace(job.JellyfinServerUrl))
            {
                if (string.Equals(
                        job.JellyfinServerUrl.TrimEnd('/'),
                        connection.BaseUrl.TrimEnd('/'),
                        StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                continue;
            }
            return true;
        }
        return false;
    }

    private async Task SetWarningAsync(int trackId, string warning, CancellationToken ct)
    {
        try
        {
            await SqliteDatabase.RetryBusyAsync(async () =>
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var row = await db.Tracks.FirstOrDefaultAsync(track => track.Id == trackId, ct);
                if (row is not null)
                {
                    row.Warning = warning;
                    await db.SaveChangesAsync(ct);
                }
                return true;
            }, ct: ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not store the 2-way sync warning for track {TrackId}", trackId);
        }
    }

    private async Task PruneEmptyParentsAsync(string path, string root, CancellationToken ct)
    {
        var music = await _settings.GetAsync("music_path", "/music", ct);
        if (!IsSafePruneRoot(root, music)) return;

        var directory = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(directory)
               && PlaylistRules.PathIsUnder(directory, new[] { root })
               && !PlaylistRules.PathEquals(directory, root))
        {
            try
            {
                if (Directory.EnumerateFileSystemEntries(directory).Any()) return;
                Directory.Delete(directory);
            }
            catch
            {
                return;
            }
            directory = Path.GetDirectoryName(directory);
        }
    }

    private static bool IsSafePruneRoot(string root, string musicPath)
    {
        if (string.IsNullOrWhiteSpace(root)
            || string.Equals(root, Path.GetPathRoot(root), StringComparison.Ordinal))
        {
            return false;
        }
        if (PlaylistRules.PathIsUnder(musicPath, new[] { root }))
            return false;
        return PlaylistRules.PathEquals(root, musicPath)
            || PlaylistRules.PathIsUnder(root, new[] { musicPath });
    }

    private static List<MediaServerProfile> BuildConnections(
        IReadOnlyList<MediaServerProfile> profiles, IReadOnlyList<SyncJobEntity> jobs)
    {
        var connections = profiles
            .Where(profile => MediaServerKinds.Canonical(profile.Kind) is
                MediaServerKinds.Jellyfin or MediaServerKinds.Subsonic)
            .ToList();
        foreach (var job in jobs)
        {
            if (string.IsNullOrWhiteSpace(job.JellyfinServerUrl)
                || !string.IsNullOrWhiteSpace(job.MediaServerProfileId))
            {
                continue;
            }
            if (connections.Any(profile =>
                    string.Equals(MediaServerKinds.Canonical(profile.Kind),
                        MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase)
                    && UrlsEqual(profile.BaseUrl, job.JellyfinServerUrl)))
            {
                continue;
            }
            connections.Add(new MediaServerProfile
            {
                Id = "legacy:" + job.Id,
                Name = job.Name,
                Kind = MediaServerKinds.Jellyfin,
                BaseUrl = job.JellyfinServerUrl,
                ApiKey = job.JellyfinApiKey ?? "",
                UserId = job.JellyfinUserId,
            });
        }
        return connections;
    }

    private static Dictionary<string, ServerPathMap> BuildPathMaps(
        IReadOnlyList<MediaServerProfile> connections,
        IReadOnlyList<SyncRuleProfile> publishProfiles)
    {
        var result = new Dictionary<string, ServerPathMap>(StringComparer.Ordinal);
        foreach (var connection in connections)
        {
            var rules = new List<(string App, string Server)>();
            if (!string.IsNullOrWhiteSpace(connection.JellyfinLibraryPath)
                && !string.IsNullOrWhiteSpace(connection.JellyfinLibraryPathInServer))
            {
                rules.Add((connection.JellyfinLibraryPath!,
                    connection.JellyfinLibraryPathInServer!));
            }
            foreach (var profile in publishProfiles.Where(profile =>
                         string.Equals(profile.MediaServerProfileId, connection.Id,
                             StringComparison.Ordinal)))
            {
                foreach (var (app, server) in profile.PathRemapRules)
                {
                    if (!string.IsNullOrWhiteSpace(app)
                        && !string.IsNullOrWhiteSpace(server))
                    {
                        rules.Add((app, server));
                    }
                }
            }
            result[connection.Id] = new ServerPathMap(rules);
        }
        return result;
    }

    private static MediaServerProfile? FindConnection(
        string? profileId, SyncJobEntity job, string kind,
        IReadOnlyList<MediaServerProfile> connections)
    {
        if (!string.IsNullOrWhiteSpace(profileId))
        {
            return connections.FirstOrDefault(connection =>
                string.Equals(connection.Id, profileId, StringComparison.Ordinal));
        }
        if (!string.IsNullOrWhiteSpace(job.JellyfinServerUrl))
        {
            var byUrl = connections.FirstOrDefault(connection =>
                UrlsEqual(connection.BaseUrl, job.JellyfinServerUrl)
                && string.Equals(MediaServerKinds.Canonical(connection.Kind), kind,
                    StringComparison.OrdinalIgnoreCase));
            if (byUrl is not null) return byUrl;
        }
        return connections.FirstOrDefault(connection =>
            string.Equals(MediaServerKinds.Canonical(connection.Kind), kind,
                StringComparison.OrdinalIgnoreCase));
    }

    private static bool UrlsEqual(string? first, string? second)
        => !string.IsNullOrWhiteSpace(first)
           && !string.IsNullOrWhiteSpace(second)
           && string.Equals(first.TrimEnd('/'), second.TrimEnd('/'),
               StringComparison.OrdinalIgnoreCase);

    private Task SaveAsync(MelodyBridgeDbContext db, CancellationToken ct)
        => SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            _changes?.Bump();
            return true;
        }, ct: ct);

    /// <summary>Deduplicates server playlist items within a single poll pass
    /// so repeated items in Jellyfin/Subsonic do not trigger duplicate promotes or logs.</summary>
    private static List<MediaServerLibraryTrack> DeduplicateServerTracks(
        IReadOnlyList<MediaServerLibraryTrack> tracks)
    {
        if (tracks.Count <= 1) return tracks is List<MediaServerLibraryTrack> l ? l : tracks.ToList();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<MediaServerLibraryTrack>(tracks.Count);
        foreach (var track in tracks)
        {
            if (!string.IsNullOrWhiteSpace(track.ItemId) && !seenIds.Add(track.ItemId))
                continue;
            var key = $"{RecordingKey(track)}|{track.Path ?? ""}";
            if (!seenKeys.Add(key))
                continue;
            result.Add(track);
        }
        return result;
    }

    private static string RecordingKey(MediaServerLibraryTrack track)
        => MelodyIds.ForExternal(
            track.RecordingMbid, track.Isrc, track.Artist, track.Title, track.Duration);

    private static string RecordingKey(TrackEntity track)
        => MelodyIds.ForExternal(
            track.RecordingMbid, track.Isrc, track.Artist, track.Title,
            track.DurationMs is > 0
                ? TimeSpan.FromMilliseconds(track.DurationMs.Value)
                : null);

    private static bool RecordingMatches(TrackEntity local, MediaServerLibraryTrack external)
    {
        if (!string.IsNullOrWhiteSpace(local.MelodyId)
            && string.Equals(local.MelodyId,
                MelodyIds.ForExternal(
                    external.RecordingMbid, external.Isrc, external.Artist,
                    external.Title, external.Duration), StringComparison.Ordinal))
        {
            return true;
        }
        var localIsrc = MelodyIds.NormalizeIsrc(local.Isrc);
        var externalIsrc = MelodyIds.NormalizeIsrc(external.Isrc);
        if (localIsrc.Length > 0 && localIsrc == externalIsrc) return true;
        if (!string.IsNullOrWhiteSpace(local.RecordingMbid)
            && !string.IsNullOrWhiteSpace(external.RecordingMbid)
            && string.Equals(local.RecordingMbid, external.RecordingMbid,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return Normalize(local.Title) == Normalize(external.Title)
            && ArtistsMatch(local.Artist, external.Artist)
            && DurationsClose(local.DurationMs, external.Duration);
    }

    private static bool FileTagMatches(string? path, TrackEntity promoted)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        var melody = TaglibHelper.ReadMelodyId(path);
        if (!string.IsNullOrWhiteSpace(melody)
            && !string.IsNullOrWhiteSpace(promoted.MelodyId)
            && string.Equals(melody, promoted.MelodyId, StringComparison.Ordinal))
        {
            return true;
        }
        var isrc = MelodyIds.NormalizeIsrc(TaglibHelper.ReadExternalId(path, "ISRC"));
        var promotedIsrc = MelodyIds.NormalizeIsrc(promoted.Isrc);
        return isrc.Length > 0 && isrc == promotedIsrc;
    }

    private static bool RecordingMatches(TrackEntity first, TrackEntity second)
    {
        if (!string.IsNullOrWhiteSpace(first.MelodyId)
            && string.Equals(first.MelodyId, second.MelodyId, StringComparison.Ordinal))
        {
            return true;
        }
        var firstIsrc = MelodyIds.NormalizeIsrc(first.Isrc);
        var secondIsrc = MelodyIds.NormalizeIsrc(second.Isrc);
        if (firstIsrc.Length > 0 && firstIsrc == secondIsrc) return true;
        if (!string.IsNullOrWhiteSpace(first.RecordingMbid)
            && !string.IsNullOrWhiteSpace(second.RecordingMbid)
            && string.Equals(first.RecordingMbid, second.RecordingMbid,
                StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return Normalize(first.Title) == Normalize(second.Title)
            && ArtistsMatch(first.Artist, second.Artist)
            && DurationsClose(first.DurationMs,
                second.DurationMs is > 0
                    ? TimeSpan.FromMilliseconds(second.DurationMs.Value)
                    : null);
    }

    private static bool RowSatisfies(TrackEntity row, DownloadQuality requested)
    {
        if (row.DownloadStatus != "downloaded" || row.ReviewKind != null
            || string.IsNullOrWhiteSpace(row.CurrentPath) || !File.Exists(row.CurrentPath))
        {
            return false;
        }
        var format = row.MediaType;
        if (string.IsNullOrWhiteSpace(format))
            format = Path.GetExtension(row.CurrentPath).TrimStart('.').ToLowerInvariant();
        return DedupQuality.MeetsOrExceeds(format, row.Bitrate, requested);
    }

    private static bool DurationsClose(long? localMs, TimeSpan? external)
    {
        if (localMs is not > 0 || external is not { TotalMilliseconds: > 0 }) return true;
        return Math.Abs(localMs.Value - external.Value.TotalMilliseconds) <= 20000;
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        var lastSpace = false;
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            var mapped = ch switch
            {
                '\u2018' or '\u2019' or '\u2032' => '\'',
                '\u201C' or '\u201D' or '\u2033' => '"',
                '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2212' => '-',
                _ => char.ToLowerInvariant(ch),
            };
            if (char.IsWhiteSpace(mapped))
            {
                if (!lastSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            else
            {
                sb.Append(mapped);
                lastSpace = false;
            }
        }
        return sb.ToString().TrimEnd();
    }

    private static IReadOnlyList<string> ArtistKeys(string? artist)
    {
        var full = Normalize(artist);
        if (full.Length == 0) return new[] { string.Empty };
        var keys = new List<string> { full };
        void TryAdd(string? value)
        {
            var normalized = Normalize(value);
            if (normalized.Length > 0 && !keys.Contains(normalized, StringComparer.Ordinal))
                keys.Add(normalized);
        }

        TryAdd(SearchTerms.CleanArtist(artist ?? string.Empty));
        var normalizedSeparators = System.Text.RegularExpressions.Regex.Replace(
            full,
            @"\s+(?:feat\.?|ft\.?|featuring|with|x)\s+|&",
            ",",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var part in normalizedSeparators.Split(
                     new[] { ';', '/', ',' },
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            TryAdd(part);
        }
        return keys;
    }

    private static bool ArtistsMatch(string? first, string? second)
    {
        var firstKeys = ArtistKeys(first);
        var secondKeys = ArtistKeys(second);
        return firstKeys.Any(k => secondKeys.Contains(k, StringComparer.Ordinal));
    }

    private static string? NormalizeMbid(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    private static string TitleArtistKey(string artist, string title)
        => artist + "\u0000" + title;

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static string PathKey(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private sealed class PlaylistPollState
    {
        private readonly Dictionary<string, TrackEntity> _byExternal =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, TrackEntity> _byMelody =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, TrackEntity> _byIsrc =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, TrackEntity> _byMbid =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<TrackEntity>> _byTitleArtist =
            new(StringComparer.Ordinal);
        private readonly Dictionary<string, TrackEntity> _byPath;
        private readonly HashSet<string> _tombstoneKeys = new(StringComparer.Ordinal);
        private readonly HashSet<string> _tombstoneItems = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<int>> _sourceClaims;

        public PlaylistEntity Playlist { get; }
        public List<TrackEntity> Rows { get; }
        public int NextPosition => Rows.Count == 0
            ? 0
            : Rows.Max(track => track.Position ?? 0) + 1;

        public bool HasSourceClaim(string sourceId, int trackId)
            => _sourceClaims.TryGetValue(sourceId, out var set) && set.Contains(trackId);

        public void AddSourceClaim(string sourceId, int trackId)
        {
            if (!_sourceClaims.TryGetValue(sourceId, out var set))
            {
                set = new HashSet<int>();
                _sourceClaims[sourceId] = set;
            }
            set.Add(trackId);
        }

        public PlaylistPollState(
            PlaylistEntity playlist, List<TrackEntity> rows,
            IReadOnlyList<SyncTombstoneEntity> tombstones,
            Dictionary<string, HashSet<int>>? sourceClaims = null,
            Dictionary<int, List<string>>? managedPathsByTrack = null)
        {
            Playlist = playlist;
            Rows = rows;
            _sourceClaims = sourceClaims ?? new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            _byPath = new Dictionary<string, TrackEntity>(PathComparer);
            foreach (var row in rows)
            {
                Index(row);
                if (managedPathsByTrack is not null
                    && managedPathsByTrack.TryGetValue(row.Id, out var extraPaths))
                {
                    foreach (var p in extraPaths)
                    {
                        if (!string.IsNullOrWhiteSpace(p))
                            _byPath.TryAdd(PathKey(p), row);
                    }
                }
            }
            foreach (var tombstone in tombstones)
            {
                _tombstoneKeys.Add(tombstone.RecordingKey);
                if (!string.IsNullOrWhiteSpace(tombstone.ServerItemId))
                    _tombstoneItems.Add(tombstone.ServerItemId);
            }
        }

        public bool HasTombstone(string recordingKey, string? itemId)
            => _tombstoneKeys.Contains(recordingKey)
               || (!string.IsNullOrWhiteSpace(itemId) && _tombstoneItems.Contains(itemId));

        public void RemoveTombstone(string recordingKey, string? itemId)
        {
            _tombstoneKeys.Remove(recordingKey);
            if (!string.IsNullOrWhiteSpace(itemId)) _tombstoneItems.Remove(itemId);
        }

        public void AddTombstone(string recordingKey, string? itemId)
        {
            _tombstoneKeys.Add(recordingKey);
            if (!string.IsNullOrWhiteSpace(itemId)) _tombstoneItems.Add(itemId);
        }

        public TrackEntity? Find(
            MediaServerLibraryTrack external, string melodyId, string? appPath)
        {
            if (appPath is not null && _byPath.TryGetValue(PathKey(appPath), out var byPath))
                return byPath;
            if (!string.IsNullOrWhiteSpace(external.ItemId)
                && _byExternal.TryGetValue(external.ItemId, out var byItem))
            {
                return byItem;
            }
            if (_byMelody.TryGetValue(melodyId, out var byMelody)) return byMelody;
            var isrc = MelodyIds.NormalizeIsrc(external.Isrc);
            if (isrc.Length > 0 && _byIsrc.TryGetValue(isrc, out var byIsrc)) return byIsrc;
            var mbid = NormalizeMbid(external.RecordingMbid);
            if (mbid is not null && _byMbid.TryGetValue(mbid, out var byMbid)) return byMbid;
            var title = Normalize(external.Title);
            foreach (var artistKey in ArtistKeys(external.Artist))
            {
                var key = TitleArtistKey(artistKey, title);
                if (_byTitleArtist.TryGetValue(key, out var rows)
                    && rows.FirstOrDefault(row => DurationsClose(row.DurationMs, external.Duration)) is { } hit)
                {
                    return hit;
                }
            }
            return null;
        }

        public bool HasAttempted(
            MediaServerLibraryTrack external, string melodyId, string? appPath)
        {
            if (appPath is not null
                && _byPath.TryGetValue(PathKey(appPath), out var byPath)
                && byPath.AutoUpgradeAttempted)
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(external.ItemId)
                && _byExternal.TryGetValue(external.ItemId, out var byItem)
                && byItem.AutoUpgradeAttempted)
            {
                return true;
            }
            if (_byMelody.TryGetValue(melodyId, out var byMelody)
                && byMelody.AutoUpgradeAttempted)
            {
                return true;
            }
            var isrc = MelodyIds.NormalizeIsrc(external.Isrc);
            if (isrc.Length > 0 && _byIsrc.TryGetValue(isrc, out var byIsrc)
                && byIsrc.AutoUpgradeAttempted)
            {
                return true;
            }
            var mbid = NormalizeMbid(external.RecordingMbid);
            if (mbid is not null && _byMbid.TryGetValue(mbid, out var byMbid)
                && byMbid.AutoUpgradeAttempted)
            {
                return true;
            }
            var title = Normalize(external.Title);
            foreach (var artistKey in ArtistKeys(external.Artist))
            {
                var key = TitleArtistKey(artistKey, title);
                if (_byTitleArtist.TryGetValue(key, out var rows)
                    && rows.Any(row => row.AutoUpgradeAttempted
                        && DurationsClose(row.DurationMs, external.Duration)))
                {
                    return true;
                }
            }
            return false;
        }

        public void Add(TrackEntity row)
        {
            if (Rows.Any(track => track.Id == row.Id)) return;
            Rows.Add(row);
            Index(row);
        }

        public void Refresh(TrackEntity row)
        {
            var current = Rows.FirstOrDefault(track => track.Id == row.Id);
            if (current is null)
            {
                Add(row);
                return;
            }
            Unindex(current);
            current.PlaylistEntityId = row.PlaylistEntityId;
            current.MelodyId = row.MelodyId;
            current.ExternalId = row.ExternalId;
            current.Title = row.Title;
            current.Artist = row.Artist;
            current.Album = row.Album;
            current.Isrc = row.Isrc;
            current.RecordingMbid = row.RecordingMbid;
            current.DurationMs = row.DurationMs;
            current.CurrentPath = row.CurrentPath;
            current.ArchivePath = row.ArchivePath;
            current.DownloadStatus = row.DownloadStatus;
            current.MediaType = row.MediaType;
            current.Bitrate = row.Bitrate;
            current.ReviewKind = row.ReviewKind;
            current.Origin = row.Origin;
            current.PinnedLocal = row.PinnedLocal;
            current.IsLiked = row.IsLiked;
            current.AutoUpgradeAttempted = row.AutoUpgradeAttempted;
            current.AddedAt = row.AddedAt;
            current.LastSeenAt = row.LastSeenAt;
            Index(current);
        }

        public void Remove(TrackEntity row)
        {
            var current = Rows.FirstOrDefault(track => track.Id == row.Id);
            if (current is null) return;
            Unindex(current);
            Rows.Remove(current);
        }

        private void Index(TrackEntity row)
        {
            if (!string.IsNullOrWhiteSpace(row.ExternalId))
                _byExternal.TryAdd(row.ExternalId, row);
            if (!string.IsNullOrWhiteSpace(row.MelodyId))
                _byMelody.TryAdd(row.MelodyId, row);
            var isrc = MelodyIds.NormalizeIsrc(row.Isrc);
            if (isrc.Length > 0) _byIsrc.TryAdd(isrc, row);
            var mbid = NormalizeMbid(row.RecordingMbid);
            if (mbid is not null) _byMbid.TryAdd(mbid, row);
            var title = Normalize(row.Title);
            foreach (var artistKey in ArtistKeys(row.Artist))
            {
                var key = TitleArtistKey(artistKey, title);
                if (!_byTitleArtist.TryGetValue(key, out var rows))
                {
                    rows = new List<TrackEntity>();
                    _byTitleArtist[key] = rows;
                }
                if (!rows.Contains(row)) rows.Add(row);
            }
            if (row.CurrentPath is { Length: > 0 } path)
                _byPath.TryAdd(PathKey(path), row);
            if (row.ArchivePath is { Length: > 0 } archivePath)
                _byPath.TryAdd(PathKey(archivePath), row);
        }

        private void Unindex(TrackEntity row)
        {
            if (row.ExternalId is not null
                && _byExternal.TryGetValue(row.ExternalId, out var byItem)
                && ReferenceEquals(byItem, row))
            {
                _byExternal.Remove(row.ExternalId);
            }
            if (row.MelodyId is not null
                && _byMelody.TryGetValue(row.MelodyId, out var byMelody)
                && ReferenceEquals(byMelody, row))
            {
                _byMelody.Remove(row.MelodyId);
            }
            var isrc = MelodyIds.NormalizeIsrc(row.Isrc);
            if (isrc.Length > 0 && _byIsrc.TryGetValue(isrc, out var byIsrc)
                && ReferenceEquals(byIsrc, row))
            {
                _byIsrc.Remove(isrc);
            }
            var mbid = NormalizeMbid(row.RecordingMbid);
            if (mbid is not null && _byMbid.TryGetValue(mbid, out var byMbid)
                && ReferenceEquals(byMbid, row))
            {
                _byMbid.Remove(mbid);
            }
            var title = Normalize(row.Title);
            foreach (var artistKey in ArtistKeys(row.Artist))
            {
                var key = TitleArtistKey(artistKey, title);
                if (_byTitleArtist.TryGetValue(key, out var rows))
                {
                    rows.Remove(row);
                    if (rows.Count == 0) _byTitleArtist.Remove(key);
                }
            }
            if (row.CurrentPath is { Length: > 0 } path
                && _byPath.TryGetValue(PathKey(path), out var byPath)
                && ReferenceEquals(byPath, row))
            {
                _byPath.Remove(PathKey(path));
            }
            if (row.ArchivePath is { Length: > 0 } archivePath
                && _byPath.TryGetValue(PathKey(archivePath), out var byArchive)
                && ReferenceEquals(byArchive, row))
            {
                _byPath.Remove(PathKey(archivePath));
            }
        }
    }

    private sealed class LocalLibraryIndex
    {
        public Dictionary<string, List<TrackEntity>> ByMelody { get; }
        public Dictionary<string, List<TrackEntity>> ByIsrc { get; }
        public Dictionary<string, List<TrackEntity>> ByMbid { get; }
        public Dictionary<string, List<TrackEntity>> ByTitleArtist { get; }
        public Dictionary<string, List<TrackEntity>> ByPath { get; }
        public List<string> ArchiveRoots { get; }
        public IReadOnlyDictionary<string, string> PrimaryFolders { get; }

        public LocalLibraryIndex(
            Dictionary<string, List<TrackEntity>> byMelody,
            Dictionary<string, List<TrackEntity>> byIsrc,
            Dictionary<string, List<TrackEntity>> byMbid,
            Dictionary<string, List<TrackEntity>> byTitleArtist,
            Dictionary<string, List<TrackEntity>> byPath,
            List<string> archiveRoots,
            IReadOnlyDictionary<string, string> primaryFolders)
        {
            ByMelody = byMelody;
            ByIsrc = byIsrc;
            ByMbid = byMbid;
            ByTitleArtist = byTitleArtist;
            ByPath = byPath;
            ArchiveRoots = archiveRoots;
            PrimaryFolders = primaryFolders;
        }
    }

    private sealed class ServerPathMap
    {
        public static ServerPathMap Empty { get; } = new(new List<(string App, string Server)>());

        private readonly List<(string App, string Server)> _rules;

        public ServerPathMap(List<(string App, string Server)> rules)
        {
            _rules = rules
                .Where(rule => !string.IsNullOrWhiteSpace(rule.App)
                    && !string.IsNullOrWhiteSpace(rule.Server))
                .OrderByDescending(rule => rule.Server.Length)
                .ToList();
        }

        public string? ToApp(string? serverPath)
            => Convert(serverPath, fromApp: false);

        public string? ToServer(string? appPath)
            => Convert(appPath, fromApp: true);

        public IReadOnlyDictionary<string, string> ToRemap()
        {
            // Two publish profiles may map the same app path. Last wins,
            // so a repeated rule can never throw and abort a favorite move.
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rule in _rules) map[rule.App] = rule.Server;
            return map;
        }

        private string? Convert(string? path, bool fromApp)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            foreach (var rule in _rules)
            {
                var source = fromApp ? rule.App : rule.Server;
                var destination = fromApp ? rule.Server : rule.App;
                if (!PlaylistRules.PathEquals(path, source)
                    && !PlaylistRules.PathIsUnder(path, new[] { source }))
                {
                    continue;
                }
                if (PlaylistRules.PathEquals(path, source)) return destination;
                var relative = Path.GetRelativePath(source, path);
                return Path.Combine(destination, relative);
            }
            return path;
        }
    }
}
