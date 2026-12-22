using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

public sealed partial class LiveStackScenarios
{
    [Test, Order(8)]
    public async Task Scenario08_RealJellyfinPluginInstantMixAndAudioMuseCompat()
    {
        E2E.Section("Scenario 8: real Jellyfin plugin InstantMix and AudioMuseAI compat routes");
        EnsureTracks();

        var pluginDir = E2E.Required("E2E_PLUGIN_DIR");
        var meta = E2E.Parse(
            await File.ReadAllTextAsync(Path.Combine(pluginDir, "meta.json")), "plugin meta.json");
        var pluginVersion = E2E.ReadString(meta, "version");

        using var admin = new HttpApi(
            "jellyfin-plugin", _jellyfin.BaseUri, "Authorization",
            $"MediaBrowser Token=\"{_jellyfin.ApiKey}\"");
        var login = await _jellyfin.AuthenticateAsync(
            _meta.Username, _meta.Password,
            "e2e-compat-" + (E2E.Optional("E2E_RUN_ID") ?? Guid.NewGuid().ToString("N")));
        using var user = new HttpApi(
            "jellyfin-plugin-user", _jellyfin.BaseUri, "Authorization",
            $"MediaBrowser Token=\"{login.Token}\"");

        // Make sure the compat API is on in the real plugin configuration,
        // the same way a user enables it on the plugin settings page.
        var config = await admin.GetAsync($"/Plugins/{PluginGuid}/Configuration");
        Assert.That(config.Ok, Is.True, config.ToString());
        if (config.Json is JsonObject configObject
            && (configObject["EnableAudioMuseCompatApi"]?.GetValueKind()
                    != System.Text.Json.JsonValueKind.True
                || configObject["EnableInstantMix"]?.GetValueKind()
                    != System.Text.Json.JsonValueKind.True))
        {
            configObject["EnableAudioMuseCompatApi"] = true;
            configObject["EnableInstantMix"] = true;
            var saved = await admin.PostAsync($"/Plugins/{PluginGuid}/Configuration", configObject);
            Assert.That(saved.Ok, Is.True, saved.ToString());
        }

        var info = await user.GetAsync("/AudioMuseAI/info");
        Assert.That(info.Ok, Is.True, info.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(ReadAny(info.Json, "Version"), Is.EqualTo(pluginVersion),
                "AudioMuseAI info reports a different plugin version than the installed package.");
        });
        var endpoints = new List<string>();
        if (info.Json is JsonObject infoObject
            && infoObject["AvailableEndpoints"] is JsonArray endpointArray)
        {
            endpoints = endpointArray.Select(node => node?.ToString() ?? string.Empty).ToList();
        }
        Assert.That(endpoints, Is.SupersetOf(new[]
        {
            "GET /AudioMuseAI/health",
            "GET /AudioMuseAI/info",
            "GET /AudioMuseAI/similar_tracks",
            "GET /AudioMuseAI/find_path",
            "GET /AudioMuseAI/similar_artists",
            "GET /AudioMuseAI/search_tracks",
        }), "AudioMuseAI info does not advertise every compat endpoint.");

        var compatHealth = await user.GetAsync("/AudioMuseAI/health");
        Assert.That(compatHealth.Ok, Is.True,
            $"AudioMuseAI health did not answer from the real Hub: {compatHealth}");
        E2E.Log("AudioMuseAI info and health answered from the live plugin and Hub.");

        // Resolve the current Jellyfin items by title and artist instead
        // of reusing the ids captured in scenario 1: the scenario 5
        // quality upgrade can replace the opus file (and its Jellyfin
        // item) with a FLAC file under a new item id.
        var freshItems = await _jellyfin.AudioItemsAsync();
        JellyfinAudio FreshItem(string artist, string title)
        {
            var item = freshItems.FirstOrDefault(candidate =>
                string.Equals(candidate.Artist, artist, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.Name, title, StringComparison.OrdinalIgnoreCase));
            Assert.That(item, Is.Not.Null,
                $"Jellyfin no longer lists {artist} - {title} for the compat checks.");
            return item!;
        }

