using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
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

    /// <summary>Silence MP3 recipe shared with the scanner tests: TagLib parses it as audio.</summary>
    private static byte[] SilenceMp3()
    {
        var id3Header = new byte[] { 0x49, 0x44, 0x33, 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        var fileBytes = new byte[id3Header.Length + frame.Length * 40];
        Array.Copy(id3Header, fileBytes, id3Header.Length);
        for (var i = 0; i < 40; i++)
            Array.Copy(frame, 0, fileBytes, id3Header.Length + frame.Length * i, frame.Length);
        return fileBytes;
    }

    [Test]
    public async Task MovePlaylistFilesAsync_EmptyFolderCleanup_KeepsUnrelatedEmptySubfolders()
    {
        var oldFolder = Path.Combine(_root, "music", "Old Mix");
        var newFolder = Path.Combine(_root, "music", "New Mix");
        Directory.CreateDirectory(oldFolder);
        var songPath = Path.Combine(oldFolder, "song.mp3");
        File.WriteAllText(songPath, "audio-bytes");
        var unrelatedEmpty = Path.Combine(oldFolder, "Other Playlist");
        Directory.CreateDirectory(unrelatedEmpty);
        var keptDir = Path.Combine(oldFolder, "Kept");
        Directory.CreateDirectory(keptDir);
        var keptFile = Path.Combine(keptDir, "keep.txt");
        File.WriteAllText(keptFile, "not ours");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-1", Name = "Old Mix", SourceUrl = "stub:1",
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

        await _mover.MovePlaylistFilesAsync(
            "pl-1", oldFolder, newFolder, "Old Mix", "New Mix", moveFiles: true);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(newFolder, "song.mp3")), Is.True);
            Assert.That(Directory.Exists(unrelatedEmpty), Is.True,
                "an empty subfolder this move did not empty stays put");
            Assert.That(File.Exists(keptFile), Is.True);
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_FileReferencedAsOtherPlaylistsArchiveCopy_IsNotMoved()
    {
        var oldFolder = Path.Combine(_root, "music", "Playlist A");
        var newFolder = Path.Combine(_root, "elsewhere", "Playlist A");
        Directory.CreateDirectory(oldFolder);
        var sharedPath = Path.Combine(oldFolder, "shared.flac");
        File.WriteAllText(sharedPath, "shared-bytes");
        var otherPath = Path.Combine(_root, "music", "Playlist B", "own.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(otherPath)!);
        File.WriteAllText(otherPath, "own-bytes");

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
                        Id = 2, MelodyId = "m-own", Title = "Own", Artist = "A",
                        DownloadStatus = "downloaded", CurrentPath = otherPath,
                        ArchivePath = sharedPath,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var result = await _mover.MovePlaylistFilesAsync(
            "pl-a", oldFolder, newFolder, "Playlist A", "Playlist A", moveFiles: true);

        var dest = Path.Combine(newFolder, "shared.flac");
        await using var check = await _factory.CreateDbContextAsync();
        var trackB = await check.Tracks.AsNoTracking().SingleAsync(t => t.PlaylistEntityId == "pl-b");
        Assert.Multiple(() =>
        {
            Assert.That(result.CopiedShared, Is.EqualTo(1));
            Assert.That(result.Moved, Is.EqualTo(0));
            Assert.That(File.Exists(sharedPath), Is.True,
                "the archive copy of the other playlist was not moved away");
            Assert.That(File.Exists(dest), Is.True);
            Assert.That(trackB.ArchivePath, Is.EqualTo(sharedPath));
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_RenameSharedArchiveCopy_LinksInsteadOfMoving()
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
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-2", Name = "Other", SourceUrl = "stub:2",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        Id = 20, MelodyId = "m1", Title = "Song", Artist = "A",
                        DownloadStatus = "downloaded",
                    },
                },
            });
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = 10, ProfileId = "prof-1", Path = archFile, SizeBytes = 10,
            });
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = 20, ProfileId = "prof-1", Path = archFile, SizeBytes = 10,
            });
            await db.SaveChangesAsync();
        }

        var result = await _mover.MovePlaylistFilesAsync(
            "pl-1", oldPrimary, newPrimary, "Old Title", "New Title", moveFiles: true);

        var expectedArch = Path.Combine(archiveRoot, "New Title", "song.opus");
        await using var check = await _factory.CreateDbContextAsync();
        var copyMine = await check.TrackArchiveCopies.AsNoTracking().SingleAsync(c => c.TrackId == 10);
        var copyOther = await check.TrackArchiveCopies.AsNoTracking().SingleAsync(c => c.TrackId == 20);
        Assert.Multiple(() =>
        {
            Assert.That(result.ArchiveMoved, Is.EqualTo(1));
            Assert.That(File.Exists(archFile), Is.True,
                "the shared archive file stays for the other playlist");
            Assert.That(File.Exists(expectedArch), Is.True);
            Assert.That(copyMine.Path, Is.EqualTo(expectedArch));
            Assert.That(copyOther.Path, Is.EqualTo(archFile));
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_UpgradeableTrack_CountsAndMoves()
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
                Id = "pl-1", Name = "Old Mix", SourceUrl = "stub:1",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m1", Title = "Song", Artist = "A",
                        DownloadStatus = "upgradeable", CurrentPath = songPath,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var count = await _mover.CountMovableTracksAsync("pl-1", oldFolder);
        var result = await _mover.MovePlaylistFilesAsync(
            "pl-1", oldFolder, newFolder, "Old Mix", "New Mix", moveFiles: true);

        var expected = Path.Combine(newFolder, "song.mp3");
        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(count, Is.EqualTo(1), "an upgradeable file in the folder counts as movable");
            Assert.That(result.Moved, Is.EqualTo(1));
            Assert.That(File.Exists(expected), Is.True);
            Assert.That(track.CurrentPath, Is.EqualTo(expected));
            Assert.That(track.DownloadStatus, Is.EqualTo("upgradeable"),
                "moving does not settle the quality question");
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_RetryAfterPartialMove_AdoptsDestinationByTag()
    {
        var oldFolder = Path.Combine(_root, "music", "Old Mix");
        var newFolder = Path.Combine(_root, "music", "New Mix");
        Directory.CreateDirectory(newFolder);
        var candidate = Path.Combine(newFolder, "song.mp3");
        File.WriteAllBytes(candidate, SilenceMp3());
        TaglibHelper.WriteMelodyId(candidate, "m1");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-1", Name = "Old Mix", SourceUrl = "stub:1",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m1", Title = "Song", Artist = "A",
                        DownloadStatus = "downloaded",
                        CurrentPath = Path.Combine(oldFolder, "song.mp3"),
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var result = await _mover.MovePlaylistFilesAsync(
            "pl-1", oldFolder, newFolder, "Old Mix", "New Mix", moveFiles: true);

        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Moved, Is.EqualTo(1), "the interrupted move is finished on retry");
            Assert.That(result.Skipped, Is.EqualTo(0));
            Assert.That(track.CurrentPath, Is.EqualTo(candidate));
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_RetrySharedLinkAlreadyAtDestination_ReusesIt()
    {
        var oldFolder = Path.Combine(_root, "music", "Playlist A");
        var newFolder = Path.Combine(_root, "elsewhere", "Playlist A");
        Directory.CreateDirectory(oldFolder);
        Directory.CreateDirectory(newFolder);
        var sharedPath = Path.Combine(oldFolder, "shared.flac");
        File.WriteAllText(sharedPath, "shared-bytes");
        var candidate = Path.Combine(newFolder, "shared.flac");
        new HardLinkService().Create(candidate, sharedPath);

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

        await using var check = await _factory.CreateDbContextAsync();
        var trackA = await check.Tracks.AsNoTracking().SingleAsync(t => t.PlaylistEntityId == "pl-a");
        Assert.Multiple(() =>
        {
            Assert.That(result.CopiedShared, Is.EqualTo(1));
            Assert.That(trackA.CurrentPath, Is.EqualTo(candidate),
                "the link from the interrupted attempt is reused");
            Assert.That(Directory.GetFiles(newFolder), Has.Exactly(1).Items,
                "no numbered duplicate is created");
            Assert.That(File.Exists(sharedPath), Is.True);
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_DestinationOccupiedByDifferentSong_TakesNumberedVariant()
    {
        var oldFolder = Path.Combine(_root, "music", "Old Mix");
        var newFolder = Path.Combine(_root, "music", "New Mix");
        Directory.CreateDirectory(oldFolder);
        Directory.CreateDirectory(newFolder);
        var songPath = Path.Combine(oldFolder, "song.mp3");
        File.WriteAllText(songPath, "mine");
        var occupant = Path.Combine(newFolder, "song.mp3");
        File.WriteAllText(occupant, "someone else");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-1", Name = "Old Mix", SourceUrl = "stub:1",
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

        await _mover.MovePlaylistFilesAsync(
            "pl-1", oldFolder, newFolder, "Old Mix", "New Mix", moveFiles: true);

        var numbered = Path.Combine(newFolder, "song (2).mp3");
        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(occupant), Is.EqualTo("someone else"),
                "an occupied destination is never overwritten");
            Assert.That(File.ReadAllText(numbered), Is.EqualTo("mine"));
            Assert.That(track.CurrentPath, Is.EqualTo(numbered));
        });
    }

    [Test]
    public async Task MovePlaylistFilesAsync_CancelledMidMove_RowsPointAtFilesThatMoved()
    {
        var oldFolder = Path.Combine(_root, "music", "Old Mix");
        var newFolder = Path.Combine(_root, "music", "New Mix");
        Directory.CreateDirectory(oldFolder);
        Directory.CreateDirectory(newFolder);
        for (var i = 0; i < 300; i++)
            File.WriteAllText(Path.Combine(oldFolder, $"song{i}.mp3"), "bytes-" + i);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var playlist = new PlaylistEntity
            {
                Id = "pl-1", Name = "Old Mix", SourceUrl = "stub:1",
                Tracks = new List<TrackEntity>(),
            };
            for (var i = 0; i < 300; i++)
            {
                playlist.Tracks.Add(new TrackEntity
                {
                    MelodyId = "m" + i, Title = "Song " + i, Artist = "A", Position = i,
                    DownloadStatus = "downloaded",
                    CurrentPath = Path.Combine(oldFolder, $"song{i}.mp3"),
                });
            }
            db.Playlists.Add(playlist);
            await db.SaveChangesAsync();
        }

        using var cts = new CancellationTokenSource();
        using var watcher = new FileSystemWatcher(newFolder)
        {
            Filter = "*.mp3",
            EnableRaisingEvents = true,
        };
        watcher.Created += (_, _) => cts.Cancel();

        try
        {
            await _mover.MovePlaylistFilesAsync(
                "pl-1", oldFolder, newFolder, "Old Mix", "New Mix", moveFiles: true, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // The cancel is the point of the test: the rows must still agree with disk.
        }

        await using var check = await _factory.CreateDbContextAsync();
        var tracks = await check.Tracks.AsNoTracking().ToListAsync();
        var movedCount = 0;
        foreach (var track in tracks)
        {
            var dest = Path.Combine(newFolder, $"song{track.Position}.mp3");
            if (!File.Exists(dest)) continue;
            movedCount++;
            Assert.That(track.CurrentPath, Is.EqualTo(dest),
                $"track {track.Position} file moved but its row still points at the old path");
        }
        Assert.That(movedCount, Is.GreaterThan(0), "the watcher saw the move start");
    }

    [Test]
    public void FileMove_MoveVerifiedAcrossDevices_ToAnotherFilesystem_KeepsBytes()
    {
        var srcDir = Path.Combine(_root, "src");
        Directory.CreateDirectory(srcDir);
        var src = Path.Combine(srcDir, "track.flac");
        var bytes = Enumerable.Range(0, 100_000).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(src, bytes);

        var shm = "/dev/shm";
        var useShm = OperatingSystem.IsLinux() && Directory.Exists(shm);
        var dstDir = useShm
            ? Path.Combine(shm, $"mb-move-{Guid.NewGuid():N}")
            : Path.Combine(_root, "dst");
        Directory.CreateDirectory(dstDir);
        try
        {
            var dst = Path.Combine(dstDir, "track.flac");
            FileMove.MoveVerifiedAcrossDevices(src, dst);

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(src), Is.False);
                Assert.That(File.ReadAllBytes(dst), Is.EqualTo(bytes));
                Assert.That(Directory.GetFiles(dstDir, "*.mb-move-*"), Is.Empty);
            });
        }
        finally
        {
            try { Directory.Delete(dstDir, recursive: true); } catch { /* best effort */ }
        }
    }
}
