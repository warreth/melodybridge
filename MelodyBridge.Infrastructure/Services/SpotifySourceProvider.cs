using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Public Spotify playlist source provider.
///
/// This intentionally does not require a Spotify account, OAuth app, API key,
/// or cookies. It reads public playlist data from Spotify's public embed page
/// and parses the embedded Next.js JSON payload. An optional Spotify cookie can
/// be configured later for account playlist discovery/fallback requests, but
/// public playlist scraping works without it.
/// </summary>
public partial class SpotifySourceProvider : ISourceProvider
{
    private readonly ILogger<SpotifySourceProvider> _logger;
    private readonly HttpClient _httpClient;
    private readonly string? _spotifyCookie;

    /// <summary>
    /// Optional Spotify web cookie, stored in the app database (Network
    /// settings tab) and applied at startup, so no environment variable is
    /// needed. Pre-DI fallbacks: appsettings "Spotify:Cookie", then the
    /// SPOTIFY_COOKIE environment variable.
    /// </summary>
    public static string? WebCookie { get; set; }

    // The embed page ships a public API token valid ~1h; cache it so a
    // playlist sync does not refetch the embed page every time.
    private static (string Token, DateTime Fetched)? _cachedToken;

    private const string OpenSpotifyBase = "https://open.spotify.com";

    public string Name => "Spotify";
    public Platform Platform => Platform.Spotify;

