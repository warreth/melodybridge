using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

internal sealed class NavidromeService
{
    private readonly HttpApi _http;
    private readonly string _username;
    private readonly string _password;

    public NavidromeService(Uri baseUri, string username, string password)
    {
        BaseUri = baseUri;
        _http = new HttpApi("navidrome", baseUri);
        _username = username;
        _password = password;
    }

    public Uri BaseUri { get; }

    private string SubsonicQuery(string extra = "")
    {
        var baseParams = $"u={Uri.EscapeDataString(_username)}&p={Uri.EscapeDataString(_password)}&v=1.16.1&c=MelodyStackE2E&f=json";
        return string.IsNullOrWhiteSpace(extra) ? baseParams : $"{baseParams}&{extra}";
    }

    public async Task<JsonNode> GetOpenSubsonicExtensionsAsync(CancellationToken ct = default)
    {
        var resp = await _http.GetAsync($"/rest/getOpenSubsonicExtensions?{SubsonicQuery()}", ct);
        Assert.That(resp.Ok, Is.True, resp.ToString());
        return resp.Json ?? throw new InvalidDataException("Empty getOpenSubsonicExtensions response.");
    }

    public async Task<JsonNode> SearchSongsAsync(string query, int songCount = 20, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync(
            $"/rest/search3?{SubsonicQuery($"query={Uri.EscapeDataString(query)}&songCount={songCount}&artistCount=0&albumCount=0")}",
            ct);
        Assert.That(resp.Ok, Is.True, resp.ToString());
        return resp.Json ?? throw new InvalidDataException("Empty search3 response.");
    }

    public async Task<JsonNode> GetSimilarSongs2Async(string songId, int count = 10, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync(
            $"/rest/getSimilarSongs2?{SubsonicQuery($"id={Uri.EscapeDataString(songId)}&count={count}")}",
            ct);
        Assert.That(resp.Ok, Is.True, resp.ToString());
        return resp.Json ?? throw new InvalidDataException("Empty getSimilarSongs2 response.");
    }

    public async Task<string> LoginJellyfinTokenAsync(CancellationToken ct = default)
    {
        var resp = await _http.PostAsync("/Users/AuthenticateByName", new
        {
            Username = _username,
            Pw = _password,
        }, ct);
        Assert.That(resp.Ok, Is.True, $"Navidrome Jellyfin auth failed: {resp}");
        var token = E2E.ReadString(resp.Json, "AccessToken");
        Assert.That(token, Is.Not.Empty, "Navidrome did not return an AccessToken.");
        return token;
    }

    public async Task<ApiResponse> AudioMuseSimilarAsync(string token, string itemId, int count = 10, CancellationToken ct = default)
    {
        return await _http.SendAsync(
            HttpMethod.Get,
            $"/AudioMuseAI/similar_tracks?item_id={Uri.EscapeDataString(itemId)}&n={count}&eliminate_duplicates=true",
            headers: [new("X-Emby-Token", token)],
            ct: ct);
    }

    public async Task<ApiResponse> AudioMuseFindPathAsync(string token, string startSongId, string endSongId, int maxSteps = 15, CancellationToken ct = default)
    {
        return await _http.SendAsync(
            HttpMethod.Get,
            $"/AudioMuseAI/find_path?start_song_id={Uri.EscapeDataString(startSongId)}&end_song_id={Uri.EscapeDataString(endSongId)}&max_steps={maxSteps}",
            headers: [new("X-Emby-Token", token)],
            ct: ct);
    }
}
