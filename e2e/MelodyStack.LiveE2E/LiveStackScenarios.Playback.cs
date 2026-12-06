using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

public sealed partial class LiveStackScenarios
{
    private JellyfinSessionClient? _session;
    private string _smartShufflePlaylistId = string.Empty;
    private readonly List<string> _smartShuffleItemIds = new();

    [Test, Order(3)]
    public async Task Scenario03_RealSessionEarlySkipAutoplayAndPrefetch()
    {
        E2E.Section("Scenario 3: live Jellyfin session, Hub events, similar mix and prefetch");
        EnsureTracks();

        // Enable real tracking and auto-prefetch for this run.
        await _brain.UpdateSettingsAsync(settings =>
        {
            settings["trackingEnabled"] = true;
            settings["earlySkipSeconds"] = 3;
            settings["autoPrefetchMissing"] = true;
            settings["autoPrefetchDailyLimit"] = 5;
            settings["downloadFormat"] = "opus";
            settings["downloadTarget"] = "discovery";
            settings["downloadTargetPlaylist"] = "downloads";
        });
        E2E.Log("Tracking and auto-prefetch enabled (cap 5)");

        var deviceId = "e2e-live-" + (E2E.Optional("E2E_RUN_ID") ?? Guid.NewGuid().ToString("N"));
        var login = await _jellyfin.AuthenticateAsync(
            _meta.Username, _meta.Password, deviceId);
        Assert.That(login.Token, Is.Not.Empty);
        Assert.That(login.UserId, Is.EqualTo(_meta.UserId));

        _session = new JellyfinSessionClient(
            _jellyfin.BaseUri, _meta.ApiKey, login.Token, login.UserId, deviceId);
        await _session.ConnectAsync();
        await _session.PostCapabilitiesAsync();

        var sessionNode = await _session.WaitForSessionAsync(TimeSpan.FromSeconds(60));
        Assert.That(E2E.ReadString(sessionNode, "Id"), Is.Not.Empty);
        var topLevelControl = E2E.ReadBool(sessionNode, "SupportsMediaControl");
        var capabilityControl = E2E.ReadBool(sessionNode["Capabilities"], "SupportsMediaControl");
        E2E.Log($"Jellyfin session {E2E.ReadString(sessionNode, "Id")}: "
                + $"SupportsMediaControl(top)={topLevelControl}, "
                + $"Capabilities.SupportsMediaControl={capabilityControl}");
        Assert.That(capabilityControl || topLevelControl, Is.True,
            "Jellyfin did not keep the posted media-control capability.");

        var early = _tracks.Single(track => track.Title == "Stranded");
        var earlyTicks = (long)Math.Round(15 * 10_000_000.0);
        await _session.ReportPlayingAsync(early.Item.Id, 0);
        await Task.Delay(TimeSpan.FromSeconds(3));
        await _session.ReportProgressAsync(early.Item.Id, earlyTicks);
        await Task.Delay(TimeSpan.FromSeconds(2));
        await _session.ReportStoppedAsync(early.Item.Id, earlyTicks);

        var earlyPayload = new
        {
            serverId = _jellyfinServerId,
            userId = _meta.UserId,
            serverItemId = early.Item.Id,
            artist = early.Artist,
            title = early.Title,
            eventType = "early_skip",
            durationSeconds = (int)Math.Round(early.Item.DurationSeconds),
            listenedSeconds = 15,
            playedAt = DateTimeOffset.UtcNow,
        };
        var firstEvent = await _brain.RecordEventAsync(earlyPayload);
        Assert.That(E2E.ReadLong(firstEvent, "accepted"), Is.EqualTo(1),
            $"Expected early_skip to be accepted: {firstEvent}");
        var dupEvent = await _brain.RecordEventAsync(earlyPayload);
        Assert.That(E2E.ReadLong(dupEvent, "deduplicated"), Is.EqualTo(1),
            $"Expected identical early_skip within 2m to be deduplicated: {dupEvent}");

        var recordedEvents = await _brain.EventsAsync();
        var earlyEvent = recordedEvents.FirstOrDefault(item =>
            string.Equals(E2E.ReadString(item, "serverItemId"), early.Item.Id,
                StringComparison.Ordinal)
            && string.Equals(E2E.ReadString(item, "eventType"), "early_skip",
                StringComparison.Ordinal));
        Assert.That(earlyEvent, Is.Not.Null,
            "The recorded early_skip event did not appear in /api/v1/taste/events.");

        var listened = E2E.ReadLong(earlyEvent, "listenedSeconds") ?? 0;
        var duration = E2E.ReadLong(earlyEvent, "durationSeconds") ?? 0;
        var ratio = earlyEvent?["completionRatio"]?.GetValue<double>() ?? 0;
        E2E.Log($"Early skip event: {listened}s of {duration}s ({ratio:P1})");
        Assert.That(listened, Is.EqualTo(15));
        Assert.That(duration, Is.EqualTo(early.Item.DurationSeconds).Within(5),
            "The early-skip event has the wrong track duration.");
        Assert.That(ratio, Is.LessThan(0.25));

        // Report completed playback on Jellyfin and push completed event + similar recs via Hub API.
        var autoplayTrack = _tracks.Single(track => track.Title == "One More Time");
        var jobsBefore = (await _brain.DownloadsAsync()).Select(job => job.Id)
            .ToHashSet(StringComparer.Ordinal);

        await _session.ReportPlayingAsync(autoplayTrack.Item.Id, 0);
        await Task.Delay(TimeSpan.FromSeconds(2));
        var completedTicks = (long)Math.Round(
            autoplayTrack.Item.DurationSeconds * 0.92 * 10_000_000.0);
        await _session.ReportProgressAsync(autoplayTrack.Item.Id, completedTicks);
        await _session.ReportStoppedAsync(autoplayTrack.Item.Id, completedTicks);

        var completedEvent = await _brain.RecordEventAsync(new
        {
            serverId = _jellyfinServerId,
            userId = _meta.UserId,
            serverItemId = autoplayTrack.Item.Id,
            artist = autoplayTrack.Artist,
            title = autoplayTrack.Title,
            eventType = "completed",
            durationSeconds = (int)Math.Round(autoplayTrack.Item.DurationSeconds),
            listenedSeconds = (int)Math.Round(autoplayTrack.Item.DurationSeconds * 0.92),
            playedAt = DateTimeOffset.UtcNow,
        });
        Assert.That(E2E.ReadLong(completedEvent, "accepted"), Is.EqualTo(1),
            $"Expected completed event to be accepted: {completedEvent}");

        var map = _brain.ServerLibraryMapRows(_jellyfinServerId);
        var seedRow = map.FirstOrDefault(row =>
            string.Equals(Sqlite.Text(row, "server_item_id"), autoplayTrack.Item.Id,
                StringComparison.Ordinal));
        var seedTrackId = Sqlite.Number(seedRow!, "track_id")
            ?? throw new AssertionException("Autoplay seed track has no model track_id.");

        var similar = await _brain.RecommendSimilarAsync(
            _jellyfinServerId,
            _meta.UserId,
            seedTrackId,
            libraryOnly: false,
            includeMissing: true,
            limit: 20,
            prefetchMissingCount: 2);
        var similarItems = (similar["items"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        Assert.That(similarItems, Is.Not.Empty,
            "Hub /api/v1/recommend/similar returned no tracks.");
        var inLibraryItems = similarItems
            .Where(item => E2E.ReadBool(item, "inLibrary")
                           && !string.IsNullOrWhiteSpace(E2E.ReadString(item, "serverItemId")))
            .ToList();
        Assert.That(inLibraryItems, Is.Not.Empty,
            "No similar recommendation was mapped back to a real Jellyfin library item.");
        foreach (var libraryItem in inLibraryItems)
        {
            var serverItemId = E2E.ReadString(libraryItem, "serverItemId");
            var jfItem = await _jellyfin.AudioItemAsync(serverItemId);
            Assert.That(jfItem, Is.Not.Null,
                $"Hub recommendation referenced {serverItemId}, which is not a real Jellyfin audio item.");
            Assert.That(jfItem!.Path, Is.Not.Empty);
        }
        var prefetchQueued = E2E.ReadLong(similar, "prefetchQueued") ?? 0;
        Assert.That(prefetchQueued, Is.InRange(1, 2),
            "Hub /api/v1/recommend/similar did not enqueue 1..2 missing prefetch downloads.");

        var autoplayJobs = (await _brain.DownloadsAsync())
            .Where(job => !jobsBefore.Contains(job.Id) && job.Source == "autoplay")
            .ToList();
        E2E.Log($"Autoplay prefetch jobs: {autoplayJobs.Count}");
        Assert.That(autoplayJobs, Has.Count.EqualTo(prefetchQueued));
        Assert.That(autoplayJobs.Count, Is.LessThanOrEqualTo(5),
            "Autoplay exceeded the configured daily prefetch limit.");

        await WaitForBrainJobsAsync(autoplayJobs.Select(job => job.Id).ToHashSet(),
            TimeSpan.FromMinutes(25));
        var completedJobs = (await _brain.DownloadsAsync())
            .Where(job => autoplayJobs.Any(pending => pending.Id == job.Id))
            .ToList();
        foreach (var job in completedJobs)
        {
            Assert.That(job.Status, Is.EqualTo("completed"),
                $"Autoplay prefetch {job.Artist} - {job.Title} ended as {job.Status}: {job.Error}");
            Assert.That(job.Path, Is.Not.Null.And.Not.Empty);
            var prefetched = await TrackFromPrefetchAsync(job);
            _prefetched.Add(prefetched);
        }

        await _jellyfin.TriggerScanAsync();
        var prefetchedItems = await WaitForAudioTracksAsync(
            _prefetched.Select(track => track.Title).ToArray(), TimeSpan.FromMinutes(5));
        foreach (var track in _prefetched)
        {
            var item = prefetchedItems.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, track.Title, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.Path, track.ManagedPath, StringComparison.Ordinal));
            item ??= prefetchedItems.FirstOrDefault(candidate =>
                string.Equals(candidate.Path, track.ManagedPath, StringComparison.Ordinal));
            Assert.That(item, Is.Not.Null,
                $"Prefetched {track.Label} did not appear in Jellyfin.");
            track.Item = item!;
            E2E.Log($"Prefetched in Jellyfin: {item!.Name} ({item.Id})");
        }

        var allAudioAfterPrefetch = await _jellyfin.AudioItemsAsync();
        var afterSync = await SyncJellyfinLibraryToBrainAsync(allAudioAfterPrefetch);
        Assert.That(E2E.ReadLong(afterSync, "matched"),
            Is.EqualTo(E2E.ReadLong(afterSync, "total")),
            "The prefetched Jellyfin tracks did not match the real model.");
        E2E.Log($"Prefetched and synced: {E2E.ReadLong(afterSync, "matched")} tracks");
    }

