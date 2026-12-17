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

/// <summary>Snapshot of tracks currently in a remote Spotify playlist or Liked Songs.</summary>
public sealed record SpotifyRemoteTrackSet(
    HashSet<string> TrackIds,
    int ExpectedTotal,
    bool Complete);

/// <summary>
/// Thin client that exchanges the saved Spotify web session cookie (<c>sp_dc</c>) via
/// <see cref="SpotifyWebSession"/> for a bearer token and performs standard Web API
/// reads/writes for optional opt-in Spotify write-back.
/// Never logs or persists cookies or access tokens.
/// </summary>
public sealed class SpotifyWebWriteClient
{
    private const string ApiBase = "https://api.spotify.com/v1";
    private const string BrowserUserAgent =
        "Mozilla/5.0 (X11; Linux x86_64; rv:140.0) Gecko/20100101 Firefox/140.0";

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

    public SpotifyWebWriteClient(
        AccountTokenStore tokens,
        ILogger<SpotifyWebWriteClient> logger,
        IEndpointCatalog? endpoints = null,
        SettingsStore? settingsStore = null)
        : this(
            tokens,
            new SpotifyWebSession(
                new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
                Microsoft.Extensions.Logging.Abstractions.NullLogger<SpotifyWebSession>.Instance),
            new HttpClient { Timeout = TimeSpan.FromSeconds(30) },
            logger,
            endpoints,
            settingsStore)
    {
    }

    internal SpotifyWebWriteClient(
        AccountTokenStore tokens,
        SpotifyWebSession session,
        HttpClient http,
        ILogger<SpotifyWebWriteClient> logger,
        IEndpointCatalog? endpoints = null,
        SettingsStore? settingsStore = null)
    {
        _tokens = tokens;
        _session = session;
        _http = http;
        _logger = logger;
        _endpoints = endpoints;
        _settingsStore = settingsStore;
    }

    /// <summary>True when a non-empty sp_dc cookie is stored in AccountTokenStore or fallback settings.</summary>
    public async Task<bool> HasCookieAsync(CancellationToken ct = default)
        => !string.IsNullOrWhiteSpace(await LoadCookieAsync(ct));

    private async Task<string?> LoadCookieAsync(CancellationToken ct)
    {
        var accountCookie = await _tokens.GetSettingAsync(
            SpotifyUnofficialAccountProvider.ProviderName, "cookie", ct);
        if (!string.IsNullOrWhiteSpace(accountCookie))
            return ExtractBareSpDc(accountCookie);

        if (_settingsStore is not null)
        {
            var fallback = await _settingsStore.GetAsync("spotify_cookie", string.Empty, ct);
            var bare = ExtractBareSpDc(fallback);
            if (!string.IsNullOrWhiteSpace(bare)) return bare;
        }
        return null;
    }

