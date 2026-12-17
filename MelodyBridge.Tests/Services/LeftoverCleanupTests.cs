using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

/// <summary>
/// Leftover scanning and removal against real SQLite, real files and real
/// hardlinks. Every assertion reads the filesystem and a fresh context.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class LeftoverCleanupTests
{
    private string _root = null!;
    private string _music = null!;
    private string _archive = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private SettingsStore _settings = null!;
    private DestinationGuard _guard = null!;
    private LeftoverScanService _scan = null!;
    private LeftoverCleanupService _cleanup = null!;
    private LiveTrackClaims _claims = null!;

    [SetUp]
    public async Task Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-leftover-{Guid.NewGuid():N}");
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
        var archiveProfiles = new ArchiveProfileStore(_factory);
        var mediaServers = new MediaServerProfileStore(_settings);
        var covers = new PlaylistCoverStoreOptions(Path.Combine(_root, "covers"));
        _guard = new DestinationGuard(
            _factory, _settings, archiveProfiles, mediaServers, covers);
        _claims = new LiveTrackClaims();
        _scan = new LeftoverScanService(
            _guard, _factory, new HardLinkService(), _claims,
            NullLogger<LeftoverScanService>.Instance);
        _cleanup = new LeftoverCleanupService(
            _guard, _scan, _factory, new HardLinkService(), _claims,
            new DataChangeTracker(), NullLogger<LeftoverCleanupService>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string Write(string relative, string? bytes = null)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, bytes ?? "leftover bytes");
        return path;
    }

    private static void Old(string path)
        => File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-30));

    private void SeedPlaylist(string id = "pl-a", string? target = null)
    {
        using var db = _factory.CreateDbContext();
        db.Playlists.Add(new PlaylistEntity
        {
            Id = id,
            Name = "Playlist A",
            SourceUrl = "https://example.com/a",
            TargetDirectory = target ?? _music,
            ArchiveEnabled = false,
            ArchiveProfileIds = "[]",
        });
        db.SaveChanges();
    }

    private static LeftoverFinding? Find(LeftoverScanResult result, LeftoverKind kind, string? path = null)
        => result.Findings.FirstOrDefault(finding => finding.Kind == kind
            && (path is null || string.Equals(finding.Path, path, StringComparison.Ordinal)));

    [Test]
    public async Task DryRun_FindsSafeItems_AndDeletesNothing()
    {
        SeedPlaylist();
        var partial = Write("music/Playlist A/Artist/.track-04f2.opus.part");
        Old(partial);
        var temp = Write("archive/Playlist A/02 - Glass Hours.opus.mb-old-9c1e");
        Old(temp);
        var orphan = Write("archive/Playlist A/02 - Glass Hours.mp3");
        await File.WriteAllBytesAsync(orphan, TestAudio.MinimalMp3());
        Old(orphan);
        var empty = Path.Combine(_music, "Playlist A", "Artwork");
        Directory.CreateDirectory(empty);

        var result = await _scan.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(partial), Is.True, "the scan never deletes");
            Assert.That(File.Exists(temp), Is.True);
            Assert.That(File.Exists(orphan), Is.True);
            Assert.That(Directory.Exists(empty), Is.True);
            Assert.That(Find(result, LeftoverKind.PartialDownload, partial)?.Classification,
                Is.EqualTo(LeftoverClassification.Safe));
            Assert.That(Find(result, LeftoverKind.TemporaryFile, temp)?.Classification,
                Is.EqualTo(LeftoverClassification.Safe));
            Assert.That(Find(result, LeftoverKind.OrphanArchiveCopy, orphan)?.Classification,
                Is.EqualTo(LeftoverClassification.Safe));
            Assert.That(Find(result, LeftoverKind.EmptyFolder, empty)?.Preselected, Is.True);
            Assert.That(result.SafeFileCount, Is.EqualTo(3));
            Assert.That(result.EmptyFolders.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task YoungFiles_AreKept_AndNeverPreselected()
    {
        SeedPlaylist();
        var partial = Write("music/Playlist A/young.opus.part");
        var temp = Write("archive/Playlist A/.mb-tmp-young");

        var result = await _scan.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Find(result, LeftoverKind.PartialDownload, partial)?.Classification,
                Is.EqualTo(LeftoverClassification.Kept));
            Assert.That(Find(result, LeftoverKind.TemporaryFile, temp)?.Classification,
                Is.EqualTo(LeftoverClassification.Kept));
            Assert.That(result.Findings.Where(finding => finding.Preselected), Is.Empty);
        });
    }

    [Test]
    public async Task ReferencedFiles_AreNotFindings()
    {
        var current = Write("music/Playlist A/song.mp3");
        var archive = Write("archive/Playlist A/song.opus");
        var copy = Write("archive/Profile/song.opus");
        SeedPlaylist();
        using (var db = _factory.CreateDbContext())
        {
            var track = new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song",
                PlaylistEntityId = "pl-a", DownloadStatus = "downloaded",
                CurrentPath = current, ArchivePath = archive,
            };
            db.Tracks.Add(track);
            db.SaveChanges();
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = track.Id, ProfileId = "manifest", Path = copy,
            });
            db.SaveChanges();
        }

        var result = await _scan.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Findings.Any(finding => finding.Path == current), Is.False);
            Assert.That(result.Findings.Any(finding => finding.Path == archive), Is.False);
            Assert.That(result.Findings.Any(finding => finding.Path == copy), Is.False);
        });
    }

    [Test]
    public async Task UntrackedAudio_WithTags_IsReview_AndLastCopyIsReview()
    {
        SeedPlaylist();
        var tagged = Write("music/Unsorted/04 - Untitled.mp3");
        await File.WriteAllBytesAsync(tagged, TestAudio.MinimalMp3());
        TaglibHelper.WriteMelodyId(tagged, "mb-untracked");
        using (var tagFile = TagLib.File.Create(tagged))
        {
            tagFile.Tag.Title = "Untitled";
            tagFile.Tag.Performers = new[] { "Someone" };
            tagFile.Save();
        }
        Old(tagged);

        var lastCopy = Write("music/Other/07 - Static.mp3");
        await File.WriteAllBytesAsync(lastCopy, TestAudio.MinimalMp3());
        TaglibHelper.WriteMelodyId(lastCopy, "mb-last");
        Old(lastCopy);
        using (var db = _factory.CreateDbContext())
        {
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "mb-last", Title = "Static",
                PlaylistEntityId = "pl-a", DownloadStatus = "pending",
                CurrentPath = null,
            });
            db.SaveChanges();
        }

        var result = await _scan.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Find(result, LeftoverKind.UntrackedAudio, tagged)?.Classification,
                Is.EqualTo(LeftoverClassification.Review));
            Assert.That(Find(result, LeftoverKind.LastCopy, lastCopy)?.Classification,
                Is.EqualTo(LeftoverClassification.Review));
            Assert.That(Find(result, LeftoverKind.LastCopy, lastCopy)?.Preselected, Is.False);
            Assert.That(result.ReviewFileCount, Is.GreaterThanOrEqualTo(2));
        });
    }

    [Test]
    public async Task ArchiveCopy_ThatIsLastLinkForMissingRow_IsReview()
    {
        SeedPlaylist();
        var copy = Write("archive/Playlist A/07 - Static.mp3");
        await File.WriteAllBytesAsync(copy, TestAudio.MinimalMp3());
        TaglibHelper.WriteMelodyId(copy, "mb-archive-last");
        Old(copy);
        using (var db = _factory.CreateDbContext())
        {
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "mb-archive-last", Title = "Static",
                PlaylistEntityId = "pl-a", DownloadStatus = "pending",
                CurrentPath = null,
            });
            db.SaveChanges();
        }

        var result = await _scan.ScanAsync();

        var finding = Find(result, LeftoverKind.LastCopy, copy);
        Assert.Multiple(() =>
        {
            Assert.That(finding, Is.Not.Null,
                "an archive path is not safe when a row still needs it");
            Assert.That(finding!.Classification, Is.EqualTo(LeftoverClassification.Review));
            Assert.That(finding.Preselected, Is.False);
        });
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Symlink_IsKept_AndNeverFollowed()
    {
        SeedPlaylist();
        var target = Write("music/Real/target.mp3", "outside bytes");
        var link = Path.Combine(_music, "Quick", "radio.m3u");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.CreateSymbolicLink(link, target);

        var result = await _scan.ScanAsync();

        var finding = result.Findings.Single(item => item.Kind == LeftoverKind.Symlink);
        Assert.Multiple(() =>
        {
            Assert.That(finding.Classification, Is.EqualTo(LeftoverClassification.Kept));
            Assert.That(finding.Path, Is.EqualTo(link));
            Assert.That(File.Exists(target), Is.True);
        });
    }

    [Test]
    public async Task M3uAndCoverFiles_AreNotFindings()
    {
        SeedPlaylist();
        var m3u = Write("music/Playlist A/playlist.m3u8");
        var cover = Write("music/Playlist A/cover.jpg");
        var genericTemp = Write("music/Playlist A/notes.tmp");
        Old(m3u);
        Old(cover);
        Old(genericTemp);
        using (var db = _factory.CreateDbContext())
        {
            var playlist = db.Playlists.Single();
            playlist.CoverImagePath = cover;
            db.SaveChanges();
        }

        var result = await _scan.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Findings.Any(finding => finding.Path == m3u), Is.False);
            Assert.That(result.Findings.Any(finding => finding.Path == cover), Is.False);
            Assert.That(result.Findings.Any(finding => finding.Path == genericTemp), Is.False,
                "an unrelated .tmp file is not app debris");
        });
    }

    [Test]
    public async Task EmptyFolder_RequiresNoEntriesAtAll()
    {
        SeedPlaylist();
        var hiddenFolder = Path.Combine(_music, "Playlist A", "Hidden");
        Directory.CreateDirectory(hiddenFolder);
        File.WriteAllText(Path.Combine(hiddenFolder, ".keep"), "x");
        var nested = Path.Combine(_music, "Playlist A", "Nested");
        Directory.CreateDirectory(Path.Combine(nested, "Child"));
        var trulyEmpty = Path.Combine(_music, "Playlist A", "Empty");
        Directory.CreateDirectory(trulyEmpty);

        var result = await _scan.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(Find(result, LeftoverKind.EmptyFolder, hiddenFolder), Is.Null,
                "a hidden file keeps the folder");
            Assert.That(Find(result, LeftoverKind.EmptyFolder, nested), Is.Null,
                "a subfolder keeps the folder");
            Assert.That(Find(result, LeftoverKind.EmptyFolder, trulyEmpty), Is.Not.Null);
        });
    }

    [Test]
    public async Task MissingRoot_IsReported_WithoutStoppingOtherRoots()
    {
        SeedPlaylist();
        using (var db = _factory.CreateDbContext())
        {
            db.ScanLocations.Add(new ScanLocationEntity { Path = Path.Combine(_root, "missing") });
            db.SaveChanges();
        }
        var partial = Write("music/Playlist A/old.opus.part");
        Old(partial);

        var result = await _scan.ScanAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Errors.Any(error =>
                error.Root.EndsWith("missing", StringComparison.Ordinal)), Is.True);
            Assert.That(Find(result, LeftoverKind.PartialDownload, partial), Is.Not.Null,
                "the other roots still finish");
        });
    }

    [Test]
    public async Task HardlinkedArchiveName_IsSafe_ButFreesNoBytes_AndKeepsTheOtherName()
    {
        SeedPlaylist();
        var primary = Write("music/Playlist A/01 - Midnight.mp3");
        await File.WriteAllBytesAsync(primary, TestAudio.MinimalMp3());
        Old(primary);
        var copy = Path.Combine(_archive, "Playlist A", "01 - Midnight.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        var links = new HardLinkService();
        links.Create(copy, primary);
        Old(copy);
        using (var db = _factory.CreateDbContext())
        {
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "mb-linked", Title = "Midnight",
                PlaylistEntityId = "pl-a", DownloadStatus = "downloaded",
                CurrentPath = primary,
            });
            db.SaveChanges();
        }

        var result = await _scan.ScanAsync();
        var finding = Find(result, LeftoverKind.OrphanArchiveCopy, copy);

        Assert.Multiple(() =>
        {
            Assert.That(finding, Is.Not.Null);
            Assert.That(finding!.Classification, Is.EqualTo(LeftoverClassification.Safe));
            Assert.That(finding.SizeBytes, Is.GreaterThan(0));
            Assert.That(finding.FreedBytes, Is.Zero,
                "another hardlink keeps the bytes");
            Assert.That(result.Findings.Any(item => item.Path == primary), Is.False);
        });

        var choices = result.Findings.Where(item => item.Preselected)
            .Select(LeftoverSelection.From).ToList();
        await _cleanup.RemoveAsync(choices);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(copy), Is.False);
            Assert.That(File.Exists(primary), Is.True,
                "the referenced name survives");
        });
    }

    [Test]
    public async Task Cleanup_DeletesOnlySafeSelection_AndReportsChangedPath()
    {
        SeedPlaylist();
        var safe = Write("music/Playlist A/old.opus.part");
        Old(safe);
        var changed = Write("music/Playlist A/changed.opus.part");
        Old(changed);
        var initial = await _scan.ScanAsync();
        var choices = initial.Findings
            .Where(finding => finding.Preselected || finding.Path == changed)
            .Select(LeftoverSelection.From)
            .ToList();
        using (var db = _factory.CreateDbContext())
        {
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "mb-changed", Title = "Changed",
                PlaylistEntityId = "pl-a", DownloadStatus = "pending",
                CurrentPath = changed,
            });
            db.SaveChanges();
        }

        var result = await _cleanup.RemoveAsync(choices);

        Assert.Multiple(() =>
        {
            Assert.That(result.DeletedFiles, Is.EqualTo(1));
            Assert.That(result.Dropped.Any(drop => drop.Path == changed), Is.True,
                "a path that became referenced drops out");
            Assert.That(File.Exists(safe), Is.False);
            Assert.That(File.Exists(changed), Is.True);
        });
    }

    [Test]
    public async Task Cleanup_RefusesOutsidePaths_AndPruneKeepsRootsAndSharedFolders()
    {
        SeedPlaylist(target: Path.Combine(_music, "Shared"));
        var inside = Write("music/Shared/Artist/old.opus.part");
        Old(inside);
        var outside = Write("outside/keep.mp3");
        var snapshot = await _guard.LoadAsync();
        var initial = await _scan.ScanAsync();
        var sharedTarget = Path.Combine(_music, "Shared");
        var choices = new List<LeftoverSelection>
        {
            LeftoverSelection.From(initial.Findings.Single(finding => finding.Path == inside)),
            new(outside, LeftoverKind.UntrackedAudio, LeftoverClassification.Review, false),
            new("relative/keep.mp3", LeftoverKind.UntrackedAudio, LeftoverClassification.Review, false),
            new(sharedTarget, LeftoverKind.EmptyFolder, LeftoverClassification.Safe, true),
            new(_music, LeftoverKind.EmptyFolder, LeftoverClassification.Safe, true),
        };

        var result = await _cleanup.RemoveAsync(choices);

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.IsAllowed(outside), Is.False);
            Assert.That(result.Dropped.Any(drop => drop.Path == outside), Is.True);
            Assert.That(result.Dropped.Any(drop => drop.Path == "relative/keep.mp3"), Is.True);
            Assert.That(result.Dropped.Any(drop => drop.Path == _music), Is.True);
            Assert.That(Directory.Exists(sharedTarget), Is.True,
                "the shared playlist target survives pruning");
            Assert.That(File.Exists(outside), Is.True);
            Assert.That(File.Exists(inside), Is.False);
            Assert.That(Directory.Exists(_music), Is.True);
        });
    }

    [Test]
    public async Task Cleanup_DeletesSelectedEmptyFolder_AndPrunesParents()
    {
        SeedPlaylist(target: Path.Combine(_music, "Playlist A"));
        var partial = Write("music/Playlist A/Album/old.opus.part");
        Old(partial);
        var empty = Path.Combine(_music, "Playlist A", "Empty");
        Directory.CreateDirectory(empty);
        var initial = await _scan.ScanAsync();
        var choices = initial.Findings
            .Where(finding => finding.Preselected)
            .Select(LeftoverSelection.From)
            .ToList();

        var result = await _cleanup.RemoveAsync(choices);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(partial), Is.False);
            Assert.That(Directory.Exists(empty), Is.False);
            Assert.That(Directory.Exists(Path.Combine(_music, "Playlist A", "Album")), Is.False);
            Assert.That(Directory.Exists(Path.Combine(_music, "Playlist A")), Is.True,
                "the playlist target is protected");
        });
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Cleanup_ReportsFailedDelete_AndKeepsTheFile()
    {
        SeedPlaylist();
        var folder = Path.Combine(_music, "Playlist A", "Locked");
        Directory.CreateDirectory(folder);
        var partial = Path.Combine(folder, "old.opus.part");
        File.WriteAllText(partial, "leftover");
        Old(partial);
        var initial = await _scan.ScanAsync();
        var choice = LeftoverSelection.From(initial.Findings
            .Single(finding => finding.Path == partial));
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = await _cleanup.RemoveAsync(new[] { choice });
            Assert.Multiple(() =>
            {
                Assert.That(result.FailedPaths, Does.Contain(partial));
                Assert.That(File.Exists(partial), Is.True);
            });
        }
        finally
        {
            File.SetUnixFileMode(folder,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task Cleanup_DoesNotTouchPlaylistsRowsCoversM3uOrJellyfinData()
    {
        SeedPlaylist();
        var partial = Write("music/Playlist A/old.opus.part");
        Old(partial);
        var m3u = Write("music/Playlist A/Playlist A.m3u8");
        Old(m3u);
        var cover = Write("covers/pl-a.jpg");
        var jellyfin = Path.Combine(_root, "jellyfin");
        Directory.CreateDirectory(jellyfin);
        var jellyfinSong = Path.Combine(jellyfin, "Late Night Drive", "01 - Midnight.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(jellyfinSong)!);
        await File.WriteAllBytesAsync(jellyfinSong, TestAudio.MinimalMp3());
        Old(jellyfinSong);
        int trackId;
        using (var db = _factory.CreateDbContext())
        {
            var playlist = db.Playlists.Single();
            playlist.CoverImagePath = cover;
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "managed-jellyfin",
                Name = "Jellyfin Music",
                RootPath = jellyfin,
                Format = "auto",
                Layout = "album",
                ManagedBy = "jellyfin:1",
                AlwaysInclude = true,
                Enabled = true,
                Priority = 2,
            });
            var track = new TrackEntity
            {
                MelodyId = "mb-keep", Title = "Keep",
                PlaylistEntityId = "pl-a", DownloadStatus = "downloaded",
                CurrentPath = null,
            };
            db.Tracks.Add(track);
            db.SaveChanges();
            trackId = track.Id;
            db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
            {
                TrackId = trackId,
                ProfileId = "managed-jellyfin",
                Path = jellyfinSong,
            });
            db.SaveChanges();
        }
        var initial = await _scan.ScanAsync();
        var choices = initial.Findings
            .Where(finding => finding.Preselected)
            .Select(LeftoverSelection.From)
            .ToList();

        await _cleanup.RemoveAsync(choices);

        using var check = _factory.CreateDbContext();
        Assert.Multiple(() =>
        {
            Assert.That(check.Playlists.Count(), Is.EqualTo(1));
            Assert.That(check.Tracks.Count(), Is.EqualTo(1));
            Assert.That(check.TrackArchiveCopies.Count(), Is.EqualTo(1));
            Assert.That(check.ArchiveProfiles.Count(), Is.EqualTo(1));
            Assert.That(check.Playlists.Single().CoverImagePath, Is.EqualTo(cover));
            Assert.That(File.Exists(cover), Is.True);
            Assert.That(File.Exists(m3u), Is.True, "M3U files are never removed");
            Assert.That(File.Exists(jellyfinSong), Is.True,
                "a Jellyfin link with a copy row stays");
            Assert.That(initial.Findings.Any(finding => finding.Path == jellyfinSong), Is.False);
            Assert.That(initial.Findings.Any(finding => finding.Path == m3u), Is.False);
        });
    }
}