    [Test, Order(4)]
    public async Task Scenario04_RealSmartShuffleAndMissingTrackCaching()
    {
        E2E.Section("Scenario 4: real Smart Shuffle, pending-actions flow and undo");
        EnsureTracks();
        if (_prefetched.Count == 0)
            Assert.Ignore("Scenario 3 did not download the autoplay prefetch tracks.");

        var originalIds = _tracks.Select(track => track.Item.Id).ToList();
        var created = await _jellyfin.CreatePlaylistAsync("E2E Originals", originalIds);
        var playlistId = E2E.ReadString(created, "Id");
        Assert.That(playlistId, Is.Not.Empty,
            "Jellyfin did not return an id for the new playlist.");
        var before = await _jellyfin.PlaylistItemIdsAsync(playlistId);
        Assert.That(before, Is.EqualTo(originalIds),
            "The freshly created Jellyfin playlist does not hold the requested order.");

        var currentAudio = await _jellyfin.AudioItemsAsync();
        await SyncJellyfinLibraryToBrainAsync(currentAudio);
        var syncPlaylists = await _brain.SyncPlaylistsAsync(_jellyfinServerId, new[]
        {
            new
            {
                playlistId,
                name = "E2E Originals",
                tracks = _tracks.Select(t => new
                {
                    serverItemId = t.Item.Id,
                    artist = t.Artist,
                    title = t.Title,
                }).ToList(),
            },
        });
        Assert.That(E2E.ReadBool(syncPlaylists, "ok"), Is.True, syncPlaylists.ToString());

        var used = _brain.PrefetchJobCount();
        var cap = used + 2;
        await _brain.UpdateSettingsAsync(settings =>
        {
            settings["autoPrefetchMissing"] = true;
            settings["autoPrefetchDailyLimit"] = cap;
        });
        E2E.Log($"Smart Shuffle prefetch cap: {cap} total prefetch jobs today "
                + $"({used} already used, 2 new)");

        var shuffle = await _brain.SmartShuffleAsync(
            _jellyfinServerId, playlistId, insertEvery: 2, prefetchMissing: true, mode: "create_copy");
        var snapshotId = E2E.ReadString(shuffle, "snapshotId");
        var pendingActionId = E2E.ReadString(shuffle, "pendingActionId");
        var targetName = E2E.ReadString(shuffle, "targetPlaylistName");
        var existingTracks = (shuffle["existingTracks"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        var addedTracks = (shuffle["addedTracks"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        var missingTracks = (shuffle["missingTracks"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        var resultTracks = (shuffle["resultTracks"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        var downloadsQueued = E2E.ReadLong(shuffle, "downloadsQueued") ?? 0;
        E2E.Log($"Smart Shuffle '{targetName}' (snapshot {snapshotId}): "
                + $"{existingTracks.Count} original, {addedTracks.Count} added, "
                + $"{missingTracks.Count} missing, {downloadsQueued} downloads queued");

        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadBool(shuffle, "ok"), Is.True);
            Assert.That(snapshotId, Is.Not.Empty);
            Assert.That(pendingActionId, Is.Not.Empty);
            Assert.That(E2E.ReadString(shuffle, "originalPlaylistId"), Is.EqualTo(playlistId));
            Assert.That(targetName, Does.EndWith("(Smart Shuffle)"));
            Assert.That(existingTracks, Has.Count.EqualTo(3));
            Assert.That(addedTracks.Count, Is.GreaterThan(0),
                "Smart Shuffle added no recommendation tracks.");
            Assert.That(missingTracks.Count, Is.GreaterThan(0),
                "Smart Shuffle found no missing discovery tracks to prefetch.");
            Assert.That(downloadsQueued, Is.InRange(1, 2),
                "Smart Shuffle did not respect the small prefetch cap.");
        });

        var plannedServerIds = resultTracks
            .Select(track => E2E.ReadString(track, "serverItemId"))
            .Where(id => !string.IsNullOrEmpty(id))
            .ToList();
        Assert.That(plannedServerIds.Distinct(StringComparer.Ordinal).Count(),
            Is.EqualTo(plannedServerIds.Count), "The Smart Shuffle plan contains duplicate tracks.");
        var sources = resultTracks.Select(track => E2E.ReadString(track, "source")).ToList();
        Assert.That(sources, Does.Contain("existing"));
        Assert.That(sources, Does.Contain("recommendation"));
        var firstWindow = sources.Take(2).ToList();
        Assert.That(firstWindow, Does.Contain("existing"));
        E2E.Log("Interleaved order: " + string.Join(", ", sources));

        // Simulate the thin Jellyfin plugin polling pending actions and applying create_playlist.
        var pendingActions = await _brain.PendingPluginActionsAsync(_jellyfinServerId);
        var createAction = pendingActions.OfType<JsonNode>().FirstOrDefault(action =>
            E2E.ReadString(action, "id") == pendingActionId);
        Assert.That(createAction, Is.Not.Null,
            $"Pending action {pendingActionId} was not queued for server {_jellyfinServerId}.");
        Assert.That(E2E.ReadString(createAction, "actionType"), Is.EqualTo("create_playlist"));
        var payload = createAction?["payload"];
        var actionName = E2E.ReadString(payload, "name");
        var actionTrackIds = (payload?["trackIds"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().Select(node => node.ToString()).ToList();
        Assert.That(actionName, Is.EqualTo(targetName));
        Assert.That(actionTrackIds, Is.Not.Empty);

        var createdCopy = await _jellyfin.CreatePlaylistAsync(actionName, actionTrackIds);
        var realNewPlaylistId = E2E.ReadString(createdCopy, "Id");
        Assert.That(realNewPlaylistId, Is.Not.Empty.And.Not.EqualTo(playlistId));
        var completedAction = await _brain.CompletePluginActionAsync(
            _jellyfinServerId, pendingActionId, ok: true, targetPlaylistId: realNewPlaylistId);
        Assert.That(E2E.ReadBool(completedAction, "ok"), Is.True);

        var afterPending = await _brain.PendingPluginActionsAsync(_jellyfinServerId);
        Assert.That(afterPending.OfType<JsonNode>().Any(a =>
                E2E.ReadString(a, "id") == pendingActionId),
            Is.False, "Completed create_playlist action remained pending.");

        var after = await _jellyfin.PlaylistItemIdsAsync(playlistId);
        Assert.That(after, Is.EqualTo(before),
            "Smart Shuffle changed the original Jellyfin playlist.");

        var playlists = await _jellyfin.PlaylistsAsync();
        Assert.That(playlists.Any(item => item.Id == realNewPlaylistId), Is.True,
            "The Smart Shuffle playlist does not exist on the live Jellyfin server.");
        _smartShufflePlaylistId = realNewPlaylistId;
        var shuffledIds = await _jellyfin.PlaylistItemIdsAsync(realNewPlaylistId);
        _smartShuffleItemIds.Clear();
        _smartShuffleItemIds.AddRange(shuffledIds);
        Assert.That(shuffledIds, Has.Count.EqualTo(actionTrackIds.Count),
            "The Jellyfin Smart Shuffle playlist size differs from the action trackIds.");

        var jobIds = (shuffle["downloadJobIds"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().Select(value => value.ToString()).ToList();
        Assert.That(jobIds, Has.Count.EqualTo(downloadsQueued));
        await WaitForBrainJobsAsync(jobIds.ToHashSet(), TimeSpan.FromMinutes(25));
        var jobs = (await _brain.DownloadsAsync())
            .Where(job => jobIds.Contains(job.Id, StringComparer.Ordinal))
            .ToList();
        var downloadedTitles = new List<string>();
        foreach (var job in jobs)
        {
            Assert.That(job.Status, Is.EqualTo("completed"),
                $"Smart Shuffle prefetch {job.Artist} - {job.Title} ended as "
                + $"{job.Status}: {job.Error}");
            Assert.That(job.Path, Is.Not.Null.And.Not.Empty);
            var track = await TrackFromPrefetchAsync(job);
            _prefetched.Add(track);
            downloadedTitles.Add(track.Title);
        }
        Assert.That(downloadedTitles, Has.Count.EqualTo(downloadsQueued));

        await _jellyfin.TriggerScanAsync();
        var items = await WaitForAudioTracksAsync(
            downloadedTitles.ToArray(), TimeSpan.FromMinutes(5));
        foreach (var title in downloadedTitles)
        {
            var item = items.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, title, StringComparison.OrdinalIgnoreCase));
            Assert.That(item, Is.Not.Null,
                $"Smart Shuffle prefetch {title} did not appear in Jellyfin.");
            E2E.Log($"Smart Shuffle prefetch in Jellyfin: {item!.Name} ({item.Id})");
        }

        var finalAudio = await _jellyfin.AudioItemsAsync();
        var synced = await SyncJellyfinLibraryToBrainAsync(finalAudio);
        Assert.That(E2E.ReadLong(synced, "matched"),
            Is.EqualTo(E2E.ReadLong(synced, "total")),
            "The Smart Shuffle prefetched tracks did not match the real model.");

        // Undo the Smart Shuffle copy and execute the resulting delete_playlist pending action.
        var undo = await _brain.UndoPlaylistActionAsync(snapshotId);
        Assert.Multiple(() =>
        {
            Assert.That(E2E.ReadBool(undo, "ok"), Is.True);
            Assert.That(E2E.ReadBool(undo, "undone"), Is.True);
        });
        var undoPendingId = E2E.ReadString(undo, "pendingActionId");
        Assert.That(undoPendingId, Is.Not.Empty,
            "Undo of create_copy did not queue a delete_playlist pending action.");

        var undoPending = await _brain.PendingPluginActionsAsync(_jellyfinServerId);
        var deleteAction = undoPending.OfType<JsonNode>().FirstOrDefault(action =>
            E2E.ReadString(action, "id") == undoPendingId);
        Assert.That(deleteAction, Is.Not.Null,
            $"Undo delete action {undoPendingId} was not queued.");
        Assert.That(E2E.ReadString(deleteAction, "actionType"), Is.EqualTo("delete_playlist"));
        Assert.That(E2E.ReadString(deleteAction?["payload"], "playlistId"),
            Is.EqualTo(realNewPlaylistId));

        await _jellyfin.DeletePlaylistAsync(realNewPlaylistId);
        await _brain.CompletePluginActionAsync(_jellyfinServerId, undoPendingId, ok: true);
        var playlistsAfterUndo = await _jellyfin.PlaylistsAsync();
        Assert.That(playlistsAfterUndo.Any(item => item.Id == realNewPlaylistId), Is.False,
            "Smart Shuffle undo did not delete the copied playlist from Jellyfin.");
        _smartShufflePlaylistId = string.Empty;
        _smartShuffleItemIds.Clear();
    }

    // ---- playback helpers --------------------------------------------

    private async Task WaitForBrainJobsAsync(
        IReadOnlySet<string> jobIds, TimeSpan timeout)
    {
        await E2E.WaitUntilAsync(async () =>
        {
            var jobs = await _brain.DownloadsAsync(500);
            return jobIds.All(id =>
            {
                var job = jobs.FirstOrDefault(candidate => candidate.Id == id);
                return job is not null && job.Terminal;
            });
        }, timeout, $"{jobIds.Count} MelodyBrain download job(s) to finish",
            TimeSpan.FromSeconds(3));
    }

    private async Task<DownloadedTrack> TrackFromPrefetchAsync(BrainDownloadJob job)
    {
        var path = job.Path
            ?? throw new AssertionException(
                $"Prefetch {job.Artist} - {job.Title} has no path after completion.");
        Assert.That(File.Exists(path), Is.True,
            $"Prefetch {job.Artist} - {job.Title} is not on disk at {path}.");
        var probe = await MediaProbe.ProbeAsync(path);
        Assert.That(probe.DurationSeconds, Is.GreaterThan(30));
        Assert.That(probe.Bitrate, Is.GreaterThan(64_000));
        Assert.That(probe.MelodyId, Is.Not.Null.And.Not.Empty,
            $"Prefetch {job.Artist} - {job.Title} has no MELODY_ID tag.");
        var link = await FindManagedLinkAsync(path);
        return new DownloadedTrack
        {
            Artist = job.Artist,
            Title = job.Title,
            Path = path,
            MelodyId = probe.MelodyId!,
            Probe = probe,
            ManagedPath = link.Path,
            ManagedInode = link.Inode,
        };
    }
}
