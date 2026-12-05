using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// The built-in Liked Songs row, its multi-source merge and the source
/// claims. Real SQLite and real files; only the account providers are stubs.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class LikedSongsTests
{
    private DownloadsTestRig _rig = null!;

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    [Test]
    public async Task Ensure_CreatesOneProtectedSystemPlaylist()
    {
        _rig = DownloadsTestRig.Create();
        var first = await _rig.Liked.EnsureAsync();
        var second = await _rig.Liked.EnsureAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var deletedFirst = await _rig.Store.DeleteAsync(SystemPlaylists.LikedId);
        Assert.Multiple(() =>
        {
            Assert.That(first.Id, Is.EqualTo(SystemPlaylists.LikedId));
            Assert.That(second.Id, Is.EqualTo(SystemPlaylists.LikedId));
            Assert.That(db.Playlists.CountAsync(p =>
                p.Id == SystemPlaylists.LikedId).Result, Is.EqualTo(1));
            Assert.That(first.IsSystemLiked, Is.True);
            Assert.That(first.Name, Is.EqualTo("Liked Songs"));
            Assert.That(first.PreferredFormat, Is.EqualTo(SystemPlaylists.LikedQuality));
            Assert.That(deletedFirst, Is.False);
            Assert.That(db.LikedPlaylistConnections.CountAsync(connection =>
                connection.PlaylistEntityId == SystemPlaylists.LikedId).Result,
                Is.EqualTo(1), "a fresh install adopts its Jellyfin default");
        });

        await _rig.Store.UpdateSettingsAsync(
            SystemPlaylists.LikedId, "Renamed", false, null, "/etc");
        await _rig.Store.UpdateScheduleAsync(
            SystemPlaylists.LikedId, "Renamed again", ScanSchedule.Manual, "/etc");

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var stored = await check.Playlists.AsNoTracking()
            .FirstAsync(p => p.Id == SystemPlaylists.LikedId);
        var deletedSecond = await _rig.Store.DeleteAsync(SystemPlaylists.LikedId);
        Assert.Multiple(() =>
        {
            Assert.That(stored.Name, Is.EqualTo("Liked Songs"));
            Assert.That(stored.TargetDirectory, Is.Null.Or.StartWith(_rig.MusicPath));
            Assert.That(deletedSecond, Is.False);
        });
    }

    [Test]
    public async Task Ensure_RenamesAUserPlaylistCalledLikedSongs()
    {
        _rig = DownloadsTestRig.Create();
        var user = await _rig.AddPlaylistAsync("Liked Songs", sourceUrl: "test:user-liked");

        await _rig.Liked.EnsureAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var stored = await db.Playlists.AsNoTracking().SingleAsync(p => p.Id == user.Id);
        Assert.Multiple(() =>
        {
            Assert.That(stored.Name, Is.EqualTo("Liked Songs (user)"),
                "the user playlist keeps its tracks but gives up the system name");
            Assert.That(db.Playlists.CountAsync(p => p.Name == "Liked Songs").Result,
                Is.EqualTo(1));
        });
    }

    [Test]
    public async Task TwoSources_MergeOverlappingTracksAndKeepBothClaims()
    {
        var spotify = new FakeLikedAccount("Spotify", "spotify:liked",
            LikedTrack("spotify-a", "Shared Song", "Artist", "USAAA0000001"),
            LikedTrack("spotify-b", "Spotify Only", "Artist", "USAAA0000002"));
        var youtube = new FakeLikedAccount("YouTube", "youtube:liked",
            LikedTrack("youtube-a", "Shared Song", "Artist", "USAAA0000001", Platform.YouTubeMusic),
            LikedTrack("youtube-c", "YouTube Only", "Artist", "USAAA0000003", Platform.YouTubeMusic));
        _rig = DownloadsTestRig.Create(spotify, youtube);

        var version = _rig.Store.DataVersion;
        var first = await _rig.Songs.ImportLikedAsync("Spotify");
        Assert.That(_rig.Store.DataVersion, Is.GreaterThan(version),
            "a merge wakes the open playlist page");
        var second = await _rig.Songs.ImportLikedAsync("YouTube");

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var rows = await db.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId)
            .ToListAsync();
        var links = await db.PlaylistTrackSources.AsNoTracking().ToListAsync();
        var shared = rows.Single(row => row.Isrc == "USAAA0000001");
        Assert.Multiple(() =>
        {
            Assert.That(first.Added, Is.EqualTo(2));
            Assert.That(second.Added, Is.EqualTo(1));
            Assert.That(second.Merged, Is.EqualTo(1));
            Assert.That(rows, Has.Count.EqualTo(3), "the overlap is one row");
            Assert.That(links.Count(link => link.TrackId == shared.Id), Is.EqualTo(2),
                "the shared song keeps both source claims");
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero);
        });

        var spotifySource = (await _rig.Liked.GetSourcesAsync())
            .Single(source => source.Provider == "spotify");
        var detached = await _rig.Liked.DetachSourceAsync(spotifySource.Id);

        await using var after = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(detached.TracksRemoved, Is.EqualTo(1), "only the Spotify-only row leaves");
            Assert.That(after.Tracks.CountAsync(track =>
                track.PlaylistEntityId == SystemPlaylists.LikedId).Result,
                Is.EqualTo(2), "the shared song stays through YouTube");
            Assert.That(after.Tracks.AnyAsync(track =>
                track.Title == "Spotify Only").Result, Is.False);
        });
    }

    [Test]
    public async Task ImportLiked_ReportsFetchAndThenEveryMergedTrack()
    {
        var spotify = new FakeLikedAccount("Spotify", "spotify:liked",
            LikedTrack("progress-a", "First Song", "Artist", "USPROG00001"),
            LikedTrack("progress-b", "Second Song", "Artist", "USPROG00002"));
        _rig = DownloadsTestRig.Create(spotify);
        var reports = new RecordingProgress();

        await _rig.Songs.ImportLikedAsync("Spotify", progress: reports);

        Assert.Multiple(() =>
        {
            Assert.That(reports.Items.First().Phase, Is.EqualTo("fetching"),
                "the fetch starts with an indeterminate report");
            var merging = reports.Items.Where(report => report.Phase == "merging").ToList();
            Assert.That(merging, Is.Not.Empty);
            Assert.That(merging.First().Total, Is.EqualTo(2),
                "the total arrives as soon as the fetch returns");
            Assert.That(merging.Last().Done, Is.EqualTo(2));
            Assert.That(merging.Last().Current, Is.EqualTo("Artist - Second Song"),
                "the report names the track that just finished");
        });
    }

    [Test]
    public async Task SeparateLikedImport_ReportsFetchMergeAndComplete()
    {
        var spotify = new FakeLikedAccount("Spotify", "spotify:liked",
            LikedTrack("separate-a", "First Song", "Artist", "USSEP00001"),
            LikedTrack("separate-b", "Second Song", "Artist", "USSEP00002"));
        _rig = DownloadsTestRig.Create(spotify);
        var reports = new RecordingProgress();
        var store = new PlaylistStore(
            _rig.DbFactory,
            Array.Empty<ISourceProvider>(),
            _rig.DownloadManager,
            NullLogger<PlaylistStore>.Instance,
            accountProviders: new IAccountSourceProvider[] { spotify },
            settings: _rig.Settings);

        var playlist = await store.AddOrRefreshLikedAsync(
            "Spotify", progress: reports);

        var merging = reports.Items.Where(report => report.Phase == "merging").ToList();
        Assert.Multiple(() =>
        {
            Assert.That(playlist.TrackCount, Is.EqualTo(2));
            Assert.That(reports.Items.First().Phase, Is.EqualTo("fetching"),
                "the separate import starts with the fetch report");
            Assert.That(merging, Is.Not.Empty);
            Assert.That(merging.First().Total, Is.EqualTo(2),
                "the total arrives before the rows are merged");
            Assert.That(merging.Last().Done, Is.EqualTo(2));
            Assert.That(merging.Last().Current, Is.EqualTo("Artist - Second Song"),
                "the current item uses the same format as the merge import");
            Assert.That(reports.Items.Last().Phase, Is.EqualTo("complete"),
                "a successful save ends with the complete report");
            Assert.That(reports.Items.Last().Done, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task AutoSyncSources_AreDueOnlyAfterTheirInterval()
    {
        var spotify = new FakeLikedAccount("Spotify", "spotify:liked",
            LikedTrack("auto-a", "Auto Song", "Artist", "USAUTO0001"));
        _rig = DownloadsTestRig.Create(spotify);
        await _rig.Songs.ImportLikedAsync("Spotify");
        var source = (await _rig.Liked.GetSourcesAsync()).Single();
        await _rig.Liked.SetSourceAutoSyncAsync(source.Id, true);

        var now = DateTime.UtcNow;
        var dueNow = await _rig.Liked.GetDueAutoSyncSourcesAsync(now);
        var dueLater = await _rig.Liked.GetDueAutoSyncSourcesAsync(now.AddHours(2));
        Assert.Multiple(() =>
        {
            Assert.That(dueNow, Is.Empty);
            Assert.That(dueLater.Select(candidate => candidate.Id),
                Does.Contain(source.Id));
            Assert.That(dueLater.Single().AutoSyncEnabled, Is.True);
        });
    }

    [Test]
    public async Task BackgroundAutoSync_RefreshesADueSource()
    {
        var spotify = new FakeLikedAccount("Spotify", "spotify:liked",
            LikedTrack("bg-a", "Background Song", "Artist", "USBG000001"));
        _rig = DownloadsTestRig.Create(spotify);
        await _rig.Songs.ImportLikedAsync("Spotify");
        var source = (await _rig.Liked.GetSourcesAsync()).Single();
        await _rig.Liked.SetSourceAutoSyncAsync(source.Id, true);
        var oldSync = DateTime.UtcNow.AddHours(-2);
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.PlaylistSources.FirstAsync(candidate => candidate.Id == source.Id);
            row.LastSyncedAt = oldSync;
            row.LastAttemptAt = null;
            await db.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_rig.DbFactory);
        services.AddSingleton(_rig.Store);
        services.AddSingleton(_rig.Liked);
        services.AddSingleton(_rig.Songs);
        await using var provider = services.BuildServiceProvider();
        using var cts = new CancellationTokenSource();
        var service = new FastLikedAutoSync(
            provider, NullLogger<AutoSyncBackgroundService>.Instance);
        await service.StartAsync(cts.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                await using var db = await _rig.DbFactory.CreateDbContextAsync();
                var row = await db.PlaylistSources.AsNoTracking()
                    .SingleAsync(candidate => candidate.Id == source.Id);
                if (row.LastSyncedAt > oldSync.AddMinutes(1)) break;
                await Task.Delay(50);
            }
        }
        finally
        {
            cts.Cancel();
            await service.StopAsync(CancellationToken.None);
        }

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var refreshed = await check.PlaylistSources.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == source.Id);
        Assert.Multiple(() =>
        {
            Assert.That(refreshed.LastSyncedAt, Is.GreaterThan(oldSync),
                "the background loop synced the due source");
            Assert.That(refreshed.LastAttemptAt, Is.Not.Null);
        });
    }

    [Test]
    public async Task MirrorSource_RemovesOnlyTracksNoOtherClaimKeeps()
    {
        var spotify = new FakeLikedAccount("Spotify", "spotify:liked",
            LikedTrack("spotify-a", "Shared Song", "Artist", "USMIRROR001"),
            LikedTrack("spotify-b", "Spotify Only", "Artist", "USMIRROR002"));
        var youtube = new FakeLikedAccount("YouTube", "youtube:liked",
            LikedTrack("youtube-a", "Shared Song", "Artist", "USMIRROR001", Platform.YouTubeMusic));
        _rig = DownloadsTestRig.Create(spotify, youtube);
        await _rig.Liked.EnsureAsync();

        var spotifySource = await _rig.Liked.UpsertSourceAsync(
            "spotify", "Spotify", "spotify:liked", "Spotify liked songs",
            syncMode: "Mirror");
        await _rig.Songs.MergeTracksAsync(
            spotifySource, spotify.Liked.Tracks!, Platform.Spotify);
        var youtubeSource = await _rig.Liked.UpsertSourceAsync(
            "youtube", "YouTube", "youtube:liked", "YouTube liked songs");
        await _rig.Songs.MergeTracksAsync(
            youtubeSource, youtube.Liked.Tracks!, Platform.YouTubeMusic);

        spotify.Liked.Tracks = new List<Track>
        {
            LikedTrack("spotify-a", "Shared Song", "Artist", "USMIRROR001"),
        };
        await _rig.Songs.MergeTracksAsync(
            spotifySource, spotify.Liked.Tracks, Platform.Spotify);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var rows = await db.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId)
            .ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(1),
                "the shared song stays through YouTube; the Spotify-only row leaves");
            Assert.That(rows.Any(row => row.Isrc == "USMIRROR002"), Is.False);
            Assert.That(rows[0].Isrc, Is.EqualTo("USMIRROR001"));
        });
    }

    [Test]
    public async Task MirrorPartialFetch_KeepsClaimsItCannotProveRemoved()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        var source = await _rig.Liked.UpsertSourceAsync(
            "spotify", "Spotify", "spotify:liked", "Spotify liked songs",
            syncMode: "Mirror");
        var first = LikedTrack("partial-a", "Partial A", "Artist", "USPART0001");
        var second = LikedTrack("partial-b", "Partial B", "Artist", "USPART0002");
        await _rig.Songs.MergeTracksAsync(
            source, new[] { first, second }, Platform.Spotify);

        await _rig.Songs.MergeTracksAsync(
            source, new[] { first }, Platform.Spotify, complete: false);

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            Assert.That(db.PlaylistTrackSources.CountAsync().Result, Is.EqualTo(2),
                "a partial read must not remove the unseen claim");
        }

        await _rig.Songs.MergeTracksAsync(
            source, new[] { first }, Platform.Spotify, complete: true);

        await using var after = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(after.PlaylistTrackSources.CountAsync().Result, Is.EqualTo(1));
            Assert.That(after.Tracks.CountAsync(track =>
                track.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task SyncSource_IsRejectedWhileLikedDownloadsRun()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        var source = await _rig.Liked.UpsertSourceAsync(
            "spotify", "Spotify", "spotify:liked", "Spotify liked songs");
        var service = new LikedSongsService(
            _rig.DbFactory, _rig.Liked, _rig.Store, _rig.Linker, _rig.Accounts,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LikedSongsService>.Instance,
            _rig.Library, _rig.Changes, new ActiveLikedTrigger());

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.MergeTracksAsync(
                source,
                new[] { LikedTrack("running", "Running", "Artist", "USRUNNING01") },
                Platform.Spotify));
    }

    [Test]
    public async Task IdlessIncomingTrack_GetsAClaim()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        var source = await _rig.Liked.UpsertSourceAsync(
            "applemusic", "Apple Music", "applemusic:library-songs",
            "Apple Music library songs");
        var incoming = new Track
        {
            Title = "No Platform Id",
            Artist = "Artist",
            Duration = TimeSpan.FromSeconds(3),
            IsLiked = true,
        };

        await _rig.Songs.MergeTracksAsync(
            source, new[] { incoming }, Platform.AppleMusic);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking()
            .SingleAsync(track => track.PlaylistEntityId == SystemPlaylists.LikedId);
        var link = await db.PlaylistTrackSources.AsNoTracking()
            .SingleAsync(candidate => candidate.TrackId == row.Id);
        Assert.Multiple(() =>
        {
            Assert.That(link.ExternalId, Is.Null);
            Assert.That(link.PlaylistSourceId, Is.EqualTo(source.Id));
        });
    }

    [Test]
    public async Task MirrorIdlessClaim_IsRemovedWhenTheSourceDropsIt()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        var source = await _rig.Liked.UpsertSourceAsync(
            "applemusic", "Apple Music", "applemusic:library-songs",
            "Apple Music library songs", syncMode: "Mirror");
        var incoming = new Track
        {
            Title = "Idless Mirror",
            Artist = "Artist",
            Duration = TimeSpan.FromSeconds(3),
            IsLiked = true,
        };
        await _rig.Songs.MergeTracksAsync(
            source, new[] { incoming }, Platform.AppleMusic);

        await _rig.Songs.MergeTracksAsync(
            source, Array.Empty<Track>(), Platform.AppleMusic, complete: true);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(db.PlaylistTrackSources.CountAsync().Result, Is.Zero);
            Assert.That(db.Tracks.CountAsync(track =>
                track.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.Zero);
        });
    }

    [Test]
    public async Task MirrorIdlessClaim_LearnsAnExternalIdAndSurvives()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        var source = await _rig.Liked.UpsertSourceAsync(
            "applemusic", "Apple Music", "applemusic:library-songs",
            "Apple Music library songs", syncMode: "Mirror");
        var idless = new Track
        {
            Title = "Transition Song",
            Artist = "Artist",
            Duration = TimeSpan.FromSeconds(3),
            IsLiked = true,
        };
        await _rig.Songs.MergeTracksAsync(
            source, new[] { idless }, Platform.AppleMusic);

        var identified = LikedTrack(
            "transition-id", "Transition Song", "Artist", "USTRANS001",
            Platform.AppleMusic);
        await _rig.Songs.MergeTracksAsync(
            source, new[] { identified }, Platform.AppleMusic);

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var claim = await db.PlaylistTrackSources.AsNoTracking().SingleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(claim.ExternalId, Is.EqualTo("transition-id"));
                Assert.That(db.Tracks.CountAsync(track =>
                    track.PlaylistEntityId == SystemPlaylists.LikedId).Result,
                    Is.EqualTo(1), "the identified read keeps the same row");
            });
        }

        await _rig.Songs.MergeTracksAsync(
            source, Array.Empty<Track>(), Platform.AppleMusic, complete: true);
        await using var after = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(after.PlaylistTrackSources.CountAsync().Result, Is.Zero);
            Assert.That(after.Tracks.CountAsync(track =>
                track.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.Zero);
        });
    }

    [Test]
    public async Task MirrorIdentifiedClaim_SurvivesIdlessAndChangedIdReads()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        var source = await _rig.Liked.UpsertSourceAsync(
            "spotify", "Spotify", "spotify:liked", "Spotify liked songs",
            syncMode: "Mirror");
        var first = LikedTrack(
            "inverse-1", "Inverse Song", "Artist", "USINVERSE01");
        await _rig.Songs.MergeTracksAsync(
            source, new[] { first }, Platform.Spotify);

        var idless = new Track
        {
            Title = "Inverse Song",
            Artist = "Artist",
            Isrc = "USINVERSE01",
            Duration = TimeSpan.FromSeconds(3),
            IsLiked = true,
        };
        await _rig.Songs.MergeTracksAsync(
            source, new[] { idless }, Platform.Spotify);

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var claim = await db.PlaylistTrackSources.AsNoTracking().SingleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(claim.ExternalId, Is.EqualTo("inverse-1"));
                Assert.That(db.Tracks.CountAsync(track =>
                    track.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.EqualTo(1));
            });
        }

        var changed = LikedTrack(
            "inverse-2", "Inverse Song", "Artist", "USINVERSE01");
        await _rig.Songs.MergeTracksAsync(
            source, new[] { changed }, Platform.Spotify);

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var claim = await db.PlaylistTrackSources.AsNoTracking().SingleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(claim.ExternalId, Is.EqualTo("inverse-2"),
                    "the matched claim adopts the new platform id");
                Assert.That(db.Tracks.CountAsync(track =>
                    track.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.EqualTo(1));
            });
        }

        await _rig.Songs.MergeTracksAsync(
            source, Array.Empty<Track>(), Platform.Spotify, complete: true);
        await using var after = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(after.PlaylistTrackSources.CountAsync().Result, Is.Zero);
            Assert.That(after.Tracks.CountAsync(track =>
                track.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.Zero);
        });
    }

    [Test]
    public async Task Import_ReusesAnExistingFileAndWritesTheManagedLink()
    {
        var spotify = new FakeLikedAccount("Spotify", "spotify:liked",
            LikedTrack("spotify-file", "Existing Song", "Artist", "USREUSE0001"));
        _rig = DownloadsTestRig.Create(spotify);
        await _rig.Liked.EnsureAsync();
        await _rig.Liked.SetConnectionAsync(_rig.Connection.Id, pushFavorites: true, twoWaySync: true);
        var keep = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var source = _rig.AudioFile("liked-reuse", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Keep"), "Existing Song.flac",
            "isrc:USREUSE0001", "USREUSE0001");
        await _rig.AddTrackAsync(
            keep.Id, "Artist", "Existing Song", "isrc:USREUSE0001", path,
            isrc: "USREUSE0001");

        await _rig.Songs.ImportLikedAsync("Spotify");

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking()
            .SingleAsync(track => track.PlaylistEntityId == SystemPlaylists.LikedId);
        var copy = await db.TrackArchiveCopies.AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.TrackId == row.Id
                && candidate.ProfileId == _rig.ManagedProfile.Id);
        Assert.Multiple(() =>
        {
            Assert.That(row.CurrentPath, Is.Not.Null);
            Assert.That(File.Exists(row.CurrentPath), Is.True,
                "the existing file is linked into Liked Songs");
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero);
            Assert.That(copy, Is.Not.Null, "the managed Jellyfin link is written");
            Assert.That(File.Exists(copy!.Path), Is.True);
            Assert.That(_rig.FavoriteWriter.Calls, Is.GreaterThan(0),
                "the heart is pushed to the linked server");
        });
        _ = keep;
    }

    [Test]
    public async Task RemovingALikedTrack_DeletesItsClaims()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        var path = _rig.AudioFile("claim-remove", "flac");
        var track = await _rig.AddTrackAsync(
            SystemPlaylists.LikedId, "Artist", "Claimed", "isrc:USCLAIM001", path,
            isrc: "USCLAIM001");
        var source = await _rig.Liked.UpsertSourceAsync(
            "spotify", "Spotify", "spotify:liked", "Spotify liked songs");
        await _rig.Liked.AddTrackSourceAsync(track.Id, source.Id, "spotify:claim");

        var removed = await _rig.Store.RemoveTrackAsync(
            SystemPlaylists.LikedId, track.Id, deleteFile: false);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(db.PlaylistTrackSources.CountAsync().Result, Is.Zero);
            Assert.That(db.Tracks.CountAsync(candidate =>
                candidate.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.Zero);
        });
    }

    [Test]
    public async Task Migration_MovesALegacyLikedPlaylistWithoutADownload()
    {
        _rig = DownloadsTestRig.Create();
        var legacy = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.Playlists.FirstAsync(p => p.Id == legacy.Id);
            row.AutoSyncEnabled = true;
            await db.SaveChangesAsync();
        }
        var source = _rig.AudioFile("migration-file", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Liked Songs"), "Old Favorite.flac",
            "isrc:USMIGRATE01", "USMIGRATE01");
        await _rig.AddTrackAsync(
            legacy.Id, "Artist", "Old Favorite", "isrc:USMIGRATE01", path,
            isrc: "USMIGRATE01");
        await _rig.Liked.EnsureAsync();
        var candidates = await _rig.Migration.GetCandidatesAsync();
        Assert.That(candidates.Select(candidate => candidate.Id), Does.Contain(legacy.Id));

        var result = await _rig.Migration.MigrateAsync(legacy.Id, keepLegacyCopy: false);

        await using var db2 = await _rig.DbFactory.CreateDbContextAsync();
        var row2 = await db2.Tracks.AsNoTracking()
            .SingleAsync(track => track.PlaylistEntityId == SystemPlaylists.LikedId);
        var sourceRow = await db2.PlaylistSources.AsNoTracking()
            .SingleAsync(source => source.PlaylistEntityId == SystemPlaylists.LikedId);
        Assert.Multiple(() =>
        {
            Assert.That(result.Migrated, Is.EqualTo(1));
            Assert.That(result.FilesReused, Is.EqualTo(1));
            Assert.That(row2.CurrentPath, Is.EqualTo(path),
                "the existing file is reused, not downloaded again");
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero);
            Assert.That(sourceRow.SourceUrl, Is.EqualTo("spotify:liked"));
            Assert.That(sourceRow.AutoSyncEnabled, Is.True);
            Assert.That(db2.Playlists.AnyAsync(p => p.Id == legacy.Id).Result, Is.False);
        });

        var second = await _rig.Migration.MigrateAsync(legacy.Id, keepLegacyCopy: false);
        Assert.Multiple(() =>
        {
            Assert.That(second.Migrated, Is.Zero);
            Assert.That(second.Merged, Is.Zero, "a second run is a no-op");
        });
    }

    [Test]
    public async Task Migration_TransfersAMediaServerFavoriteJob()
    {
        _rig = DownloadsTestRig.Create();
        var legacy = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "legacy-liked-job",
                Name = "Liked Songs",
                SourceId = legacy.Id,
                OutputTarget = "JellyfinApi",
                MediaServerProfileId = _rig.Connection.Id,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await _rig.Liked.EnsureAsync();

        await _rig.Migration.MigrateAsync(legacy.Id, keepLegacyCopy: false);

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var connection = await check.LikedPlaylistConnections.AsNoTracking()
            .SingleAsync(row => row.MediaServerProfileId == _rig.Connection.Id);
        var job = await check.SyncJobs.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(connection.PushFavorites, Is.True);
            Assert.That(connection.TwoWaySyncEnabled, Is.True);
            Assert.That(job.SourceId, Is.EqualTo(SystemPlaylists.LikedId),
                "a publish job follows the merged playlist instead of a deleted id");
        });
    }

    [Test]
    public async Task Migration_DuplicateLegacyRowsShareOneClaimAndFinishWithTheRightCount()
    {
        _rig = DownloadsTestRig.Create();
        var legacy = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        await _rig.Liked.EnsureAsync();
        var source = _rig.AudioFile("migration-duplicate", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Liked Songs"), "Repeat Favorite.flac",
            "isrc:USDUP000001", "USDUP000001");
        await _rig.AddTrackAsync(
            legacy.Id, "Artist", "Repeat Favorite", "isrc:USDUP000001", path,
            isrc: "USDUP000001");
        await _rig.AddTrackAsync(
            legacy.Id, "Artist", "Repeat Favorite", "isrc:USDUP000001", path,
            isrc: "USDUP000001");

        var result = await _rig.Migration.MigrateAsync(legacy.Id, keepLegacyCopy: false);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var rows = await db.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntityId == SystemPlaylists.LikedId)
            .ToListAsync();
        var claims = await db.PlaylistTrackSources.AsNoTracking().ToListAsync();
        var stored = await db.Playlists.AsNoTracking()
            .SingleAsync(p => p.Id == SystemPlaylists.LikedId);
        var all = await _rig.Store.GetAllAsync();
        var displayed = await _rig.Store.GetForDisplayAsync(SystemPlaylists.LikedId);
        Assert.Multiple(() =>
        {
            Assert.That(result.Migrated, Is.EqualTo(1));
            Assert.That(result.Merged, Is.EqualTo(1),
                "the second legacy row joins the row the first one moved");
            Assert.That(rows, Has.Count.EqualTo(1), "the duplicate recording is one row");
            Assert.That(File.Exists(path), Is.True, "the existing file is kept");
            Assert.That(claims, Has.Count.EqualTo(1),
                "the two legacy rows claim the same track and source once");
            Assert.That(stored.TrackCount, Is.EqualTo(1));
            Assert.That(all.Single(p => p.Id == SystemPlaylists.LikedId).TrackCount,
                Is.EqualTo(1));
            Assert.That(displayed, Is.Not.Null);
            Assert.That(displayed!.TrackCount, Is.EqualTo(1));
            Assert.That(displayed.Tracks, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task PlaylistReads_ReturnTheLiveTrackCount()
    {
        _rig = DownloadsTestRig.Create();
        await _rig.Liked.EnsureAsync();
        var source = _rig.AudioFile("counted", "flac");
        var first = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Liked Songs"), "Counted One.flac",
            "isrc:USCOUNT0001", "USCOUNT0001");
        var second = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Liked Songs"), "Counted Two.flac",
            "isrc:USCOUNT0002", "USCOUNT0002");
        await _rig.AddTrackAsync(
            SystemPlaylists.LikedId, "Artist", "Counted One", "isrc:USCOUNT0001", first,
            isrc: "USCOUNT0001");
        await _rig.AddTrackAsync(
            SystemPlaylists.LikedId, "Artist", "Counted Two", "isrc:USCOUNT0002", second,
            isrc: "USCOUNT0002");
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.Playlists.FirstAsync(p => p.Id == SystemPlaylists.LikedId);
            row.TrackCount = 0;
            await db.SaveChangesAsync();
        }

        var all = await _rig.Store.GetAllAsync();
        var displayed = await _rig.Store.GetForDisplayAsync(SystemPlaylists.LikedId);

        Assert.Multiple(() =>
        {
            Assert.That(all.Single(p => p.Id == SystemPlaylists.LikedId).TrackCount,
                Is.EqualTo(2), "the list read returns the row count, not the stale column");
            Assert.That(displayed, Is.Not.Null);
            Assert.That(displayed!.TrackCount, Is.EqualTo(2),
                "the playlist page gets the real count");
        });
    }

    [Test]
    public async Task Migration_KeepCopyLeavesTheLegacyPlaylistAsAPlainCopy()
    {
        _rig = DownloadsTestRig.Create();
        var legacy = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var source = _rig.AudioFile("migration-copy", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Liked Songs"), "Copy Song.flac",
            "isrc:USMIGRATE02", "USMIGRATE02");
        await _rig.AddTrackAsync(
            legacy.Id, "Artist", "Copy Song", "isrc:USMIGRATE02", path,
            isrc: "USMIGRATE02");
        await _rig.Liked.EnsureAsync();
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.Playlists.FirstAsync(p => p.Id == legacy.Id);
            row.AutoSyncEnabled = true;
            row.ScheduleCron = "0 * * * *";
            row.TwoWaySyncEnabled = true;
            row.AutoDownloadEnabled = true;
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "copy-job",
                Name = "Liked Songs",
                SourceId = legacy.Id,
                OutputTarget = "M3uFile",
                M3uOutputPath = Path.Combine(_rig.MusicPath, "liked.m3u"),
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var result = await _rig.Migration.MigrateAsync(legacy.Id, keepLegacyCopy: true);

        await using var db2 = await _rig.DbFactory.CreateDbContextAsync();
        var old = await db2.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.Id == legacy.Id);
        var systemRow = await db2.Tracks.AsNoTracking()
            .FirstAsync(track => track.PlaylistEntityId == SystemPlaylists.LikedId);
        var job = await db2.SyncJobs.AsNoTracking().SingleAsync();
        var stillCandidate = (await _rig.Migration.GetCandidatesAsync()).Any(
            candidate => candidate.Id == legacy.Id);
        Assert.Multiple(() =>
        {
            Assert.That(old, Is.Not.Null);
            Assert.That(old!.Name, Is.EqualTo("Liked Songs (old copy)"));
            Assert.That(old.SourceUrl, Does.StartWith("migrated:copy:"));
            Assert.That(old.AutoSyncEnabled, Is.False);
            Assert.That(old.ScheduleCron, Is.Null);
            Assert.That(old.TwoWaySyncEnabled, Is.False);
            Assert.That(old.AutoDownloadEnabled, Is.False);
            Assert.That(job.SourceId, Is.EqualTo(SystemPlaylists.LikedId),
                "the kept copy is manual; its publish job follows the merged playlist");
            Assert.That(systemRow.CurrentPath, Is.EqualTo(path));
            Assert.That(result.FilesReused, Is.EqualTo(1));
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero);
            Assert.That(stillCandidate, Is.False);
        });
    }

    private static Track LikedTrack(
        string id, string title, string artist, string isrc,
        Platform platform = Platform.Spotify)
        => new()
        {
            Title = title,
            Artist = artist,
            Isrc = isrc,
            Duration = TimeSpan.FromSeconds(3),
            SongID = new SongID(platform, id),
            PlatformSongID = new SongID(platform, id),
            IsLiked = true,
        };
}

