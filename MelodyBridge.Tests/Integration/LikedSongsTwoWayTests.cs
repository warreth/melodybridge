using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// Media-server hearts against the built-in Liked Songs playlist: a new
/// heart promotes an Opus file once, the managed link follows, cleanup
/// keeps a liked track, and an unlike removes only the server claim.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class LikedSongsTwoWayTests
{
    private DownloadsTestRig _rig = null!;

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    [Test]
    public async Task Favorite_UpgradesDownloadsTrackAndSurvivesCleanup()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        await _rig.Store.UpdateScheduleAsync(
            SystemPlaylists.LikedId, null, ScanSchedule.Manual,
            preferredFormat: "preset:lossless");
        await _rig.Liked.SetConnectionAsync(
            _rig.Connection.Id, pushFavorites: false, twoWaySync: true);
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0);
        var opus = _rig.AudioFile("liked-upgrade", "opus");
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Favorite", "isrc:USLIKED001",
            opus, isrc: "USLIKED001", mediaType: "opus", bitrate: 96,
            addedAt: DateTime.UtcNow.AddDays(-30));
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-liked", "Favorite", "Artist", null, TimeSpan.FromSeconds(3),
            opus, "USLIKED001", null, true));
        var flac = _rig.AudioFile("liked-upgrade-flac", "flac");
        _rig.DownloadManager.Producer = (_, directory, melodyId) =>
            DownloadsTestRig.Place(
                flac, directory, (melodyId ?? "track") + ".flac", melodyId!);

        await _rig.TwoWay.PollAsync();

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.Tracks.AsNoTracking()
                .SingleAsync(track => track.PlaylistEntityId == SystemPlaylists.LikedId);
            var copy = await db.TrackArchiveCopies.AsNoTracking()
                .FirstOrDefaultAsync(candidate => candidate.TrackId == row.Id
                    && candidate.ProfileId == _rig.ManagedProfile.Id);
            Assert.Multiple(() =>
            {
                Assert.That(row.DownloadStatus, Is.EqualTo("downloaded"));
                Assert.That(row.CurrentPath, Does.EndWith(".flac"));
                Assert.That(_rig.DownloadManager.DownloadCalls, Is.EqualTo(1),
                    "the Opus track upgrades exactly once");
                Assert.That(copy, Is.Not.Null);
                Assert.That(File.Exists(copy!.Path), Is.True);
                Assert.That(_rig.FavoriteWriter.Calls, Is.EqualTo(1),
                    "the heart is moved through the favorite writer");
                Assert.That(_rig.JobRunner.Runs, Is.Zero,
                    "no visible Liked Songs playlist is created");
                Assert.That((_rig.Liked.GetSourcesAsync().Result)
                    .Any(source => source.SourceUrl.StartsWith("media:")), Is.False,
                    "media claim rows stay out of the user-facing source list");
            });
        }

        await _rig.Cleanup.RunAsync();

        await using var after = await _rig.DbFactory.CreateDbContextAsync();
        var liked = await after.Tracks.AsNoTracking()
            .SingleAsync(track => track.PlaylistEntityId == SystemPlaylists.LikedId);
        Assert.Multiple(() =>
        {
            Assert.That(after.Tracks.AnyAsync(track =>
                track.PlaylistEntityId == SystemPlaylists.DownloadsId).Result, Is.False,
                "the temporary Downloads row expired");
            Assert.That(liked.CurrentPath, Is.Not.Null);
            Assert.That(File.Exists(liked.CurrentPath), Is.True);
            Assert.That(after.TrackArchiveCopies.AnyAsync(copy =>
                copy.TrackId == liked.Id && copy.Path != null).Result, Is.True,
                "the managed link stays with the liked track");
        });
    }

    [Test]
    public async Task Favorite_ProtectedFromFifoSizeCapEviction_AndUpgradedOnce()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        await _rig.Store.UpdateScheduleAsync(
            SystemPlaylists.LikedId, null, ScanSchedule.Manual,
            preferredFormat: "preset:lossless");
        await _rig.Liked.SetConnectionAsync(
            _rig.Connection.Id, pushFavorites: false, twoWaySync: true);

        var oldestUnliked = _rig.AudioFile("fifo-oldest-unliked", "opus");
        var promotedPreview = _rig.AudioFile("fifo-promoted-preview", "opus");
        var newestUnliked = _rig.AudioFile("fifo-newest-unliked", "opus");
        var sizeEach = new FileInfo(oldestUnliked).Length;
        // Budget fits slightly more than 1 file so FIFO must evict the oldest unliked tracks.
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 0, maxBytes: sizeEach + 1);

        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Old Unliked", "isrc:USFIFO0001",
            oldestUnliked, isrc: "USFIFO0001", mediaType: "opus", bitrate: 96,
            addedAt: DateTime.UtcNow.AddMinutes(-30));
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Promoted Heart", "isrc:USFIFO0002",
            promotedPreview, isrc: "USFIFO0002", mediaType: "opus", bitrate: 96,
            addedAt: DateTime.UtcNow.AddMinutes(-20));
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "New Unliked", "isrc:USFIFO0003",
            newestUnliked, isrc: "USFIFO0003", mediaType: "opus", bitrate: 96,
            addedAt: DateTime.UtcNow.AddMinutes(-10));

        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-fifo-liked", "Promoted Heart", "Artist", null, TimeSpan.FromSeconds(3),
            promotedPreview, "USFIFO0002", null, true));
        var flac = _rig.AudioFile("fifo-promoted-flac", "flac");
        _rig.DownloadManager.Producer = (_, directory, melodyId) =>
            DownloadsTestRig.Place(
                flac, directory, (melodyId ?? "track") + ".flac", melodyId!);

        await _rig.TwoWay.PollAsync();
        await _rig.Cleanup.RunAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var liked = await db.Tracks.AsNoTracking()
            .SingleAsync(track => track.PlaylistEntityId == SystemPlaylists.LikedId);
        var remainingDownloads = await db.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntityId == SystemPlaylists.DownloadsId)
            .Select(track => track.Title)
            .ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.EqualTo(1));
            Assert.That(liked.Title, Is.EqualTo("Promoted Heart"));
            Assert.That(liked.CurrentPath, Does.EndWith(".flac"));
            Assert.That(File.Exists(liked.CurrentPath), Is.True);
            Assert.That(remainingDownloads, Is.EqualTo(new[] { "New Unliked" }),
                "FIFO size-cap cleanup evicts oldest unliked previews and keeps the promoted Liked track");
        });
    }

    [Test]
    public async Task Republish_RunsOnlyTheJobsForTheTargetConnection()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        await _rig.Store.UpdateScheduleAsync(
            SystemPlaylists.LikedId, null, ScanSchedule.Manual,
            preferredFormat: "preset:lossless");
        await _rig.Liked.SetConnectionAsync(
            _rig.Connection.Id, pushFavorites: false, twoWaySync: true);
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.SyncJobs.AddRange(
                new SyncJobEntity
                {
                    Id = "job-matching",
                    Name = "Liked Songs",
                    SourceId = SystemPlaylists.LikedId,
                    OutputTarget = "JellyfinApi",
                    MediaServerProfileId = _rig.Connection.Id,
                    CreatedAt = DateTime.UtcNow,
                },
                new SyncJobEntity
                {
                    Id = "job-other",
                    Name = "Liked Songs elsewhere",
                    SourceId = SystemPlaylists.LikedId,
                    OutputTarget = "JellyfinApi",
                    MediaServerProfileId = "other-connection",
                    CreatedAt = DateTime.UtcNow,
                });
            await db.SaveChangesAsync();
        }
        var opus = _rig.AudioFile("republish-opus", "opus");
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Republish", "isrc:USREPUB001",
            opus, isrc: "USREPUB001", mediaType: "opus", bitrate: 96);
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-republish", "Republish", "Artist", null, TimeSpan.FromSeconds(3),
            opus, "USREPUB001", null, true));
        var flac = _rig.AudioFile("republish-flac", "flac");
        _rig.DownloadManager.Producer = (_, directory, melodyId) =>
            DownloadsTestRig.Place(
                flac, directory, (melodyId ?? "track") + ".flac", melodyId!);

        await _rig.TwoWay.PollAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.JobRunner.Runs, Is.EqualTo(1));
            Assert.That(_rig.JobRunner.LastJobId, Is.EqualTo("job-matching"),
                "a job that targets another connection is not run");
        });
    }

    [Test]
    public async Task Unlike_RemovesTheServerClaimAndTombstoneStopsPingPong()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        await _rig.Liked.SetConnectionAsync(
            _rig.Connection.Id, pushFavorites: false, twoWaySync: true);
        var keep = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var flac = _rig.AudioFile("liked-unlike", "flac");
        var path = DownloadsTestRig.Place(
            flac, Path.Combine(_rig.MusicPath, "Keep"), "Unlike Song.flac",
            "isrc:USUNLIKE02", "USUNLIKE02");
        await _rig.AddTrackAsync(
            keep.Id, "Artist", "Unlike Song", "isrc:USUNLIKE02", path,
            isrc: "USUNLIKE02");
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-unlike", "Unlike Song", "Artist", null, TimeSpan.FromSeconds(3),
            path, "USUNLIKE02", null, true));

        await _rig.TwoWay.PollAsync();
        Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero,
            "the existing FLAC is linked without a download");

        _rig.Reader.Favorites.Clear();
        await _rig.TwoWay.PollAsync();

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            Assert.Multiple(() =>
            {
                Assert.That(db.Tracks.CountAsync(track =>
                    track.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.Zero);
                Assert.That(db.SyncTombstones.CountAsync().Result, Is.EqualTo(1));
                Assert.That((db.Playlists.AsNoTracking()
                        .FirstAsync(p => p.Id == SystemPlaylists.LikedId)).Result.TrackCount,
                    Is.Zero);
            });
        }

        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-unlike", "Unlike Song", "Artist", null, TimeSpan.FromSeconds(3),
            path, "USUNLIKE02", null, true));
        await _rig.TwoWay.PollAsync();

        await using var after = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(after.Tracks.CountAsync(track =>
                track.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.EqualTo(1),
                "a deliberate re-add clears the tombstone");
            Assert.That(after.SyncTombstones.CountAsync().Result, Is.Zero);
        });
    }

    [Test]
    public async Task Unlike_KeepsATrackAnotherSourceStillClaims()
    {
        var spotify = new FakeLikedAccount("Spotify", "spotify:liked",
            new Track
            {
                Title = "Shared Favorite",
                Artist = "Artist",
                Isrc = "USSHARED01",
                Duration = TimeSpan.FromSeconds(3),
                SongID = new SongID(Platform.Spotify, "shared-1"),
                PlatformSongID = new SongID(Platform.Spotify, "shared-1"),
                IsLiked = true,
            });
        _rig = DownloadsTestRig.Create(spotify);
        await _rig.Songs.ImportLikedAsync("Spotify");
        await _rig.Liked.SetConnectionAsync(
            _rig.Connection.Id, pushFavorites: false, twoWaySync: true);
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-shared", "Shared Favorite", "Artist", null, TimeSpan.FromSeconds(3),
            null, "USSHARED01", null, true));

        await _rig.TwoWay.PollAsync();
        _rig.Reader.Favorites.Clear();
        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking()
            .SingleAsync(track => track.PlaylistEntityId == SystemPlaylists.LikedId);
        var links = await db.PlaylistTrackSources.AsNoTracking()
            .Where(link => link.TrackId == row.Id)
            .ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(row.Title, Is.EqualTo("Shared Favorite"));
            Assert.That(links, Has.Count.EqualTo(1),
                "only the server claim is removed; Spotify still owns the row");
            Assert.That(links[0].PlaylistSourceId, Is.Not.Null);
        });
    }
}