    private static string ExtractBareSpDc(string? raw)
    {
        var value = (raw ?? string.Empty).Trim();
        if (value.Length == 0) return string.Empty;
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith("sp_dc=", StringComparison.OrdinalIgnoreCase))
                return part["sp_dc=".Length..].Trim().Trim('"');
        }
        return value.Trim('"');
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
        using var doc = await SendJsonAsync(HttpMethod.Get, $"{ApiBase}/me", null, ct);
        var id = doc.RootElement.TryGetProperty("id", out var prop) ? prop.GetString() : null;
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("Spotify did not return the current user id.");
        return id;
    }

    public async Task<IReadOnlyList<SpotifyOwnedPlaylist>> GetOwnedPlaylistsAsync(CancellationToken ct = default)
    {
        var userId = await GetCurrentUserIdAsync(ct);
        var owned = new List<SpotifyOwnedPlaylist>();
        string? url = $"{ApiBase}/me/playlists?limit=50";

        while (url is not null)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, url, null, ct);
            var root = doc.RootElement;
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    var name = item.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name)) continue;

                    var ownerId = item.TryGetProperty("owner", out var ownerProp)
                        && ownerProp.ValueKind == JsonValueKind.Object
                        && ownerProp.TryGetProperty("id", out var oidProp)
                        ? oidProp.GetString()
                        : null;
                    var collaborative = item.TryGetProperty("collaborative", out var colProp)
                        && colProp.ValueKind == JsonValueKind.True;

                    if (!collaborative && !string.Equals(ownerId, userId, StringComparison.Ordinal))
                        continue;

                    var count = item.TryGetProperty("tracks", out var tracksProp)
                        && tracksProp.ValueKind == JsonValueKind.Object
                        && tracksProp.TryGetProperty("total", out var totalProp)
                        && totalProp.ValueKind == JsonValueKind.Number
                        ? totalProp.GetInt32()
                        : 0;
                    var isPublic = item.TryGetProperty("public", out var pubProp)
                        && pubProp.ValueKind == JsonValueKind.True;

                    owned.Add(new SpotifyOwnedPlaylist(id, name, count, isPublic));
                }
            }

            url = root.TryGetProperty("next", out var nextProp) && nextProp.ValueKind == JsonValueKind.String
                ? nextProp.GetString()
                : null;
        }

        return owned;
    }

    public async Task<SpotifyOwnedPlaylist> CreatePrivatePlaylistAsync(
        string userId, string name, string? description = null, CancellationToken ct = default)
    {
        var payload = new
        {
            name = name.Trim(),
            @public = false,
            description = description ?? "Created by MelodyBridge optional sync-back",
        };
        using var doc = await SendJsonAsync(
            HttpMethod.Post,
            $"{ApiBase}/users/{Uri.EscapeDataString(userId)}/playlists",
            payload,
            ct);
        var root = doc.RootElement;
        var id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
        var createdName = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : name;
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("Spotify did not return the created playlist id.");
        return new SpotifyOwnedPlaylist(id, createdName ?? name, 0, false);
    }

    public async Task<SpotifyRemoteTrackSet> GetPlaylistTrackIdsAsync(
        string playlistId, CancellationToken ct = default)
    {
        var cleanId = ParseSpotifyPlaylistId(playlistId) ?? playlistId;
        var result = new HashSet<string>(StringComparer.Ordinal);
        var expected = 0;
        var scanned = 0;
        string? url = $"{ApiBase}/playlists/{Uri.EscapeDataString(cleanId)}/tracks?limit=100";

        while (url is not null)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, url, null, ct);
            var root = doc.RootElement;
            if (root.TryGetProperty("total", out var totalProp) && totalProp.ValueKind == JsonValueKind.Number)
                expected = Math.Max(expected, totalProp.GetInt32());

            var countThisPage = 0;
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    countThisPage++;
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (!item.TryGetProperty("track", out var trackNode) || trackNode.ValueKind != JsonValueKind.Object)
                        continue;
                    var id = trackNode.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(id))
                        result.Add(id);
                }
            }
            scanned += countThisPage;

            url = root.TryGetProperty("next", out var nextProp) && nextProp.ValueKind == JsonValueKind.String
                ? nextProp.GetString()
                : null;
            if (countThisPage == 0) break;
        }

        var complete = expected <= 0 || scanned >= expected;
        return new SpotifyRemoteTrackSet(result, expected, complete);
    }

    public async Task<SpotifyRemoteTrackSet> GetLikedTrackIdsAsync(CancellationToken ct = default)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var expected = 0;
        var scanned = 0;
        string? url = $"{ApiBase}/me/tracks?limit=50";

        while (url is not null)
        {
            using var doc = await SendJsonAsync(HttpMethod.Get, url, null, ct);
            var root = doc.RootElement;
            if (root.TryGetProperty("total", out var totalProp) && totalProp.ValueKind == JsonValueKind.Number)
                expected = Math.Max(expected, totalProp.GetInt32());

            var countThisPage = 0;
            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    countThisPage++;
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    if (!item.TryGetProperty("track", out var trackNode) || trackNode.ValueKind != JsonValueKind.Object)
                        continue;
                    var id = trackNode.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(id))
                        result.Add(id);
                }
            }
            scanned += countThisPage;

            url = root.TryGetProperty("next", out var nextProp) && nextProp.ValueKind == JsonValueKind.String
                ? nextProp.GetString()
                : null;
            if (countThisPage == 0) break;
        }

        var complete = expected <= 0 || scanned >= expected;
        return new SpotifyRemoteTrackSet(result, expected, complete);
    }

    public async Task AddPlaylistTracksAsync(
        string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct = default)
    {
        var cleanId = ParseSpotifyPlaylistId(playlistId) ?? playlistId;
        foreach (var chunk in trackIds.Chunk(100))
        {
            var uris = chunk.Select(id => $"spotify:track:{id}").ToArray();
            await SendNoContentAsync(
                HttpMethod.Post,
                $"{ApiBase}/playlists/{Uri.EscapeDataString(cleanId)}/tracks",
                new { uris },
                ct);
        }
    }

    public async Task RemovePlaylistTracksAsync(
        string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct = default)
    {
        var cleanId = ParseSpotifyPlaylistId(playlistId) ?? playlistId;
        foreach (var chunk in trackIds.Chunk(100))
        {
            var tracks = chunk.Select(id => new { uri = $"spotify:track:{id}" }).ToArray();
            await SendNoContentAsync(
                HttpMethod.Delete,
                $"{ApiBase}/playlists/{Uri.EscapeDataString(cleanId)}/tracks",
                new { tracks },
                ct);
        }
    }

    public async Task AddLikedTracksAsync(
        IReadOnlyList<string> trackIds, CancellationToken ct = default)
    {
        foreach (var chunk in trackIds.Chunk(50))
        {
            await SendNoContentAsync(
                HttpMethod.Put,
                $"{ApiBase}/me/tracks",
                new { ids = chunk },
                ct);
        }
    }

    public async Task RemoveLikedTracksAsync(
        IReadOnlyList<string> trackIds, CancellationToken ct = default)
    {
        foreach (var chunk in trackIds.Chunk(50))
        {
            await SendNoContentAsync(
                HttpMethod.Delete,
                $"{ApiBase}/me/tracks",
                new { ids = chunk },
                ct);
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
            ? $"track:{title}"
            : $"track:{title} artist:{primaryArtist}";
        return await SearchSingleAsync(query, title, artist, durationMs, strictMeta: true, ct);
    }

    private async Task<string?> SearchSingleAsync(
        string query, string? expectedTitle, string? expectedArtist, long? durationMs,
        bool strictMeta, CancellationToken ct)
    {
        var url = $"{ApiBase}/search?q={Uri.EscapeDataString(query)}&type=track&limit=5";
        using var doc = await SendJsonAsync(HttpMethod.Get, url, null, ct);
        if (!doc.RootElement.TryGetProperty("tracks", out var tracksNode)
            || tracksNode.ValueKind != JsonValueKind.Object
            || !tracksNode.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = item.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(id)) continue;

            var candidateDuration = item.TryGetProperty("duration_ms", out var durProp)
                && durProp.ValueKind == JsonValueKind.Number
                ? (long?)durProp.GetInt64()
                : null;
            if (durationMs is > 0 && candidateDuration is > 0
                && Math.Abs(durationMs.Value - candidateDuration.Value) > 10_000)
            {
                continue;
            }

            if (strictMeta)
            {
                var name = item.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : null;
                if (!TitlesCompatible(expectedTitle, name)) continue;
                var candidateArtists = ExtractArtistNames(item);
                if (!ArtistsCompatible(expectedArtist, candidateArtists)) continue;
            }

            return id;
        }

        return null;
    }

    private async Task<JsonDocument> SendJsonAsync(
        HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var response = await SendRawAsync(method, url, body, ct);
        var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private async Task SendNoContentAsync(
        HttpMethod method, string url, object? body, CancellationToken ct)
    {
        using var _ = await SendRawAsync(method, url, body, ct);
    }

    private async Task<HttpResponseMessage> SendRawAsync(
        HttpMethod method, string url, object? body, CancellationToken ct)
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

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var token = await _session.GetAccessTokenAsync(cookie, secretsUrl, ct);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            if (body is not null)
            {
                request.Content = new StringContent(
                    JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            }

            var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                response.Dispose();
                _session.ForgetToken();
                continue;
            }
            if ((int)response.StatusCode == 429 && attempt == 0)
            {
                var delaySeconds = 2;
                if (response.Headers.RetryAfter?.Delta is { } delta)
                    delaySeconds = (int)Math.Clamp(delta.TotalSeconds, 1, 15);
                response.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
                continue;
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

    private static List<string> ExtractArtistNames(JsonElement trackItem)
    {
        var names = new List<string>();
        if (!trackItem.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array)
            return names;
        foreach (var artist in artists.EnumerateArray())
        {
            if (artist.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(n.GetString()))
            {
                names.Add(n.GetString()!);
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

    private static bool TitlesCompatible(string? expected, string? candidate)
    {
        var a = NormalizeToken(expected);
        var b = NormalizeToken(candidate);
        if (a.Length == 0 || b.Length == 0) return false;
        return a == b || a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal);
    }

    private static bool ArtistsCompatible(string? expected, IReadOnlyList<string> candidates)
    {
        if (string.IsNullOrWhiteSpace(expected)) return true;
        var normExpected = NormalizeToken(PrimaryArtist(expected));
        if (normExpected.Length == 0) return true;
        return candidates.Any(c =>
        {
            var normCandidate = NormalizeToken(c);
            return normCandidate == normExpected
                || normCandidate.Contains(normExpected, StringComparison.Ordinal)
                || normExpected.Contains(normCandidate, StringComparison.Ordinal);
        });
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