        var seed = _tracks.Single(track => track.Title == "One More Time");
        var seedItem = FreshItem(seed.Artist, seed.Title);
        var seedN = Guid.Parse(seedItem.Id).ToString("N");

        var similar = await user.GetAsync(
            $"/AudioMuseAI/similar_tracks?item_id={Uri.EscapeDataString(seedItem.Id)}&n=10");
        Assert.That(similar.Ok, Is.True, similar.ToString());
        var similarItems = (similar.Json as JsonArray ?? new JsonArray()).OfType<JsonNode>().ToList();
        Assert.That(similarItems, Is.Not.Empty,
            "AudioMuseAI similar_tracks returned no in-library tracks.");
        foreach (var item in similarItems)
        {
            var itemId = ReadAny(item, "item_id");
            Assert.That(Guid.TryParse(itemId, out var parsed), Is.True,
                $"similar_tracks returned an invalid item_id: {itemId}");
            Assert.That(itemId, Is.Not.EqualTo(seedN),
                "similar_tracks returned the seed track itself.");
            var real = await _jellyfin.AudioItemAsync(itemId);
            Assert.That(real, Is.Not.Null,
                $"similar_tracks returned {itemId}, which is not a real Jellyfin item.");
            Assert.Multiple(() =>
            {
                Assert.That(ReadAny(item, "author"),
                    Is.EqualTo(real!.Artist).IgnoreCase);
                Assert.That(ReadAny(item, "title"),
                    Is.EqualTo(real.Name).IgnoreCase);
                Assert.That(double.TryParse(ReadAny(item, "distance"),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var distance)
                    && distance is >= 0 and <= 1, Is.True,
                    "similar_tracks distance is outside the 0 to 1 range.");
            });
        }
        E2E.Log($"AudioMuseAI similar_tracks: {similarItems.Count} real in-library tracks");

