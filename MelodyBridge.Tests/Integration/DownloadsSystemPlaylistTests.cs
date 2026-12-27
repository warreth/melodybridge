using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// The built-in Downloads row: created on first boot, protected from
/// deletion and rename, and seeded with the compact non-strict default.
/// Real SQLite, assertions from a fresh context.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class DownloadsSystemPlaylistTests
{
    private DownloadsTestRig _rig = null!;

    [SetUp]
    public void Setup() => _rig = DownloadsTestRig.Create();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    [Test]
    public async Task Ensure_CreatesOneSystemPlaylist_WithCompactNonStrictDefault()
    {
        var first = await _rig.Downloads.EnsureAsync();
        var second = await _rig.Downloads.EnsureAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.Id, Is.EqualTo(SystemPlaylists.DownloadsId));
            Assert.That(second.Id, Is.EqualTo(first.Id));
            Assert.That(first.IsSystemDownloads, Is.True);
            Assert.That(first.Name, Is.EqualTo("Downloads"));
            Assert.That(first.PreferredFormat, Is.EqualTo("opus"));
            Assert.That(first.PreferredDownloaderId, Is.EqualTo("ytdlp"));
            Assert.That(first.StrictQuality, Is.False);
            Assert.That(first.DownloadsRetentionDays, Is.EqualTo(14));
            Assert.That(first.DownloadsMaxSizeBytes, Is.EqualTo(10L * 1024 * 1024 * 1024));
            Assert.That(first.DownloadsManagedConnectionId, Is.EqualTo(_rig.Connection.Id),
                "the app-default Jellyfin connection is the startup target");
        });

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.That(await db.Playlists.CountAsync(p => p.IsSystemDownloads), Is.EqualTo(1),
            "a repeated startup must not add a second Downloads row");
        Assert.That(await db.SyncJobs.CountAsync(), Is.Zero,
            "the system playlist starts without a special sync job row");
    }

    [Test]
    public async Task Delete_AndRename_AreRefusedForTheSystemPlaylist()
    {
        await _rig.Downloads.EnsureAsync();

        var deleted = await _rig.Store.DeleteAsync(SystemPlaylists.DownloadsId, deleteFiles: true);
        await _rig.Store.UpdateSettingsAsync(
            SystemPlaylists.DownloadsId, "My downloads", autoSync: false, intervalMinutes: null,
            targetDirectory: null);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var row = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == SystemPlaylists.DownloadsId);
        Assert.Multiple(() =>
        {
            Assert.That(deleted, Is.False, "the system playlist cannot be removed");
            Assert.That(row, Is.Not.Null);
            Assert.That(row!.Name, Is.EqualTo("Downloads"), "the system name cannot be changed");
        });
    }

    [Test]
    public async Task DedupLink_ForDownloads_PublishesTheManagedLinkAndScan()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            quality: "preset:lossless", ct: CancellationToken.None);
        var keep = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var source = _rig.AudioFile("dedup-downloads-source", "flac");
        var keepPath = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Keep"), "Shared Song.flac",
            "isrc:USDEDUP0001", "USDEDUP0001");
        await _rig.AddTrackAsync(
            keep.Id, "Artist", "Shared Song", "isrc:USDEDUP0001", keepPath,
            isrc: "USDEDUP0001");
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Shared Song", "isrc:USDEDUP0001",
            Path.Combine(_rig.Root, "missing-downloads.flac"), isrc: "USDEDUP0001",
            downloadStatus: "pending");

        var result = await _rig.Store.DownloadTrackAsync(row.Id);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var stored = await db.Tracks.AsNoTracking().SingleAsync(t => t.Id == row.Id);
        var managed = await db.TrackArchiveCopies.AsNoTracking()
            .SingleOrDefaultAsync(copy => copy.TrackId == row.Id
                && copy.ProfileId == _rig.ManagedProfile.Id);
        await _rig.Reader.WaitForScanAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo("downloaded"));
            Assert.That(stored.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(stored.CurrentPath, Is.Not.Null);
            Assert.That(File.Exists(stored.CurrentPath), Is.True);
            Assert.That(new MelodyBridge.Infrastructure.Files.HardLinkService()
                .SameFile(keepPath, stored.CurrentPath!), Is.True);
            Assert.That(managed, Is.Not.Null);
            Assert.That(managed!.Path, Is.Not.Null);
            Assert.That(File.Exists(managed.Path), Is.True);
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.Zero,
                "the dedup link costs no download");
            Assert.That(_rig.Reader.ScanCalls, Is.GreaterThan(0),
                "the dedup path publishes and scans like a normal download");
        });
    }

    [Test]
    public async Task Ensure_DoesNotRenameAUserPlaylistCalledDownloads()
    {
        var userPlaylist = await _rig.AddPlaylistAsync("Downloads", sourceUrl: "test:user-downloads");

        await _rig.Downloads.EnsureAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var stored = await db.Playlists.AsNoTracking()
            .SingleAsync(p => p.Id == userPlaylist.Id);
        var downloadsNames = await db.Playlists.CountAsync(p => p.Name == "Downloads");
        Assert.Multiple(() =>
        {
            Assert.That(stored.Name, Is.EqualTo("Downloads (user)"),
                "the user playlist is renamed, never overwritten");
            Assert.That(downloadsNames, Is.EqualTo(1),
                "only the built-in row keeps the system name");
        });
    }

    [Test]
    public async Task TwoFinishedDownloads_QueueOneLibraryScan()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            quality: "preset:lossless", ct: CancellationToken.None);
        var source = _rig.AudioFile("scan-debounce-source", "flac");
        var one = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Scan One.flac",
            "scan-1", "USRSCAN0001");
        var two = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Scan Two.flac",
            "scan-2", "USRSCAN0002");
        var rowOne = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Scan One", "scan-1", one,
            isrc: "USRSCAN0001");
        var rowTwo = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Scan Two", "scan-2", two,
            isrc: "USRSCAN0002");

        await _rig.Library.PublishTrackAsync(rowOne.Id);
        await _rig.Library.PublishTrackAsync(rowTwo.Id);
        await _rig.Reader.WaitForScanAsync();
        await Task.Delay(100);

        Assert.That(_rig.Reader.ScanCalls, Is.EqualTo(1),
            "a batch of finished downloads coalesces into one library scan");
    }

    [Test]
    public async Task Ensure_ClearsAManagedTargetThatIsNotJellyfin()
    {
        await _rig.Downloads.EnsureAsync();
        var subsonic = new MediaServerProfile
        {
            Id = "nav-test",
            Name = "Navidrome",
            Kind = "Subsonic",
            BaseUrl = "http://navidrome.test:4533",
            Username = "listener",
            ApiKey = "password",
        };
        await _rig.Profiles.SaveAsync(subsonic);
        await _rig.Downloads.UpdateSettingsAsync(managedConnectionId: subsonic.Id);

        var playlist = await _rig.Downloads.EnsureAsync();
        var managed = await _rig.Downloads.GetManagedConnectionAsync();

        Assert.Multiple(() =>
        {
            Assert.That(playlist.DownloadsManagedConnectionId, Is.EqualTo(_rig.Connection.Id),
                "an invalid Subsonic target is cleared and the default Jellyfin target is adopted");
            Assert.That(managed, Is.Not.Null);
        });
    }

    [Test]
    public async Task ManualDownload_IsAddedToTheChosenPlaylist()
    {
        await _rig.Downloads.EnsureAsync();
        var source = _rig.AudioFile("manual-source", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Song.flac",
            "manual-test-1", "USUG11904206", "11111111-1111-1111-1111-111111111111");

        var row = await _rig.Store.AddManualDownloadAsync(
            SystemPlaylists.DownloadsId,
            new Track
            {
                Title = "Song",
                Artist = "Artist",
                Duration = TimeSpan.FromSeconds(3),
                Isrc = "USUG11904206",
                RecordingMbid = "11111111-1111-1111-1111-111111111111",
                SourcePlatform = Platform.Unknown,
            },
            "manual-test-1", path);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var stored = await db.Tracks.AsNoTracking().FirstAsync(t => t.Id == row.Id);
        Assert.Multiple(() =>
        {
            Assert.That(stored.PlaylistEntityId, Is.EqualTo(SystemPlaylists.DownloadsId));
            Assert.That(stored.PinnedLocal, Is.True);
            Assert.That(stored.Origin, Is.EqualTo(TrackOrigins.Local));
            Assert.That(stored.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(stored.CurrentPath, Is.EqualTo(path));
        });
    }

    [Test]
    public async Task AnotherConnectionsManagedLibrary_IsNotUsedForDownloads()
    {
        await _rig.Downloads.EnsureAsync();
        var secondRoot = Path.Combine(_rig.Root, "jellyfin-second");
        Directory.CreateDirectory(secondRoot);
        var second = new MediaServerProfile
        {
            Id = "jellyfin-second",
            Name = "Second Jellyfin",
            Kind = "Jellyfin",
            BaseUrl = "http://second.test:8096",
            ApiKey = "second-token",
            JellyfinLibraryPath = secondRoot,
        };
        await _rig.Profiles.SaveAsync(second);
        var secondManaged = await _rig.ArchiveProfiles.SaveManagedAsync(new ArchiveProfileEntity
        {
            Id = "jellyfin:" + second.Id,
            Name = "Second library",
            RootPath = secondRoot,
            Format = "auto",
            Layout = ArchiveProfileLayouts.Album,
            HardLink = true,
            ManagedBy = "jellyfin:" + second.Id,
            AlwaysInclude = true,
            Enabled = true,
        });

        var source = _rig.AudioFile("wrong-library", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Wrong Library.flac",
            "wrong-library-1");
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Wrong Library", "wrong-library-1", path);

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        var track = await db.Tracks.FirstAsync(t => t.Id == row.Id);
        await _rig.ArchiveCopies.ArchiveExtraCopiesAsync(track, db, secondManaged.Id);
        await db.SaveChangesAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var copies = await check.TrackArchiveCopies.AsNoTracking()
            .Where(copy => copy.TrackId == row.Id && copy.ProfileId == secondManaged.Id)
            .ToListAsync();
        Assert.That(copies, Is.Empty,
            "a Downloads row writes only the managed library of its chosen connection");
    }

    [Test]
    public async Task TargetDirectory_AllowsValidCustomFoldersOutsideMusicPath_AndRejectsSystemRootsOrManagedOverlap()
    {
        await _rig.Downloads.EnsureAsync();
        var customInside = Path.Combine(_rig.MusicPath, "Incoming");

        await _rig.Downloads.UpdateSettingsAsync(targetDirectory: customInside);
        await _rig.Downloads.EnsureAsync();

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.Playlists.AsNoTracking()
                .SingleAsync(p => p.Id == SystemPlaylists.DownloadsId);
            Assert.That(row.TargetDirectory, Is.EqualTo(Path.GetFullPath(customInside)),
                "valid Downloads custom folder inside music_path persists across EnsureAsync");
        }

        // Custom folder outside music_path (for example /music/prod) is allowed
        // and emits a non-blocking cross-filesystem hint.
        var customOutside = Path.Combine(_rig.Root, "prod");
        await _rig.Downloads.UpdateSettingsAsync(targetDirectory: customOutside);
        await _rig.Downloads.EnsureAsync();

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.Playlists.AsNoTracking()
                .SingleAsync(p => p.Id == SystemPlaylists.DownloadsId);
            Assert.That(row.TargetDirectory, Is.EqualTo(Path.GetFullPath(customOutside)),
                "valid Downloads custom folder outside music_path persists across EnsureAsync");
        }
        var hints = await _rig.Downloads.GetTargetDirectoryHintsAsync(customOutside);
        Assert.That(hints.Any(h => h.Contains("hardlinks will fall back to file copies")), Is.True);

        // Empty string resets back to default (null).
        await _rig.Downloads.UpdateSettingsAsync(targetDirectory: "");
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.Playlists.AsNoTracking()
                .SingleAsync(p => p.Id == SystemPlaylists.DownloadsId);
            Assert.That(row.TargetDirectory, Is.Null);
        }

        var fsRoot = Path.GetPathRoot(_rig.Root)!;
        Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.Downloads.UpdateSettingsAsync(targetDirectory: fsRoot));
        Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.Downloads.UpdateSettingsAsync(targetDirectory: "relative/folder"));
        Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.Downloads.UpdateSettingsAsync(targetDirectory: _rig.ManagedPath));
    }

    [Test]
    public async Task Archive_IsAlwaysDisabledOnDownloads_AndCannotBeEnabled()
    {
        await _rig.Downloads.EnsureAsync();

        Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.Store.UpdateScheduleAsync(
                SystemPlaylists.DownloadsId,
                SystemPlaylists.DownloadsName,
                ScanSchedule.Manual,
                archiveEnabled: true));

        Assert.ThrowsAsync<ArgumentException>(() =>
            _rig.Store.UpdateScheduleAsync(
                SystemPlaylists.DownloadsId,
                SystemPlaylists.DownloadsName,
                ScanSchedule.Manual,
                archiveProfileIds: new[] { PlaylistArchiveSelection.DefaultId }));

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var dl = await db.Playlists.SingleAsync(p => p.Id == SystemPlaylists.DownloadsId);
            dl.ArchiveEnabled = true;
            dl.ArchiveProfileIds = "[\"__default__\"]";
            dl.ArchiveDirectory = Path.Combine(_rig.Root, "archive");
            await db.SaveChangesAsync();
        }

        var healed = await _rig.Downloads.EnsureAsync();
        Assert.Multiple(() =>
        {
            Assert.That(healed.ArchiveEnabled, Is.False);
            Assert.That(healed.ArchiveProfileIds, Is.Null);
            Assert.That(healed.ArchiveDirectory, Is.Null);
        });
    }
}
