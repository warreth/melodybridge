using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

internal sealed record BrainDownloadJob(
    string Id,
    long? TrackId,
    string Artist,
    string Title,
    string Source,
    string Status,
    string? Path,
    string? Error)
{
    public bool Terminal => Status is "completed" or "failed";
}

internal sealed record RadioItem(
    long TrackId,
    string Artist,
    string Title,
    double Score,
    bool InLibrary,
    string Reason);

internal sealed record RadioResult(
    IReadOnlyList<RadioItem> Items,
    long? SeedTrackId,
    string ModelVersion,
    long ElapsedMs);

internal sealed class MelodyBrainService : IDisposable
{
    private readonly HttpApi _api;

    public MelodyBrainService(Uri baseUri, string databasePath, string modelPath)
    {
        BaseUri = baseUri;
        DatabasePath = databasePath;
        ModelPath = modelPath;
        _api = new HttpApi("melodybrain", baseUri);
    }

    public Uri BaseUri { get; }
    public string DatabasePath { get; }
    public string ModelPath { get; }

    public async Task<JsonNode> HealthAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/api/v1/health", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain health failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> ModelAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/api/model", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain model failed: {response}");
        return response.Json;
    }

    public async Task<JsonObject> GetSettingsAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/api/settings", ct);
        if (!response.Ok || response.Json is not JsonObject settings)
            throw new InvalidDataException($"MelodyBrain settings failed: {response}");
        return settings;
    }

    public async Task<JsonNode> SaveSettingsAsync(
        JsonNode settings, CancellationToken ct = default)
    {
        var response = await _api.PutAsync("/api/settings", settings, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain settings save failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> UpdateSettingsAsync(
        Action<JsonObject> change, CancellationToken ct = default)
    {
        var settings = await GetSettingsAsync(ct);
        change(settings);
        return await SaveSettingsAsync(settings, ct);
    }

    public async Task<JsonNode> TestDownloaderAsync(
        string provider, string url, CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/settings/test/downloader", new
        {
            provider,
            url,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain downloader test failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> RegisterServerAsync(
        string serverId,
        string serverType,
        string serverName,
        string pluginVersion,
        IReadOnlyList<string> capabilities,
        CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/v1/servers/register", new
        {
            serverId,
            serverType,
            serverName,
            pluginVersion,
            capabilities,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain server register failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> SyncLibraryAsync(
        string serverId,
        IEnumerable<object> items,
        bool replaceAll = true,
        CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/v1/library/sync", new
        {
            serverId,
            replaceAll,
            items,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain library sync failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> SyncPlaylistsAsync(
        string serverId,
        IEnumerable<object> playlists,
        bool replaceAll = true,
        CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/v1/playlists/sync", new
        {
            serverId,
            replaceAll,
            playlists,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain playlists sync failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> RecordEventAsync(
        object payload, CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/v1/events", payload, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain event failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> LibraryStatusAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/api/library/status", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain library status failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> RecommendSimilarAsync(
        string serverId,
        string userId,
        long seedTrackId,
        bool libraryOnly = false,
        bool includeMissing = true,
        int limit = 25,
        int prefetchMissingCount = 0,
        CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/v1/recommend/similar", new
        {
            serverId,
            userId,
            seedTrackId,
            libraryOnly,
            includeMissing,
            limit,
            prefetchMissingCount,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain recommend/similar failed: {response}");
        return response.Json;
    }

    public async Task<RadioResult> RadioAsync(
        long seedTrackId, int limit = 25, double adventure = 0.5,
        CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/recommend/radio", new
        {
            seeds = new[] { new { trackId = seedTrackId } },
            limit,
            adventure,
            familiarityMix = 60,
            usePersonalization = true,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain radio failed: {response}");
        var items = (response.Json["items"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>()
            .Select(node => new RadioItem(
                E2E.ReadLong(node, "trackId") ?? 0,
                E2E.ReadString(node, "artistName"),
                E2E.ReadString(node, "title"),
                ReadDouble(node?["score"]),
                E2E.ReadBool(node, "inLibrary"),
                E2E.ReadString(node, "reason")))
            .ToList();
        return new RadioResult(
            items,
            E2E.ReadLong(response.Json, "seedTrackId"),
            E2E.ReadString(response.Json["model"], "version"),
            E2E.ReadLong(response.Json, "elapsedMs") ?? 0);
    }

    public async Task<JsonNode> AddFeedbackAsync(
        long trackId, string action, CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/feedback", new
        {
            trackId,
            action,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain feedback failed: {response}");
        return response.Json;
    }

    public async Task DeleteFeedbackAsync(long id, CancellationToken ct = default)
    {
        var response = await _api.DeleteAsync($"/api/feedback/{id}", ct);
        if (!response.Ok)
            throw new InvalidDataException($"MelodyBrain feedback delete failed: {response}");
    }

    public async Task<IReadOnlyList<BrainDownloadJob>> DownloadsAsync(
        int limit = 200, CancellationToken ct = default)
    {
        var response = await _api.GetAsync($"/api/downloads?limit={limit}", ct);
        if (!response.Ok || response.Json is not JsonArray jobs)
            throw new InvalidDataException($"MelodyBrain downloads failed: {response}");
        return jobs.OfType<JsonNode>().Select(node => new BrainDownloadJob(
            E2E.ReadString(node, "id"),
            E2E.ReadLong(node, "trackId"),
            E2E.ReadString(node, "artist"),
            E2E.ReadString(node, "title"),
            E2E.ReadString(node, "source"),
            E2E.ReadString(node, "status"),
            NullIfEmpty(E2E.ReadString(node, "path")),
            NullIfEmpty(E2E.ReadString(node, "error")))).ToList();
    }

    public async Task<JsonArray> EventsAsync(int limit = 200, CancellationToken ct = default)
    {
        var response = await _api.GetAsync($"/api/v1/taste/events?limit={limit}", ct);
        if (!response.Ok || response.Json is not JsonArray events)
            throw new InvalidDataException($"MelodyBrain listening events failed: {response}");
        return events;
    }

    public async Task<JsonNode> PlaylistsAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/api/v1/playlists", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain playlists failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> SmartShuffleAsync(
        string serverId,
        string playlistId,
        int insertEvery,
        bool prefetchMissing,
        string mode = "create_copy",
        CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/v1/playlists/smart-shuffle", new
        {
            serverId,
            playlistId,
            mode,
            insertEvery,
            prefetchMissing,
            previewOnly = false,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain smart shuffle failed: {response}");
        return response.Json;
    }

    public async Task<JsonArray> PendingPluginActionsAsync(
        string serverId, CancellationToken ct = default)
    {
        var response = await _api.GetAsync(
            $"/api/v1/plugins/{Uri.EscapeDataString(serverId)}/pending-actions", ct);
        if (!response.Ok || response.Json is not JsonArray actions)
            throw new InvalidDataException($"MelodyBrain pending actions failed: {response}");
        return actions;
    }

    public async Task<JsonNode> CompletePluginActionAsync(
        string serverId,
        string actionId,
        bool ok = true,
        string? targetPlaylistId = null,
        string? error = null,
        CancellationToken ct = default)
    {
        var response = await _api.PostAsync(
            $"/api/v1/plugins/{Uri.EscapeDataString(serverId)}/actions/{Uri.EscapeDataString(actionId)}/complete",
            new
            {
                ok,
                targetPlaylistId,
                error,
            }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain action complete failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> UndoPlaylistActionAsync(
        string snapshotId, CancellationToken ct = default)
    {
        var response = await _api.PostAsync(
            $"/api/v1/playlists/actions/{Uri.EscapeDataString(snapshotId)}/undo", ct: ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBrain undo failed: {response}");
        return response.Json;
    }

    public List<Dictionary<string, object?>> ServerLibraryMapRows(string serverId)
    {
        using var db = new Sqlite(DatabasePath, writable: false);
        return db.Query(
            """
            SELECT server_id, server_item_id, track_id, recording_mbid, isrc,
                   artist, title, album, year
            FROM server_library_map
            WHERE server_id = $serverId
            ORDER BY title, artist
            """,
            ("$serverId", serverId));
    }

    public int PrefetchJobCount()
    {
        using var db = new Sqlite(DatabasePath, writable: false);
        var value = db.Scalar(
            "SELECT count(*) FROM download_jobs WHERE source IN ('autoplay','smart_shuffle')");
        return Convert.ToInt32(value ?? 0);
    }

    public List<Dictionary<string, object?>> DownloadJobRows()
    {
        using var db = new Sqlite(DatabasePath, writable: false);
        return db.Query(
            """
            SELECT id, track_id, artist, title, source, status, path, error
            FROM download_jobs
            ORDER BY created_at
            """);
    }

    public void Dispose() => _api.Dispose();

    private static double ReadDouble(JsonNode? node) =>
        double.TryParse(node?.ToString(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : 0;

    private static string? NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
