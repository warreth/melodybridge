using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// Downloads cleanup with real files and hard links: an unreferenced track
/// leaves the playlist, its file and its managed Jellyfin link; a promoted
/// track keeps the other playlist, its file and the managed library copy.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class DownloadsCleanupTests
{
    private DownloadsTestRig _rig = null!;

    [SetUp]
    public void Setup() => _rig = DownloadsTestRig.Create();

    [TearDown]
    public async Task TearDown() => await _rig.DisposeAsync();

    [Test]
    public async Task ExpiredUnreferencedTrack_LeavesNoFileOrManagedLink()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);

        var source = _rig.AudioFile("cleanup-expired", "flac");
        var downloadsFolder = Path.Combine(_rig.MusicPath, "Downloads");
        var primary = DownloadsTestRig.Place(
            source, downloadsFolder, "Old Song.flac", "cleanup-1", "USRCLEANUP01");
        var managed = Path.Combine(
            _rig.ManagedPath, "Artist", "Album", "Old Song.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(managed)!);
        new HardLinkService().Create(managed, primary);

        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Old Song", "cleanup-1", primary,
            isrc: "USRCLEANUP01", lastSeen: DateTime.UtcNow.AddDays(-30));
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = row.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = managed,
                IsHardLink = true,
                SizeBytes = new FileInfo(managed).Length,
            });
            await db.SaveChangesAsync();
        }

        var result = await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.TracksRemoved, Is.EqualTo(1));
            Assert.That(File.Exists(primary), Is.False, "the Downloads file is deleted");
            Assert.That(File.Exists(managed), Is.False, "the managed link is deleted");
            Assert.That(check.Tracks.Any(t => t.Id == row.Id), Is.False);
            Assert.That(check.TrackArchiveCopies.Any(c => c.TrackId == row.Id), Is.False);
            Assert.That(_rig.Reader.ScanCalls, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task PromotedTrack_KeepsTheOtherPlaylistAndTheManagedLibrary()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);

        var keep = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var source = _rig.AudioFile("cleanup-promoted", "flac");
        var downloadsFolder = Path.Combine(_rig.MusicPath, "Downloads");
        var downloadsPath = DownloadsTestRig.Place(
            source, downloadsFolder, "Promoted Song.flac", "promoted-1", "USRCLEANUP02");
        var keepFolder = Path.Combine(_rig.MusicPath, "Keep");
        var keepPath = DownloadsTestRig.Place(
            source, keepFolder, "Promoted Song.flac", "isrc:USRCLEANUP02", "USRCLEANUP02");
        var managed = Path.Combine(
            _rig.ManagedPath, "Artist", "Album", "Promoted Song.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(managed)!);
        new HardLinkService().Create(managed, downloadsPath);

        var downloadsRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Promoted Song", "isrc:USRCLEANUP02",
            downloadsPath, isrc: "USRCLEANUP02", lastSeen: DateTime.UtcNow.AddDays(-30));
        var keepRow = await _rig.AddTrackAsync(
            keep.Id, "Artist", "Promoted Song", "isrc:USRCLEANUP02", keepPath,
            isrc: "USRCLEANUP02", origin: TrackOrigins.MediaServer, pinned: true);

        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = downloadsRow.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = managed,
                IsHardLink = true,
                SizeBytes = new FileInfo(managed).Length,
            });
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = keepRow.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = managed,
                IsHardLink = true,
                SizeBytes = new FileInfo(managed).Length,
            });
            await db.SaveChangesAsync();
        }

        var result = await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.TracksRemoved, Is.EqualTo(1));
            Assert.That(check.Tracks.Any(t => t.Id == downloadsRow.Id), Is.False,
                "only the Downloads row goes");
            Assert.That(check.Tracks.Any(t => t.Id == keepRow.Id), Is.True,
                "the promoted playlist keeps its row");
            Assert.That(File.Exists(keepPath), Is.True, "the promoted file stays");
            Assert.That(File.Exists(managed), Is.True,
                "the managed library link is left alone for the promoted track");
        });
    }

    [Test]
    public async Task PromotedTrackWithoutAnyFile_AdoptsTheDownloadsFile()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);

        var keep = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var source = _rig.AudioFile("cleanup-adopt", "flac");
        var downloadsPath = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Adopted.flac",
            "adopt-1", "USRCLEANUP12");
        // The other playlist asked for a higher quality and its one attempt
        // failed, so it holds a row but no audio at all.
        var missingKeepPath = Path.Combine(_rig.MusicPath, "Keep", "Adopted.flac");
        var managed = Path.Combine(
            _rig.ManagedPath, "Artist", "Album", "Adopted.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(managed)!);
        new HardLinkService().Create(managed, downloadsPath);

        var downloadsRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Adopted", "adopt-1", downloadsPath,
            isrc: "USRCLEANUP12", addedAt: DateTime.UtcNow.AddDays(-30));
        var keepRow = await _rig.AddTrackAsync(
            keep.Id, "Artist", "Adopted", "adopt-1", missingKeepPath,
            isrc: "USRCLEANUP12", origin: TrackOrigins.MediaServer, pinned: true,
            downloadStatus: "failed");
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = downloadsRow.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = managed,
                IsHardLink = true,
                SizeBytes = new FileInfo(managed).Length,
            });
            await db.SaveChangesAsync();
        }

        var result = await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var adopted = await check.Tracks.AsNoTracking().FirstAsync(t => t.Id == keepRow.Id);
        Assert.Multiple(() =>
        {
            Assert.That(result.TracksRemoved, Is.EqualTo(1));
            Assert.That(result.KeptUsedElsewhere, Is.EqualTo(1));
            Assert.That(check.Tracks.Any(t => t.Id == downloadsRow.Id), Is.False,
                "the Downloads row goes");
            Assert.That(File.Exists(downloadsPath), Is.True,
                "the only copy of the track is not deleted");
            Assert.That(adopted.CurrentPath, Is.EqualTo(downloadsPath),
                "the other playlist adopts the file it already had");
            Assert.That(adopted.DownloadStatus, Is.EqualTo("downloaded"),
                "an adopted file makes the row playable again");
            Assert.That(File.Exists(managed), Is.True);
            Assert.That(check.TrackArchiveCopies.Any(copy =>
                copy.TrackId == keepRow.Id && copy.Path == managed), Is.True,
                "the managed copy is transferred with the file");
        });
    }

    [Test]
    public async Task PromotedTrackWithoutItsOwnCopy_KeepsTheManagedLinkByTransfer()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);

        var keep = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var source = _rig.AudioFile("cleanup-transfer", "flac");
        var downloadsPath = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Transferred.flac",
            "transfer-1", "USRCLEANUP09");
        var keepPath = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Keep"), "Transferred.flac",
            "isrc:USRCLEANUP09", "USRCLEANUP09");
        var managed = Path.Combine(
            _rig.ManagedPath, "Artist", "Album", "Transferred.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(managed)!);
        new HardLinkService().Create(managed, downloadsPath);

        var downloadsRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Transferred", "isrc:USRCLEANUP09",
            downloadsPath, isrc: "USRCLEANUP09", lastSeen: DateTime.UtcNow.AddDays(-30));
        var keepRow = await _rig.AddTrackAsync(
            keep.Id, "Artist", "Transferred", "isrc:USRCLEANUP09", keepPath,
            isrc: "USRCLEANUP09", origin: TrackOrigins.MediaServer, pinned: true);
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = downloadsRow.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = managed,
                IsHardLink = true,
                SizeBytes = new FileInfo(managed).Length,
            });
            await db.SaveChangesAsync();
        }

        var result = await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var transferred = await check.TrackArchiveCopies.AsNoTracking()
            .SingleOrDefaultAsync(copy => copy.ProfileId == _rig.ManagedProfile.Id
                && copy.Path == managed);
        Assert.Multiple(() =>
        {
            Assert.That(result.TracksRemoved, Is.EqualTo(1));
            Assert.That(check.Tracks.Any(t => t.Id == downloadsRow.Id), Is.False);
            Assert.That(check.Tracks.Any(t => t.Id == keepRow.Id), Is.True);
            Assert.That(File.Exists(keepPath), Is.True);
            Assert.That(File.Exists(managed), Is.True,
                "the managed library copy stays for the promoted playlist");
            Assert.That(transferred, Is.Not.Null,
                "the managed copy row is transferred, not dropped");
            Assert.That(transferred!.TrackId, Is.EqualTo(keepRow.Id));
        });
    }

    [Test]
    public async Task ExpiredTrack_RemovesTheLegacyArchivePathToo()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);
        var source = _rig.AudioFile("cleanup-archive-source", "flac");
        var folder = Path.Combine(_rig.MusicPath, "Downloads");
        var primary = DownloadsTestRig.Place(
            source, folder, "Archived Song.flac", "archive-1", "USRCLEANUP05");
        var archive = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "archive"), "Archived Song.flac",
            "archive-1", "USRCLEANUP05");
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Archived Song", "archive-1", primary,
            isrc: "USRCLEANUP05", lastSeen: DateTime.UtcNow.AddDays(-30),
            archivePath: archive);

        await _rig.Cleanup.RunAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(db.Tracks.Any(t => t.Id == row.Id), Is.False);
            Assert.That(File.Exists(primary), Is.False);
            Assert.That(File.Exists(archive), Is.False,
                "the row's own archive copy is removed with the row");
        });
    }

    [Test]
    public async Task ActiveDownload_IsNotSelectedByRetention()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);
        var source = _rig.AudioFile("cleanup-active-source", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Active Song.flac",
            "active-1", "USRCLEANUP06");
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Active Song", "active-1", path,
            isrc: "USRCLEANUP06", lastSeen: DateTime.UtcNow.AddDays(-30),
            downloadStatus: "in_progress");

        var result = await _rig.Cleanup.RunAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.TracksRemoved, Is.Zero);
            Assert.That(db.Tracks.Any(t => t.Id == row.Id), Is.True);
            Assert.That(File.Exists(path), Is.True,
                "cleanup must not delete a file a download is writing");
        });
    }

    [Test]
    public async Task RetentionUsesAddedAt_NotLastSeen()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);
        var source = _rig.AudioFile("cleanup-added", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Added.flac",
            "added-1", "USRCLEANUP07");
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Added", "added-1", path,
            isrc: "USRCLEANUP07", addedAt: DateTime.UtcNow.AddDays(-30),
            lastSeen: DateTime.UtcNow);

        await _rig.Cleanup.RunAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(db.Tracks.Any(t => t.Id == row.Id), Is.False);
            Assert.That(File.Exists(path), Is.False);
        });
    }

    [Test]
    public async Task RecentAddedAt_WithOldLastSeen_IsKept()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);
        var source = _rig.AudioFile("cleanup-recent", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Recent.flac",
            "recent-1", "USRCLEANUP08");
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Recent", "recent-1", path,
            isrc: "USRCLEANUP08", addedAt: DateTime.UtcNow,
            lastSeen: DateTime.UtcNow.AddDays(-30));

        await _rig.Cleanup.RunAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(db.Tracks.Any(t => t.Id == row.Id), Is.True);
            Assert.That(File.Exists(path), Is.True);
        });
    }

    [Test]
    public async Task FileOutsideMusicAndDownloads_IsRefused()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 1, maxBytes: 0, ct: CancellationToken.None);
        var outside = Path.Combine(_rig.Root, "unmanaged-outside", "Old.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.Copy(_rig.AudioFile("outside-source", "flac"), outside);
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Old", "outside-1", outside,
            addedAt: DateTime.UtcNow.AddDays(-10));

        var result = await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.TracksRemoved, Is.Zero);
            Assert.That(check.Tracks.Any(t => t.Id == row.Id), Is.True);
            Assert.That(File.Exists(outside), Is.True,
                "cleanup must not delete outside the managed roots");
        });
    }

    [Test]
    public async Task CustomDownloadsFolderOutsideMusicPath_DeletesOnlyTrackedTemporaryFiles_NeverPreExistingFiles()
    {
        await _rig.Downloads.EnsureAsync();
        var prodDir = Path.Combine(_rig.Root, "prod");
        Directory.CreateDirectory(prodDir);
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 1, maxBytes: 0, targetDirectory: prodDir, ct: CancellationToken.None);

        var untrackedFile = Path.Combine(prodDir, "PreExistingAlbum.flac");
        File.Copy(_rig.AudioFile("pre-existing", "flac"), untrackedFile);

        var expiredTracked = Path.Combine(prodDir, "TempDownload.flac");
        File.Copy(_rig.AudioFile("temp-dl", "flac"), expiredTracked);
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "TempDownload", "temp-dl-1", expiredTracked,
            addedAt: DateTime.UtcNow.AddDays(-10));

        var result = await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.TracksRemoved, Is.EqualTo(1));
            Assert.That(check.Tracks.Any(t => t.Id == row.Id), Is.False);
            Assert.That(File.Exists(expiredTracked), Is.False,
                "expired tracked Downloads file in custom folder is cleaned up");
            Assert.That(File.Exists(untrackedFile), Is.True,
                "pre-existing untracked files in custom Downloads folder must never be deleted");
        });
    }

    [Test]
    public async Task LiveClaim_IsSkipped()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);
        var source = _rig.AudioFile("cleanup-claim", "flac");
        var path = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Claimed.flac",
            "claim-1", "USRCLEANUP09");
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Claimed", "claim-1", path,
            addedAt: DateTime.UtcNow.AddDays(-30));

        using (_rig.Claims.Claim(row.Id))
        {
            var result = await _rig.Cleanup.RunAsync();
            Assert.That(result.TracksRemoved, Is.Zero);
        }

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.That(db.Tracks.Any(t => t.Id == row.Id), Is.True);
        Assert.That(File.Exists(path), Is.True);
    }

    [Test]
    public async Task HardlinkTwinWithDifferentMelodyId_KeepsAndTransfersTheManagedCopy()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);
        var keep = await _rig.AddPlaylistAsync("Keep", quality: "auto");
        var source = _rig.AudioFile("cleanup-twin", "flac");
        var downloadsFolder = Path.Combine(_rig.MusicPath, "Downloads");
        var primary = DownloadsTestRig.Place(
            source, downloadsFolder, "Twin.flac", "twin-download", "USRCLEANUP10");
        var keepFolder = Path.Combine(_rig.MusicPath, "Keep");
        Directory.CreateDirectory(keepFolder);
        var keepPath = Path.Combine(keepFolder, "Twin.flac");
        new HardLinkService().Create(keepPath, primary);
        var managed = Path.Combine(
            _rig.ManagedPath, "Artist", "Album", "Twin.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(managed)!);
        new HardLinkService().Create(managed, primary);

        var downloadsRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Twin", "twin-download", primary,
            isrc: "USRCLEANUP10", addedAt: DateTime.UtcNow.AddDays(-30));
        var keepRow = await _rig.AddTrackAsync(
            keep.Id, "Artist", "Twin", "isrc:USRCLEANUP10", keepPath,
            isrc: "USRCLEANUP10", origin: TrackOrigins.MediaServer, pinned: true);
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = downloadsRow.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = managed,
                IsHardLink = true,
                SizeBytes = new FileInfo(managed).Length,
            });
            await db.SaveChangesAsync();
        }

        await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(check.Tracks.Any(t => t.Id == downloadsRow.Id), Is.False);
            Assert.That(check.Tracks.Any(t => t.Id == keepRow.Id), Is.True);
            Assert.That(File.Exists(managed), Is.True);
            Assert.That(check.TrackArchiveCopies.Any(copy =>
                copy.TrackId == keepRow.Id && copy.Path == managed), Is.True,
                "the managed copy is transferred instead of orphaned");
        });
    }

    [Test]
    public async Task MissingMelodyId_WithAHardlinkTwin_KeepsTheManagedCopy()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);
        var keep = await _rig.AddPlaylistAsync("Keep", quality: "auto");
        var source = _rig.AudioFile("cleanup-missing-id", "flac");
        var folder = Path.Combine(_rig.MusicPath, "Downloads");
        Directory.CreateDirectory(folder);
        var primary = Path.Combine(folder, "No Id.flac");
        File.Copy(source, primary);
        var keepPath = Path.Combine(_rig.MusicPath, "Keep", "No Id.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(keepPath)!);
        new HardLinkService().Create(keepPath, primary);
        var managed = Path.Combine(_rig.ManagedPath, "Artist", "Album", "No Id.flac");
        Directory.CreateDirectory(Path.GetDirectoryName(managed)!);
        new HardLinkService().Create(managed, primary);

        var downloadsRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "No Id", "missing-id", primary,
            addedAt: DateTime.UtcNow.AddDays(-30));
        var keepRow = await _rig.AddTrackAsync(
            keep.Id, "Artist", "No Id", "other-id", keepPath,
            origin: TrackOrigins.MediaServer, pinned: true);
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var row = await db.Tracks.FirstAsync(t => t.Id == downloadsRow.Id);
            row.MelodyId = null;
            row.Isrc = null;
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = downloadsRow.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = managed,
                IsHardLink = true,
                SizeBytes = new FileInfo(managed).Length,
            });
            await db.SaveChangesAsync();
        }

        await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(check.Tracks.Any(t => t.Id == keepRow.Id), Is.True);
            Assert.That(File.Exists(managed), Is.True,
                "a hardlink twin protects the managed link even without a MELODY_ID");
            Assert.That(check.TrackArchiveCopies.Any(copy =>
                copy.TrackId == keepRow.Id && copy.Path == managed), Is.True);
        });
    }

    [Test]
    public async Task FailedCopyDelete_LeavesTheCopyRowForTheNextPass()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);
        var source = _rig.AudioFile("cleanup-fail", "flac");
        var primary = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Fail.flac",
            "fail-1", "USRCLEANUP11");
        var blockedFolder = Path.Combine(_rig.ManagedPath, "blocked");
        Directory.CreateDirectory(blockedFolder);
        var managed = Path.Combine(blockedFolder, "Fail.flac");
        File.Copy(source, managed);
        var row = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Fail", "fail-1", primary,
            isrc: "USRCLEANUP11", addedAt: DateTime.UtcNow.AddDays(-30));
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = row.Id,
                ProfileId = _rig.ManagedProfile.Id,
                Path = managed,
                IsHardLink = false,
                SizeBytes = new FileInfo(managed).Length,
            });
            await db.SaveChangesAsync();
        }

        if (OperatingSystem.IsWindows())
            File.SetAttributes(managed, FileAttributes.ReadOnly);
        else
            File.SetUnixFileMode(blockedFolder,
                UnixFileMode.UserRead | UnixFileMode.UserExecute);

        try
        {
            var result = await _rig.Cleanup.RunAsync();
            Assert.That(result.TracksRemoved, Is.Zero);
        }
        finally
        {
            if (OperatingSystem.IsWindows())
                File.SetAttributes(managed, FileAttributes.Normal);
            else
                File.SetUnixFileMode(blockedFolder,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var stored = await check.Tracks.AsNoTracking().FirstAsync(t => t.Id == row.Id);
        Assert.Multiple(() =>
        {
            Assert.That(stored.DownloadStatus, Is.EqualTo("deleting"));
            Assert.That(check.TrackArchiveCopies.Any(copy => copy.TrackId == row.Id),
                Is.True, "a failed delete must not orphan the copy row");
            Assert.That(File.Exists(managed), Is.True);
        });
    }

    [Test]
    public async Task RetryBusy_RetriesATransientBusyWrite()
    {
        var attempts = 0;
        var result = await SqliteDatabase.RetryBusyAsync(async () =>
        {
            attempts++;
            if (attempts < 2) throw new Microsoft.Data.Sqlite.SqliteException("busy", 5);
            await Task.Yield();
            return 42;
        }, attempts: 3, budget: TimeSpan.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(42));
            Assert.That(attempts, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task SizeCap_RemovesTheOldestTracksFirst()
    {
        await _rig.Downloads.EnsureAsync();
        var source = _rig.AudioFile("cleanup-size", "flac");
        var folder = Path.Combine(_rig.MusicPath, "Downloads");
        var oldest = DownloadsTestRig.Place(
            source, folder, "Oldest.flac", "size-1", "USRCLEANUP03");
        var newest = DownloadsTestRig.Place(
            source, folder, "Newest.flac", "size-2", "USRCLEANUP04");
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 0, maxBytes: new FileInfo(newest).Length, ct: CancellationToken.None);
        var oldRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Oldest", "size-1", oldest,
            isrc: "USRCLEANUP03", lastSeen: DateTime.UtcNow.AddDays(-10));
        var newRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Newest", "size-2", newest,
            isrc: "USRCLEANUP04", lastSeen: DateTime.UtcNow);

        await _rig.Cleanup.RunAsync();

        await using var db = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(db.Tracks.Any(t => t.Id == oldRow.Id), Is.False,
                "the oldest file is removed first");
            Assert.That(db.Tracks.Any(t => t.Id == newRow.Id), Is.True);
            Assert.That(File.Exists(oldest), Is.False);
            Assert.That(File.Exists(newest), Is.True);
        });
    }

    [Test]
    public async Task SizeCap_UnknownDbSize_CountsTheRealFileSize()
    {
        await _rig.Downloads.EnsureAsync();
        var source = _rig.AudioFile("cleanup-size-unknown", "flac");
        var folder = Path.Combine(_rig.MusicPath, "Downloads");
        var oldest = DownloadsTestRig.Place(
            source, folder, "Oldest.flac", "size-u1", "USRCLEANUP21");
        var newest = DownloadsTestRig.Place(
            source, folder, "Newest.flac", "size-u2", "USRCLEANUP22");
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 0, maxBytes: new FileInfo(newest).Length, ct: CancellationToken.None);
        var oldRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Oldest", "size-u1", oldest,
            isrc: "USRCLEANUP21", lastSeen: DateTime.UtcNow.AddDays(-10));
        var newRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Newest", "size-u2", newest,
            isrc: "USRCLEANUP22", lastSeen: DateTime.UtcNow);

        // A row whose size was never measured must not read as free space.
        await using (var db = await _rig.DbFactory.CreateDbContextAsync())
        {
            var stored = await db.Tracks.FirstAsync(t => t.Id == oldRow.Id);
            stored.FileSizeBytes = null;
            await db.SaveChangesAsync();
        }

        await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(check.Tracks.Any(t => t.Id == oldRow.Id), Is.False,
                "the disk is over the cap, so the oldest file goes even though its DB size is missing");
            Assert.That(check.Tracks.Any(t => t.Id == newRow.Id), Is.True);
            Assert.That(File.Exists(oldest), Is.False);
            Assert.That(File.Exists(newest), Is.True);
        });
    }

    [Test]
    public async Task SizeCap_ZeroByteOldestFile_IsNotDeletedForSize()
    {
        await _rig.Downloads.EnsureAsync();
        var source = _rig.AudioFile("cleanup-size-zero", "flac");
        var folder = Path.Combine(_rig.MusicPath, "Downloads");
        Directory.CreateDirectory(folder);
        var zeroPath = Path.Combine(folder, "Empty.flac");
        File.WriteAllBytes(zeroPath, Array.Empty<byte>());
        var big = DownloadsTestRig.Place(
            source, folder, "Big.flac", "size-z2", "USRCLEANUP24");
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 0, maxBytes: new FileInfo(big).Length - 1, ct: CancellationToken.None);
        var zeroRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Empty", "size-z1", zeroPath,
            lastSeen: DateTime.UtcNow.AddDays(-10));
        var bigRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Big", "size-z2", big,
            isrc: "USRCLEANUP24", lastSeen: DateTime.UtcNow);

        await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(check.Tracks.Any(t => t.Id == bigRow.Id), Is.False,
                "the file that frees space is the one over the cap");
            Assert.That(check.Tracks.Any(t => t.Id == zeroRow.Id), Is.True,
                "deleting a zero byte file frees nothing, so the size pass leaves it");
            Assert.That(File.Exists(zeroPath), Is.True);
        });
    }

    [Test]
    public async Task PromotedTrackWithOnlyAnArchiveCopy_AdoptsTheDownloadsPrimary()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.Downloads.UpdateSettingsAsync(
            retentionDays: 7, maxBytes: 0, ct: CancellationToken.None);

        var keep = await _rig.AddPlaylistAsync("Keep", quality: "preset:lossless");
        var source = _rig.AudioFile("cleanup-adopt-archive", "flac");
        var downloadsPath = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "Downloads"), "Adopted.flac",
            "adopt-arch-1", "USRCLEANUP31");
        var archivePath = DownloadsTestRig.Place(
            source, Path.Combine(_rig.MusicPath, "KeepArchive"), "Adopted.flac",
            "adopt-arch-1", "USRCLEANUP31");
        var missingKeepPath = Path.Combine(_rig.MusicPath, "Keep", "Adopted.flac");

        var downloadsRow = await _rig.AddTrackAsync(
            SystemPlaylists.DownloadsId, "Artist", "Adopted", "adopt-arch-1", downloadsPath,
            isrc: "USRCLEANUP31", addedAt: DateTime.UtcNow.AddDays(-30));
        var keepRow = await _rig.AddTrackAsync(
            keep.Id, "Artist", "Adopted", "adopt-arch-1", missingKeepPath,
            isrc: "USRCLEANUP31", origin: TrackOrigins.MediaServer, pinned: true,
            downloadStatus: "failed", archivePath: archivePath);

        var result = await _rig.Cleanup.RunAsync();

        await using var check = await _rig.DbFactory.CreateDbContextAsync();
        var adopted = await check.Tracks.AsNoTracking().FirstAsync(t => t.Id == keepRow.Id);
        Assert.Multiple(() =>
        {
            Assert.That(result.TracksRemoved, Is.EqualTo(1));
            Assert.That(check.Tracks.Any(t => t.Id == downloadsRow.Id), Is.False,
                "the Downloads row goes");
            Assert.That(File.Exists(downloadsPath), Is.True,
                "an archive copy alone is not a usable primary, so the Downloads file stays");
            Assert.That(adopted.CurrentPath, Is.EqualTo(downloadsPath));
            Assert.That(adopted.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(File.Exists(archivePath), Is.True, "the archive copy stays too");
        });
    }
}
