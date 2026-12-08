using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public class PlaylistFileMoverTests
{
    private string _root = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private SettingsStore _settings = null!;
    private ArchiveCopyService _archiveCopies = null!;
    private PlaylistFileMover _mover = null!;

    [SetUp]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-pl-move-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "move.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        _settings = new SettingsStore(_factory);
        _archiveCopies = new ArchiveCopyService(
            _factory, _settings, NullLogger<ArchiveCopyService>.Instance);
        _mover = new PlaylistFileMover(
            _factory,
            new HardLinkService(),
            _archiveCopies,
            new DataChangeTracker(),
            NullLogger<PlaylistFileMover>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public void FileMove_MoveVerifiedAcrossDevices_MovesCleanlyWithoutLeavingTempFiles()
    {
        var srcDir = Path.Combine(_root, "src");
        var dstDir = Path.Combine(_root, "dst");
        Directory.CreateDirectory(srcDir);
        var src = Path.Combine(srcDir, "track.flac");
        var dst = Path.Combine(dstDir, "track.flac");
        var bytes = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(src, bytes);

        FileMove.MoveVerifiedAcrossDevices(src, dst);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(src), Is.False);
            Assert.That(File.Exists(dst), Is.True);
            Assert.That(File.ReadAllBytes(dst), Is.EqualTo(bytes));
            Assert.That(Directory.GetFiles(dstDir, "*.mb-move-*"), Is.Empty);
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_UnsharedFilesMove_AndEmptyOldFolderCleanedUp()
    {
        var oldFolder = Path.Combine(_root, "music", "Old Mix");
        var newFolder = Path.Combine(_root, "music", "New Mix");
        Directory.CreateDirectory(oldFolder);
        var songPath = Path.Combine(oldFolder, "song.mp3");
        File.WriteAllText(songPath, "audio-bytes");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-1",
                Name = "Old Mix",
                SourceUrl = "stub:1",
                TargetDirectory = Path.Combine(_root, "music"),
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m1", Title = "Song", Artist = "A",
                        DownloadStatus = "downloaded", CurrentPath = songPath,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var count = await _mover.CountMovableTracksAsync("pl-1", oldFolder);
        Assert.That(count, Is.EqualTo(1));

        var result = await _mover.MovePlaylistFilesAsync(
            "pl-1", oldFolder, newFolder, "Old Mix", "New Mix", moveFiles: true);

        var expected = Path.Combine(newFolder, "song.mp3");
        await using var check = await _factory.CreateDbContextAsync();
        var updatedTrack = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Moved, Is.EqualTo(1));
            Assert.That(result.Failed, Is.EqualTo(0));
            Assert.That(File.Exists(songPath), Is.False);
            Assert.That(Directory.Exists(oldFolder), Is.False, "empty old folder was cleaned up");
            Assert.That(File.Exists(expected), Is.True);
            Assert.That(updatedTrack.CurrentPath, Is.EqualTo(expected));
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_SharedFile_NeverMovedOutFromUnderOtherPlaylist()
    {
        var oldFolder = Path.Combine(_root, "music", "Playlist A");
        var newFolder = Path.Combine(_root, "archive", "Playlist A");
        Directory.CreateDirectory(oldFolder);
        var sharedPath = Path.Combine(oldFolder, "shared.flac");
        File.WriteAllText(sharedPath, "shared-flac-bytes");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-a", Name = "Playlist A", SourceUrl = "stub:a",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        Id = 1, MelodyId = "m-shared", Title = "Shared", Artist = "A",
                        DownloadStatus = "downloaded", CurrentPath = sharedPath,
                    },
                },
            });
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-b", Name = "Playlist B", SourceUrl = "stub:b",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        Id = 2, MelodyId = "m-shared", Title = "Shared", Artist = "A",
                        DownloadStatus = "downloaded", CurrentPath = sharedPath,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var result = await _mover.MovePlaylistFilesAsync(
            "pl-a", oldFolder, newFolder, "Playlist A", "Playlist A", moveFiles: true);

        var movedDest = Path.Combine(newFolder, "shared.flac");
        await using var check = await _factory.CreateDbContextAsync();
        var trackA = await check.Tracks.AsNoTracking().SingleAsync(t => t.PlaylistEntityId == "pl-a");
        var trackB = await check.Tracks.AsNoTracking().SingleAsync(t => t.PlaylistEntityId == "pl-b");
        Assert.Multiple(() =>
        {
            Assert.That(result.CopiedShared, Is.EqualTo(1));
            Assert.That(result.Moved, Is.EqualTo(0));
            Assert.That(File.Exists(sharedPath), Is.True,
                "shared file remains at original path for Playlist B");
            Assert.That(File.Exists(movedDest), Is.True,
                "Playlist A receives a hardlink or verified copy at the new folder");
            Assert.That(File.ReadAllText(movedDest), Is.EqualTo("shared-flac-bytes"));
            Assert.That(trackA.CurrentPath, Is.EqualTo(movedDest));
            Assert.That(trackB.CurrentPath, Is.EqualTo(sharedPath));
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_LeaveBehind_KeepsFiles_AndStillRenamesSyncJobs()
    {
        var oldFolder = Path.Combine(_root, "music", "Old Name");
        var newFolder = Path.Combine(_root, "music", "New Name");
        Directory.CreateDirectory(oldFolder);
        var songPath = Path.Combine(oldFolder, "song.mp3");
        File.WriteAllText(songPath, "bytes");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-1", Name = "New Name", SourceUrl = "stub:1",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m1", Title = "Song", Artist = "A",
                        DownloadStatus = "downloaded", CurrentPath = songPath,
                    },
                },
            });
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "job-1",
                Name = "Old Name -> Jellyfin",
                SourceId = "pl-1",
            });
            await db.SaveChangesAsync();
        }

        var result = await _mover.MovePlaylistFilesAsync(
            "pl-1", oldFolder, newFolder, "Old Name", "New Name", moveFiles: false);

        await using var check = await _factory.CreateDbContextAsync();
        var job = await check.SyncJobs.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Moved, Is.EqualTo(0));
            Assert.That(result.SyncJobsRenamed, Is.EqualTo(1));
            Assert.That(File.Exists(songPath), Is.True, "file stayed put when leave behind chosen");
            Assert.That(job.Name, Is.EqualTo("New Name -> Jellyfin"));
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_Rename_MovesPlaylistLayoutArchiveSubfolder()
    {
        var archiveRoot = Path.Combine(_root, "archive-opus");
        var oldArchSub = Path.Combine(archiveRoot, "Old Title");
        Directory.CreateDirectory(oldArchSub);
        var archFile = Path.Combine(oldArchSub, "song.opus");
        File.WriteAllText(archFile, "opus-bytes");
        var oldPrimary = Path.Combine(_root, "music", "Old Title");
        var newPrimary = Path.Combine(_root, "music", "New Title");
        Directory.CreateDirectory(oldPrimary);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "prof-1", Name = "Opus", RootPath = archiveRoot,
                Format = "opus:128", Layout = ArchiveProfileLayouts.Playlist, Enabled = true,
            });
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-1", Name = "New Title", SourceUrl = "stub:1",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        Id = 10, MelodyId = "m1", Title = "Song", Artist = "A",
                        DownloadStatus = "downloaded",
                    },
                },
            });
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = 10, ProfileId = "prof-1", Path = archFile, SizeBytes = 10,
            });
            await db.SaveChangesAsync();
        }

        var result = await _mover.MovePlaylistFilesAsync(
            "pl-1", oldPrimary, newPrimary, "Old Title", "New Title", moveFiles: true);

        var expectedArch = Path.Combine(archiveRoot, "New Title", "song.opus");
        await using var check = await _factory.CreateDbContextAsync();
        var copy = await check.TrackArchiveCopies.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.ArchiveMoved, Is.EqualTo(1));
            Assert.That(File.Exists(archFile), Is.False);
            Assert.That(Directory.Exists(oldArchSub), Is.False);
            Assert.That(File.Exists(expectedArch), Is.True);
            Assert.That(copy.Path, Is.EqualTo(expectedArch));
        });
    }
}
