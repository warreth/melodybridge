using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

public sealed partial class LiveStackScenarios
{
    private const string PluginServerId = "jellyfin-plugin-e2e";
    private const string PluginGuid = "e6f4a8d2-5b1c-4f2d-9e1a-7c3b8f2014d9";

    [Test, Order(6)]
    public async Task Scenario06_RealJellyfinPluginLibraryEventsRecommendationsExtendAndUndo()
    {
        E2E.Section("Scenario 6: freshly built MelodyBrain Jellyfin plugin");
        EnsureTracks();

        var pluginDir = E2E.Required("E2E_PLUGIN_DIR");
        var dllPath = Path.Combine(pluginDir, "MelodyBrain.JellyfinPlugin.dll");
        var metaPath = Path.Combine(pluginDir, "meta.json");
        Assert.That(File.Exists(dllPath), Is.True,
            $"The freshly built plugin DLL is missing at {dllPath}.");
        Assert.That(File.Exists(metaPath), Is.True,
            $"The freshly built plugin manifest is missing at {metaPath}.");
        Assert.That(new FileInfo(dllPath).Length, Is.GreaterThan(0));
        var pluginFiles = Directory.GetFiles(pluginDir)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Cast<string>()
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.That(pluginFiles, Is.SupersetOf(new[]
        {
            "MelodyBrain.JellyfinPlugin.dll",
            "meta.json",
        }), "The plugin folder is missing required package files.");
        Assert.That(pluginFiles.All(name => name is "MelodyBrain.JellyfinPlugin.dll" or "meta.json" or "melodybrain-icon.png"), Is.True,
            "The plugin folder contains unexpected host or build sidecar files.");

        var meta = E2E.Parse(await File.ReadAllTextAsync(metaPath), "plugin meta.json");
        var pluginGuid = E2E.ReadString(meta, "guid");
        var pluginVersion = E2E.ReadString(meta, "version");
        var assemblyVersion = System.Reflection.AssemblyName.GetAssemblyName(dllPath)
            .Version?.ToString() ?? string.Empty;
        Assert.Multiple(() =>
        {
            Assert.That(pluginGuid, Is.EqualTo(PluginGuid));
            Assert.That(pluginVersion, Does.Match(@"^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$"),
                "The plugin manifest does not carry a four-part version.");
            Assert.That(pluginVersion, Is.EqualTo(assemblyVersion),
                "The plugin manifest version differs from the built assembly.");
            Assert.That(E2E.ReadString(meta, "targetAbi"), Is.EqualTo("12.0.0.0"),
                "The plugin manifest does not target Jellyfin 12.");
            Assert.That(E2E.ReadString(meta, "name"), Is.EqualTo("MelodyBrain"));
        });

        using var admin = new HttpApi(
            "jellyfin-plugin", _jellyfin.BaseUri, "Authorization",
            $"MediaBrowser Token=\"{_jellyfin.ApiKey}\"");

        // Jellyfin must have discovered and activated the real assembly.
        var plugins = await admin.GetAsync("/Plugins");
        Assert.That(plugins.Ok, Is.True, plugins.ToString());
        var loaded = (plugins.Json as JsonArray ?? new JsonArray())
            .OfType<JsonNode>()
            .FirstOrDefault(item => string.Equals(
                ReadAny(item, "Name"), "MelodyBrain", StringComparison.Ordinal));
        Assert.That(loaded, Is.Not.Null,
            "Jellyfin did not list the MelodyBrain plugin in /Plugins.");
        var loadedId = ReadAny(loaded, "Id");
        var loadedVersion = ReadAny(loaded, "Version");
        var loadedStatus = ReadAny(loaded, "Status");
        Assert.That(Guid.TryParse(loadedId, out var loadedGuid), Is.True,
            $"Jellyfin returned an invalid plugin id: {loadedId}");
        Assert.Multiple(() =>
        {
            Assert.That(loadedGuid, Is.EqualTo(Guid.Parse(pluginGuid)),
                "Jellyfin loaded a different plugin id than the built meta.json.");
            Assert.That(loadedVersion, Is.EqualTo(assemblyVersion),
                "Jellyfin reports a different plugin version than the built package.");
            Assert.That(loadedStatus, Is.EqualTo("Active"),
                $"The plugin is not active: {loadedStatus}");
        });
        E2E.Log($"Jellyfin loaded MelodyBrain plugin {loadedVersion} ({loadedId}, {loadedStatus})");

        // Configure the real plugin through Jellyfin's own plugin configuration API.
        var config = new Dictionary<string, object?>
        {
            ["MelodyBrainUrl"] = _brain.BaseUri.ToString().TrimEnd('/'),
            ["ServerId"] = PluginServerId,
            ["ServerName"] = "E2E Jellyfin Plugin",
            ["EnableEventTracking"] = true,
            ["EnableLibrarySync"] = true,
            ["EnableInstantMix"] = true,
            ["AutoPrefetchMissing"] = false,
            ["AutoSyncScheduledMixes"] = false,
            ["SyncBatchSize"] = 250,
        };
        var saved = await admin.PostAsync($"/Plugins/{pluginGuid}/Configuration", config);
        Assert.That(saved.Ok, Is.True, saved.ToString());
        var savedConfig = await admin.GetAsync($"/Plugins/{pluginGuid}/Configuration");
        Assert.That(savedConfig.Ok, Is.True, savedConfig.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(ReadAny(savedConfig.Json, "MelodyBrainUrl"),
                Is.EqualTo(_brain.BaseUri.ToString().TrimEnd('/')));
            Assert.That(ReadAny(savedConfig.Json, "ServerId"), Is.EqualTo(PluginServerId));
        });

