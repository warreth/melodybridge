using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Application.Services;

/// <summary>
/// One song download outside a playlist: a search across every enabled
/// plugin, a hand-picked candidate, or a direct link. The download itself
/// goes through the same manager and plugins as a playlist track, so the
/// audio sanity and MELODY_ID tag still apply; the extra work here is
/// naming and tagging the file for a library that has no track row yet.
/// </summary>
public sealed class ManualDownloadService
{
    private readonly IDownloadManager _downloads;
    private readonly IDownloaderRegistry _registry;
    private readonly IUrlMetadataResolver _metadata;
    private readonly ILogger<ManualDownloadService> _logger;
    private readonly DownloadThrottle? _throttle;
    private readonly SettingsStore? _settings;
    private readonly IServiceScopeFactory? _scopes;

    public ManualDownloadService(
        IDownloadManager downloads,
        IDownloaderRegistry registry,
        IUrlMetadataResolver metadata,
        ILogger<ManualDownloadService> logger,
        DownloadThrottle? throttle = null,
        SettingsStore? settings = null,
        IServiceScopeFactory? scopes = null)
    {
        _downloads = downloads;
        _registry = registry;
        _metadata = metadata;
        _logger = logger;
        _throttle = throttle;
        _settings = settings;
        _scopes = scopes;
    }

    /// <summary>
    /// Every candidate the enabled plugins offer for "Artist - Title" or
    /// a bare title, streamed as each plugin answers. No acceptance gate:
    /// the human is the gate here.
    /// </summary>
    public Task<SourceSearchOutcome> SearchAsync(
        string rawQuery, DownloadQuality quality,
        Action<DownloadCandidate>? onCandidate = null, CancellationToken ct = default)
    {
        var (artist, title) = ParseQuery(rawQuery);
        if (title.Length == 0)
        {
            return Task.FromResult(new SourceSearchOutcome(
                Array.Empty<DownloadCandidate>(), Array.Empty<SourceSearchProblem>()));
        }

        return _downloads.SearchCandidatesDetailedAsync(
            new TrackQuery(artist, title, quality), onCandidate, ct);
    }

    /// <summary>
    /// The exact source facts for one candidate, for the picker's quality
    /// line. Best effort: a plugin that cannot inspect the link returns null.
    /// </summary>
    public Task<CandidateAudioQuality?> ProbeAsync(
        DownloadCandidate candidate, CancellationToken ct = default)
        => _downloads.ProbeQualityAsync(candidate.PluginId, candidate.SourceUrl, ct);

