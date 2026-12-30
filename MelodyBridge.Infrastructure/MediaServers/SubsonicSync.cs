using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MelodyBridge.Core;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.MediaServers;

/// <summary>
/// Pushes a playlist into any Subsonic/OpenSubsonic server: Navidrome,
/// gonic, Airsonic-Advanced, Ampache, Funkwhale, Nextcloud Music.
/// Auth is username + salted-md5 token (t=md5(password+salt)), so the
/// password never travels in the clear. Tracks are resolved by searching
/// title/artist (search3) and matching the song the way the UI does;
/// playlists are created with repeated songId parameters and, when the
/// name already exists, the existing playlist is updated instead of
/// duplicated. Liked tracks get starred (the Subsonic "favorite" heart).
/// </summary>
public class SubsonicSync : IMediaServerSync, IMediaServerFavoriteWriter
{
    private const string ClientName = "melodybridge";
    private const string ApiVersion = "1.16.1";

    private readonly HttpClient _http;
    private readonly ILogger<SubsonicSync> _logger;
    private readonly INavidromeSettings _settings;
    public string Name => "Subsonic";
    public string Kind => MediaServerKinds.Subsonic;

    public async Task<bool> SetFavoriteAsync(
        MediaServerConnection connection, string localPath, Track track,
        IReadOnlyDictionary<string, string> pathRemap, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(track.Title)) return false;
        var options = new PlaylistOutputOptions(
            "", false,
            new Dictionary<string, string>(pathRemap, StringComparer.Ordinal),
            connection);
        var lookupPath = JellyfinSync.RemapPath(localPath, options);
        if (lookupPath is null) return false;
        var id = await ResolveSongIdAsync(
            connection.BaseUrl, connection.UserId ?? "", connection.ApiKey,
            lookupPath, track, allowMetadataFallback: true, ct);
        if (id is null) return false;
        return await StarAsync(
            connection.BaseUrl, connection.UserId ?? "", connection.ApiKey,
            new List<string> { id }, ct);
    }

    private readonly AsyncLocal<MediaServerSyncReport?> _lastReport = new();
    private MediaServerSyncReport? _lastReportFallback;

    // The AsyncLocal keeps concurrent syncs on separate flows apart. The
    // fallback covers the caller that awaits a sync and then reads the
    // report on its own flow, where the AsyncLocal value set inside the
    // sync is not visible.
    public MediaServerSyncReport? LastReport
    {
        get => _lastReport.Value ?? _lastReportFallback;
        private set
        {
            _lastReport.Value = value;
            _lastReportFallback = value;
        }
    }

    public SubsonicSync(HttpClient http, ILogger<SubsonicSync> logger, INavidromeSettings settings)
    {
        _http = http;
        _logger = logger;
        _settings = settings;
    }

    private async Task<(string BaseUrl, string Username, string Password)> ConnectionAsync(
        PlaylistOutputOptions options, CancellationToken ct)
    {
        if (options.MediaServerConnection is { } conn)
        {
            // Per-job override: UserId carries the Subsonic username.
            return (conn.BaseUrl, conn.UserId ?? "", conn.ApiKey);
        }
        return (await _settings.GetBaseUrlAsync(ct),
            await _settings.GetUsernameAsync(ct),
            await _settings.GetPasswordAsync(ct));
    }

    /// <summary>Builds the /rest URL with Subsonic auth parameters for one call.</summary>
    private string AuthUrl(string baseUrl, string username, string password, string endpoint, string extra = "")
    {
        var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        var token = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(password + salt))).ToLowerInvariant();
        return $"{NormalizeBaseUrl(baseUrl).TrimEnd('/')}/rest/{endpoint}?u={Uri.EscapeDataString(username)}" +
               $"&t={token}&s={salt}&v={ApiVersion}&c={ClientName}&f=json{extra}";
    }

    private async Task<JsonElement> GetJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        // Clone: the element outlives the disposed document.
        var root = doc.RootElement.GetProperty("subsonic-response").Clone();
        if (root.GetProperty("status").GetString() == "failed")
        {
            var err = root.TryGetProperty("error", out var e) && e.TryGetProperty("message", out var m)
                ? m.GetString() : "unknown Subsonic error";
            throw new InvalidOperationException($"Subsonic API error: {err}");
        }
        return root;
    }

    public async Task SyncPlaylistAsync(Playlist playlist, PlaylistOutputOptions options, CancellationToken ct = default)
    {
        if (playlist?.Name == null) throw new ArgumentException("Playlist needs a name");

        var (baseUrl, username, password) = await ConnectionAsync(options, ct);

        var songIds = new List<string>();
        var likedIds = new List<string>();
        var seenLikedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unresolved = new List<string>();

        if (playlist.Tracks != null)
        {
            foreach (var track in playlist.Tracks)
            {
                var lookupPath = JellyfinSync.RemapPath(track.CurrentTrackLocation?.Path, options);
                if (lookupPath is null)
                {
                    _logger.LogDebug("No path available for track {title}, skipping lookup", track.Title);
                    continue;
                }

                var id = await ResolveSongIdAsync(
                    baseUrl, username, password, lookupPath, track,
                    options.AllowMetadataFallback, ct);
                if (id is null)
                {
                    _logger.LogInformation("Could not resolve item for path {path}", lookupPath);
                    unresolved.Add(lookupPath);
                    continue;
                }
                songIds.Add(id);
                if (track.IsLiked && seenLikedIds.Add(id))
                {
                    likedIds.Add(id);
                }
            }
        }

        await UpsertPlaylistAsync(baseUrl, username, password, playlist.Name, songIds, unresolved, ct);
        await StarAsync(baseUrl, username, password, likedIds, ct);
    }

    /// <summary>
    /// Resolves one track to a Subsonic song id via search3 by title
    /// (artist as tie-breaker). Subsonic servers build the path field from
    /// metadata, so path matching is unreliable; title+artist is what they
    /// index themselves.
    /// </summary>
    private async Task<string?> ResolveSongIdAsync(
        string baseUrl, string username, string password, string lookupPath, Track track,
        bool allowMetadataFallback, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(track.Title)) return null;
        try
        {
            var query = string.IsNullOrEmpty(track.Artist)
                ? track.Title
                : $"{track.Artist} {track.Title}";
            var url = AuthUrl(baseUrl, username, password, "search3",
                $"&query={Uri.EscapeDataString(query)}&artistCount=0&albumCount=0&songCount=20");
            var root = await GetJsonAsync(url, ct);
            if (!root.TryGetProperty("searchResult3", out var result)
                || !result.TryGetProperty("song", out var songs))
                return null;

            string? best = null;
            foreach (var song in songs.EnumerateArray())
            {
                var title = song.GetProperty("title").GetString()?.Trim();
                if (!string.Equals(title, track.Title?.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                var artist = song.TryGetProperty("artist", out var a) ? a.GetString()?.Trim() : null;
                if (!string.IsNullOrWhiteSpace(track.Artist) && !ArtistsMatch(artist, track.Artist))
                    continue;

                // Archive-source targets must resolve the exact file, not
                // the first song with the same title and artist.
                if (!allowMetadataFallback)
                {
                    var serverPath = song.TryGetProperty("path", out var p) ? p.GetString() : null;
                    if (!PathMatches(serverPath, lookupPath)) continue;
                }

                best = song.GetProperty("id").GetString();
                break;
            }
            return best;
        }
        catch (Exception ex) { _logger.LogDebug(ex, "Subsonic search failed for {title}", track.Title); }
        return null;
    }

    /// <summary>True when the server's song path names the same file. An
    /// archive source must match exactly: a suffix match can name the
    /// primary when the archive path shares the primary's tail, and that
    /// would silently publish the wrong file. Use a path remap when the
    /// server reports a different root.</summary>
    private static bool PathMatches(string? serverPath, string localPath)
    {
        if (string.IsNullOrWhiteSpace(serverPath) || string.IsNullOrWhiteSpace(localPath))
            return false;
        var server = NormalizePath(serverPath);
        var local = NormalizePath(localPath);
        return string.Equals(server, local, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizePath(string path)
        => path.Trim().Replace('\\', '/').TrimEnd('/');

    /// <summary>Creates the named playlist, or replaces an existing one's tracks.</summary>
    private async Task UpsertPlaylistAsync(string baseUrl, string username, string password, string name,
        List<string> songIds, List<string> unresolved, CancellationToken ct)
    {
        try
        {
            // Subsonic createPlaylist with an existing name duplicates it; find ours first.
            string? existingId = null;
            var listsUrl = AuthUrl(baseUrl, username, password, "getPlaylists");
            var listsRoot = await GetJsonAsync(listsUrl, ct);
            if (listsRoot.TryGetProperty("playlists", out var lists)
                && lists.TryGetProperty("playlist", out var items))
            {
                foreach (var row in items.EnumerateArray())
                {
                    var rowName = row.GetProperty("name").GetString()?.Trim();
                    if (string.Equals(rowName, name.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        existingId = row.GetProperty("id").GetString();
                        break;
                    }
                }
            }

            // Nothing resolved while tracks were offered: a remap rule, a
            // moved mount or a re-scanned library made the whole playlist
            // foreign. createPlaylist by playlist id with no songs
            // replaces the remote list with nothing, so the run fails and
            // the playlist stays as it is. The lookup above runs first so
            // a server or auth error still surfaces as the cause.
            if (songIds.Count == 0 && unresolved.Count > 0)
            {
                _logger.LogWarning(
                    "Subsonic sync for '{Name}': no track resolved out of {Unresolved}; playlist left untouched",
                    name, unresolved.Count);
                LastReport = new MediaServerSyncReport(0, unresolved.ToArray(), null,
                    $"no track resolved ({unresolved.Count} failed); playlist left untouched",
                    Succeeded: false);
                return;
            }

            if (existingId is not null)
            {
                // createPlaylist with playlistId replaces the whole list (upsert-by-id).
                var songParams = string.Concat(songIds.Select(id => $"&songId={Uri.EscapeDataString(id)}"));
                var updateUrl = AuthUrl(baseUrl, username, password, "createPlaylist",
                    $"&playlistId={Uri.EscapeDataString(existingId)}{songParams}");
                await GetJsonAsync(updateUrl, ct);
                LastReport = new MediaServerSyncReport(songIds.Count, unresolved.ToArray(),
                    existingId, "Updated existing playlist");
                return;
            }

            var createParams = string.Concat(songIds.Select(id => $"&songId={Uri.EscapeDataString(id)}"));
            var createUrl = AuthUrl(baseUrl, username, password, "createPlaylist",
                $"&name={Uri.EscapeDataString(name)}{createParams}");
            var root = await GetJsonAsync(createUrl, ct);
            var id = root.TryGetProperty("playlist", out var pl) && pl.TryGetProperty("id", out var pid)
                ? pid.GetString() : null;
            LastReport = new MediaServerSyncReport(songIds.Count, unresolved.ToArray(),
                id, "Created playlist");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to call the Subsonic API to upsert playlist");
            LastReport = new MediaServerSyncReport(songIds.Count, unresolved.ToArray(),
                null, $"Error: {ex.Message}", Succeeded: false);
        }
    }

    /// <summary>Stars liked songs (the Subsonic favorite heart), skipping already-starred IDs.</summary>
    private async Task<bool> StarAsync(string baseUrl, string username, string password, List<string> likedIds, CancellationToken ct)
    {
        if (likedIds.Count == 0) return true;
        var alreadyStarred = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var starredRoot = await GetJsonAsync(AuthUrl(baseUrl, username, password, "getStarred2", ""), ct);
            if (starredRoot.TryGetProperty("starred2", out var starred2)
                && starred2.TryGetProperty("song", out var songs)
                && songs.ValueKind == JsonValueKind.Array)
            {
                foreach (var song in songs.EnumerateArray())
                {
                    if (song.TryGetProperty("id", out var idProp) && idProp.GetString() is { Length: > 0 } existingId)
                        alreadyStarred.Add(existingId);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Subsonic getStarred2 pre-check failed; proceeding to star all candidates");
        }

        var toStar = likedIds.Where(id => !alreadyStarred.Contains(id)).ToList();
        var starred = alreadyStarred.Intersect(likedIds, StringComparer.Ordinal).Count();
        foreach (var id in toStar)
        {
            try
            {
                await GetJsonAsync(AuthUrl(baseUrl, username, password, "star", $"&id={Uri.EscapeDataString(id)}"), ct);
                starred++;
            }
            catch (Exception ex) { _logger.LogDebug(ex, "Subsonic star failed for {id}", id); }
        }
        if (toStar.Count > 0)
            _logger.LogInformation("Starred {Starred}/{Total} liked songs on the Subsonic server ({Skipped} already starred)", starred, likedIds.Count, likedIds.Count - toStar.Count);
        return starred >= likedIds.Count;
    }

    private static bool ArtistsMatch(string? serverArtist, string? localArtist)
    {
        if (string.IsNullOrWhiteSpace(localArtist)) return true;
        if (string.IsNullOrWhiteSpace(serverArtist)) return false;
        if (string.Equals(serverArtist.Trim(), localArtist.Trim(), StringComparison.OrdinalIgnoreCase))
            return true;
        var serverParts = serverArtist.Split(new[] { ',', ';', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var localParts = localArtist.Split(new[] { ',', ';', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return serverParts.Any(sp => localParts.Any(lp => string.Equals(sp, lp, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Subsonic URLs need a scheme; default to plain http.</summary>
    internal static string NormalizeBaseUrl(string baseUrl)
    {
        var url = (baseUrl ?? "").Trim().TrimEnd('/');
        return url.Contains("://") ? url : "http://" + url;
    }
}