        var pluginStatus = await admin.GetAsync("/MelodyBrain/status");
        Assert.That(pluginStatus.Ok, Is.True, pluginStatus.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadBool(pluginStatus.Json, "reachable"), Is.True,
                "The loaded plugin cannot reach the real MelodyBrain Hub.");
            Assert.That(E2E.ReadBool(pluginStatus.Json, "modelReady"), Is.True,
                "The loaded plugin reports that the model is not ready.");
        });

        var test = await admin.PostAsync("/MelodyBrain/test-connection", new
        {
            melodyBrainUrl = _brain.BaseUri.ToString().TrimEnd('/'),
        });
        Assert.That(test.Ok, Is.True, test.ToString());
        Assert.That(E2E.ReadBool(test.Json, "ok"), Is.True, test.ToString());

        var audioBefore = await _jellyfin.AudioItemsAsync();
        var sync = await admin.PostAsync("/MelodyBrain/sync-now");
        Assert.That(sync.Ok, Is.True, sync.ToString());
        var tracksSynced = E2E.ReadLong(sync.Json, "tracksSynced") ?? 0;
        var playlistsSynced = E2E.ReadLong(sync.Json, "playlistsSynced") ?? 0;
        var favoriteUsersSynced = E2E.ReadLong(sync.Json, "favoriteUsersSynced") ?? 0;
        E2E.Log($"Plugin sync: {tracksSynced} tracks, {playlistsSynced} playlists, "
                + $"{favoriteUsersSynced} favorite users");
        Assert.Multiple(() =>
        {
            Assert.That(tracksSynced, Is.GreaterThanOrEqualTo(audioBefore.Count),
                "The plugin did not push the real Jellyfin library to the Hub.");
            Assert.That(playlistsSynced, Is.GreaterThanOrEqualTo(1),
                "The plugin did not push the real Jellyfin playlists to the Hub.");
            Assert.That(favoriteUsersSynced, Is.GreaterThanOrEqualTo(1),
                "The plugin did not push real Jellyfin favorites to the Hub.");
        });

        var pluginMap = _brain.ServerLibraryMapRows(PluginServerId);
        Assert.That(pluginMap, Has.Count.GreaterThanOrEqualTo(audioBefore.Count),
            "The Hub's server_library_map has no complete plugin library.");
        Assert.That(pluginMap.All(row => Sqlite.Number(row, "track_id") is not null), Is.True,
            "The plugin library map contains tracks that did not match the 1M model.");
        var seedRow = pluginMap.FirstOrDefault(row =>
            string.Equals(Sqlite.Text(row, "title"), "One More Time",
                StringComparison.OrdinalIgnoreCase));
        Assert.That(seedRow, Is.Not.Null,
            "The plugin library sync did not map One More Time to the model.");
        var seedTrackId = Sqlite.Number(seedRow!, "track_id") ?? 0;
        Assert.That(seedTrackId, Is.GreaterThan(0));
        E2E.Log($"Plugin library: {pluginMap.Count} tracks, seed track {seedTrackId}");

        // Real Jellyfin playback must reach the plugin and land in the Hub as
        // an early_skip. This is the plugin's own session listener, not a
        // direct Hub POST.
        var eventTrack = _tracks.Single(track => track.Title == "Around the World");
        var deviceId = "e2e-plugin-" + (E2E.Optional("E2E_RUN_ID") ?? Guid.NewGuid().ToString("N"));
        var login = await _jellyfin.AuthenticateAsync(
            _meta.Username, _meta.Password, deviceId);
        await using (var session = new JellyfinSessionClient(
                         _jellyfin.BaseUri, _meta.ApiKey, login.Token, login.UserId, deviceId))
        {
            await session.ConnectAsync();
            await session.PostCapabilitiesAsync();
            await session.WaitForSessionAsync(TimeSpan.FromSeconds(60));
            var earlyTicks = (long)Math.Round(15 * 10_000_000.0);
            await session.ReportPlayingAsync(eventTrack.Item.Id, 0);
            await Task.Delay(TimeSpan.FromSeconds(3));
            await session.ReportProgressAsync(eventTrack.Item.Id, earlyTicks);
            await Task.Delay(TimeSpan.FromSeconds(2));
            await session.ReportStoppedAsync(eventTrack.Item.Id, earlyTicks);
        }

        List<Dictionary<string, object?>> pluginEvents = new();
        await E2E.WaitUntilAsync(() =>
        {
            using var db = new Sqlite(_brain.DatabasePath, writable: false);
            pluginEvents = db.Query(
                """
                SELECT id, server_item_id, artist, title, listened_seconds,
                       duration_seconds, completion_ratio, event_type, source
                FROM listening_events
                WHERE source = $source AND server_item_id = $itemId
                ORDER BY id DESC
                LIMIT 5
                """,
                ("$source", $"plugin:{PluginServerId}"),
                ("$itemId", eventTrack.Item.Id));
            return Task.FromResult(pluginEvents.Count > 0);
        }, TimeSpan.FromSeconds(45), "the plugin to push a real Jellyfin early_skip event");
        var pluginEvent = pluginEvents[0];
        Assert.Multiple(() =>
        {
            Assert.That(Sqlite.Text(pluginEvent, "event_type"), Is.EqualTo("early_skip"));
            Assert.That(Sqlite.Number(pluginEvent, "listened_seconds") ?? 0,
                Is.InRange(10, 25),
                "The plugin did not record a real short listen from the Jellyfin session.");
            Assert.That(Sqlite.Number(pluginEvent, "duration_seconds") ?? 0,
                Is.EqualTo(eventTrack.Item.DurationSeconds).Within(5));
            Assert.That(ReadDouble(pluginEvent, "completion_ratio"), Is.LessThan(0.25));
        });
        E2E.Log($"Plugin event: {Sqlite.Text(pluginEvent, "artist")} - "
                + $"{Sqlite.Text(pluginEvent, "title")} "
                + $"{Sqlite.Text(pluginEvent, "event_type")} "
                + $"({Sqlite.Number(pluginEvent, "listened_seconds")}s of "
                + $"{Sqlite.Number(pluginEvent, "duration_seconds")}s)");

        // Favoriting through Jellyfin must reach the plugin's debounced
        // favorite sync and appear under the plugin's own server id.
        var favoriteTrack = _tracks.Single(track => track.Title == "Stranded");
        await _jellyfin.SetFavoriteAsync(favoriteTrack.Item.Id, true);
        List<Dictionary<string, object?>> favorites = new();
        await E2E.WaitUntilAsync(() =>
        {
            favorites = PluginFavorites(favoriteTrack.Item.Id);
            return Task.FromResult(favorites.Count > 0);
        }, TimeSpan.FromSeconds(45), "the plugin to sync the Jellyfin favorite");
        Assert.That(Sqlite.Number(favorites[0], "track_id"), Is.Not.Null,
            "The plugin favorite did not match the real model.");
        Assert.That(Sqlite.Text(favorites[0], "server_item_id"),
            Is.EqualTo(favoriteTrack.Item.Id));
        E2E.Log($"Plugin favorite synced: {Sqlite.Text(favorites[0], "artist")} - "
                + $"{Sqlite.Text(favorites[0], "title")}");

        await _jellyfin.SetFavoriteAsync(favoriteTrack.Item.Id, false);
        await E2E.WaitUntilAsync(() =>
        {
            favorites = PluginFavorites(favoriteTrack.Item.Id);
            return Task.FromResult(favorites.Count == 0);
        }, TimeSpan.FromSeconds(45), "the plugin to remove the unfavorited track");
        E2E.Log("Plugin unfavorite propagated cleanly.");

        // The plugin's own /MelodyBrain/similar route must return real
        // in-library Jellyfin items from the real Lite model.
        var similar = await admin.GetAsync(
            $"/MelodyBrain/similar?itemId={Uri.EscapeDataString(favoriteTrack.Item.Id)}&limit=10");
        Assert.That(similar.Ok, Is.True, similar.ToString());
        var similarItems = (similar.Json as JsonArray ?? new JsonArray())
            .OfType<JsonNode>()
            .ToList();
        Assert.That(similarItems, Is.Not.Empty,
            "The plugin returned no similar tracks from the real Hub.");
        Assert.That(similarItems.All(item => ReadAnyBool(item, "InLibrary")), Is.True,
            "The plugin returned a missing track despite libraryOnly=true.");
        foreach (var item in similarItems)
        {
            var serverItemId = ReadAny(item, "ServerItemId");
            Assert.That(serverItemId, Is.Not.Empty);
            var realItem = await _jellyfin.AudioItemAsync(serverItemId);
            Assert.That(realItem, Is.Not.Null,
                $"The plugin returned {serverItemId}, which is not a real Jellyfin item.");
        }
        E2E.Log($"Plugin similar: {similarItems.Count} real in-library recommendations");

        // Extend a real Jellyfin playlist through the plugin. The plugin
        // pushes the snapshot, queues the Hub action, and applies the real
        // create_playlist action without the harness touching Jellyfin.
        var playlists = await _jellyfin.PlaylistsAsync();
        var original = playlists.FirstOrDefault(item =>
            string.Equals(item.Name, "E2E Originals", StringComparison.Ordinal));
        Assert.That(original.Id, Is.Not.Empty,
            "The real E2E Originals playlist is missing before plugin extend.");
        var originalIds = await _jellyfin.PlaylistItemIdsAsync(original.Id);
        Assert.That(originalIds, Has.Count.GreaterThanOrEqualTo(2),
            "The real E2E Originals playlist lost too many tracks before the plugin extend.");
        E2E.Log($"Plugin extend source playlist: {originalIds.Count} tracks");

        var extend = await admin.PostAsync(
            $"/MelodyBrain/playlists/{original.Id}/extend", new
            {
                mode = "create_copy",
                limit = 5,
                insertEvery = 2,
                prefetchMissing = false,
            });
        Assert.That(extend.Ok, Is.True, extend.ToString());
        var snapshotId = E2E.ReadString(extend.Json, "snapshotId");
        var targetName = E2E.ReadString(extend.Json, "targetPlaylistName");
        var applied = E2E.ReadLong(extend.Json, "applied") ?? 0;
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadBool(extend.Json, "ok"), Is.True);
            Assert.That(snapshotId, Is.Not.Empty);
            Assert.That(targetName, Does.EndWith(" (Extended)"));
            Assert.That(applied, Is.GreaterThanOrEqualTo(1),
                "The plugin did not apply the queued create_playlist action.");
        });

        (string Id, string Name) extended = default!;
        await E2E.WaitUntilAsync(async () =>
        {
            var current = await _jellyfin.PlaylistsAsync();
            extended = current.FirstOrDefault(item =>
                string.Equals(item.Name, targetName, StringComparison.Ordinal));
            return extended.Id is not null;
        }, TimeSpan.FromSeconds(45), $"the plugin to create {targetName}");
        var originalAfter = await _jellyfin.PlaylistItemIdsAsync(original.Id);
        Assert.That(originalAfter, Is.EqualTo(originalIds),
            "The plugin extend changed the original Jellyfin playlist.");

        var extendedIds = await _jellyfin.PlaylistItemIdsAsync(extended.Id!);
        Assert.That(extendedIds, Has.Count.GreaterThan(originalIds.Count),
            "The plugin extend copy added no recommendation tracks.");
        Assert.That(extendedIds.Take(originalIds.Count), Is.EqualTo(originalIds),
            "The plugin extend copy did not preserve the original order.");
        Assert.That(extendedIds.Except(originalIds, StringComparer.Ordinal), Is.Not.Empty,
            "The plugin extend copy contains only the original tracks.");
        E2E.Log($"Plugin extend created {extended.Name} ({extended.Id}) with "
                + $"{extendedIds.Count} tracks, original {originalIds.Count}");

        using (var db = new Sqlite(_brain.DatabasePath, writable: false))
        {
            var snapshots = db.Query(
                """
                SELECT snapshot_id, server_id, action_type, target_playlist_name
                FROM playlist_action_snapshots
                WHERE snapshot_id = $snapshotId
                """,
                ("$snapshotId", snapshotId));
            Assert.That(snapshots, Has.Count.EqualTo(1),
                "The Hub did not store the plugin playlist snapshot.");
            Assert.That(Sqlite.Text(snapshots[0], "server_id"), Is.EqualTo(PluginServerId));
            Assert.That(Sqlite.Text(snapshots[0], "action_type"), Is.EqualTo("extend"));
        }

        // Undo through the same plugin route must delete the copy and leave
        // the original playlist untouched.
        var undo = await admin.PostAsync(
            $"/MelodyBrain/playlists/{original.Id}/undo"
            + $"?snapshotId={Uri.EscapeDataString(snapshotId)}");
        Assert.That(undo.Ok, Is.True, undo.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadBool(undo.Json, "ok"), Is.True);
            Assert.That(E2E.ReadLong(undo.Json, "applied") ?? 0, Is.GreaterThanOrEqualTo(1),
                "The plugin did not apply the queued delete_playlist action.");
        });
        await E2E.WaitUntilAsync(async () =>
        {
            var current = await _jellyfin.PlaylistsAsync();
            return current.All(item => item.Id != extended.Id);
        }, TimeSpan.FromSeconds(45), "the plugin to delete the extended playlist copy");
        var originalAfterUndo = await _jellyfin.PlaylistItemIdsAsync(original.Id);
        Assert.That(originalAfterUndo, Is.EqualTo(originalIds),
            "The plugin undo changed the original Jellyfin playlist.");
        E2E.Log("Plugin undo deleted the copy and preserved the original playlist.");
    }

    private static bool ReadAnyBool(JsonNode? node, string name) =>
        bool.TryParse(ReadAny(node, name), out var value) && value;

    private static string ReadAny(JsonNode? node, string name)
    {
        if (node is not JsonObject obj)
        {
            return string.Empty;
        }
        foreach (var pair in obj)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value?.ToString() ?? string.Empty;
            }
        }
        return string.Empty;
    }

    private static double ReadDouble(Dictionary<string, object?> row, string name)
    {
        if (!row.TryGetValue(name, out var value) || value is null)
        {
            return 0;
        }
        return value switch
        {
            double number => number,
            float number => number,
            decimal number => (double)number,
            _ => double.TryParse(
                value.ToString(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0,
        };
    }

    private List<Dictionary<string, object?>> PluginFavorites(string itemId)
    {
        using var db = new Sqlite(_brain.DatabasePath, writable: false);
        return db.Query(
            """
            SELECT server_id, user_id, server_item_id, track_id, artist, title
            FROM server_favorites
            WHERE server_id = $serverId AND server_item_id = $itemId
            """,
            ("$serverId", PluginServerId),
            ("$itemId", itemId));
    }
}
