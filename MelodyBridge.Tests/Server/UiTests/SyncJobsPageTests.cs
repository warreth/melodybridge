using TestContext = Bunit.BunitContext;
using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Playlists;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Pages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace MelodyBridge.Tests.Server.UiTests;

[TestFixture]
[Category("UI")]
public class SyncJobsPageTests
{
    private TestContext _ctx = null!;
    private Mock<ISyncJobRunner> _jobRunner = null!;
    private InMemFactory _dbFactory = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new TestContext();
        _jobRunner = new Mock<ISyncJobRunner>();

        var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
            .UseInMemoryDatabase($"SyncJobsTest_{Guid.NewGuid()}")
            .Options;
        var dbFactory = new InMemFactory(options);
        _dbFactory = dbFactory;

        using (var db = dbFactory.CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "src-1",
                Name = "Weekly Source",
                SourceUrl = "stub:src-1",
                CoverImageUrl = "https://images.example/weekly.jpg",
                CoverImagePath = "/tmp/weekly-cover.jpg",
                CoverUpdatedAt = DateTime.UtcNow,
            });
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "j1",
                Name = "Weekly Sync",
                SourceId = "src-1",
                SearchLocationPaths = "[]",
                Schedule = "Daily",
                OutputTarget = "M3uFile",
                M3uOutputPath = "/app/playlists/weekly.m3u",
                LastRunAt = DateTime.UtcNow.AddDays(-1),
                LastRunStatus = "Completed",
            });
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "j2",
                Name = "Failed Job",
                Schedule = "Manual",
                OutputTarget = "Jellyfin",
                LastRunStatus = "Failed",
            });
            db.SaveChanges();
        }

        _ctx.Services.AddSingleton<ISyncJobRunner>(_jobRunner.Object);
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(dbFactory);
        var settingsStore = new MelodyBridge.Infrastructure.Services.SettingsStore(dbFactory);
        _ctx.Services.AddSingleton(settingsStore);
        _ctx.Services.AddSingleton(new MelodyBridge.Server.Services.InstallState(DatabaseExistedAtStartup: true));
        _ctx.Services.AddSingleton(new MelodyBridge.Server.Services.UiModeService(
            settingsStore, new MelodyBridge.Server.Services.InstallState(DatabaseExistedAtStartup: true)));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.SyncRuleProfileStore(dbFactory));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.ArchiveProfileStore(dbFactory));
        _ctx.Services.AddSingleton(new MelodyBridge.Server.Services.NotificationService());
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.MediaServerProfileStore(
            new MelodyBridge.Infrastructure.Services.SettingsStore(dbFactory)));
        _ctx.Services.AddSingleton<MelodyBridge.Infrastructure.MediaServers.JellyfinLoginService>(
            new TestServices.StubJellyfinLogin());
        _ctx.Services.AddSingleton<MelodyBridge.Application.Services.Tasks.IManualOperationRunner>(sp =>
            new MelodyBridge.Application.Services.Tasks.ManualOperationRunner(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<MelodyBridge.Application.Services.Tasks.ManualOperationRunner>.Instance));
    }

    [TearDown]
    public void TearDown() => _ctx.Dispose();

    [Test]
    public void SimpleMode_KeepsTheJobListAndShowsPublishProfiles()
    {
        using (var db = _dbFactory.CreateDbContext())
        {
            db.DownloaderSettings.Add(new DownloaderSettingEntity
            {
                Key = MelodyBridge.Server.Services.UiModeService.SettingKey,
                Value = MelodyBridge.Server.Services.UiModeService.Simple,
            });
            db.SaveChanges();
        }
        var settings = new MelodyBridge.Infrastructure.Services.SettingsStore(_dbFactory);
        _ctx.Services.AddSingleton(new MelodyBridge.Server.Services.InstallState(DatabaseExistedAtStartup: true));
        _ctx.Services.AddSingleton(new MelodyBridge.Server.Services.UiModeService(
            settings, new MelodyBridge.Server.Services.InstallState(DatabaseExistedAtStartup: true)));

        var cut = _ctx.Render<SyncJobs>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Weekly Sync"));
            Assert.That(cut.FindAll("nav.sync-tabs"), Is.Not.Empty,
                "simple mode still needs the publish profile tab");
            Assert.That(cut.Markup, Does.Contain("Publish profiles"));
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void SyncJobs_CardPill_FlagsACompletedRunThatResolvedNothing()
    {
        using (var db = _dbFactory.CreateDbContext())
        {
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "j3",
                Name = "Barren Job",
                Schedule = "Manual",
                OutputTarget = "M3uFile",
                M3uOutputPath = "/app/playlists/barren.m3u",
                LastRunStatus = "Completed",
                LastRunResolvedTracks = 0,
                LastRunTotalTracks = 50,
            });
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "j4",
                Name = "Productive Job",
                Schedule = "Manual",
                OutputTarget = "M3uFile",
                M3uOutputPath = "/app/playlists/good.m3u",
                LastRunStatus = "Completed",
                LastRunResolvedTracks = 4,
                LastRunTotalTracks = 5,
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
        {
            var barrenCard = cut.FindAll(".panel-card")
                .Single(c => c.TextContent.Contains("Barren Job"));
            var goodCard = cut.FindAll(".panel-card")
                .Single(c => c.TextContent.Contains("Productive Job"));

            Assert.That(barrenCard.QuerySelector(".pill.warn"), Is.Not.Null,
                "a Completed run that resolved nothing reads amber");
            Assert.That(goodCard.QuerySelector(".pill.ok"), Is.Not.Null,
                "a Completed run that delivered keeps the green pill");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void SyncJobs_Renders_Title()
    {
        var cut = _ctx.Render<SyncJobs>();
        Assert.That(cut.Markup, Does.Contain("Sync jobs"));
    }

    [Test]
    public void SyncJobs_ShowsJobList()
    {
        var cut = _ctx.Render<SyncJobs>();
        Assert.That(cut.Markup, Does.Contain("Weekly Sync"));
        Assert.That(cut.Markup, Does.Contain("Failed Job"));
    }

    [Test]
    public void SyncJobs_CardShowsTheSourcePlaylistCover_OnlyForPlaylistJobs()
    {
        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".panel-card"), Is.Not.Empty), TimeSpan.FromSeconds(3));

        var playlistJob = cut.FindAll(".panel-card")
            .Single(c => c.TextContent.Contains("Weekly Sync"));
        var folderJob = cut.FindAll(".panel-card")
            .Single(c => c.TextContent.Contains("Failed Job"));

        var cover = playlistJob.QuerySelector(".sync-job-cover");
        Assert.That(cover, Is.Not.Null, "a playlist-backed job shows its playlist cover");
        Assert.That(cover!.GetAttribute("href"), Is.EqualTo("/playlists/src-1"),
            "the cover is a shortcut to the source playlist");
        Assert.That(cover.QuerySelector("img")?.GetAttribute("src"),
            Does.StartWith("/api/playlists/src-1/cover"),
            "the app cache endpoint replaces the source URL");
        Assert.That(folderJob.QuerySelector(".sync-job-cover"), Is.Null,
            "a folder job has no playlist cover");
    }

    [Test]
    public void SyncJobs_RowShowsTheSourcePlaylistCover()
    {
        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".panel-card"), Is.Not.Empty), TimeSpan.FromSeconds(3));
        cut.FindAll(".view-chip").Single(b => b.TextContent.Contains("Rows")).Click();

        cut.WaitForAssertion(() =>
        {
            var row = cut.FindAll(".entity-row")
                .Single(r => r.TextContent.Contains("Weekly Sync"));
            var cover = row.QuerySelector(".sync-job-row-cover");
            Assert.That(cover, Is.Not.Null, "the compact row keeps the source cover");
            Assert.That(cover!.QuerySelector("img")?.GetAttribute("src"),
                Does.StartWith("/api/playlists/src-1/cover"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task RunAllNow_RunsEveryJobOnce_OneAfterTheOther()
    {
        var order = new List<string>();
        _jobRunner.Setup(r => r.RunJobAsync(It.IsAny<SyncJob>(), It.IsAny<CancellationToken>()))
            .Callback<SyncJob, CancellationToken>((job, _) => order.Add(job.Id))
            .ReturnsAsync(new SyncJobRunLog(DateTime.UtcNow, SyncStatus.Completed, "ok", 0, 0));

        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Run all now")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Run all now").Click();

        cut.WaitForState(() => order.Count == 2, TimeSpan.FromSeconds(5));
        Assert.That(order, Has.Count.EqualTo(2), "both stored jobs ran");
        Assert.That(order, Is.EquivalentTo(new[] { "j1", "j2" }));
    }

    [Test]
    public async Task RunAllNow_ReportsAFailingJob_WithoutStoppingTheRest()
    {
        var ran = new List<string>();
        _jobRunner.Setup(r => r.RunJobAsync(It.IsAny<SyncJob>(), It.IsAny<CancellationToken>()))
            .Callback<SyncJob, CancellationToken>((job, _) => ran.Add(job.Id))
            .ReturnsAsync((SyncJob job, CancellationToken _) => new SyncJobRunLog(
                DateTime.UtcNow,
                job.Id == "j2" ? SyncStatus.Failed : SyncStatus.Completed,
                job.Id == "j2" ? "boom" : "ok", 0, 0));

        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Run all now")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Run all now").Click();

        cut.WaitForState(() => ran.Count == 2, TimeSpan.FromSeconds(5));
        Assert.That(ran, Has.Count.EqualTo(2), "a failed job does not stop the sweep");
    }

    [Test]
    public void SyncJobs_RowsToggle_RendersCompactRows_AndPersists()
    {
        var cut = _ctx.Render<SyncJobs>();

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".panel-card"), Is.Not.Empty), TimeSpan.FromSeconds(3));

        cut.FindAll(".view-chip").Single(b => b.TextContent.Contains("Rows")).Click();

        cut.WaitForAssertion(() =>
        {
            var rows = cut.FindAll(".entity-row");
            Assert.That(rows, Has.Count.EqualTo(2), "one row per job");
            Assert.That(cut.FindAll(".panel-card"), Is.Empty, "the cards give way to the rows");
            var weekly = rows.Single(r => r.TextContent.Contains("Weekly Sync"));
            Assert.That(weekly.TextContent, Does.Contain("M3U file"),
                "the row names the targets");
            Assert.That(weekly.QuerySelectorAll("button").Any(b => b.TextContent.Contains("Run now")),
                Is.True, "the row keeps the run action");
        }, TimeSpan.FromSeconds(5));

        using var db = _dbFactory.CreateDbContext();
        Assert.That(db.DownloaderSettings.Any(s => s.Key == "syncjobs_view" && s.Value == "rows"),
            Is.True, "the choice sticks for the next visit");
    }

    [Test]
    public void SyncJobs_CardSize_ChangesTheGrid_AndPersists()
    {
        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".panel-card"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(3));

        Assert.That(cut.Find(".sync-job-cards").ClassList, Does.Contain("cards-medium"),
            "the default is the medium grid");
        cut.Find("select[aria-label='Sync job card size']").Change("small");

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Find(".sync-job-cards").ClassList, Does.Contain("cards-small"),
                "the grid class changes with the picker");
        }, TimeSpan.FromSeconds(3));

        using var db = _dbFactory.CreateDbContext();
        Assert.That(db.DownloaderSettings.Any(s => s.Key == "syncjobs_card_size" && s.Value == "small"),
            Is.True, "the card size sticks for the next visit");
    }

    [Test]
    public void SyncJobs_SortByStatus_PutsFailuresFirst_AndPersists()
    {
        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".panel-card"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(3));
        Assert.That(cut.FindAll(".panel-card h2").First().TextContent.Trim(),
            Is.EqualTo("Weekly Sync"), "the default order is the most recent run");

        cut.Find(".sort-control select").Change("status");

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".panel-card h2").First().TextContent.Trim(),
                Is.EqualTo("Failed Job"), "a failed job is the first thing to look at");
        }, TimeSpan.FromSeconds(3));

        using var db = _dbFactory.CreateDbContext();
        Assert.That(db.DownloaderSettings.Any(s => s.Key == "syncjobs_sort" && s.Value == "status"),
            Is.True, "the chosen sort sticks for the next visit");
    }

    [Test]
    public void SyncJobs_SortByNextRun_PutsScheduledJobsBeforeManualOnes()
    {
        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".panel-card"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(3));

        cut.Find(".sort-control select").Change("next-run");

        cut.WaitForAssertion(() =>
        {
            var names = cut.FindAll(".panel-card h2").Select(h => h.TextContent.Trim()).ToList();
            Assert.That(names, Is.EqualTo(new[] { "Weekly Sync", "Failed Job" }),
                "a scheduled job with an upcoming run comes before a manual job");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void SyncJobs_WithoutJobs_HidesRunAllNow()
    {
        using (var db = _dbFactory.CreateDbContext())
        {
            db.SyncJobs.RemoveRange(db.SyncJobs);
            db.SaveChanges();
        }

        var cut = _ctx.Render<SyncJobs>();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("No sync jobs yet")), TimeSpan.FromSeconds(3));
        Assert.That(cut.Markup, Does.Not.Contain("Run all now"),
            "nothing to run means no run-all button");
    }

    [Test]
    public void SyncJobs_HasCreateNewButton()
    {
        var cut = _ctx.Render<SyncJobs>();
        var btns = cut.FindAll("button");
        Assert.That(btns.Any(b => b.TextContent.Trim().Contains("New sync job")), Is.True);
    }

    [Test]
    public void SyncJobs_ShowsRunButton()
    {
        var cut = _ctx.Render<SyncJobs>();
        var btns = cut.FindAll("button");
        Assert.That(btns.Any(b => b.TextContent.Trim().Contains("Run")), Is.True);
    }

    [Test]
    public void SyncJobs_HasOneCreateEntryPoint()
    {
        var cut = _ctx.Render<SyncJobs>();
        Assert.That(cut.FindAll("button").Any(b => b.TextContent.Contains("Advanced wizard")),
            Is.False, "the second wizard entry point is gone");
        cut.FindAll("button").First(b => b.TextContent.Trim().Contains("New sync job")).Click();
        Assert.That(cut.FindAll(".job-quick-modal"), Has.Count.EqualTo(1));
        Assert.That(cut.FindAll(".profile-targets .publish-option").Count, Is.GreaterThan(0),
            "the editor offers every publish profile as a target");
    }

    [Test]
    public async Task RunJobNow_ReallyRunsTheJob_RecordsHistoryAndWritesM3u()
    {
        // Real SQLite, real files on disk, the production SyncJobRunner:
        // the click must leave a completed run row and a real M3U file.
        var dbPath = Path.Combine(Path.GetTempPath(), $"mb-syncjob-{Guid.NewGuid():N}.db");
        var dir = Path.Combine(Path.GetTempPath(), $"mb-syncjob-{Guid.NewGuid():N}");
        var m3uPath = Path.Combine(dir, "weekly.m3u");
        Directory.CreateDirectory(dir);
        try
        {
            var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False").Options;
            var sqliteFactory = new InMemFactory(options);
            using (var db = sqliteFactory.CreateDbContext())
            {
                db.Database.EnsureCreated();

                var a = Path.Combine(dir, "a.mp3");
                await System.IO.File.WriteAllTextAsync(a, "x");
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "src-1", Name = "Weekly Source", SourceUrl = "stub:src-1",
                    Tracks = new List<TrackEntity>
                    {
                        new()
                        {
                            MelodyId = "mel-a", Title = "Alpha", Artist = "A",
                            DownloadStatus = "downloaded", CurrentPath = a, Position = 0,
                        },
                    },
                });
                db.SyncJobs.Add(new SyncJobEntity
                {
                    Id = "j1", Name = "Weekly Sync", SourceId = "src-1",
                    SearchLocationPaths = "[]", Schedule = "Manual",
                    OutputTarget = "M3uFile", M3uOutputPath = m3uPath,
                });
                db.SaveChanges();
            }

            // The production runner over the real DB, no media servers.
            _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(sqliteFactory);
            _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.SettingsStore(sqliteFactory));
            _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.MediaServerProfileStore(
                new MelodyBridge.Infrastructure.Services.SettingsStore(sqliteFactory)));
            _ctx.Services.AddSingleton<ISyncJobRunner>(new MelodyBridge.Infrastructure.Services.SyncJobRunner(
                sqliteFactory,
                new MelodyBridge.Infrastructure.Playlists.M3uGenerator(
                    NullLogger<MelodyBridge.Infrastructure.Playlists.M3uGenerator>.Instance),
                Array.Empty<IMediaServerSync>(),
                NullLogger<MelodyBridge.Infrastructure.Services.SyncJobRunner>.Instance));

            var cut = _ctx.Render<SyncJobs>();
            cut.WaitForAssertion(() =>
                Assert.That(cut.Markup, Does.Contain("Weekly Sync")), TimeSpan.FromSeconds(3));

            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Run now").Click();

            // The card's status pill flips to Completed after a real run.
            cut.WaitForState(() => cut.Markup.Contains("Completed"), TimeSpan.FromSeconds(5));
            Assert.That(cut.Markup, Does.Contain("Completed"));

            using (var db = sqliteFactory.CreateDbContext())
            {
                var runs = db.SyncJobRuns.AsNoTracking().Where(r => r.SyncJobId == "j1").ToList();
                Assert.That(runs, Has.Exactly(1).Items, "the click recorded a run-history row");
                Assert.That(runs[0].Status, Is.EqualTo("Completed"));
            }

            var lines = await System.IO.File.ReadAllLinesAsync(m3uPath);
            Assert.That(lines[0], Is.EqualTo("#EXTM3U"), "the M3U file was really written");
            Assert.That(lines.Any(l => l.EndsWith("a.mp3")), Is.True, "the downloaded track is in it");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(dbPath + suffix); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task RunJobNow_UsesTheTargetsPublishProfile()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mb-syncjob-{Guid.NewGuid():N}.db");
        var dir = Path.Combine(Path.GetTempPath(), $"mb-syncjob-{Guid.NewGuid():N}");
        var profileDir = Path.Combine(dir, "profile-playlists");
        var stalePath = Path.Combine(dir, "stale.m3u8");
        Directory.CreateDirectory(dir);
        try
        {
            var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False").Options;
            var sqliteFactory = new InMemFactory(options);
            var profile = new SyncRuleProfile
            {
                Id = "profile-run",
                Name = "Run profile",
                Kind = OutputTargetType.M3uFile,
                M3uOutputFolder = profileDir,
                M3uFileNamePattern = "{job}.m3u8",
                PathRemapRules = new() { [dir] = "/profile-path" },
            };
            using (var db = sqliteFactory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                var a = Path.Combine(dir, "a.mp3");
                await System.IO.File.WriteAllTextAsync(a, "x");
                db.Playlists.Add(new PlaylistEntity
                {
                    Id = "src-1", Name = "Weekly Source", SourceUrl = "stub:src-1",
                    Tracks = new List<TrackEntity>
                    {
                        new()
                        {
                            MelodyId = "mel-a", Title = "Alpha", Artist = "A",
                            DownloadStatus = "downloaded", CurrentPath = a, Position = 0,
                        },
                    },
                });
                var job = new SyncJobEntity
                {
                    Id = "j1", Name = "Weekly Sync", SourceId = "src-1",
                    SearchLocationPaths = "[]", Schedule = "Manual",
                    OutputTarget = "M3uFile", M3uOutputPath = stalePath,
                };
                MelodyBridge.Infrastructure.Services.SyncJobMapping.ApplyTargets(job, new[]
                {
                    new SyncTarget(OutputTargetType.M3uFile, M3uPath: stalePath,
                        RuleProfileId: profile.Id),
                });
                db.SyncJobs.Add(job);
                db.SaveChanges();
            }

            var store = new MelodyBridge.Infrastructure.Services.SyncRuleProfileStore(
                sqliteFactory);
            await store.SaveAsync(profile);

            _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(sqliteFactory);
            _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.SettingsStore(
                sqliteFactory));
            _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.MediaServerProfileStore(
                new MelodyBridge.Infrastructure.Services.SettingsStore(sqliteFactory)));
            _ctx.Services.AddSingleton(store);
            _ctx.Services.AddSingleton<ISyncJobRunner>(
                new MelodyBridge.Infrastructure.Services.SyncJobRunner(
                    sqliteFactory,
                    new MelodyBridge.Infrastructure.Playlists.M3uGenerator(
                        NullLogger<MelodyBridge.Infrastructure.Playlists.M3uGenerator>.Instance),
                    Array.Empty<IMediaServerSync>(),
                    NullLogger<MelodyBridge.Infrastructure.Services.SyncJobRunner>.Instance));

            var cut = _ctx.Render<SyncJobs>();
            cut.WaitForAssertion(() =>
                Assert.That(cut.Markup, Does.Contain("Weekly Sync")), TimeSpan.FromSeconds(3));
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Run now").Click();
            cut.WaitForState(() => cut.Markup.Contains("Completed"), TimeSpan.FromSeconds(5));
            Assert.That(cut.Markup, Does.Contain("Completed"));

            var expected = Path.Combine(profileDir, "Weekly Sync.m3u8");
            Assert.Multiple(() =>
            {
                Assert.That(System.IO.File.Exists(expected), Is.True,
                    "the target profile owns the path");
                Assert.That(System.IO.File.Exists(stalePath), Is.False,
                    "the stale stored path is not used");
            });
            var lines = await System.IO.File.ReadAllLinesAsync(expected);
            Assert.That(lines.Any(line => line.Contains("/profile-path/a.mp3")), Is.True,
                "the target profile also owns the path rules");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(dbPath + suffix); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task JobCard_LegacyServerTarget_DoesNotShowTheM3uProfileName()
    {
        var store = new SyncRuleProfileStore(_dbFactory);
        await store.SaveAsync(new SyncRuleProfile
        {
            Id = "m3u", Name = "Living room M3U", Kind = OutputTargetType.M3uFile,
            M3uOutputFolder = "/out", M3uFileNamePattern = "{job}.m3u8",
        });
        await new MediaServerProfileStore(new SettingsStore(_dbFactory)).SaveAsync(
            new MediaServerProfile
            {
                Id = "jf", Name = "Home Jellyfin", Kind = "Jellyfin",
                BaseUrl = "http://jf:8096", ApiKey = "key",
            });
        using (var db = _dbFactory.CreateDbContext())
        {
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "j-legacy-chip",
                Name = "Legacy chips",
                Schedule = "Manual",
                RuleProfileId = "m3u",
                TargetsJson = System.Text.Json.JsonSerializer.Serialize(new object[]
                {
                    new { kind = "M3uFile", m3uPath = "/out/Legacy chips.m3u8" },
                    new { kind = "JellyfinApi", profileId = "jf" },
                }),
                OutputTarget = "M3uFile",
                M3uOutputPath = "/out/Legacy chips.m3u8",
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<SyncJobs>();

        cut.WaitForAssertion(() =>
        {
            var chips = cut.FindAll(".target-chip")
                .Select(chip => chip.TextContent.Trim())
                .ToList();
            Assert.That(chips, Has.Some.Contains("Living room M3U"));
            Assert.That(chips, Has.Some.Contains("Home Jellyfin"));
            Assert.That(chips.Any(chip => chip.Contains("Home Jellyfin")
                && chip.Contains("Living room M3U")), Is.False,
                "the legacy server target keeps its connection name");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task JobCard_TwoServerProfiles_ShowBothPublishProfileNames()
    {
        var store = new MelodyBridge.Infrastructure.Services.SyncRuleProfileStore(_dbFactory);
        await store.SaveAsync(new SyncRuleProfile
        {
            Id = "pf1", Name = "Jellyfin One", Kind = OutputTargetType.JellyfinApi,
            MediaServerProfileId = "jf1",
        });
        await store.SaveAsync(new SyncRuleProfile
        {
            Id = "pf2", Name = "Jellyfin Two", Kind = OutputTargetType.JellyfinApi,
            MediaServerProfileId = "jf2",
        });
        using (var db = _dbFactory.CreateDbContext())
        {
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "j-chips",
                Name = "Chips",
                Schedule = "Manual",
                TargetsJson = System.Text.Json.JsonSerializer.Serialize(new object[]
                {
                    new { kind = "JellyfinApi", profileId = "jf1", ruleProfileId = "pf1" },
                    new { kind = "JellyfinApi", profileId = "jf2", ruleProfileId = "pf2" },
                }),
                OutputTarget = "JellyfinApi",
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<SyncJobs>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Jellyfin One"));
            Assert.That(cut.Markup, Does.Contain("Jellyfin Two"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task EditQuickPublishedJob_KeepsItsUniqueM3uFile()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"mb-syncjob-{Guid.NewGuid():N}.db");
        var dir = Path.Combine(Path.GetTempPath(), $"mb-syncjob-{Guid.NewGuid():N}");
        var playlistDir = Path.Combine(dir, "playlists");
        Directory.CreateDirectory(dir);
        try
        {
            var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False").Options;
            var sqliteFactory = new InMemFactory(options);
            using (var db = sqliteFactory.CreateDbContext())
            {
                db.Database.EnsureCreated();
                foreach (var (id, name) in new[] { ("p1", "AC/DC"), ("p2", "AC_DC") })
                {
                    var track = Path.Combine(dir, $"{id}.mp3");
                    await System.IO.File.WriteAllTextAsync(track, "x");
                    db.Playlists.Add(new PlaylistEntity
                    {
                        Id = id, Name = name, SourceUrl = $"stub:{id}",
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
                db.SaveChanges();
            }

            var store = new SyncRuleProfileStore(sqliteFactory);
            var profile = new SyncRuleProfile
            {
                Id = "m3u",
                Name = "M3U",
                Kind = OutputTargetType.M3uFile,
                M3uOutputFolder = playlistDir,
                M3uFileNamePattern = "{job}.m3u8",
            };
            await store.SaveAsync(profile);
            var created = await QuickSyncJobs.CreateAsync(
                sqliteFactory, store,
                new[] { ("p1", "AC/DC"), ("p2", "AC_DC") },
                new[] { profile.Id }, ScanSchedule.Manual);
            Assert.That(created.Created, Has.Count.EqualTo(2));

            // Simulate a row written before the override field existed:
            // the stored path has the suffix, the override is gone.
            using (var db = sqliteFactory.CreateDbContext())
            {
                var old = db.SyncJobs.Single(j => j.Name == "AC_DC");
                var targets = SyncJobMapping.TargetsOf(old).ToList();
                var index = targets.FindIndex(t => t.Kind == OutputTargetType.M3uFile);
                targets[index] = targets[index] with { M3uFileNameOverride = null };
                SyncJobMapping.ApplyTargets(old, targets);
                db.SaveChanges();
            }

            _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(sqliteFactory);
            _ctx.Services.AddSingleton(new SettingsStore(sqliteFactory));
            _ctx.Services.AddSingleton(new MediaServerProfileStore(new SettingsStore(sqliteFactory)));
            _ctx.Services.AddSingleton(store);
            _ctx.Services.AddSingleton<ISyncJobRunner>(new SyncJobRunner(
                sqliteFactory, new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                Array.Empty<IMediaServerSync>(), NullLogger<SyncJobRunner>.Instance));

            var cut = _ctx.Render<SyncJobs>();
            cut.WaitForAssertion(() =>
            {
                Assert.That(cut.Markup, Does.Contain("AC/DC"));
                Assert.That(cut.Markup, Does.Contain("AC_DC"));
                Assert.That(cut.Markup, Does.Contain("AC_DC (2).m3u8"),
                    "the card shows the recovered unique path");
            }, TimeSpan.FromSeconds(3));

            // Edit the job that got the numbered suffix.
            var card = cut.FindAll(".job-card").First(c => c.TextContent.Contains("AC_DC"));
            card.QuerySelector("button.card-menu-trigger")!.Click();
            cut.FindAll("button").First(b => b.TextContent.Trim() == "Edit").Click();
            cut.WaitForAssertion(() =>
                Assert.That(cut.FindAll(".job-quick-modal"), Is.Not.Empty),
                TimeSpan.FromSeconds(3));
            Assert.That(cut.Find(".job-quick-modal").TextContent,
                Does.Contain("AC_DC (2).m3u8"),
                "the editor previews the recovered unique path");
            Assert.That(cut.Find(".profile-targets .publish-option.on").TextContent,
                Does.Contain("AC_DC (2).m3u8"),
                "the ticked profile row names the same file as the preview");
            cut.FindAll("button").First(b => b.TextContent.Trim() == "Save changes").Click();
            cut.WaitForAssertion(() =>
                Assert.That(cut.FindAll(".job-quick-modal"), Is.Empty),
                TimeSpan.FromSeconds(3));

            using (var db = sqliteFactory.CreateDbContext())
            {
                var edited = db.SyncJobs.Single(j => j.Name == "AC_DC");
                var target = SyncJobMapping.TargetsOf(edited)
                    .Single(t => t.Kind == OutputTargetType.M3uFile);
                Assert.That(target.M3uFileNameOverride, Is.EqualTo("AC_DC (2).m3u8"),
                    "editing a quick job keeps its unique file name");
            }

            var profiles = await store.GetAllAsync();
            var runner = new SyncJobRunner(
                sqliteFactory, new M3uGenerator(NullLogger<M3uGenerator>.Instance),
                Array.Empty<IMediaServerSync>(), NullLogger<SyncJobRunner>.Instance);
            using (var db = sqliteFactory.CreateDbContext())
            {
                foreach (var entity in db.SyncJobs.ToList())
                    await runner.RunJobAsync(SyncJobMapping.MapToDomain(entity, profiles));
            }

            var files = Directory.GetFiles(playlistDir, "*.m3u8");
            Assert.That(files, Has.Length.EqualTo(2),
                "both quick jobs keep their own file after the edit");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(dbPath + suffix); } catch { /* best effort */ }
        }
    }

    [Test]
    public void EditButton_OpensTheEditor_HydratedWithJobValues()
    {
        var cut = _ctx.Render<SyncJobs>();
        cut.FindAll("button.card-menu-trigger").First().Click();
        var editBtn = cut.FindAll("button").First(b => b.TextContent.Trim() == "Edit");
        editBtn.Click();

        Assert.That(cut.FindAll(".job-quick-modal"), Has.Count.EqualTo(1));
        Assert.That(cut.Find(".wizard-header .eyebrow").TextContent, Does.Contain("Edit sync job"));
        var nameInput = cut.Find("input[placeholder='e.g. My Summer Hits']");
        Assert.That(nameInput.GetAttribute("value"), Is.EqualTo("Weekly Sync"));
    }

    [Test]
    public void EditJob_SaveUpdates_ExistingEntity_InDb()
    {
        var cut = _ctx.Render<SyncJobs>();
        cut.FindAll("button.card-menu-trigger").First().Click();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Edit").Click();
        // The job predates profiles: ticking one replaces its legacy M3U
        // target with the profile's own path.
        var target = cut.FindAll(".profile-targets .publish-option")
            .First(o => o.TextContent.Contains("M3U"));
        target.QuerySelector("input[type='checkbox']")!.Change(true);
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Save changes").Click();

        using var db = _dbFactory.CreateDbContext();
        var all = db.SyncJobs.IgnoreQueryFilters().ToList();
        Assert.That(all.Count, Is.EqualTo(2), "edit must update, not duplicate");
        var updated = all.First(j => j.Id == "j1");
        Assert.That(updated.Name, Is.EqualTo("Weekly Sync"));
        Assert.That(SyncJobMapping.TargetsOf(updated)
                .Single(t => t.Kind == OutputTargetType.M3uFile).M3uPath,
            Is.EqualTo(Path.Combine("/app/playlists", "Weekly Sync.m3u8")),
            "the ticked publish profile owns the path");
        Assert.That(updated.LastRunStatus, Is.EqualTo("Completed"), "edit must not reset run status");
    }

    private class InMemFactory : IDbContextFactory<MelodyBridgeDbContext>
    {
        private readonly DbContextOptions<MelodyBridgeDbContext> _options;
        public InMemFactory(DbContextOptions<MelodyBridgeDbContext> options) => _options = options;
        public MelodyBridgeDbContext CreateDbContext() => new(_options);
    }

}
