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

    public async Task<JsonNode> StartScanAsync(bool fullScan = true, CancellationToken ct = default)
    {
        // A full scan also runs Navidrome's sonic analysis. The startup scan
        // can run before the scenarios have downloaded any tracks, and a
        // quick scan imports them without analyzing them, which leaves
        // getSonicSimilarTracks empty until a full pass runs.
        var full = fullScan ? "&fullScan=true" : "";
        var resp = await _http.GetAsync($"/rest/startScan?{SubsonicQuery(full)}", ct);
        Assert.That(resp.Ok, Is.True, resp.ToString());
        return resp.Json ?? throw new InvalidDataException("Empty startScan response.");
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

    public async Task<JsonNode> GetSonicSimilarTracksAsync(
        string songId, int count = 10, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync(
            $"/rest/getSonicSimilarTracks?{SubsonicQuery($"id={Uri.EscapeDataString(songId)}&count={count}")}",
            ct);
        Assert.That(resp.Ok, Is.True, resp.ToString());
        return resp.Json ?? throw new InvalidDataException("Empty getSonicSimilarTracks response.");
    }

    public async Task<JsonNode> FindSonicPathAsync(
        string startSongId, string endSongId, int count = 10, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync(
            $"/rest/findSonicPath?{SubsonicQuery($"startSongId={Uri.EscapeDataString(startSongId)}&endSongId={Uri.EscapeDataString(endSongId)}&count={count}")}",
            ct);
        Assert.That(resp.Ok, Is.True, resp.ToString());
        return resp.Json ?? throw new InvalidDataException("Empty findSonicPath response.");
    }

    public async Task<JsonNode> ScrobbleAsync(string songId, CancellationToken ct = default)
    {
        var resp = await _http.GetAsync(
            $"/rest/scrobble?{SubsonicQuery($"id={Uri.EscapeDataString(songId)}&submission=true")}",
            ct);
        Assert.That(resp.Ok, Is.True, resp.ToString());
        return resp.Json ?? throw new InvalidDataException("Empty scrobble response.");
    }
}
