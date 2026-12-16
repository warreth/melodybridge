using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Playlists;
using MelodyBridge.Infrastructure.Services;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// SyncJobRunner end-to-end with real SQLite and a real .m3u output file.
/// Every assertion reads the produced file or a fresh DbContext.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class SyncJobRunnerTests
{
    private static string NewDbPath([CallerMemberName] string test = "")
        => Path.Combine(Path.GetTempPath(), $"mb-job-{test}-{Guid.NewGuid():N}.db");

    private static async Task<IDbContextFactory<MelodyBridgeDbContext>> NewDbFactory(string dbPath)
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<MelodyBridgeDbContext>(o => o.UseSqlite($"Data Source={dbPath};Pooling=False"));
        var sp = services.BuildServiceProvider();
        var factory = sp.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        return factory;
    }

    private static SyncJobRunner NewRunner(IDbContextFactory<MelodyBridgeDbContext> factory)
        => new(factory, new M3uGenerator(NullLogger<M3uGenerator>.Instance),
            Array.Empty<IMediaServerSync>(), NullLogger<SyncJobRunner>.Instance);

    /// <summary>Seed a playlist with downloaded tracks (files must exist) + one pending track.</summary>
    private static async Task SeedPlaylistAsync(
        IDbContextFactory<MelodyBridgeDbContext> factory, string dir)
    {
        Directory.CreateDirectory(dir);
        var a = Path.Combine(dir, "a.mp3"); var b = Path.Combine(dir, "b.mp3");
        await System.IO.File.WriteAllTextAsync(a, "x");
        await System.IO.File.WriteAllTextAsync(b, "x");

        await using var db = await factory.CreateDbContextAsync();
        var playlist = new PlaylistEntity
        {
            Id = "pl-job",
            Name = "Job Playlist",
            SourceUrl = "stub:pl",
            TargetDirectory = dir,
            Tracks = new List<TrackEntity>
            {
                new()
                {
                    MelodyId = "mel-a", Title = "Alpha", Artist = "A", DownloadStatus = "downloaded",
                    CurrentPath = a, Position = 0,
                },
                new()
                {
                    MelodyId = "mel-b", Title = "Beta", Artist = "B", DownloadStatus = "downloaded",
                    CurrentPath = b, Position = 1, DurationMs = 120_000,
                },
                new()
                {
                    MelodyId = "mel-c", Title = "Gamma", Artist = "C", DownloadStatus = "pending",
                    Position = 2,
                },
            },
        };
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task RunJob_M3uPlaylist_WritesFileWithDownloadedTracksOnly()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var m3uPath = Path.Combine(dir, "out.m3u");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);

            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-1",
                Name = "Job Playlist",
                SourceId = "pl-job",
                OutputTarget = OutputTargetType.M3uFile,
                M3uOutputPath = m3uPath,
            };

            var log = await runner.RunJobAsync(job);

            Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
            Assert.That(log.TotalTracks, Is.EqualTo(3),
                "the whole playlist counts, not just what has a file");
            Assert.That(log.ResolvedTracks, Is.EqualTo(2));
            Assert.That(log.Message, Does.Contain("2/3"),
                "the run summary must show resolved over total");
            Assert.That(log.Message, Does.Contain("1 without a local file"),
                "the pending track must be mentioned as missing");

            // Read the actual file back.
            var lines = await System.IO.File.ReadAllLinesAsync(m3uPath);
            Assert.That(lines[0], Is.EqualTo("#EXTM3U"));
            Assert.That(lines, Has.Length.EqualTo(5), "header + 2×(EXTINF + path)");
            Assert.That(lines[1], Is.EqualTo("#EXTINF:-1,A - Alpha"), "no duration stored -> -1");
            Assert.That(lines[2].EndsWith("a.mp3"), Is.True);
            Assert.That(lines[3], Is.EqualTo("#EXTINF:120,B - Beta"));
            Assert.That(lines[4].EndsWith("b.mp3"), Is.True);

            // Gamma (pending) must not appear.
            Assert.That(lines.Any(l => l.Contains("Gamma")), Is.False);
            Assert.That(lines.Any(l => l.EndsWith("mel-c")), Is.False);

            // Run history must be recorded in the DB (fresh context).
            await using var db = await factory.CreateDbContextAsync();
            var runs = await db.SyncJobRuns.AsNoTracking().Where(r => r.SyncJobId == "job-1").ToListAsync();
            Assert.That(runs, Has.Exactly(1).Items);
            Assert.That(runs[0].Status, Is.EqualTo("Completed"));
            Assert.That(runs[0].ResolvedTracks, Is.EqualTo(2));
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_PathRemap_AppliesToOutputFile()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var m3uPath = Path.Combine(dir, "remapped.m3u");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);

            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-2",
                Name = "Remap Job",
                SourceId = "pl-job",
                OutputTarget = OutputTargetType.M3uFile,
                M3uOutputPath = m3uPath,
                PathRemapRules = new Dictionary<string, string> { [dir] = "/media/music" },
            };

            var log = await runner.RunJobAsync(job);
            Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));

            var lines = await System.IO.File.ReadAllLinesAsync(m3uPath);
            Assert.That(lines.Count(l => l.StartsWith("/media/music")), Is.EqualTo(2),
                "both downloaded tracks must use the remapped prefix");
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_PerTargetProfiles_WriteTheirOwnRemaps()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var firstPath = Path.Combine(dir, "first.m3u8");
        var secondPath = Path.Combine(dir, "second.m3u8");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-targets",
                Name = "Job Playlist",
                SourceId = "pl-job",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: firstPath,
                        RuleProfileId: "a",
                        PathRemapRules: new() { [dir] = "/first" }),
                    new(OutputTargetType.M3uFile, M3uPath: secondPath,
                        RuleProfileId: "b",
                        PathRemapRules: new() { [dir] = "/second" }),
                },
            };

            var log = await runner.RunJobAsync(job);

            var first = await System.IO.File.ReadAllLinesAsync(firstPath);
            var second = await System.IO.File.ReadAllLinesAsync(secondPath);
            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(first.Count(l => l.StartsWith("/first")), Is.EqualTo(2));
                Assert.That(second.Count(l => l.StartsWith("/second")), Is.EqualTo(2));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_ArchiveSource_WritesOnlyTracksWithThatCopy()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var archiveDir = Path.Combine(dir, "archive");
        Directory.CreateDirectory(archiveDir);
        var archiveA = Path.Combine(archiveDir, "a.flac");
        await System.IO.File.WriteAllTextAsync(archiveA, "x");
        var m3uPath = Path.Combine(dir, "archive.m3u8");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            await using (var db = await factory.CreateDbContextAsync())
            {
                var trackA = await db.Tracks.SingleAsync(t => t.MelodyId == "mel-a");
                db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
                {
                    TrackId = trackA.Id,
                    ProfileId = "flac",
                    Path = archiveA,
                });
                await db.SaveChangesAsync();
            }

            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-archive",
                Name = "Job Playlist",
                SourceId = "pl-job",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: m3uPath,
                        RuleProfileId: "flac-profile",
                        SourceArchiveProfileId: "flac",
                        PathRemapRules: new() { [archiveDir] = "/archive" }),
                },
            };

            var log = await runner.RunJobAsync(job);

            var lines = await System.IO.File.ReadAllLinesAsync(m3uPath);
            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(lines.Count(l => l == "/archive/a.flac"), Is.EqualTo(1));
                Assert.That(lines.Any(l => l.EndsWith("b.mp3")), Is.False,
                    "the track without an archive copy is skipped, not replaced by the primary");
                Assert.That(string.Join(" ", log.WarningDetails ?? new List<string>()),
                    Does.Contain("no archive copy"));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_DefaultArchiveSource_ReadsTracksArchivePath()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var archiveDir = Path.Combine(dir, "default-archive");
        Directory.CreateDirectory(archiveDir);
        var archiveA = Path.Combine(archiveDir, "a.opus");
        await System.IO.File.WriteAllTextAsync(archiveA, "x");
        var m3uPath = Path.Combine(dir, "default.m3u8");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            await using (var db = await factory.CreateDbContextAsync())
            {
                var trackA = await db.Tracks.SingleAsync(t => t.MelodyId == "mel-a");
                trackA.ArchivePath = archiveA;
                await db.SaveChangesAsync();
            }

            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-default-archive",
                Name = "Job Playlist",
                SourceId = "pl-job",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: m3uPath,
                        RuleProfileId: "default-profile",
                        SourceArchiveProfileId: SyncSourceVariants.DefaultArchive,
                        PathRemapRules: new() { [archiveDir] = "/archive" }),
                },
            };

            var log = await runner.RunJobAsync(job);

            var lines = await System.IO.File.ReadAllLinesAsync(m3uPath);
            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(lines.Count(l => l == "/archive/a.opus"), Is.EqualTo(1));
                Assert.That(lines.Any(l => l.EndsWith("b.mp3")), Is.False);
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>Seed an Opus playlist whose mel-x row lost the managed
    /// canonical election to the FLAC main-library row (same MelodyId):
    /// the loser has no archive copy row, the winner sibling holds it.</summary>
    private static async Task SeedHardlinkSiblingAsync(
        IDbContextFactory<MelodyBridgeDbContext> factory, string dir, string archiveDir)
    {
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(archiveDir);
        var opusPath = Path.Combine(dir, "song.opus");
        var lonelyPath = Path.Combine(dir, "lonely.opus");
        var mainPath = Path.Combine(dir, "main.flac");
        var winnerCopy = Path.Combine(archiveDir, "winner.flac");
        foreach (var p in new[] { opusPath, lonelyPath, mainPath, winnerCopy })
            await System.IO.File.WriteAllTextAsync(p, "x");

        await using var db = await factory.CreateDbContextAsync();
        db.Playlists.Add(new PlaylistEntity
        {
            Id = "pl-opus", Name = "Opus Playlist", SourceUrl = "stub:opus", TargetDirectory = dir,
            Tracks = new List<TrackEntity>
            {
                new()
                {
                    MelodyId = "mel-x", Title = "Song", Artist = "A", DownloadStatus = "downloaded",
                    CurrentPath = opusPath, Position = 0, IsHardLink = true,
                },
                new()
                {
                    MelodyId = "mel-no-sibling-copy", Title = "Lonely", Artist = "A",
                    DownloadStatus = "downloaded", CurrentPath = lonelyPath, Position = 1,
                },
            },
        });
        db.Playlists.Add(new PlaylistEntity
        {
            Id = "pl-main", Name = "Main Library", SourceUrl = "stub:main", TargetDirectory = dir,
            Tracks = new List<TrackEntity>
            {
                new()
                {
                    MelodyId = "mel-x", Title = "Song", Artist = "A", DownloadStatus = "downloaded",
                    CurrentPath = mainPath, Position = 0,
                },
            },
        });
        await db.SaveChangesAsync();

        var winner = await db.Tracks.SingleAsync(t => t.MelodyId == "mel-x" && t.CurrentPath == mainPath);
        db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
        {
            TrackId = winner.Id, ProfileId = "flac", Path = winnerCopy,
        });
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task RunJob_ArchiveSource_FallsBackToSiblingCopyByMelodyId()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var archiveDir = Path.Combine(dir, "archive");
        var m3uPath = Path.Combine(dir, "sibling.m3u8");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedHardlinkSiblingAsync(factory, dir, archiveDir);

            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-sibling",
                Name = "Opus Playlist",
                SourceId = "pl-opus",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: m3uPath,
                        RuleProfileId: "flac-profile",
                        SourceArchiveProfileId: "flac",
                        PathRemapRules: new() { [archiveDir] = "/archive" }),
                },
            };

            var log = await runner.RunJobAsync(job);
            var lines = await System.IO.File.ReadAllLinesAsync(m3uPath);

            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(lines.Count(l => l == "/archive/winner.flac"), Is.EqualTo(1),
                    "the loser track publishes the winner sibling's canonical copy");
                Assert.That(lines.Any(l => l.EndsWith("lonely.opus")), Is.False,
                    "a track with no copy anywhere is still skipped");
                var warnings = string.Join(" ", log.WarningDetails ?? new List<string>());
                Assert.That(warnings, Does.Contain("Lonely: no archive copy"));
                Assert.That(warnings, Does.Not.Contain("Song: no archive copy"));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_DefaultArchiveSource_FallsBackToSiblingArchivePath()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var archiveDir = Path.Combine(dir, "archive");
        var m3uPath = Path.Combine(dir, "sibling-default.m3u8");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedHardlinkSiblingAsync(factory, dir, archiveDir);
            var winnerFlac = Path.Combine(archiveDir, "winner.flac");
            await using (var db = await factory.CreateDbContextAsync())
            {
                var winner = await db.Tracks.SingleAsync(
                    t => t.MelodyId == "mel-x" && t.CurrentPath != null && t.CurrentPath.EndsWith("main.flac"));
                winner.ArchivePath = winnerFlac;
                await db.SaveChangesAsync();
            }

            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-sibling-default",
                Name = "Opus Playlist",
                SourceId = "pl-opus",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: m3uPath,
                        RuleProfileId: "default-profile",
                        SourceArchiveProfileId: SyncSourceVariants.DefaultArchive,
                        PathRemapRules: new() { [archiveDir] = "/archive" }),
                },
            };

            var log = await runner.RunJobAsync(job);
            var lines = await System.IO.File.ReadAllLinesAsync(m3uPath);

            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(lines.Count(l => l == "/archive/winner.flac"), Is.EqualTo(1),
                    "the loser track publishes the sibling's default archive path");
                Assert.That(lines.Any(l => l.EndsWith("lonely.opus")), Is.False);
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_JellyfinArchiveTarget_PublishesSiblingCanonicalCopy()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var archiveDir = Path.Combine(dir, "archive");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedHardlinkSiblingAsync(factory, dir, archiveDir);
            var winnerCopy = Path.Combine(archiveDir, "winner.flac");

            var jellyfin = new CapturingServerSync("Jellyfin");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { jellyfin },
                NullLogger<SyncJobRunner>.Instance);
            var job = new SyncJob
            {
                Id = "job-sibling-jellyfin",
                Name = "Opus Playlist",
                SourceId = "pl-opus",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.JellyfinApi,
                        RuleProfileId: "jellyfin-profile",
                        SourceArchiveProfileId: "flac"),
                },
            };

            var log = await runner.RunJobAsync(job);

            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(jellyfin.Calls, Is.EqualTo(1));
                Assert.That(jellyfin.LastPlaylist, Is.Not.Null);
                var tracks = jellyfin.LastPlaylist!.Tracks ?? new List<Track>();
                Assert.That(tracks.Count(t => t.SongID?.ID == "mel-x"), Is.EqualTo(1),
                    "the hardlinked loser track reaches Jellyfin via the sibling copy");
                var published = tracks.Single(t => t.SongID?.ID == "mel-x");
                Assert.That(published.CurrentTrackLocation?.Path, Is.EqualTo(winnerCopy));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_MultipleTargets_WritesTheM3uAndPushesEveryServer()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var m3uPath = Path.Combine(dir, "multi.m3u");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var jellyfin = new CapturingServerSync("Jellyfin");
            var plex = new CapturingServerSync("Plex");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { jellyfin, plex },
                NullLogger<SyncJobRunner>.Instance);

            var job = new SyncJob
            {
                Id = "job-multi",
                Name = "Job Playlist",
                SourceId = "pl-job",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: m3uPath),
                    new(OutputTargetType.JellyfinApi),
                    new(OutputTargetType.PlexApi),
                },
            };

            var log = await runner.RunJobAsync(job);

            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(log.Message, Does.Contain("2/3"), "the summary keeps the track counts");
                Assert.That(log.Message, Does.Contain("to 3 targets"));
                Assert.That(log.Message, Does.Contain("M3U file"));
                Assert.That(log.Message, Does.Contain("Jellyfin"));
                Assert.That(log.Message, Does.Contain("Plex"));
                Assert.That(File.Exists(m3uPath), Is.True, "the M3U target ran too");
                Assert.That(jellyfin.Calls, Is.EqualTo(1));
                Assert.That(plex.Calls, Is.EqualTo(1));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_FolderSource_OnlyTakesTracksUnderThatFolder()
    {
        // /List A and /List AB share a prefix. Selecting /List A must not
        // pick up the sibling folder's track.
        var dbPath = NewDbPath();
        var root = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var listA = Path.Combine(root, "List A");
        var listAB = Path.Combine(root, "List AB");
        Directory.CreateDirectory(listA);
        Directory.CreateDirectory(listAB);
        var fileA = Path.Combine(listA, "a.mp3");
        var fileB = Path.Combine(listAB, "b.mp3");
        await File.WriteAllTextAsync(fileA, "x");
        await File.WriteAllTextAsync(fileB, "x");
        var m3uPath = Path.Combine(root, "out.m3u");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await using (var db = await factory.CreateDbContextAsync())
            {
                db.Tracks.AddRange(
                    new TrackEntity
                    {
                        MelodyId = "mel-a", Title = "Alpha", Artist = "A",
                        DownloadStatus = "downloaded", CurrentPath = fileA, Position = 0,
                    },
                    new TrackEntity
                    {
                        MelodyId = "mel-b", Title = "Beta", Artist = "B",
                        DownloadStatus = "downloaded", CurrentPath = fileB, Position = 0,
                    });
                await db.SaveChangesAsync();
            }

            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-folder",
                Name = "Folder job",
                SourceId = null,
                SearchLocationPaths = new List<string> { listA },
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: m3uPath),
                },
            };

            var log = await runner.RunJobAsync(job);
            var lines = await File.ReadAllLinesAsync(m3uPath);

            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(lines, Does.Contain(fileA), "the selected folder's track is published");
                Assert.That(lines, Does.Not.Contain(fileB),
                    "a sibling folder whose name only shares a prefix is a different folder");
                Assert.That(log.ResolvedTracks, Is.EqualTo(1));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_M3uRelativePaths_AreRelativeToTheOutputFile()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var m3uPath = Path.Combine(dir, "playlists", "out.m3u");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);

            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-rel",
                Name = "Job Playlist",
                SourceId = "pl-job",
                M3uRelativePaths = true,
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: m3uPath),
                },
            };

            await runner.RunJobAsync(job);
            var lines = await File.ReadAllLinesAsync(m3uPath);

            Assert.Multiple(() =>
            {
                Assert.That(lines, Does.Contain("../a.mp3"));
                Assert.That(lines, Does.Contain("../b.mp3"));
                Assert.That(lines.Any(l => l.StartsWith('/')), Is.False,
                    "a relative M3U has no absolute entries");
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_M3uWindowsText_WritesBomCrlfAndBackslashes()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var m3uPath = Path.Combine(dir, "playlists", "out.m3u8");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);

            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-win",
                Name = "Job Playlist",
                SourceId = "pl-job",
                M3uRelativePaths = true,
                M3uCrlf = true,
                M3uBackslashes = true,
                M3uBom = true,
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: m3uPath),
                },
            };

            await runner.RunJobAsync(job);

            var bytes = await File.ReadAllBytesAsync(m3uPath);
            Assert.That(bytes.Take(3), Is.EqualTo(new byte[] { 0xEF, 0xBB, 0xBF }));
            var text = System.Text.Encoding.UTF8.GetString(bytes[3..]);
            Assert.Multiple(() =>
            {
                Assert.That(text, Does.Contain("..\\a.mp3"));
                Assert.That(text, Does.Contain("\r\n"));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_LinkedRuleProfile_WritesToTheProfilePath()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var outputDir = Path.Combine(dir, "playlists");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var profile = new SyncRuleProfile
            {
                Id = "profile-1",
                Name = "Living room",
                M3uOutputFolder = outputDir,
                M3uFileNamePattern = "{job}.m3u8",
                M3uRelativePaths = true,
                M3uCrlf = true,
                M3uBom = true,
                M3uBackslashes = true,
            };
            var entity = new SyncJobEntity
            {
                Id = "job-profile",
                Name = "Job Playlist",
                SourceId = "pl-job",
                RuleProfileId = profile.Id,
                M3uOutputPath = "/stale/path.m3u8",
                TargetsJson = null,
                OutputTarget = "M3uFile",
                Schedule = "Manual",
            };

            var runner = NewRunner(factory);
            var job = SyncJobMapping.MapToDomain(entity, profile);
            await runner.RunJobAsync(job);

            var path = Path.Combine(outputDir, "Job Playlist.m3u8");
            Assert.That(File.Exists(path), Is.True,
                "the linked profile owns the output path");
            Assert.That(File.Exists(entity.M3uOutputPath), Is.False,
                "the stale stored path is not used");
            var text = await File.ReadAllTextAsync(path);
            Assert.That(text, Does.Contain("..\\a.mp3"));
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_AThrowingTarget_DoesNotStopTheOthers()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var jellyfin = new CapturingServerSync("Jellyfin");
            var plex = new CapturingServerSync("Plex");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { jellyfin, plex },
                NullLogger<SyncJobRunner>.Instance);

            // A regular file where the M3U's folder should be: the
            // generator's Directory.CreateDirectory throws.
            var blocker = Path.Combine(dir, "blocked");
            await File.WriteAllTextAsync(blocker, "not a directory");
            var job = new SyncJob
            {
                Id = "job-throwing",
                Name = "Job Playlist",
                SourceId = "pl-job",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: Path.Combine(blocker, "out.m3u")),
                    new(OutputTargetType.JellyfinApi),
                    new(OutputTargetType.PlexApi),
                },
            };

            var log = await runner.RunJobAsync(job);

            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Failed));
                Assert.That(log.Message, Does.Contain("M3U file:"),
                    "the thrown target's failure is reported");
                Assert.That(jellyfin.Calls, Is.EqualTo(1),
                    "a thrown M3U target must not cost the servers their run");
                Assert.That(plex.Calls, Is.EqualTo(1));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_OneTargetFails_TheRestStillRun_AndTheJobFails()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var m3uPath = Path.Combine(dir, "partial.m3u");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var failing = new FailingServerSync();
            var plex = new CapturingServerSync("Plex");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { failing, plex },
                NullLogger<SyncJobRunner>.Instance);

            var job = new SyncJob
            {
                Id = "job-partial",
                Name = "Job Playlist",
                SourceId = "pl-job",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.M3uFile, M3uPath: m3uPath),
                    new(OutputTargetType.JellyfinApi),
                    new(OutputTargetType.PlexApi),
                },
            };

            var log = await runner.RunJobAsync(job);

            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Failed),
                    "one refused target fails the run, it does not hide");
                Assert.That(log.Message, Does.Contain("Create failed"));
                Assert.That(File.Exists(m3uPath), Is.True,
                    "the other targets still ran");
                Assert.That(plex.Calls, Is.EqualTo(1), "a failing target stops nothing else");
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_TwoCollidingQuickPublishNames_WriteSeparateFiles()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var factory = await NewDbFactory(dbPath);
            await using (var db = await factory.CreateDbContextAsync())
            {
                foreach (var (id, name) in new[] { ("p1", "AC/DC"), ("p2", "AC_DC") })
                {
                    var track = Path.Combine(dir, $"{id}.mp3");
                    await System.IO.File.WriteAllTextAsync(track, "x");
                    db.Playlists.Add(new PlaylistEntity
                    {
                        Id = id,
                        Name = name,
                        SourceUrl = $"stub:{id}",
                        Tracks = new List<TrackEntity>
                        {
                            new()
                            {
                                MelodyId = $"mel-{id}", Title = name, Artist = "A",
                                DownloadStatus = "downloaded", CurrentPath = track,
                                Position = 0,
                            },
                        },
                    });
                }
                await db.SaveChangesAsync();
            }

            var store = new SyncRuleProfileStore(factory);
            var profile = new SyncRuleProfile
            {
                Id = "m3u",
                Name = "M3U",
                Kind = OutputTargetType.M3uFile,
                M3uOutputFolder = Path.Combine(dir, "playlists"),
                M3uFileNamePattern = "{job}.m3u8",
            };
            await store.SaveAsync(profile);

            var result = await QuickSyncJobs.CreateAsync(
                factory, store,
                new[] { ("p1", "AC/DC"), ("p2", "AC_DC") },
                new[] { profile.Id }, ScanSchedule.Manual);

            Assert.That(result.Created, Has.Count.EqualTo(2));
            var runner = NewRunner(factory);
            var profiles = await store.GetAllAsync();
            foreach (var entity in result.Created)
                await runner.RunJobAsync(SyncJobMapping.MapToDomain(entity, profiles));

            var files = Directory.GetFiles(
                Path.Combine(dir, "playlists"), "*.m3u8");
            Assert.That(files, Has.Length.EqualTo(2),
                "the two quick-published jobs must not overwrite each other");
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_ExplicitlyEmptyTargets_WritesNothing()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var m3uPath = Path.Combine(dir, "empty.m3u");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var entity = new SyncJobEntity
            {
                Id = "job-empty-targets",
                Name = "Job Playlist",
                SourceId = "pl-job",
                TargetsJson = "[]",
                OutputTarget = "M3uFile",
                M3uOutputPath = m3uPath,
                Schedule = "Manual",
            };
            var runner = NewRunner(factory);
            var job = SyncJobMapping.MapToDomain(
                entity, Array.Empty<SyncRuleProfile>());

            var log = await runner.RunJobAsync(job);

            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Failed));
                Assert.That(File.Exists(m3uPath), Is.False,
                    "an explicitly empty target list must not fall back to the legacy path");
                Assert.That(log.Message, Does.Contain("No publish targets"));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_UnknownPlaylist_FailsWithMessage()
    {
        var dbPath = NewDbPath();
        try
        {
            var factory = await NewDbFactory(dbPath);
            var runner = NewRunner(factory);
            var job = new SyncJob
            {
                Id = "job-3",
                Name = "Nothing",
                SourceId = "does-not-exist",
                OutputTarget = OutputTargetType.M3uFile,
                M3uOutputPath = "/tmp/nope.m3u",
            };

            var log = await runner.RunJobAsync(job);
            Assert.That(log.Status, Is.EqualTo(SyncStatus.Failed));
            Assert.That(log.Message, Does.Contain("not found"));
        }
        finally { TryDelete(dbPath); }
    }

    [Test]
    public async Task RunJob_FailedServerReport_FailsTheJob()
    {
        // A media server that rejected the create must fail the run: the
        // old behaviour reported Completed while nothing was written.
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var server = new FailingServerSync();
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { server },
                NullLogger<SyncJobRunner>.Instance);
            var job = new SyncJob
            {
                Id = "job-failed-server",
                Name = "Job Playlist",
                SourceId = "pl-job",
                OutputTarget = OutputTargetType.JellyfinApi,
                JellyfinServerUrl = "http://jellyfin:8096",
                JellyfinApiKey = "key",
            };

            var log = await runner.RunJobAsync(job);

            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Failed),
                    "a failed server write must fail the job, not report Completed");
                Assert.That(log.Message, Does.Contain("Create failed"));
            });

            await using var db = await factory.CreateDbContextAsync();
            var run = await db.SyncJobRuns.AsNoTracking()
                .SingleAsync(r => r.SyncJobId == "job-failed-server");
            Assert.That(run.Status, Is.EqualTo("Failed"), "the stored run says Failed too");
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_WithProfile_ResolvesTheConnectionFreshFromTheProfile()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var profiles = new MediaServerProfileStore(new SettingsStore(factory));
            await profiles.SaveAsync(new MediaServerProfile
            {
                Id = "prof-1",
                Name = "Homelab",
                Kind = "Jellyfin",
                BaseUrl = "http://jellyfin:8096",
                ApiKey = "token-1",
            });

            var server = new CapturingServerSync("Jellyfin");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { server },
                NullLogger<SyncJobRunner>.Instance,
                profiles);
            var job = new SyncJob
            {
                Id = "job-profile",
                Name = "Job Playlist",
                SourceId = "pl-job",
                OutputTarget = OutputTargetType.JellyfinApi,
                MediaServerProfileId = "prof-1",
                JellyfinUserId = "user-7",
            };

            var log = await runner.RunJobAsync(job);

            Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
            Assert.That(server.Connection, Is.Not.Null);
            Assert.That(server.Connection!.BaseUrl, Is.EqualTo("http://jellyfin:8096"),
                "the profile's URL is the connection, not a copy stored on the job");
            Assert.That(server.Connection.ApiKey, Is.EqualTo("token-1"));
            Assert.That(server.Connection.UserId, Is.EqualTo("user-7"),
                "the job's Jellyfin user still travels along for favorites");
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_WithSubsonicProfile_CarriesTheProfilesUsername()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var profiles = new MediaServerProfileStore(new SettingsStore(factory));
            await profiles.SaveAsync(new MediaServerProfile
            {
                Id = "prof-sv",
                Name = "Navidrome",
                Kind = "Navidrome",
                BaseUrl = "http://navidrome:4533",
                ApiKey = "secret",
                Username = "admin",
            });

            var server = new CapturingServerSync("Subsonic");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { server },
                NullLogger<SyncJobRunner>.Instance,
                profiles);
            var job = new SyncJob
            {
                Id = "job-subsonic",
                Name = "Job Playlist",
                SourceId = "pl-job",
                OutputTarget = OutputTargetType.SubsonicApi,
                MediaServerProfileId = "prof-sv",
                // A legacy Subsonic job carried the username in this field;
                // the profile's username and password are the credential now.
                JellyfinUserId = "old-username",
            };

            var log = await runner.RunJobAsync(job);

            Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
            Assert.That(server.Connection!.UserId, Is.EqualTo("admin"),
                "the profile's username pairs with the profile's password");
            Assert.That(server.Connection.ApiKey, Is.EqualTo("secret"));
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_ProfileDeleted_FailsWithAPickAnotherMessage()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var profiles = new MediaServerProfileStore(new SettingsStore(factory));
            var server = new CapturingServerSync("Jellyfin");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { server },
                NullLogger<SyncJobRunner>.Instance,
                profiles);
            var job = new SyncJob
            {
                Id = "job-gone",
                Name = "Job Playlist",
                SourceId = "pl-job",
                OutputTarget = OutputTargetType.JellyfinApi,
                MediaServerProfileId = "prof-gone",
            };

            var log = await runner.RunJobAsync(job);

            Assert.That(log.Status, Is.EqualTo(SyncStatus.Failed));
            Assert.That(log.Message, Does.Contain("no longer exists"),
                "the run says exactly what to fix");
            Assert.That(server.Connection, Is.Null, "nothing was synced with a guessed connection");
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_ProfileKindMismatch_FailsWithClearMessage()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await SeedPlaylistAsync(factory, dir);
            var profiles = new MediaServerProfileStore(new SettingsStore(factory));
            await profiles.SaveAsync(new MediaServerProfile
            {
                Id = "prof-plex",
                Name = "Plexy",
                Kind = "Plex",
                BaseUrl = "http://plex:32400",
                ApiKey = "plex-token",
            });

            var server = new CapturingServerSync("Jellyfin");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { server },
                NullLogger<SyncJobRunner>.Instance,
                profiles);
            var job = new SyncJob
            {
                Id = "job-mismatch",
                Name = "Job Playlist",
                SourceId = "pl-job",
                OutputTarget = OutputTargetType.JellyfinApi,
                MediaServerProfileId = "prof-plex",
            };

            var log = await runner.RunJobAsync(job);

            Assert.That(log.Status, Is.EqualTo(SyncStatus.Failed));
            Assert.That(log.Message, Does.Contain("is a Plex server"),
                "editing a profile's kind must not silently feed the wrong client");
            Assert.That(server.Connection, Is.Null);
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_UpgradeableTrackWithLocalFile_StillPublishesToJellyfin()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var localPath = Path.Combine(dir, "upgradeable.opus");
        await System.IO.File.WriteAllTextAsync(localPath, "x");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await using (var db = await factory.CreateDbContextAsync())
            {
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-up-sync",
                    Name = "HiRes",
                    SourceUrl = "stub:hires",
                    TargetDirectory = dir,
                    PreferredFormat = "flac",
                    Tracks = new List<TrackEntity>
                    {
                        new()
                        {
                            MelodyId = "mel-up-sync",
                            Title = "Local Opus",
                            Artist = "Artist",
                            DownloadStatus = "upgradeable",
                            CurrentPath = localPath,
                            MediaType = "opus",
                            Position = 0,
                        },
                    },
                });
                await db.SaveChangesAsync();
            }

            var jellyfin = new CapturingServerSync("Jellyfin");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { jellyfin },
                NullLogger<SyncJobRunner>.Instance);
            var job = new SyncJob
            {
                Id = "job-up-sync",
                Name = "HiRes",
                SourceId = "pl-up-sync",
                OutputTarget = OutputTargetType.JellyfinApi,
            };

            var log = await runner.RunJobAsync(job);
            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(log.ResolvedTracks, Is.EqualTo(1));
                Assert.That(jellyfin.LastPlaylist?.Tracks?.Count, Is.EqualTo(1));
                Assert.That(jellyfin.LastPlaylist!.Tracks![0].CurrentTrackLocation?.Path, Is.EqualTo(localPath));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJob_SiblingFallback_SkipsWarningRowAndUsesHealthySiblingCopy()
    {
        var dbPath = NewDbPath();
        var dir = Path.Combine(Path.GetTempPath(), $"mb-job-{Guid.NewGuid():N}");
        var archiveDir = Path.Combine(dir, "archive");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(archiveDir);
        var trackPath = Path.Combine(dir, "track.flac");
        var healthyCopy = Path.Combine(archiveDir, "healthy.opus");
        var staleCopy = Path.Combine(archiveDir, "stale.opus");
        await System.IO.File.WriteAllTextAsync(trackPath, "x");
        await System.IO.File.WriteAllTextAsync(healthyCopy, "x");
        try
        {
            var factory = await NewDbFactory(dbPath);
            await using (var db = await factory.CreateDbContextAsync())
            {
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-target",
                    Name = "Target",
                    SourceUrl = "stub:target",
                    TargetDirectory = dir,
                    Tracks = new List<TrackEntity>
                    {
                        new()
                        {
                            MelodyId = "mel-sib-health",
                            Title = "Shared",
                            Artist = "Artist",
                            DownloadStatus = "downloaded",
                            CurrentPath = trackPath,
                            Position = 0,
                        },
                    },
                });
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-broken",
                    Name = "Broken",
                    SourceUrl = "stub:broken",
                    TargetDirectory = dir,
                    Tracks = new List<TrackEntity>
                    {
                        new()
                        {
                            MelodyId = "mel-sib-health",
                            Title = "Shared",
                            Artist = "Artist",
                            DownloadStatus = "downloaded",
                            CurrentPath = trackPath,
                            Position = 0,
                        },
                    },
                });
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "pl-healthy",
                    Name = "Healthy",
                    SourceUrl = "stub:healthy",
                    TargetDirectory = dir,
                    Tracks = new List<TrackEntity>
                    {
                        new()
                        {
                            MelodyId = "mel-sib-health",
                            Title = "Shared",
                            Artist = "Artist",
                            DownloadStatus = "downloaded",
                            CurrentPath = trackPath,
                            Position = 0,
                        },
                    },
                });
                await db.SaveChangesAsync();

                var brokenTrack = await db.Tracks.SingleAsync(t => t.PlaylistEntityId == "pl-broken");
                var healthyTrack = await db.Tracks.SingleAsync(t => t.PlaylistEntityId == "pl-healthy");
                db.TrackArchiveCopies.AddRange(
                    new TrackArchiveCopyEntity
                    {
                        TrackId = brokenTrack.Id,
                        ProfileId = "prof-opus",
                        Path = staleCopy,
                        Warning = "archive copy failed",
                    },
                    new TrackArchiveCopyEntity
                    {
                        TrackId = healthyTrack.Id,
                        ProfileId = "prof-opus",
                        Path = healthyCopy,
                    });
                await db.SaveChangesAsync();
            }

            var jellyfin = new CapturingServerSync("Jellyfin");
            var runner = new SyncJobRunner(factory,
                new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                new IMediaServerSync[] { jellyfin },
                NullLogger<SyncJobRunner>.Instance);
            var job = new SyncJob
            {
                Id = "job-sib-health",
                Name = "Target",
                SourceId = "pl-target",
                Targets = new List<SyncTarget>
                {
                    new(OutputTargetType.JellyfinApi,
                        RuleProfileId: "jf-prof",
                        SourceArchiveProfileId: "prof-opus"),
                },
            };

            var log = await runner.RunJobAsync(job);
            Assert.Multiple(() =>
            {
                Assert.That(log.Status, Is.EqualTo(SyncStatus.Completed));
                Assert.That(jellyfin.LastPlaylist?.Tracks?.Count, Is.EqualTo(1));
                Assert.That(jellyfin.LastPlaylist!.Tracks![0].CurrentTrackLocation?.Path, Is.EqualTo(healthyCopy));
            });
        }
        finally
        {
            TryDelete(dbPath);
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>A server sync that records the connection it was handed.</summary>
    private sealed class CapturingServerSync(string name) : IMediaServerSync
    {
        public string Name { get; } = name;
        public MediaServerConnection? Connection { get; private set; }
        public MediaServerSyncReport? LastReport { get; private set; }
        public Playlist? LastPlaylist { get; private set; }
        public int Calls { get; private set; }

        public Task SyncPlaylistAsync(Playlist playlist, PlaylistOutputOptions options, CancellationToken ct = default)
        {
            Calls++;
            LastPlaylist = playlist;
            Connection = options.MediaServerConnection;
            LastReport = new MediaServerSyncReport(playlist.Tracks?.Count ?? 0, Array.Empty<string>(), null, "Synced");
            return Task.CompletedTask;
        }
    }

    /// <summary>A server sync that always reports a rejected create.</summary>
    private sealed class FailingServerSync : IMediaServerSync
    {
        public string Name => "Jellyfin";
        public MediaServerSyncReport? LastReport { get; private set; }

        public Task SyncPlaylistAsync(Playlist playlist, PlaylistOutputOptions options, CancellationToken ct = default)
        {
            LastReport = new MediaServerSyncReport(0, Array.Empty<string>(), null,
                "Create failed with BadRequest", Succeeded: false);
            return Task.CompletedTask;
        }
    }

    private static void TryDelete(string dbPath)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(dbPath + suffix); } catch { /* best effort */ }
        }
    }
}
