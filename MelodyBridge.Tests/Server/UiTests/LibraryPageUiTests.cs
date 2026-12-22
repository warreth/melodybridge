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
/// The simplified Library page: it explains folder scanning and matching,
/// lists the scan folders and keeps the add-location wizard: but holds no
/// tracks table anymore, because track lists live on the playlist pages.
/// Real SQLite, the real scanner mocked only at the ILibraryScanner edge.
/// </summary>
[TestFixture]
[Category("UI")]
public class LibraryPageUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private Mock<ILibraryScanner> _scanner = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-libui-{Guid.NewGuid():N}.db");
        _factory = new TestSqliteFactory(_dbPath);
        _scanner = new Mock<ILibraryScanner>();
        _scanner.Setup(s => s.ScanAsync(It.IsAny<IEnumerable<ScanLocation>>(), It.IsAny<CancellationToken>()))
            .Returns(Task.FromResult(MelodyBridge.Core.ScanReport.Empty));

        using (var db = _factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.ScanLocations.Add(new ScanLocationEntity { Path = "/music/rock" });
            db.SaveChanges();
        }

        _ctx.Services.AddSingleton<ILibraryScanner>(_scanner.Object);
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        _ctx.Services.AddDownloadPages(_factory);
    }

    [TearDown]
    public void TearDown()
    {
        _ctx.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { /* best effort */ }
        }
    }

    [Test]
    public void LibraryPage_ShowsTitleAndIntro()
    {
        var cut = _ctx.Render<Library>();

        Assert.That(cut.Find("h1").TextContent, Is.EqualTo("Library"),
            "the page keeps its title");
        Assert.That(cut.Find(".page-title p").TextContent, Does.Contain("Folders that hold your music"),
            "the intro explains what the page does now");
        Assert.That(cut.Markup, Does.Contain("MELODY_ID"),
            "the page mentions the ID tag that drives matching");
    }

    [Test]
    public void LibraryPage_HasRunScanAndAddLocationButtons()
    {
        var cut = _ctx.Render<Library>();

        var buttons = cut.FindAll("button").Select(b => b.TextContent.Trim()).ToList();
        Assert.That(buttons, Does.Contain("Scan local files"));
        Assert.That(buttons, Does.Contain("Add music folder"));
    }

    [Test]
    public void LibraryPage_ShowsFoldersPanelWithLocation()
    {
        var cut = _ctx.Render<Library>();

        Assert.That(cut.Markup, Does.Contain("Music folders"),
            "the folders panel names its section");
        Assert.That(cut.FindAll(".location-card").Count, Is.GreaterThan(0),
            "the configured location is listed");
        Assert.That(cut.Markup, Does.Contain("/music/rock"),
            "the location itself is listed");
    }

    [Test]
    public void LibraryPage_KeepsManagedSystemFoldersOutOfTheMusicFolderList()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.ScanLocations.RemoveRange(db.ScanLocations);
            db.Playlists.AddRange(
                new PlaylistEntity
                {
                    Id = SystemPlaylists.DownloadsId,
                    Name = "Downloads",
                    IsSystemDownloads = true,
                },
                new PlaylistEntity
                {
                    Id = SystemPlaylists.LikedId,
                    Name = "Liked Songs",
                    IsSystemLiked = true,
                });
            db.ScanLocations.AddRange(
                new ScanLocationEntity { Path = "/music/Downloads" },
                new ScanLocationEntity { Path = "/music/Liked Songs" },
                new ScanLocationEntity { Path = "/music/missing" });
            db.SaveChanges();
        }

        var cut = _ctx.Render<Library>();

        cut.WaitForAssertion(() =>
        {
            var folders = cut.Find("[data-section='folders']");
            var user = folders.QuerySelector("[data-group='user']");
            var managed = folders.QuerySelector("[data-group='managed']");
            Assert.That(user, Is.Not.Null);
            Assert.That(managed, Is.Not.Null);
            Assert.Multiple(() =>
            {
                Assert.That(user!.TextContent, Does.Not.Contain("Downloads"),
                    "the managed Downloads folder is not a user music folder");
                Assert.That(user.TextContent, Does.Not.Contain("Liked Songs"),
                    "the managed Liked Songs folder is not a user music folder");
                Assert.That(managed!.TextContent, Does.Contain(Path.Combine("/music", "Downloads")),
                    "the managed group names the Downloads folder");
                Assert.That(managed.TextContent, Does.Contain(Path.Combine("/music", "Liked Songs")),
                    "the managed group names the Liked Songs folder");
                Assert.That(managed.TextContent, Does.Contain("not created yet"),
                    "a managed folder that does not exist has a neutral state");
                Assert.That(managed.QuerySelectorAll("button").Length, Is.Zero,
                    "managed folders carry no edit or remove action");
                var missing = cut.FindAll(".location-card")
                    .Single(row => row.TextContent.Contains("/music/missing"));
                Assert.That(missing.TextContent, Does.Contain("not on disk"),
                    "a genuinely missing user folder keeps its warning");
                Assert.That(cut.Find(".lib-alert").TextContent, Does.Contain("1 music folder"),
                    "the warning counts user folders only, not the two managed folders");
            });
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task LibraryPage_ShowsManagedFolderCounts_WithoutAWarning()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-lib-managed-{Guid.NewGuid():N}");
        var userFolder = Path.Combine(root, "music");
        var downloads = Path.Combine(root, "Downloads");
        var liked = Path.Combine(root, "Liked Songs");
        Directory.CreateDirectory(userFolder);
        Directory.CreateDirectory(downloads);
        Directory.CreateDirectory(liked);
        try
        {
            var settings = _ctx.Services.GetRequiredService<SettingsStore>();
            await settings.SetAsync("music_path", root);
            using (var db = _factory.CreateDbContext())
            {
                db.ScanLocations.RemoveRange(db.ScanLocations);
                db.Playlists.AddRange(
                    new PlaylistEntity
                    {
                        Id = SystemPlaylists.DownloadsId,
                        Name = "Downloads",
                        IsSystemDownloads = true,
                    },
                    new PlaylistEntity
                    {
                        Id = SystemPlaylists.LikedId,
                        Name = "Liked Songs",
                        IsSystemLiked = true,
                    });
                db.ScanLocations.AddRange(
                    new ScanLocationEntity { Path = userFolder },
                    new ScanLocationEntity { Path = downloads },
                    new ScanLocationEntity { Path = liked });
                db.Tracks.Add(new TrackEntity
                {
                    PlaylistEntityId = SystemPlaylists.DownloadsId,
                    MelodyId = "mb-managed-one",
                    Title = "Managed One",
                    CurrentPath = Path.Combine(downloads, "one.mp3"),
                    FileSizeBytes = 2048,
                });
                db.SaveChanges();
            }

            var cut = _ctx.Render<Library>();

            cut.WaitForAssertion(() =>
            {
                var managed = cut.Find("[data-group='managed']");
                var downloadsRow = managed.QuerySelector("[data-managed-folder='Downloads']");
                Assert.That(downloadsRow, Is.Not.Null);
                Assert.Multiple(() =>
                {
                    Assert.That(downloadsRow!.TextContent, Does.Contain("1 file"),
                        "a managed folder that exists shows its file count");
                    Assert.That(downloadsRow.TextContent, Does.Not.Contain("not created yet"));
                    Assert.That(cut.FindAll(".lib-alert"), Is.Empty,
                        "managed folders never raise the missing-folder warning");
                    Assert.That(cut.Find("[data-figure='managed']").TextContent,
                        Does.Contain("2"), "the summary counts both managed folders");
                    Assert.That(cut.Find("[data-figure='folders']").TextContent,
                        Does.Contain("1"), "the music folder count stays user-only");
                });
            }, TimeSpan.FromSeconds(3));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }

    [Test]
    public void LibraryPage_ListsFoldersAndDestinations_ButNoTracks()
    {
        var cut = _ctx.Render<Library>();

        Assert.That(cut.FindAll("section.lib-section"), Has.Count.EqualTo(4),
            "sections for folders, archive destinations, default paths, and library audit");
        Assert.That(cut.Find(".lib-section").TextContent, Does.Contain("/music/rock"),
            "the configured folder is a row in the folders section");
        Assert.That(cut.FindAll("input.search-input"), Is.Empty,
            "track searching stays on the playlist pages");
        Assert.That(cut.FindAll("tr.track-row"), Is.Empty,
            "no track rows are rendered here");
    }

    [Test]
    public void LibraryPage_ExplainsMatchingInTheIntro_NotInAPanel()
    {
        var cut = _ctx.Render<Library>();

        Assert.That(cut.Find(".page-title p").TextContent, Does.Contain("MELODY_ID"),
            "the intro names the tag that drives matching");
        Assert.That(cut.FindAll(".help-tip"), Is.Not.Empty,
            "the long explanation stays one click away");
        Assert.That(cut.Markup, Does.Not.Contain("How matching works"),
            "the page keeps no second copy of the docs");
    }
}
