using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>Where the app keeps cached playlist covers.</summary>
public sealed record PlaylistCoverStoreOptions(string CacheDirectory);

/// <summary>One cover action result: a usable cache or a sentence for the UI.</summary>
public sealed record CoverActionResult(bool Ok, string? Error = null)
{
    public static CoverActionResult Success() => new(true);
    public static CoverActionResult Fail(string error) => new(false, error);
}

/// <summary>
/// Fetches, normalizes, stores and removes the local playlist cover cache.
/// Files live under the configured data directory, never wwwroot. A source
/// is cached once; a custom upload replaces only the active file while the
/// source cache stays available for Use source.
/// </summary>
public sealed class PlaylistCoverStore
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly HttpClient _http;
    private readonly PlaylistCoverStoreOptions _options;
    private readonly PlaylistCoverStatusStore? _status;
    private readonly DataChangeTracker _changes;
    private readonly ILogger _logger;

    public PlaylistCoverStore(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        HttpClient http,
        PlaylistCoverStoreOptions options,
        PlaylistCoverStatusStore? status = null,
        DataChangeTracker? changes = null,
        ILogger? logger = null)
    {
        _dbFactory = dbFactory;
        _http = http;
        _options = options;
        _status = status;
        _changes = changes ?? new DataChangeTracker();
        _logger = logger ?? NullLogger.Instance;
    }

    public string CacheDirectory => _options.CacheDirectory;

    public string SourcePath(string playlistId)
        => Path.Combine(_options.CacheDirectory, SafeId(playlistId) + ".source.jpg");

    public string CustomPath(string playlistId)
        => Path.Combine(_options.CacheDirectory, SafeId(playlistId) + ".custom.jpg");

    /// <summary>Both cache names this playlist may own. Delete removes both.</summary>
    public IReadOnlyList<string> AllPaths(string playlistId)
        => new[] { SourcePath(playlistId), CustomPath(playlistId) };

    /// <summary>The active cached bytes, or null when the playlist has no
    /// local cover. The path is checked against the cache root so a bad row
    /// can never turn the endpoint into an arbitrary file reader.</summary>
    public async Task<byte[]?> ReadActiveAsync(
        string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var path = await db.Playlists.AsNoTracking()
            .Where(playlist => playlist.Id == playlistId)
            .Select(playlist => playlist.CoverImagePath)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(path)) return null;
        var fullPath = Path.GetFullPath(path);
        if (!IsInsideCache(fullPath) || !File.Exists(fullPath)) return null;
        try
        {
            return await File.ReadAllBytesAsync(fullPath, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read cached cover {Path}", fullPath);
            return null;
        }
    }

    /// <summary>Fetches the source once when the playlist has no cache and
    /// no explicit removal marker. Failures leave the playlist usable.</summary>
    public async Task<CoverActionResult> EnsureSourceCachedAsync(
        string playlistId, bool force = false, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.FirstOrDefaultAsync(row => row.Id == playlistId, ct);
        if (playlist is null) return CoverActionResult.Fail("The playlist could not be read.");
        if (playlist.CoverIsCustom && !force) return CoverActionResult.Success();
        if (!force && playlist.CoverImagePath is null && playlist.CoverUpdatedAt is not null)
            return CoverActionResult.Success();
        if (!force && File.Exists(SourcePath(playlistId)))
        {
            if (playlist.CoverImagePath is null)
            {
                playlist.CoverImagePath = SourcePath(playlistId);
                playlist.CoverIsCustom = false;
                playlist.CoverUpdatedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                await QueueAsync(playlistId, ct);
                _changes.Bump();
            }
            return CoverActionResult.Success();
        }
        if (string.IsNullOrWhiteSpace(playlist.CoverImageUrl))
            return CoverActionResult.Fail("This playlist has no source cover.");

        var fetched = await FetchAndNormalizeAsync(playlist.CoverImageUrl, ct);
        if (!fetched.Ok)
            return CoverActionResult.Fail(
                fetched.Error ?? "Source cover unavailable. The source image could not be loaded.");
        var sourcePath = SourcePath(playlistId);
        if (!await WriteAtomicAsync(sourcePath, fetched.Bytes!, ct))
            return CoverActionResult.Fail("The cover could not be cached. Check the data folder.");

        if (!playlist.CoverIsCustom)
        {
            playlist.CoverImagePath = sourcePath;
            playlist.CoverIsCustom = false;
            playlist.CoverUpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        if (!playlist.CoverIsCustom)
        {
            await QueueAsync(playlistId, ct);
            _changes.Bump();
        }
        return CoverActionResult.Success();
    }

    /// <summary>Accepts a user upload, validates the real image content and
    /// replaces only the custom cache file.</summary>
    public async Task<CoverActionResult> SaveCustomAsync(
        string playlistId, Stream input, CancellationToken ct = default)
    {
        var normalized = await CoverImageNormalizer.NormalizeAsync(input, ct);
        if (!normalized.Ok)
            return CoverActionResult.Fail(normalized.Error ?? "Choose a JPG, PNG or WebP image.");
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.FirstOrDefaultAsync(row => row.Id == playlistId, ct);
        if (playlist is null) return CoverActionResult.Fail("The playlist could not be read.");

        var customPath = CustomPath(playlistId);
        if (!await WriteAtomicAsync(customPath, normalized.Bytes!, ct))
            return CoverActionResult.Fail("The cover could not be saved. Check the data folder.");
        playlist.CoverImagePath = customPath;
        playlist.CoverIsCustom = true;
        playlist.CoverUpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await QueueAsync(playlistId, ct);
        _changes.Bump();
        return CoverActionResult.Success();
    }

    /// <summary>Switches back to the source cache, fetching it if needed.
    /// The custom file is left on disk until Remove or the next custom save.</summary>
    public async Task<CoverActionResult> UseSourceAsync(
        string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.FirstOrDefaultAsync(row => row.Id == playlistId, ct);
        if (playlist is null) return CoverActionResult.Fail("The playlist could not be read.");
        if (!File.Exists(SourcePath(playlistId)))
        {
            var cached = await EnsureSourceCachedAsync(playlistId, force: true, ct);
            if (!cached.Ok) return cached;
            await using var reread = await _dbFactory.CreateDbContextAsync(ct);
            playlist = await reread.Playlists.FirstOrDefaultAsync(row => row.Id == playlistId, ct);
            if (playlist is null) return CoverActionResult.Fail("The playlist could not be read.");
        }
        playlist.CoverImagePath = SourcePath(playlistId);
        playlist.CoverIsCustom = false;
        playlist.CoverUpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await QueueAsync(playlistId, ct);
        _changes.Bump();
        return CoverActionResult.Success();
    }

    /// <summary>Removes the local cache and leaves the remote Jellyfin image
    /// alone. The next publish runs without a cover and does not delete it.</summary>
    public async Task RemoveAsync(string playlistId, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists.FirstOrDefaultAsync(row => row.Id == playlistId, ct);
        if (playlist is null) return;
        playlist.CoverImagePath = null;
        playlist.CoverIsCustom = false;
        playlist.CoverUpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        foreach (var path in AllPaths(playlistId))
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { _logger.LogWarning(ex, "Could not remove cached cover {Path}", path); }
        }
        await QueueAsync(playlistId, ct);
        _changes.Bump();
    }

    /// <summary>Delete flow: removes both cache names after the playlist row
    /// is gone. Returns paths that could not be removed.</summary>
    public async Task<IReadOnlyList<string>> DeleteFilesAsync(
        string playlistId, CancellationToken ct = default)
    {
        var failed = new List<string>();
        foreach (var path in AllPaths(playlistId))
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not delete cached cover {Path}", path);
                failed.Add(path);
            }
        }
        await Task.CompletedTask;
        return failed;
    }

    /// <summary>One pass for playlists that predate the cache. Covers are
    /// fetched one at a time; a dead source is logged and skipped.</summary>
    public async Task WarmMissingAsync(CancellationToken ct = default)
    {
        List<string> ids;
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            ids = await db.Playlists.AsNoTracking()
                .Where(playlist => playlist.CoverImageUrl != null
                    && playlist.CoverImageUrl != ""
                    && playlist.CoverImagePath == null
                    && playlist.CoverUpdatedAt == null)
                .OrderBy(playlist => playlist.Id)
                .Select(playlist => playlist.Id)
                .Take(100)
                .ToListAsync(ct);
        }
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try { await EnsureSourceCachedAsync(id, ct: ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _logger.LogDebug(ex, "Cover warmup failed for {Id}", id); }
        }
    }

    private async Task<CoverNormalizeResult> FetchAndNormalizeAsync(
        string sourceUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return new CoverNormalizeResult(null, "The source cover address is not valid.");
        try
        {
            using var response = await _http.GetAsync(
                uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return new CoverNormalizeResult(null,
                    "Source cover unavailable. The source image could not be loaded.");
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (!string.IsNullOrWhiteSpace(mediaType)
                && mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                return new CoverNormalizeResult(null,
                    "Source cover unavailable. The source image could not be loaded.");
            if (response.Content.Headers.ContentLength is > CoverImageNormalizer.MaximumInputBytes)
                return new CoverNormalizeResult(null,
                    "Source cover unavailable. The source image is too large.");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            await using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, ct);
                if (read == 0) break;
                if (buffer.Length + read > CoverImageNormalizer.MaximumInputBytes)
                    return new CoverNormalizeResult(null,
                        "Source cover unavailable. The source image is too large.");
                await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
            }
            buffer.Position = 0;
            var normalized = await CoverImageNormalizer.NormalizeAsync(buffer, ct);
            if (!normalized.Ok)
                return new CoverNormalizeResult(null,
                    "Source cover unavailable. The source image could not be loaded.");
            return normalized;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Source cover fetch failed for {Url}", sourceUrl);
            return new CoverNormalizeResult(null,
                "Source cover unavailable. The source image could not be loaded.");
        }
    }

    private async Task<bool> WriteAtomicAsync(
        string targetPath, byte[] bytes, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_options.CacheDirectory);
            using var pathLock = await PathLockTable.Shared.AcquireAsync(targetPath, ct);
            var tempPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(tempPath, bytes, ct);
            File.Move(tempPath, targetPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write cached cover {Path}", targetPath);
            return false;
        }
    }

    private async Task QueueAsync(string playlistId, CancellationToken ct)
    {
        if (_status is not null)
            await _status.QueueForConfiguredTargetsAsync(playlistId, ct);
    }

    private bool IsInsideCache(string fullPath)
    {
        var root = Path.GetFullPath(_options.CacheDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeId(string playlistId)
    {
        var safe = new string(playlistId
            .Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            .ToArray());
        return safe.Length == 0 ? "playlist" : safe;
    }
}
