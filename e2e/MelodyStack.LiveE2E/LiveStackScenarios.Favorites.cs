using System.Text.Json.Nodes;

namespace MelodyStack.LiveE2E;

public sealed partial class LiveStackScenarios
{
    [Test, Order(5)]
    public async Task Scenario05_RealFavoriteUpgradeCleanupAndUnlike()
    {
        E2E.Section("Scenario 5: favorite promotion, quality upgrade, cleanup and unlike");
        EnsureTracks();
        if (_prefetched.Count == 0)
            Assert.Ignore("Scenario 3 did not download the prefetch tracks.");

        var favoriteSeed = _tracks.Single(track => track.Title == "One More Time");

        // Favorite the real Jellyfin item directly, like a user does in the
        // Jellyfin client.
        await _jellyfin.SetFavoriteAsync(favoriteSeed.Item.Id, true);
        var favorited = await _jellyfin.AudioItemAsync(favoriteSeed.Item.Id);
        Assert.That(favorited, Is.Not.Null);
        Assert.That(favorited!.IsFavorite, Is.True);

        var likedSettings = await _bridge.GetLikedSettingsAsync();
        E2E.Log("Liked settings before: " + likedSettings.ToJsonString());
        var connections = likedSettings["connections"] as JsonArray ?? new JsonArray();
        var connection = connections.OfType<JsonNode>().FirstOrDefault(row =>
            E2E.ReadString(row, "connection_id").Length > 0);
        Assert.That(connection, Is.Not.Null,
            "Liked Songs is not linked to the live Jellyfin connection.");
        Assert.That(E2E.ReadBool(connection, "two_way_sync"), Is.True,
            "Liked Songs does not read hearts back from Jellyfin.");

        // A higher target than the downloaded Opus makes the promotion take
        // the quality-upgrade path. It may succeed (a lossless source) or
        // fail (Needs attention); both are real outcomes and both must keep
        // the Jellyfin heart.
        var updatedLiked = await _bridge.SetLikedSettingsAsync(
            quality: "preset:lossless", twoWaySync: true, pushFavorites: true);
        Assert.That(E2E.ReadString(updatedLiked, "quality"), Is.EqualTo("preset:lossless"));

        E2E.Log("Running the real 2-way sync (favorite promotion + upgrade attempt)");
        var syncStarted = DateTimeOffset.UtcNow;
        await _bridge.RunTwoWaySyncAsync();
        E2E.Log($"2-way sync finished in "
                + $"{(DateTimeOffset.UtcNow - syncStarted).TotalSeconds:0.0}s");

        var likedRows = _bridge.LikedTracks();
        var liked = likedRows.FirstOrDefault(row =>
            string.Equals(Sqlite.Text(row, "Title"), favoriteSeed.Title,
                StringComparison.OrdinalIgnoreCase)
            && string.Equals(Sqlite.Text(row, "Artist"), favoriteSeed.Artist,
                StringComparison.OrdinalIgnoreCase));
        Assert.That(liked, Is.Not.Null,
            "The Jellyfin favorite was not promoted into Liked Songs.");
        var likedRow = liked!;
        Assert.Multiple(() =>
        {
            Assert.That(Sqlite.Flag(likedRow, "PinnedLocal"), Is.True,
                "The promoted Liked row is not pinned locally.");
            Assert.That(Sqlite.Flag(likedRow, "AutoUpgradeAttempted"), Is.True,
                "The higher-quality target did not start the one automatic upgrade.");
            Assert.That(Sqlite.Text(likedRow, "ExternalId"), Is.Not.Null.And.Not.Empty,
                "The promoted row has no Jellyfin item id.");
        });

        var likedPath = Sqlite.Text(likedRow, "CurrentPath");
        var likedStatus = Sqlite.Text(likedRow, "DownloadStatus") ?? string.Empty;
        var upgraded = string.Equals(likedStatus, "downloaded", StringComparison.OrdinalIgnoreCase)
                       && likedPath is { Length: > 0 } && File.Exists(likedPath);
        E2E.Log(upgraded
            ? $"Quality upgrade succeeded: {likedPath}"
            : $"Quality upgrade did not find a lossless source; status {likedStatus}");

        string favoriteUserFile;
        string favoriteManagedPath;
        long favoriteInode;
        JellyfinAudio favoriteItem;
        if (upgraded)
        {
            var probe = await MediaProbe.ProbeAsync(likedPath!);
            Assert.That(probe.DurationSeconds, Is.GreaterThan(30));
            Assert.That(probe.MelodyId, Is.Not.Null.And.Not.Empty);
            Assert.That(probe.Codec, Is.AnyOf("flac", "alac", "wav"),
                $"The upgraded file is not lossless: {probe.Summary}");
            var managed = await FindManagedLinkAsync(likedPath!);
            favoriteUserFile = likedPath!;
            favoriteManagedPath = managed.Path;
            favoriteInode = managed.Inode;
            favoriteItem = await WaitForJellyfinPathAsync(favoriteManagedPath);
            E2E.Log($"Upgraded managed link {favoriteManagedPath} (inode {favoriteInode}, "
                    + $"{probe.Summary})");
        }
        else
        {
            Assert.That(likedStatus, Is.AnyOf("pending", "failed"),
                "A failed lossless upgrade left an unexpected Downloads status.");
            var downloads = _bridge.DownloadTracks();
            var row = downloads.FirstOrDefault(candidate =>
                string.Equals(Sqlite.Text(candidate, "CurrentPath"),
                    favoriteSeed.Path, StringComparison.Ordinal));
            Assert.That(row, Is.Not.Null,
                "The downloaded Opus row disappeared during the failed upgrade.");
            var managed = await FindManagedLinkAsync(favoriteSeed.Path);
            favoriteUserFile = favoriteSeed.Path;
            favoriteManagedPath = managed.Path;
            favoriteInode = managed.Inode;
            favoriteItem = await WaitForJellyfinPathAsync(favoriteManagedPath);
            E2E.Log($"Upgrade stayed pending; original managed link "
                    + $"{favoriteManagedPath} (inode {favoriteInode})");
        }

        Assert.That(favoriteItem.IsFavorite, Is.True,
            "The Jellyfin heart was lost after the promotion scan/republish.");
        var playlistsAfterPromotion = await _jellyfin.PlaylistsAsync();
        Assert.That(playlistsAfterPromotion.Any(item =>
                string.Equals(item.Name, "Liked Songs", StringComparison.OrdinalIgnoreCase)),
            Is.False, "Promotion created a visible 'Liked Songs' playlist on Jellyfin.");

        // Pick an unclaimed prefetch track from Downloads. The cleanup should
        // remove it completely while the promoted favorite's file survives.
        var likedTitles = _bridge.LikedTracks()
            .Select(row => Sqlite.Text(row, "Title"))
            .Where(title => !string.IsNullOrWhiteSpace(title))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var downloadsBefore = _bridge.DownloadTracks();
        DownloadedTrack? nonFavorite = null;
        Dictionary<string, object?>? nonFavoriteRow = null;
        foreach (var candidate in _prefetched)
        {
            if (likedTitles.Contains(candidate.Title)) continue;
            var row = downloadsBefore.FirstOrDefault(entry =>
                string.Equals(Sqlite.Text(entry, "CurrentPath"), candidate.Path,
                    StringComparison.Ordinal));
            if (row is null) continue;
            nonFavorite = candidate;
            nonFavoriteRow = row;
            break;
        }
        Assert.That(nonFavorite, Is.Not.Null,
            "No unclaimed prefetch track was left in Downloads for the cleanup test.");
        var nonFavoriteManaged = await FindManagedLinkAsync(nonFavorite!.Path);
        var nonFavoriteId = Sqlite.Number(nonFavoriteRow!, "Id") ?? 0;
        Assert.That(nonFavoriteId, Is.GreaterThan(0));

        var favoriteRow = downloadsBefore.FirstOrDefault(entry =>
            string.Equals(Sqlite.Text(entry, "CurrentPath"), favoriteSeed.Path,
                StringComparison.Ordinal));
        Assert.That(favoriteRow, Is.Not.Null,
            "The favorited Opus is no longer a Downloads row.");
        var favoriteDownloadsId = Sqlite.Number(favoriteRow!, "Id") ?? 0;

        E2E.Log($"Aging Downloads rows {favoriteDownloadsId} (favorited) and "
                + $"{nonFavoriteId} ({nonFavorite.Label}) past the retention cutoff");
        await _bridge.SetDownloadsSettingsAsync(retentionDays: 1);
        _bridge.AgeDownloadTracks([favoriteDownloadsId, nonFavoriteId], days: 30);

        var cleanup = await _bridge.RunDownloadsCleanupAsync();
        E2E.Log("Cleanup result: " + cleanup.ToJsonString());
        Assert.That(E2E.ReadLong(cleanup, "kept_used_elsewhere") ?? 0,
            Is.GreaterThanOrEqualTo(1),
            "Cleanup did not recognize the favorite as used elsewhere.");
        Assert.That(E2E.ReadLong(cleanup, "tracks_removed") ?? 0,
            Is.GreaterThanOrEqualTo(1));

        var downloadsAfter = _bridge.DownloadTracks();
        Assert.That(downloadsAfter.Any(row => Sqlite.Number(row, "Id") == nonFavoriteId),
            Is.False, "The unclaimed prefetch row survived cleanup.");
        Assert.That(File.Exists(nonFavorite.Path), Is.False,
            "The unclaimed prefetch audio file survived cleanup.");
        Assert.That(File.Exists(nonFavoriteManaged.Path), Is.False,
            "The unclaimed prefetch managed hardlink survived cleanup.");

        Assert.That(File.Exists(favoriteUserFile), Is.True,
            "Cleanup removed the favorite's audio file.");
        Assert.That(File.Exists(favoriteManagedPath), Is.True,
            "Cleanup removed the favorite's managed Jellyfin hardlink.");
        var afterCleanupStat = await E2E.StatAsync(favoriteManagedPath);
        Assert.That(afterCleanupStat.Inode, Is.EqualTo(favoriteInode),
            "The favorite's managed hardlink changed identity during cleanup.");
        Assert.That(afterCleanupStat.Links, Is.GreaterThanOrEqualTo(2),
            "The favorite's managed file is no longer a hardlink.");

        var likedAfterCleanup = _bridge.LikedTracks().FirstOrDefault(row =>
            string.Equals(Sqlite.Text(row, "Title"), favoriteSeed.Title,
                StringComparison.OrdinalIgnoreCase));
        Assert.That(likedAfterCleanup, Is.Not.Null,
            "Cleanup removed the promoted Liked row.");

        await Task.Delay(TimeSpan.FromSeconds(8));
        favoriteItem = await WaitForJellyfinPathAsync(favoriteManagedPath);
        Assert.That(favoriteItem.IsFavorite, Is.True,
            "The Jellyfin heart disappeared after the cleanup scan.");

        // Unlike on the live server. The 2-way poll must remove the server
        // claim and must not push the heart straight back on.
        E2E.Log($"Unliking {favoriteItem.Name} ({favoriteItem.Id}) on Jellyfin");
        await _jellyfin.SetFavoriteAsync(favoriteItem.Id, false);
        var unliked = await _jellyfin.AudioItemAsync(favoriteItem.Id);
        Assert.That(unliked, Is.Not.Null);
        Assert.That(unliked!.IsFavorite, Is.False);

        await _bridge.RunTwoWaySyncAsync();
        Assert.That(_bridge.LikedTracks().Any(row =>
                string.Equals(Sqlite.Text(row, "Title"), favoriteSeed.Title,
                    StringComparison.OrdinalIgnoreCase)
                && string.Equals(Sqlite.Text(row, "Artist"), favoriteSeed.Artist,
                    StringComparison.OrdinalIgnoreCase)),
            Is.False,
            "The unlike did not remove the Jellyfin claim from Liked Songs.");
        var stillUnliked = await _jellyfin.AudioItemAsync(favoriteItem.Id);
        Assert.That(stillUnliked?.IsFavorite, Is.False,
            "MelodyBridge pushed the heart back after the unlike.");

        await _bridge.RunTwoWaySyncAsync();
        var afterSecondPoll = await _jellyfin.AudioItemAsync(favoriteItem.Id);
        Assert.That(afterSecondPoll?.IsFavorite, Is.False,
            "A second 2-way poll brought the heart back on.");
        var playlistsAfterUnlike = await _jellyfin.PlaylistsAsync();
        Assert.That(playlistsAfterUnlike.Any(item =>
                string.Equals(item.Name, "Liked Songs", StringComparison.OrdinalIgnoreCase)),
            Is.False, "The unlike created a visible 'Liked Songs' playlist on Jellyfin.");
        E2E.Log("Unlike propagated cleanly; no heart ping-pong.");
    }

    private async Task<JellyfinAudio> WaitForJellyfinPathAsync(
        string path, CancellationToken ct = default)
    {
        JellyfinAudio? found = null;
        await E2E.WaitUntilAsync(async () =>
        {
            var items = await _jellyfin.AudioItemsAsync(ct);
            found = items.FirstOrDefault(item =>
                string.Equals(item.Path, path, StringComparison.Ordinal)
                || string.Equals(Path.GetFullPath(item.Path), Path.GetFullPath(path),
                    StringComparison.Ordinal));
            return found is not null;
        }, TimeSpan.FromMinutes(3), $"Jellyfin to list the managed file {path}",
            TimeSpan.FromSeconds(3), ct);
        return found!;
    }
}
