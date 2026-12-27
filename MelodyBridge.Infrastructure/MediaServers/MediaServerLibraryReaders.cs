using System.Collections.Concurrent;
using System.Text.Json;
using MelodyBridge.Core;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.MediaServers;

/// <summary>
/// Reads Jellyfin favorites and playlists for the 2-way sync, and asks
/// Jellyfin to rescan a library after a managed hard link changes.
/// Every list read reports whether it completed, so a failed page never
/// makes the poller remove local rows.
/// </summary>
public sealed class JellyfinLibraryReader : IMediaServerLibraryReader
{
    private const int PageSize = 500;

    private readonly HttpClient _http;
    private readonly ILogger<JellyfinLibraryReader> _logger;

    public JellyfinLibraryReader(HttpClient http, ILogger<JellyfinLibraryReader> logger)
    {
        _http = http;
        _logger = logger;
    }

    public string Kind => MediaServerKinds.Jellyfin;

    /// <summary>Delay between scan-resolution polls. Tests shorten it.</summary>
    public static TimeSpan WaitPollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Minimum interval between Library/Refresh requests per Jellyfin server.</summary>
    public static TimeSpan ScanCooldown { get; set; } = TimeSpan.FromSeconds(90);

    private static readonly ConcurrentDictionary<string, DateTime> LastScanTriggered =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, byte> DeferredScans =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, (string UserId, DateTime CachedAtUtc)> UserIdCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, (Dictionary<string, PlaylistMeta> ByName, DateTime CachedAtUtc)> PlaylistCatalogCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, (string Signature, DateTime LastFullReadUtc)> PlaylistSignatureCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, (string Signature, DateTime LastFullReadUtc)> FavoritesSignatureCache =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record MusicLibraryInfo(string? ItemId, List<string> Locations);

    private static readonly ConcurrentDictionary<string, (MusicLibraryInfo Info, DateTime CachedAtUtc)> MusicLibraryCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, int> DeferredScanAttempts =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, DateTime> ErrorLogLastUtc =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record PlaylistMeta(string Id, string Name, string? Etag, int? ChildCount, string? DateLastMediaAdded)
    {
        public string Signature => $"{Etag ?? ""}|{ChildCount?.ToString() ?? ""}|{DateLastMediaAdded ?? ""}";
    }

    private static readonly TimeSpan UserIdCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan MusicLibraryCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PlaylistCatalogTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FullPlaylistRefreshInterval = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan ErrorLogCooldown = TimeSpan.FromSeconds(60);

    private static readonly object CooldownLock = new();
    private static CancellationTokenSource _cooldownCts = new();

    /// <summary>Returns true while the per-server Library/Refresh cooldown is active.</summary>
    public static bool IsScanCooldownActive(MediaServerConnection connection)
    {
        var cooldown = ScanCooldown;
        if (cooldown <= TimeSpan.Zero) return false;
        var serverKey = NormalizePath(connection.BaseUrl);
        lock (CooldownLock)
        {
            return LastScanTriggered.TryGetValue(serverKey, out var last)
                   && DateTime.UtcNow - last < cooldown;
        }
    }

    /// <summary>Clears recorded scan cooldown timestamps and cancels pending deferred scans.</summary>
    public static void ResetScanCooldown()
    {
        CancellationTokenSource oldCts;
        lock (CooldownLock)
        {
            oldCts = _cooldownCts;
            _cooldownCts = new CancellationTokenSource();
        }
        try { oldCts.Cancel(); } catch { }
        oldCts.Dispose();
        LastScanTriggered.Clear();
        DeferredScans.Clear();
        DeferredScanAttempts.Clear();
        UserIdCache.Clear();
        MusicLibraryCache.Clear();
        PlaylistCatalogCache.Clear();
        PlaylistSignatureCache.Clear();
        FavoritesSignatureCache.Clear();
        ErrorLogLastUtc.Clear();
    }

    public async Task<IReadOnlyList<MediaServerLibraryTrack>> GetFavoriteTracksAsync(
        MediaServerConnection connection, CancellationToken ct = default)
        => (await ReadFavoritesAsync(connection, ct)).Tracks;

    public async Task<MediaServerLibraryRead> ReadFavoritesAsync(
        MediaServerConnection connection, CancellationToken ct = default)
        => await ReadFavoritesAsync(connection, skipIfUnchanged: false, ct);

