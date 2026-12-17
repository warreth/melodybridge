using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public class LocalScanServiceTests
{
    private string _root = null!;
    private string _music = null!;
    private string _archive = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private SettingsStore _settings = null!;
    private LocalScanService _scan = null!;

    [SetUp]
    public void Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-lscan-{Guid.NewGuid():N}");
        _music = Path.Combine(_root, "music");
        _archive = Path.Combine(_root, "prod");
        Directory.CreateDirectory(_music);
        Directory.CreateDirectory(_archive);
        _dbPath = Path.Combine(_root, "scan.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        _settings = new SettingsStore(_factory);
        _settings.SetAsync("music_path", _music).GetAwaiter().GetResult();
        _settings.SetAsync("archive_path", _archive).GetAwaiter().GetResult();
        _settings.SetAsync("playlist_folders", "true").GetAwaiter().GetResult();
        _settings.SetAsync(PlaylistStore.DedupSettingKey, "false").GetAwaiter().GetResult();
        _scan = new LocalScanService(
            _factory, _settings, new DataChangeTracker(), NullLogger<LocalScanService>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public async Task ScanPlaylistAsync_ArchiveRootPlaylist_LinksFilesEvenWithDedupDisabled()
    {
        var playlistFolder = Path.Combine(_archive, "ROCK WERCHTER 2027");
        Directory.CreateDirectory(playlistFolder);
        var mp3 = Path.Combine(playlistFolder, "01 - Track One.mp3");
        File.WriteAllBytes(mp3, new byte[] { 0x49, 0x44, 0x33, 3, 0, 0, 0, 0, 0, 0 });

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-rw",
                Name = "ROCK WERCHTER 2027",
                SourceUrl = "https://example.com/rw",
                TargetDirectory = _archive,
                UsePlaylistSubfolder = true,
                PreferredFormat = "mp3",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "mb-rw-1",
                        Title = "Track One",
                        Artist = "Band A",
                        Position = 0,
                        DownloadStatus = "pending",
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var result = await _scan.ScanPlaylistAsync("pl-rw");

        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.ScannedFiles, Is.EqualTo(1));
            Assert.That(result.LinkedReady, Is.EqualTo(1));
            Assert.That(track.CurrentPath, Is.EqualTo(mp3));
            Assert.That(track.DownloadStatus, Is.EqualTo("downloaded"));
        });
    }

    [Test]
    public async Task ScanPlaylistAsync_FlacPlaylist_FlagsLowerQualityAsUpgradeable_AndKeepAccepts()
    {
        var playlistFolder = Path.Combine(_music, "HiRes Mix");
        Directory.CreateDirectory(playlistFolder);
        var opusFile = Path.Combine(playlistFolder, "01 - Velvet.opus");
        File.WriteAllBytes(opusFile, new byte[] { 0x4F, 0x67, 0x67, 0x53, 0 });

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-flac",
                Name = "HiRes Mix",
                SourceUrl = "https://example.com/hires",
                TargetDirectory = _music,
                UsePlaylistSubfolder = true,
                PreferredFormat = "flac",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "mb-flac-1",
                        Title = "Velvet",
                        Artist = "Artist X",
                        Position = 0,
                        DownloadStatus = "pending",
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var result = await _scan.ScanPlaylistAsync("pl-flac");

        await using (var check = await _factory.CreateDbContextAsync())
        {
            var track = await check.Tracks.AsNoTracking().SingleAsync();
            Assert.Multiple(() =>
            {
                Assert.That(result.LinkedUpgradeable, Is.EqualTo(1));
                Assert.That(result.LinkedReady, Is.EqualTo(0));
                Assert.That(track.CurrentPath, Is.EqualTo(opusFile));
                Assert.That(track.DownloadStatus, Is.EqualTo("upgradeable"));
                Assert.That(track.Warning, Does.Contain("below requested flac"));
            });
        }

        // Verify "Keep" accepts the local lower-quality file via DownloadPipeline.ResolveQualityReviewAsync
        var claims = new LiveTrackClaims();
        var linker = new TrackLinker(
            _factory, _settings, new HardLinkService(), NullLogger<TrackLinker>.Instance, null, claims);
        var pipeline = new DownloadPipeline(
            _factory, new Moq.Mock<MelodyBridge.Core.IDownloadManager>().Object, _settings, linker,
            null, null, null,
            NullLogger<DownloadPipeline>.Instance,
            () => new MelodyBridge.Infrastructure.Audio.VerificationOptions(
                MelodyBridge.Infrastructure.Audio.SpectrumMode.Off),
            claims: claims);

        int trackId;
        await using (var db = await _factory.CreateDbContextAsync())
            trackId = (await db.Tracks.AsNoTracking().SingleAsync()).Id;

        var kept = await pipeline.ResolveQualityReviewAsync(trackId, MelodyBridge.Core.QualityReviewAction.Keep);
        await using var checkKept = await _factory.CreateDbContextAsync();
        var keptTrack = await checkKept.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.True);
            Assert.That(keptTrack.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(keptTrack.SpectrumAccepted, Is.True);
            Assert.That(keptTrack.Warning, Is.Null);
        });
    }

    [Test]
    public async Task ScanPlaylistAsync_UntaggedFilename_NeverMatchesWhenAmbiguousOrModifierMismatches()
    {
        var playlistFolder = Path.Combine(_music, "Indie");
        Directory.CreateDirectory(playlistFolder);
        var fileA = Path.Combine(playlistFolder, "Sunrise.mp3");
        File.WriteAllBytes(fileA, new byte[] { 0x49, 0x44, 0x33 });

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-indie",
                Name = "Indie",
                SourceUrl = "https://example.com/indie",
                TargetDirectory = _music,
                UsePlaylistSubfolder = true,
                PreferredFormat = "auto",
                Tracks = new List<TrackEntity>
                {
                    new() { Id = 1, MelodyId = "m1", Title = "Sunrise", Artist = "A", Position = 0, DownloadStatus = "pending" },
                    new() { Id = 2, MelodyId = "m2", Title = "Sunrise Part 2", Artist = "A", Position = 1, DownloadStatus = "pending" },
                },
            });
            await db.SaveChangesAsync();
        }

        var result = await _scan.ScanPlaylistAsync("pl-indie");

        await using var check = await _factory.CreateDbContextAsync();
        var tracks = await check.Tracks.AsNoTracking().OrderBy(t => t.Position).ToListAsync();
        // Track 1 matches "Sunrise.mp3" while Track 2 ("Sunrise Part 2") does not contain Track 2 in "Sunrise".
        Assert.That(tracks[0].CurrentPath, Is.EqualTo(fileA));
        Assert.That(tracks[0].DownloadStatus, Is.EqualTo("downloaded"));
        Assert.That(tracks[1].CurrentPath, Is.Null);
        Assert.That(tracks[1].DownloadStatus, Is.EqualTo("pending"));
        Assert.That(result.LinkedReady, Is.EqualTo(1));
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
    public async Task ScanPlaylistAsync_IsrcSpellingDifference_MatchesByNormalizedIsrc()
    {
        var playlistFolder = Path.Combine(_music, "Isrc Mix");
        Directory.CreateDirectory(playlistFolder);
        var file = Path.Combine(playlistFolder, "mystery.mp3");
        File.WriteAllBytes(file, SilenceMp3());
        TaglibHelper.WriteExternalIds(file, "NLB931100460", null);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-isrc",
                Name = "Isrc Mix",
                SourceUrl = "https://example.com/isrc",
                TargetDirectory = _music,
                UsePlaylistSubfolder = true,
                PreferredFormat = "auto",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "spotify:isotest",
                        Title = "Hyphen Song",
                        Artist = "Some Artist",
                        Isrc = "NL-B93-11-00460",
                        Position = 0,
                        DownloadStatus = "pending",
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var result = await _scan.ScanPlaylistAsync("pl-isrc");

        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.LinkedReady, Is.EqualTo(1),
                "NL-B93-11-00460 and NLB931100460 are the same ISRC");
            Assert.That(track.CurrentPath, Is.EqualTo(file));
            Assert.That(track.DownloadStatus, Is.EqualTo("downloaded"));
        });
    }

    [Test]
    public async Task ScanPlaylistAsync_CurrentPathFileTaggedForAnotherSong_IsNotKeptDownloaded()
    {
        var playlistFolder = Path.Combine(_music, "Mismatch");
        Directory.CreateDirectory(playlistFolder);
        var file = Path.Combine(playlistFolder, "song.mp3");
        File.WriteAllBytes(file, SilenceMp3());
        TaglibHelper.WriteMelodyId(file, "mel-other");
        TaglibHelper.WriteTags(file, title: "Other Song", artist: "Other Artist");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-mismatch",
                Name = "Mismatch",
                SourceUrl = "https://example.com/mismatch",
                TargetDirectory = _music,
                UsePlaylistSubfolder = true,
                PreferredFormat = "auto",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "mel-mine",
                        Title = "My Song",
                        Artist = "My Artist",
                        Position = 0,
                        DownloadStatus = "downloaded",
                        CurrentPath = file,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        await _scan.ScanPlaylistAsync("pl-mismatch");

        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(track.DownloadStatus, Is.EqualTo("pending"),
                "the file at the remembered path is another song, so this row has no file");
            Assert.That(track.CurrentPath, Is.Null);
            Assert.That(File.Exists(file), Is.True, "the other song file itself is untouched");
        });
    }

    [Test]
    public async Task ScanPlaylistAsync_SpectrumAcceptedNewMatch_LinksAsDownloaded()
    {
        var playlistFolder = Path.Combine(_music, "Spectrum Mix");
        Directory.CreateDirectory(playlistFolder);
        var file = Path.Combine(playlistFolder, "s.mp3");
        File.WriteAllBytes(file, SilenceMp3());
        TaglibHelper.WriteMelodyId(file, "mel-spec");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-spec",
                Name = "Spectrum Mix",
                SourceUrl = "https://example.com/spec",
                TargetDirectory = _music,
                UsePlaylistSubfolder = true,
                PreferredFormat = "flac",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "mel-spec",
                        Title = "Spec Song",
                        Artist = "Spec Artist",
                        Position = 0,
                        DownloadStatus = "pending",
                        SpectrumAccepted = true,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        await _scan.ScanPlaylistAsync("pl-spec");

        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(track.CurrentPath, Is.EqualTo(file));
            Assert.That(track.DownloadStatus, Is.EqualTo("downloaded"),
                "an accepted spectrum file links as downloaded, same as the verify branch");
        });
    }

    [Test]
    public async Task ScanPlaylistAsync_OpusPlaylist_WithFlacFile_MarksDownloadedAndClearsStaleWarning()
    {
        var playlistFolder = Path.Combine(_music, "Rock Werchter");
        Directory.CreateDirectory(playlistFolder);
        var flacFile = Path.Combine(playlistFolder, "The Neighbourhood - Sweater Weather.flac");
        File.WriteAllBytes(flacFile, new byte[] { 0x66, 0x4C, 0x61, 0x43, 0 });
        TaglibHelper.WriteMelodyId(flacFile, "mel-rw-73");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-opus",
                Name = "Rock Werchter",
                SourceUrl = "https://example.com/rw",
                TargetDirectory = _music,
                UsePlaylistSubfolder = true,
                PreferredFormat = "opus",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "mel-rw-73",
                        Title = "Sweater Weather",
                        Artist = "The Neighbourhood",
                        Position = 0,
                        DownloadStatus = "upgradeable",
                        CurrentPath = flacFile,
                        MediaType = "flac",
                        Bitrate = 900,
                        AutoUpgradeAttempted = true,
                        Warning = "Local file is flac 900 kbps, below requested opus.",
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        var result = await _scan.ScanPlaylistAsync("pl-opus");

        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.LinkedReady, Is.EqualTo(1));
            Assert.That(result.LinkedUpgradeable, Is.EqualTo(0));
            Assert.That(track.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(track.Warning, Is.Null);
            Assert.That(track.AutoUpgradeAttempted, Is.False);
        });
    }

    [Test]
    public async Task ScanPlaylistAsync_MovedFile_RelinksAcrossFoldersAndClearsMissingWarning()
    {
        var movedFolder = Path.Combine(_music, "Other Folder");
        Directory.CreateDirectory(movedFolder);
        var movedFile = Path.Combine(movedFolder, "Bart Peeters - Brood voor Morgenvroeg.mp3");
        File.WriteAllBytes(movedFile, SilenceMp3());
        TaglibHelper.WriteMelodyId(movedFile, "mel-moved-1");

        var missingFolder = Path.Combine(_music, "Vloams");
        Directory.CreateDirectory(missingFolder);
        var stalePath = Path.Combine(missingFolder, "Bart Peeters - Brood voor Morgenvroeg.mp3");

        var verifiedFile = Path.Combine(missingFolder, "Ed Sheeran - Photograph.mp3");
        File.WriteAllBytes(verifiedFile, SilenceMp3());
        TaglibHelper.WriteMelodyId(verifiedFile, "mel-stale-warn");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-vloams",
                Name = "Vloams",
                SourceUrl = "https://example.com/vloams",
                TargetDirectory = missingFolder,
                UsePlaylistSubfolder = false,
                PreferredFormat = "auto",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "mel-moved-1",
                        Title = "Brood voor Morgenvroeg",
                        Artist = "Bart Peeters",
                        Position = 0,
                        DownloadStatus = "downloaded",
                        CurrentPath = stalePath,
                        Warning = "file missing on disk, will re-download",
                    },
                    new()
                    {
                        MelodyId = "mel-stale-warn",
                        Title = "Photograph",
                        Artist = "Ed Sheeran",
                        Position = 1,
                        DownloadStatus = "downloaded",
                        CurrentPath = verifiedFile,
                        Warning = "file missing on disk, will re-download",
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        await _scan.ScanPlaylistAsync("pl-vloams");

        await using var check = await _factory.CreateDbContextAsync();
        var tracks = await check.Tracks.AsNoTracking().OrderBy(t => t.Position).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(tracks[0].CurrentPath, Is.EqualTo(movedFile));
            Assert.That(tracks[0].DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(tracks[0].Warning, Is.Null);

            Assert.That(tracks[1].CurrentPath, Is.EqualTo(verifiedFile));
            Assert.That(tracks[1].DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(tracks[1].Warning, Is.Null);
        });
    }

    [Test]
    public async Task ScanPlaylistAsync_FlacPlaylist_WithOpusFile_AttemptsUpgradeOnceAndKeepsLocalFile()
    {
        var playlistFolder = Path.Combine(_music, "Flac Target");
        Directory.CreateDirectory(playlistFolder);
        var opusFile = Path.Combine(playlistFolder, "Artist - Lower.opus");
        File.WriteAllBytes(opusFile, new byte[] { 0x4F, 0x67, 0x67, 0x53, 0 });
        TaglibHelper.WriteMelodyId(opusFile, "mel-up-once");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-flac-once",
                Name = "Flac Target",
                SourceUrl = "https://example.com/flac-once",
                TargetDirectory = _music,
                UsePlaylistSubfolder = true,
                PreferredFormat = "flac",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "mel-up-once",
                        Title = "Lower",
                        Artist = "Artist",
                        Position = 0,
                        DownloadStatus = "pending",
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        await _scan.ScanPlaylistAsync("pl-flac-once");

        var downloader = new Moq.Mock<MelodyBridge.Core.IDownloadManager>();
        downloader.Setup(d => d.DownloadTrackAsync(
                Moq.It.IsAny<MelodyBridge.Core.TrackQuery>(),
                Moq.It.IsAny<string>(),
                Moq.It.IsAny<string>(),
                Moq.It.IsAny<MelodyBridge.Core.DownloadFallback?>(),
                Moq.It.IsAny<string?>(),
                Moq.It.IsAny<CancellationToken>(),
                Moq.It.IsAny<MelodyBridge.Core.DownloadJournal?>()))
            .Returns(Task.FromResult<string?>(null));
        downloader.Setup(d => d.LastFailure(Moq.It.IsAny<string>()))
            .Returns("no lossless source found");

        var claims = new LiveTrackClaims();
        var linker = new TrackLinker(
            _factory, _settings, new HardLinkService(), NullLogger<TrackLinker>.Instance, null, claims);
        var pipeline = new DownloadPipeline(
            _factory, downloader.Object, _settings, linker,
            null, null, null,
            NullLogger<DownloadPipeline>.Instance,
            () => new MelodyBridge.Infrastructure.Audio.VerificationOptions(
                MelodyBridge.Infrastructure.Audio.SpectrumMode.Off),
            claims: claims);

        var firstRun = await pipeline.DownloadMissingAsync("pl-flac-once");
        var secondRun = await pipeline.DownloadMissingAsync("pl-flac-once");

        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(firstRun, Is.EqualTo((0, 0)),
                "a failed upgrade keeps the local file instead of marking the track failed");
            Assert.That(secondRun, Is.EqualTo((0, 0)),
                "the second batch run skips an already attempted upgrade");
            downloader.Verify(d => d.DownloadTrackAsync(
                Moq.It.IsAny<MelodyBridge.Core.TrackQuery>(),
                Moq.It.IsAny<string>(),
                Moq.It.IsAny<string>(),
                Moq.It.IsAny<MelodyBridge.Core.DownloadFallback?>(),
                Moq.It.IsAny<string?>(),
                Moq.It.IsAny<CancellationToken>(),
                Moq.It.IsAny<MelodyBridge.Core.DownloadJournal?>()),
                Moq.Times.Once());
            Assert.That(track.DownloadStatus, Is.EqualTo("upgradeable"));
            Assert.That(track.AutoUpgradeAttempted, Is.True);
            Assert.That(track.CurrentPath, Is.EqualTo(opusFile));
            Assert.That(File.Exists(opusFile), Is.True);
        });
    }

    [Test]
    public async Task ScanPlaylistAsync_InProgressTrack_IsSkippedAndUntouched()
    {
        var playlistFolder = Path.Combine(_music, "Active Run");
        Directory.CreateDirectory(playlistFolder);
        var file = Path.Combine(playlistFolder, "active.mp3");
        File.WriteAllBytes(file, SilenceMp3());
        TaglibHelper.WriteMelodyId(file, "mel-in-flight");

        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-active",
                Name = "Active Run",
                SourceUrl = "https://example.com/active",
                TargetDirectory = _music,
                UsePlaylistSubfolder = true,
                PreferredFormat = "mp3",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "mel-in-flight",
                        Title = "Active",
                        Artist = "Artist",
                        Position = 0,
                        DownloadStatus = "in_progress",
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        await _scan.ScanPlaylistAsync("pl-active");

        await using var check = await _factory.CreateDbContextAsync();
        var track = await check.Tracks.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(track.DownloadStatus, Is.EqualTo("in_progress"),
                "scan must never steal or overwrite an active download claim");
            Assert.That(track.CurrentPath, Is.Null);
        });
    }
}
