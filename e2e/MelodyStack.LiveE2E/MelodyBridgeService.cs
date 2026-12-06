using System.Text.Json;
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

    public MelodyBridgeService(Uri baseUri, string databasePath)
    {
        BaseUri = baseUri;
        DatabasePath = databasePath;
        // The maintenance endpoints wait for a real download waterfall
        // (two-way upgrade, cleanup scans); five minutes is not enough.
        _api = new HttpApi("melodybridge", baseUri, timeout: TimeSpan.FromMinutes(30));
    }

    public Uri BaseUri { get; }
    public string DatabasePath { get; }

    public async Task<JsonNode> HealthAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/api/v1/health", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"MelodyBridge health failed: {response}");
        return response.Json;
    }

    /// <summary>
    /// Configures the real Jellyfin connection and managed library archive profile
    /// in MelodyBridge, then enables Downloads managed linking and Liked Songs
    /// two-way heart sync through MelodyBridge's unauthenticated v1 API.
    /// </summary>
    public async Task<string> ConfigureJellyfinConnectionAsync(
        string name,
        Uri jellyfinBaseUri,
        string jellyfinApiKey,
        string jellyfinUserId,
        string managedLibraryPath,
        CancellationToken ct = default)
    {
        const string profileId = "e2e-jellyfin";
        var managedOwner = "jellyfin:" + profileId;
        var fullManagedPath = Path.GetFullPath(managedLibraryPath);

        // MediaServerProfileStore uses default System.Text.Json casing (PascalCase).
        var profilesJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                Id = profileId,
                Name = name,
                BaseUrl = jellyfinBaseUri.ToString().TrimEnd('/'),
                ApiKey = jellyfinApiKey,
                Kind = "Jellyfin",
                UserId = jellyfinUserId,
                JellyfinLibraryPath = fullManagedPath,
                JellyfinLibraryAllowCopies = false,
            },
        });

        using (var db = new Sqlite(DatabasePath, writable: true))
        {
            UpsertSetting(db, "media_server_profiles", profilesJson);
            UpsertSetting(db, "default_media_server_profile_id", profileId);

            db.Execute(
                "DELETE FROM ArchiveProfiles WHERE ManagedBy = $owner OR Id = $owner",
                ("$owner", managedOwner));
            db.Execute(
                """
                INSERT INTO ArchiveProfiles (
                    Id, Name, RootPath, Format, Layout, HardLink,
                    SourceProfileId, ManagedBy, AlwaysInclude, Enabled, Priority, CreatedAt
                ) VALUES (
                    $id, $name, $rootPath, 'auto', 'album', 1,
                    NULL, $owner, 1, 1, 0, $createdAt
                )
                """,
                ("$id", managedOwner),
                ("$name", $"Jellyfin ({name})"),
                ("$rootPath", fullManagedPath),
                ("$owner", managedOwner),
                ("$createdAt", DateTime.UtcNow.ToString("O")));
        }

        await SetDownloadsSettingsAsync(managedConnectionId: profileId, ct: ct);
        await SetLikedSettingsAsync(
            connectionId: profileId, twoWaySync: true, pushFavorites: true, ct: ct);
        return profileId;
    }

    private static void UpsertSetting(Sqlite db, string key, string value)
    {
        db.Execute("DELETE FROM DownloaderSettings WHERE Key = $key", ("$key", key));
        db.Execute(
            """
            INSERT INTO DownloaderSettings (ProviderId, Key, Value, Priority, IsEnabled)
            VALUES ('', $key, $value, 0, 1)
            """,
            ("$key", key),
            ("$value", value));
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
        string? managedConnectionId = null, CancellationToken ct = default)
    {
        var response = await _api.PutAsync("/api/v1/downloads-playlist/settings", new
        {
            retention_days = retentionDays,
            max_gb = maxGb,
            quality,
            managed_connection_id = managedConnectionId,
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
        string? connectionId = null, CancellationToken ct = default)
    {
        var response = await _api.PutAsync("/api/v1/liked-playlist/settings", new
        {
            quality,
            connection_id = connectionId,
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
