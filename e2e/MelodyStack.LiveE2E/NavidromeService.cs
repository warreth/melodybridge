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

    public async Task TriggerLibrarySyncAsync(CancellationToken ct = default)
    {
        // The plugin schedules its first library sync 15 seconds after load
        // and then every 30 minutes. Navidrome starts before the scenarios
        // download anything, so that first sync can see an empty library and
        // the sonic endpoint has no server item mapping for new tracks. A
        // settings update reloads the plugin, which schedules a fresh initial
        // sync against the library as it is now.
        var login = await _http.PostAsync("/auth/login",
            new { username = _username, password = _password }, ct);
        Assert.That(login.Ok, Is.True, $"Navidrome admin login failed: {login}");
        var token = login.Json?["token"]?.GetValue<string>();
        Assert.That(token, Is.Not.Null.And.Not.Empty, $"Navidrome admin login returned no token: {login}");
        var headers = new[] { new KeyValuePair<string, string>("x-nd-authorization", $"Bearer {token}") };

        var plugins = await _http.SendAsync(HttpMethod.Get, "/api/plugin", headers: headers, ct: ct);
        Assert.That(plugins.Ok, Is.True, $"Navidrome plugin list failed: {plugins}");
        var plugin = plugins.Json?.AsArray().FirstOrDefault(node =>
            node?["id"]?.GetValue<string>()?.Contains("melodybrain", StringComparison.OrdinalIgnoreCase) == true);
        Assert.That(plugin, Is.Not.Null, $"Navidrome did not report the melodybrain plugin: {plugins}");

        var pluginId = plugin!["id"]!.GetValue<string>();
        JsonObject config;
        var rawConfig = plugin["config"];
        if (rawConfig is JsonValue value && value.TryGetValue<string>(out var json))
            config = JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json)?.AsObject() ?? new JsonObject();
        else if (rawConfig is JsonObject obj)
            config = (JsonObject)obj.DeepClone();
        else
            config = new JsonObject();

        // Change a harmless string so the host reloads the plugin. OnInit then
        // registers the server and schedules the initial sync again.
        var current = config["server_name"]?.GetValue<string>() ?? "Navidrome";
        config["server_name"] = current.EndsWith(" E2E", StringComparison.Ordinal)
            ? current[..^4]
            : current + " E2E";

        var put = await _http.SendAsync(HttpMethod.Put, $"/api/plugin/{Uri.EscapeDataString(pluginId)}",
            new { enabled = true, config = config.ToJsonString(), allUsers = true }, headers, ct);
        Assert.That(put.Ok, Is.True, $"Navidrome plugin reload failed: {put}");
        E2E.Log($"Navidrome plugin {pluginId} reloaded to resync the library");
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
