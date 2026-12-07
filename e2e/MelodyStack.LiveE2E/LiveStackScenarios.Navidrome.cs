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

        // 2. Locate indexed tracks on the live Navidrome server.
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

        var token = await navidrome.LoginJellyfinTokenAsync();
        var sonicSim = await navidrome.AudioMuseSimilarAsync(token, firstId, 5);
        Assert.That(sonicSim.Ok, Is.True, sonicSim.ToString());
        Assert.That(sonicSim.Json?.AsArray()?.Count ?? 0, Is.GreaterThan(0), "Expected >=1 track from /AudioMuseAI/similar_tracks");

        var sonicPath = await navidrome.AudioMuseFindPathAsync(token, firstId, secondId, 10);
        Assert.That(sonicPath.Ok, Is.True, sonicPath.ToString());
        var pathArr = sonicPath.Json?["path"]?.AsArray() ?? new JsonArray();
        Assert.That(pathArr.Count, Is.GreaterThanOrEqualTo(2), $"Expected >=2 path steps from /AudioMuseAI/find_path: {sonicPath}");
    }
}
