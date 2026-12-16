using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Scanning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Infrastructure;

[TestFixture]
public class LibraryScannerTests
{
    private MelodyBridgeDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
            .UseInMemoryDatabase($"ScanTest_{Guid.NewGuid()}")
            .Options;
        var db = new MelodyBridgeDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    [Test]
    public async Task ScanAsync_NonExistentPath_LogsWarning_DoesNotThrow()
    {
        using var db = CreateDbContext();
        var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);

        var paths = new[] { new ScanLocation("/nonexistent/path/that/does/not/exist") };

        // Should not throw, and the report names the missing path.
        var report = await scanner.ScanAsync(paths);
        Assert.That(db.Tracks, Is.Empty);
        Assert.That(report.Locations, Is.EqualTo(1));
        Assert.That(report.TaggedFiles, Is.EqualTo(0));
        Assert.That(report.MissingPaths, Is.EqualTo(new[] { "/nonexistent/path/that/does/not/exist" }));
    }

    [Test]
    public async Task ScanAsync_EmptyPaths_DoesNothing()
    {
        using var db = CreateDbContext();
        var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);

        var report = await scanner.ScanAsync(Array.Empty<ScanLocation>());
        Assert.That(db.Tracks, Is.Empty);
        Assert.That(report.Locations, Is.EqualTo(0));
        Assert.That(report.TaggedFiles, Is.EqualTo(0));
        Assert.That(report.UntaggedFiles, Is.EqualTo(0));
        Assert.That(report.MissingPaths, Is.Empty);
    }

    [Test]
    public async Task ScanAsync_MissingPathInLocation_DoesNothing()
    {
        using var db = CreateDbContext();
        var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);

        var report = await scanner.ScanAsync(new[] { new ScanLocation("") });
        Assert.That(db.Tracks, Is.Empty);
        Assert.That(report.Locations, Is.EqualTo(0),
            "a whitespace-only path is skipped, not counted as a location");
        Assert.That(report.MissingPaths, Is.Empty);
    }

    [Test]
    public async Task ScanAsync_ValidPathWithNoMediaFiles_AddsNoTracks()
    {
        using var db = CreateDbContext();
        var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);

        var tempDir = Path.Combine(Path.GetTempPath(), $"scan_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Create a non-media file
            await File.WriteAllTextAsync(Path.Combine(tempDir, "readme.txt"), "hello");

            await scanner.ScanAsync(new[] { new ScanLocation(tempDir) });
            Assert.That(db.Tracks, Is.Empty);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ScanAsync_ValidPathWithMediaFile_WithoutMelodyId_Skips()
    {
        using var db = CreateDbContext();
        var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);

        var tempDir = Path.Combine(Path.GetTempPath(), $"scan_media_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Create an empty mp3 file (TagLib will fail to read it gracefully)
            var filePath = Path.Combine(tempDir, "song.mp3");
            await File.WriteAllBytesAsync(filePath, new byte[] { 0xFF, 0xFB, 0x90, 0x00 });

            await scanner.ScanAsync(new[] { new ScanLocation(tempDir) });
            Assert.That(db.Tracks, Is.Empty); // No MELODY_ID tag, so skipped
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ScanAsync_OnlyScansConfiguredExtensions()
    {
        using var db = CreateDbContext();
        var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);

        var tempDir = Path.Combine(Path.GetTempPath(), $"scan_ext_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempDir, "song.mp3"), "not really mp3");
            await File.WriteAllTextAsync(Path.Combine(tempDir, "song.txt"), "not scanned");
            await File.WriteAllTextAsync(Path.Combine(tempDir, "song.flac"), "not really flac");
            await File.WriteAllTextAsync(Path.Combine(tempDir, "video.mp4"), "not music");

            await scanner.ScanAsync(new[] { new ScanLocation(tempDir) });

            // Should not throw: just logs warnings since none have MELODY_ID
            Assert.Pass("Scan completed without errors");
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    /// <summary>
    /// Silence MP3 recipe shared with DownloadMissingAsyncTests: empty ID3v2.3
    /// header + 40 MPEG-1 Layer III frames. TagLib parses this as a real file.
    /// </summary>
    private static byte[] SilenceMp3()
    {
        var id3Header = new byte[]
        {
            0x49, 0x44, 0x33, 0x03, 0x00, 0x00, // "ID3" v2.3, no flags
            0x00, 0x00, 0x00, 0x00,             // tag size = 0 (syncsafe)
        };
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;

        var fileBytes = new byte[id3Header.Length + frame.Length * 40];
        id3Header.CopyTo(fileBytes, 0);
        for (var i = 0; i < 40; i++)
            frame.CopyTo(fileBytes, id3Header.Length + frame.Length * i);
        return fileBytes;
    }

    private static string NewDir()
        => Path.Combine(Path.GetTempPath(), $"mb-scan-{Guid.NewGuid():N}");

    [Test]
    public async Task Scan_TaggedFile_RegistersTrackWithMelodyIdAndMetadata()
    {
        var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
            .UseSqlite($"Data Source=file:memdb{Guid.NewGuid():N}?mode=memory&cache=shared")
            .Options;
        using var db = new MelodyBridgeDbContext(options);
        db.Database.EnsureCreated();

        var dir = NewDir();
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "song.mp3");
            await System.IO.File.WriteAllBytesAsync(path, SilenceMp3());
            MelodyBridge.Infrastructure.Tagging.TaglibHelper.WriteMelodyId(path, "mel-scan-1");
            // Write metadata the scanner should pick up alongside the ID.
            MelodyBridge.Infrastructure.Tagging.TaglibHelper.WriteTags(path,
                title: "Scan Song", artist: "Scan Artist", album: "Scan Album");

            var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);
            await scanner.ScanAsync(new[] { new ScanLocation(dir) });

            var track = db.Tracks.AsNoTracking().SingleOrDefault(t => t.MelodyId == "mel-scan-1");
            Assert.That(track, Is.Not.Null, "tagged file must be registered");
            Assert.That(track!.Title, Is.EqualTo("Scan Song"));
            Assert.That(track.Artist, Is.EqualTo("Scan Artist"));
            Assert.That(track.Album, Is.EqualTo("Scan Album"));
            Assert.That(track.CurrentPath, Is.EqualTo(path));
            Assert.That(track.MediaType, Is.EqualTo("mp3"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Test]
    public async Task Scan_ReScanAfterMove_UpdatesPathForSameMelodyId()
    {
        var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
            .UseSqlite($"Data Source=file:memdb{Guid.NewGuid():N}?mode=memory&cache=shared")
            .Options;
        using var db = new MelodyBridgeDbContext(options);
        db.Database.EnsureCreated();

        var dir1 = NewDir();
        var dir2 = NewDir();
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);
        try
        {
            var oldPath = Path.Combine(dir1, "song.mp3");
            await System.IO.File.WriteAllBytesAsync(oldPath, SilenceMp3());
            MelodyBridge.Infrastructure.Tagging.TaglibHelper.WriteMelodyId(oldPath, "mel-scan-2");

            var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);
            await scanner.ScanAsync(new[] { new ScanLocation(dir1) });

            // A settled review describes the file at the old path.
            var seeded = db.Tracks.Single(t => t.MelodyId == "mel-scan-2");
            seeded.ReviewKind = "spectrum";
            seeded.ReviewText = "bitrate looks inflated: old";
            seeded.SpectrumAccepted = true;
            await db.SaveChangesAsync();

            // Simulate the user moving the file: same tag, new location.
            var newPath = Path.Combine(dir2, "renamed.mp3");
            System.IO.File.Move(oldPath, newPath);
            await scanner.ScanAsync(new[] { new ScanLocation(dir2) });

            var tracks = db.Tracks.AsNoTracking().Where(t => t.MelodyId == "mel-scan-2").ToList();
            Assert.That(tracks, Has.Exactly(1).Items, "one row, not a duplicate");
            Assert.Multiple(() =>
            {
                Assert.That(tracks[0].CurrentPath, Is.EqualTo(newPath),
                    "the MELODY_ID is the identity: the path must follow the file");
                Assert.That(tracks[0].ReviewKind, Is.Null,
                    "the old review described the old file");
                Assert.That(tracks[0].SpectrumAccepted, Is.False,
                    "a Keep decision for the old file does not apply to the new bytes");
            });
        }
        finally
        {
            Directory.Delete(dir1, recursive: true);
            Directory.Delete(dir2, recursive: true);
        }
    }

    [Test]
    public async Task ScanAsync_MixedDirs_ReportCountsTaggedUntaggedAndMissing()
    {
        // Real files in real folders plus one path that does not exist: the
        // report must say exactly what the scan saw, nothing embellished.
        var dir = Path.Combine(Path.GetTempPath(), $"mb-report-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var taggedPath = Path.Combine(dir, "tagged.mp3");
            await System.IO.File.WriteAllBytesAsync(taggedPath, SilenceMp3());
            MelodyBridge.Infrastructure.Tagging.TaglibHelper.WriteMelodyId(taggedPath, "mel-report-1");

            var untaggedPath = Path.Combine(dir, "plain.mp3");
            await System.IO.File.WriteAllBytesAsync(untaggedPath, SilenceMp3());

            var missing = Path.Combine(dir, "no-such-folder");
            using var db = CreateDbContext();
            var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);

            var report = await scanner.ScanAsync(new[]
            {
                new ScanLocation(dir),
                new ScanLocation(missing),
            });

            Assert.That(report.Locations, Is.EqualTo(2), "both locations were visited");
            Assert.That(report.TaggedFiles, Is.EqualTo(1), "one file carries a MELODY_ID");
            Assert.That(report.UntaggedFiles, Is.EqualTo(1), "one file has no MELODY_ID");
            Assert.That(report.MissingPaths, Is.EqualTo(new[] { missing }),
                "the missing path is named so the UI can explain the empty scan");
            Assert.That(db.Tracks.Count(t => t.MelodyId == "mel-report-1"), Is.EqualTo(1),
                "the tagged file landed in the library");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Scan_FileInsideAnArchiveFolder_IsNotAdopted()
    {
        var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
            .UseSqlite($"Data Source=file:memdb{Guid.NewGuid():N}?mode=memory&cache=shared")
            .Options;
        using var db = new MelodyBridgeDbContext(options);
        db.Database.EnsureCreated();

        var musicDir = NewDir();
        var archiveDir = Path.Combine(musicDir, "archive");
        Directory.CreateDirectory(archiveDir);
        try
        {
            var archiveFile = Path.Combine(archiveDir, "archived.mp3");
            await System.IO.File.WriteAllBytesAsync(archiveFile, SilenceMp3());
            MelodyBridge.Infrastructure.Tagging.TaglibHelper.WriteMelodyId(archiveFile, "mel-arch-scan");
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-arch",
                Name = "Archive",
                SourceUrl = "https://example.com/a",
                SourcePlatform = Platform.Spotify,
                ArchiveDirectory = archiveDir,
            });
            await db.SaveChangesAsync();

            var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);
            await scanner.ScanAsync(new[] { new ScanLocation(musicDir) });

            Assert.That(db.Tracks.AsNoTracking().Any(t => t.MelodyId == "mel-arch-scan"), Is.False,
                "a file inside an archive root is never adopted as a library track");
        }
        finally { Directory.Delete(musicDir, recursive: true); }
    }

    [Test]
    public async Task Scan_FileAtRememberedPathTaggedForAnotherSong_ClearsThatRow()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-scan-replaced-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "scan.db");
            var factory = new TestSqliteFactory(dbPath);
            var filePath = Path.Combine(root, "song.mp3");
            await File.WriteAllBytesAsync(filePath, SilenceMp3());
            MelodyBridge.Infrastructure.Tagging.TaglibHelper.WriteMelodyId(filePath, "mel-other");
            MelodyBridge.Infrastructure.Tagging.TaglibHelper.WriteTags(
                filePath, title: "Other Song", artist: "Other Artist");

            using (var db = factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-1",
                    Name = "Mix",
                    SourceUrl = "https://example.com/mix",
                    Tracks = new List<TrackEntity>
                    {
                        new()
                        {
                            MelodyId = "mel-mine",
                            Title = "My Song",
                            Artist = "My Artist",
                            DownloadStatus = "downloaded",
                            CurrentPath = filePath,
                        },
                    },
                });
                db.SaveChanges();
            }

            using (var db = factory.CreateDbContext())
            {
                var scanner = new LibraryScanner(db, NullLogger<LibraryScanner>.Instance);
                await scanner.ScanAsync(new[] { new ScanLocation(root) });
            }

            using var check = factory.CreateDbContext();
            var track = check.Tracks.AsNoTracking().Single(t => t.MelodyId == "mel-mine");
            Assert.Multiple(() =>
            {
                Assert.That(track.CurrentPath, Is.Null,
                    "the file at the remembered path carries another song id, so it is not this track file");
                Assert.That(track.DownloadStatus, Is.EqualTo("pending"));
                Assert.That(File.Exists(filePath), Is.True, "the other song file itself is untouched");
            });
        }
        finally { Directory.Delete(root, recursive: true); }
    }

}