internal sealed class FastLikedAutoSync : AutoSyncBackgroundService
{
    public FastLikedAutoSync(
        IServiceProvider serviceProvider,
        ILogger<AutoSyncBackgroundService> logger)
        : base(serviceProvider, logger)
    {
    }

    internal override TimeSpan PollInterval => TimeSpan.FromMilliseconds(30);
}

internal sealed class ActiveLikedTrigger : IDownloadTrigger
{
    public bool IsActive(string playlistId)
        => string.Equals(playlistId, SystemPlaylists.LikedId, StringComparison.Ordinal);

    public Task<bool> HasPendingWorkAsync(
        string playlistId, CancellationToken ct = default)
        => Task.FromResult(false);

    public void Start(string playlistId) { }
}

internal sealed class RecordingProgress : IProgress<LikedImportProgress>
{
    private readonly List<LikedImportProgress> _items = new();
    public IReadOnlyList<LikedImportProgress> Items
    {
        get { lock (_items) return _items.ToList(); }
    }

    public void Report(LikedImportProgress value)
    {
        lock (_items) _items.Add(value);
    }
}

internal sealed class FakeLikedAccount : IAccountSourceProvider
{
    public FakeLikedAccount(string name, string sourceUrl, params Track[] tracks)
    {
        Name = name;
        Liked = new Playlist
        {
            Id = name.ToLowerInvariant() + "-liked",
            Name = "Liked Songs",
            SourceUrl = sourceUrl,
            Tracks = tracks.ToList(),
        };
    }

    public string Name { get; }
    public Playlist Liked { get; set; }
    public bool Connected { get; set; } = true;

    public Task<bool> IsConnectedAsync(CancellationToken ct = default)
        => Task.FromResult(Connected);

    public Task<Playlist> GetLikedPlaylistAsync(CancellationToken ct = default)
        => Task.FromResult(new Playlist
        {
            Id = Liked.Id,
            Name = Liked.Name,
            SourceUrl = Liked.SourceUrl,
            Tracks = Liked.Tracks?.ToList() ?? new List<Track>(),
        });

    public Task<IReadOnlyList<UserPlaylist>> GetUserPlaylistsAsync(
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<UserPlaylist>>(Array.Empty<UserPlaylist>());

    public Task<string> BeginLoginAsync(string redirectUrl, CancellationToken ct = default)
        => throw new NotSupportedException();

    public Task<string> CompleteLoginAsync(
        string redirectQuery, string redirectUrl, CancellationToken ct = default)
        => throw new NotSupportedException();

    public Task LogoutAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    public Task SaveSettingAsync(
        string key, string value, CancellationToken ct = default)
        => Task.CompletedTask;
}
