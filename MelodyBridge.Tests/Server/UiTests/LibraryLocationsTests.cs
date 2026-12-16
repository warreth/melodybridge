using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Pages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// Module B library UI, on a real SQLite database: the schedule picker
/// persists a chosen schedule, live monitoring is stored on the location,
/// each location card shows its MELODY_ID file count and last-scan time,
/// and the Docker mount-path warning is present on the add-location modal.
/// </summary>
[TestFixture]
[Category("UI")]
public class LibraryLocationsTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private Mock<ILibraryScanner> _scanner = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-lib-{Guid.NewGuid():N}.db");
        _factory = new TestSqliteFactory(_dbPath);
        _scanner = new Mock<ILibraryScanner>();
        _scanner.Setup(s => s.ScanAsync(It.IsAny<IEnumerable<ScanLocation>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult(MelodyBridge.Core.ScanReport.Empty));

        using (var db = _factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.ScanLocations.Add(new ScanLocationEntity
            {
                Path = "/music/rock",
                ScheduleCron = "0 9 * * 1",
                LiveMonitoring = true,
                LastScannedAt = new DateTime(2026, 7, 6, 9, 0, 0, DateTimeKind.Utc),
            });
            db.ScanLocations.Add(new ScanLocationEntity { Path = "/music/jazz" }); // manual, never scanned
            db.Tracks.AddRange(
                new TrackEntity { MelodyId = "a", CurrentPath = "/music/rock/song.flac" },
                new TrackEntity { MelodyId = "b", CurrentPath = "/music/rock/deep/other.flac" },
                new TrackEntity { MelodyId = "c", CurrentPath = "/music/jazz/tune.mp3" },
                new TrackEntity { MelodyId = "d", CurrentPath = "/elsewhere/stray.flac" }, // outside both
                new TrackEntity { CurrentPath = "/music/rock/notagged.flac" }); // no MELODY_ID: not counted
            db.SaveChanges();
        }

        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        _ctx.Services.AddDownloadPages(_factory);
        // After AddDownloadPages: its real scanner registration would
        // otherwise win over this mock and scan the seeded /music paths.
        _ctx.Services.AddSingleton<ILibraryScanner>(_scanner.Object);
    }

    [TearDown]
    public void TearDown()
    {
        _ctx.Dispose();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    [Test]
    public void LocationCard_ShowsFileCountAndLastScan()
    {
        var cut = _ctx.Render<Library>();

        // A table puts the count in its own column, so the assertion reads the
        // row for each folder instead of a sentence.
        var rock = cut.FindAll(".location-card").Single(r => r.TextContent.Contains("/music/rock"));
        var jazz = cut.FindAll(".location-card").Single(r => r.TextContent.Contains("/music/jazz"));
        Assert.That(rock.QuerySelector(".lib-row-main small")?.TextContent, Does.Contain("2 files"),
            "the rock folder holds exactly two tagged files (nested ones included)");
        Assert.That(jazz.QuerySelector(".lib-row-main small")?.TextContent, Does.Contain("1 file"),
            "the jazz folder holds exactly one tagged file");
        Assert.That(rock.TextContent, Does.Contain("2026-07-06"),
            "the stored last-scan time renders in a stable format");
        Assert.That(jazz.TextContent, Does.Contain("never"),
            "a location that was never scanned says so");
    }

    [Test]
    public void LocationCard_ShowsScheduleAndLiveBadge()
    {
        var cut = _ctx.Render<Library>();

        var rock = cut.FindAll(".location-card").Single(r => r.TextContent.Contains("/music/rock"));
        var jazz = cut.FindAll(".location-card").Single(r => r.TextContent.Contains("/music/jazz"));
        Assert.That(rock.TextContent, Does.Contain("cron 0 9 * * 1"),
            "the stored cron schedule is described on the folder's row");
        Assert.That(jazz.TextContent, Does.Contain("manual"),
            "a location without a schedule shows manual");
        Assert.That(rock.TextContent, Does.Contain("live"),
            "live monitoring is visible per location");
        Assert.That(jazz.TextContent, Does.Not.Contain("live"),
            "a folder without live monitoring does not claim it");
    }

    [Test]
    public async Task ArchiveProfileFolder_RegistersItselfAndShowsAsArchive()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-archive-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var store = _ctx.Services.GetRequiredService<ArchiveProfileStore>();
            await store.SaveAsync(new ArchiveProfileEntity
            {
                Id = "",
                Name = "Opus mirror",
                RootPath = root,
                Format = "opus:128",
                Enabled = true,
            });

            var cut = _ctx.Render<Library>();

            cut.WaitForAssertion(() =>
            {
                var archiveSection = cut.Find("[data-section='archive']");
                var card = archiveSection.QuerySelectorAll(".archive-card")
                    .Single(c => c.TextContent.Contains(root));
                Assert.Multiple(() =>
                {
                    Assert.That(card.TextContent, Does.Contain("Opus mirror"),
                        "a new profile shows its own row");
                    Assert.That(cut.Find("[data-section='folders']").TextContent,
                        Does.Not.Contain(root),
                        "the profile's folder stays out of the music folders");
                });
            }, TimeSpan.FromSeconds(3));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task ManagedJellyfinLibrary_ShowsInfoWithoutEditOrDelete()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-jellyfin-library-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var servers = _ctx.Services.GetRequiredService<MediaServerProfileStore>();
            await servers.SaveAsync(new MediaServerProfile
            {
                Id = "jf-ui",
                Name = "Living room",
                Kind = "Jellyfin",
                BaseUrl = "http://jellyfin:8096",
                ApiKey = "key",
                JellyfinLibraryPath = root,
            });
            var archives = _ctx.Services.GetRequiredService<ArchiveProfileStore>();
            await _ctx.Services.GetRequiredService<SettingsStore>().SetAsync(
                "archive_path", Path.Combine(root, "default-archive"));
            await _ctx.Services.GetRequiredService<SettingsStore>().SetAsync(
                "archive_format", "opus:128");
            var managed = await archives.SaveManagedAsync(new ArchiveProfileEntity
            {
                Id = "jellyfin:jf-ui",
                Name = "Jellyfin library",
                RootPath = root,
                Format = "auto",
                Layout = ArchiveProfileLayouts.Album,
                HardLink = true,
                ManagedBy = "jellyfin:jf-ui",
                AlwaysInclude = true,
                Enabled = true,
                SourceProfileId = SyncSourceVariants.DefaultArchive,
            });
            await using (var db = _factory.CreateDbContext())
            {
                db.Tracks.Add(new TrackEntity
                {
                    Id = 9001,
                    MelodyId = "managed-ui",
                    Title = "Song",
                    CurrentPath = Path.Combine(root, "Artist", "Album", "song.mp3"),
                    DownloadStatus = "downloaded",
                });
                db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
                {
                    TrackId = 9001,
                    ProfileId = managed.Id,
                    Path = Path.Combine(root, "Artist", "Album", "song.mp3"),
                    IsHardLink = true,
                    SizeBytes = 1024,
                });
                db.Tracks.Add(new TrackEntity
                {
                    Id = 9002,
                    MelodyId = "managed-ui-old",
                    Title = "Old song",
                    CurrentPath = Path.Combine(Path.GetTempPath(), "mb-jellyfin-old", "old.mp3"),
                    DownloadStatus = "downloaded",
                });
                db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
                {
                    TrackId = 9002,
                    ProfileId = managed.Id,
                    Path = Path.Combine(Path.GetTempPath(), "mb-jellyfin-old", "old.mp3"),
                    IsHardLink = true,
                    SizeBytes = 1024,
                });
                db.Tracks.Add(new TrackEntity
                {
                    Id = 9003,
                    MelodyId = "managed-ui-missing-source",
                    Title = "Missing source",
                    CurrentPath = Path.Combine(root, "missing-source.mp3"),
                    DownloadStatus = "downloaded",
                });
                db.TrackArchiveCopies.Add(new TrackArchiveCopyEntity
                {
                    TrackId = 9003,
                    ProfileId = managed.Id,
                    Path = null,
                    Warning = "the selected source archive copy is missing",
                    SizeBytes = 0,
                });
                await db.SaveChangesAsync();
            }

            var cut = _ctx.Render<Library>();

            cut.WaitForAssertion(() =>
            {
                Assert.That(cut.Markup, Does.Contain("Jellyfin libraries"));
                var row = cut.FindAll("li").Single(li =>
                    li.TextContent.Contains("Jellyfin library for Living room"));
                Assert.Multiple(() =>
                {
                    Assert.That(row.TextContent, Does.Contain("managed"));
                    Assert.That(row.TextContent, Does.Contain("Artist/Album"));
                    Assert.That(row.TextContent, Does.Contain("hardlinked"));
                    Assert.That(row.TextContent, Does.Contain("Source: Default archive (Opus 128 kbps)"));
                    Assert.That(row.TextContent, Does.Contain("1 warnings"),
                        "a failed source row without a path still counts as a warning");
                    Assert.That(row.TextContent, Does.Contain("source missing"));
                    Assert.That(row.TextContent, Does.Contain("1 file"));
                    Assert.That(row.TextContent, Does.Not.Contain("2 files"),
                        "a row from the old folder does not count as a file in this one");
                    Assert.That(row.QuerySelectorAll("button")
                        .Any(button => button.TextContent.Contains("Edit")), Is.False,
                        "a managed Jellyfin library is not editable here");
                    Assert.That(row.QuerySelectorAll("button")
                        .Any(button => button.TextContent.Contains("Delete")), Is.False,
                        "a managed Jellyfin library has no delete action here");
                });
            }, TimeSpan.FromSeconds(3));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task ManagedJellyfinLibrary_FolderMismatch_ShowsRepairWarning()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-jellyfin-mismatch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var servers = _ctx.Services.GetRequiredService<MediaServerProfileStore>();
            await servers.SaveAsync(new MediaServerProfile
            {
                Id = "jf-mismatch",
                Name = "Living room",
                Kind = "Jellyfin",
                BaseUrl = "http://jellyfin:8096",
                ApiKey = "key",
                JellyfinLibraryPath = Path.Combine(root, "new-folder"),
            });
            var archives = _ctx.Services.GetRequiredService<ArchiveProfileStore>();
            await archives.SaveManagedAsync(new ArchiveProfileEntity
            {
                Id = "jellyfin:jf-mismatch",
                Name = "Jellyfin library (Living room)",
                RootPath = root,
                Format = "auto",
                Layout = ArchiveProfileLayouts.Album,
                HardLink = true,
                ManagedBy = "jellyfin:jf-mismatch",
                AlwaysInclude = true,
                Enabled = true,
            });

            var cut = _ctx.Render<Library>();

            cut.WaitForAssertion(() =>
            {
                Assert.That(cut.Markup, Does.Contain("folder mismatch"));
                Assert.That(cut.Markup, Does.Contain("points at another folder"),
                    "a saved connection folder that differs from the managed root is surfaced");
            }, TimeSpan.FromSeconds(3));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task ManagedJellyfinLibrary_DuplicateOwnerRows_DoNotBreakThePage()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-jellyfin-duplicate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var servers = _ctx.Services.GetRequiredService<MediaServerProfileStore>();
            await servers.SaveAsync(new MediaServerProfile
            {
                Id = "jf-duplicate",
                Name = "Living room",
                Kind = "Jellyfin",
                BaseUrl = "http://jellyfin:8096",
                ApiKey = "key",
                JellyfinLibraryPath = root,
            });
            await using (var db = _factory.CreateDbContext())
            {
                foreach (var id in new[] { "dup-a", "dup-b" })
                {
                    db.ArchiveProfiles.Add(new ArchiveProfileEntity
                    {
                        Id = id,
                        Name = "Jellyfin library (Living room)",
                        RootPath = root,
                        Format = "auto",
                        Layout = ArchiveProfileLayouts.Album,
                        HardLink = true,
                        ManagedBy = "jellyfin:jf-duplicate",
                        AlwaysInclude = true,
                        Enabled = true,
                    });
                }
                await db.SaveChangesAsync();
            }

            var cut = _ctx.Render<Library>();

            cut.WaitForAssertion(() =>
                Assert.That(cut.Markup, Does.Contain("Jellyfin libraries"),
                    "duplicate owner rows must not throw during load"),
                TimeSpan.FromSeconds(3));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task ManagedJellyfinLibrary_PrimarySourceMissing_ShowsWarning()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-jellyfin-primary-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await _ctx.Services.GetRequiredService<SettingsStore>().SetAsync(
                "music_path", Path.Combine(root, "missing-music"));
            var servers = _ctx.Services.GetRequiredService<MediaServerProfileStore>();
            await servers.SaveAsync(new MediaServerProfile
            {
                Id = "jf-primary",
                Name = "Living room",
                Kind = "Jellyfin",
                BaseUrl = "http://jellyfin:8096",
                ApiKey = "key",
                JellyfinLibraryPath = root,
            });
            await _ctx.Services.GetRequiredService<ArchiveProfileStore>()
                .SaveManagedAsync(new ArchiveProfileEntity
                {
                    Id = "jellyfin:jf-primary",
                    Name = "Jellyfin library (Living room)",
                    RootPath = root,
                    Format = "auto",
                    Layout = ArchiveProfileLayouts.Album,
                    HardLink = true,
                    ManagedBy = "jellyfin:jf-primary",
                    AlwaysInclude = true,
                    Enabled = true,
                });

            var cut = _ctx.Render<Library>();

            cut.WaitForAssertion(() =>
            {
                Assert.That(cut.Markup, Does.Contain("Source: Primary downloads"));
                Assert.That(cut.Markup, Does.Contain("source missing"),
                    "a missing music folder is a source problem for the primary source too");
            }, TimeSpan.FromSeconds(3));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task ArchiveProfiles_SaveAndDeleteOnTheLibraryPage()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"mb-archive-{Guid.NewGuid():N}");
        var cut = _ctx.Render<Library>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Archive copies"));
            Assert.That(cut.Markup, Does.Contain("Default archive"),
                "wait for the async library load before clicking, or the button handler is stale");
        }, TimeSpan.FromSeconds(3));
        await cut.InvokeAsync(() => cut.FindAll("button")
            .First(b => b.TextContent.Contains("Add destination")).Click());

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add an archive destination")), TimeSpan.FromSeconds(3));
        var name = cut.FindAll(".wizard-modal label")
            .Single(l => l.TextContent.TrimStart().StartsWith("Name"))
            .QuerySelector("input")!;
        name.Change("Opus copy");
        var root = cut.FindAll(".wizard-modal label")
            .Single(l => l.TextContent.Contains("Folder"))
            .QuerySelector("input")!;
        root.Change(folder);
        await cut.InvokeAsync(() => cut.FindAll("button")
            .First(b => b.TextContent.Contains("Save destination")).Click());

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Opus copy"));
            Assert.That(cut.Markup, Does.Contain("Opus 128 kbps"));
        }, TimeSpan.FromSeconds(5));

        using (var db = _factory.CreateDbContext())
        {
            var saved = db.ArchiveProfiles.AsNoTracking().Single(p => p.Name == "Opus copy");
            Assert.Multiple(() =>
            {
                Assert.That(saved.RootPath, Is.EqualTo(folder.Trim()));
                Assert.That(saved.Format, Is.EqualTo("opus:128"));
                Assert.That(saved.Enabled, Is.True);
            });
        }

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("button").Any(b => b.GetAttribute("aria-label") == "Delete Opus copy"),
                Is.True, "the saved destination offers a delete action"), TimeSpan.FromSeconds(5));
        await cut.InvokeAsync(() => cut.FindAll("button")
            .Single(b => b.GetAttribute("aria-label") == "Delete Opus copy").Click());
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Delete Opus copy?")), TimeSpan.FromSeconds(3));
        await cut.InvokeAsync(() => cut.FindAll("button")
            .First(b => b.TextContent.Trim() == "Delete destination").Click());

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Not.Contain("Opus copy")), TimeSpan.FromSeconds(5));
        using (var db = _factory.CreateDbContext())
            Assert.That(db.ArchiveProfiles.Count(p => p.Name == "Opus copy"), Is.Zero);
    }

    [Test]
    public void Library_ShowsTheDefaultAndEachDestination()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "p-opus",
                Name = "Opus mirror",
                RootPath = "/archive-opus",
                Format = "opus:128",
                Enabled = true,
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<Library>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Default archive"),
                "the default row sits above the named profiles");
            Assert.That(cut.Markup, Does.Contain("Opus mirror"));
            Assert.That(cut.Markup, Does.Contain("/archive-opus"));
            Assert.That(cut.Markup, Does.Contain("Opus 128 kbps"));
            Assert.That(cut.FindAll(".archive-card"), Has.Count.EqualTo(1));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Library_DestinationTogglePersists()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "p-mp3",
                Name = "MP3 car",
                RootPath = "/archive-mp3",
                Format = "mp3:192",
                Enabled = true,
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<Library>();
        cut.WaitForAssertion(() => Assert.That(cut.FindAll(".archive-card"), Has.Count.EqualTo(1)),
            TimeSpan.FromSeconds(3));
        cut.Find("input[aria-label='Enable MP3 car']").Change(false);

        cut.WaitForAssertion(() =>
        {
            using var db = _factory.CreateDbContext();
            Assert.That(db.ArchiveProfiles.AsNoTracking().Single(p => p.Id == "p-mp3").Enabled,
                Is.False, "the toggle writes through to the store");
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void AddLocationModal_ShowsDockerMountWarning()
    {
        var cut = _ctx.Render<Library>();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add music folder").Click();
        // The page initializes asynchronously; under load the modal can
        // land a moment after the click.
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Add scan location")),
            TimeSpan.FromSeconds(5));

        // The shared MountWarning component, same text on every screen.
        Assert.That(cut.Markup, Does.Contain("mount-warning"),
            "the shared warning component renders in the modal");
        Assert.That(cut.Markup, Does.Contain("as the container sees it"),
            "the notice names the container-path rule");
        Assert.That(cut.Markup, Does.Contain("volumes:"),
            "the notice points at the compose volumes section");
        Assert.That(cut.Markup, Does.Contain("zero files"),
            "the notice says what a wrong path costs: a scan that finds nothing");
    }

    [Test]
    public void AddLocationModal_HasScheduleModePicker()
    {
        var cut = _ctx.Render<Library>();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add music folder").Click();
        // The page initializes asynchronously; under the full suite the
        // modal can land a moment after the click.
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Add scan location")),
            TimeSpan.FromSeconds(5));

        // The same six named options everywhere, the sync job wording.
        foreach (var option in new[] { "Manual", "Hourly", "Daily", "Weekly", "Monthly", "Cron" })
            Assert.That(cut.Markup, Does.Contain($">{option}</option>"),
                $"the schedule select offers {option}");
    }

    [Test]
    public void SaveLocation_PersistsScheduleAndLiveMonitoring()
    {
        var cut = _ctx.Render<Library>();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add music folder").Click();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Add scan location")),
            TimeSpan.FromSeconds(5));

        // A real directory: saving refuses paths the app cannot see.
        var dir = Path.Combine(Path.GetTempPath(), $"mb-loc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        // Fill the path.
        cut.Find("input[placeholder='/music']").Change(dir);

        // Pick Hourly in the schedule select (the first select in the
        // modal belongs to SchedulePicker).
        var selects = cut.FindAll(".wizard-modal select");
        selects[0].Change("Hourly");
        cut.Render(); // let the picker push the new schedule up

        // Live monitoring is on by default; submit.
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add music folder" && b.ClassList.Contains("primary")).Click();
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            using var db = _factory.CreateDbContext();
            var saved = db.ScanLocations.SingleOrDefault(l => l.Path == dir);
            Assert.That(saved, Is.Not.Null, "the location is saved");
            Assert.That(saved!.ScheduleCron, Is.EqualTo("0 * * * *"),
                "the Hourly preset lands as its cron equivalent");
            Assert.That(saved.LiveMonitoring, Is.True);
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void SaveLocation_CustomCron_Persists()
    {
        var cut = _ctx.Render<Library>();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add music folder").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("input[placeholder='/music']"), Has.Count.EqualTo(1),
                "the add dialog opens"));

        // A real directory: saving refuses paths the app cannot see.
        var dir = Path.Combine(Path.GetTempPath(), $"mb-loc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        cut.Find("input[placeholder='/music']").Change(dir);

        var selects = cut.FindAll(".wizard-modal select");
        selects[0].Change("Cron"); // mode
        cut.Render();

        // Custom mode shows the free-text cron input; the picker pushes its
        // value through an async callback, so wait for the field to render.
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("input[placeholder='30 4 * * *']"), Has.Count.EqualTo(1),
                "choosing Cron shows the expression field"), TimeSpan.FromSeconds(5));
        cut.Find("input[placeholder='30 4 * * *']").Change("0 22 * * 5");
        cut.Render();

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add music folder" && b.ClassList.Contains("primary")).Click();
        cut.WaitForAssertion(() =>
        {
            using var db = _factory.CreateDbContext();
            var saved = db.ScanLocations.SingleOrDefault(l => l.Path == dir);
            Assert.That(saved, Is.Not.Null, "the location is saved");
            Assert.That(saved!.ScheduleCron, Is.EqualTo("0 22 * * 5"),
                "the typed cron expression lands in the DB verbatim");
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void RunScan_StampsLastScannedAt()
    {
        // A real folder: the seeded /music paths do not exist on the test
        // host, and a missing folder must not read as scanned any more.
        var scannedDir = Path.Combine(Path.GetTempPath(), $"mb-libscan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scannedDir);
        try
        {
            using (var db = _factory.CreateDbContext())
            {
                db.ScanLocations.Add(new ScanLocationEntity { Path = scannedDir });
                db.SaveChanges();
            }

            var cut = _ctx.Render<Library>();
            cut.FindAll("button").First(b => b.TextContent.Contains("Scan local files")).Click();
            cut.Render();

            DateTime? stamped = null;
            var diag = "no task run recorded";
            for (var attempt = 0; attempt < 100 && stamped is null; attempt++)
            {
                using (var db = _factory.CreateDbContext())
                {
                    stamped = db.ScanLocations.Single(l => l.Path == scannedDir).LastScannedAt;
                    var run = db.TaskRuns.OrderByDescending(r => r.StartedAt).FirstOrDefault();
                    if (run is not null)
                        diag = $"task run {run.TaskKey} outcome={run.Outcome} summary={run.Summary}";
                }
                if (stamped is null) Thread.Sleep(100);
            }
            Assert.That(stamped, Is.Not.Null,
                $"a scanned folder gets a last-scan stamp after Run scan ({diag})");
        }
        finally
        {
            try { Directory.Delete(scannedDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public void SaveLocation_NonExistentPath_ShowsError_AndDoesNotSave()
    {
        var cut = _ctx.Render<Library>();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add music folder").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("input[placeholder='/music']"), Has.Count.EqualTo(1),
                "the add dialog opens"));

        // A host-style path the app cannot see from inside its process.
        cut.Find("input[placeholder='/music']").Change("/home/someone/Music/techno");
        cut.Render();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add music folder" && b.ClassList.Contains("primary")).Click();
        cut.Render();

        Assert.That(cut.Markup, Does.Contain("does not exist from the app's point of view"),
            "the inline error names the container-vs-host path trap");
        Assert.That(cut.Markup, Does.Contain("wizard-modal"),
            "the modal stays open so the user can fix the path");

        using var db = _factory.CreateDbContext();
        Assert.That(db.ScanLocations.Count(l => l.Path == "/home/someone/Music/techno"), Is.Zero,
            "a path the app cannot see is never saved");
    }

    [Test]
    public void LocationCard_MissingPath_ShowsErrPill()
    {
        // /music/jazz from Setup does not exist on the test host: the card
        // must say so instead of silently reporting zero files.
        var cut = _ctx.Render<Library>();

        cut.WaitForAssertion(() =>
        {
            var card = cut.FindAll(".location-card").Single(c => c.TextContent.Contains("/music/jazz"));
            Assert.That(card.QuerySelector(".pill.err"), Is.Not.Null,
                "a path the app cannot see gets an explicit missing marker");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task SavingADefaultArchive_RegistersItAsAScanLocation()
    {
        var archiveDir = Path.Combine(Path.GetTempPath(), $"mb-archive-{Guid.NewGuid():N}");
        Directory.CreateDirectory(archiveDir);
        try
        {
            var cut = _ctx.Render<Library>();
            cut.WaitForAssertion(() => Assert.That(cut.FindAll(".archive-default-row"), Has.Count.EqualTo(1)));

            cut.FindAll(".archive-default-row button")
                .First(b => b.TextContent.Trim() == "Edit").Click();
            cut.WaitForAssertion(() =>
                Assert.That(cut.Markup, Does.Contain("Default archive")));

            cut.Find("input[placeholder='/archive-opus']").Change(archiveDir);
            cut.FindAll("button").First(b => b.TextContent.Trim() == "Save destination").Click();

            cut.WaitForAssertion(() =>
            {
                using var db = _factory.CreateDbContext();
                Assert.That(db.ScanLocations.Any(location => location.Path == archiveDir), Is.True,
                    "the default archive folder joins the scan locations so its files are known copies");
                Assert.That(db.DownloaderSettings.Single(s => s.Key == "archive_path").Value,
                    Is.EqualTo(archiveDir), "the setting itself is stored");
            }, TimeSpan.FromSeconds(5));
        }
        finally
        {
            try { Directory.Delete(archiveDir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task ClearingADefaultArchive_RemovesItsScanLocation()
    {
        var oldArchive = Path.Combine(Path.GetTempPath(), $"mb-archive-old-{Guid.NewGuid():N}");
        Directory.CreateDirectory(oldArchive);
        try
        {
            using (var db = _factory.CreateDbContext())
            {
                db.DownloaderSettings.Add(new DownloaderSettingEntity
                    { Key = "archive_path", Value = oldArchive });
                db.DownloaderSettings.Add(new DownloaderSettingEntity
                    { Key = "archive_format", Value = "auto" });
                db.ScanLocations.Add(new ScanLocationEntity { Path = oldArchive });
                db.SaveChanges();
            }

            var cut = _ctx.Render<Library>();
            cut.WaitForAssertion(() =>
            {
                Assert.That(cut.Markup, Does.Contain(oldArchive));
                Assert.That(cut.FindAll(".archive-default-row button")
                    .Any(button => button.TextContent.Trim() == "Edit"), Is.True,
                    "wait for the destination row before clicking");
            });

            cut.FindAll(".archive-default-row button")
                .First(b => b.TextContent.Trim() == "Edit").Click();
            cut.WaitForAssertion(() =>
                Assert.That(cut.FindAll("input[placeholder='/archive-opus']"), Has.Count.EqualTo(1),
                    "the destination editor is open before its fields are read"),
                TimeSpan.FromSeconds(3));
            cut.Find("input[placeholder='/archive-opus']").Change("");
            cut.WaitForAssertion(() =>
                Assert.That(cut.FindAll("button")
                        .Any(b => b.TextContent.Trim() == "Save destination"), Is.True,
                    "the save action is in the editor before it is clicked"),
                TimeSpan.FromSeconds(3));
            cut.FindAll("button").First(b => b.TextContent.Trim() == "Save destination").Click();

            cut.WaitForAssertion(() =>
            {
                using var db = _factory.CreateDbContext();
                Assert.That(db.ScanLocations.Any(location => location.Path == oldArchive), Is.False,
                    "a cleared archive root stops being scanned as music");
            }, TimeSpan.FromSeconds(5));
        }
        finally
        {
            try { Directory.Delete(oldArchive, recursive: true); } catch { /* best effort */ }
        }
    }

}
