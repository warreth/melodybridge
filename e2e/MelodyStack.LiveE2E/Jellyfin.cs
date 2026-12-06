using System.Net;
using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

internal sealed record JellyfinAudio(
    string Id,
    string Name,
    string Path,
    string Artist,
    string Album,
    long RunTimeTicks,
    bool IsFavorite)
{
    public double DurationSeconds => RunTimeTicks / 10_000_000.0;
}

internal sealed class JellyfinService : IDisposable
{
    private readonly HttpApi _api;
    private readonly HttpApi _bare;

    public JellyfinService(Uri baseUri, string apiKey, string userId)
    {
        BaseUri = baseUri;
        ApiKey = apiKey;
        UserId = userId;
        _api = new HttpApi("jellyfin", baseUri, "Authorization",
            $"MediaBrowser Token=\"{apiKey}\"");
        _bare = new HttpApi("jellyfin-auth", baseUri);
    }

    public Uri BaseUri { get; }
    public string ApiKey { get; }
    public string UserId { get; }

    public async Task<JsonNode> PublicInfoAsync(CancellationToken ct = default)
    {
        var response = await _bare.GetAsync("/System/Info/Public", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"Jellyfin public info failed: {response}");
        return response.Json;
    }

    public async Task<string> VersionAsync(CancellationToken ct = default) =>
        E2E.ReadString(await PublicInfoAsync(ct), "Version");

