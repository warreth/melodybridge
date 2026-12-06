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
        E2E.Section("Scenario 3: live Jellyfin session, early skip, autoplay and prefetch");
        EnsureTracks();

        // Enable the real watcher, autoplay and prefetch for this run only.
        await _brain.UpdateSettingsAsync(settings =>
        {
            settings["trackingEnabled"] = true;
            settings["trackingPollSeconds"] = 5;
            settings["earlySkipSeconds"] = 3;
            settings["autoplayEnabled"] = true;
            settings["autoPrefetchMissing"] = true;
            settings["autoPrefetchDailyLimit"] = 5;
            settings["downloadFormat"] = "opus";
            settings["downloadTarget"] = "discovery";
            settings["downloadTargetPlaylist"] = "downloads";
        });
        E2E.Log("Tracking, live autoplay and auto-prefetch are enabled (5s poll, cap 5)");
        // The worker may be finishing a wait scheduled while tracking was
        // off (default 15s). Give it one full short-poll window before the
        // first playback report so the session is observed while playing.
        await Task.Delay(TimeSpan.FromSeconds(20));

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
        await Task.Delay(TimeSpan.FromSeconds(6));
        await _session.ReportProgressAsync(early.Item.Id, earlyTicks);
        // Two full 5s polls at the real 15s position before the stop.
        await Task.Delay(TimeSpan.FromSeconds(12));
        await _session.ReportStoppedAsync(early.Item.Id, earlyTicks);

        JsonNode? earlyEvent = null;
        await E2E.WaitUntilAsync(async () =>
        {
            var events = await _brain.EventsAsync();
            earlyEvent = events.FirstOrDefault(item =>
                string.Equals(E2E.ReadString(item, "serverItemId"), early.Item.Id,
                    StringComparison.Ordinal)
                && string.Equals(E2E.ReadString(item, "eventType"), "early_skip",
                    StringComparison.Ordinal));
            return earlyEvent is not null;
        }, TimeSpan.FromSeconds(120), "the watcher to record a real early_skip event",
            TimeSpan.FromSeconds(2));

        var listened = E2E.ReadLong(earlyEvent, "listenedSeconds") ?? 0;
        var duration = E2E.ReadLong(earlyEvent, "durationSeconds") ?? 0;
        var ratio = earlyEvent?["completionRatio"]?.GetValue<double>() ?? 0;
        E2E.Log($"Early skip event: {listened}s of {duration}s ({ratio:P1})");
        // Jellyfin keeps advancing the reported position between progress
        // reports, so the watcher can see a little more than 15s. Anything
        // well under the first quarter of the track is still an early skip.
        Assert.That(listened, Is.InRange(10, 40),
            "The early-skip event did not record the short real playback.");
        Assert.That(duration, Is.EqualTo(early.Item.DurationSeconds).Within(5),
            "The early-skip event has the wrong track duration.");
        Assert.That(ratio, Is.LessThan(0.25));

        // Autoplay: play past 55% of a track that has a known library
        // neighbour, and keep the real session live.
        var autoplayTrack = _tracks.Single(track => track.Title == "One More Time");
        var jobsBefore = (await _brain.DownloadsAsync()).Select(job => job.Id)
            .ToHashSet(StringComparer.Ordinal);
        var actionBefore = (await _brain.QueueActionsAsync())
            .Select(action => action.Id).DefaultIfEmpty(0).Max();
        var playBefore = _session.PlayLastCount;

        await _session.ReportPlayingAsync(autoplayTrack.Item.Id, 0);
        await Task.Delay(TimeSpan.FromSeconds(6));
        var sixtyTwo = (long)Math.Round(
            autoplayTrack.Item.DurationSeconds * 0.62 * 10_000_000.0);
        await _session.ReportProgressAsync(autoplayTrack.Item.Id, sixtyTwo);

        QueueAction? autoplayAction = null;
        await E2E.WaitUntilAsync(async () =>
        {
            var actions = await _brain.QueueActionsAsync(100);
            autoplayAction = actions.FirstOrDefault(action =>
                action.Id > actionBefore
                && action.Action == "autoplay"
                && action.Status == "ok"
                && action.TrackIds.Count > 0);
            return autoplayAction is not null;
        }, TimeSpan.FromSeconds(150), "MelodyBrain to queue real library tracks",
            TimeSpan.FromSeconds(2));
        E2E.Log($"Queue action {autoplayAction!.Id}: {autoplayAction.Message} "
                + $"[{string.Join(", ", autoplayAction.TrackIds)}]");

        var playMessages = await _session.WaitForPlayLastAsync(
            playBefore, TimeSpan.FromSeconds(120));
        Assert.That(playMessages.Count, Is.GreaterThan(playBefore),
            "The test client never received a PlayLast command over the WebSocket.");
        var latest = playMessages[^1];
        var itemIds = (latest["Data"]?["ItemIds"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>()
            .Select(value => value.ToString())
            .ToList();
        Assert.That(itemIds, Is.Not.Empty,
            "The PlayLast command carried no Jellyfin item ids.");
        E2E.Log($"PlayLast item ids: {string.Join(", ", itemIds)}");
        foreach (var itemId in itemIds)
        {
            var item = await _jellyfin.AudioItemAsync(itemId);
            Assert.That(item, Is.Not.Null,
                $"PlayLast referenced {itemId}, which is not a real Jellyfin audio item.");
            Assert.That(item!.Path, Is.Not.Empty);
        }
        Assert.That(itemIds.Intersect(autoplayAction.TrackIds), Is.Not.Empty,
            "The PlayLast item ids do not match the track ids MelodyBrain logged.");

        var playCountAfterInjection = _session.PlayLastCount;
        await Task.Delay(TimeSpan.FromSeconds(15));
        Assert.That(_session.PlayLastCount, Is.EqualTo(playCountAfterInjection),
            "The next watcher polls injected the same autoplay tracks again.");

        var autoplayJobs = (await _brain.DownloadsAsync())
            .Where(job => !jobsBefore.Contains(job.Id) && job.Source == "autoplay")
            .ToList();
        E2E.Log($"Autoplay prefetch jobs: {autoplayJobs.Count}");
        Assert.That(autoplayJobs, Is.Not.Empty,
            "Autoplay queued no real MelodyBridge prefetch jobs for missing tracks.");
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

        var afterSync = await _brain.SyncLibraryAsync();
        Assert.That(E2E.ReadLong(afterSync, "matched"),
            Is.EqualTo(E2E.ReadLong(afterSync, "total")),
            "The prefetched Jellyfin tracks did not match the real model.");
        E2E.Log($"Prefetched and synced: {E2E.ReadLong(afterSync, "matched")} tracks");
    }

    [Test, Order(4)]
    public async Task Scenario04_RealSmartShuffleAndMissingTrackCaching()
    {
        E2E.Section("Scenario 4: real Smart Shuffle and missing-track caching");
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

        await _brain.SyncLibraryAsync();
        var used = _brain.PrefetchJobCount();
        var cap = used + 2;
        await _brain.UpdateSettingsAsync(settings =>
        {
            settings["autoPrefetchMissing"] = true;
            settings["autoPrefetchDailyLimit"] = cap;
        });
        E2E.Log($"Smart Shuffle prefetch cap: {cap} total prefetch jobs today "
                + $"({used} already used, 2 new)");

        var shuffle = await _brain.SmartShuffleAsync(playlistId, insertEvery: 2,
            prefetchMissing: true);
        var newPlaylistId = E2E.ReadString(shuffle, "playlistId");
        var newName = E2E.ReadString(shuffle, "playlistName");
        var originalCount = E2E.ReadLong(shuffle, "originalCount") ?? 0;
        var addedCount = E2E.ReadLong(shuffle, "addedCount") ?? 0;
        var missingCount = E2E.ReadLong(shuffle, "missingCount") ?? 0;
        var downloadQueued = E2E.ReadLong(shuffle, "downloadQueued") ?? 0;
        E2E.Log($"Smart Shuffle '{newName}' ({newPlaylistId}): "
                + $"{originalCount} original, {addedCount} added, "
                + $"{missingCount} missing, {downloadQueued} downloads queued");

        Assert.Multiple(() =>
        {
            Assert.That(newPlaylistId, Is.Not.Empty.And.Not.EqualTo(playlistId));
            Assert.That(newName, Does.EndWith("(Smart Shuffle)"));
            Assert.That(E2E.ReadBool(shuffle, "created"), Is.True);
            Assert.That(E2E.ReadString(shuffle, "originalPlaylistId"),
                Is.EqualTo(playlistId));
            Assert.That(originalCount, Is.EqualTo(3));
            Assert.That(addedCount, Is.GreaterThan(0),
                "Smart Shuffle added no recommendation tracks.");
            Assert.That(missingCount, Is.GreaterThan(0),
                "Smart Shuffle found no missing discovery tracks to prefetch.");
            Assert.That(downloadQueued, Is.InRange(1, 2),
                "Smart Shuffle did not respect the small prefetch cap.");
        });

        var after = await _jellyfin.PlaylistItemIdsAsync(playlistId);
        Assert.That(after, Is.EqualTo(before),
            "Smart Shuffle changed the original Jellyfin playlist.");

        var playlists = await _jellyfin.PlaylistsAsync();
        Assert.That(playlists.Any(item => item.Id == newPlaylistId), Is.True,
            "The Smart Shuffle playlist does not exist on the live Jellyfin server.");
        _smartShufflePlaylistId = newPlaylistId;
        var shuffledIds = await _jellyfin.PlaylistItemIdsAsync(newPlaylistId);
        _smartShuffleItemIds.Clear();
        _smartShuffleItemIds.AddRange(shuffledIds);
        var tracks = (shuffle["tracks"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
        Assert.That(shuffledIds, Has.Count.EqualTo(tracks.Count),
            "The Jellyfin Smart Shuffle playlist size differs from the reported plan.");
        Assert.That(shuffledIds.Distinct(StringComparer.Ordinal).Count(),
            Is.EqualTo(shuffledIds.Count), "The Smart Shuffle playlist contains duplicates.");
        var sources = tracks.Select(track => E2E.ReadString(track, "source")).ToList();
        Assert.That(sources, Does.Contain("original"));
        Assert.That(sources, Does.Contain("recommendation"));
        var firstWindow = sources.Take(2).ToList();
        Assert.That(firstWindow, Does.Contain("original"));
        E2E.Log("Interleaved order: " + string.Join(", ", sources));

        var jobIds = (shuffle["downloadJobIds"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().Select(value => value.ToString()).ToList();
        Assert.That(jobIds, Has.Count.EqualTo(downloadQueued));
        await WaitForBrainJobsAsync(jobIds.ToHashSet(), TimeSpan.FromMinutes(25));
        var jobs = (await _brain.DownloadsAsync())
            .Where(job => jobIds.Contains(job.Id, StringComparer.Ordinal))
            .ToList();
        var missing = (shuffle["missing"] as JsonArray ?? new JsonArray())
            .OfType<JsonNode>().ToList();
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
        Assert.That(downloadedTitles, Has.Count.EqualTo(downloadQueued));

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

        var synced = await _brain.SyncLibraryAsync();
        Assert.That(E2E.ReadLong(synced, "matched"),
            Is.EqualTo(E2E.ReadLong(synced, "total")),
            "The Smart Shuffle prefetched tracks did not match the real model.");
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
