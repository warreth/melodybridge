using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using MelodyBridge.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
[Category("Dedup")]
public class QualityUpgradeTests
{
    [Test]
    public void DedupQuality_StrictUpgrade_And_CodecFloors_WorkAsExpected()
    {
        var flac = new DownloadQuality(AudioFormat.Flac);
        var mp3High = new DownloadQuality(AudioFormat.Mp3, 256, 320);
        var aacHigh = new DownloadQuality(AudioFormat.Aac, 256, 320);
        var presetHigh = QualityPresets.ToQuality(QualityPresets.Id.HighQuality);

        Assert.Multiple(() =>
        {
            Assert.That(DedupQuality.FormatEquals("vorbis", "opus"), Is.False,
                "vorbis codec must stay distinct from opus");
            Assert.That(DedupQuality.FormatEquals("ogg vorbis", "vorbis"), Is.True);
            Assert.That(DedupQuality.FormatEquals("m4a", "aac"), Is.True);

            Assert.That(DedupQuality.Matches("opus", 128, presetHigh), Is.True);
            Assert.That(DedupQuality.Matches("aac", 192, presetHigh), Is.True);
            Assert.That(DedupQuality.Matches("mp3", 256, presetHigh), Is.True);
            Assert.That(DedupQuality.Matches("mp3", 96, presetHigh), Is.False,
                "low-bitrate mp3 must not satisfy High Quality");
            Assert.That(DedupQuality.Matches("flac", 900, presetHigh), Is.False,
                "High Quality rejects lossless files");

            Assert.That(DedupQuality.IsStrictUpgrade("opus", 128, flac), Is.True);
            Assert.That(DedupQuality.IsStrictUpgrade("mp3", 320, flac), Is.True);
            Assert.That(DedupQuality.IsStrictUpgrade("mp3", 96, mp3High), Is.True);
            Assert.That(DedupQuality.IsStrictUpgrade("mp3", 96, presetHigh), Is.True);

            Assert.That(DedupQuality.IsStrictUpgrade("flac", 900, mp3High), Is.False,
                "downgrade from lossless to lossy stays a quality-review decision");
            Assert.That(DedupQuality.IsStrictUpgrade("mp3", 320, aacHigh), Is.False,
                "cross-container sidegrade at equal tier stays a quality-review decision");

            Assert.That(
                DedupQuality.QualityRank("flac", 900).CompareTo(DedupQuality.QualityRank("opus", 128)),
                Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task TrackLinker_RanksHigherQualityFirst_And_FindsOpusInArchiveDestinationPlaylist()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-rank-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "rank.db");
            var factory = new TestSqliteFactory(dbPath);
            var settings = new SettingsStore(factory);
            var musicDir = Path.Combine(root, "music");
            var archiveRoot = Path.Combine(root, "archive_root");
            var flacDir = Path.Combine(musicDir, "FLAC Mix");
            var opusInArchiveDir = Path.Combine(archiveRoot, "Opus Mix");
            var targetDir = Path.Combine(musicDir, "Wanted");
            Directory.CreateDirectory(flacDir);
            Directory.CreateDirectory(opusInArchiveDir);
            Directory.CreateDirectory(targetDir);

            var flacFile = Path.Combine(flacDir, "song.flac");
            var opusFile = Path.Combine(opusInArchiveDir, "song.opus");
            File.WriteAllText(flacFile, "flac bytes");
            File.WriteAllText(opusFile, "opus bytes");

            await using (var db = factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                db.DownloaderSettings.Add(new DownloaderSettingEntity { Key = "music_path", Value = musicDir });
                db.ArchiveProfiles.Add(new ArchiveProfileEntity
                {
                    Id = "arch-1",
                    Name = "Prod Archive",
                    RootPath = archiveRoot,
                    Enabled = true,
                });
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-flac",
                    Name = "FLAC Mix",
                    SourceUrl = "https://example.com/flac",
                    TargetDirectory = musicDir,
                    PreferredFormat = "flac",
                    Tracks =
                    {
                        new TrackEntity
                        {
                            MelodyId = "melody:rank-1",
                            Title = "Ranked Song",
                            Artist = "Artist",
                            DownloadStatus = "downloaded",
                            CurrentPath = flacFile,
                            MediaType = "flac",
                            Bitrate = 900,
                            IsHardLink = false,
                            LastSeenAt = DateTime.UtcNow.AddDays(-10),
                        },
                    },
                });
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-opus-arch",
                    Name = "Opus Mix",
                    SourceUrl = "https://example.com/opus",
                    TargetDirectory = archiveRoot,
                    PreferredFormat = "opus",
                    Tracks =
                    {
                        new TrackEntity
                        {
                            MelodyId = "melody:rank-1",
                            Title = "Ranked Song",
                            Artist = "Artist",
                            DownloadStatus = "downloaded",
                            CurrentPath = opusFile,
                            MediaType = "opus",
                            Bitrate = 128,
                            IsHardLink = false,
                            LastSeenAt = DateTime.UtcNow,
                        },
                        new TrackEntity
                        {
                            MelodyId = "melody:arch-only",
                            Title = "Archive Native Song",
                            Artist = "Artist",
                            DownloadStatus = "downloaded",
                            CurrentPath = opusFile,
                            MediaType = "opus",
                            Bitrate = 128,
                            IsHardLink = false,
                        },
                    },
                });
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-wanted",
                    Name = "Wanted",
                    SourceUrl = "https://example.com/wanted",
                    TargetDirectory = musicDir,
                    PreferredFormat = "flac",
                });
                await db.SaveChangesAsync();
            }

            var linker = new TrackLinker(factory, settings, new HardLinkService(), NullLogger<TrackLinker>.Instance);

            // FLAC older row beats newer Opus row.
            var matchFlac = await linker.FindCandidateAsync(
                "melody:rank-1", excludingTrackId: 0, CancellationToken.None, new DownloadQuality(AudioFormat.Flac));
            Assert.That(matchFlac, Is.Not.Null);
            Assert.That(matchFlac!.ExistingPath, Is.EqualTo(flacFile));

            // Track inside an archive-destination playlist is STILL visible as its own primary,
            // and TryLinkAsync returns UpgradeNeeded (not NoCandidate / QualityMismatch review).
            await using var linkDb = factory.CreateDbContext();
            var wantedRow = new TrackEntity
            {
                PlaylistEntityId = "pl-wanted",
                MelodyId = "melody:arch-only",
                Title = "Archive Native Song",
                Artist = "Artist",
                DownloadStatus = "pending",
            };
            linkDb.Tracks.Add(wantedRow);
            await linkDb.SaveChangesAsync();

            var outcome = await linker.TryLinkAsync(
                wantedRow, linkDb, new DownloadQuality(AudioFormat.Flac), pauseOnQualityMismatch: true, CancellationToken.None);
            Assert.Multiple(() =>
            {
                Assert.That(outcome, Is.EqualTo(TrackLinkOutcome.UpgradeNeeded));
                Assert.That(wantedRow.DownloadStatus, Is.EqualTo("pending"),
                    "strict upgrade must never pause in needs-review");
            });
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task AddingOpusTrack_ToFlacPlaylist_AutoDownloadsFlac_KeepsOpusFile_ReplacesCanonicalManaged_AndRestoresOnDelete()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-upgrade-flow-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var savedVerification = PlaylistStore.Verification;
        PlaylistStore.Verification = () => new MelodyBridge.Infrastructure.Audio.VerificationOptions(
            MelodyBridge.Infrastructure.Audio.SpectrumMode.Off);
        try
        {
            var dbPath = Path.Combine(root, "upgrade.db");
            var factory = new TestSqliteFactory(dbPath);
            var settings = new SettingsStore(factory);
            var hardLinks = new HardLinkService();
            var changes = new DataChangeTracker();
            var archiveCopies = new ArchiveCopyService(factory, settings, NullLogger<ArchiveCopyService>.Instance);

            var musicDir = Path.Combine(root, "music");
            var jellyfinDir = Path.Combine(root, "jellyfin");
            Directory.CreateDirectory(musicDir);
            Directory.CreateDirectory(jellyfinDir);

            var opusPlaylistDir = Path.Combine(musicDir, "Opus Mix");
            var flacPlaylistDir = Path.Combine(musicDir, "FLAC Favorites");
            Directory.CreateDirectory(opusPlaylistDir);
            Directory.CreateDirectory(flacPlaylistDir);

            var opusFile = Path.Combine(opusPlaylistDir, "Artist - Upgrade Song.opus");
            File.WriteAllText(opusFile, "real opus bytes");

            var servedFlac = Path.Combine(root, "serve.flac");
            if (!MakeRealFlac(servedFlac))
                Assert.Ignore("ffmpeg is required to produce a real FLAC fixture");

            await using (var db = factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                db.DownloaderSettings.Add(new DownloaderSettingEntity { Key = "music_path", Value = musicDir });
                db.ArchiveProfiles.Add(new ArchiveProfileEntity
                {
                    Id = "managed-jf",
                    Name = "Jellyfin",
                    RootPath = jellyfinDir,
                    Format = "auto",
                    Layout = ArchiveProfileLayouts.Album,
                    HardLink = true,
                    AlwaysInclude = true,
                    ManagedBy = "jellyfin:conn-1",
                    Enabled = true,
                });

                var opusPlaylist = new PlaylistEntity
                {
                    Id = "pl-opus",
                    Name = "Opus Mix",
                    SourceUrl = "https://example.com/opus",
                    TargetDirectory = musicDir,
                    PreferredFormat = "opus:128",
                    PublishToMediaServer = true,
                };
                var flacPlaylist = new PlaylistEntity
                {
                    Id = "pl-flac",
                    Name = "FLAC Favorites",
                    SourceUrl = "https://example.com/flac",
                    TargetDirectory = musicDir,
                    PreferredFormat = "flac",
                    PublishToMediaServer = true,
                };
                db.Playlists.AddRange(opusPlaylist, flacPlaylist);
                await db.SaveChangesAsync();

                var opusTrack = new TrackEntity
                {
                    PlaylistEntityId = "pl-opus",
                    MelodyId = "melody:up-1",
                    Title = "Upgrade Song",
                    Artist = "Artist",
                    Album = "Album",
                    Position = 0,
                    DownloadStatus = "downloaded",
                    CurrentPath = opusFile,
                    MediaType = "opus",
                    Bitrate = 128,
                    IsHardLink = false,
                };
                var flacTrackPending = new TrackEntity
                {
                    PlaylistEntityId = "pl-flac",
                    MelodyId = "melody:up-1",
                    Title = "Upgrade Song",
                    Artist = "Artist",
                    Album = "Album",
                    Position = 0,
                    DownloadStatus = null,
                };
                db.Tracks.AddRange(opusTrack, flacTrackPending);
                await db.SaveChangesAsync();

                // Initial managed Jellyfin link points to Opus.
                await archiveCopies.ArchiveExtraCopiesAsync(opusTrack, db);
                await db.SaveChangesAsync();
            }

            var jellyfinOpusPath = Path.Combine(jellyfinDir, "Artist", "Album", "Artist - Upgrade Song.opus");
            Assert.That(File.Exists(jellyfinOpusPath), Is.True, "managed Jellyfin initially serves the Opus link");

            var downloader = new FixedFileDownloader("serve", AudioFormat.Flac, servedFlac);
            var downloadManager = new DownloadManager(
                new ListDownloaderRegistry(downloader), NullLogger<DownloadManager>.Instance);
            var store = new PlaylistStore(
                factory, Array.Empty<ISourceProvider>(), downloadManager,
                NullLogger<PlaylistStore>.Instance, settings: settings, hardLinks: hardLinks,
                changes: changes, archiveCopies: archiveCopies);

            var (downloaded, failed) = await store.DownloadMissingAsync("pl-flac");

            Assert.Multiple(() =>
            {
                Assert.That((downloaded, failed), Is.EqualTo((1, 0)),
                    "FLAC playlist auto-downloads FLAC instead of pausing in needs-review");
                Assert.That(downloader.DownloadCalls, Is.EqualTo(1));
                Assert.That(File.Exists(opusFile), Is.True, "Opus playlist's original file survives");
                Assert.That(File.ReadAllText(opusFile), Is.EqualTo("real opus bytes"));
            });

            var jellyfinFlacFiles = Directory.GetFiles(jellyfinDir, "*.flac", SearchOption.AllDirectories);
            var jellyfinOpusFiles = Directory.GetFiles(jellyfinDir, "*.opus", SearchOption.AllDirectories);
            Assert.Multiple(() =>
            {
                Assert.That(jellyfinFlacFiles, Has.Length.EqualTo(1), "managed Jellyfin now holds the FLAC link");
                Assert.That(jellyfinOpusFiles, Is.Empty, "duplicate Opus link in managed Jellyfin was removed");
            });

            // Now delete the FLAC playlist and confirm managed Jellyfin restores the surviving Opus link.
            await store.DeleteAsync("pl-flac", deleteFiles: true);

            var restoredOpusFiles = Directory.GetFiles(jellyfinDir, "*.opus", SearchOption.AllDirectories);
            var remainingFlacFiles = Directory.GetFiles(jellyfinDir, "*.flac", SearchOption.AllDirectories);
            Assert.Multiple(() =>
            {
                Assert.That(remainingFlacFiles, Is.Empty, "deleted FLAC copy is removed from managed Jellyfin");
                Assert.That(restoredOpusFiles, Has.Length.EqualTo(1),
                    "surviving Opus playlist's canonical link is restored in managed Jellyfin");
                Assert.That(File.Exists(opusFile), Is.True);
            });
        }
        finally
        {
            PlaylistStore.Verification = savedVerification;
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task LikedFavorite_FromOpusArchiveRootPlaylist_AutoUpgradesToFlac_AndKeepsOpusIntact()
    {
        if (MelodyBridge.Infrastructure.Audio.SpectrumAnalyzer.FindBinary("ffmpeg") is null)
            Assert.Ignore("ffmpeg is required for this integration test");

        await using var rig = DownloadsTestRig.Create();
        var archiveRoot = Path.Combine(rig.Root, "prod-archive");
        var opusDir = Path.Combine(archiveRoot, "Opus Archive Playlist");
        Directory.CreateDirectory(opusDir);

        var liked = await rig.AddPlaylistAsync(
            "Liked Songs", sourceUrl: "spotify:liked", quality: "flac");
        var opusPlaylist = await rig.AddPlaylistAsync(
            "Opus Archive Playlist", quality: "opus:128");
        await using (var db = await rig.DbFactory.CreateDbContextAsync())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "prod-archive",
                Name = "Prod Archive",
                RootPath = archiveRoot,
                Enabled = true,
            });
            var row = await db.Playlists.FirstAsync(p => p.Id == opusPlaylist.Id);
            row.TargetDirectory = archiveRoot;
            await db.SaveChangesAsync();
        }

        var opusFile = Path.Combine(opusDir, "The Weeknd - Starboy.opus");
        File.Copy(rig.AudioFile("starboy", "opus"), opusFile, overwrite: true);
        await rig.AddTrackAsync(
            opusPlaylist.Id, "The Weeknd", "Starboy", "isrc:USUG11600976", opusFile,
            isrc: "USUG11600976", mediaType: "opus", bitrate: 128);

        var flacServed = rig.AudioFile("starboy-hq", "flac");
        rig.DownloadManager.Producer = (_, dir, id) =>
        {
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, $"{id ?? Guid.NewGuid().ToString("N")}.flac");
            File.Copy(flacServed, target, overwrite: true);
            return target;
        };

        rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "jf-starboy", "Starboy", "The Weeknd", "Starboy",
            TimeSpan.FromSeconds(3), opusFile, "USUG11600976", null, true));

        await rig.TwoWay.PollAsync();

        await using var verifyDb = await rig.DbFactory.CreateDbContextAsync();
        var likedRow = await verifyDb.Tracks.AsNoTracking()
            .SingleAsync(t => t.PlaylistEntityId == liked.Id);
        Assert.Multiple(() =>
        {
            Assert.That(likedRow.DownloadStatus, Is.EqualTo("downloaded"));
            Assert.That(likedRow.CurrentPath, Is.Not.Null);
            Assert.That(Path.GetExtension(likedRow.CurrentPath), Is.EqualTo(".flac").IgnoreCase);
            Assert.That(rig.DownloadManager.DownloadCalls, Is.GreaterThan(0),
                "liking an Opus song with FLAC Liked Songs must download FLAC");
            Assert.That(File.Exists(opusFile), Is.True,
                "the Opus playlist file inside the archive root must remain intact");
        });
    }

    [Test]
    public async Task ManualDownloadService_DownloadUrlAsync_ForwardsSelectedQuality()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-manual-q-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "manual.db");
            var factory = new TestSqliteFactory(dbPath);
            using (var db = factory.CreateDbContext())
                db.Database.EnsureCreated();

            var srcDir = Path.Combine(root, "src");
            var destDir = Path.Combine(root, "dest");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(destDir);
            var served = Path.Combine(srcDir, "song.flac");
            if (!MakeRealFlac(served))
                Assert.Ignore("ffmpeg is required to produce a real FLAC fixture");

            var spy = new QualityCapturingDownloader(served);
            var registry = new ListDownloaderRegistry(spy);
            var downloadManager = new DownloadManager(registry, NullLogger<DownloadManager>.Instance);
            var settings = new SettingsStore(factory);
            var manual = new ManualDownloadService(
                downloadManager, registry, new StubUrlMetadataResolver(),
                NullLogger<ManualDownloadService>.Instance, settings: settings);

            var wanted = new DownloadQuality(AudioFormat.Flac);
            var result = await manual.DownloadUrlAsync(
                "https://example.com/track/1", "Artist", "Title", destDir, quality: wanted);

            Assert.Multiple(() =>
            {
                Assert.That(result.Success, Is.True, result.Error);
                Assert.That(spy.LastQuality, Is.EqualTo(wanted));
            });
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }

    private static bool MakeRealFlac(string path)
    {
        var ffmpeg = MelodyBridge.Infrastructure.Audio.SpectrumAnalyzer.FindBinary("ffmpeg");
        if (ffmpeg is null) return false;
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
        {
            "-y", "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
            "-ar", "44100", path,
        })
            psi.ArgumentList.Add(arg);
        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc is null) return false;
        proc.StandardError.ReadToEnd();
        proc.WaitForExit(30000);
        return proc.ExitCode == 0 && File.Exists(path);
    }

    private sealed class StubUrlMetadataResolver : IUrlMetadataResolver
    {
        public Task<UrlTrackMetadata?> ResolveAsync(string url, CancellationToken ct = default)
            => Task.FromResult<UrlTrackMetadata?>(null);
    }

    private sealed class QualityCapturingDownloader(string file) : IDownloader
    {
        public string Id => "quality-spy";
        public string Name => "Quality Spy";
        public string Description => "";
        public PluginCapabilities Capabilities => PluginCapabilities.Any;
        public DownloadQuality? LastQuality { get; private set; }
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<DownloaderSearchHit?> SearchAsync(TrackQuery query, CancellationToken ct = default)
            => Task.FromResult<DownloaderSearchHit?>(null);
        public Task<DownloaderDownloadResult> DownloadAsync(
            string sourceUrl, string outputDirectory, string? melodyId,
            DownloadQuality? quality = null, CancellationToken ct = default)
        {
            LastQuality = quality;
            var target = Path.Combine(outputDirectory, Path.GetFileName(file));
            File.Copy(file, target, overwrite: true);
            return Task.FromResult(new DownloaderDownloadResult(true, target, null));
        }
    }

    private sealed class FixedFileDownloader(string id, AudioFormat format, string file) : IDownloader
    {
        public string Id => id;
        public string Name => id;
        public string Description => "";
        public PluginCapabilities Capabilities => new(
        [
            new QualityDeliverable(format, Lossless: format == AudioFormat.Flac, 800, 2000),
        ]);
        public int DownloadCalls { get; private set; }
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<DownloaderSearchHit?> SearchAsync(TrackQuery query, CancellationToken ct = default)
            => Task.FromResult<DownloaderSearchHit?>(new DownloaderSearchHit(
                query.Title, query.Artist, "https://fixed.example/1", TimeSpan.FromSeconds(180)));
        public Task<DownloaderDownloadResult> DownloadAsync(
            string sourceUrl, string outputDirectory, string? melodyId,
            DownloadQuality? quality = null, CancellationToken ct = default)
        {
            DownloadCalls++;
            Directory.CreateDirectory(outputDirectory);
            var target = Path.Combine(outputDirectory, $"{Guid.NewGuid():N}{Path.GetExtension(file)}");
            File.Copy(file, target, overwrite: true);
            return Task.FromResult(new DownloaderDownloadResult(true, target, null));
        }
    }

    [Test]
    public async Task ManagedJellyfin_WithDefaultOpusSource_PrefersSiblingOpusArchiveOverFlacInArchiveDisabledPlaylist()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-managed-sib-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var dbPath = Path.Combine(root, "managed.db");
            var factory = new TestSqliteFactory(dbPath);
            var settings = new SettingsStore(factory);
            var archiveCopies = new ArchiveCopyService(factory, settings, NullLogger<ArchiveCopyService>.Instance);

            var musicDir = Path.Combine(root, "music");
            var prodDir = Path.Combine(root, "prod");
            var jellyfinDir = Path.Combine(root, "jellyfin");
            Directory.CreateDirectory(Path.Combine(musicDir, "Liked Songs"));
            Directory.CreateDirectory(Path.Combine(musicDir, "Opus List"));
            Directory.CreateDirectory(Path.Combine(prodDir, "Liked Songs"));
            Directory.CreateDirectory(jellyfinDir);

            var likedFlac = Path.Combine(musicDir, "Liked Songs", "Turnstile - BLACKOUT.flac");
            var opusListFlac = Path.Combine(musicDir, "Opus List", "Turnstile - BLACKOUT.flac");
            var likedOpusArchive = Path.Combine(prodDir, "Liked Songs", "Turnstile - BLACKOUT.opus");
            File.WriteAllText(likedFlac, "flac bytes");
            File.WriteAllText(opusListFlac, "flac bytes");
            File.WriteAllText(likedOpusArchive, "opus archive bytes");

            await using (var db = factory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                db.DownloaderSettings.Add(new DownloaderSettingEntity { Key = "music_path", Value = musicDir });
                db.DownloaderSettings.Add(new DownloaderSettingEntity { Key = "archive_path", Value = prodDir });
                db.ArchiveProfiles.Add(new ArchiveProfileEntity
                {
                    Id = "jellyfin:conn-1",
                    Name = "Jellyfin",
                    RootPath = jellyfinDir,
                    Format = "auto",
                    Layout = ArchiveProfileLayouts.Album,
                    HardLink = true,
                    AlwaysInclude = true,
                    ManagedBy = "jellyfin:conn-1",
                    SourceProfileId = SyncSourceVariants.DefaultArchive,
                    Enabled = true,
                });
                db.Playlists.AddRange(
                    new PlaylistEntity
                    {
                        Id = "pl-liked",
                        Name = "Liked Songs",
                        SourceUrl = "liked:songs",
                        TargetDirectory = musicDir,
                        PreferredFormat = "flac",
                        PublishToMediaServer = true,
                        ArchiveEnabled = true,
                    },
                    new PlaylistEntity
                    {
                        Id = "pl-opus",
                        Name = "Opus List",
                        SourceUrl = "https://example.com/opus",
                        TargetDirectory = musicDir,
                        PreferredFormat = "opus",
                        PublishToMediaServer = true,
                        ArchiveEnabled = false,
                        ArchiveProfileIds = "[]",
                    });
                await db.SaveChangesAsync();

                var likedTrack = new TrackEntity
                {
                    PlaylistEntityId = "pl-liked",
                    MelodyId = "mel-blackout",
                    Title = "BLACKOUT",
                    Artist = "Turnstile",
                    Album = "GLOW ON",
                    DownloadStatus = "downloaded",
                    CurrentPath = likedFlac,
                    ArchivePath = likedOpusArchive,
                    MediaType = "flac",
                    Bitrate = 1056,
                };
                var opusPlaylistTrack = new TrackEntity
                {
                    PlaylistEntityId = "pl-opus",
                    MelodyId = "mel-blackout",
                    Title = "BLACKOUT",
                    Artist = "Turnstile",
                    Album = "GLOW ON",
                    DownloadStatus = "downloaded",
                    CurrentPath = opusListFlac,
                    MediaType = "flac",
                    Bitrate = 1056,
                    IsHardLink = true,
                };
                db.Tracks.AddRange(likedTrack, opusPlaylistTrack);
                await db.SaveChangesAsync();

                await archiveCopies.ArchiveExtraCopiesAsync(opusPlaylistTrack, db);
                await db.SaveChangesAsync();
            }

            var expectedOpusLink = Path.Combine(jellyfinDir, "Turnstile", "GLOW ON", "Turnstile - BLACKOUT.opus");
            var unwantedFlacLink = Path.Combine(jellyfinDir, "Turnstile", "GLOW ON", "Turnstile - BLACKOUT.flac");

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(expectedOpusLink), Is.True,
                    "managed library uses the sibling's Opus archive copy instead of falling back to FLAC");
                Assert.That(File.Exists(unwantedFlacLink), Is.False,
                    "no duplicate FLAC link is created in the Opus-backed Jellyfin library");
            });
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task ReconcileCanonicalManagedLinks_RemovesRedundantManagedHardlink_AndProtectsSingleLinks()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-sweep-{Guid.NewGuid():N}");
        var musicDir = Path.Combine(root, "music");
        var archiveDir = Path.Combine(root, "archive");
        var jellyfinDir = Path.Combine(root, "jellyfin");
        Directory.CreateDirectory(musicDir);
        Directory.CreateDirectory(archiveDir);
        Directory.CreateDirectory(jellyfinDir);

        try
        {
            var factory = new TestSqliteFactory(Path.Combine(root, "state.db"));
            await using (var init = await factory.CreateDbContextAsync())
                await init.Database.EnsureCreatedAsync();

            var settings = new SettingsStore(factory);
            await settings.SetAsync("music_path", musicDir);
            await settings.SetAsync("playlist_folders", "false");
            await settings.SetAsync("archive_path", archiveDir);
            await settings.SetAsync("archive_format", "opus");

            var opusArchive = Path.Combine(archiveDir, "Turnstile - Duplicate Song.opus");
            var redundantSource = Path.Combine(musicDir, "Other Playlist", "Artist - Duplicate Song.flac");
            Directory.CreateDirectory(Path.GetDirectoryName(redundantSource)!);
            await File.WriteAllBytesAsync(opusArchive, "opus bytes"u8.ToArray());
            await File.WriteAllBytesAsync(redundantSource, TestAudio.MinimalFlac());
            TaglibHelper.WriteMelodyId(redundantSource, "mel-sweep-1");

            var managedFolder = Path.Combine(jellyfinDir, "Turnstile", "GLOW ON");
            Directory.CreateDirectory(managedFolder);
            var redundantHardlink = Path.Combine(managedFolder, "Turnstile - Duplicate Song.flac");
            var hardLinks = new HardLinkService();
            hardLinks.Create(redundantHardlink, redundantSource);

            // An unreferenced single-link file in the managed folder must NEVER be deleted
            // because no primary exists elsewhere to recover its audio bytes from.
            var singleLinkFile = Path.Combine(managedFolder, "Turnstile - Unique File.flac");
            await File.WriteAllBytesAsync(singleLinkFile, TestAudio.MinimalFlac());
            TaglibHelper.WriteMelodyId(singleLinkFile, "mel-sweep-1");

            var changes = new DataChangeTracker();
            var archiveCopies = new ArchiveCopyService(
                factory, settings, NullLogger<ArchiveCopyService>.Instance, changes: changes);

            var winnerPrimary = Path.Combine(musicDir, "Blackout.flac");
            await File.WriteAllBytesAsync(winnerPrimary, TestAudio.MinimalFlac());

            await using (var db = await factory.CreateDbContextAsync())
            {
                db.ArchiveProfiles.Add(new ArchiveProfileEntity
                {
                    Id = "jellyfin:conn-1",
                    Name = "Jellyfin Opus",
                    RootPath = jellyfinDir,
                    Format = "auto",
                    SourceProfileId = SyncSourceVariants.DefaultArchive,
                    Layout = ArchiveProfileLayouts.Album,
                    HardLink = true,
                    ManagedBy = "jellyfin:conn-1",
                    AlwaysInclude = true,
                    Enabled = true,
                });
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-sweep",
                    Name = "Opus Playlist",
                    SourceUrl = "https://example.com/sweep",
                    TargetDirectory = musicDir,
                    PreferredFormat = "opus",
                    PublishToMediaServer = true,
                    ArchiveEnabled = true,
                });
                db.Tracks.Add(new TrackEntity
                {
                    PlaylistEntityId = "pl-sweep",
                    MelodyId = "mel-sweep-1",
                    Title = "Duplicate Song",
                    Artist = "Turnstile",
                    Album = "GLOW ON",
                    DownloadStatus = "downloaded",
                    CurrentPath = winnerPrimary,
                    ArchivePath = opusArchive,
                    MediaType = "flac",
                    Bitrate = 1056,
                });
                await db.SaveChangesAsync();
            }

            await archiveCopies.ReconcileCanonicalManagedLinksAsync(["mel-sweep-1"]);

            var canonicalOpus = Path.Combine(managedFolder, "Turnstile - Duplicate Song.opus");
            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(canonicalOpus), Is.True, "canonical Opus link is placed");
                Assert.That(File.Exists(redundantHardlink), Is.False,
                    "existing redundant FLAC hardlink (LinkCount > 1) is cleaned up");
                Assert.That(File.Exists(redundantSource), Is.True,
                    "source FLAC outside managed library survives");
                Assert.That(File.Exists(singleLinkFile), Is.True,
                    "single-link file (LinkCount == 1) is never deleted");
            });
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task AutoUpgradeAttempted_ResetsWhenQualityRaisedOrDownloaderEnabled()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-reset-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var factory = new TestSqliteFactory(Path.Combine(root, "state.db"));
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.EnsureCreatedAsync();
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-reset",
                    Name = "Reset Test",
                    SourceUrl = "https://example.com/reset",
                    PreferredFormat = "opus",
                    Tracks = new List<TrackEntity>
                    {
                        new()
                        {
                            MelodyId = "mel-reset-1",
                            Title = "Upgradeable Track",
                            Artist = "Artist",
                            Position = 0,
                            DownloadStatus = "upgradeable",
                            AutoUpgradeAttempted = true,
                        },
                    },
                });
                await db.SaveChangesAsync();
            }

            var queries = new PlaylistQueries(
                factory, new SettingsStore(factory), null, null,
                NullLogger<PlaylistQueries>.Instance, new DataChangeTracker());
            await queries.UpdateSettingsAsync(
                "pl-reset", null, false, null, null, null, preferredFormat: "flac");

            await using (var db = await factory.CreateDbContextAsync())
            {
                var track = await db.Tracks.SingleAsync(t => t.MelodyId == "mel-reset-1");
                Assert.That(track.AutoUpgradeAttempted, Is.False,
                    "changing playlist quality resets AutoUpgradeAttempted");
                track.AutoUpgradeAttempted = true;
                await db.SaveChangesAsync();
            }

            var registry = new DownloaderRegistry(
                Array.Empty<IDownloader>(),
                factory,
                new Moq.Mock<IPluginConfig>().Object,
                NullLogger<DownloaderRegistry>.Instance);
            await registry.SetEnabledAsync("qobuz", false);
            await registry.SetEnabledAsync("qobuz", true);

            await using (var db = await factory.CreateDbContextAsync())
            {
                var track = await db.Tracks.SingleAsync(t => t.MelodyId == "mel-reset-1");
                Assert.That(track.AutoUpgradeAttempted, Is.False,
                    "enabling a downloader plugin resets AutoUpgradeAttempted");
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }
}
