using System.Data.Common;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MelodyBridge.Tests.Services;

/// <summary>
/// Playlist deletion against real SQLite files and a real filesystem. The
/// tests read every row back from a fresh context, and hardlinks are made
/// with the same OS service production uses.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class PlaylistDeletionServiceTests
{
    private string _root = null!;
    private string _music = null!;
    private string _archive = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private SettingsStore _settings = null!;
    private PlaylistDeletionService _service = null!;

    [SetUp]
    public async Task Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-delplan-{Guid.NewGuid():N}");
        _music = Path.Combine(_root, "music");
        _archive = Path.Combine(_root, "archive");
        Directory.CreateDirectory(_music);
        Directory.CreateDirectory(_archive);
        _dbPath = Path.Combine(_root, "library.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        _settings = new SettingsStore(_factory);
        await _settings.SetAsync("music_path", _music);
        await _settings.SetAsync("archive_path", _archive);
        await _settings.SetAsync("playlist_folders", "true");
        _service = new PlaylistDeletionService(
            _factory, _settings, new HardLinkService());
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string Write(string relative, string text = "audio")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private void SeedPlaylist(string id, string name, string? target, params TrackEntity[] tracks)
    {
        using var db = _factory.CreateDbContext();
        var playlist = new PlaylistEntity
        {
            Id = id,
            Name = name,
            SourceUrl = $"https://example.com/{id}",
            TargetDirectory = target,
            ArchiveEnabled = false,
            ArchiveProfileIds = "[]",
        };
        foreach (var track in tracks)
        {
            track.PlaylistEntityId = id;
            playlist.Tracks.Add(track);
        }
        db.Playlists.Add(playlist);
        db.SaveChanges();
    }

    /// <summary>
    /// A service that runs the hook when its plan reads SyncJobs, after
    /// transfer targets are assigned and before the delete loop runs them.
    /// That is the window in which another pass can give the dependent row
    /// its own file.
    /// </summary>
    private PlaylistDeletionService ServiceWithPlanHook(Action afterPlan)
        => new(
            new HookedSqliteFactory(_dbPath, new PlanWindowHook(afterPlan)),
            _settings,
            new HardLinkService());

    [Test]
    public async Task Delete_WithoutFileChoices_RemovesRowsCopiesAndClaims_AndKeepsFiles()
    {
        var primary = Write("music/Playlist A/song.mp3");
        var archive = Write("archive/Playlist A/song.mp3", "archive");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1",
                Title = "Song",
                CurrentPath = primary,
                ArchivePath = archive,
                FileSizeBytes = 10,
                DownloadStatus = "downloaded",
            });
        int trackId;
        using (var db = _factory.CreateDbContext())
        {
            trackId = db.Tracks.Single().Id;
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = trackId,
                ProfileId = "profile-1",
                Path = Write("archive/profile/Playlist A/song.opus", "copy"),
            });
            db.PlaylistTrackSources.Add(new PlaylistTrackSourceEntity
            {
                TrackId = trackId,
                PlaylistSourceId = "source-1",
                ExternalId = "ext-1",
            });
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "job-1",
                Name = "Living room",
                SourceId = "pl-a",
                OutputTarget = "M3uFile",
            });
            db.SaveChanges();
        }

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(false, false));

        Assert.That(result.Removed, Is.True);
        Assert.That(result.DeletedFiles, Is.Zero);
        Assert.That(File.Exists(primary), Is.True);
        Assert.That(File.Exists(archive), Is.True);
        using var check = _factory.CreateDbContext();
        Assert.Multiple(() =>
        {
            Assert.That(check.Playlists.Count(), Is.Zero);
            Assert.That(check.Tracks.Count(), Is.Zero);
            Assert.That(check.TrackArchiveCopies.Count(), Is.Zero,
                "archive copy rows never outlive their track");
            Assert.That(check.PlaylistTrackSources.Count(), Is.Zero,
                "source claims never outlive their track");
            Assert.That(check.SyncJobs.Count(), Is.EqualTo(1),
                "the sync job stays for the user to repoint");
        });
    }

    [Test]
    public async Task Plan_SeparatesPrimaryAndArchiveFiles_AndCountsSyncJobs()
    {
        var primary = Write("music/Playlist A/one.mp3");
        var archive = Write("archive/Playlist A/one.mp3");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "One", CurrentPath = primary,
                ArchivePath = archive, FileSizeBytes = 4, DownloadStatus = "downloaded",
            });
        using (var db = _factory.CreateDbContext())
        {
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "job-1", Name = "Living room", SourceId = "pl-a", OutputTarget = "M3uFile",
            });
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "job-2", Name = "Kitchen", SourceId = "pl-a", OutputTarget = "M3uFile",
            });
            db.SaveChanges();
        }

        var plan = await _service.PlanAsync("pl-a");

        Assert.That(plan, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(plan!.TrackCount, Is.EqualTo(1));
            Assert.That(plan.PrimaryFileCount, Is.EqualTo(1));
            Assert.That(plan.ArchiveFileCount, Is.EqualTo(1));
            Assert.That(plan.SyncJobNames, Is.EqualTo(new[] { "Kitchen", "Living room" }));
            Assert.That(plan.Files.Count(file => file.IsArchive), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Delete_ArchiveChoice_RemovesNamedCopy_NotThePrimary()
    {
        var primary = Write("music/Playlist A/song.mp3");
        var copy = Write("archive/Opus/Playlist A/song.opus", "copy");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                FileSizeBytes = 6, DownloadStatus = "downloaded",
            });
        using (var db = _factory.CreateDbContext())
        {
            var trackId = db.Tracks.Single().Id;
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "profile-1", Name = "Portable Opus",
                RootPath = Path.Combine(_archive, "Opus"), Format = "opus:160",
            });
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = trackId, ProfileId = "profile-1", Path = copy, SizeBytes = 5,
            });
            db.SaveChanges();
        }

        var plan = await _service.PlanAsync("pl-a");
        Assert.That(plan!.ArchiveProfileNames, Is.EqualTo(new[] { "Portable Opus" }));

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(false, true));

        Assert.That(result.DeletedFiles, Is.EqualTo(1));
        Assert.That(File.Exists(copy), Is.False, "the selected archive copy goes");
        Assert.That(File.Exists(primary), Is.True, "the unselected primary stays");
    }

    [Test]
    public async Task HardlinkedName_IsRemoved_WithoutClaimingFreedBytes()
    {
        var primary = Write("music/Playlist A/song.mp3", "shared bytes");
        var other = Path.Combine(_root, "music", "Playlist B", "song.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        new HardLinkService().Create(other, primary);
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                FileSizeBytes = 11, DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = other,
                FileSizeBytes = 11, DownloadStatus = "downloaded",
            });

        var plan = await _service.PlanAsync("pl-a");
        Assert.Multiple(() =>
        {
            Assert.That(plan!.HardlinkCount, Is.EqualTo(1));
            Assert.That(plan.EstimatedFreeBytes, Is.Zero,
                "a second name frees no bytes");
        });

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(true, false));

        Assert.Multiple(() =>
        {
            Assert.That(result.DeletedFiles, Is.EqualTo(1));
            Assert.That(File.Exists(primary), Is.False, "this playlist's name goes");
            Assert.That(File.Exists(other), Is.True, "the other name keeps the bytes");
        });
    }

    [Test]
    public async Task LastCopy_ForAnotherPlaylistRow_TransfersOwnership()
    {
        var primary = Write("music/Playlist A/song.mp3", "only bytes");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                FileSizeBytes = 10, DownloadStatus = "downloaded",
                Isrc = "NL-B93-11-00460",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "pending",
                Warning = "file missing", DownloadError = "gone",
            });

        var plan = await _service.PlanAsync("pl-a");
        Assert.That(plan!.TransferCount, Is.EqualTo(1));
        Assert.That(plan.EstimatedFreeBytes, Is.Zero,
            "a transferred file is not free space");

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(true, false));

        using var db = _factory.CreateDbContext();
        var kept = db.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        Assert.Multiple(() =>
        {
            Assert.That(result.TransferredFiles, Is.EqualTo(1));
            Assert.That(File.Exists(primary), Is.True, "the only copy stays");
            Assert.That(kept.CurrentPath, Is.EqualTo(primary));
            Assert.That(kept.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(kept.Warning, Is.Null);
            Assert.That(kept.DownloadError, Is.Null);
        });
    }

    [Test]
    public async Task ExactSharedPath_IsNeverDeleted()
    {
        var shared = Write("music/shared.mp3");
        SeedPlaylist("pl-a", "Playlist A", _music,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = shared,
                FileSizeBytes = 5, DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", _music,
            new TrackEntity
            {
                MelodyId = "mb-2", Title = "Other", CurrentPath = shared,
                FileSizeBytes = 5, DownloadStatus = "downloaded",
            });

        var plan = await _service.PlanAsync("pl-a");
        Assert.That(plan!.Files.Single().ExactShared, Is.True);

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(true, false));

        Assert.That(result.DeletedFiles, Is.Zero);
        Assert.That(File.Exists(shared), Is.True);
    }

    [Test]
    public async Task LastNamedArchiveCopy_ForAnotherRow_TransfersTheCopyRow()
    {
        var copy = Write("archive/profile/song.opus", "only copy");
        SeedPlaylist("pl-a", "Playlist A", _music,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", _music,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "pending",
            });
        using (var db = _factory.CreateDbContext())
        {
            var trackA = db.Tracks.Single(track => track.PlaylistEntityId == "pl-a");
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = trackA.Id, ProfileId = "profile-1", Path = copy,
            });
            db.SaveChanges();
        }

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(false, true));

        using var check = _factory.CreateDbContext();
        var kept = check.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        var keptCopy = check.TrackArchiveCopies.Single(row => row.TrackId == kept.Id);
        Assert.Multiple(() =>
        {
            Assert.That(result.TransferredFiles, Is.EqualTo(1));
            Assert.That(File.Exists(copy), Is.True);
            Assert.That(keptCopy.Path, Is.EqualTo(copy));
            Assert.That(keptCopy.ProfileId, Is.EqualTo("profile-1"));
            Assert.That(kept.DownloadStatus, Is.EqualTo("pending"),
                "an archive-only transfer never completes the dependent row");
            Assert.That(kept.CurrentPath, Is.Null,
                "the archive copy is not a usable primary file");
        });
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task PartialDeleteFailure_RemovesRows_ReportsFailedPath()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("the directory permission trick needs a POSIX filesystem");
        var folder = Path.Combine(_root, "locked");
        Directory.CreateDirectory(folder);
        var primary = Path.Combine(folder, "song.mp3");
        File.WriteAllText(primary, "bytes");
        var copy = Write("archive/profile/song.opus", "copy");
        SeedPlaylist("pl-a", "Playlist A", folder,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded",
            });
        using (var db = _factory.CreateDbContext())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = db.Tracks.Single().Id, ProfileId = "profile-1", Path = copy,
            });
            db.SaveChanges();
        }
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = await _service.DeleteAsync(
                "pl-a", new PlaylistDeleteOptions(true, false));

            Assert.Multiple(() =>
            {
                Assert.That(result.Removed, Is.True);
                Assert.That(result.FailedPaths, Does.Contain(primary));
                Assert.That(File.Exists(primary), Is.True, "a failed delete keeps the file");
            });
            using var db = _factory.CreateDbContext();
            Assert.Multiple(() =>
            {
                Assert.That(db.Playlists.Count(), Is.Zero,
                    "the rows still go; the file becomes a leftover");
                Assert.That(db.TrackArchiveCopies.Count(), Is.Zero,
                    "a failed primary delete leaves no stale copy row");
            });
        }
        finally
        {
            File.SetUnixFileMode(folder,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task EmptyChildFolders_ArePruned_RootsAndScanLocationsStay()
    {
        var folder = Path.Combine(_music, "Playlist A");
        var primary = Write("music/Playlist A/Artist/Album/song.mp3");
        SeedPlaylist("pl-a", "Playlist A", folder,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded",
            });

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(true, false));

        Assert.Multiple(() =>
        {
            Assert.That(result.PrunedFolders, Is.GreaterThanOrEqualTo(2),
                "Album and Artist were created for this playlist");
            Assert.That(Directory.Exists(Path.Combine(folder, "Artist")), Is.False);
            Assert.That(Directory.Exists(folder), Is.False);
            Assert.That(Directory.Exists(_music), Is.True, "the music root stays");
            Assert.That(Directory.Exists(_archive), Is.True, "the archive root stays");
        });
    }

    [Test]
    public async Task ScanLocation_AndSharedPlaylistFolder_AreNeverPruned()
    {
        var folder = Path.Combine(_music, "Shared");
        var primary = Write("music/Shared/Artist/song.mp3");
        SeedPlaylist("pl-a", "Playlist A", folder,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", folder);
        using (var db = _factory.CreateDbContext())
        {
            foreach (var p in db.Playlists.Where(x => x.Id == "pl-a" || x.Id == "pl-b"))
                p.UsePlaylistSubfolder = false;
            db.ScanLocations.Add(new ScanLocationEntity { Path = folder });
            db.SaveChanges();
        }

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(true, false));

        Assert.Multiple(() =>
        {
            Assert.That(result.PrunedFolders, Is.EqualTo(1),
                "the empty Artist folder goes");
            Assert.That(Directory.Exists(Path.Combine(folder, "Artist")), Is.False);
            Assert.That(Directory.Exists(folder), Is.True,
                "the shared folder and scan location stay");
        });
    }

    [Test]
    public async Task BuiltInPlaylist_CannotBePlannedOrDeleted()
    {
        SeedPlaylist(SystemPlaylists.DownloadsId, "Downloads", _music);
        using (var db = _factory.CreateDbContext())
        {
            db.Playlists.Single().IsSystemDownloads = true;
            db.SaveChanges();
        }
        var plan = await _service.PlanAsync(SystemPlaylists.DownloadsId);
        var result = await _service.DeleteAsync(
            SystemPlaylists.DownloadsId, new PlaylistDeleteOptions(true, true));

        Assert.That(plan, Is.Null);
        Assert.That(result.Removed, Is.False);
        using var check = _factory.CreateDbContext();
        Assert.That(check.Playlists.Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task UnselectedArchive_DoesNotBlockTheSelectedPrimaryTransfer()
    {
        var primary = Write("music/Playlist A/song.mp3", "primary bytes");
        var archive = Write("archive/profile/song.opus", "archive bytes");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "pending",
            });
        using (var db = _factory.CreateDbContext())
        {
            var trackA = db.Tracks.Single(track => track.PlaylistEntityId == "pl-a");
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = trackA.Id, ProfileId = "profile-1", Path = archive,
            });
            db.SaveChanges();
        }

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(true, false));

        using var check = _factory.CreateDbContext();
        var kept = check.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        Assert.Multiple(() =>
        {
            Assert.That(result.TransferredFiles, Is.EqualTo(1));
            Assert.That(result.DeletedFiles, Is.Zero);
            Assert.That(File.Exists(primary), Is.True);
            Assert.That(kept.CurrentPath, Is.EqualTo(primary),
                "the last primary moved before the unselected archive was skipped");
            Assert.That(kept.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(File.Exists(archive), Is.True,
                "the unselected archive copy stays on disk");
            Assert.That(check.TrackArchiveCopies.Count(row => row.TrackId == kept.Id), Is.Zero);
        });
    }

    [Test]
    public async Task SelectedArchive_TransfersToTheDependentRow_WithoutCompletingIt()
    {
        var primary = Write("music/Playlist A/song.mp3", "primary bytes");
        var archive = Write("archive/profile/song.opus", "archive bytes");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "pending",
            });
        using (var db = _factory.CreateDbContext())
        {
            var trackA = db.Tracks.Single(track => track.PlaylistEntityId == "pl-a");
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = trackA.Id, ProfileId = "profile-1", Path = archive,
            });
            db.SaveChanges();
        }

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(false, true));

        using var check = _factory.CreateDbContext();
        var kept = check.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        var keptCopy = check.TrackArchiveCopies.Single(row => row.TrackId == kept.Id);
        Assert.Multiple(() =>
        {
            Assert.That(result.TransferredFiles, Is.EqualTo(1));
            Assert.That(File.Exists(primary), Is.True, "the unselected primary stays");
            Assert.That(keptCopy.Path, Is.EqualTo(archive),
                "the selected archive moved to the dependent row");
            Assert.That(kept.DownloadStatus, Is.EqualTo("pending"),
                "an archive copy alone does not complete the row");
            Assert.That(kept.CurrentPath, Is.Null);
        });
    }

    [Test]
    public async Task PrimaryTransfer_QualityMismatch_KeepsTheFilePendingForTheTarget()
    {
        var primary = Write("music/Playlist A/song.mp3", "mp3 bytes");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "pending",
            });
        using (var db = _factory.CreateDbContext())
        {
            db.Playlists.Single(playlist => playlist.Id == "pl-b").PreferredFormat = "flac";
            db.SaveChanges();
        }

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(true, false));

        using var check = _factory.CreateDbContext();
        var kept = check.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        Assert.Multiple(() =>
        {
            Assert.That(result.TransferredFiles, Is.EqualTo(1));
            Assert.That(File.Exists(primary), Is.True, "the incompatible file is kept");
            Assert.That(kept.CurrentPath, Is.EqualTo(primary),
                "the file stays owned by the dependent row");
            Assert.That(kept.DownloadStatus, Is.EqualTo("pending"),
                "an MP3 never satisfies a strict FLAC target");
            Assert.That(kept.Warning, Does.Contain("stays pending"));
            Assert.That(kept.Warning, Does.Contain("wants flac"));
        });
    }

    [Test]
    public async Task Transfer_RunsWhenBothDeleteChoicesAreOff()
    {
        var primary = Write("music/Playlist A/song.mp3", "only bytes");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "pending",
            });

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(false, false));

        using var check = _factory.CreateDbContext();
        var kept = check.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        Assert.Multiple(() =>
        {
            Assert.That(result.TransferredFiles, Is.EqualTo(1));
            Assert.That(File.Exists(primary), Is.True);
            Assert.That(kept.CurrentPath, Is.EqualTo(primary),
                "the promised last-copy move is not tied to a file delete choice");
            Assert.That(kept.DownloadStatus, Is.EqualTo("downloaded"));
        });
    }

    [Test]
    public async Task ExistingTargetArchive_IsNeverReplaced()
    {
        var archive = Write("archive/Playlist A/song.mp3", "source archive");
        var existing = Write("archive/Playlist B/song.mp3", "target archive");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", ArchivePath = archive,
                DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", ArchivePath = existing,
                DownloadStatus = "pending",
            });

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(false, true));

        using var check = _factory.CreateDbContext();
        var kept = check.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        Assert.Multiple(() =>
        {
            Assert.That(result.DeletedFiles, Is.EqualTo(1));
            Assert.That(File.Exists(archive), Is.False, "the selected source archive goes");
            Assert.That(File.Exists(existing), Is.True);
            Assert.That(kept.ArchivePath, Is.EqualTo(existing),
                "the dependent row keeps its own tracked archive");
            Assert.That(kept.DownloadStatus, Is.EqualTo("pending"));
        });
    }

    [Test]
    public async Task AlreadyOwnedPrimary_WithDeleteOn_RemovesTheRedundantFile()
    {
        var source = Write("music/Playlist A/song.mp3", "old bytes");
        var target = Path.Combine(_music, "Playlist B", "song.mp3");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = source,
                FileSizeBytes = 9, DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = target,
                DownloadStatus = "pending",
            });

        var service = ServiceWithPlanHook(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "new bytes");
        });

        var result = await service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(true, false));

        Assert.Multiple(() =>
        {
            Assert.That(result.Removed, Is.True);
            Assert.That(result.FailedPaths, Is.Empty,
                "a file with an owned copy is not a failure");
            Assert.That(result.DeletedFiles, Is.EqualTo(1));
            Assert.That(result.TransferredFiles, Is.Zero);
            Assert.That(File.Exists(source), Is.False, "the redundant file goes");
            Assert.That(File.Exists(target), Is.True, "the dependent row keeps its copy");
        });
        using var db = _factory.CreateDbContext();
        var kept = db.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        Assert.Multiple(() =>
        {
            Assert.That(kept.CurrentPath, Is.EqualTo(target));
            Assert.That(kept.DownloadStatus, Is.EqualTo("pending"),
                "no transfer completed the row; it already had its own file");
        });
    }

    [Test]
    public async Task AlreadyOwnedPrimary_WithDeleteOff_KeepsTheRedundantFile()
    {
        var source = Write("music/Playlist A/song.mp3", "old bytes");
        var target = Path.Combine(_music, "Playlist B", "song.mp3");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = source,
                FileSizeBytes = 9, DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = target,
                DownloadStatus = "pending",
            });

        var service = ServiceWithPlanHook(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "new bytes");
        });

        var result = await service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(false, false));

        Assert.Multiple(() =>
        {
            Assert.That(result.FailedPaths, Is.Empty);
            Assert.That(result.DeletedFiles, Is.Zero);
            Assert.That(result.TransferredFiles, Is.Zero);
            Assert.That(File.Exists(source), Is.True, "the unselected file stays");
            Assert.That(File.Exists(target), Is.True);
        });
    }

    [Test]
    public async Task AlreadyOwnedArchiveCopy_WithDeleteOn_RemovesTheRedundantFile()
    {
        var source = Write("archive/profile/song.opus", "old copy");
        var target = Path.Combine(_archive, "profile", "Playlist B", "song.opus");
        SeedPlaylist("pl-a", "Playlist A", _music,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", _music,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "pending",
            });
        using (var db = _factory.CreateDbContext())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = db.Tracks.Single(track => track.PlaylistEntityId == "pl-a").Id,
                ProfileId = "profile-1", Path = source,
            });
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = db.Tracks.Single(track => track.PlaylistEntityId == "pl-b").Id,
                ProfileId = "profile-1", Path = target,
            });
            db.SaveChanges();
        }

        var service = ServiceWithPlanHook(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, "new copy");
        });

        var result = await service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(false, true));

        Assert.Multiple(() =>
        {
            Assert.That(result.FailedPaths, Is.Empty);
            Assert.That(result.DeletedFiles, Is.EqualTo(1));
            Assert.That(result.TransferredFiles, Is.Zero);
            Assert.That(File.Exists(source), Is.False, "the redundant archive copy goes");
            Assert.That(File.Exists(target), Is.True);
        });
        using var check = _factory.CreateDbContext();
        var kept = check.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        var keptCopy = check.TrackArchiveCopies.Single(row => row.TrackId == kept.Id);
        Assert.Multiple(() =>
        {
            Assert.That(keptCopy.ProfileId, Is.EqualTo("profile-1"));
            Assert.That(keptCopy.Path, Is.EqualTo(target));
        });
    }

    [Test]
    public async Task Transfer_WithMissingSource_ReportsFailed()
    {
        var source = Write("music/Playlist A/song.mp3", "only bytes");
        SeedPlaylist("pl-a", "Playlist A", Path.Combine(_music, "Playlist A"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = source,
                DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", Path.Combine(_music, "Playlist B"),
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "pending",
            });

        var service = ServiceWithPlanHook(() => File.Delete(source));

        var result = await service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(true, false));

        Assert.Multiple(() =>
        {
            Assert.That(result.Removed, Is.True);
            Assert.That(result.FailedPaths, Is.EqualTo(new[] { source }));
            Assert.That(result.TransferredFiles, Is.Zero);
            Assert.That(result.DeletedFiles, Is.Zero);
            Assert.That(File.Exists(source), Is.False);
        });
        using var db = _factory.CreateDbContext();
        var kept = db.Tracks.Single(track => track.PlaylistEntityId == "pl-b");
        Assert.Multiple(() =>
        {
            Assert.That(kept.CurrentPath, Is.Null);
            Assert.That(kept.DownloadStatus, Is.EqualTo("pending"));
        });
    }

    [Test]
    public async Task TrailingSeparatorScanLocation_IsStillProtectedFromPrune()
    {
        var folder = Path.Combine(_music, "A");
        var primary = Write("music/A/Artist/song.mp3");
        SeedPlaylist("pl-a", "Playlist A", folder,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", CurrentPath = primary,
                DownloadStatus = "downloaded",
            });
        using (var db = _factory.CreateDbContext())
        {
            db.Playlists.Single(x => x.Id == "pl-a").UsePlaylistSubfolder = false;
            db.ScanLocations.Add(new ScanLocationEntity
            {
                Path = folder + Path.DirectorySeparatorChar,
            });
            db.SaveChanges();
        }

        await _service.DeleteAsync("pl-a", new PlaylistDeleteOptions(true, false));

        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(Path.Combine(folder, "Artist")), Is.False);
            Assert.That(Directory.Exists(folder), Is.True,
                "a scan location saved with a trailing separator is the same folder");
        });
    }

    [Test]
    public async Task SharedArchiveCopy_StaysForTheOtherPlaylist()
    {
        var copy = Write("archive/profile/song.opus");
        SeedPlaylist("pl-a", "Playlist A", _music,
            new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song", DownloadStatus = "downloaded",
            });
        SeedPlaylist("pl-b", "Playlist B", _music,
            new TrackEntity
            {
                MelodyId = "mb-2", Title = "Other", DownloadStatus = "downloaded",
            });
        using (var db = _factory.CreateDbContext())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = db.Tracks.Single(track => track.PlaylistEntityId == "pl-a").Id,
                ProfileId = "profile-1", Path = copy,
            });
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = db.Tracks.Single(track => track.PlaylistEntityId == "pl-b").Id,
                ProfileId = "profile-1", Path = copy,
            });
            db.SaveChanges();
        }

        var plan = await _service.PlanAsync("pl-a");
        Assert.That(plan!.ArchiveFiles.Single().ExactShared, Is.True);

        var result = await _service.DeleteAsync(
            "pl-a", new PlaylistDeleteOptions(false, true));

        Assert.That(result.DeletedFiles, Is.Zero);
        Assert.That(File.Exists(copy), Is.True);
        using var check = _factory.CreateDbContext();
        Assert.That(check.TrackArchiveCopies.Count(), Is.EqualTo(1));
        Assert.That(check.Playlists.Count(), Is.EqualTo(1));
    }

    /// <summary>SQLite factory with one interceptor, same file as the fixture.</summary>
    private sealed class HookedSqliteFactory(string dbPath, DbCommandInterceptor interceptor)
        : IDbContextFactory<MelodyBridgeDbContext>
    {
        public MelodyBridgeDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<MelodyBridgeDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False")
                .AddInterceptors(interceptor)
                .Options);

        public Task<MelodyBridgeDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(CreateDbContext());
    }

    /// <summary>
    /// Runs the staged action once, when the plan reads SyncJobs. That read
    /// happens after transfer targets are assigned and before the loop that
    /// executes them, which is the plan-to-delete window under test.
    /// </summary>
    private sealed class PlanWindowHook(Action afterPlan) : DbCommandInterceptor
    {
        private int _fired;

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("SyncJobs", StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                afterPlan();
            }
            return new ValueTask<DbDataReader>(result);
        }
    }
}