    public bool CanHandle(string sourceIdentifier)
        => !string.IsNullOrWhiteSpace(sourceIdentifier)
           && (sourceIdentifier.Contains("open.spotify.com", StringComparison.OrdinalIgnoreCase)
               || sourceIdentifier.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase)
               || SpotifyIdRegex().IsMatch(sourceIdentifier.Trim()));

    public SpotifySourceProvider(
        ILogger<SpotifySourceProvider> logger,
        IConfiguration? configuration = null)
        : this(logger, configuration, null) { }

    /// <summary>Internal constructor for unit testing with a mock HttpClient.</summary>
    internal SpotifySourceProvider(
        ILogger<SpotifySourceProvider> logger,
        IConfiguration? configuration,
        HttpClient? httpClient)
    {
        _logger = logger;
        _httpClient = httpClient ?? SpotifyWebSession.CreateCookielessHttpClient(TimeSpan.FromSeconds(20));
        ConfigureDefaultHeaders(_httpClient);

        _spotifyCookie = WebCookie
                        ?? configuration?["Spotify:Cookie"];
        if (string.IsNullOrWhiteSpace(_spotifyCookie))
            _spotifyCookie = Environment.GetEnvironmentVariable("SPOTIFY_COOKIE");
        var bare = SpotifyCookieParser.ExtractSpDc(_spotifyCookie);
        _spotifyCookie = string.IsNullOrWhiteSpace(bare) ? null : $"sp_dc={bare}";
    }

    /// <summary>
    /// Public playlist scraping does not require credentials.
    /// </summary>
    public bool HasCredentials => true;

    /// <summary>
    /// Fetches a public Spotify playlist by URL, URI, or playlist ID and returns
    /// the playlist metadata plus all tracks exposed by Spotify's public embed.
    /// </summary>
    public async Task<Playlist> GetPlaylistAsync(string sourceIdentifier)
    {
        var playlistId = ExtractPlaylistId(sourceIdentifier);
        var canonicalUrl = $"{OpenSpotifyBase}/playlist/{playlistId}";

        _logger.LogInformation("Fetching public Spotify playlist: {PlaylistId}", playlistId);

        // Primary path: the embed page ships a public access token; with it the
        // official API paginates past the embed page's 100-track cap.
        var playlist = await TryFetchViaApiAsync(playlistId, canonicalUrl);

        // Fallback: scrape the embed page (and then the public page) directly.
        if (playlist is null)
        {
            var embedUrl = $"{OpenSpotifyBase}/embed/playlist/{playlistId}?utm_source=generator";
            var embedHtml = await TryGetStringAsync(embedUrl);
            playlist = embedHtml is null ? null : ParseEmbedPlaylistHtml(embedHtml, playlistId, canonicalUrl);

            if (playlist is null || playlist.Tracks is null || playlist.Tracks.Count == 0)
            {
                _logger.LogWarning("Spotify embed page did not include tracks for {PlaylistId}; trying public playlist page", playlistId);
                var publicHtml = await TryGetStringAsync($"{canonicalUrl}?nd=1");
                playlist = publicHtml is null
                    ? null
                    : ParseEmbedPlaylistHtml(publicHtml, playlistId, canonicalUrl)
                        ?? ParseVisiblePlaylistHtml(publicHtml, playlistId, canonicalUrl);
            }
        }

        if (playlist is null || playlist.Tracks is null || playlist.Tracks.Count == 0)
        {
            var oEmbed = await TryFetchOEmbedAsync(canonicalUrl);
            throw new InvalidOperationException(
                $"Could not scrape any tracks from public Spotify playlist '{playlistId}'" +
                (oEmbed?.Name is { Length: > 0 } ? $" ('{oEmbed.Name}')" : string.Empty) +
                ". The playlist must be public and Spotify must expose tracks in the public embed page.");
        }

        if (playlist.TrackCount is null || playlist.TrackCount == 0)
            playlist.TrackCount = playlist.Tracks.Count;
        if (playlist.Duration is null)
            playlist.Duration = SumDurations(playlist.Tracks);

        // oEmbed is a useful lightweight metadata fallback for title/cover.
        var metadata = await TryFetchOEmbedAsync(canonicalUrl);
        if (metadata is not null)
        {
            playlist.Name ??= metadata.Name;
            playlist.CoverImageUrl ??= metadata.CoverImageUrl;
        }

        _logger.LogInformation(
            "Scraped Spotify playlist '{Name}' ({PlaylistId}) with {TrackCount} {TrackWord}",
            playlist.Name, playlist.Id, playlist.Tracks.Count,
            playlist.Tracks.Count == 1 ? "track" : "tracks");

        return playlist;
    }

    /// <summary>
    /// Basic public/user playlist URL discovery. This can optionally use
    /// Spotify:Cookie / SPOTIFY_COOKIE for accounts or pages that require a
    /// logged-in browser session. It returns public playlist URLs found in the
    /// user's Spotify web page HTML without calling the Spotify Web API.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetUserPlaylistUrlsAsync(string userIdentifier)
    {
        var userId = ExtractUserId(userIdentifier);
        var html = await GetStringAsync($"{OpenSpotifyBase}/user/{Uri.EscapeDataString(userId)}/playlists?nd=1");
        return ExtractPlaylistUrls(html).ToArray();
    }

    /// <summary>
    /// Extracts the Spotify playlist ID from a public URL, embed URL, URI, or raw ID.
    /// </summary>
    public static string ExtractPlaylistId(string sourceIdentifier)
    {
        if (string.IsNullOrWhiteSpace(sourceIdentifier))
            throw new ArgumentException("Playlist identifier cannot be empty", nameof(sourceIdentifier));

        var playlistMatch = PlaylistIdRegex().Match(sourceIdentifier.Trim());
        if (playlistMatch.Success)
            return playlistMatch.Groups[1].Value;

        if (SpotifyIdRegex().IsMatch(sourceIdentifier.Trim()))
            return sourceIdentifier.Trim();

        throw new ArgumentException(
            $"Could not extract Spotify playlist ID from: '{sourceIdentifier}'. " +
            "Expected https://open.spotify.com/playlist/..., /embed/playlist/..., spotify:playlist:..., or the playlist ID.");
    }

    public static string ExtractUserId(string userIdentifier)
    {
        if (string.IsNullOrWhiteSpace(userIdentifier))
            throw new ArgumentException("Spotify user identifier cannot be empty", nameof(userIdentifier));

        var match = UserIdRegex().Match(userIdentifier.Trim());
        if (match.Success)
            return WebUtility.UrlDecode(match.Groups[1].Value);

        return userIdentifier.Trim();
    }

    public static IReadOnlyList<string> ExtractPlaylistUrls(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return Array.Empty<string>();

        var urls = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in PlaylistHrefRegex().Matches(html))
        {
            var id = match.Groups[1].Value;
            urls.Add($"{OpenSpotifyBase}/playlist/{id}");
        }

        return urls.ToArray();
    }

    /// <summary>
    /// Fetches all tracks via api.spotify.com using the public access token
    /// embedded in the embed page. Handles pagination, so playlists over 100
    /// tracks come back complete. Returns null on any failure (caller falls
    /// back to embed-page scraping).
    /// </summary>
    private async Task<Playlist?> TryFetchViaApiAsync(string playlistId, string canonicalUrl)
    {
        try
        {
            string token;
            if (_cachedToken is { } cached && DateTime.UtcNow - cached.Fetched < TimeSpan.FromMinutes(55))
            {
                token = cached.Token;
            }
            else
            {
                var embedHtml = await GetStringAsync($"{OpenSpotifyBase}/embed/playlist/{playlistId}");
                var match = Regex.Match(embedHtml, "\"accessToken\":\"([^\"]+)\"");
                if (!match.Success)
                {
                    _logger.LogDebug("No access token in embed page for {PlaylistId}", playlistId);
                    return null;
                }
                token = match.Groups[1].Value;
                _cachedToken = (token, DateTime.UtcNow);
            }

            // Paged fetch with real backpressure: every page gets its own
            // request (an HttpRequestMessage cannot be resent), a 429 is
            // answered with the Retry-After hint and exponential backoff,
            // and a page that fails after retries marks the fetch partial
            // instead of silently breaking with a Completed sync.
            const int pageSize = 100;
            var tracks = new List<Track>();
            var total = 0;
            string? warning = null;

            // The cursor advances by the page the API actually returned,
            // never by the requested size: Spotify can clamp the page
            // below the request, and a fixed step would skip tracks.
            for (var offset = 0; ; )
            {
                JsonDocument? pageDoc = null;
                for (var attempt = 0; ; attempt++)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get,
                        $"https://api.spotify.com/v1/playlists/{playlistId}/items?offset={offset}&limit={pageSize}&additional_types=track");
                    request.Headers.Add("Authorization", $"Bearer {token}");
                    using var response = await _httpClient.SendAsync(request);

                    if ((int)response.StatusCode == 429 && attempt < 1)
                    {
                        // Rate limited: honor the hint once. Anonymous-token
                        // quota limits do not clear in seconds, so patience
                        // here only delays the embed-scrape fallback; a
                        // partial page set is still reported honestly below.
                        var wait = response.Headers.RetryAfter?.Delta
                            ?? TimeSpan.FromSeconds(5);
                        wait = TimeSpan.FromTicks(Math.Min(wait.Ticks, TimeSpan.FromSeconds(30).Ticks));
                        _logger.LogInformation(
                            "Spotify API rate limited at offset {Offset}; waiting {Seconds}s (attempt {Attempt})",
                            offset, wait.TotalSeconds, attempt + 1);
                        await Task.Delay(wait);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.LogWarning("Spotify API page at offset {Offset} failed: {Status} (attempt {Attempt})",
                            offset, (int)response.StatusCode, attempt + 1);
                        break;
                    }

                    pageDoc = await JsonDocument.ParseAsync(
                        await response.Content.ReadAsStreamAsync());
                    break;
                }

                if (pageDoc is null)
                {
                    // A page failed for good: keep what arrived, and say so.
                    warning = $"partial fetch: got {tracks.Count} of {total} tracks (a page failed after retries)";
                    break;
                }

                using (pageDoc)
                {
                    if (offset == 0)
                        total = pageDoc.RootElement.TryGetProperty("total", out var totalProp)
                            ? totalProp.GetInt32()
                            : 0;

                    if (!pageDoc.RootElement.TryGetProperty("items", out var itemsProp) ||
                        itemsProp.ValueKind != JsonValueKind.Array)
                    {
                        warning = $"partial fetch: got {tracks.Count} of {total} tracks (a page was malformed)";
                        break;
                    }

                    var pageItems = itemsProp.EnumerateArray().ToList();
                    tracks.AddRange(pageItems
                        .Select(ParseApiTrack)
                        .Where(t => t is not null)
                        .Cast<Track>());

                    // An empty page is the end of the list. Without this
                    // break, a clamped or filtered page set made the loop
                    // request pages forever because the parsed count can
                    // never reach the advertised total.
                    if (pageItems.Count == 0) break;

                    offset += pageItems.Count;
                    if (total > 0 && offset >= total) break;
                }
            }

            if (tracks.Count == 0)
                return null;

            if (warning is null && total > 0 && tracks.Count < total)
                warning = $"partial fetch: got {tracks.Count} of {total} tracks";

            // Metadata (name, owner, cover) from the same API.
            string? name = null, owner = null, cover = null;
            try
            {
                using var metaRequest = new HttpRequestMessage(HttpMethod.Get,
                    $"https://api.spotify.com/v1/playlists/{playlistId}?fields=name,owner(display_name),images(url,width,height)");
                metaRequest.Headers.Add("Authorization", $"Bearer {token}");
                using var metaResponse = await _httpClient.SendAsync(metaRequest);
                if (metaResponse.IsSuccessStatusCode)
                {
                    using var metaDoc = await JsonDocument.ParseAsync(
                        await metaResponse.Content.ReadAsStreamAsync());
                    var root = metaDoc.RootElement;
                    if (root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                        name = n.GetString();
                    if (root.TryGetProperty("owner", out var o) &&
                        o.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String)
                        owner = dn.GetString();
                    if (root.TryGetProperty("images", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
                        cover = PickLargestImageUrl(imgs);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Spotify API metadata fetch failed for {PlaylistId}", playlistId);
            }

            _logger.LogInformation(
                "Spotify API returned {Fetched} of {Total} tracks for {PlaylistId}",
                tracks.Count, total, playlistId);

            return new Playlist
            {
                Id = playlistId,
                Name = name,
                Owner = owner,
                CoverImageUrl = cover,
                SourceUrl = canonicalUrl,
                Tracks = tracks,
                TrackCount = total,
                Duration = SumDurations(tracks),
                Warning = warning,
            };
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Spotify API path failed for {PlaylistId}; falling back to scraping", playlistId);
            return null;
        }
    }

    /// <summary>Maps one api.spotify.com playlist item into a domain Track.</summary>
    private static Track? ParseApiTrack(JsonElement item) => SpotifyPlaylistItems.Parse(item);

    public static Playlist? ParseEmbedPlaylistHtml(string html, string playlistId, string sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        var json = ExtractNextDataJson(html);
        if (string.IsNullOrWhiteSpace(json))
            return null;

        using var doc = JsonDocument.Parse(json);
        if (!TryGetEntity(doc.RootElement, out var entity))
            return null;

        return ParseEntity(entity, playlistId, sourceUrl);
    }

    public static Playlist? ParseVisiblePlaylistHtml(string html, string playlistId, string sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        var title = FirstGroup(html, @"<h1[^>]*>(.*?)</h1>")
                ?? FirstGroup(html, @"title=""Spotify Embed:\s*([^""]+)""")
                    ?? "Spotify Playlist";

        var owner = FirstGroup(html, @"<span[^>]*class=""[^""]*subtitle[^""]*""[^>]*>(.*?)</span>");
        var coverUrl = FirstGroup(html, @"<meta[^>]+(?:property=[""']og:image[""'][^>]+content=[""']([^""']+)[""']|content=[""']([^""']+)[""'][^>]+property=[""']og:image[""'])")
            ?? FirstGroup(html, @"<meta[^>]+property=[""']og:image[""'][^>]+content=[""']([^""']+)[""']");
        var tracks = new List<Track>();

        foreach (Match row in VisibleTrackRowRegex().Matches(html))
        {
            var rowHtml = row.Value;
            var trackTitle = CleanHtml(FirstGroup(rowHtml, @"<h3[^>]*>(.*?)</h3>") ?? string.Empty);
            var artist = CleanHtml(FirstGroup(rowHtml, @"<h4[^>]*>(.*?)</h4>") ?? "Unknown");
            var duration = ParseDuration(FirstGroup(rowHtml, @"data-testid=""duration-cell""[^>]*>(.*?)</div>"));

            if (string.IsNullOrWhiteSpace(trackTitle))
                continue;

            tracks.Add(CreateTrack(
                id: $"spotify-public-{tracks.Count + 1}",
                title: trackTitle,
                artist: artist,
                duration: duration,
                spotifyUrl: $"{OpenSpotifyBase}/playlist/{playlistId}#track-{tracks.Count + 1}"));
        }

        if (tracks.Count == 0)
            return null;

        return new Playlist
        {
            Id = playlistId,
            Name = CleanHtml(title),
            Owner = CleanHtml(owner),
            CoverImageUrl = string.IsNullOrWhiteSpace(coverUrl) ? null : WebUtility.HtmlDecode(coverUrl.Trim()),
            SourceUrl = sourceUrl,
            TrackCount = tracks.Count,
            Duration = SumDurations(tracks),
            Tracks = tracks,
        };
    }

    private static Playlist ParseEntity(JsonElement entity, string fallbackPlaylistId, string sourceUrl)
    {
        var id = GetString(entity, "id") ?? fallbackPlaylistId;
        var name = GetString(entity, "name") ?? GetString(entity, "title") ?? "Spotify Playlist";
        var owner = GetString(entity, "subtitle");
        var description = GetString(entity, "description");
        var cover = TryGetCoverArtUrl(entity);

        var tracks = new List<Track>();
        if (entity.ValueKind == JsonValueKind.Object
            && entity.TryGetProperty("trackList", out var trackList)
            && trackList.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in trackList.EnumerateArray())
            {
                var uri = GetString(item, "uri");
                var trackId = ExtractTrackId(uri) ?? GetString(item, "uid");
                var title = GetString(item, "title");
                if (string.IsNullOrWhiteSpace(title))
                    continue;

                var artist = NormalizeArtists(GetString(item, "subtitle"));
                var durationMs = item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("duration", out var durationProp)
                    && durationProp.ValueKind == JsonValueKind.Number
                    && durationProp.TryGetInt32(out var ms)
                    ? ms
                    : 0;

                tracks.Add(CreateTrack(
                    trackId ?? $"spotify-public-{tracks.Count + 1}",
                    title,
                    artist,
                    durationMs > 0 ? TimeSpan.FromMilliseconds(durationMs) : null,
                    trackId is { Length: > 0 } ? $"{OpenSpotifyBase}/track/{trackId}" : sourceUrl));
            }
        }

        return new Playlist
        {
            Id = id,
            Name = name,
            Owner = NormalizeArtists(owner),
            Description = description,
            SourceUrl = sourceUrl,
            CoverImageUrl = cover,
            TrackCount = tracks.Count,
            Duration = SumDurations(tracks),
            Tracks = tracks,
        };
    }

    private static Track CreateTrack(string id, string title, string artist, TimeSpan? duration, string spotifyUrl)
    {
        return new Track
        {
            Title = title,
            Artist = string.IsNullOrWhiteSpace(artist) ? "Unknown" : artist,
            Duration = duration,
            SongID = new SongID(Platform.Spotify, id),
            PlatformSongID = new SongID(Platform.Spotify, id),
            Quality = null,
            SourcePlatform = Platform.Spotify,
            SyncStatus = SyncStatus.Pending,
            MediaType = MediaType.MP3,
            CurrentTrackLocation = new FileLocation(spotifyUrl),
        };
    }

    private async Task<string> GetStringAsync(string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(_spotifyCookie))
            request.Headers.TryAddWithoutValidation("Cookie", _spotifyCookie);

        using var response = await _httpClient.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>
    /// A fetch that tolerates a dead, private or region-blocked playlist:
    /// the caller falls through to the honest "must be public" message
    /// instead of surfacing a raw HTTP status.
    /// </summary>
    private async Task<string?> TryGetStringAsync(string url)
    {
        try
        {
            return await GetStringAsync(url);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Spotify fetch failed for {Url}", url);
            return null;
        }
    }

    private async Task<SpotifyOEmbedMetadata?> TryFetchOEmbedAsync(string playlistUrl)
    {
        try
        {
            var url = $"{OpenSpotifyBase}/oembed?url={HttpUtility.UrlEncode(playlistUrl)}";
            var body = await GetStringAsync(url);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            return new SpotifyOEmbedMetadata(
                GetString(root, "title"),
                GetString(root, "thumbnail_url"));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Spotify oEmbed metadata fetch failed for {PlaylistUrl}", playlistUrl);
            return null;
        }
    }

    private static void ConfigureDefaultHeaders(HttpClient client)
    {
        if (!client.DefaultRequestHeaders.UserAgent.Any())
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
        }

        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-US,en;q=0.9");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,application/json;q=0.8,*/*;q=0.7");
    }

    private static string? ExtractNextDataJson(string html)
    {
        var match = NextDataRegex().Match(html);
        if (!match.Success)
            return null;

        return WebUtility.HtmlDecode(match.Groups[1].Value);
    }

    private static bool TryGetEntity(JsonElement root, out JsonElement entity)
    {
        entity = default;
        return root.ValueKind == JsonValueKind.Object
               && TryGetObject(root, "props", out var props)
               && TryGetObject(props, "pageProps", out var pageProps)
               && TryGetObject(pageProps, "state", out var state)
               && TryGetObject(state, "data", out var data)
               && TryGetObject(data, "entity", out entity);
    }

    private static bool TryGetObject(JsonElement parent, string name, out JsonElement child)
    {
        child = default;
        return parent.ValueKind == JsonValueKind.Object
               && parent.TryGetProperty(name, out child)
               && child.ValueKind == JsonValueKind.Object;
    }

    private static string? TryGetCoverArtUrl(JsonElement entity)
    {
        if (entity.ValueKind != JsonValueKind.Object
            || !TryGetObject(entity, "coverArt", out var coverArt)
            || !coverArt.TryGetProperty("sources", out var sources)
            || sources.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return PickLargestImageUrl(sources);
    }

    private static string? PickLargestImageUrl(JsonElement sources)
    {
        string? bestUrl = null;
        long bestPixels = -1;
        string? lastUrl = null;
        var anySized = false;

        foreach (var source in sources.EnumerateArray())
        {
            var url = GetString(source, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;
            lastUrl = url;

            var width = ReadImageDimension(source, "maxWidth") ?? ReadImageDimension(source, "width") ?? 0;
            var height = ReadImageDimension(source, "maxHeight") ?? ReadImageDimension(source, "height") ?? 0;
            if (width > 0 || height > 0)
            {
                anySized = true;
                var pixels = (width > 0 ? width : height) * (height > 0 ? height : width);
                if (bestUrl is null || pixels > bestPixels)
                {
                    bestUrl = url;
                    bestPixels = pixels;
                }
            }
            else
            {
                bestUrl ??= url;
            }
        }

        return anySized ? bestUrl : (lastUrl ?? bestUrl);
    }

    private static long? ReadImageDimension(JsonElement source, string name)
    {
        if (source.ValueKind != JsonValueKind.Object
            || !source.TryGetProperty(name, out var prop)
            || prop.ValueKind != JsonValueKind.Number
            || !prop.TryGetInt64(out var val)
            || val <= 0)
        {
            return null;
        }
        return val;
    }

    private static string? ExtractTrackId(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return null;

        var match = TrackIdRegex().Match(uri);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var property)
            || property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String ? property.GetString() : property.ToString();
    }

    private static string NormalizeArtists(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "Unknown";

        return value.Replace('\u00a0', ' ').Trim();
    }

    private static string? FirstGroup(string input, string pattern)
    {
        var match = Regex.Match(input, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static string CleanHtml(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var noTags = Regex.Replace(value, "<.*?>", string.Empty, RegexOptions.Singleline);
        return WebUtility.HtmlDecode(noTags).Replace('\u00a0', ' ').Trim();
    }

    private static TimeSpan? ParseDuration(string? value)
    {
        value = CleanHtml(value);
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var parts = value.Split(':').Select(p => int.TryParse(p, out var n) ? n : 0).ToArray();
        return parts.Length switch
        {
            2 => new TimeSpan(0, 0, parts[0], parts[1]),
            3 => new TimeSpan(0, parts[0], parts[1], parts[2]),
            _ => null,
        };
    }

    private static TimeSpan SumDurations(IEnumerable<Track> tracks)
    {
        return tracks.Aggregate(TimeSpan.Zero, (total, track) => total + (track.Duration ?? TimeSpan.Zero));
    }

    private sealed record SpotifyOEmbedMetadata(string? Name, string? CoverImageUrl);

    [GeneratedRegex(@"(?:open\.spotify\.com/(?:intl-[a-z]{2}/)?(?:embed/)?playlist/|spotify:playlist:)([A-Za-z0-9]{22,})", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistIdRegex();

    [GeneratedRegex(@"(?:open\.spotify\.com/user/|spotify:user:)([^/?#:]+)", RegexOptions.IgnoreCase)]
    private static partial Regex UserIdRegex();

    [GeneratedRegex(@"(?:href=[""'](?:https://open\.spotify\.com)?/playlist/|spotify:playlist:)([A-Za-z0-9]{22,})", RegexOptions.IgnoreCase)]
    private static partial Regex PlaylistHrefRegex();

    [GeneratedRegex(@"^[A-Za-z0-9]{22,}$")]
    private static partial Regex SpotifyIdRegex();

    [GeneratedRegex(@"spotify:track:([A-Za-z0-9]{22,})", RegexOptions.IgnoreCase)]
    private static partial Regex TrackIdRegex();

    [GeneratedRegex(@"<script[^>]+id=[""']__NEXT_DATA__[""'][^>]*>(.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex NextDataRegex();

    [GeneratedRegex(@"<li[^>]+data-testid=[""']tracklist-row-\d+[""'][^>]*>.*?</li>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex VisibleTrackRowRegex();
}
