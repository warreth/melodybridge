using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

internal sealed record BridgeJob(
    string JobId,
    string Status,
    bool AlreadyExists,
    string? Path,
    string? MelodyId,
    string? Format,
    long? Bitrate,
    string? Error)
{
    public bool Terminal => Status is "completed" or "failed";
}

internal sealed class MelodyBridgeService : IDisposable
{
    private readonly HttpApi _api;
    public MelodyBridgeService(Uri baseUri, string apiKey, string databasePath)
    {
        BaseUri = baseUri;
        ApiKey = apiKey;
        DatabasePath = databasePath;
        // The maintenance endpoints wait for a real download waterfall
        // (two-way upgrade, cleanup scans); five minutes is not enough.
        _api = new HttpApi("melodybridge", baseUri, "X-Api-Key", apiKey,
            TimeSpan.FromMinutes(30));
    }

    public Uri BaseUri { get; }
    public string ApiKey { get; }
    public string DatabasePath { get; }

    public async Task<JsonNode> HealthAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/api/v1/health", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge health failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode?> GetDefaultConnectionAsync(
        bool includeSecrets, CancellationToken ct = default)
    {
        var path = includeSecrets
            ? "/api/v1/connections/default?include_secrets=true"
            : "/api/v1/connections/default";
        var response = await _api.GetAsync(path, ct);
        if (response.Status == System.Net.HttpStatusCode.NotFound) return null;
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge connection read failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> SaveDefaultConnectionAsync(
        object request, CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/v1/connections/default", request, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge connection save failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> RequestTrackAsync(
        string artist, string title, int durationSeconds, string format = "opus",
        string targetPlaylist = "downloads", CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/v1/tracks/request", new
        {
            artist,
            title,
            duration_seconds = durationSeconds,
            format,
            target_playlist = targetPlaylist,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException(
                $"MelodyBridge track request for {artist} - {title} failed: {response}");
        return response.Json;
    }

    public async Task<BridgeJob> JobAsync(string jobId, CancellationToken ct = default)
    {
        var response = await _api.GetAsync(
            $"/api/v1/tracks/status/{Uri.EscapeDataString(jobId)}", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge job {jobId} failed: {response}");
        return ToJob(response.Json);
    }

    public async Task<IReadOnlyList<BridgeJob>> JobsAsync(
        int limit = 200, CancellationToken ct = default)
    {
        var response = await _api.GetAsync($"/api/v1/tracks/jobs?limit={limit}", ct);
        if (!response.Ok || response.Json is not JsonArray jobs)
            throw new InvalidDataException($"MelodyBridge jobs failed: {response}");
        return jobs.OfType<JsonNode>().Select(ToJob).ToList();
    }

    public async Task<BridgeJob> WaitForJobAsync(
        string jobId, TimeSpan timeout, CancellationToken ct = default)
    {
        BridgeJob? job = null;
        await E2E.WaitUntilAsync(async () =>
        {
            job = await JobAsync(jobId, ct);
            return job.Terminal;
        }, timeout, $"MelodyBridge job {jobId}", TimeSpan.FromSeconds(3), ct);
        return job!;
    }

    public async Task<JsonNode> GetDownloadsSettingsAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/api/v1/downloads-playlist/settings", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge Downloads settings failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> SetDownloadsSettingsAsync(
        int? retentionDays = null, double? maxGb = null, string? quality = null,
        CancellationToken ct = default)
    {
        var response = await _api.PutAsync("/api/v1/downloads-playlist/settings", new
        {
            retention_days = retentionDays,
            max_gb = maxGb,
            quality,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge Downloads update failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> GetLikedSettingsAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/api/v1/liked-playlist/settings", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge Liked settings failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> SetLikedSettingsAsync(
        string? quality = null, bool? twoWaySync = null, bool? pushFavorites = null,
        CancellationToken ct = default)
    {
        var response = await _api.PutAsync("/api/v1/liked-playlist/settings", new
        {
            quality,
            two_way_sync = twoWaySync,
            push_favorites = pushFavorites,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge Liked update failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> RunTwoWaySyncAsync(CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/api/v1/maintenance/two-way-sync", ct: ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge 2-way sync failed: {response}");
        return response.Json;
    }

    public async Task<JsonNode> RunDownloadsCleanupAsync(CancellationToken ct = default)
    {
        var response = await _api.PostAsync(
            "/api/v1/maintenance/downloads-cleanup", ct: ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge Downloads cleanup failed: {response}");
        return response.Json;
    }

    public List<Dictionary<string, object?>> DownloadTracks()
    {
        using var db = new Sqlite(DatabasePath, writable: false);
        return db.Query(
            """
            SELECT Id, Title, Artist, MelodyId, CurrentPath, DownloadStatus,
                   Warning, ReviewKind, MediaType, Bitrate, AddedAt
            FROM Tracks
            WHERE PlaylistEntityId = 'system-downloads'
            ORDER BY Id
            """);
    }

    public List<Dictionary<string, object?>> LikedTracks()
    {
        using var db = new Sqlite(DatabasePath, writable: false);
        return db.Query(
            """
            SELECT Id, Title, Artist, MelodyId, ExternalId, PinnedLocal,
                   AutoUpgradeAttempted, DownloadStatus, CurrentPath, MediaType
            FROM Tracks
            WHERE PlaylistEntityId = 'system-liked'
            ORDER BY Id
            """);
    }

    public Dictionary<string, object?>? TrackByPath(string path)
    {
        using var db = new Sqlite(DatabasePath, writable: false);
        return db.Query(
            "SELECT * FROM Tracks WHERE CurrentPath = $path LIMIT 1",
            ("$path", path)).FirstOrDefault();
    }

    public void AgeDownloadTracks(IEnumerable<long> trackIds, int days)
    {
        using var db = new Sqlite(DatabasePath, writable: true);
        foreach (var id in trackIds)
            db.Execute(
                "UPDATE Tracks SET AddedAt = datetime('now', $offset) WHERE Id = $id",
                ("$offset", $"-{days} days"), ("$id", id));
    }

    public void Dispose() => _api.Dispose();

    private static BridgeJob ToJob(JsonNode node) => new(
        E2E.ReadString(node, "job_id"),
        E2E.ReadString(node, "status"),
        E2E.ReadBool(node, "already_exists"),
        NullIfEmpty(E2E.ReadString(node, "path")),
        NullIfEmpty(E2E.ReadString(node, "melody_id")),
        NullIfEmpty(E2E.ReadString(node, "format")),
        E2E.ReadLong(node, "bitrate"),
        NullIfEmpty(E2E.ReadString(node, "error")));

    private static string? NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;
}
