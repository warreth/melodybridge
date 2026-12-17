using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// 2-way sync with a fake media server: new favorites arrive pinned, an
/// existing lossless file is linked instead of downloaded, a Mirror
/// refresh keeps pinned rows, and an Opus-to-lossless promotion upgrades
/// exactly once with a managed link replacement and a scan.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class TwoWaySyncTests
{
    private DownloadsTestRig _rig = null!;

    [SetUp]
    public void Setup() => _rig = DownloadsTestRig.Create();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    [Test]
    public async Task NewFavorite_WithExistingFlac_IsLinked_WithoutDownload()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var flac = _rig.AudioFile("shared-blinding-lights", "flac");
        var melodyId = "isrc:USUG11904206";
        var downloads = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "The Weeknd", "Blinding Lights", melodyId, flac,
            isrc: "USUG11904206");
        var sourcePath = flac;

        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-1", "Blinding Lights", "The Weeknd", "After Hours",
            TimeSpan.FromSeconds(3), sourcePath, "USUG11904206", null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var promoted = await db.Tracks.AsNoTracking()
            .SingleAsync(t => t.PlaylistEntityId == liked.Id);
        Assert.Multiple(() =>
        {
            Assert.That(promoted.PinnedLocal, Is.True);
            Assert.That(promoted.Origin, Is.EqualTo(TrackOrigins.MediaServer));
            Assert.That(promoted.IsLiked, Is.True);
            Assert.That(promoted.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(promoted.MelodyId, Is.EqualTo(downloads.MelodyId));
            Assert.That(promoted.CurrentPath, Is.Not.Null);
            Assert.That(File.Exists(promoted.CurrentPath), Is.True);
            Assert.That(new HardLinkService().SameFile(sourcePath, promoted.CurrentPath!),
                Is.True, "the existing FLAC is hardlinked, not copied");
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero,
                "a matching file on disk costs no network download");
        });
    }

    [Test]
    public async Task ExistingFailedFavoriteRow_GetsTheAvailableFileWithoutDuplicating()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var flac = _rig.AudioFile("existing-liked-flac", "flac");
        var melodyId = "isrc:USUG11904207";
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "The Weeknd", "Save Your Tears", melodyId, flac,
            isrc: "USUG11904207");
        var failed = await _rig.AddTrackAsync(
            liked.Id, "The Weeknd", "Save Your Tears", melodyId,
            Path.Combine(_rig.Root, "missing-liked.flac"), isrc: "USUG11904207",
            downloadStatus: "failed");

        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-existing", "Save Your Tears", "The Weeknd", "After Hours",
            TimeSpan.FromSeconds(3), flac, "USUG11904207", null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var rows = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == liked.Id).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(1), "the existing row is reused, not duplicated");
            Assert.That(rows[0].Id, Is.EqualTo(failed.Id));
            Assert.That(rows[0].DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(rows[0].CurrentPath, Is.Not.Null);
            Assert.That(File.Exists(rows[0].CurrentPath), Is.True);
            Assert.That(new HardLinkService().SameFile(flac, rows[0].CurrentPath!), Is.True);
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero,
                "a matching file costs no download, even for a previously failed row");
        });
    }

    [Test]
    public async Task ExistingLossyFavoriteRow_IsLinkedToTheAvailableLosslessFile()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var opus = _rig.AudioFile("existing-liked-opus", "opus");
        var flac = _rig.AudioFile("existing-liked-lossless", "flac");
        var melodyId = "isrc:USUG11904208";
        await _rig.AddTrackAsync(
            liked.Id, "The Weeknd", "Die For You", melodyId, opus,
            isrc: "USUG11904208", mediaType: "opus", bitrate: 96);
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "The Weeknd", "Die For You", melodyId, flac,
            isrc: "USUG11904208");

        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-lossy", "Die For You", "The Weeknd", "Starboy",
            TimeSpan.FromSeconds(3), opus, "USUG11904208", null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var rows = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == liked.Id).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(1));
            Assert.That(rows[0].DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(Path.GetExtension(rows[0].CurrentPath), Is.EqualTo(".flac"));
            Assert.That(File.Exists(rows[0].CurrentPath), Is.True);
            Assert.That(new HardLinkService().SameFile(flac, rows[0].CurrentPath!), Is.True);
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero,
                "the available lossless file is linked, not downloaded");
        });
    }

    [Test]
    public async Task SourceRowMatchedByFavorite_KeepsItsSourceIdentity()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var flac = _rig.AudioFile("source-favorite", "flac");
        var row = await _rig.AddTrackAsync(
            liked.Id, "Artist", "Source Song", "isrc:USSOURCE01", flac,
            isrc: "USSOURCE01", origin: TrackOrigins.Source, pinned: false);
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-source", "Source Song", "Artist", null, TimeSpan.FromSeconds(3),
            flac, "USSOURCE01", null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var stored = await db.Tracks.AsNoTracking().SingleAsync(t => t.Id == row.Id);
        Assert.Multiple(() =>
        {
            Assert.That(stored.PinnedLocal, Is.True,
                "a server touch pins the source row so Mirror cannot remove it");
            Assert.That(stored.Origin, Is.EqualTo(TrackOrigins.Source),
                "the source row keeps its snapshot identity");
        });
    }

    [Test]
    public async Task MirrorRefresh_KeepsAPinnedMediaServerRow()
    {
        var provider = new MutableSourceProvider(
            ("t1", "Source Song", "Source Artist"));
        var store = new PlaylistStore(
            _rig.DbFactory, new[] { provider }, _rig.DownloadManager,
            NullLogger<PlaylistStore>.Instance, settings: _rig.Settings,
            linker: _rig.Linker, changes: _rig.Changes, claims: _rig.Claims,
            archiveCopies: _rig.ArchiveCopies, downloadsLibrary: _rig.Library);
        var playlist = await store.AddOrRefreshAsync("stub:mirror");
        await store.UpdateSettingsAsync(
            playlist.Id, null, false, null, null, PlaylistSyncMode.Mirror);

        var pinned = await _rig.AddTrackAsync(
            playlist.Id, "Server Artist", "Pinned Song", "media-server:1",
            _rig.AudioFile("pinned", "flac"), origin: TrackOrigins.MediaServer,
            pinned: true);

        await store.AddOrRefreshAsync("stub:mirror");

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var survives = await db.Tracks.AsNoTracking().AnyAsync(t => t.Id == pinned.Id);
        Assert.That(survives, Is.True,
            "a pinned row is not part of the source snapshot and must survive Mirror");
    }

    [Test]
    public async Task OpusInDownloads_PromotedToLossless_GetsOneUpgradeAndManagedReplace()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        await using (var jobDb = await _rig.DbFactory.CreateDbContextAsync())
        {
            jobDb.SyncJobs.Add(new SyncJobEntity
            {
                Id = "job-liked",
                Name = "Liked Songs",
                SourceId = liked.Id,
                OutputTarget = "JellyfinApi",
                MediaServerProfileId = _rig.Connection.Id,
                CreatedAt = DateTime.UtcNow,
            });
            await jobDb.SaveChangesAsync();
        }
        await _rig.Downloads.EnsureAsync();
        var opus = _rig.AudioFile("downloads-blinding-lights", "opus");
        var melodyId = "isrc:USUG11904206";
        var downloads = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "The Weeknd", "Blinding Lights", melodyId, opus,
            isrc: "USUG11904206", mediaType: "opus", bitrate: 96);

        // The old low-quality file already has a managed Jellyfin link.
        var oldManaged = Path.Combine(
            _rig.ManagedPath, "The Weeknd", "After Hours", "Blinding Lights.opus");
        Directory.CreateDirectory(Path.GetDirectoryName(oldManaged)!);
        new HardLinkService().Create(oldManaged, opus);
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = downloads.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = oldManaged,
                IsHardLink = true,
                SizeBytes = new FileInfo(oldManaged).Length,
            });
            await db.SaveChangesAsync();
        }

        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-1", "Blinding Lights", "The Weeknd", "After Hours",
            TimeSpan.FromSeconds(3), opus, "USUG11904206", null, true));

        var flacSource = _rig.AudioFile("upgrade-source", "flac");
        _rig.DownloadManager.Producer = (_, directory, trackMelodyId) =>
            DownloadsTestRig.Place(
                flacSource, directory, (trackMelodyId ?? "track") + ".flac",
                trackMelodyId!);

        await _rig.TwoWay.PollAsync();

        await using var db2 = await _rig.DbFactory.CreateDbContextAsync();
        var promoted = await db2.Tracks.AsNoTracking()
            .SingleAsync(t => t.PlaylistEntityId == liked.Id);
        var managedCopy = await db2.TrackArchiveCopies.AsNoTracking()
            .SingleAsync(copy => copy.TrackId == promoted.Id
                && copy.ProfileId == _rig.ManagedProfile.Id);
        Assert.Multiple(() =>
        {
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.EqualTo(1),
                "exactly one automatic upgrade attempt is allowed");
            Assert.That(promoted.AutoUpgradeAttempted, Is.True);
            Assert.That(promoted.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(Path.GetExtension(promoted.CurrentPath), Is.EqualTo(".flac"));
            Assert.That(managedCopy.Path, Is.Not.Null);
            Assert.That(Path.GetExtension(managedCopy.Path), Is.EqualTo(".flac"),
                "the managed Jellyfin link is the new high-quality file");
            Assert.That(File.Exists(managedCopy.Path), Is.True);
            Assert.That(new HardLinkService().SameFile(
                promoted.CurrentPath!, managedCopy.Path!), Is.True);
            Assert.That(File.Exists(oldManaged), Is.False,
                "the old managed hard link is replaced, while the Downloads copy keeps its bytes");
            Assert.That(File.Exists(opus), Is.True);
            Assert.That(_rig.Reader.ScanCalls, Is.GreaterThan(0));
            Assert.That(_rig.JobRunner.Runs, Is.EqualTo(1),
                "the upgraded playlist is republished so the heart and playlist entry move");
        });

        await _rig.TwoWay.PollAsync();
        await using var db3 = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.EqualTo(1),
                "a later poll sees the row and never starts a second upgrade");
            Assert.That(db3.Tracks.CountAsync(t => t.PlaylistEntityId == liked.Id).Result,
                Is.EqualTo(1));
        });
    }

    [Test]
    public async Task FailedUpgrade_IsMarkedOnce_AndNeverLoops()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var opus = _rig.AudioFile("downloads-failed-upgrade", "opus");
        var downloads = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Low Quality", "isrc:FAILED0001", opus,
            isrc: "FAILED0001", mediaType: "opus", bitrate: 96);
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-2", "Low Quality", "Artist", null, TimeSpan.FromSeconds(3),
            opus, "FAILED0001", null, true));
        _rig.DownloadManager.Producer = null;

        await _rig.TwoWay.PollAsync();
        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var rows = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == liked.Id).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(1));
            Assert.That(rows[0].AutoUpgradeAttempted, Is.True);
            Assert.That(rows[0].DownloadStatus, Is.EqualTo("failed"));
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.EqualTo(1),
                "the one-shot marker turns a repeated failure into a normal Needs attention row");
        });
    }

    [Test]
    public async Task NewServerPlaylistItem_IsAddedToThePublishedLocalPlaylist()
    {
        var local = await _rig.AddPlaylistAsync("Server Mix", quality: "auto");
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "job-server-mix",
                Name = "Server Mix",
                SourceId = local.Id,
                OutputTarget = "JellyfinApi",
                MediaServerProfileId = _rig.Connection.Id,
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var flac = _rig.AudioFile("server-playlist-item", "flac");
        _rig.Reader.Playlists["Server Mix"] = new List<MediaServerLibraryTrack>
        {
            new("item-playlist", "Server Song", "Server Artist", "Server Album",
                TimeSpan.FromSeconds(3), flac, null, null, false),
        };

        await _rig.TwoWay.PollAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var row = await check.Tracks.AsNoTracking()
            .SingleOrDefaultAsync(t => t.PlaylistEntityId == local.Id);
        Assert.Multiple(() =>
        {
            Assert.That(row, Is.Not.Null);
            Assert.That(row!.Title, Is.EqualTo("Server Song"));
            Assert.That(row.Origin, Is.EqualTo(TrackOrigins.MediaServer));
            Assert.That(row.PinnedLocal, Is.True);
        });
    }

    [Test]
    public async Task Unlike_RemovesThePinnedRow_AndTombstonePreventsPingPong()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "auto");
        var flac = _rig.AudioFile("unlike", "flac");
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-unlike", "Song", "Artist", null, TimeSpan.FromSeconds(3),
            flac, "USUNLIKE01", null, true));

        await _rig.TwoWay.PollAsync();
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            Assert.That(db.Tracks.CountAsync(t => t.PlaylistEntityId == liked.Id).Result,
                Is.EqualTo(1));
        }

        _rig.Reader.Favorites.Clear();
        await _rig.TwoWay.PollAsync();

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            Assert.That(db.Tracks.CountAsync(t => t.PlaylistEntityId == liked.Id).Result,
                Is.Zero, "a complete server read without the item removes the pinned row");
            Assert.That(db.SyncTombstones.CountAsync().Result, Is.EqualTo(1));
            Assert.That((await db.Playlists.AsNoTracking()
                    .FirstAsync(p => p.Id == liked.Id)).TrackCount,
                Is.Zero, "the playlist count follows the removed row");
        }

        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-unlike", "Song", "Artist", null, TimeSpan.FromSeconds(3),
            flac, "USUNLIKE01", null, true));
        await _rig.TwoWay.PollAsync();

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            Assert.Multiple(() =>
            {
                Assert.That(db.Tracks.CountAsync(t => t.PlaylistEntityId == liked.Id).Result,
                    Is.EqualTo(1), "a deliberate re-add clears the tombstone");
                Assert.That(db.SyncTombstones.CountAsync().Result, Is.Zero);
                Assert.That((db.Playlists.AsNoTracking()
                        .FirstAsync(p => p.Id == liked.Id)).Result.TrackCount,
                    Is.EqualTo(1), "the playlist count follows the re-added row");
            });
        }
    }

    [Test]
    public async Task ExistingSourceRow_IsPinnedByAFavorite()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "auto");
        var flac = _rig.AudioFile("source-pin", "flac");
        var source = await _rig.AddTrackAsync(
            liked.Id, "Artist", "Source Song", "spotify:source-1", flac,
            origin: TrackOrigins.Source);
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-source", "Source Song", "Artist", null, TimeSpan.FromSeconds(3),
            flac, null, null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking().FirstAsync(t => t.Id == source.Id);
        Assert.Multiple(() =>
        {
            Assert.That(row.PinnedLocal, Is.True,
                "a source row touched by a favorite must survive Mirror");
            Assert.That(row.IsLiked, Is.True);
            Assert.That(row.Origin, Is.EqualTo(TrackOrigins.Source),
                "the source row keeps its snapshot identity");
        });
    }

    [Test]
    public async Task ServerPathRemap_LinksTheExistingFlacWithoutDownload()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        _rig.Connection.JellyfinLibraryPathInServer = "/jellyfin";
        await _rig.Profiles.SaveAsync(_rig.Connection);
        var folder = Path.Combine(_rig.ManagedPath, "Artist", "Album");
        Directory.CreateDirectory(folder);
        var local = Path.Combine(folder, "Remapped.flac");
        File.Copy(_rig.AudioFile("remapped-source", "flac"), local);
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-remap", "Remapped", "Artist", "Album", TimeSpan.FromSeconds(3),
            "/jellyfin/Artist/Album/Remapped.flac", "USREMAP01", null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking()
            .FirstAsync(t => t.PlaylistEntityId == liked.Id);
        Assert.Multiple(() =>
        {
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero,
                "the server path is mapped back to the app path and linked");
            Assert.That(row.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(File.Exists(row.CurrentPath), Is.True);
        });
    }

    [Test]
    public async Task DedupDisabled_StillLinksAWholeFile()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var flac = _rig.AudioFile("dedup-off", "flac");
        var downloads = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Dedup Off", "isrc:USDEDUP01", flac,
            isrc: "USDEDUP01");
        await _rig.Settings.SetAsync(PlaylistStore.DedupSettingKey, "false");
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-dedup", "Dedup Off", "Artist", null, TimeSpan.FromSeconds(3),
            flac, "USDEDUP01", null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking()
            .FirstAsync(t => t.PlaylistEntityId == liked.Id);
        Assert.Multiple(() =>
        {
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero);
            Assert.That(row.CurrentPath, Is.Not.Null);
            Assert.That(new HardLinkService().SameFile(flac, row.CurrentPath!), Is.True);
            Assert.That(row.MelodyId, Is.EqualTo(downloads.MelodyId));
        });
    }

    [Test]
    public async Task AutoUpgradeAttempted_ChangedMetadata_DoesNotDownloadAgain()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var opus = _rig.AudioFile("metadata-loop", "opus");
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Old Title", "isrc:USLOOP01", opus,
            isrc: "USLOOP01", mediaType: "opus", bitrate: 96);
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-loop", "Old Title", "Artist", null, TimeSpan.FromSeconds(3),
            opus, "USLOOP01", null, true));
        _rig.DownloadManager.Producer = null;

        await _rig.TwoWay.PollAsync();

        // The same recording with a changed display title must not start a
        // second download: the ISRC still names the failed one-shot row.
        _rig.Reader.Favorites[0] = new MediaServerLibraryTrack(
            "item-loop", "New Title", "Artist", null, TimeSpan.FromSeconds(3),
            opus, "USLOOP01", null, true);
        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.EqualTo(1));
            Assert.That(db.Tracks.CountAsync(t => t.PlaylistEntityId == liked.Id).Result,
                Is.EqualTo(1));
            Assert.That(db.Tracks.AsNoTracking()
                .FirstAsync(t => t.PlaylistEntityId == liked.Id).Result.AutoUpgradeAttempted,
                Is.True);
        });
    }

    [Test]
    public async Task TwoJellyfinConnections_UseTheirOwnUserIds()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "auto");
        var second = new MediaServerProfile
        {
            Id = "jellyfin-second",
            Name = "Second Jellyfin",
            Kind = "Jellyfin",
            BaseUrl = "http://second.test:8096",
            ApiKey = "second-token",
            UserId = "user-2",
            JellyfinLibraryPath = _rig.ManagedPath,
        };
        await _rig.Profiles.SaveAsync(second);
        _rig.Connection.UserId = "user-1";
        await _rig.Profiles.SaveAsync(_rig.Connection);
        _rig.Reader.SeenUserIds.Clear();

        await _rig.TwoWay.PollAsync();

        Assert.That(_rig.Reader.SeenUserIds, Does.Contain("user-1"));
        Assert.That(_rig.Reader.SeenUserIds, Does.Contain("user-2"));
    }

    [Test]
    public async Task FailedNewManagedLink_KeepsTheOldLinkAndMarksAttention()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var opus = _rig.AudioFile("failed-link", "opus");
        var downloads = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Link", "isrc:USLINK01", opus,
            isrc: "USLINK01", mediaType: "opus", bitrate: 96);
        var oldManaged = Path.Combine(
            _rig.ManagedPath, "Artist", "Album", "Link.opus");
        Directory.CreateDirectory(Path.GetDirectoryName(oldManaged)!);
        new HardLinkService().Create(oldManaged, opus);
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = downloads.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = oldManaged,
                IsHardLink = true,
                SizeBytes = new FileInfo(oldManaged).Length,
            });
            var profile = await db.ArchiveProfiles.FirstAsync(
                p => p.Id == _rig.ManagedProfile.Id);
            var badRoot = Path.Combine(_rig.Root, "bad-managed-root");
            File.WriteAllText(badRoot, "not a directory");
            profile.RootPath = badRoot;
            await db.SaveChangesAsync();
        }
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-link", "Link", "Artist", null, TimeSpan.FromSeconds(3),
            opus, "USLINK01", null, true));
        var flacSource = _rig.AudioFile("failed-link-flac", "flac");
        _rig.DownloadManager.Producer = (_, directory, melodyId) =>
            DownloadsTestRig.Place(
                flacSource, directory, (melodyId ?? "track") + ".flac", melodyId!);

        await _rig.TwoWay.PollAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var promoted = await check.Tracks.AsNoTracking()
            .FirstAsync(t => t.PlaylistEntityId == liked.Id);
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(oldManaged), Is.True,
                "a failed new link must not delete the old managed link");
            Assert.That(check.TrackArchiveCopies.Any(copy =>
                copy.TrackId == downloads.Id && copy.Path == oldManaged), Is.True,
                "the old copy row stays until a new link exists");
            Assert.That(promoted.Warning, Does.Contain("managed Jellyfin link failed"));
        });
    }

    [Test]
    public async Task ScanWaitFailure_MarksAttentionAndSkipsRepublish()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var opus = _rig.AudioFile("scan-wait", "opus");
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Wait", "isrc:USWAIT01", opus,
            isrc: "USWAIT01", mediaType: "opus", bitrate: 96);
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-wait", "Wait", "Artist", null, TimeSpan.FromSeconds(3),
            opus, "USWAIT01", null, true));
        _rig.Reader.PathAvailable = false;
        var flacSource = _rig.AudioFile("scan-wait-flac", "flac");
        _rig.DownloadManager.Producer = (_, directory, melodyId) =>
            DownloadsTestRig.Place(
                flacSource, directory, (melodyId ?? "track") + ".flac", melodyId!);

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Tracks.AsNoTracking()
            .FirstAsync(t => t.PlaylistEntityId == liked.Id);
        Assert.Multiple(() =>
        {
            Assert.That(row.Warning, Does.Contain("managed Jellyfin link failed"));
            Assert.That(_rig.JobRunner.Runs, Is.Zero,
                "a republish waits for the scan instead of running blind");
        });
    }

    [Test]
    public async Task LegacyInlineJob_IsStillPolledAndAddsItsServerItem()
    {
        var local = await _rig.AddPlaylistAsync("Legacy Mix", quality: "auto");
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "legacy-job",
                Name = "Legacy Mix",
                SourceId = local.Id,
                OutputTarget = "JellyfinApi",
                JellyfinServerUrl = "http://legacy.test:8096",
                JellyfinApiKey = "legacy-key",
                CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        var flac = _rig.AudioFile("legacy-item", "flac");
        _rig.Reader.Playlists["Legacy Mix"] = new List<MediaServerLibraryTrack>
        {
            new("legacy-item", "Legacy Song", "Artist", null, TimeSpan.FromSeconds(3),
                flac, null, null, false),
        };

        await _rig.TwoWay.PollAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.That(check.Tracks.CountAsync(t => t.PlaylistEntityId == local.Id).Result,
            Is.EqualTo(1), "the inline Jellyfin server is polled even without a profile");
    }

    [Test]
    public async Task LegacyLikedPlaylist_StillPollsAfterTheBuiltInRowExists()
    {
        var legacy = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "auto", twoWay: true);
        await _rig.Liked.EnsureAsync();
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "legacy-liked-item", "Legacy Favorite", "Artist", null,
            TimeSpan.FromSeconds(3), null, null, null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(db.Tracks.CountAsync(track =>
                track.PlaylistEntityId == legacy.Id).Result, Is.EqualTo(1),
                "a pre-v1.15 Liked playlist keeps working until it is migrated");
            Assert.That(db.Tracks.CountAsync(track =>
                track.PlaylistEntityId == SystemPlaylists.LikedId).Result, Is.Zero,
                "the built-in row has no connection toggled on");
        });
    }

    [Test]
    public async Task ManualImport_IsNotPolled()
    {
        var manual = await _rig.AddPlaylistAsync(
            "Imported", sourceUrl: "spotify:import:manual", quality: "auto");
        var flac = _rig.AudioFile("import-item", "flac");
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "import-item", "Imported Song", "Artist", null, TimeSpan.FromSeconds(3),
            flac, null, null, true));

        await _rig.TwoWay.PollAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.That(check.Tracks.CountAsync(t => t.PlaylistEntityId == manual.Id).Result,
            Is.Zero, "manual imports have no two-way opt-in in the UI");
    }

    [Test]
    public async Task DownloadsArchiveCopy_WritesOnlyTheManagedProfile()
    {
        await _rig.Downloads.EnsureAsync();
        var normalRoot = Path.Combine(_rig.Root, "normal-archive");
        Directory.CreateDirectory(normalRoot);
        var normal = await _rig.ArchiveProfiles.SaveAsync(new ArchiveProfileEntity
        {
            Name = "Normal archive",
            RootPath = normalRoot,
            Format = "auto",
            Layout = ArchiveProfileLayouts.Playlist,
            Enabled = true,
        });
        var source = _rig.AudioFile("managed-only", "flac");
        var slot = Path.Combine(_rig.MusicPath, "Downloads", "Managed Only.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(slot)!);
        File.Copy(source, slot);
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Managed Only", "managed-1", slot);

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var track = await db.Tracks.FirstAsync(t => t.Id == row.Id);
            await _rig.ArchiveCopies.ArchiveExtraCopiesAsync(track, db);
            await db.SaveChangesAsync();
        }

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(check.TrackArchiveCopies.Any(copy =>
                copy.TrackId == row.Id && copy.ProfileId == normal.Id), Is.False,
                "a temporary Downloads track must not fill a normal archive profile");
            Assert.That(check.TrackArchiveCopies.Any(copy =>
                copy.TrackId == row.Id && copy.ProfileId == _rig.ManagedProfile.Id), Is.True,
                "the managed Jellyfin link is still written");
        });
    }

    [Test]
    public async Task LikedFallback_MovesTheHeart_WithoutCreatingAPlaylist()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");
        var opus = _rig.AudioFile("favorite-fallback", "opus");
        await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Heart", "isrc:USHEART01", opus,
            isrc: "USHEART01", mediaType: "opus", bitrate: 96);
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-heart", "Heart", "Artist", null, TimeSpan.FromSeconds(3),
            opus, "USHEART01", null, true));
        var flacSource = _rig.AudioFile("heart-flac", "flac");
        _rig.DownloadManager.Producer = (_, directory, melodyId) =>
            DownloadsTestRig.Place(
                flacSource, directory, (melodyId ?? "track") + ".flac", melodyId!);

        await _rig.TwoWay.PollAsync();

        Assert.Multiple(() =>
        {
            Assert.That(_rig.FavoriteWriter.Calls, Is.EqualTo(1),
                "the heart is moved through the favorite-only writer");
            Assert.That(_rig.JobRunner.Runs, Is.Zero,
                "no playlist job is needed and no Liked Songs playlist is created");
        });
    }

    [Test]
    public async Task MultiArtistSeparatorVariant_MatchesExistingRowWithoutDuplicating()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "auto");
        var flac = _rig.AudioFile("multi-artist", "flac");
        var row = await _rig.AddTrackAsync(
            liked.Id, "Daft Punk feat. Pharrell Williams", "Get Lucky", "mel-multi", flac,
            origin: TrackOrigins.Source);
        await using (var setupDb = await _rig.DbFactory.CreateDbContextAsync())
        {
            var stored = await setupDb.Tracks.FirstAsync(t => t.Id == row.Id);
            stored.DurationMs = 3000;
            await setupDb.SaveChangesAsync();
        }
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-multi", "Get Lucky", "Daft Punk; Pharrell Williams", null,
            TimeSpan.FromSeconds(3), "/server/other-path.flac", null, null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var rows = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == liked.Id)
            .ToListAsync();
        Assert.That(rows, Has.Count.EqualTo(1));
        Assert.That(rows[0].Id, Is.EqualTo(row.Id));
    }

    [Test]
    public async Task DiacriticAndCommaMultiArtist_MatchesExistingRowWithoutDuplicating()
    {
        var liked = await _rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "auto");
        var flac = _rig.AudioFile("diacritic-artist", "flac");
        var row = await _rig.AddTrackAsync(
            liked.Id, "Jose Gonzalez, Artist B", "Don't Panic", "mel-diacritic", flac,
            origin: TrackOrigins.Source);
        await using (var setupDb = await _rig.DbFactory.CreateDbContextAsync())
        {
            var stored = await setupDb.Tracks.FirstAsync(t => t.Id == row.Id);
            stored.DurationMs = 3000;
            await setupDb.SaveChangesAsync();
        }
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "item-diacritic", "Don\u2019t Panic", "Jos\u00e9 Gonz\u00e1lez", null,
            TimeSpan.FromSeconds(3), "/server/diacritic.flac", null, null, true));

        await _rig.TwoWay.PollAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var rows = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == liked.Id)
            .ToListAsync();
        Assert.That(rows, Has.Count.EqualTo(1));
        Assert.That(rows[0].Id, Is.EqualTo(row.Id));
    }

    private sealed class MutableSourceProvider : ISourceProvider
    {
        private readonly List<Track> _tracks;
        public MutableSourceProvider(params (string Id, string Title, string Artist)[] tracks)
        {
            _tracks = tracks.Select(track => new Track
            {
                Title = track.Title,
                Artist = track.Artist,
                SongID = new SongID(Platform.Spotify, track.Id),
                PlatformSongID = new SongID(Platform.Spotify, track.Id),
            }).ToList();
        }

        public string Name => "Stub";
        public Platform Platform => Platform.Spotify;
        public bool CanHandle(string sourceIdentifier)
            => sourceIdentifier.StartsWith("stub:", StringComparison.Ordinal);
        public Task<Playlist> GetPlaylistAsync(string sourceIdentifier)
            => Task.FromResult(new Playlist
            {
                Id = "mirror-list",
                Name = "Mirror List",
                Tracks = _tracks.ToList(),
            });
    }
}
