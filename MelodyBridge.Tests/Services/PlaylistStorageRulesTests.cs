using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

/// <summary>
/// The playlist folder token and the archive-root pause, against real
/// paths. The rules are pure, so the same assertions cover the download
/// resolver and the storage editor.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class PlaylistStorageRulesTests
{
    private string _root = null!;
    private string _music = null!;
    private string _archive = null!;

    [SetUp]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-storage-{Guid.NewGuid():N}");
        _music = Path.Combine(_root, "music");
        _archive = Path.Combine(_root, "archive");
        Directory.CreateDirectory(_music);
        Directory.CreateDirectory(_archive);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public void Token_BothSpellings_ExpandToTheSamePlaylistFolder()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PlaylistStore.EffectivePlaylistFolder(
                    "/music/{playlist}", "/music", "Late Night Drive"),
                Is.EqualTo("/music/Late Night Drive"));
            Assert.That(PlaylistStore.EffectivePlaylistFolder(
                    "/music/{playlist name}", "/music", "Late Night Drive"),
                Is.EqualTo("/music/Late Night Drive"));
        });
    }

    [Test]
    public void Token_SurvivesARename_AndTheNameCap()
    {
        var longName = new string('x', 140);
        var resolved = PlaylistStore.EffectivePlaylistFolder(
            "/music/{playlist}", "/music", longName);
        Assert.That(Path.GetFileName(resolved), Has.Length.EqualTo(100));
        Assert.That(resolved, Does.Not.Contain("{playlist"));
    }

    [Test]
    public void RemovedToken_UsesTheTypedPathExactly()
    {
        Assert.That(PlaylistStore.EffectivePlaylistFolder(
                "/music//", "/music", "Late Night Drive"),
            Is.EqualTo("/music"),
            "a double separator records the explicit choice at the music root");
        Assert.That(PlaylistStore.EffectivePlaylistFolder(
                "/custom", "/music", "Late Night Drive"),
            Is.EqualTo("/custom"));
    }

    [Test]
    public void LegacyMusicRoot_StillGetsThePlaylistFolder()
    {
        Assert.That(PlaylistStore.EffectivePlaylistFolder(
                "/music", "/music", "Late Night Drive"),
            Is.EqualTo(Path.Combine("/music", "Late Night Drive")),
            "a stored music path from an older row keeps its folder");
    }

    [Test]
    public void Validation_RejectsRelativeFileAndUnwritableFolders()
    {
        var file = Path.Combine(_music, "not-a-folder");
        File.WriteAllText(file, "x");
        var locked = Path.Combine(_root, "locked");
        Directory.CreateDirectory(locked);

        Assert.Multiple(() =>
        {
            Assert.That(PlaylistStore.ValidatePlaylistFolder("", _music, "Mix"),
                Is.EqualTo("Enter an absolute folder path."));
            Assert.That(PlaylistStore.ValidatePlaylistFolder("relative/mix", _music, "Mix"),
                Is.EqualTo("Use an absolute path. Relative paths are resolved from the container root."));
            Assert.That(PlaylistStore.ValidatePlaylistFolder(file, _music, "Mix"),
                Is.EqualTo("This path is a file, not a folder."));
        });

        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.That(PlaylistStore.ValidatePlaylistFolder(locked, _music, "Mix"),
                Is.EqualTo("This folder cannot be written. Choose another folder or fix its permissions."));
        }
        finally
        {
            File.SetUnixFileMode(locked,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public void Token_InsideThePlaylistName_IsNotExpandedAgain()
    {
        Assert.That(PlaylistStore.EffectivePlaylistFolder(
                "/music/{playlist}", "/music", "A {playlist name}"),
            Is.EqualTo("/music/A {playlist name}"),
            "the inserted name is not a second template");
    }

    [Test]
    public void RemovedToken_AtTheFilesystemRoot_StaysAbsolute()
    {
        Assert.That(PlaylistStore.EffectivePlaylistFolder(
                "//", "/", "Mix", playlistFolders: false),
            Is.EqualTo("/"),
            "the explicit-root marker preserves the filesystem root");
        Assert.That(PlaylistStore.TrimTrailingSeparators("/"), Is.EqualTo("/"));
    }

    [Test]
    public void Validation_RejectsAFileInAnAncestor_EvenWithoutTheWriteProbe()
    {
        var parent = Path.Combine(_root, "blocked");
        Directory.CreateDirectory(parent);
        var blocker = Path.Combine(parent, "blocker");
        File.WriteAllText(blocker, "x");
        var destination = Path.Combine(blocker, "Mix");

        Assert.Multiple(() =>
        {
            Assert.That(PlaylistStore.ValidatePlaylistFolder(
                    destination, _music, "Mix", requireWritable: false),
                Is.EqualTo("This path is a file, not a folder."));
            Assert.That(PlaylistStore.ValidatePlaylistFolder(
                    destination, _music, "Mix", requireWritable: true),
                Is.EqualTo("This path is a file, not a folder."));
        });
    }

    [Test]
    public void Validation_AllowsAMissingChildBelowAWritableFolder()
    {
        var destination = Path.Combine(_music, "new", "Mix");
        Assert.That(PlaylistStore.ValidatePlaylistFolder(
                destination, _music, "Mix"),
            Is.Null);
    }

    [Test]
    public async Task TrackLinker_PausesDefaultArchive_InAnArchiveFolder()
    {
        var dbPath = Path.Combine(_root, "pause.db");
        var factory = new TestSqliteFactory(dbPath);
        using (var db = factory.CreateDbContext())
            db.Database.EnsureCreated();
        var settings = new SettingsStore(factory);
        await settings.SetAsync("music_path", _music);
        await settings.SetAsync("playlist_folders", "true");
        var downloadFolder = Path.Combine(_archive, "Playlists");
        Directory.CreateDirectory(downloadFolder);
        var primary = Path.Combine(downloadFolder, "song.mp3");
        File.WriteAllText(primary, "bytes");

        using (var db = factory.CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-archive",
                Name = "Archive Playlist",
                SourceUrl = "https://example.com/archive",
                TargetDirectory = downloadFolder,
                ArchiveDirectory = _archive,
                ArchiveFormat = "auto",
                ArchiveEnabled = true,
                ArchiveProfileIds = "[\"__default__\"]",
            });
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded", PlaylistEntityId = "pl-archive",
            });
            db.SaveChanges();
        }

        var linker = new TrackLinker(
            factory, settings, new HardLinkService(), NullLogger<TrackLinker>.Instance);
        using (var db = factory.CreateDbContext())
        {
            var track = db.Tracks.Single();
            var outcome = await linker.ArchiveDownloadedTrackAsync(track, db, CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(outcome, Is.EqualTo(ArchiveOutcome.Skipped),
                    "the primary file already is the archive copy");
                Assert.That(track.ArchivePath, Is.Null);
            });
        }
        Assert.That(Directory.Exists(Path.Combine(downloadFolder, "Archive Playlist")), Is.False);
    }

    [Test]
    public async Task ArchiveCopyService_SkipsSelfCopy_AllowsSecondArchive_AndRespectsPublishToggle()
    {
        var dbPath = Path.Combine(_root, "copies.db");
        var factory = new TestSqliteFactory(dbPath);
        using (var db = factory.CreateDbContext())
            db.Database.EnsureCreated();
        var settings = new SettingsStore(factory);
        await settings.SetAsync("music_path", _music);
        await settings.SetAsync("archive_path", _archive);
        await settings.SetAsync("playlist_folders", "true");
        var primaryArchiveRoot = Path.Combine(_root, "archive-primary");
        var downloadFolder = Path.Combine(primaryArchiveRoot, "Archive Playlist");
        Directory.CreateDirectory(downloadFolder);
        var primary = Path.Combine(downloadFolder, "song.mp3");
        File.WriteAllText(primary, "bytes");
        var secondRoot = Path.Combine(_root, "regular");
        var managedRoot = Path.Combine(_root, "jellyfin");

        using (var db = factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "primary-arch", Name = "Primary Archive",
                RootPath = primaryArchiveRoot, Format = "auto",
            });
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "regular", Name = "Portable Opus",
                RootPath = secondRoot, Format = "auto",
            });
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "managed", Name = "Jellyfin Music",
                RootPath = managedRoot, Format = "auto",
                ManagedBy = "jellyfin:1", AlwaysInclude = true,
            });
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-archive",
                Name = "Archive Playlist",
                SourceUrl = "https://example.com/archive",
                TargetDirectory = primaryArchiveRoot,
                UsePlaylistSubfolder = true,
                PublishToMediaServer = true,
                ArchiveProfileIds = "[\"primary-arch\",\"regular\"]",
                ArchiveEnabled = true,
            });
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded", PlaylistEntityId = "pl-archive",
            });
            db.SaveChanges();
        }

        var service = new ArchiveCopyService(
            factory, settings, NullLogger<ArchiveCopyService>.Instance);
        using (var db = factory.CreateDbContext())
        {
            var track = db.Tracks.Single();
            var result = await service.ArchiveExtraCopiesDetailedAsync(
                track, db, ct: CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(result.Applied, Is.True);
                Assert.That(Directory.Exists(Path.Combine(primaryArchiveRoot, "Archive Playlist", "Archive Playlist")), Is.False,
                    "never self-copies inside the primary archive");
                Assert.That(Directory.Exists(Path.Combine(secondRoot, "Archive Playlist")), Is.True,
                    "a second distinct archive still gets a copy");
                Assert.That(Directory.Exists(Path.Combine(managedRoot, "Archive Playlist")), Is.True,
                    "managed Jellyfin receives its link when publishing is on");
            });

            var pl = db.Playlists.Single();
            pl.PublishToMediaServer = false;
            db.SaveChanges();
            Directory.Delete(Path.Combine(managedRoot, "Archive Playlist"), recursive: true);
            db.TrackArchiveCopies.RemoveRange(db.TrackArchiveCopies.Where(c => c.ProfileId == "managed"));
            db.SaveChanges();

            await service.ArchiveExtraCopiesDetailedAsync(track, db, ct: CancellationToken.None);
            Assert.That(Directory.Exists(Path.Combine(managedRoot, "Archive Playlist")), Is.False,
                "turning publishing off stops managed Jellyfin linking regardless of folder");
        }
    }

    [Test]
    public async Task ArchiveCopyService_SkippedSelfSourceProfile_FallsBackToPrimaryForManaged()
    {
        var dbPath = Path.Combine(_root, "paused-source.db");
        var factory = new TestSqliteFactory(dbPath);
        using (var db = factory.CreateDbContext())
            db.Database.EnsureCreated();
        var settings = new SettingsStore(factory);
        await settings.SetAsync("music_path", _music);
        await settings.SetAsync("archive_path", _archive);
        await settings.SetAsync("playlist_folders", "true");
        var downloadFolder = Path.Combine(_archive, "Archive Playlist");
        Directory.CreateDirectory(downloadFolder);
        var primary = Path.Combine(downloadFolder, "song.mp3");
        File.WriteAllText(primary, "archive bytes");
        var managedRoot = Path.Combine(_root, "jellyfin");

        using (var db = factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "same-archive", Name = "Main Archive",
                RootPath = _archive, Format = "auto",
            });
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "managed", Name = "Jellyfin Music",
                RootPath = managedRoot, Format = "auto",
                ManagedBy = "jellyfin:1", AlwaysInclude = true,
                HardLink = true, SourceProfileId = "same-archive",
            });
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-archive",
                Name = "Archive Playlist",
                SourceUrl = "https://example.com/archive",
                TargetDirectory = _archive,
                UsePlaylistSubfolder = true,
                PublishToMediaServer = true,
                ArchiveProfileIds = "[\"same-archive\"]",
                ArchiveEnabled = true,
            });
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded", PlaylistEntityId = "pl-archive",
            });
            db.SaveChanges();
        }

        var service = new ArchiveCopyService(
            factory, settings, NullLogger<ArchiveCopyService>.Instance);
        using (var db = factory.CreateDbContext())
        {
            var track = db.Tracks.Single();
            var result = await service.ArchiveExtraCopiesDetailedAsync(
                track, db, ct: CancellationToken.None);

            var managedFolder = Path.Combine(managedRoot, "Archive Playlist");
            var managedFile = Directory.Exists(managedFolder)
                ? Directory.GetFiles(managedFolder).SingleOrDefault()
                : null;
            Assert.Multiple(() =>
            {
                Assert.That(result.Applied, Is.True,
                    "the managed Jellyfin link still ran");
                Assert.That(Directory.Exists(Path.Combine(downloadFolder, "Archive Playlist")), Is.False,
                    "self-archive wrote no duplicate copy");
                Assert.That(managedFile, Is.Not.Null);
                Assert.That(managedFile, Does.EndWith("song.mp3"));
                Assert.That(File.ReadAllText(managedFile!), Is.EqualTo("archive bytes"),
                    "the managed link fell back to the primary archive bytes");
            });
            var copy = db.TrackArchiveCopies.Single(row => row.ProfileId == "managed");
            Assert.That(copy.Path, Is.EqualTo(managedFile));
            Assert.That(copy.Warning, Is.Null);
        }
    }
}
