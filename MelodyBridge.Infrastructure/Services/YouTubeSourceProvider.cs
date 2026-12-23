using System.Text.Json;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Downloaders;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// ISourceProvider implementation for YouTube and YouTube Music.
/// Uses yt-dlp (via the shared YtDlpProcess helper) to fetch full playlist
/// track listings, including playlists longer than 100 tracks.
/// </summary>
public class YouTubeSourceProvider : ISourceProvider
{
    private readonly ILogger<YouTubeSourceProvider> _logger;

    public string Name => "YouTube";
    public Platform Platform => Platform.YouTubeMusic;

    public bool CanHandle(string sourceIdentifier)
        => !string.IsNullOrWhiteSpace(sourceIdentifier)
           && (sourceIdentifier.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)
               || sourceIdentifier.Contains("youtu.be", StringComparison.OrdinalIgnoreCase)
               || sourceIdentifier.StartsWith("PL", StringComparison.Ordinal)
               || sourceIdentifier.StartsWith("OL", StringComparison.Ordinal)
               || sourceIdentifier.StartsWith("LL", StringComparison.Ordinal)
               || sourceIdentifier.StartsWith("RD", StringComparison.Ordinal));

    public YouTubeSourceProvider(ILogger<YouTubeSourceProvider> logger)
    {
        _logger = logger;
    }

    public async Task<Playlist> GetPlaylistAsync(string sourceIdentifier)
    {
        var url = sourceIdentifier.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? sourceIdentifier
            : $"https://www.youtube.com/playlist?list={sourceIdentifier}";

        _logger.LogInformation("Fetching YouTube playlist: {Url}", url);

        // yt-dlp talks to a third-party endpoint that hiccups; one retry
        // turns a transient failure into a slow fetch instead of a failed
        // sync.
        var (exitCode, stdout, stderr) = await FetchPlaylistJsonAsync(url);
        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            _logger.LogWarning("yt-dlp playlist fetch failed (exit {Code}): {Error}; retrying once",
                exitCode, Truncate(stderr));
            // A bot-checked extraction stays refused for a short window;
            // the shared cooldown gives the retry a real chance.
            var wait = YtDlpProcess.IsBotCheckFailure(stderr)
                ? YtDlpProcess.BotCheckCooldown
                : TimeSpan.FromSeconds(2);
            await Task.Delay(wait);
            (exitCode, stdout, stderr) = await FetchPlaylistJsonAsync(url);
        }

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            _logger.LogError("yt-dlp failed twice (exit {Code}): {Error}", exitCode, stderr);
            throw new InvalidOperationException($"Failed to fetch playlist after a retry: {Truncate(stderr)}");
        }

        var playlist = ParsePlaylistJson(stdout, url);
        _logger.LogInformation("Fetched YouTube playlist '{Title}' with {Count} tracks",
            playlist.Name, playlist.Tracks?.Count ?? 0);
        return playlist;
    }

    private static Task<(int exit, string stdout, string stderr)> FetchPlaylistJsonAsync(string url)
        => YtDlpProcess.RunAsync(new[]
        {
            "--flat-playlist",
            "--dump-single-json",
            "--no-warnings",
            "--skip-download",
            url,
        }, TimeSpan.FromMinutes(3), CancellationToken.None);

    /// <summary>
    /// Maps yt-dlp's flat-playlist JSON into a Playlist: title, channel,
    /// description, cover and one Track per usable entry. Internal so the
    /// offline tests pin the mapping against a real response shape.
    /// </summary>
    internal static Playlist ParsePlaylistJson(string stdout, string url)
        => ParseFlatPlaylist(stdout, url, Platform.YouTubeMusic,
            id => $"https://www.youtube.com/watch?v={id}");

    /// <summary>
    /// The shared flat-playlist mapping: the same yt-dlp shape feeds the
    /// YouTube and SoundCloud providers, so only the platform and the
    /// fallback location differ.
    /// </summary>
    internal static Playlist ParseFlatPlaylist(
        string stdout, string url, Platform platform, Func<string, string> location,
        Func<JsonElement, bool>? entryFilter = null)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(stdout);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("yt-dlp returned unreadable JSON for the playlist", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            var title = GetString(root, "title") ?? "Unknown playlist";
            var channel = GetString(root, "channel") ?? GetString(root, "uploader");
            var description = GetString(root, "description");
            var cover = PickThumbnail(root);

            var tracks = new List<Track>();
            if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in entries.EnumerateArray())
                {
                    // Unavailable videos arrive as null stubs or without an id.
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var id = GetString(entry, "id");
                    if (string.IsNullOrEmpty(id)) continue;
                    if (entryFilter is not null && !entryFilter(entry)) continue;

                    TimeSpan? duration = entry.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number
                        ? TimeSpan.FromSeconds(d.GetDouble())
                        : null;

                    // The entry's own URL wins when yt-dlp provides one
                    // (SoundCloud track pages); otherwise the caller's
                    // pattern builds it from the id.
                    var entryUrl = GetString(entry, "webpage_url") ?? GetString(entry, "url");
                    var trackUrl = !string.IsNullOrWhiteSpace(entryUrl)
                        && entryUrl!.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? entryUrl
                        : location(id);

                    var rawArtist = GetString(entry, "uploader")
                        ?? GetString(entry, "channel");
                    var artist = platform == Platform.YouTubeMusic
                        ? YouTubeChannelCleaner.Clean(rawArtist)
                        : rawArtist?.Trim() ?? string.Empty;

                    tracks.Add(new Track
                    {
                        Title = GetString(entry, "title") ?? "Unknown",
                        Artist = string.IsNullOrWhiteSpace(artist) ? "Unknown" : artist,
                        Duration = duration,
                        SongID = new SongID(platform, id),
                        PlatformSongID = new SongID(platform, id),
                        SourcePlatform = platform,
                        SyncStatus = SyncStatus.Pending,
                        MediaType = MediaType.MP3,
                        CurrentTrackLocation = new FileLocation(trackUrl),
                    });
                }
            }

            return new Playlist
            {
                Id = GetPlaylistId(url),
                Name = title,
                Owner = channel,
                Description = description,
                CoverImageUrl = cover,
                SourceUrl = url,
                Tracks = tracks,
                TrackCount = tracks.Count,
            };
        }
    }

    private static string Truncate(string? text)
        => string.IsNullOrWhiteSpace(text) ? "no error output"
            : text.Length <= 300 ? text : text[..300] + "...";

    /// <summary>
    /// Picks the best playlist cover from a yt-dlp --dump-single-json doc:
    /// the tallest entry of the root "thumbnails" array, else the root
    /// "thumbnail" string, else the first entry's thumbnail. Null when the
    /// doc exposes no thumbnail at all.
    /// </summary>
    internal static string? PickThumbnail(JsonElement root)
    {
        var fromArray = PickFromThumbnailsArray(root);
        if (!string.IsNullOrWhiteSpace(fromArray)) return fromArray;

        var single = GetString(root, "thumbnail");
        if (!string.IsNullOrWhiteSpace(single)) return single;

        if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in entries.EnumerateArray())
            {
                var entryFromArray = PickFromThumbnailsArray(entry);
                if (!string.IsNullOrWhiteSpace(entryFromArray)) return entryFromArray;
                var entryThumb = GetString(entry, "thumbnail");
                if (!string.IsNullOrWhiteSpace(entryThumb)) return entryThumb;
            }
        }

        return null;
    }

    private static string? PickFromThumbnailsArray(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object
            || !node.TryGetProperty("thumbnails", out var thumbs)
            || thumbs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? best = null;
        long bestScore = -1;
        var index = 0;
        foreach (var t in thumbs.EnumerateArray())
        {
            var url = GetString(t, "url");
            if (string.IsNullOrWhiteSpace(url)) continue;

            var width = ReadInt(t, "width");
            var height = ReadInt(t, "height");
            long score;
            if (height > 0 && width > 0)
                score = (long)width * height + 10_000;
            else if (height > 0)
                score = (long)height * height + 10_000;
            else if (width > 0)
                score = (long)width * width + 10_000;
            else
                score = ScoreByUrlHint(url, index);

            if (score >= bestScore)
            {
                bestScore = score;
                best = url;
            }
            index++;
        }
        return best;

        static int ReadInt(JsonElement el, string prop)
            => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetInt32()
                : 0;

        static long ScoreByUrlHint(string url, int idx)
        {
            if (url.Contains("maxresdefault", StringComparison.OrdinalIgnoreCase)) return 2_000 + idx;
            if (url.Contains("sddefault", StringComparison.OrdinalIgnoreCase)) return 1_500 + idx;
            if (url.Contains("hqdefault", StringComparison.OrdinalIgnoreCase)) return 1_200 + idx;
            if (url.Contains("t500x500", StringComparison.OrdinalIgnoreCase)) return 1_400 + idx;
            if (url.Contains("mqdefault", StringComparison.OrdinalIgnoreCase)) return 800 + idx;
            return 100 + idx;
        }
    }

    /// <summary>Extracts the list= parameter as the stable playlist ID.</summary>
    internal static string GetPlaylistId(string url)
    {
        var marker = "list=";
        var idx = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return url;
        var rest = url[(idx + marker.Length)..];
        var amp = rest.IndexOf('&');
        return amp >= 0 ? rest[..amp] : rest;
    }

    private static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var v)
           && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
