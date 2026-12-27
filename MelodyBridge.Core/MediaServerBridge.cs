namespace MelodyBridge.Core;

/// <summary>
/// Scheduling priority for the shared download throttle and API queue.
/// Manual downloads and regular playlist syncs always run ahead of
/// background discovery prefetches.
/// </summary>
public enum DownloadPriority
{
    High = 0,
    Normal = 1,
    Low = 2,
}

public static class DownloadPriorities
{
    public const string High = "high";
    public const string Normal = "normal";
    public const string Low = "low";

    public static string Normalize(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "high" or "manual" or "user" => High,
            "low" or "background" or "prefetch" or "autoplay" => Low,
            _ => Normal,
        };

    public static DownloadPriority Parse(string? value) =>
        Normalize(value) switch
        {
            High => DownloadPriority.High,
            Low => DownloadPriority.Low,
            _ => DownloadPriority.Normal,
        };
}

/// <summary>
/// The built-in playlists MelodyBridge owns. Downloads is one row in the
/// normal playlist table, so every existing query, sync mode and publish
/// rule keeps working on it; the flag only protects it from deletion and
/// rename, and the page adds the cleanup settings.
/// </summary>
public static class SystemPlaylists
{
    /// <summary>Stable id of the built-in Downloads playlist.</summary>
    public const string DownloadsId = "system-downloads";

    /// <summary>Display name of the built-in Downloads playlist.</summary>
    public const string DownloadsName = "Downloads";

    /// <summary>Marker source URL; no source provider can fetch it.</summary>
    public const string DownloadsSourceUrl = "melodybridge:downloads";

    /// <summary>Default quality: Opus via yt-dlp so Downloads uses the widest catalog without straining community mirrors.</summary>
    public const string DownloadsQuality = "opus";

    /// <summary>Default preferred downloader plugin id for the built-in Downloads playlist.</summary>
    public const string DownloadsPreferredDownloaderId = "ytdlp";

    /// <summary>Default retention in days; zero means no day-based cleanup.</summary>
    public const int DownloadsRetentionDays = 14;

    /// <summary>Default size cap in GB; zero means no size-based cleanup.</summary>
    public const double DownloadsMaxGigabytes = 10;

    /// <summary>Stable id of the built-in Liked Songs playlist.</summary>
    public const string LikedId = "system-liked";

    /// <summary>Display name of the built-in Liked Songs playlist.</summary>
    public const string LikedName = "Liked Songs";

    /// <summary>Marker source URL; no source provider can fetch it directly.</summary>
    public const string LikedSourceUrl = "melodybridge:liked";

    /// <summary>Fallback quality when the app-wide default is not set.</summary>
    public const string LikedQuality = "preset:high";
}

/// <summary>
/// Where a track row came from. Source rows are the platform snapshot;
/// MediaServer rows were added by the 2-way sync; Local rows were added
/// by a manual download. The last two are pinned and survive a Mirror
/// refresh that no longer lists them.
/// </summary>
public static class TrackOrigins
{
    public const string MediaServer = "MediaServer";
    public const string Local = "Local";
    public const string Api = "Api";
    public const string Source = "Source";

    /// <summary>True for an origin the app owns and pins through a Mirror refresh.</summary>
    public static bool IsPinned(string? origin)
        => origin is MediaServer or Local or Api;
}

/// <summary>
/// One audio item read from a media server, independent of the server
/// protocol. The poller compares these against the local playlist rows.
/// </summary>
public record MediaServerLibraryTrack(
    string ItemId,
    string? Title,
    string? Artist,
    string? Album,
    TimeSpan? Duration,
    string? Path,
    string? Isrc,
    string? RecordingMbid,
    bool IsFavorite);

/// <summary>
/// One complete or partial read of a server list. Complete is false when a
/// page failed, a request failed or the total count says items are missing.
/// The poller only removes local rows after a complete read.
/// </summary>
public sealed record MediaServerLibraryRead(
    IReadOnlyList<MediaServerLibraryTrack> Tracks, bool Complete);

/// <summary>
/// Reads favorites and playlists from a media server for the 2-way sync,
/// and asks the server to rescan a library folder after a file change.
/// Implemented once per protocol in Infrastructure.
/// </summary>
public interface IMediaServerLibraryReader
{
    /// <summary>Server kind this reader speaks: "Jellyfin" or "Subsonic".</summary>
    string Kind { get; }

    /// <summary>Every favorite audio item for the connection's user.</summary>
    Task<IReadOnlyList<MediaServerLibraryTrack>> GetFavoriteTracksAsync(
        MediaServerConnection connection, CancellationToken ct = default);

    /// <summary>Every item of one server playlist, matched by its name.</summary>
    Task<IReadOnlyList<MediaServerLibraryTrack>> GetPlaylistTracksAsync(
        MediaServerConnection connection, string playlistName, CancellationToken ct = default);

    /// <summary>Favorites with an explicit completeness flag.</summary>
    Task<MediaServerLibraryRead> ReadFavoritesAsync(
        MediaServerConnection connection, CancellationToken ct = default);

    /// <summary>One server playlist with an explicit completeness flag.</summary>
    Task<MediaServerLibraryRead> ReadPlaylistAsync(
        MediaServerConnection connection, string playlistName, CancellationToken ct = default);

    /// <summary>Waits until the server can resolve one path. Used after an
    /// upgrade so a republish never runs before the scan has indexed the
    /// new file.</summary>
    Task<bool> WaitForPathAsync(
        MediaServerConnection connection, string path, TimeSpan timeout,
        CancellationToken ct = default);

    /// <summary>Asks the server to rescan its library. Best effort: a server
    /// that cannot scan reports false, never a thrown poller.</summary>
    Task<bool> TriggerScanAsync(
        MediaServerConnection connection, CancellationToken ct = default);
}

/// <summary>
/// A media-server client that can move one favorite to a new local file
/// without publishing a playlist. The Liked Songs fallback uses this after
/// an upgrade so no real "Liked Songs" playlist appears on the server.
/// </summary>
public interface IMediaServerFavoriteWriter
{
    string Kind { get; }

    Task<bool> SetFavoriteAsync(
        MediaServerConnection connection, string localPath, Track track,
        IReadOnlyDictionary<string, string> pathRemap, CancellationToken ct = default);
}

/// <summary>
/// Resolves the reader for a stored server kind ("Jellyfin", "Subsonic",
/// "Navidrome"), with the same kind aliases the sync plugins use.
/// </summary>
public interface IMediaServerLibraryReaderFactory
{
    IMediaServerLibraryReader? For(string? kind);
}