    public async Task<MediaServerLibraryRead> ReadFavoritesAsync(
        MediaServerConnection connection, bool skipIfUnchanged, CancellationToken ct = default)
    {
        var user = await ResolveUserIdAsync(connection, ct);
        if (user is null) return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), false);

        var sigKey = $"{NormalizePath(connection.BaseUrl)}\u0000{user}";
        string? signature = null;
        if (skipIfUnchanged)
        {
            var probe = await GetJsonAsync(connection,
                $"Users/{Uri.EscapeDataString(user)}/Items?Filters=IsFavorite&Recursive=true&IncludeItemTypes=Audio&EnableImages=false&EnableUserData=false&Fields=Etag&SortBy=DateCreated&SortOrder=Descending&StartIndex=0&Limit=1",
                ct);
            if (probe is { } probeRoot)
            {
                var total = Number(probeRoot, "TotalRecordCount") ?? -1;
                string topId = "";
                string topEtag = "";
                if (probeRoot.TryGetProperty("Items", out var pItems)
                    && pItems.ValueKind == JsonValueKind.Array
                    && pItems.GetArrayLength() > 0)
                {
                    topId = Text(pItems[0], "Id") ?? "";
                    topEtag = Text(pItems[0], "Etag") ?? "";
                }
                signature = $"{total}|{topId}|{topEtag}";
                if (FavoritesSignatureCache.TryGetValue(sigKey, out var cachedFav)
                    && string.Equals(cachedFav.Signature, signature, StringComparison.Ordinal)
                    && DateTime.UtcNow - cachedFav.LastFullReadUtc < FullPlaylistRefreshInterval)
                {
                    return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), Complete: false);
                }
            }
        }

        var read = await ReadItemsResultAsync(connection,
            $"Users/{Uri.EscapeDataString(user)}/Items?Filters=IsFavorite&Recursive=true&IncludeItemTypes=Audio&EnableImages=false&EnableUserData=false&Fields=Path,ProviderIds,Artist,Artists,Album,RunTimeTicks",
            ct);
        if (read.Complete && signature is not null)
            FavoritesSignatureCache[sigKey] = (signature, DateTime.UtcNow);
        return read;
    }

    public async Task<IReadOnlyList<MediaServerLibraryTrack>> GetPlaylistTracksAsync(
        MediaServerConnection connection, string playlistName, CancellationToken ct = default)
        => (await ReadPlaylistAsync(connection, playlistName, ct)).Tracks;

    public async Task<MediaServerLibraryRead> ReadPlaylistAsync(
        MediaServerConnection connection, string playlistName, CancellationToken ct = default)
        => await ReadPlaylistAsync(connection, playlistName, skipIfUnchanged: false, ct);

    public async Task<MediaServerLibraryRead> ReadPlaylistAsync(
        MediaServerConnection connection, string playlistName, bool skipIfUnchanged, CancellationToken ct = default)
    {
        var user = await ResolveUserIdAsync(connection, ct);
        if (user is null) return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), false);

        var catalog = await LoadPlaylistCatalogAsync(connection, user, ct);
        if (catalog is null)
            return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), false);

        if (!catalog.TryGetValue(playlistName.Trim(), out var meta))
        {
            // A job may never have run, so the playlist does not exist yet.
            // That is not proof that every local row was removed.
            return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), false);
        }

        var sigKey = $"{NormalizePath(connection.BaseUrl)}\u0000{meta.Id}";
        if (skipIfUnchanged
            && !string.IsNullOrEmpty(meta.Etag)
            && PlaylistSignatureCache.TryGetValue(sigKey, out var cachedSig)
            && string.Equals(cachedSig.Signature, meta.Signature, StringComparison.Ordinal)
            && DateTime.UtcNow - cachedSig.LastFullReadUtc < FullPlaylistRefreshInterval)
        {
            return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), Complete: false);
        }

        var read = await ReadItemsResultAsync(connection,
            $"Playlists/{Uri.EscapeDataString(meta.Id)}/Items?userId={Uri.EscapeDataString(user)}&EnableImages=false&EnableUserData=false&Fields=Path,ProviderIds,Artist,Artists,Album,RunTimeTicks",
            ct);
        if (read.Complete)
        {
            PlaylistSignatureCache[sigKey] = (meta.Signature, DateTime.UtcNow);
        }
        return read;
    }

    private async Task<Dictionary<string, PlaylistMeta>?> LoadPlaylistCatalogAsync(
        MediaServerConnection connection, string user, CancellationToken ct)
    {
        var key = $"{NormalizePath(connection.BaseUrl)}\u0000{connection.ApiKey}\u0000{user}";
        if (PlaylistCatalogCache.TryGetValue(key, out var cached)
            && DateTime.UtcNow - cached.CachedAtUtc < PlaylistCatalogTtl)
        {
            return cached.ByName;
        }

        // Jellyfin 12 removed GET /Playlists. A playlist is a normal item
        // type, so the item query is the supported list route there and on
        // older servers.
        var playlists = await GetJsonAsync(connection,
            $"Items?Recursive=true&IncludeItemTypes=Playlist"
            + $"&UserId={Uri.EscapeDataString(user)}&EnableImages=false&EnableUserData=false"
            + "&Fields=Etag,DateLastMediaAdded,ChildCount"
            + "&StartIndex=0&Limit=1000", ct);
        if (playlists is not { } root) return null;
        if (!root.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;

        var map = new Dictionary<string, PlaylistMeta>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.EnumerateArray())
        {
            var name = Text(item, "Name")?.Trim();
            var id = Text(item, "Id");
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(id)) continue;
            var etag = Text(item, "Etag");
            var childCount = Number(item, "ChildCount") is { } c ? (int)c : (int?)null;
            var lastAdded = Text(item, "DateLastMediaAdded");
            map.TryAdd(name, new PlaylistMeta(id, name, etag, childCount, lastAdded));
        }

        PlaylistCatalogCache[key] = (map, DateTime.UtcNow);
        return map;
    }

    public async Task<bool> WaitForPathAsync(
        MediaServerConnection connection, string path, TimeSpan timeout,
        CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await FindItemIdByPathAsync(connection, path, ct) is { Length: > 0 })
                return true;

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) return false;
            var delay = WaitPollInterval < remaining ? WaitPollInterval : remaining;
            if (delay <= TimeSpan.Zero) return false;
            await Task.Delay(delay, ct);
        }
    }

    /// <summary>
    /// Finds the item a file path belongs to. Items/ByPath is dead on
    /// Jellyfin 12 (HTTP 400), so this walks the audio library the same
    /// way the sync reader does and compares the path each page reports.
    /// </summary>
    private async Task<string?> FindItemIdByPathAsync(
        MediaServerConnection connection, string path, CancellationToken ct)
    {
        var user = await ResolveUserIdAsync(connection, ct);
        var wanted = NormalizePath(path);

        // Fast targeted search before walking the entire audio library.
        var stem = Path.GetFileNameWithoutExtension(wanted);
        if (!string.IsNullOrWhiteSpace(stem))
        {
            var term = stem.Contains(" - ", StringComparison.Ordinal)
                ? stem[(stem.LastIndexOf(" - ", StringComparison.Ordinal) + 3)..].Trim()
                : stem.Trim();
            if (term.Length >= 2)
            {
                var searchRel = $"Items?Recursive=true&IncludeItemTypes=Audio&Fields=Path&SearchTerm={Uri.EscapeDataString(term)}&Limit=50";
                if (!string.IsNullOrWhiteSpace(user))
                    searchRel += $"&UserId={Uri.EscapeDataString(user)}";
                var searchJson = await GetJsonAsync(connection, searchRel, ct);
                if (searchJson is { } searchRoot
                    && searchRoot.TryGetProperty("Items", out var searchItems)
                    && searchItems.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in searchItems.EnumerateArray())
                    {
                        if (Text(item, "Path") is { Length: > 0 } candidate
                            && string.Equals(NormalizePath(candidate), wanted, StringComparison.Ordinal)
                            && Text(item, "Id") is { Length: > 0 } id)
                        {
                            return id;
                        }
                    }
                }
            }
        }

        const int pageSize = 500;
        var start = 0;
        while (true)
        {
            var relative = "Items?Recursive=true&IncludeItemTypes=Audio&Fields=Path";
            if (!string.IsNullOrWhiteSpace(user))
                relative += $"&UserId={Uri.EscapeDataString(user)}";
            var json = await GetJsonAsync(connection,
                $"{relative}&StartIndex={start}&Limit={pageSize}", ct);
            if (json is not { } root
                || !root.TryGetProperty("Items", out var items)
                || items.ValueKind != JsonValueKind.Array)
            {
                return null;
            }
            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                if (Text(item, "Path") is { Length: > 0 } candidate
                    && string.Equals(NormalizePath(candidate), wanted, StringComparison.Ordinal)
                    && Text(item, "Id") is { Length: > 0 } id)
                {
                    return id;
                }
            }
            if (count < pageSize) return null;
            start += count;
        }
    }

    private static string NormalizePath(string path) =>
        path.Trim().Replace('\\', '/').TrimEnd('/');

    public async Task<bool> TriggerScanAsync(
        MediaServerConnection connection, CancellationToken ct = default)
    {
        var serverKey = NormalizePath(connection.BaseUrl);
        var cooldown = ScanCooldown;
        DateTime? previousStamp = null;
        var reservedSlot = false;
        if (cooldown > TimeSpan.Zero)
        {
            lock (CooldownLock)
            {
                if (LastScanTriggered.TryGetValue(serverKey, out var last))
                {
                    previousStamp = last;
                    var elapsed = DateTime.UtcNow - last;
                    if (elapsed < cooldown)
                    {
                        var remaining = cooldown - elapsed;
                        ScheduleDeferredScan(serverKey, connection, remaining);
                        _logger.LogDebug(
                            "Skipping immediate Jellyfin library scan for {BaseUrl}: cooldown active (deferred in {Seconds:0.0}s)",
                            connection.BaseUrl, remaining.TotalSeconds);
                        return true;
                    }
                }
                // Claim the scan slot inside CooldownLock so concurrent
                // callers do not both race past cooldown into Library/Refresh.
                LastScanTriggered[serverKey] = DateTime.UtcNow;
                reservedSlot = true;
            }
        }

        if (await IsLibraryScanRunningAsync(connection, ct))
        {
            if (reservedSlot)
            {
                lock (CooldownLock)
                {
                    if (previousStamp.HasValue) LastScanTriggered[serverKey] = previousStamp.Value;
                    else LastScanTriggered.TryRemove(serverKey, out _);
                }
            }
            ScheduleDeferredScan(serverKey, connection, TimeSpan.FromSeconds(25));
            _logger.LogDebug(
                "Jellyfin library scan already running for {BaseUrl}; scheduled follow-up scan",
                connection.BaseUrl);
            return true;
        }

        var refreshed = await PostLibraryRefreshAsync(serverKey, connection, ct);
        if (!refreshed && reservedSlot)
        {
            lock (CooldownLock)
            {
                if (previousStamp.HasValue) LastScanTriggered[serverKey] = previousStamp.Value;
                else LastScanTriggered.TryRemove(serverKey, out _);
            }
        }
        return refreshed;
    }

    /// <summary>
    /// Triggers a targeted Jellyfin refresh via POST /Library/Media/Updated for
    /// paths inside a verified Music library root, avoiding full server scans
    /// across movies/series. Falls back to Music-only refresh or full scan.
    /// </summary>
    public async Task<bool> TriggerPathRefreshAsync(
        MediaServerConnection connection,
        IReadOnlyList<string> jellyfinPaths,
        CancellationToken ct = default)
    {
        var info = await LoadMusicLibraryInfoAsync(connection, ct);
        var validUpdates = new List<object>();
        if (info is not null && info.Locations.Count > 0 && jellyfinPaths.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in jellyfinPaths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var normalized = NormalizePath(raw);
                var inMusicRoot = info.Locations.Any(loc =>
                    string.Equals(normalized, loc, StringComparison.OrdinalIgnoreCase)
                    || normalized.StartsWith(loc + "/", StringComparison.OrdinalIgnoreCase));
                if (!inMusicRoot) continue;
                if (seen.Add(normalized))
                {
                    validUpdates.Add(new { Path = normalized, UpdateType = "Created" });
                    if (validUpdates.Count >= 50) break;
                }
            }
        }

        if (validUpdates.Count > 0)
        {
            try
            {
                var payload = JsonSerializer.Serialize(new { Updates = validUpdates });
                using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
                using var request = Request(connection, "Library/Media/Updated", HttpMethod.Post);
                request.Content = content;
                using var response = await _http.SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                {
                    _logger.LogDebug(
                        "Requested targeted Jellyfin media update for {Count} path(s) on {BaseUrl}",
                        validUpdates.Count, connection.BaseUrl);
                    return true;
                }
                _logger.LogDebug(
                    "Targeted Jellyfin media update refused with HTTP {Status}; falling back to library refresh",
                    (int)response.StatusCode);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Targeted Jellyfin media update failed; falling back to library refresh");
            }
        }

        return await TriggerScanAsync(connection, ct);
    }

    private void ScheduleDeferredScan(
        string serverKey, MediaServerConnection connection, TimeSpan delay)
    {
        if (!DeferredScans.TryAdd(serverKey, 0))
            return;

        CancellationToken resetToken;
        lock (CooldownLock)
        {
            resetToken = _cooldownCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, resetToken);
                DeferredScans.TryRemove(serverKey, out _);
                if (resetToken.IsCancellationRequested)
                    return;
                if (await IsLibraryScanRunningAsync(connection, resetToken))
                {
                    var attempts = DeferredScanAttempts.AddOrUpdate(serverKey, 1, (_, c) => c + 1);
                    if (attempts <= 3)
                    {
                        ScheduleDeferredScan(serverKey, connection, TimeSpan.FromSeconds(25));
                    }
                    else
                    {
                        DeferredScanAttempts.TryRemove(serverKey, out _);
                    }
                    return;
                }
                DeferredScanAttempts.TryRemove(serverKey, out _);
                await PostLibraryRefreshAsync(serverKey, connection, resetToken);
            }
            catch (OperationCanceledException)
            {
                // Cooldown state reset or server shutting down.
            }
            catch (ObjectDisposedException)
            {
                // HttpClient disposed after test scope ended.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Deferred Jellyfin library scan for {BaseUrl} failed", connection.BaseUrl);
            }
            finally
            {
                DeferredScans.TryRemove(serverKey, out _);
            }
        });
    }

    private async Task<bool> PostLibraryRefreshAsync(
        string serverKey, MediaServerConnection connection, CancellationToken ct)
    {
        try
        {
            var info = await LoadMusicLibraryInfoAsync(connection, ct);
            var route = !string.IsNullOrWhiteSpace(info?.ItemId)
                ? $"Items/{Uri.EscapeDataString(info.ItemId)}/Refresh?Recursive=true&MetadataRefreshMode=Default&ImageRefreshMode=Default"
                : "Library/Refresh";
            using var request = Request(connection, route, HttpMethod.Post);
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "Jellyfin library scan ({Route}) was refused with HTTP {Status}", route, (int)response.StatusCode);
                return false;
            }
            lock (CooldownLock)
                LastScanTriggered[serverKey] = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Jellyfin library scan could not be requested");
            return false;
        }
    }

    private async Task<MusicLibraryInfo?> LoadMusicLibraryInfoAsync(
        MediaServerConnection connection, CancellationToken ct)
    {
        var cacheKey = $"{NormalizePath(connection.BaseUrl)}\u0000{connection.ApiKey}";
        if (MusicLibraryCache.TryGetValue(cacheKey, out var cached)
            && DateTime.UtcNow - cached.CachedAtUtc < MusicLibraryCacheTtl)
        {
            return cached.Info;
        }

        try
        {
            var json = await GetJsonAsync(connection, "Library/VirtualFolders", ct);
            if (json is not { } root || root.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            string? musicItemId = null;
            var locations = new List<string>();
            foreach (var vf in root.EnumerateArray())
            {
                var collectionType = Text(vf, "CollectionType");
                if (!string.Equals(collectionType, "music", StringComparison.OrdinalIgnoreCase))
                    continue;
                musicItemId ??= Text(vf, "ItemId");
                if (vf.TryGetProperty("Locations", out var locs) && locs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var loc in locs.EnumerateArray())
                    {
                        if (loc.ValueKind == JsonValueKind.String
                            && loc.GetString() is { Length: > 0 } path)
                        {
                            locations.Add(NormalizePath(path));
                        }
                    }
                }
            }

            var info = new MusicLibraryInfo(musicItemId, locations.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            MusicLibraryCache[cacheKey] = (info, DateTime.UtcNow);
            return info;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read Jellyfin VirtualFolders for targeted refresh");
            return null;
        }
    }

    private async Task<bool> IsLibraryScanRunningAsync(
        MediaServerConnection connection, CancellationToken ct)
    {
        try
        {
            using var request = Request(connection, "ScheduledTasks", HttpMethod.Get);
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return false;
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return false;
            foreach (var task in document.RootElement.EnumerateArray())
            {
                var key = Text(task, "Key");
                if (!string.Equals(key, "RefreshLibrary", StringComparison.OrdinalIgnoreCase))
                    continue;
                var state = Text(task, "State");
                if (string.Equals(state, "Running", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(state, "Cancelling", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task<string?> ResolveUserIdAsync(
        MediaServerConnection connection, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(connection.UserId)) return connection.UserId;
        var cacheKey = $"{NormalizePath(connection.BaseUrl)}\u0000{connection.ApiKey}";
        if (UserIdCache.TryGetValue(cacheKey, out var cached)
            && DateTime.UtcNow - cached.CachedAtUtc < UserIdCacheTtl)
        {
            return cached.UserId;
        }
        var users = await GetJsonAsync(connection, "Users", ct);
        if (users is not { } root || root.ValueKind != JsonValueKind.Array) return null;
        foreach (var user in root.EnumerateArray())
        {
            // Jellyfin can list a synthetic system account. Favorites are
            // read for a real user, never for that one.
            if (string.Equals(Text(user, "Name"), "system", StringComparison.OrdinalIgnoreCase))
                continue;
            if (user.TryGetProperty("Disabled", out var disabled)
                && disabled.ValueKind == JsonValueKind.True)
            {
                continue;
            }
            if (Text(user, "Id") is { Length: > 0 } id)
            {
                UserIdCache[cacheKey] = (id, DateTime.UtcNow);
                return id;
            }
        }
        return null;
    }

    private async Task<MediaServerLibraryRead> ReadItemsResultAsync(
        MediaServerConnection connection, string relative, CancellationToken ct)
    {
        var result = new List<MediaServerLibraryTrack>();
        var start = 0;
        while (true)
        {
            var page = await ReadItemsPageAsync(connection, relative, start, PageSize, ct);
            if (page is not { } value)
                return new MediaServerLibraryRead(result, false);
            result.AddRange(value.Items);
            start += value.Items.Count;
            if (value.Total is { } total)
            {
                if (start >= total) break;
                if (value.Items.Count == 0)
                    return new MediaServerLibraryRead(result, false);
                continue;
            }
            if (value.Items.Count < PageSize) break;
        }
        return new MediaServerLibraryRead(result, true);
    }

    private async Task<(List<MediaServerLibraryTrack> Items, int? Total)?> ReadItemsPageAsync(
        MediaServerConnection connection, string relative, int start, int limit,
        CancellationToken ct)
    {
        var separator = relative.Contains('?') ? '&' : '?';
        var json = await GetJsonAsync(connection,
            $"{relative}{separator}StartIndex={start}&Limit={limit}&EnableTotalRecordCount=true", ct);
        if (json is not { } root) return null;
        if (!root.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Array)
            return null;

        var result = new List<MediaServerLibraryTrack>();
        foreach (var item in items.EnumerateArray())
        {
            var id = Text(item, "Id");
            if (id is null) continue;
            var durationTicks = Number(item, "RunTimeTicks");
            result.Add(new MediaServerLibraryTrack(
                id,
                Text(item, "Name"),
                FirstArtist(item),
                Text(item, "Album"),
                durationTicks is > 0 ? TimeSpan.FromTicks((long)durationTicks.Value) : null,
                Text(item, "Path"),
                ProviderId(item, "Isrc", "ISRC"),
                ProviderId(item, "MusicBrainzTrack", "MusicBrainzRecording"),
                IsFavorite: true));
        }
        var total = Number(root, "TotalRecordCount");
        return (result, total is > 0 ? (int)total.Value : null);
    }

    private async Task<JsonElement?> GetJsonAsync(
        MediaServerConnection connection, string relative, CancellationToken ct)
    {
        try
        {
            using var request = Request(connection, relative, HttpMethod.Get);
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var logKey = $"{NormalizePath(connection.BaseUrl)}|{status}";
                var shouldLog = true;
                var now = DateTime.UtcNow;
                if (ErrorLogLastUtc.TryGetValue(logKey, out var last) && now - last < ErrorLogCooldown)
                    shouldLog = false;
                else
                    ErrorLogLastUtc[logKey] = now;
                if (shouldLog)
                {
                    _logger.LogWarning(
                        "Jellyfin read {Path} failed with HTTP {Status} (repeated errors suppressed for 60s)",
                        relative, status);
                }
                return null;
            }
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return document.RootElement.Clone();
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Jellyfin read {Path} failed", relative);
            return null;
        }
    }

    private static HttpRequestMessage Request(
        MediaServerConnection connection, string relative, HttpMethod method)
    {
        var request = new HttpRequestMessage(method,
            connection.BaseUrl.TrimEnd('/') + "/" + relative.TrimStart('/'));
        if (!string.IsNullOrWhiteSpace(connection.ApiKey))
        {
            request.Headers.TryAddWithoutValidation(
                "Authorization", $"MediaBrowser Token=\"{connection.ApiKey}\"");
        }
        return request;
    }

    private static string? Text(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }
        return null;
    }

    private static double? Number(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetDouble(out var value)) return value;
            if (property.Value.ValueKind == JsonValueKind.String
                && double.TryParse(property.Value.GetString(), out var parsed)) return parsed;
        }
        return null;
    }

    private static string? FirstArtist(JsonElement item)
    {
        foreach (var property in item.EnumerateObject())
        {
            if (!string.Equals(property.Name, "Artists", StringComparison.OrdinalIgnoreCase)
                || property.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var artist in property.Value.EnumerateArray())
                if (artist.ValueKind == JsonValueKind.String) return artist.GetString();
        }
        return Text(item, "Artist") ?? Text(item, "AlbumArtist");
    }

    private static string? ProviderId(JsonElement item, params string[] names)
    {
        foreach (var property in item.EnumerateObject())
        {
            if (!string.Equals(property.Name, "ProviderIds", StringComparison.OrdinalIgnoreCase)
                || property.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            foreach (var provider in property.Value.EnumerateObject())
            {
                if (names.Any(name => string.Equals(provider.Name, name, StringComparison.OrdinalIgnoreCase))
                    && provider.Value.ValueKind == JsonValueKind.String)
                {
                    return provider.Value.GetString();
                }
            }
        }
        return null;
    }
}

/// <summary>
/// Reads starred songs and playlists from any Subsonic/OpenSubsonic server
/// (Navidrome included) and asks it to start a library scan.
/// </summary>
public sealed class SubsonicLibraryReader : IMediaServerLibraryReader
{
    private const string ClientName = "melodybridge";
    private const string ApiVersion = "1.16.1";

    private readonly HttpClient _http;
    private readonly ILogger<SubsonicLibraryReader> _logger;

    public SubsonicLibraryReader(HttpClient http, ILogger<SubsonicLibraryReader> logger)
    {
        _http = http;
        _logger = logger;
    }

    public string Kind => MediaServerKinds.Subsonic;

    public async Task<IReadOnlyList<MediaServerLibraryTrack>> GetFavoriteTracksAsync(
        MediaServerConnection connection, CancellationToken ct = default)
        => (await ReadFavoritesAsync(connection, ct)).Tracks;

    public async Task<MediaServerLibraryRead> ReadFavoritesAsync(
        MediaServerConnection connection, CancellationToken ct = default)
    {
        var root = await GetJsonAsync(connection, "getStarred2", ct);
        if (root is not { } value)
            return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), false);
        if (!value.TryGetProperty("starred2", out var starred)
            || !starred.TryGetProperty("song", out var songs)
            || songs.ValueKind != JsonValueKind.Array)
        {
            return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), true);
        }
        return new MediaServerLibraryRead(ReadSongs(songs, isFavorite: true), true);
    }

    public async Task<IReadOnlyList<MediaServerLibraryTrack>> GetPlaylistTracksAsync(
        MediaServerConnection connection, string playlistName, CancellationToken ct = default)
        => (await ReadPlaylistAsync(connection, playlistName, ct)).Tracks;

    private static readonly ConcurrentDictionary<string, (Dictionary<string, string> ByName, DateTime CachedAtUtc)> SubsonicPlaylistCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan SubsonicPlaylistCacheTtl = TimeSpan.FromSeconds(30);

    public async Task<MediaServerLibraryRead> ReadPlaylistAsync(
        MediaServerConnection connection, string playlistName, CancellationToken ct = default)
    {
        var cacheKey = $"{connection.BaseUrl.TrimEnd('/')}\u0000{connection.UserId ?? ""}";
        Dictionary<string, string>? byName = null;
        if (SubsonicPlaylistCache.TryGetValue(cacheKey, out var cached)
            && DateTime.UtcNow - cached.CachedAtUtc < SubsonicPlaylistCacheTtl)
        {
            byName = cached.ByName;
        }
        else
        {
            var root = await GetJsonAsync(connection, "getPlaylists", ct);
            if (root is not { } value)
                return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), false);
            if (!value.TryGetProperty("playlists", out var playlists)
                || !playlists.TryGetProperty("playlist", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), false);
            }
            byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var playlist in list.EnumerateArray())
            {
                var pName = Text(playlist, "name")?.Trim();
                var pId = Text(playlist, "id");
                if (!string.IsNullOrEmpty(pName) && !string.IsNullOrEmpty(pId))
                    byName.TryAdd(pName, pId);
            }
            SubsonicPlaylistCache[cacheKey] = (byName, DateTime.UtcNow);
        }

        if (!byName.TryGetValue(playlistName.Trim(), out var id))
        {
            return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), false);
        }

        var detail = await GetJsonAsync(connection,
            "getPlaylist?id=" + Uri.EscapeDataString(id), ct);
        if (detail is not { } detailValue)
            return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), false);
        if (!detailValue.TryGetProperty("playlist", out var playlistDetail)
            || !playlistDetail.TryGetProperty("entry", out var entries)
            || entries.ValueKind != JsonValueKind.Array)
        {
            return new MediaServerLibraryRead(Array.Empty<MediaServerLibraryTrack>(), true);
        }
        return new MediaServerLibraryRead(ReadSongs(entries, isFavorite: false), true);
    }

    public Task<bool> WaitForPathAsync(
        MediaServerConnection connection, string path, TimeSpan timeout,
        CancellationToken ct = default)
        => Task.FromResult(true);

    public async Task<bool> TriggerScanAsync(
        MediaServerConnection connection, CancellationToken ct = default)
    {
        try
        {
            var root = await GetJsonAsync(connection, "startScan", ct);
            return root is not null;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Subsonic library scan could not be requested");
            return false;
        }
    }

    private static List<MediaServerLibraryTrack> ReadSongs(JsonElement songs, bool isFavorite)
    {
        var result = new List<MediaServerLibraryTrack>();
        foreach (var song in songs.EnumerateArray())
        {
            var id = Text(song, "id");
            if (id is null) continue;
            var seconds = Number(song, "duration");
            result.Add(new MediaServerLibraryTrack(
                id,
                Text(song, "title"),
                Text(song, "artist"),
                Text(song, "album"),
                seconds is > 0 ? TimeSpan.FromSeconds(seconds.Value) : null,
                Text(song, "path"),
                Text(song, "isrc"),
                Text(song, "musicBrainzId"),
                isFavorite));
        }
        return result;
    }

    private async Task<JsonElement?> GetJsonAsync(
        MediaServerConnection connection, string endpoint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(connection.UserId)) return null;
        var url = AuthUrl(connection, endpoint);
        try
        {
            using var response = await _http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "Subsonic read {Endpoint} failed with HTTP {Status}",
                    endpoint, (int)response.StatusCode);
                return null;
            }
            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (!document.RootElement.TryGetProperty("subsonic-response", out var root)) return null;
            if (Text(root, "status") == "failed") return null;
            return root.Clone();
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Subsonic read {Endpoint} failed", endpoint);
            return null;
        }
    }

    private static string AuthUrl(MediaServerConnection connection, string endpoint)
    {
        var salt = Convert.ToHexString(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        var token = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
                System.Text.Encoding.UTF8.GetBytes(connection.ApiKey + salt)))
            .ToLowerInvariant();
        return $"{connection.BaseUrl.TrimEnd('/')}/rest/{endpoint}" +
               (endpoint.Contains('?') ? "&" : "?") +
               $"u={Uri.EscapeDataString(connection.UserId ?? "")}" +
               $"&t={token}&s={salt}&v={ApiVersion}&c={ClientName}&f=json";
    }

    private static string? Text(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }
        return null;
    }

    private static double? Number(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetDouble(out var value)) return value;
        }
        return null;
    }
}

/// <summary>Kind-based lookup over the registered readers, with aliases.</summary>
public sealed class MediaServerLibraryReaderFactory : IMediaServerLibraryReaderFactory
{
    private readonly IReadOnlyList<IMediaServerLibraryReader> _readers;

    public MediaServerLibraryReaderFactory(IEnumerable<IMediaServerLibraryReader> readers)
        => _readers = readers.ToList();

    public IMediaServerLibraryReader? For(string? kind)
    {
        var canonical = MediaServerKinds.Canonical(kind);
        return _readers.FirstOrDefault(reader =>
            string.Equals(reader.Kind, canonical, StringComparison.OrdinalIgnoreCase));
    }
}
