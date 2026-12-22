using System.Net;
using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

public sealed partial class LiveStackScenarios
{
    [Test, Order(10)]
    public async Task Scenario10_RealActivityServerBlockingMidSkipListenBrainzAndJellyfinSync()
    {
        E2E.Section("Scenario 10: activity feed, server blocking, mid-skip, ListenBrainz masking, and Jellyfin sync API");
        EnsureTracks();

        using var brainApi = new HttpApi("melodybrain", _brain.BaseUri);
        using var bridgeApi = new HttpApi("melodybridge", _bridge.BaseUri);

        // 1. Activity feed
        var activityResponse = await brainApi.GetAsync("/api/v1/activity?limit=100");
        Assert.That(activityResponse.Ok, Is.True, activityResponse.ToString());
        var activityItems = (activityResponse.Json as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        Assert.That(activityItems, Is.Not.Empty,
            "GET /api/v1/activity returned no events after full-stack scenarios.");
        foreach (var entry in activityItems)
        {
            Assert.Multiple(() =>
            {
                Assert.That(E2E.ReadString(entry, "category"), Is.Not.Empty);
                Assert.That(E2E.ReadString(entry, "source"), Is.Not.Empty);
                Assert.That(E2E.ReadString(entry, "summary"), Is.Not.Empty);
                Assert.That(E2E.ReadString(entry, "status"), Is.Not.Empty);
            });
        }
        Assert.That(activityItems.Any(entry => !string.IsNullOrWhiteSpace(E2E.ReadString(entry, "rawJson"))),
            Is.True, "No activity event carried rawJson for the developer view.");
        Assert.That(activityItems.Any(entry =>
                string.Equals(E2E.ReadString(entry, "category"), "downloads", StringComparison.OrdinalIgnoreCase)),
            Is.True, "Activity feed did not record any download event.");
        Assert.That(activityItems.Any(entry =>
            {
                var cat = E2E.ReadString(entry, "category").ToLowerInvariant();
                return cat is "recommendations" or "queue" or "recommend" or "smart_shuffle" or "audiomuse" or "instant_mix";
            }),
            Is.True, "Activity feed did not record any recommendation or compat event.");

        var downloadActivity = await brainApi.GetAsync("/api/v1/activity?category=downloads&limit=20");
        Assert.That(downloadActivity.Ok, Is.True, downloadActivity.ToString());
        var downloadItems = (downloadActivity.Json as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        Assert.That(downloadItems, Is.Not.Empty,
            "Filtered download activity feed returned no events.");
        Assert.That(downloadItems.All(entry =>
                string.Equals(E2E.ReadString(entry, "category"), "downloads", StringComparison.OrdinalIgnoreCase)),
            Is.True, "Filtered download activity feed contained another category.");
        E2E.Log($"Activity feed verified: {activityItems.Count} total, {downloadItems.Count} download events");

        // 2. Server listing, blocking, unblocking, and deletion
        var serversResponse = await brainApi.GetAsync("/api/v1/servers");
        Assert.That(serversResponse.Ok, Is.True, serversResponse.ToString());
        var servers = (serversResponse.Json as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        var hubServer = servers.FirstOrDefault(s =>
            string.Equals(E2E.ReadString(s, "serverId"), _jellyfinServerId, StringComparison.Ordinal));
        var pluginServer = servers.FirstOrDefault(s =>
            string.Equals(E2E.ReadString(s, "serverId"), PluginServerId, StringComparison.Ordinal));
        Assert.Multiple(() =>
        {
            Assert.That(hubServer, Is.Not.Null, $"Server list missing {_jellyfinServerId}.");
            Assert.That(pluginServer, Is.Not.Null, $"Server list missing {PluginServerId}.");
            Assert.That(E2E.ReadBool(hubServer, "isBlocked"), Is.False);
            Assert.That(E2E.ReadBool(pluginServer, "isBlocked"), Is.False);
        });

        const string tempServerId = "e2e-block-check";
        var registered = await _brain.RegisterServerAsync(
            tempServerId, "jellyfin", "E2E Block Check", "1.0.9.1", ["events"]);
        Assert.That(E2E.ReadBool(registered, "ok"), Is.True, registered.ToString());

        var blocked = await brainApi.PostAsync($"/api/v1/servers/{tempServerId}/block");
        Assert.That(blocked.Ok, Is.True, blocked.ToString());
        Assert.That(E2E.ReadBool(blocked.Json, "isBlocked"), Is.True,
            "Blocking server did not set isBlocked=true.");

        var blockedHeartbeat = await brainApi.PostAsync("/api/v1/servers/heartbeat", new
        {
            serverId = tempServerId,
            serverType = "jellyfin",
        });
        Assert.That(blockedHeartbeat.Status, Is.EqualTo(HttpStatusCode.Forbidden),
            $"Blocked server heartbeat was not rejected with 403: {blockedHeartbeat}");

        var blockedClientEvent = await brainApi.PostAsync("/api/v1/activity/client-event", new
        {
            serverId = tempServerId,
            category = "queue",
            summary = "blocked check",
        });
        Assert.That(blockedClientEvent.Status, Is.EqualTo(HttpStatusCode.Forbidden),
            $"Blocked server client-event was not rejected with 403: {blockedClientEvent}");

        var unblocked = await brainApi.PostAsync($"/api/v1/servers/{tempServerId}/unblock");
        Assert.That(unblocked.Ok, Is.True, unblocked.ToString());
        Assert.That(E2E.ReadBool(unblocked.Json, "isBlocked"), Is.False,
            "Unblocking server did not set isBlocked=false.");

        var unblockedHeartbeat = await brainApi.PostAsync("/api/v1/servers/heartbeat", new
        {
            serverId = tempServerId,
            serverType = "jellyfin",
        });
        Assert.That(unblockedHeartbeat.Ok, Is.True, unblockedHeartbeat.ToString());

        var deleted = await brainApi.DeleteAsync($"/api/v1/servers/{tempServerId}");
        Assert.That(deleted.Status, Is.EqualTo(HttpStatusCode.NoContent),
            $"Deleting temporary server did not return 204: {deleted}");

        var afterDelete = await brainApi.GetAsync("/api/v1/servers");
        Assert.That(afterDelete.Ok, Is.True, afterDelete.ToString());
        var remainingServers = (afterDelete.Json as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        Assert.That(remainingServers.Any(s =>
                string.Equals(E2E.ReadString(s, "serverId"), tempServerId, StringComparison.Ordinal)),
            Is.False, "Deleted temporary server still appeared in GET /api/v1/servers.");
        E2E.Log("Server block, 403 enforcement, unblock, and delete verified");

        // 3. Mid-skip classification (>25s play is mid_skip, not early_skip) via real Jellyfin plugin
        var freshItems = await _jellyfin.AudioItemsAsync();
        var oneMoreTime = freshItems.FirstOrDefault(candidate =>
            string.Equals(candidate.Artist, "Daft Punk", StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.Name, "One More Time", StringComparison.OrdinalIgnoreCase));
        Assert.That(oneMoreTime, Is.Not.Null,
            "Jellyfin no longer lists Daft Punk - One More Time for the mid-skip check.");

        var midSkipDeviceId = "e2e-midskip-" + (E2E.Optional("E2E_RUN_ID") ?? Guid.NewGuid().ToString("N"));
        var login = await _jellyfin.AuthenticateAsync(_meta.Username, _meta.Password, midSkipDeviceId);
        await using (var session = new JellyfinSessionClient(
                         _jellyfin.BaseUri, _meta.ApiKey, login.Token, login.UserId, midSkipDeviceId))
        {
            await session.ConnectAsync();
            await session.PostCapabilitiesAsync();
            await session.WaitForSessionAsync(TimeSpan.FromSeconds(60));
            const long midSkipTicks = 65L * 10_000_000L;
            await session.ReportPlayingAsync(oneMoreTime!.Id, 0);
            await Task.Delay(TimeSpan.FromSeconds(2));
            await session.ReportProgressAsync(oneMoreTime.Id, midSkipTicks);
            await Task.Delay(TimeSpan.FromSeconds(1));
            await session.ReportStoppedAsync(oneMoreTime.Id, midSkipTicks);
        }

        List<Dictionary<string, object?>> midSkipEvents = new();
        await E2E.WaitUntilAsync(() =>
        {
            using var db = new Sqlite(_brain.DatabasePath, writable: false);
            midSkipEvents = db.Query(
                """
                SELECT id, server_item_id, artist, title, listened_seconds,
                       duration_seconds, completion_ratio, event_type, source
                FROM listening_events
                WHERE source = $source AND server_item_id = $itemId AND listened_seconds >= 60
                ORDER BY id DESC
                LIMIT 5
                """,
                ("$source", $"plugin:{PluginServerId}"),
                ("$itemId", oneMoreTime!.Id));
            return Task.FromResult(midSkipEvents.Count > 0);
        }, TimeSpan.FromSeconds(45), "the plugin to push the 65s mid_skip event");

        var midSkipEvent = midSkipEvents[0];
        Assert.Multiple(() =>
        {
            Assert.That(Sqlite.Text(midSkipEvent, "event_type"), Is.EqualTo("mid_skip"),
                "A 65s play must be classified as mid_skip, not early_skip.");
            Assert.That(Sqlite.Number(midSkipEvent, "listened_seconds") ?? 0,
                Is.InRange(60, 75));
            Assert.That(Sqlite.Number(midSkipEvent, "duration_seconds") ?? 0,
                Is.EqualTo(oneMoreTime!.DurationSeconds).Within(5));
        });
        E2E.Log($"Mid-skip verified: {Sqlite.Text(midSkipEvent, "event_type")} "
                + $"({Sqlite.Number(midSkipEvent, "listened_seconds")}s of "
                + $"{Sqlite.Number(midSkipEvent, "duration_seconds")}s)");

        // 4. ListenBrainz settings persistence and token masking
        await _brain.UpdateSettingsAsync(settings =>
        {
            settings["listenBrainzUsername"] = "e2e-lb-user";
            settings["listenBrainzToken"] = "Token e2e-secret-987654321";
            settings["listenBrainzAutoSyncEnabled"] = true;
            settings["listenBrainzSyncIntervalHours"] = 12;
            settings["autoRefreshAfterDownload"] = true;
        });

        var lbSettings = await brainApi.GetAsync("/api/settings");
        Assert.That(lbSettings.Ok, Is.True, lbSettings.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(lbSettings.Body, Does.Not.Contain("e2e-secret-987654321"),
                "Raw ListenBrainz token leaked in GET /api/settings.");
            Assert.That(E2E.ReadString(lbSettings.Json, "listenBrainzUsername"), Is.EqualTo("e2e-lb-user"));
            Assert.That(E2E.ReadBool(lbSettings.Json, "hasListenBrainzToken"), Is.True);
            Assert.That(E2E.ReadString(lbSettings.Json, "listenBrainzTokenHint"), Is.Not.Empty);
            Assert.That(E2E.ReadBool(lbSettings.Json, "listenBrainzAutoSyncEnabled"), Is.True);
            Assert.That(E2E.ReadLong(lbSettings.Json, "listenBrainzSyncIntervalHours"), Is.EqualTo(12));
            Assert.That(E2E.ReadBool(lbSettings.Json, "autoRefreshAfterDownload"), Is.True);
        });

        await _brain.UpdateSettingsAsync(settings =>
        {
            settings["clearListenBrainzToken"] = true;
            settings["listenBrainzUsername"] = "";
            settings["listenBrainzAutoSyncEnabled"] = false;
            settings["listenBrainzSyncIntervalHours"] = 24;
        });

        var clearedSettings = await brainApi.GetAsync("/api/settings");
        Assert.That(clearedSettings.Ok, Is.True, clearedSettings.ToString());
        Assert.That(E2E.ReadBool(clearedSettings.Json, "hasListenBrainzToken"), Is.False,
            "Clearing ListenBrainz token did not clear hasListenBrainzToken.");
        E2E.Log("ListenBrainz settings persistence and token masking verified");

        // 5. MelodyBridge per-playlist Jellyfin API and on-demand sync API
        var getJellyfin = await bridgeApi.GetAsync("/api/v1/playlists/system-downloads/jellyfin");
        Assert.That(getJellyfin.Ok, Is.True, getJellyfin.ToString());
        Assert.That(E2E.ReadString(getJellyfin.Json, "playlist_id"), Is.EqualTo("system-downloads"));

        var putJellyfin = await bridgeApi.PutAsync("/api/v1/playlists/system-downloads/jellyfin", new
        {
            publish_to_media_server = true,
            jellyfin_source_archive_profile_id = "primary",
        });
        Assert.That(putJellyfin.Ok, Is.True, putJellyfin.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadBool(putJellyfin.Json, "publish_to_media_server"), Is.True);
            Assert.That(E2E.ReadString(putJellyfin.Json, "jellyfin_source_archive_profile_id"),
                Is.EqualTo("primary"));
        });

        var verifyJellyfin = await bridgeApi.GetAsync("/api/v1/playlists/system-downloads/jellyfin");
        Assert.That(verifyJellyfin.Ok, Is.True, verifyJellyfin.ToString());
        Assert.That(E2E.ReadString(verifyJellyfin.Json, "jellyfin_source_archive_profile_id"),
            Is.EqualTo("primary"));

        var restoreJellyfin = await bridgeApi.PutAsync("/api/v1/playlists/system-downloads/jellyfin", new
        {
            publish_to_media_server = true,
            jellyfin_source_archive_profile_id = "",
        });
        Assert.That(restoreJellyfin.Ok, Is.True, restoreJellyfin.ToString());

        var syncResponse = await bridgeApi.PostAsync("/api/v1/maintenance/jellyfin-sync", new
        {
            playlist_id = "system-downloads",
            backfill_missing = true,
            publish_playlists = false,
            trigger_scan = true,
        });
        Assert.That(syncResponse.Ok, Is.True, syncResponse.ToString());
        var warnings = syncResponse.Json?["warnings"] as JsonArray;
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadString(syncResponse.Json, "status"), Is.EqualTo("completed"));
            Assert.That(E2E.ReadBool(syncResponse.Json, "scan_triggered"), Is.True);
            Assert.That(warnings, Is.Not.Null.And.Empty,
                $"On-demand jellyfin-sync returned warnings: {syncResponse.Body}");
        });
        E2E.Log("MelodyBridge per-playlist Jellyfin API and on-demand sync API verified");
    }
}
