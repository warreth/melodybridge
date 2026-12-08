using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Pages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// Removing a playlist from the UI: the card grows a remove button, the
/// confirm dialog explains what happens, and the choice about the music
/// files is honoured in the real database.
/// </summary>
[TestFixture]
[Category("UI")]
public class PlaylistDeleteUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _dbPath = null!;
    private string _musicDir = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.Services.AddPluginAuthMonitor();
        _ctx.Services.AddSingleton<IDownloaderRegistry>(new EmptyRegistry());
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-del-{Guid.NewGuid():N}.db");
        _musicDir = Path.Combine(Path.GetTempPath(), $"mb-del-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_musicDir);
        var factory = new TestSqliteFactory(_dbPath);
        using (var db = factory.CreateDbContext())
            db.Database.EnsureCreated();
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(factory);
        _ctx.Services.AddDownloadPages(factory);
        // The page injects both account providers for the import panel.
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(factory,
            NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
        _ctx.Services.AddSingleton(tokenStore);
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider(
            tokenStore, NullLogger<MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>.Instance));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider(
            tokenStore, NullLogger<MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider>.Instance));
    }

    [TearDown]
    public void TearDown()
    {
        _ctx.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { /* best effort */ }
        }
        try { Directory.Delete(_musicDir, true); } catch { /* best effort */ }
    }

    /// <summary>One playlist with one downloaded file that really exists.</summary>
    private string SeedWithFile()
    {
        var file = Path.Combine(_musicDir, "track.mp3");
        File.WriteAllText(file, "not really an mp3");

        using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
        var playlist = new PlaylistEntity
        {
            Id = "pl-del",
            Name = "Doomed Mix",
            SourceUrl = "https://example.com/pl",
            SourcePlatform = Platform.Spotify,
            TrackCount = 1,
        };
        playlist.Tracks.Add(new TrackEntity
        {
            MelodyId = "m-del",
            Title = "The end",
            Artist = "Artist",
            Position = 0,
            DownloadStatus = "downloaded",
            FileSizeBytes = 1000,
            CurrentPath = file,
        });
        db.Playlists.Add(playlist);
        db.SaveChanges();
        return file;
    }

    private IRenderedComponent<Playlists> RenderLoaded()
    {
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Doomed Mix")), TimeSpan.FromSeconds(3));
        return cut;
    }

    [Test]
    public void DeleteDialog_ExposesDialogSemantics()
    {
        SeedWithFile();
        var cut = RenderLoaded();
        cut.Find("button.card-menu-trigger").Click();
        cut.Find("button[title='Remove this playlist']").Click();

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.Find(".delete-modal");
            Assert.Multiple(() =>
            {
                Assert.That(dialog.GetAttribute("role"), Is.EqualTo("dialog"));
                Assert.That(dialog.GetAttribute("aria-modal"), Is.EqualTo("true"));
                var headingId = dialog.GetAttribute("aria-labelledby");
                Assert.That(headingId, Is.Not.Null.And.Not.Empty);
                Assert.That(cut.Find($"#{headingId}").TextContent,
                    Does.Contain("Doomed Mix"));
            });
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void Confirm_PartialFailure_ShowsTheActualPaths()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("the directory permission trick needs a POSIX filesystem");
        var file = SeedWithFile();
        var folder = Path.GetDirectoryName(file)!;
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var cut = RenderLoaded();
            cut.Find("button.card-menu-trigger").Click();
            cut.Find("button[title='Remove this playlist']").Click();
            cut.WaitForAssertion(() =>
                Assert.That(cut.FindAll(".delete-choice input[type='checkbox']"), Has.Count.EqualTo(2)),
                TimeSpan.FromSeconds(3));
            cut.FindAll(".delete-choice input[type='checkbox']")[0].Change(true);
            cut.FindAll("button").Single(b =>
                b.TextContent.Trim() == "Delete playlist and 1 file").Click();

            cut.WaitForAssertion(() =>
            {
                Assert.That(cut.Markup, Does.Contain(file),
                    "the page names the file that stayed behind");
                Assert.That(cut.Markup, Does.Contain("not be deleted"));
                Assert.That(File.Exists(file), Is.True);
            }, TimeSpan.FromSeconds(5));
        }
        finally
        {
            File.SetUnixFileMode(folder,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public void Card_ShowsRemoveButton_OpensDialogWithFileChoice()
    {
        SeedWithFile();
        var cut = RenderLoaded();

        cut.Find("button.card-menu-trigger").Click();
        var remove = cut.FindAll("button[title='Remove this playlist']");
        Assert.That(remove.Count, Is.EqualTo(1), "each playlist card offers removal");
        remove[0].Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Delete 'Doomed Mix'?"),
                "the dialog names the playlist");
            Assert.That(cut.Markup, Does.Contain("Delete downloaded music files"),
                "the file choice is explicit, not a surprise");
            Assert.That(cut.Markup, Does.Contain("Files selected"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Card_DeleteDialog_CountsArchiveCopies_AndStartsBothOff()
    {
        SeedWithFile();
        var archive = Path.Combine(_musicDir, "track.flac");
        File.WriteAllText(archive, "archived bytes");
        using (var db = new TestSqliteFactory(_dbPath).CreateDbContext())
        {
            var track = db.Tracks.Single(t => t.MelodyId == "m-del");
            track.ArchivePath = archive;
            db.SaveChanges();
        }

        var cut = RenderLoaded();
        cut.Find("button.card-menu-trigger").Click();
        cut.Find("button[title='Remove this playlist']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Delete archive copies"),
                "archive copies have their own toggle");
            Assert.That(cut.Markup, Does.Contain("Remove playlist only"),
                "both file choices start off");
            var toggles = cut.FindAll(".delete-choice input[type='checkbox']");
            Assert.That(toggles, Has.Count.EqualTo(2));
            Assert.That(toggles.All(toggle => !toggle.HasAttribute("checked")), Is.True);
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void DeleteDialog_ConfirmLabel_ChangesWithTheToggles()
    {
        SeedWithFile();
        using (var db = new TestSqliteFactory(_dbPath).CreateDbContext())
        {
            db.Tracks.Single().ArchivePath = Path.Combine(_musicDir, "track.flac");
            File.WriteAllText(Path.Combine(_musicDir, "track.flac"), "archive");
            db.SaveChanges();
        }
        var cut = RenderLoaded();
        cut.Find("button.card-menu-trigger").Click();
        cut.Find("button[title='Remove this playlist']").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Remove playlist only")), TimeSpan.FromSeconds(3));

        var toggles = cut.FindAll(".delete-choice input[type='checkbox']");
        toggles[0].Change(true);
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Delete playlist and 1 file")));
        toggles[0].Change(false);
        toggles[1].Change(true);
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Delete playlist and 1 archive file")));
        toggles[0].Change(true);
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Delete playlist and 2 files")));
    }

    [Test]
    public void DeleteDialog_Copy_NamesWhatStays()
    {
        SeedWithFile();
        using (var db = new TestSqliteFactory(_dbPath).CreateDbContext())
        {
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "job-1", Name = "Living room", SourceId = "pl-del",
                OutputTarget = "M3uFile",
            });
            db.SaveChanges();
        }
        var cut = RenderLoaded();
        cut.Find("button.card-menu-trigger").Click();
        cut.Find("button[title='Remove this playlist']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("What leaves MelodyBridge"));
            Assert.That(cut.Markup, Does.Contain("What is kept"));
            Assert.That(cut.Markup, Does.Contain("The shared archive folder stays."));
            Assert.That(cut.Markup, Does.Contain("Files you leave behind are not deleted."));
            Assert.That(cut.Markup, Does.Contain("The Jellyfin playlist is not deleted"));
            Assert.That(cut.Markup, Does.Contain("One sync job points at this playlist"));
            Assert.That(cut.Markup, Does.Contain("Open sync jobs"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Cancel_KeepsPlaylistAndFile()
    {
        var file = SeedWithFile();
        var cut = RenderLoaded();

        cut.Find("button.card-menu-trigger").Click();
        cut.Find("button[title='Remove this playlist']").Click();
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel").Click();

        using (var db = new TestSqliteFactory(_dbPath).CreateDbContext())
        {
            Assert.That(db.Playlists.Count(), Is.EqualTo(1), "cancel keeps the playlist row");
            Assert.That(db.Tracks.Count(), Is.EqualTo(1), "cancel keeps the track row");
        }
        Assert.That(File.Exists(file), Is.True, "cancel keeps the file");
    }

    [Test]
    public void Confirm_WithoutFiles_RemovesRow_KeepsFile()
    {
        var file = SeedWithFile();
        var cut = RenderLoaded();

        cut.Find("button.card-menu-trigger").Click();
        cut.Find("button[title='Remove this playlist']").Click();
        cut.WaitForAssertion(() =>
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Remove playlist only").Click(),
            TimeSpan.FromSeconds(3));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("The music files stay on disk")),
            TimeSpan.FromSeconds(3));
        using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
        Assert.That(db.Playlists.Count(), Is.EqualTo(0), "the playlist row is gone");
        Assert.That(db.Tracks.Count(), Is.EqualTo(0), "the track rows go with it");
        Assert.That(File.Exists(file), Is.True, "the music file itself survives");
    }

    [Test]
    public void Confirm_WithFiles_RemovesRowAndFile()
    {
        var file = SeedWithFile();
        var cut = RenderLoaded();

        cut.Find("button.card-menu-trigger").Click();
        cut.Find("button[title='Remove this playlist']").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".delete-choice input[type='checkbox']"), Has.Count.EqualTo(2)),
            TimeSpan.FromSeconds(3));
        cut.FindAll(".delete-choice input[type='checkbox']")[0].Change(true);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Delete playlist and 1 file").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(File.Exists(file), Is.False, "the file goes with the playlist");
            using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
            Assert.That(db.Playlists.Count(), Is.EqualTo(0), "and the row is gone too");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void BulkRemove_DeletesTheSelectedPlaylists_AndKeepsTheFiles()
    {
        var file = SeedWithFile();
        using (var db = new TestSqliteFactory(_dbPath).CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-del-2",
                Name = "Second Mix",
                SourceUrl = "https://example.com/second",
                TrackCount = 0,
            });
            db.SaveChanges();
        }

        var cut = RenderLoaded();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".playlist-card"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(3));

        cut.FindAll(".list-toolbar button").Single(b => b.TextContent.Contains("Select")).Click();
        cut.FindAll(".playlist-card a.playlist-cover")[0].Click();
        cut.FindAll(".playlist-card a.playlist-cover")[1].Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Find(".selection-all").TextContent, Does.Contain("2 selected")),
            TimeSpan.FromSeconds(3));

        cut.FindAll(".selection-actions button").Single(b => b.TextContent.Contains("Remove")).Click();
        Assert.That(cut.Markup, Does.Contain("Remove 2 playlists?"),
            "the bulk dialog asks before deleting several at once");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Remove 2 playlists").Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
            Assert.That(db.Playlists.Count(), Is.EqualTo(0), "both selected playlists are gone");
        }, TimeSpan.FromSeconds(3));
        Assert.That(File.Exists(file), Is.True,
            "a bulk remove never deletes music files; that stays a per-playlist choice");
    }

    [Test]
    public void Details_RemoveDownloadedTrack_AsksTheThreeChoices_AndDefaultKeepsTheFile()
    {
        var file = SeedWithFile();
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-del"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("The end")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Remove").Click();

        Assert.That(cut.Markup, Does.Contain("Choose what happens to the track and its downloaded file"),
            "the dialog explains the choice");
        Assert.That(cut.Markup, Does.Contain("Remove from the playlist"));
        Assert.That(cut.Markup, Does.Contain("Delete the file, keep the track"));
        Assert.That(cut.Markup, Does.Contain("Delete the file and remove the track"));

        // Confirm without touching the radios: the safe default keeps the file.
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Remove from playlist").Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
            Assert.That(db.Tracks.Count(), Is.EqualTo(0), "the track row is gone");
        }, TimeSpan.FromSeconds(3));
        Assert.That(File.Exists(file), Is.True, "the default choice keeps the music file");
    }

    [Test]
    public void Details_DeleteTheFileButKeepTheTrack_ResetsItToPending()
    {
        var file = SeedWithFile();
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-del"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("The end")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Remove").Click();
        // Radio 1 is "Delete the file, keep the track".
        cut.FindAll(".confirm-modal input[type='radio']")[1].Change(true);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Delete the file").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(File.Exists(file), Is.False, "the file goes");
            using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
            var track = db.Tracks.AsNoTracking().Single();
            Assert.That(track.DownloadStatus, Is.EqualTo("pending"),
                "the track stays in the playlist so it can be downloaded again");
            Assert.That(track.CurrentPath, Is.Null);
            Assert.That(track.ArchivePath, Is.Null);
        }, TimeSpan.FromSeconds(3));
        Assert.That(cut.Markup, Does.Contain("The end"),
            "the row is still in the table");
    }

    [Test]
    public void Details_RemoveDownloadedTrack_DeleteChoice_RemovesTheFile()
    {
        var file = SeedWithFile();
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-del"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("The end")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Remove").Click();
        // Radio 2 is "Delete the file and remove the track".
        cut.FindAll(".confirm-modal input[type='radio']")[2].Change(true);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Delete file and track").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(File.Exists(file), Is.False, "the delete choice removes the file");
            using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
            Assert.That(db.Tracks.Count(), Is.EqualTo(0));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Details_RemoveTrackWithoutFile_RemovesImmediately_NoDialog()
    {
        SeedWithFile();
        using (var db = new TestSqliteFactory(_dbPath).CreateDbContext())
        {
            var track = db.Tracks.Single(t => t.MelodyId == "m-del");
            track.DownloadStatus = "pending";
            track.CurrentPath = null;
            db.SaveChanges();
        }

        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-del"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("The end")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Remove").Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
            Assert.That(db.Tracks.Count(), Is.EqualTo(0), "the row is gone without a dialog");
        }, TimeSpan.FromSeconds(3));
        Assert.That(cut.Markup, Does.Not.Contain("The track leaves this playlist"));
    }

    [Test]
    public void Details_DeleteButton_NavigatesBackToOverview()
    {
        SeedWithFile();
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-del"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("The end")), TimeSpan.FromSeconds(3));

        cut.FindAll(".playlist-danger-zone button")
            .Single(b => b.TextContent.Contains("Remove playlist")).Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Delete 'Doomed Mix'?")),
            TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Remove playlist only").Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
            Assert.That(db.Playlists.Count(), Is.EqualTo(0), "deleted from the details page");
        }, TimeSpan.FromSeconds(3));
        // bunit's NavigationManager: assert the URI moved to the overview.
        Assert.That(_ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri,
            Does.EndWith("/playlists"),
            "deleting from the details page lands back on the overview");
    }

    private sealed class TestSqliteFactory(string dbPath) : IDbContextFactory<MelodyBridgeDbContext>
    {
        public MelodyBridgeDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False")
                .Options;
            return new MelodyBridgeDbContext(options);
        }

        public Task<MelodyBridgeDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(CreateDbContext());
    }
}