    /// <summary>Downloads a track automatically using the configured plugin waterfall.</summary>
    public async Task<ManualDownloadResult> DownloadQueryAsync(
        string rawQuery, string? targetDirectory, DownloadQuality quality,
        string? playlistId = null, CancellationToken ct = default)
    {
        using var slot = _throttle is null ? null : await _throttle.AcquireAsync(DownloadPriority.High, ct);
        var (artist, title) = ParseQuery(rawQuery);
        if (title.Length == 0)
            return ManualDownloadResult.Failed("Type a title first.");

        var directory = ResolveDirectory(targetDirectory);
        if (directory.Error is { Length: > 0 } directoryError)
            return ManualDownloadResult.Failed(directoryError);

        var melodyId = NewMelodyId();
        var (fallback, preferredDownloader) = await ResolveRoutingAsync(playlistId, ct);
        var trackQuery = new TrackQuery(artist, title, quality,
            PreferredDownloaderId: preferredDownloader);
        var journal = new DownloadJournal();
        ReportProgress(melodyId, title, "downloading", null, null);

        string? path;
        try
        {
            path = await _downloads.DownloadTrackAsync(
                trackQuery, directory.Path!, melodyId,
                fallback: fallback, avoidPluginId: null, ct: ct, journal: journal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Manual default download failed for {Title}", title);
            ReportProgress(melodyId, title, "failed", null, null, warning: ex.Message);
            return ManualDownloadResult.Failed(ex.Message);
        }

        if (path is null)
        {
            var reason = _downloads.LastFailure(melodyId)
                ?? "No enabled plugin could download this track. Try choosing a source manually.";
            ReportProgress(melodyId, title, "failed", null, null, warning: reason);
            return ManualDownloadResult.Failed(reason);
        }

        var result = await Finish(
            path, artist, title, melodyId, expectedDuration: null, directory.Path!, ct);
        await AttachAsync(playlistId, result, melodyId, artist, title,
            duration: null, isrc: null, mbid: null, ct);
        ReportProgress(melodyId, title, result.Success ? "done" : "failed",
            result.PluginName, result.FilePath,
            warning: result.Success ? result.Warning : result.Error);
        return result;
    }

    /// <summary>Downloads one candidate picked from <see cref="SearchAsync"/>.</summary>
    public async Task<ManualDownloadResult> DownloadCandidateAsync(
        string rawQuery, DownloadCandidate candidate, string? targetDirectory,
        DownloadQuality quality, string? playlistId = null,
        IProgress<SourcePickPhase>? phases = null, CancellationToken ct = default)
    {
        using var slot = _throttle is null ? null : await _throttle.AcquireAsync(DownloadPriority.High, ct);
        var (artist, title) = ParseQuery(rawQuery);
        if (title.Length == 0)
            return ManualDownloadResult.Failed("Type a title first.");
        return await DownloadCandidateCoreAsync(
            candidate, artist, title, quality, targetDirectory, playlistId,
            candidate.Duration, phases, ct);
    }

    /// <summary>
    /// Downloads a link as-is through the enabled plugins. Artist and title
    /// are optional: when one is missing the link's own metadata fills it,
    /// and a URL-shaped fallback names the file when even that is absent.
    /// </summary>
    public async Task<ManualDownloadResult> DownloadUrlAsync(
        string url, string? artist, string? title, string? targetDirectory,
        string? playlistId = null, DownloadQuality? quality = null, CancellationToken ct = default)
    {
        using var slot = _throttle is null ? null : await _throttle.AcquireAsync(DownloadPriority.High, ct);
        if (!TryParseLink(url, out var uri))
            return ManualDownloadResult.Failed("Paste a full http or https link.");

        UrlTrackMetadata? resolved = null;
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
        {
            resolved = await _metadata.ResolveAsync(uri.ToString(), ct);
        }

        var finalArtist = FirstNonEmpty(artist, resolved?.Artist);
        var finalTitle = FirstNonEmpty(title, resolved?.Title) ?? DeriveTitle(uri);
        if (string.IsNullOrWhiteSpace(title))
        {
            // YouTube and SoundCloud titles often repeat the artist. The
            // display title and the file name should not say it twice.
            finalTitle = StripArtistPrefix(finalTitle, finalArtist);
        }
        var directory = ResolveDirectory(targetDirectory);
        if (directory.Error is { Length: > 0 } directoryError)
            return ManualDownloadResult.Failed(directoryError);

        var melodyId = NewMelodyId();
        ReportProgress(melodyId, finalTitle, "downloading", null, null);
        string? path;
        try
        {
            path = await _downloads.DownloadAsync(uri.ToString(), directory.Path!, melodyId, quality, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Manual link download failed for {Url}", uri);
            ReportProgress(melodyId, finalTitle, "failed", null, null, warning: ex.Message);
            return ManualDownloadResult.Failed(ex.Message);
        }

        if (path is null)
        {
            var reason = _downloads.LastFailure(melodyId)
                ?? "No enabled plugin could download this link. Try another link or search by name.";
            ReportProgress(melodyId, finalTitle, "failed", null, null, warning: reason);
            return ManualDownloadResult.Failed(reason);
        }

        var result = await Finish(
            path, finalArtist, finalTitle, melodyId, resolved?.Duration, directory.Path!, ct);
        await AttachAsync(playlistId, result, melodyId, finalArtist, finalTitle,
            resolved?.Duration, null, null, ct);
        ReportProgress(melodyId, finalTitle, result.Success ? "done" : "failed",
            result.PluginName, result.FilePath,
            warning: result.Success ? result.Warning : result.Error);
        return result;
    }

    private async Task<ManualDownloadResult> DownloadCandidateCoreAsync(
        DownloadCandidate candidate, string? artist, string title,
        DownloadQuality quality, string? targetDirectory, string? playlistId,
        TimeSpan? expectedDuration, IProgress<SourcePickPhase>? phases,
        CancellationToken ct)
    {
        var directory = ResolveDirectory(targetDirectory);
        if (directory.Error is { Length: > 0 } directoryError)
            return ManualDownloadResult.Failed(directoryError);

        var melodyId = NewMelodyId();
        var query = new TrackQuery(artist ?? string.Empty, title, quality);
        string? path;
        try
        {
            phases?.Report(SourcePickPhase.Downloading);
            path = await _downloads.DownloadCandidateAsync(
                candidate, query, directory.Path!, melodyId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Manual candidate download failed for {Title}", title);
            ReportProgress(melodyId, title, "failed", candidate.PluginName, null,
                candidate.Confidence, ex.Message);
            return ManualDownloadResult.Failed(ex.Message);
        }

        if (path is null)
        {
            var reason = _downloads.LastFailure(melodyId)
                ?? $"{candidate.PluginName} did not deliver this pick.";
            ReportProgress(melodyId, title, "failed", candidate.PluginName, null,
                candidate.Confidence, reason);
            return ManualDownloadResult.Failed(reason);
        }

        phases?.Report(SourcePickPhase.Verifying);
        var result = await Finish(
            path, artist, title, melodyId, expectedDuration, directory.Path!, ct);
        await AttachAsync(playlistId, result, melodyId, artist, title,
            expectedDuration, null, null, ct);
        ReportProgress(melodyId, title, result.Success ? "done" : "failed",
            result.PluginName, result.FilePath, candidate.Confidence,
            result.Success ? result.Warning : result.Error);
        return result;
    }

    /// <summary>
    /// Puts the finished file into the chosen playlist as a pinned local
    /// row. A download with no playlist (advanced folder mode) stays a
    /// loose library file.
    /// </summary>
    private async Task AttachAsync(
        string? playlistId, ManualDownloadResult result, string melodyId,
        string? artist, string? title, TimeSpan? duration, string? isrc, string? mbid,
        CancellationToken ct)
    {
        if (_scopes is null || !result.Success || result.FilePath is not { Length: > 0 } path
            || string.IsNullOrWhiteSpace(playlistId))
        {
            return;
        }
        try
        {
            using var scope = _scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<PlaylistStore>();
            var row = await store.AddManualDownloadAsync(
                playlistId,
                new Track
                {
                    Title = title,
                    Artist = artist,
                    Duration = duration,
                    Isrc = isrc,
                    RecordingMbid = mbid,
                    SourcePlatform = Platform.Unknown,
                },
                melodyId, path, TrackOrigins.Local, ct);
            if (string.Equals(playlistId, SystemPlaylists.DownloadsId, StringComparison.Ordinal)
                || string.Equals(playlistId, SystemPlaylists.LikedId, StringComparison.Ordinal))
            {
                var library = scope.ServiceProvider.GetService<DownloadsLibraryService>();
                if (library is not null)
                    await library.PublishTrackAsync(
                        row.Id, connectionId: null, fileJustChanged: true, ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "The manual download was saved but could not be added to playlist {PlaylistId}",
                playlistId);
        }
    }

    /// <summary>Mirrors a manual attempt into the live overview.</summary>
    private void ReportProgress(string melodyId, string title, string status,
        string? plugin, string? path, MatchConfidence confidence = MatchConfidence.High,
        string? warning = null)
        => _downloads.ReportProgress(new DownloadProgress(
            melodyId, title, status, plugin, path, confidence, Warning: warning));

    /// <summary>
    /// Tags, sanity-checks and names the file. A corrupt file is removed;
    /// a length mismatch or a missing ffprobe keeps the file and says so,
    /// because the bytes are still playable and the user made the pick.
    /// </summary>
    private async Task<ManualDownloadResult> Finish(
        string path, string? artist, string title, string melodyId,
        TimeSpan? expectedDuration, string directory, CancellationToken ct)
    {
        string? warning = null;
        var libraryIdMissing = false;
        try
        {
            var integrity = FileIntegrity.Check(path, expectedDuration);
            if (integrity.ToolMissing)
            {
                warning = "ffprobe is not installed, so the file length was not verified.";
            }
            else if (integrity.Issue == IntegrityIssue.Corrupt)
            {
                TryDelete(path);
                return ManualDownloadResult.Failed(
                    $"The downloaded file is corrupt and was removed: {integrity.Reason}");
            }
            else if (integrity.Issue == IntegrityIssue.DurationMismatch)
            {
                warning = $"The file length differs from the source: {integrity.Reason}.";
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not check manual download {Path}", path);
        }

        try
        {
            TaglibHelper.WriteTags(path, title: title, artist: artist);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not tag manual download {Path}", path);
        }

        try
        {
            // The identity is what the scanner matches on, so write it
            // after the title/artist rewrite and never skip it silently.
            TaglibHelper.WriteMelodyId(path, melodyId);
            // Read it back: TagLib cannot write every container, and a file
            // without the tag is never picked up by the scanner. Say so
            // instead of promising a library entry that never comes.
            if (!string.Equals(TaglibHelper.ReadMelodyId(path), melodyId, StringComparison.Ordinal))
            {
                libraryIdMissing = true;
                warning = AppendWarning(warning,
                    "The file could not carry its library id, so the scanner will not add it to the library yet.");
                _logger.LogWarning("Could not stamp the library id on {Path}", path);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not stamp the manual download {Path}", path);
            libraryIdMissing = true;
            warning = AppendWarning(warning,
                "The file could not carry its library id, so the scanner will not add it to the library yet.");
        }

        var extension = Path.GetExtension(path);
        // The same pattern the playlist pipeline uses, with the same
        // tokens. A manual download has no track row, so {album} and
        // {track} come from the tags the plugin left in the file; when
        // the file carries none, Expand collapses those tokens exactly
        // as it does for a playlist track without an album or position.
        var (album, trackNumber) = TaglibHelper.ReadAlbumAndTrack(path);
        var pattern = _settings is null
            ? FileNamePattern.Default
            : await _settings.GetAsync(FileNamePattern.SettingKey, FileNamePattern.Default, ct);
        var baseName = FileNamePattern.Expand(pattern, artist, title, album, trackNumber);
        // Null means the pattern asked to keep the plugin's name
        // ({source}, or an empty pattern). The playlist pipeline keeps
        // that name untouched, and so does this path.
        if (baseName is not null)
        {
            // Rename inside the folder the plugin wrote to, under the
            // shared name lock, exactly as the playlist pipeline does.
            // The supplied directory is only the fallback for a path
            // without a folder.
            var folder = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(folder)) folder = directory;
            var (renamed, renameFailed) = await RenameToPatternAsync(
                path, folder, baseName, extension, ct);
            path = renamed;
            if (renameFailed)
            {
                warning = AppendWarning(warning,
                    "The file kept its temporary name because renaming failed.");
            }
        }

        var pluginId = _downloads.LastPluginId(melodyId);
        var pluginName = pluginId is { Length: > 0 }
            ? _registry.Get(pluginId)?.Name ?? pluginId
            : null;
        return new ManualDownloadResult(
            true, path, pluginName, null, warning, LibraryIdMissing: libraryIdMissing);
    }

    /// <summary>
    /// Renames a downloaded file to the pattern name inside its own
    /// folder. The plain name comes first, then the numbered suffixes
    /// the playlist pipeline uses. A name that is taken stays taken:
    /// this path has no track row that could prove the file there is
    /// an orphan of the same song, so it never replaces another file.
    /// Returns the path the file lives at now, and whether a move that
    /// had to happen failed and the plugin name was kept.
    /// </summary>
    private async Task<(string Path, bool Failed)> RenameToPatternAsync(
        string path, string folder, string baseName, string extension, CancellationToken ct)
    {
        for (var suffix = 1; suffix < 100; suffix++)
        {
            var candidate = suffix == 1
                ? Path.Combine(folder, baseName + extension)
                : Path.Combine(folder, $"{baseName} ({suffix}){extension}");
            if (PlaylistStore.PathsEqual(candidate, path)) return (path, false);

            using var scope = await PathLockTable.Shared.AcquireAsync(candidate, ct);
            if (File.Exists(candidate)) continue;

            try
            {
                File.Move(path, candidate);
                return (candidate, false);
            }
            catch (IOException) when (suffix < 99)
            {
                // The name appeared between the check and the move: try
                // the next suffix.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not rename manual download {Path}", path);
                return (path, true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not rename manual download {Path}", path);
                return (path, true);
            }
        }
        _logger.LogWarning("Could not rename manual download {Path}: every numbered name is taken", path);
        return (path, true);
    }

    private async Task<(DownloadFallback? Fallback, string? PreferredDownloaderId)> ResolveRoutingAsync(
        string? playlistId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(playlistId))
            return (null, null);

        var isDownloads = string.Equals(playlistId, SystemPlaylists.DownloadsId, StringComparison.Ordinal);

        if (_scopes is not null)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var store = scope.ServiceProvider.GetService<PlaylistStore>();
                if (store is not null)
                {
                    var playlist = await store.GetForDisplayAsync(playlistId, ct);
                    if (playlist is not null)
                    {
                        var fallback = playlist.StrictQuality
                            ? null
                            : new DownloadFallback(playlist.AllowContainerChange);
                        var preferred = isDownloads ? playlist.PreferredDownloaderId : null;
                        return (fallback, preferred);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex,
                    "Could not resolve fallback policy for playlist {PlaylistId}", playlistId);
            }
        }

        return isDownloads
            ? (new DownloadFallback(AllowContainerChange: true), SystemPlaylists.DownloadsPreferredDownloaderId)
            : (null, null);
    }

    /// <summary>
    /// Splits the search box. "Artist - Title" gives the plugins both
    /// fields; a bare phrase stays a title so a one-word search still
    /// works instead of turning into an empty query.
    /// </summary>
    public static (string Artist, string Title) ParseQuery(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0) return (string.Empty, string.Empty);
        var separator = text.IndexOf(" - ", StringComparison.Ordinal);
        if (separator > 0 && separator < text.Length - 3)
        {
            var artist = text[..separator].Trim();
            var title = text[(separator + 3)..].Trim();
            if (artist.Length > 0 && title.Length > 0) return (artist, title);
        }
        return (string.Empty, text);
    }

    /// <summary>True for a full http(s) link; anything else is a search.</summary>
    public static bool TryParseLink(string? value, out Uri uri)
    {
        uri = null!;
        if (!Uri.TryCreate((value ?? string.Empty).Trim(), UriKind.Absolute, out var parsed))
            return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            return false;
        uri = parsed;
        return true;
    }

    private static string DeriveTitle(Uri uri)
    {
        var segment = uri.Segments.LastOrDefault()?.Trim('/');
        var name = string.IsNullOrWhiteSpace(segment)
            ? uri.Host
            : Uri.UnescapeDataString(segment);
        name = Path.GetFileNameWithoutExtension(name)
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Trim();
        if (name.Length == 0
            || name.Equals("watch", StringComparison.OrdinalIgnoreCase)
            || name.Equals("track", StringComparison.OrdinalIgnoreCase))
        {
            return "Downloaded track";
        }
        return name;
    }

    private static (string? Path, string? Error) ResolveDirectory(string? targetDirectory)
    {
        var trimmed = targetDirectory?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return (null, "Choose a folder to save into.");
        if (!Path.IsPathRooted(trimmed))
            return (null, "Use an absolute folder path.");
        try
        {
            Directory.CreateDirectory(trimmed);
        }
        catch (Exception ex)
        {
            return (null, $"Could not create '{trimmed}': {ex.Message}");
        }
        return (trimmed, null);
    }

    private static string NewMelodyId() => $"manual-{Guid.NewGuid():N}";

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

    /// <summary>
    /// "Daft Punk - Get Lucky" from a source whose artist is also Daft Punk
    /// becomes "Get Lucky", so the artist is not printed twice.
    /// </summary>
    private static string StripArtistPrefix(string title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return title;
        var name = artist.Trim();
        if (!title.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return title;
        var rest = title[name.Length..].TrimStart();
        if (rest.Length == 0 || rest[0] != '-') return title;
        rest = rest[1..].TrimStart();
        return rest.Length > 0 ? rest : title;
    }

    private static string AppendWarning(string? existing, string next)
        => string.IsNullOrWhiteSpace(existing) ? next : $"{existing} {next}";

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch { /* the file is corrupt either way */ }
    }
}

/// <summary>What one manual download produced, and what to say about it.</summary>
public sealed record ManualDownloadResult(
    bool Success,
    string? FilePath = null,
    string? PluginName = null,
    string? Error = null,
    string? Warning = null,
    bool LibraryIdMissing = false)
{
    public static ManualDownloadResult Failed(string error)
        => new(false, Error: error);
}
