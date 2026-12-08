using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

public sealed partial class LiveStackScenarios
{
    [Test, Order(7)]
    public async Task Scenario07_RealNavidromePluginSonicSimilarityAndPath()
    {
        var ndUrl = E2E.Optional("E2E_NAVIDROME_URL");
        if (string.IsNullOrWhiteSpace(ndUrl))
        {
            Assert.Ignore("E2E_NAVIDROME_URL is not set; run ./scripts/run-live-e2e.sh --with-navidrome on Linux to exercise Navidrome.");
            return;
        }

        E2E.Section("Scenario 7: freshly built MelodyBrain Navidrome plugin + sonicSimilarity");
        var ndUser = E2E.Required("E2E_NAVIDROME_USER");
        var ndPass = E2E.Required("E2E_NAVIDROME_PASS");
        var navidrome = new NavidromeService(new Uri(ndUrl.TrimEnd('/'), UriKind.Absolute), ndUser, ndPass);

        // 1. OpenSubsonic extensions must advertise sonicSimilarity.
        var ext = await navidrome.GetOpenSubsonicExtensionsAsync();
        var extensions = ext["subsonic-response"]?["openSubsonicExtensions"]?.AsArray() ?? new JsonArray();
        var hasSonic = extensions.Any(e => string.Equals(E2E.ReadString(e, "name"), "sonicSimilarity", StringComparison.OrdinalIgnoreCase));
        Assert.That(hasSonic, Is.True, $"Navidrome did not advertise sonicSimilarity in getOpenSubsonicExtensions: {ext}");

        // 2. Ask Navidrome to index the managed folder, then locate tracks.
        // The folder is filled after Navidrome starts, and its watcher may
        // take longer than the scenario budget on a busy host.
        await navidrome.StartScanAsync();
        JsonArray songs = new();
        await E2E.WaitUntilAsync(async () =>
        {
            var sr = await navidrome.SearchSongsAsync("", 20);
            songs = sr["subsonic-response"]?["searchResult3"]?["song"]?.AsArray() ?? new JsonArray();
            return songs.Count >= 2;
        }, TimeSpan.FromSeconds(45), "Navidrome library scan to index tracks");

        var firstId = E2E.ReadString(songs[0], "id");
        var secondId = E2E.ReadString(songs[1], "id");
        Assert.That(firstId, Is.Not.Empty);
        Assert.That(secondId, Is.Not.Empty);

        // 3. OpenSubsonic standard getSimilarSongs2 + Navidrome AudioMuseAI endpoints backed by MelodyBrain.
        var sim2 = await navidrome.GetSimilarSongs2Async(firstId, 5);
        var simSongs = sim2["subsonic-response"]?["similarSongs2"]?["song"]?.AsArray() ?? new JsonArray();
        Assert.That(simSongs.Count, Is.GreaterThan(0), $"getSimilarSongs2 returned no tracks: {sim2}");

        // 3. OpenSubsonic sonic endpoints backed by the real MelodyBrain model.
        // Navidrome starts before the downloads land, so the plugin's first
        // library sync can be empty and the sonic endpoint then has no server
        // item mapping for the new tracks. Reload the plugin to schedule a
        // fresh sync, then wait for the real server to answer with matches.
        // The assertion stays: a permanently empty index still fails.
        await navidrome.TriggerLibrarySyncAsync();
        JsonNode? sonicSim = null;
        JsonArray sonicMatches = new();
        await E2E.WaitUntilAsync(async () =>
        {
            sonicSim = await navidrome.GetSonicSimilarTracksAsync(firstId, 5);
            sonicMatches = sonicSim["subsonic-response"]?["sonicMatch"]?.AsArray() ?? new JsonArray();
            return sonicMatches.Count > 0;
        }, TimeSpan.FromSeconds(120), "Navidrome sonic index to return matches");
        Assert.That(sonicMatches.Count, Is.GreaterThan(0),
            $"getSonicSimilarTracks returned no matches: {sonicSim}");

        var sonicPath = await navidrome.FindSonicPathAsync(firstId, secondId, 10);
        var pathMatches = sonicPath["subsonic-response"]?["sonicMatch"]?.AsArray() ?? new JsonArray();
        Assert.That(pathMatches.Count, Is.GreaterThanOrEqualTo(2),
            $"Expected >=2 path steps from findSonicPath: {sonicPath}");

        // 4. A real Navidrome scrobble must reach the live MelodyBrain API.
        // Pick a track the Jellyfin scenarios did not already play, otherwise
        // MelodyBrain deduplicates the event and the total count stays flat.
        var beforeEvents = await _brain.EventsAsync();
        var playedTitles = beforeEvents
            .Select(item => E2E.ReadString(item, "title"))
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .Select(title => title!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scrobbleSong = songs.FirstOrDefault(song =>
        {
            var title = E2E.ReadString(song, "title") ?? E2E.ReadString(song, "name");
            return !string.IsNullOrWhiteSpace(title) && !playedTitles.Contains(title);
        });
        Assert.That(scrobbleSong, Is.Not.Null,
            "Every Navidrome track was already played; no unplayed track for the scrobble check.");
        var scrobbleId = E2E.ReadString(scrobbleSong!, "id");
        var scrobbleTitle = E2E.ReadString(scrobbleSong!, "title")
                            ?? E2E.ReadString(scrobbleSong!, "name");
        Assert.That(scrobbleId, Is.Not.Empty);
        Assert.That(scrobbleTitle, Is.Not.Empty);
        var eventsBefore = beforeEvents.Count;
        await navidrome.ScrobbleAsync(scrobbleId);
        await E2E.WaitUntilAsync(async () =>
        {
            var events = await _brain.EventsAsync();
            return events.Any(item =>
                string.Equals(E2E.ReadString(item, "title"), scrobbleTitle,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(E2E.ReadString(item, "eventType"), "completed",
                    StringComparison.OrdinalIgnoreCase));
        }, TimeSpan.FromSeconds(30), "Navidrome scrobble to reach MelodyBrain");
        var scrobbledEvents = await _brain.EventsAsync();
        Assert.That(scrobbledEvents.Count, Is.GreaterThan(eventsBefore));
    }
}