        var end = _tracks.Single(track => track.Title == "Stranded");
        var endItem = FreshItem(end.Artist, end.Title);
        var endN = Guid.Parse(endItem.Id).ToString("N");
        var path = await user.GetAsync(
            "/AudioMuseAI/find_path"
            + $"?start_song_id={Uri.EscapeDataString(seedItem.Id)}"
            + $"&end_song_id={Uri.EscapeDataString(endItem.Id)}&max_steps=10");
        Assert.That(path.Ok, Is.True, path.ToString());
        var pathItems = (path.Json?["path"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        Assert.That(pathItems.Count, Is.GreaterThanOrEqualTo(2),
            "AudioMuseAI find_path did not return a path between the two real tracks.");
        var pathIds = pathItems.Select(item => ReadAny(item, "item_id")).ToList();
        Assert.That(pathIds, Does.Contain(seedN),
            "find_path result does not contain the start track.");
        Assert.That(pathIds, Does.Contain(endN),
            "find_path result does not contain the end track.");
        Assert.That(pathIds.IndexOf(seedN), Is.LessThan(pathIds.IndexOf(endN)),
            "find_path result puts the end track before the start track.");
        foreach (var item in pathItems)
        {
            var itemId = ReadAny(item, "item_id");
            var real = await _jellyfin.AudioItemAsync(itemId);
            Assert.That(real, Is.Not.Null,
                $"find_path returned {itemId}, which is not a real Jellyfin item.");
            Assert.Multiple(() =>
            {
                Assert.That(ReadAny(item, "author"), Is.EqualTo(real!.Artist).IgnoreCase);
                Assert.That(ReadAny(item, "title"), Is.EqualTo(real.Name).IgnoreCase);
            });
        }
        E2E.Log($"AudioMuseAI find_path: {pathItems.Count} steps from {seed.Label} to {end.Label}");

        var mix = await user.GetAsync($"/Songs/{seedItem.Id}/InstantMix?limit=10");
        Assert.That(mix.Ok, Is.True, mix.ToString());
        var mixItems = (mix.Json?["Items"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        if (mixItems.Count == 0 && mix.Json is JsonObject mixObject)
        {
            foreach (var pair in mixObject)
            {
                if (pair.Value is JsonArray array
                    && string.Equals(pair.Key, "items", StringComparison.OrdinalIgnoreCase))
                {
                    mixItems = array.OfType<JsonNode>().ToList();
                    break;
                }
            }
        }
        Assert.That(mixItems, Is.Not.Empty,
            "GET /Songs/{id}/InstantMix returned no tracks from the live Jellyfin server.");
        foreach (var item in mixItems)
        {
            var itemId = ReadAny(item, "Id");
            Assert.That(Guid.TryParse(itemId, out var parsedItem), Is.True,
                $"InstantMix returned an invalid item id: {itemId}");
            Assert.That(parsedItem, Is.Not.EqualTo(Guid.Parse(seedItem.Id)),
                "InstantMix returned the seed track itself.");
            var real = await _jellyfin.AudioItemAsync(itemId);
            Assert.That(real, Is.Not.Null,
                $"InstantMix returned {itemId}, which is not a real Jellyfin item.");
        }
        E2E.Log($"InstantMix: {mixItems.Count} real tracks for {seed.Label}");

        var search = await user.GetAsync("/AudioMuseAI/search_tracks?q=One%20More%20Time&n=10");
        Assert.That(search.Ok, Is.True, search.ToString());
        var searchItems = (search.Json as JsonArray ?? new JsonArray()).OfType<JsonNode>().ToList();
        Assert.That(searchItems, Is.Not.Empty,
            "AudioMuseAI search_tracks returned no results for One More Time.");
        var foundSeed = false;
        foreach (var item in searchItems)
        {
            var itemId = ReadAny(item, "item_id");
            Assert.That(Guid.TryParse(itemId, out _), Is.True,
                $"search_tracks returned an invalid item_id: {itemId}");
            var real = await _jellyfin.AudioItemAsync(itemId);
            Assert.That(real, Is.Not.Null,
                $"search_tracks returned {itemId}, which is not a real Jellyfin item.");
            var author = ReadAny(item, "author");
            var title = ReadAny(item, "title");
            if (string.Equals(itemId, seedN, StringComparison.OrdinalIgnoreCase)
                || (string.Equals(author, "Daft Punk", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(title, "One More Time", StringComparison.OrdinalIgnoreCase)))
            {
                foundSeed = true;
            }
        }
        Assert.That(foundSeed, Is.True,
            "AudioMuseAI search_tracks did not return Daft Punk - One More Time.");
        E2E.Log($"AudioMuseAI search_tracks: {searchItems.Count} real tracks for 'One More Time'");

        var similarArtists = await user.GetAsync(
            $"/AudioMuseAI/similar_artists?item_id={Uri.EscapeDataString(seedItem.Id)}&n=5");
        Assert.That(similarArtists.Ok, Is.True, similarArtists.ToString());
        var artistItems = (similarArtists.Json as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        Assert.That(artistItems, Is.Not.Empty,
            "AudioMuseAI similar_artists returned no artists.");
        var artistNames = new List<string>();
        foreach (var entry in artistItems)
        {
            var artist = ReadAny(entry, "artist");
            Assert.That(artist, Is.Not.Empty, "similar_artists returned an empty artist name.");
            Assert.That(artist, Is.Not.EqualTo(seed.Artist).IgnoreCase,
                "similar_artists returned the seed artist itself.");
            Assert.That(double.TryParse(ReadAny(entry, "distance"),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var distance)
                && distance is >= 0 and <= 1, Is.True,
                $"similar_artists distance is outside the 0 to 1 range for {artist}.");
            var sampleItemId = ReadAny(entry, "sample_item_id");
            if (!string.IsNullOrWhiteSpace(sampleItemId))
            {
                var real = await _jellyfin.AudioItemAsync(sampleItemId);
                Assert.That(real, Is.Not.Null,
                    $"similar_artists returned sample_item_id {sampleItemId}, which is not a real Jellyfin item.");
            }
            artistNames.Add(artist);
        }
        E2E.Log($"AudioMuseAI similar_artists: {string.Join(", ", artistNames)}");
    }
}
