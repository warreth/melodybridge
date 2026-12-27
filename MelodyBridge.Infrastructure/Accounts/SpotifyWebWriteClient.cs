using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Services;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Accounts;

/// <summary>Owned/editable Spotify playlist returned by sp_dc write-back discovery.</summary>
public sealed record SpotifyOwnedPlaylist(
    string Id,
    string Name,
    int TrackCount,
    bool IsPublic);

/// <summary>Raised when Spotify continues returning HTTP 429 after retries.</summary>
public sealed class SpotifyRateLimitedException : InvalidOperationException
{
    public SpotifyRateLimitedException(string message) : base(message) { }
}

/// <summary>Snapshot of tracks currently in a remote Spotify playlist or Liked Songs.</summary>
public sealed record SpotifyRemoteTrackSet(
    HashSet<string> TrackIds,
    int ExpectedTotal,
    bool Complete,
    IReadOnlyDictionary<string, List<string>>? TrackUidsByTrackId = null);

/// <summary>
/// Thin client that exchanges the saved Spotify web session cookie (<c>sp_dc</c>) via
/// <see cref="SpotifyWebSession"/> for a web-player access token and performs Pathfinder
/// GraphQL / spclient reads and writes for optional opt-in Spotify write-back.
/// Never logs or persists cookies or access tokens.
/// </summary>
public sealed class SpotifyWebWriteClient
{
    private const string SpClientPlaylistBase = "https://spclient.wg.spotify.com/playlist/v2";
    private const string BrowserUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:140.0) Gecko/20100101 Firefox/140.0";
    private const int PageSize = 50;
    private const int MaxItems = 20_000;

    private static readonly Regex PlaylistRegex = new(
        @"(?:playlist[:/])([-_A-Za-z0-9]{6,64})|^([-_A-Za-z0-9]{6,64})$",
        RegexOptions.Compiled);

    private static readonly Regex TrackRegex = new(
        @"(?:track[:/])([-_A-Za-z0-9]{6,64})|^([-_A-Za-z0-9]{6,64})$",
        RegexOptions.Compiled);

    private readonly AccountTokenStore _tokens;
    private readonly SettingsStore? _settingsStore;
    private readonly SpotifyWebSession _session;
    private readonly HttpClient _http;
    private readonly IEndpointCatalog? _endpoints;
    private readonly ILogger<SpotifyWebWriteClient> _logger;
    private readonly TimeSpan _requestDelay;
    private readonly bool _useJitter;
    private readonly object _ownedCacheLock = new();
    private IReadOnlyList<SpotifyOwnedPlaylist>? _ownedCache;
    private DateTime _ownedCacheAtUtc;
    private static readonly TimeSpan OwnedPlaylistsCacheTtl = TimeSpan.FromMinutes(10);

    public SpotifyWebWriteClient(
        AccountTokenStore tokens,
        ILogger<SpotifyWebWriteClient> logger,
        IEndpointCatalog? endpoints = null,
        SettingsStore? settingsStore = null,
        SpotifyWebSession? session = null)
        : this(
            tokens,
            session ?? new SpotifyWebSession(
                SpotifyWebSession.CreateCookielessHttpClient(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SpotifyWebSession>.Instance),
            SpotifyWebSession.CreateCookielessHttpClient(),
            logger,
            endpoints,
            settingsStore,
            requestDelay: TimeSpan.FromMilliseconds(250),
            useJitter: true)
    {
    }

    internal SpotifyWebWriteClient(
        AccountTokenStore tokens,
        SpotifyWebSession session,
        HttpClient http,
        ILogger<SpotifyWebWriteClient> logger,
        IEndpointCatalog? endpoints = null,
        SettingsStore? settingsStore = null,
        TimeSpan? requestDelay = null,
        bool useJitter = false)
    {
        _tokens = tokens;
        _session = session;
        _http = http;
        _logger = logger;
        _endpoints = endpoints;
        _settingsStore = settingsStore;
        _requestDelay = requestDelay ?? TimeSpan.Zero;
        _useJitter = useJitter;
    }

    /// <summary>Clears the cached Spotify web access token and playlist cache so the next request re-authenticates.</summary>
    public void ForgetSession()
    {
        _session.ForgetToken();
        lock (_ownedCacheLock)
        {
            _ownedCache = null;
            _ownedCacheAtUtc = DateTime.MinValue;
        }
    }

    /// <summary>True when a non-empty sp_dc cookie is stored in AccountTokenStore or fallback settings.</summary>
    public async Task<bool> HasCookieAsync(CancellationToken ct = default)
        => !string.IsNullOrWhiteSpace(await LoadCookieAsync(ct));

    private async Task<string?> LoadCookieAsync(CancellationToken ct)
    {
        var accountCookie = await _tokens.GetSettingAsync(
            SpotifyUnofficialAccountProvider.ProviderName, "cookie", ct);
        var bareAccount = SpotifyCookieParser.ExtractSpDc(accountCookie);
        if (!string.IsNullOrWhiteSpace(bareAccount))
            return bareAccount;

        if (_settingsStore is not null)
        {
            var fallback = await _settingsStore.GetAsync("spotify_cookie", string.Empty, ct);
            var bareFallback = SpotifyCookieParser.ExtractSpDc(fallback);
            if (!string.IsNullOrWhiteSpace(bareFallback))
                return bareFallback;
        }
        return null;
    }

    public static string? ParseSpotifyPlaylistId(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var match = PlaylistRegex.Match(input.Trim());
        if (!match.Success) return null;
        return match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
    }

    public static string? ParseSpotifyTrackId(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var match = TrackRegex.Match(input.Trim());
        if (!match.Success) return null;
        return match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
    }

    public async Task<string> GetCurrentUserIdAsync(CancellationToken ct = default)
    {
        using var data = await QueryGraphQlAsync(SpotifyWebGraphQl.ProfileAttributesBody(), ct);
        if (SpotifyWebGraphQl.TryGetPath(data.RootElement, out var profile, "me", "profile"))
        {
            var username = SpotifyWebGraphQl.StringField(profile, "username");
            if (!string.IsNullOrWhiteSpace(username))
                return username;
            var uri = SpotifyWebGraphQl.StringField(profile, "uri");
            if (!string.IsNullOrWhiteSpace(uri)
                && uri.StartsWith("spotify:user:", StringComparison.Ordinal))
            {
                return uri["spotify:user:".Length..];
            }
        }
        throw new InvalidOperationException("Spotify did not return the current user profile.");
    }

    public Task<IReadOnlyList<SpotifyOwnedPlaylist>> GetOwnedPlaylistsAsync(CancellationToken ct = default)
        => GetOwnedPlaylistsAsync(forceRefresh: false, ct);

    public async Task<IReadOnlyList<SpotifyOwnedPlaylist>> GetOwnedPlaylistsAsync(
        bool forceRefresh, CancellationToken ct = default)
    {
        if (!forceRefresh)
        {
            lock (_ownedCacheLock)
            {
                if (_ownedCache is not null && DateTime.UtcNow - _ownedCacheAtUtc < OwnedPlaylistsCacheTtl)
                    return _ownedCache;
            }
        }

        var userId = await GetCurrentUserIdAsync(ct);
        var owned = new List<SpotifyOwnedPlaylist>();
        var offset = 0;
        var scanned = 0;
        var total = 0;

        while (offset < MaxItems)
        {
            using var data = await QueryGraphQlAsync(
                SpotifyWebGraphQl.LibraryPlaylistsBody(PageSize, offset), ct);
            if (!SpotifyWebGraphQl.TryGetPath(data.RootElement, out var container, "me", "libraryV3"))
                throw new InvalidOperationException(
                    "Spotify returned an unexpected library response shape.");

            total = SpotifyWebGraphQl.TotalCount(container);
            var page = SpotifyWebGraphQl.Items(container).ToList();
            scanned += page.Count;

            foreach (var item in page)
            {
                var uri = item.TryGetProperty("item", out var node)
                    ? SpotifyWebGraphQl.StringField(node, "_uri")
                    : null;
                if (uri == "spotify:collection:tracks")
                    continue;

                var mapped = SpotifyWebGraphQl.MapLibraryPlaylist(item, userId);
                if (mapped is null || !mapped.IsOwned)
                    continue;

                owned.Add(new SpotifyOwnedPlaylist(
                    mapped.Id,
                    mapped.Name,
                    mapped.TrackCount,
                    IsPublic: false));
            }

            if (page.Count == 0 || (total > 0 && scanned >= total) || (total <= 0 && page.Count < PageSize))
                break;
            offset += page.Count;
        }

        lock (_ownedCacheLock)
        {
            _ownedCache = owned;
            _ownedCacheAtUtc = DateTime.UtcNow;
        }
        return owned;
    }

    public async Task<SpotifyOwnedPlaylist> CreatePrivatePlaylistAsync(
        string userId, string name, string? description = null, CancellationToken ct = default)
    {
        var cleanName = string.IsNullOrWhiteSpace(name) ? "MelodyBridge Playlist" : name.Trim();
        var delta = new
        {
            ops = new object[]
            {
                new
                {
                    kind = "UPDATE_LIST_ATTRIBUTES",
                    updateListAttributes = new
                    {
                        newAttributes = new
                        {
                            values = new
                            {
                                name = cleanName,
                            },
                        },
                    },
                },
            },
        };

        using var createdDoc = await SendJsonAsync(
            HttpMethod.Post,
            $"{SpClientPlaylistBase}/playlist",
            delta,
            ct);
        var uri = SpotifyWebGraphQl.StringField(createdDoc.RootElement, "uri");
        var id = ParseSpotifyPlaylistId(uri);
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("Spotify did not return the created playlist URI.");

        var playlistUri = $"spotify:playlist:{id}";
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var rootlistAdd = new
        {
            deltas = new[]
            {
                new
                {
                    ops = new object[]
                    {
                        new
                        {
                            kind = "ADD",
                            add = new
                            {
                                addFirst = true,
                                items = new[]
                                {
                                    new
                                    {
                                        uri = playlistUri,
                                        attributes = new
                                        {
                                            timestamp = nowMs,
                                        },
                                    },
                                },
                            },
                        },
                    },
                    info = new { source = new { client = "WEBPLAYER" } },
                },
            },
        };

        await SendNoContentAsync(
            HttpMethod.Post,
            $"{SpClientPlaylistBase}/user/{Uri.EscapeDataString(userId)}/rootlist/changes",
            rootlistAdd,
            ct);

        return new SpotifyOwnedPlaylist(id, cleanName, 0, IsPublic: false);
    }

    internal async Task RemovePlaylistFromRootlistAsync(
        string userId, string playlistId, CancellationToken ct = default)
    {
        var cleanId = ParseSpotifyPlaylistId(playlistId) ?? playlistId;
        var rootlistRemove = new
        {
            deltas = new[]
            {
                new
                {
                    ops = new object[]
                    {
                        new
                        {
                            kind = "REM",
                            rem = new
                            {
                                itemsAsKey = true,
                                items = new[]
                                {
                                    new { uri = $"spotify:playlist:{cleanId}" },
                                },
                            },
                        },
                    },
                    info = new { source = new { client = "WEBPLAYER" } },
                },
            },
        };

        await SendNoContentAsync(
            HttpMethod.Post,
            $"{SpClientPlaylistBase}/user/{Uri.EscapeDataString(userId)}/rootlist/changes",
            rootlistRemove,
            ct);
    }

    public async Task<SpotifyRemoteTrackSet> GetPlaylistTrackIdsAsync(
        string playlistId, CancellationToken ct = default)
    {
        var cleanId = ParseSpotifyPlaylistId(playlistId) ?? playlistId;
        var playlistUri = $"spotify:playlist:{cleanId}";
        var result = new HashSet<string>(StringComparer.Ordinal);
        var uidsByTrackId = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var expected = 0;
        var scanned = 0;
        var offset = 0;

        while (offset < MaxItems)
        {
            using var data = await QueryGraphQlAsync(
                SpotifyWebGraphQl.PlaylistBody(PageSize, offset, playlistUri), ct);
            if (!SpotifyWebGraphQl.TryGetPath(data.RootElement, out var playlistNode, "playlistV2")
                || !playlistNode.TryGetProperty("content", out var content))
            {
                throw new InvalidOperationException(
                    $"Spotify could not load playlist '{cleanId}'.");
            }

            expected = Math.Max(expected, SpotifyWebGraphQl.TotalCount(content));
            var page = SpotifyWebGraphQl.Items(content).ToList();
            scanned += page.Count;

            foreach (var item in page)
            {
                if (!SpotifyWebGraphQl.TryGetTrackNode(item, out var wrapperUri, out var trackData))
                    continue;
                var rawUri = SpotifyWebGraphQl.StringField(trackData, "uri") ?? wrapperUri;
                var trackId = ParseSpotifyTrackId(rawUri);
                if (string.IsNullOrWhiteSpace(trackId))
                    continue;

                result.Add(trackId);
                var uid = SpotifyWebGraphQl.StringField(item, "uid");
                if (!string.IsNullOrWhiteSpace(uid))
                {
                    if (!uidsByTrackId.TryGetValue(trackId, out var uidList))
                    {
                        uidList = new List<string>();
                        uidsByTrackId[trackId] = uidList;
                    }
                    uidList.Add(uid);
                }
            }

            if (page.Count == 0 || (expected > 0 && scanned >= expected) || (expected <= 0 && page.Count < PageSize))
                break;
            offset += page.Count;
        }

        var complete = expected <= 0 || scanned >= expected;
        return new SpotifyRemoteTrackSet(result, expected, complete, uidsByTrackId);
    }

    public async Task<SpotifyRemoteTrackSet> GetLikedTrackIdsAsync(CancellationToken ct = default)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var expected = 0;
        var scanned = 0;
        var offset = 0;

        while (offset < MaxItems)
        {
            using var data = await QueryGraphQlAsync(
                SpotifyWebGraphQl.LikedTracksBody(PageSize, offset), ct);
            if (!SpotifyWebGraphQl.TryGetPath(data.RootElement, out var container, "me", "library", "tracks"))
                throw new InvalidOperationException(
                    "Spotify returned an unexpected Liked Songs response shape.");

            expected = Math.Max(expected, SpotifyWebGraphQl.TotalCount(container));
            var page = SpotifyWebGraphQl.Items(container).ToList();
            scanned += page.Count;

            foreach (var item in page)
            {
                if (!SpotifyWebGraphQl.TryGetTrackNode(item, out var wrapperUri, out var trackData))
                    continue;
                var rawUri = SpotifyWebGraphQl.StringField(trackData, "uri") ?? wrapperUri;
                var trackId = ParseSpotifyTrackId(rawUri);
                if (!string.IsNullOrWhiteSpace(trackId))
                    result.Add(trackId);
            }

            if (page.Count == 0 || (expected > 0 && scanned >= expected) || (expected <= 0 && page.Count < PageSize))
                break;
            offset += page.Count;
        }

        var complete = expected <= 0 || scanned >= expected;
        return new SpotifyRemoteTrackSet(result, expected, complete);
    }

    public async Task AddPlaylistTracksAsync(
        string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct = default)
    {
        var cleanId = ParseSpotifyPlaylistId(playlistId) ?? playlistId;
        var playlistUri = $"spotify:playlist:{cleanId}";
        foreach (var chunk in trackIds.Chunk(100))
        {
            var itemUris = chunk.Select(id => $"spotify:track:{id}").ToArray();
            using var res = await QueryGraphQlAsync(
                SpotifyWebGraphQl.AddToPlaylistBody(playlistUri, itemUris), ct);
            ThrowIfMutationUnionError(res.RootElement, "add items to Spotify playlist");
        }
    }

    public Task RemovePlaylistTracksAsync(
        string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct = default)
        => RemovePlaylistTracksAsync(playlistId, trackIds, null, ct);

    public async Task RemovePlaylistTracksAsync(
        string playlistId,
        IReadOnlyList<string> trackIds,
        IReadOnlyDictionary<string, List<string>>? uidsByTrackId,
        CancellationToken ct = default)
    {
        if (trackIds.Count == 0) return;

        var cleanId = ParseSpotifyPlaylistId(playlistId) ?? playlistId;
        var playlistUri = $"spotify:playlist:{cleanId}";
        var lookup = uidsByTrackId;
        if (lookup is null || lookup.Count == 0)
        {
            var snapshot = await GetPlaylistTrackIdsAsync(cleanId, ct);
            lookup = snapshot.TrackUidsByTrackId;
        }

        var uids = new List<string>();
        if (lookup is not null)
        {
            foreach (var trackId in trackIds)
            {
                if (lookup.TryGetValue(trackId, out var found))
                    uids.AddRange(found);
            }
        }
        if (uids.Count == 0)
            return;

        foreach (var chunk in uids.Chunk(100))
        {
            using var res = await QueryGraphQlAsync(
                SpotifyWebGraphQl.RemoveFromPlaylistBody(playlistUri, chunk), ct);
            ThrowIfMutationUnionError(res.RootElement, "remove items from Spotify playlist");
        }
    }

    public async Task AddLikedTracksAsync(
        IReadOnlyList<string> trackIds, CancellationToken ct = default)
    {
        foreach (var chunk in trackIds.Chunk(50))
        {
            var itemUris = chunk.Select(id => $"spotify:track:{id}").ToArray();
            using var res = await QueryGraphQlAsync(
                SpotifyWebGraphQl.AddToLibraryBody(itemUris), ct);
            ThrowIfMutationUnionError(res.RootElement, "add tracks to Spotify Liked Songs");
        }
    }

    public async Task RemoveLikedTracksAsync(
        IReadOnlyList<string> trackIds, CancellationToken ct = default)
    {
        foreach (var chunk in trackIds.Chunk(50))
        {
            var itemUris = chunk.Select(id => $"spotify:track:{id}").ToArray();
            using var res = await QueryGraphQlAsync(
                SpotifyWebGraphQl.RemoveFromLibraryBody(itemUris), ct);
            ThrowIfMutationUnionError(res.RootElement, "remove tracks from Spotify Liked Songs");
        }
    }

    public async Task<string?> SearchTrackIdAsync(
        string? isrc, string? title, string? artist, long? durationMs, CancellationToken ct = default)
    {
        var normalizedIsrc = MelodyIds.NormalizeIsrc(isrc);
        if (normalizedIsrc.Length > 0)
        {
            var byIsrc = await SearchSingleAsync($"isrc:{normalizedIsrc}", title, artist, durationMs, strictMeta: false, ct);
            if (byIsrc is not null) return byIsrc;
        }

        if (string.IsNullOrWhiteSpace(title)) return null;
        var primaryArtist = PrimaryArtist(artist);
        var query = string.IsNullOrWhiteSpace(primaryArtist)
            ? title.Trim()
            : $"{title.Trim()} {primaryArtist}";
        return await SearchSingleAsync(query, title, artist, durationMs, strictMeta: true, ct);
    }

    private async Task<string?> SearchSingleAsync(
        string query, string? expectedTitle, string? expectedArtist, long? durationMs,
        bool strictMeta, CancellationToken ct)
    {
        using var searchDoc = await QueryGraphQlAsync(
            SpotifyWebGraphQl.AssistedCurationSearchBody(query, limit: 6), ct);

        if (!SpotifyWebGraphQl.TryGetPath(searchDoc.RootElement, out var tracksNode, "searchV2", "tracksV2")
            || !tracksNode.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var candidateUris = new List<string>();
        foreach (var item in items.EnumerateArray())
        {
            if (SpotifyWebGraphQl.TryGetPath(item, out var trackData, "item", "data"))
            {
                var uri = SpotifyWebGraphQl.StringField(trackData, "uri");
                if (!string.IsNullOrWhiteSpace(uri) && !candidateUris.Contains(uri, StringComparer.Ordinal))
                    candidateUris.Add(uri);
            }
        }
        if (candidateUris.Count == 0)
            return null;

        if (!strictMeta && candidateUris.Count == 1)
            return ParseSpotifyTrackId(candidateUris[0]);

        using var decoratedDoc = await QueryGraphQlAsync(
            SpotifyWebGraphQl.DecorateContextTracksBody(candidateUris), ct);
        if (!decoratedDoc.RootElement.TryGetProperty("tracks", out var decorated)
            || decorated.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? bestId = null;
        double bestScore = double.NegativeInfinity;

        foreach (var trackNode in decorated.EnumerateArray())
        {
            if (trackNode.ValueKind != JsonValueKind.Object) continue;
            var uri = SpotifyWebGraphQl.StringField(trackNode, "uri");
            var id = ParseSpotifyTrackId(uri);
            if (string.IsNullOrWhiteSpace(id)) continue;

            long? candidateDuration = null;
            if (SpotifyWebGraphQl.TryGetPath(trackNode, out var durNode, "duration")
                && durNode.TryGetProperty("totalMilliseconds", out var msProp)
                && msProp.ValueKind == JsonValueKind.Number)
            {
                candidateDuration = msProp.GetInt64();
            }

            if (durationMs is > 0 && candidateDuration is > 0
                && Math.Abs(durationMs.Value - candidateDuration.Value) > 10_000)
            {
                continue;
            }

            var name = SpotifyWebGraphQl.StringField(trackNode, "name");
            var candidateArtists = ExtractArtistNames(trackNode);
            double score = 1.0;

            if (strictMeta)
            {
                if (!TitlesCompatible(expectedTitle, name)) continue;
                if (!ArtistsCompatible(expectedArtist, candidateArtists)) continue;

                var titleScore = FuzzyMatcher.Similarity(StripTitleNoise(expectedTitle), StripTitleNoise(name));
                var artistScore = BestArtistSimilarity(expectedArtist, candidateArtists);
                if (titleScore < 0.72 || artistScore < 0.65)
                    continue;
                score = titleScore * 0.6 + artistScore * 0.4;
            }

            if (durationMs is > 0 && candidateDuration is > 0)
            {
                var diffMs = Math.Abs(durationMs.Value - candidateDuration.Value);
                score += Math.Max(0, 0.25 - (diffMs / 40_000.0));
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestId = id;
            }
        }

        return bestId;
    }

    private async Task<JsonDocument> QueryGraphQlAsync(string jsonBody, CancellationToken ct)
    {
        using var doc = await SendJsonStringAsync(HttpMethod.Post, SpotifyWebGraphQl.QueryUrl, jsonBody, ct);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("errors", out var errors)
            && errors.ValueKind == JsonValueKind.Array
            && errors.GetArrayLength() > 0)
        {
            var message = errors[0].ValueKind == JsonValueKind.Object
                ? SpotifyWebGraphQl.StringField(errors[0], "message")
                : null;
            throw new InvalidOperationException(
                $"Spotify web API error: {message ?? "unknown GraphQL error"}.");
        }

        if (!SpotifyWebGraphQl.TryGetData(root, out var data))
            throw new InvalidOperationException(
                "Spotify returned an unexpected empty response.");

        return JsonDocument.Parse(data.GetRawText());
    }

    private async Task<JsonDocument> SendJsonAsync(
        HttpMethod method, string url, object? body, CancellationToken ct)
    {
        var json = body is null ? null : JsonSerializer.Serialize(body);
        return await SendJsonStringAsync(method, url, json, ct);
    }

    private async Task<JsonDocument> SendJsonStringAsync(
        HttpMethod method, string url, string? jsonBody, CancellationToken ct)
    {
        using var response = await SendRawAsync(method, url, jsonBody, ct);
        var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private async Task SendNoContentAsync(
        HttpMethod method, string url, object? body, CancellationToken ct)
    {
        var json = body is null ? null : JsonSerializer.Serialize(body);
        using var _ = await SendRawAsync(method, url, json, ct);
    }

    private async Task<HttpResponseMessage> SendRawAsync(
        HttpMethod method, string url, string? jsonBody, CancellationToken ct)
    {
        var cookie = await LoadCookieAsync(ct);
        if (string.IsNullOrWhiteSpace(cookie))
            throw new InvalidOperationException(
                "No Spotify session cookie is saved. Add sp_dc in Settings, Accounts first.");

        var secretsUrl = await _tokens.GetSettingAsync(
            SpotifyUnofficialAccountProvider.ProviderName, "secrets_url", ct);
        if (string.IsNullOrWhiteSpace(secretsUrl))
        {
            secretsUrl = await EndpointResolver.ResolveAsync(
                null, _endpoints, "spotify-web", "secrets_url",
                SpotifyWebSession.DefaultSecretsUrl, ct);
        }

        if (_requestDelay > TimeSpan.Zero)
        {
            var delay = _useJitter
                ? _requestDelay + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 400))
                : _requestDelay;
            await Task.Delay(delay, ct);
        }

        var rateLimitRetries = 0;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var token = await _session.GetAccessTokenAsync(cookie, secretsUrl, ct);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (jsonBody is not null)
                request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

            var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                _session.ForgetToken();
                continue;
            }
            if ((int)response.StatusCode == 429)
            {
                if (rateLimitRetries < 2)
                {
                    rateLimitRetries++;
                    var delaySeconds = 2 * rateLimitRetries;
                    if (response.Headers.RetryAfter?.Delta is { } delta)
                        delaySeconds = (int)Math.Clamp(delta.TotalSeconds, 1, 20);
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
                    continue;
                }
                response.Dispose();
                _logger.LogWarning("Spotify write-back rate limited (429) on {Url}; backing off for this cycle", url);
                throw new SpotifyRateLimitedException("Spotify rate limit (HTTP 429) reached; pausing write-back until the next cycle.");
            }
            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                _logger.LogWarning("Spotify write-back request to {Url} returned HTTP {Status}", url, status);
                throw status == 401 || status == 403
                    ? new InvalidOperationException(
                        $"Spotify rejected the sp_dc session ({status}). Refresh your sp_dc cookie in Settings, Accounts.")
                    : new InvalidOperationException($"Spotify API returned HTTP {status}.");
            }
            return response;
        }

        throw new InvalidOperationException("Spotify rejected the request after retrying.");
    }

    private static void ThrowIfMutationUnionError(JsonElement data, string action)
    {
        if (data.ValueKind != JsonValueKind.Object) return;
        foreach (var prop in data.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            var typeName = SpotifyWebGraphQl.StringField(prop.Value, "__typename");
            if (!string.IsNullOrWhiteSpace(typeName)
                && typeName.EndsWith("Error", StringComparison.OrdinalIgnoreCase))
            {
                var msg = SpotifyWebGraphQl.StringField(prop.Value, "message") ?? typeName;
                throw new InvalidOperationException($"Spotify refused to {action}: {msg}.");
            }
        }
    }

    private static List<string> ExtractArtistNames(JsonElement trackNode)
    {
        var names = new List<string>();
        if (!SpotifyWebGraphQl.TryGetPath(trackNode, out var items, "artists", "items")
            || items.ValueKind != JsonValueKind.Array)
        {
            return names;
        }
        foreach (var artist in items.EnumerateArray())
        {
            if (SpotifyWebGraphQl.TryGetPath(artist, out var profile, "profile"))
            {
                var n = SpotifyWebGraphQl.StringField(profile, "name");
                if (!string.IsNullOrWhiteSpace(n))
                    names.Add(n);
            }
        }
        return names;
    }

    private static string PrimaryArtist(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return string.Empty;
        var parts = artist.Split(new[] { ",", ";", " feat.", " ft.", "&" }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[0].Trim() : artist.Trim();
    }

    private static readonly Regex NoiseSuffixRegex = new(
        @"\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring|remaster(?:ed)?(?:\s+\d{4})?|radio edit|single version|album version|explicit|clean|bonus track|deluxe(?:\s+edition)?)\b[^\)\]]*[\)\]]|\s+-\s+(?:remaster(?:ed)?(?:\s+\d{4})?|radio edit|single version|album version)\b.*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VariantMarkerRegex = new(
        @"\b(remix|live|acoustic|instrumental|karaoke|sped up|slowed|demo|vip|bootleg|edit)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string StripTitleNoise(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var cleaned = NoiseSuffixRegex.Replace(title.Trim(), string.Empty).Trim();
        return cleaned.Length > 0 ? cleaned : title.Trim();
    }

    private static double BestArtistSimilarity(string? expected, IReadOnlyList<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(expected)) return 1.0;
        var expectedParts = expected
            .Split(new[] { ",", ";", " feat.", " ft.", "&", "/" }, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => NormalizeToken(p))
            .Where(p => p.Length > 0)
            .ToList();
        if (expectedParts.Count == 0) return 1.0;

        var best = 0.0;
        foreach (var part in expectedParts)
        {
            foreach (var cand in candidates)
            {
                var normCand = NormalizeToken(cand);
                if (normCand.Length == 0) continue;
                var sim = part == normCand ? 1.0 : FuzzyMatcher.Similarity(part, normCand);
                if (sim > best) best = sim;
            }
        }
        return best;
    }

    private static bool TitlesCompatible(string? expected, string? candidate)
    {
        var a = NormalizeToken(StripTitleNoise(expected));
        var b = NormalizeToken(StripTitleNoise(candidate));
        if (a.Length == 0 || b.Length == 0) return false;

        // Avoid matching a remix/live/acoustic version to an original (or vice versa).
        var expVariant = VariantMarkerRegex.Match(expected ?? string.Empty);
        var candVariant = VariantMarkerRegex.Match(candidate ?? string.Empty);
        if (expVariant.Success != candVariant.Success)
        {
            // "radio edit" is stripped above, so allow if the only difference is radio edit.
            var expIsRadioOnly = expVariant.Success && string.Equals(expVariant.Groups[1].Value, "edit", StringComparison.OrdinalIgnoreCase);
            var candIsRadioOnly = candVariant.Success && string.Equals(candVariant.Groups[1].Value, "edit", StringComparison.OrdinalIgnoreCase);
            if (!expIsRadioOnly && !candIsRadioOnly)
                return false;
        }

        if (a == b) return true;
        return FuzzyMatcher.Similarity(a, b) >= 0.72;
    }

    private static bool ArtistsCompatible(string? expected, IReadOnlyList<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(expected)) return true;
        var normExpected = NormalizeToken(PrimaryArtist(expected));
        if (normExpected.Length == 0) return true;
        return BestArtistSimilarity(expected, candidates) >= 0.65;
    }

    private static string NormalizeToken(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var decomposed = text.Trim().Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }
}