    public async Task<JsonNode> ServerInfoAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/System/Info", ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"Jellyfin server info failed: {response}");
        return response.Json;
    }

    public async Task<IReadOnlyList<JsonNode>> UsersAsync(CancellationToken ct = default)
    {
        var response = await _api.GetAsync("/Users", ct);
        if (!response.Ok || response.Json is not JsonArray items)
            throw new InvalidDataException($"Jellyfin /Users failed: {response}");
        return items.OfType<JsonNode>().ToList();
    }

    public async Task<(string Token, string UserId, string UserName)> AuthenticateAsync(
        string username, string password, string deviceId,
        string client = "E2E Playback", string device = "E2E Test Client",
        CancellationToken ct = default)
    {
        var auth = $"MediaBrowser Client=\"{client}\", Device=\"{device}\", "
                   + $"DeviceId=\"{deviceId}\", Version=\"1.0\"";
        var response = await _bare.SendAsync(
            HttpMethod.Post, "/Users/AuthenticateByName",
            new { Username = username, Pw = password },
            [new KeyValuePair<string, string>("Authorization", auth)], ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidOperationException($"Jellyfin login failed: {response}");
        var user = response.Json["User"];
        return (
            E2E.ReadString(response.Json, "AccessToken"),
            E2E.ReadString(user, "Id"),
            E2E.ReadString(user, "Name"));
    }

    public async Task<IReadOnlyList<JellyfinAudio>> AudioItemsAsync(
        CancellationToken ct = default)
    {
        var response = await _api.GetAsync(
            $"/Users/{Uri.EscapeDataString(UserId)}/Items"
            + "?Recursive=true&IncludeItemTypes=Audio&Fields=Path,ProviderIds,RunTimeTicks,Album,Artists,AlbumArtist&EnableImages=false",
            ct);
        if (!response.Ok || response.Json is not JsonObject root
            || root["Items"] is not JsonArray items)
            throw new InvalidDataException($"Jellyfin audio query failed: {response}");
        return items.OfType<JsonNode>().Select(ToAudio).ToList();
    }

    public async Task<JellyfinAudio?> AudioItemAsync(
        string itemId, CancellationToken ct = default)
    {
        var response = await _api.GetAsync(
            $"/Users/{Uri.EscapeDataString(UserId)}/Items/{Uri.EscapeDataString(itemId)}"
            + "?Fields=Path,ProviderIds,RunTimeTicks,Album,Artists,AlbumArtist",
            ct);
        if (response.Status == HttpStatusCode.NotFound) return null;
        if (!response.Ok || response.Json is null)
            throw new InvalidDataException($"Jellyfin item {itemId} failed: {response}");
        return ToAudio(response.Json);
    }

    public async Task TriggerScanAsync(CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/Library/Refresh", ct: ct);
        if (!response.Ok)
            throw new InvalidOperationException($"Jellyfin scan trigger failed: {response}");
    }

    public async Task SetFavoriteAsync(
        string itemId, bool favorite, CancellationToken ct = default)
    {
        var response = await _api.SendAsync(
            favorite ? HttpMethod.Post : HttpMethod.Delete,
            $"/Users/{Uri.EscapeDataString(UserId)}/FavoriteItems/{Uri.EscapeDataString(itemId)}",
            ct: ct);
        if (!response.Ok)
            throw new InvalidOperationException(
                $"Jellyfin favorite {(favorite ? "add" : "remove")} failed: {response}");
    }

    public async Task<JsonNode> CreatePlaylistAsync(
        string name, IReadOnlyList<string> itemIds, CancellationToken ct = default)
    {
        var response = await _api.PostAsync("/Playlists", new
        {
            Name = name,
            Ids = itemIds,
            MediaType = "Audio",
            UserId,
        }, ct);
        if (!response.Ok || response.Json is null)
            throw new InvalidOperationException($"Jellyfin playlist create failed: {response}");
        return response.Json;
    }

    public async Task<IReadOnlyList<string>> PlaylistItemIdsAsync(
        string playlistId, CancellationToken ct = default)
    {
        var response = await _api.GetAsync(
            $"/Playlists/{Uri.EscapeDataString(playlistId)}/Items"
            + $"?UserId={Uri.EscapeDataString(UserId)}&Fields=Path&EnableImages=false&Limit=1000",
            ct);
        if (!response.Ok || response.Json is not JsonObject root
            || root["Items"] is not JsonArray items)
            throw new InvalidDataException($"Jellyfin playlist items failed: {response}");
        return items.OfType<JsonNode>().Select(item => E2E.ReadString(item, "Id")).ToList();
    }

    public async Task<IReadOnlyList<(string Id, string Name)>> PlaylistsAsync(
        CancellationToken ct = default)
    {
        var response = await _api.GetAsync(
            "/Items?Recursive=true&IncludeItemTypes=Playlist&Fields=ChildCount&EnableImages=false",
            ct);
        if (!response.Ok || response.Json is not JsonObject root
            || root["Items"] is not JsonArray items)
            throw new InvalidDataException($"Jellyfin playlist list failed: {response}");
        return items.OfType<JsonNode>()
            .Select(item => (E2E.ReadString(item, "Id"), E2E.ReadString(item, "Name")))
            .ToList();
    }

    public async Task DeletePlaylistAsync(string playlistId, CancellationToken ct = default)
    {
        var response = await _api.DeleteAsync(
            $"/Items/{Uri.EscapeDataString(playlistId)}", ct);
        if (!response.Ok)
            throw new InvalidOperationException(
                $"Jellyfin playlist delete {playlistId} failed: {response}");
    }

    public void Dispose()
    {
        _api.Dispose();
        _bare.Dispose();
    }

    private static JellyfinAudio ToAudio(JsonNode item)
    {
        var userData = item["UserData"];
        return new JellyfinAudio(
            E2E.ReadString(item, "Id"),
            E2E.ReadString(item, "Name"),
            E2E.ReadString(item, "Path"),
            E2E.ReadString(item, "AlbumArtist").Length > 0
                ? E2E.ReadString(item, "AlbumArtist")
                : FirstString(item["Artists"]),
            E2E.ReadString(item, "Album"),
            E2E.ReadLong(item, "RunTimeTicks") ?? 0,
            E2E.ReadBool(userData, "IsFavorite"));
    }

    private static string FirstString(JsonNode? node) =>
        node is JsonArray array
            ? array.OfType<JsonNode>().Select(value => value.ToString())
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty
            : string.Empty;
}
