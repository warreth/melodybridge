using AngleSharp.Dom;
using Bunit;
using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Pages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Server.UiTests;

[TestFixture]
[Category("UI")]
public class PlaylistsPageTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _dbPath = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-ui-{Guid.NewGuid():N}.db");
        var factory = new SqliteFactory(_dbPath);
        using (var db = factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(factory);
        _ctx.Services.AddDownloadPages(factory);
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(factory, Microsoft.Extensions.Logging.Abstractions.NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
        _ctx.Services.AddSingleton(tokenStore);
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider(
            tokenStore, Microsoft.Extensions.Logging.Abstractions.NullLogger<
                MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>.Instance));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider(
            tokenStore, Microsoft.Extensions.Logging.Abstractions.NullLogger<
                MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider>.Instance));
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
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
    public void Playlists_EmptyDb_ShowsEmptyState()
    {
        var cut = _ctx.Render<Playlists>();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("No playlists yet")), TimeSpan.FromSeconds(3));
        Assert.That(cut.Markup, Does.Contain("Add playlist"));
    }

    [Test]
    public void Playlists_WithSavedPlaylist_ShowsCardWithMetadata()
    {
        SeedOnePlaylist("Test Mix", 12, Platform.Spotify);

        var cut = _ctx.Render<Playlists>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Test Mix"));
            Assert.That(cut.Markup, Does.Contain("12 tracks"));
            Assert.That(cut.Markup, Does.Contain("Spotify"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void AddPlaylist_ShowsTheNewSourceHints()
    {
        var cut = _ctx.Render<Playlists>();
        cut.FindAll("button").First(b => b.TextContent.Contains("Add playlist")).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("source-chip"));
            Assert.That(cut.Markup, Does.Contain("Source examples"));
            Assert.That(cut.Markup, Does.Contain("Tidal"));
            Assert.That(cut.Markup, Does.Contain("Qobuz"));
        }, TimeSpan.FromSeconds(3));

        cut.FindAll(".source-chip").Single(b => b.TextContent.Contains("Tidal")).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Find("input[placeholder*='tidal.com/browse/playlist']"), Is.Not.Null);
            Assert.That(cut.FindAll(".source-chip.active"), Has.Count.EqualTo(1));
        }, TimeSpan.FromSeconds(3));

        cut.Find("input[placeholder*='tidal.com/browse/playlist']")
            .Input("https://tidal.com/browse/playlist/5b648240-d0de-43d1-a09a-01f84ee1383e");
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".source-chip.active"), Is.Empty,
                "the chip describes an example, not the URL in the field"),
            TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_AppleCard_ShowsTheDisplayName()
    {
        SeedOnePlaylist("Apple Mix", 4, Platform.AppleMusic);

        var cut = _ctx.Render<Playlists>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Apple Mix"));
            Assert.That(cut.Markup, Does.Contain("Apple Music"));
            Assert.That(cut.Markup, Does.Not.Contain("AppleMusic"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_WithSavedPlaylist_RowLinksToDetails()
    {
        SeedOnePlaylist("Another Mix", 3, Platform.Spotify);

        var cut = _ctx.Render<Playlists>();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Another Mix")), TimeSpan.FromSeconds(3));
        var row = cut.Find(".entity-row");
        Assert.That(row.TagName, Is.EqualTo("DIV"),
            "the row is a plain div now");
        var links = row.QuerySelectorAll("a").Select(a => a.GetAttribute("href")).ToList();
        Assert.That(links, Has.All.Contains("playlists/"),
            "the row links to the playlist page");
        Assert.That(links.Count, Is.EqualTo(1),
            "only the row itself is clickable, the menu stays a button");
    }

    [Test]
    public void Playlists_CoverWithMosaicUrl_RendersSquareImgInCoverLink()
    {
        SeedOnePlaylist("Mosaic Mix", 9, Platform.Spotify, coverUrl: "https://mosaic.scdn.co/640/abc", owner: "Warre");

        var cut = _ctx.Render<Playlists>();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Mosaic Mix")), TimeSpan.FromSeconds(3));
        var cover = cut.Find(".entity-row a.entity-row-link");
        var img = cover.QuerySelector("img");
        Assert.That(img, Is.Not.Null,
            "a playlist with a cover url shows the image");
        Assert.That(img!.GetAttribute("src"), Does.StartWith("/api/playlists/"),
            "the card uses the app cover endpoint, never the source URL");
        Assert.That(img.GetAttribute("src"), Does.Contain("/cover?v="),
            "the version busts the cache when the cover changes");
        Assert.That(img.GetAttribute("alt"), Is.EqualTo("Mosaic Mix"),
            "the image names the playlist for screen readers");
        Assert.That(cover.QuerySelector(".playlist-verdict")!.TextContent.Trim(), Is.EqualTo("0/9"),
            "a playlist with no downloads shows a zero fraction in its summary");
    }

    [Test]
    public void Playlists_TrackCountAndOwner_RenderInTheRowSubline()
    {
        SeedOnePlaylist("Badge Mix", 89, Platform.Spotify, owner: "Warre");

        var cut = _ctx.Render<Playlists>();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Badge Mix")), TimeSpan.FromSeconds(3));
        var subline = cut.Find(".entity-row .entity-row-main small");
        Assert.That(subline.TextContent, Does.Contain("89 tracks"),
            "the row subline carries the track count");
        Assert.That(subline.TextContent, Does.Contain("by Warre"),
            "the row subline carries the owner");
        Assert.That(subline.QuerySelectorAll("span").Select(s => s.TextContent.Trim()),
            Has.Member("by Warre").And.Member("· 89 tracks"),
            "the owner and the count stay separate spans so CSS can keep them apart");
    }

    [Test]
    public void Playlists_RowMenu_SitsBesideTheRowLink()
    {
        SeedOnePlaylist("Menu Mix", 5, Platform.Spotify);

        var cut = _ctx.Render<Playlists>();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Menu Mix")), TimeSpan.FromSeconds(3));
        var row = cut.Find(".entity-row");
        Assert.That(row.QuerySelector("a.entity-row-link")!.GetAttribute("href"), Does.Contain("playlists/"),
            "the row link carries the name, cover and verdict");
        Assert.That(row.QuerySelector("button.card-menu-trigger"), Is.Not.Null,
            "the (...) action menu lives at the end of the row");
    }

    [Test]
    public void Playlists_ImportModal_OpensOnAccounts_WithTheFilesTabNextToIt()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.ghost").Click();

        Assert.That(cut.Markup, Does.Contain("Import your music"));
        Assert.That(cut.FindAll("button[data-tab]").Select(b => b.TextContent.Trim()),
            Is.EqualTo(new[] { "Accounts", "Files" }),
            "the modal splits accounts from files instead of stacking everything");
        // No account is connected in the test context, so the account
        // route shows its connect hint instead of its import buttons.
        Assert.That(cut.Markup, Does.Contain("Connect in Settings"), "account route");

        cut.Find("button[data-tab='files']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Exportify CSV"), "file route 1");
            Assert.That(cut.Markup, Does.Contain("Spotify data export"), "file route 2");
        });
    }

    [Test]
    public void Playlists_ImportModal_ExplainsPremiumRequirement()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.ghost").Click();

        Assert.That(cut.Markup, Does.Contain("Spotify Premium"),
            "the account route must say it needs Premium");
        Assert.That(cut.Markup, Does.Contain("are unofficial"),
            "the unofficial routes must say they can break");

        cut.Find("button[data-tab='files']").Click();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("exportify.net"),
            "the recommended tool must be linked"));
    }

    [Test]
    public void Playlists_ImportModal_FileRoutesAcceptZips()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.ghost").Click();
        cut.Find("button[data-tab='files']").Click();

        cut.WaitForAssertion(() =>
        {
            var accepts = cut.FindAll("input[type=file]")
                .Select(i => i.GetAttribute("accept") ?? string.Empty)
                .ToList();
            Assert.That(accepts, Has.Count.EqualTo(2));
            Assert.That(accepts.All(a => a.Contains(".zip", StringComparison.Ordinal)), Is.True,
                "both file routes take the archive the exporters deliver");
            Assert.That(cut.Markup, Does.Contain("archives are read entry by entry"));
        });
    }

    [Test]
    public void Playlists_ImportModal_TakeoutRow_SaysManual_AndNamesTheFile()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.ghost").Click();
        cut.Find("button[data-tab='files']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("manual"),
                "the Spotify data export must be labelled as manual");
            Assert.That(cut.Markup, Does.Contain("YourLibrary.json"),
                "must name the file the user should upload");
        });
    }

    [Test]
    public void Playlists_ImportModal_RecommendsExportifyForFreeUsers()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.ghost").Click();
        cut.Find("button[data-tab='files']").Click();

        cut.WaitForAssertion(() =>
        {
            var recommended = cut.FindAll("span.pill.ok")
                .Any(p => p.TextContent.Trim() == "recommended");
            Assert.That(recommended, Is.True,
                "the Exportify row carries the recommended pill");
        });
    }

    [Test]
    public void Playlists_AddForm_ScheduleOptions_MatchTheSyncJobWordedSelect()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.primary").Click();

        // Same six options the Library schedule picker and the sync job
        // wizard offer: a named select, not a bare checkbox.
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Auto-sync schedule"));
            foreach (var option in new[] { "Manual", "Hourly", "Daily", "Weekly", "Monthly", "Cron" })
                Assert.That(cut.Markup, Does.Contain($">{option}</option>"),
                    $"the schedule select offers {option}");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_AddForm_InvalidCron_BlocksSavingAndSaysWhy()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.primary").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Auto-sync schedule")), TimeSpan.FromSeconds(3));

        cut.Find("input[placeholder^='https://open.spotify.com']")
            .Input("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M");
        var schedule = cut.FindAll("select")
            .Single(s => s.QuerySelectorAll("option").Any(o => o.TextContent == "Cron"));
        schedule.Change("Cron");
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("input[placeholder='30 4 * * *']"), Has.Count.EqualTo(1)),
            TimeSpan.FromSeconds(3));
        cut.Find("input[placeholder='30 4 * * *']").Input("not a cron");

        cut.WaitForAssertion(() =>
        {
            var save = cut.FindAll(".wizard-footer button")
                .Single(b => b.TextContent.Contains("Fetch & save"));
            Assert.That(save.HasAttribute("disabled"), Is.True,
                "invalid cron text blocks the create form instead of saving the previous schedule");
            Assert.That(cut.Markup, Does.Contain("Enter a valid five-field cron expression"),
                "the form says why saving is blocked");
        }, TimeSpan.FromSeconds(3));

        // bUnit dispatches the click even though the button is disabled, so
        // this reaches Add() with a valid URL and proves the guard itself.
        cut.FindAll(".wizard-footer button")
            .Single(b => b.TextContent.Contains("Fetch & save")).Click();
        cut.WaitForAssertion(() =>
        {
            var error = cut.FindAll(".wizard-footer .wizard-error");
            Assert.That(error, Has.Count.EqualTo(1),
                "a save attempt with an invalid schedule reports the guard");
            Assert.That(error[0].TextContent, Does.Contain("valid five-field cron expression"),
                "the guard names the schedule problem");
        }, TimeSpan.FromSeconds(3));

        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
            Assert.That(db.Playlists.Count(), Is.Zero,
                "nothing was saved with a stale schedule even when Add() is reached");

        cut.Find("input[placeholder='30 4 * * *']").Input("5 4 * * *");
        cut.WaitForAssertion(() =>
        {
            var save = cut.FindAll(".wizard-footer button")
                .Single(b => b.TextContent.Contains("Fetch & save"));
            Assert.That(save.HasAttribute("disabled"), Is.False,
                "a valid expression enables the create form again");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_AddForm_OffersStrictQuality_OnByDefault()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.primary").Click();

        // No filter has no bitrate gate, so the strict controls only appear
        // once a quality choice is selected. Presets allow fallback by default;
        // explicit container filters default to strict.
        var qualitySelect = cut.FindAll("select").First(s => s.TextContent.Contains("No filter"));
        var advancedValue = qualitySelect.QuerySelectorAll("option")
            .First(o => o.TextContent.Contains("Advanced filters"))
            .GetAttribute("value")!;
        qualitySelect.Change(advancedValue);
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".advanced-quality select"), Is.Not.Empty),
            TimeSpan.FromSeconds(3));
        cut.Find(".advanced-quality select").Change("mp3");
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Fail instead of stepping down if exact quality is unavailable"),
                "the wizard lets the selected quality be strict");
            Assert.That(cut.Markup, Does.Contain("only the exact quality above is accepted"),
                "the question mark explains what strict means");
            Assert.That(cut.Markup, Does.Not.Contain("Allow container changes while stepping down"),
                "the container choice appears only when strict is off");
        }, TimeSpan.FromSeconds(3));

        var toggle = cut.FindAll("input[type=checkbox]")
            .First(i => i.ParentElement!.TextContent.Contains("Fail instead of stepping down if exact quality is unavailable"));
        Assert.That(toggle.HasAttribute("checked"), Is.True,
            "strict is the default for an explicit container filter");

        toggle.Change(false);
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Allow container changes while stepping down"),
                "turning strict off reveals the container-change choice"),
            TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_Row_ShowsSizeOnDiskAndSyncDate()
    {
        SeedOnePlaylist("Sized Mix", 2, Platform.Spotify);

        // Give the two tracks real disk facts: one finished file.
        var factory = new SqliteFactory(_dbPath);
        using (var db = factory.CreateDbContext())
        {
            var tracks = db.Tracks.ToList();
            tracks[0].DownloadStatus = "downloaded";
            tracks[0].FileSizeBytes = 5 * 1024 * 1024;
            db.SaveChanges();
        }

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("5 MB on disk"),
                "the row adds up the finished files and shows the size");
            Assert.That(cut.Find(".entity-row-meta").TextContent, Does.Contain("Never"),
                "the row meta states when the playlist last synced (never, here)");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_ImportModal_IsWideEnoughForThePlaylistsTable()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.ghost").Click();

        Assert.That(cut.Find(".wizard-modal").ClassList, Does.Contain("wide"),
            "the import modal carries the table, so it gets the wide variant");
    }

    [Test]
    public void Playlists_PublishWizard_CreatesOneNamedJobPerTickedPlaylist()
    {
        SeedOnePlaylist("Jazz Classics", 3, Platform.Spotify);
        SeedProfile("Home Jellyfin");

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Jazz Classics")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(b => b.TextContent.Contains("Publish")).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Send playlists to your servers"));
            Assert.That(cut.Markup, Does.Contain("Open a job afterwards"),
                "the dialog says where the full options live");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll(".publish-option").Single(o => o.TextContent.Contains("Jazz Classics"))
            .QuerySelector("input")!.Change(true);
        cut.FindAll(".publish-option").Single(o => o.TextContent.Contains("Home Jellyfin"))
            .QuerySelector("input")!.Change(true);
        cut.FindAll("button").Single(b => b.TextContent.Contains("Create 1 sync job")).Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new SqliteFactory(_dbPath).CreateDbContext();
            var job = db.SyncJobs.Single();
            Assert.That(job.Name, Is.EqualTo("Jazz Classics"),
                "the job takes the playlist name");
            Assert.That(job.Schedule, Is.EqualTo("Manual"),
                "the quick path never guesses a schedule");
            var targets = MelodyBridge.Infrastructure.Services.SyncJobMapping.TargetsOf(job);
            Assert.That(targets.Select(t => t.Kind),
                Is.EqualTo(new[] { OutputTargetType.JellyfinApi }));
        }, TimeSpan.FromSeconds(5));

        Assert.That(cut.Markup, Does.Contain("Created the sync job 'Jazz Classics'"));
        Assert.That(cut.Markup, Does.Contain("Open Sync jobs"),
            "the result points at the full sync jobs page");
    }

    [Test]
    public async Task Playlists_PublishWizard_UsesTheSelectedRuleProfile()
    {
        SeedOnePlaylist("Jazz Classics", 3, Platform.Spotify);
        SeedProfile("Home Jellyfin");
        var rules = new MelodyBridge.Infrastructure.Services.SyncRuleProfileStore(
            new SqliteFactory(_dbPath));
        await rules.SaveAsync(new MelodyBridge.Core.SyncRuleProfile
        {
            Id = "rules-1",
            Name = "Living room",
            M3uOutputFolder = "/srv/playlists",
            M3uFileNamePattern = "{playlist}.m3u8",
            M3uCrlf = true,
            M3uBom = true,
        });

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Jazz Classics")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(b => b.TextContent.Contains("Publish")).Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".publish-option"), Is.Not.Empty), TimeSpan.FromSeconds(3));

        cut.FindAll(".publish-option")
            .Single(o => o.TextContent.Contains("Jazz Classics"))
            .QuerySelector("input")!.Change(true);
        cut.FindAll(".publish-option")
            .Single(o => o.TextContent.Contains("Living room"))
            .QuerySelector("input")!.Change(true);

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Living room"));
            Assert.That(cut.Markup, Does.Contain("/srv/playlists"),
                "the M3U profile row names its folder");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(b => b.TextContent.Contains("Create 1 sync job")).Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new SqliteFactory(_dbPath).CreateDbContext();
            var job = db.SyncJobs.Single();
            Assert.That(job.RuleProfileId, Is.EqualTo("rules-1"),
                "the created job follows the chosen profile");
            var file = MelodyBridge.Infrastructure.Services.SyncJobMapping
                .TargetsOf(job).Single(t => t.Kind == OutputTargetType.M3uFile);
            Assert.That(file.RuleProfileId, Is.EqualTo("rules-1"));
            Assert.That(file.M3uPath,
                Is.EqualTo(Path.Combine("/srv/playlists", "Jazz Classics.m3u8")),
                "the profile's folder and pattern name the file");
        }, TimeSpan.FromSeconds(5));

        Assert.That(cut.Markup, Does.Contain("M3U files from 'Living room'"));
    }

    [Test]
    public void Playlists_PublishWizard_HidesPlaylistsThatAlreadyHaveAJob()
    {
        SeedOnePlaylist("Already Published", 1, Platform.Spotify);
        SeedOnePlaylist("Fresh Mix", 1, Platform.Spotify);
        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
        {
            var taken = db.Playlists.Single(p => p.Name == "Already Published");
            db.SyncJobs.Add(new SyncJobEntity { Name = "Already Published", SourceId = taken.Id });
            db.SaveChanges();
        }
        SeedProfile("Home Jellyfin");

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Fresh Mix")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(b => b.TextContent.Contains("Publish")).Click();

        cut.WaitForAssertion(() =>
        {
            var list = cut.FindAll(".publish-list").First().TextContent;
            Assert.That(list, Does.Contain("Fresh Mix"));
            Assert.That(list, Does.Not.Contain("Already Published"),
                "a playlist with a job is never offered a second one");
            Assert.That(cut.Markup, Does.Contain("already has a sync job"),
                "the dialog says why a playlist is missing");
        }, TimeSpan.FromSeconds(3));
    }

    private void SeedProfile(string name)
    {
        using var db = new SqliteFactory(_dbPath).CreateDbContext();
        db.DownloaderSettings.Add(new DownloaderSettingEntity
        {
            Key = "media_server_profiles",
            Value = "[{\"Id\":\"px1\",\"Name\":\"" + name
                + "\",\"BaseUrl\":\"http://jellyfin:8096\",\"ApiKey\":\"key\",\"Kind\":\"Jellyfin\"}]",
        });
        db.SaveChanges();
    }

    private void SeedOnePlaylist(string name, int trackCount, Platform platform,
        string? coverUrl = null, string? owner = null)
    {
        var factory = new SqliteFactory(_dbPath);
        using var db = factory.CreateDbContext();
        db.Database.EnsureCreated();
        var playlist = new PlaylistEntity
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            SourcePlatform = platform,
            TrackCount = trackCount,
            LastSyncStatus = SyncStatus.Completed,
            CoverImageUrl = coverUrl,
            CoverImagePath = coverUrl is null ? null : "/tmp/test-cover.jpg",
            CoverUpdatedAt = coverUrl is null ? null : DateTime.UtcNow,
            Owner = owner,
        };
        for (var i = 0; i < trackCount; i++)
        {
            playlist.Tracks.Add(new TrackEntity
            {
                MelodyId = $"mb-{i}",
                Title = $"Track {i}",
                Artist = "Artist",
                Position = i,
                DownloadStatus = "pending",
            });
        }
        db.Playlists.Add(playlist);
        db.SaveChanges();
    }

    private sealed class StubSpotifyAccountProvider : MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider
    {
        private readonly IReadOnlyList<UserPlaylist> _playlists;

        public StubSpotifyAccountProvider(
            MelodyBridge.Infrastructure.Accounts.AccountTokenStore tokens,
            IReadOnlyList<UserPlaylist> playlists)
            : base(tokens, NullLogger<MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>.Instance)
        {
            _playlists = playlists;
        }

        public override Task<bool> IsConnectedAsync(CancellationToken ct = default)
            => Task.FromResult(true);

        public override Task<IReadOnlyList<UserPlaylist>> GetUserPlaylistsAsync(CancellationToken ct = default)
            => Task.FromResult(_playlists);
    }

    private sealed class StubSourceProvider : ISourceProvider
    {
        public string Name => "Stub";
        public Platform Platform => Platform.Spotify;

        public bool CanHandle(string sourceIdentifier)
            => sourceIdentifier.StartsWith("https://open.spotify.com/playlist/", StringComparison.Ordinal);

        public Task<Playlist> GetPlaylistAsync(string sourceIdentifier)
        {
            if (sourceIdentifier.EndsWith("/bad", StringComparison.Ordinal)
                || sourceIdentifier.EndsWith("/bad-one", StringComparison.Ordinal)
                || sourceIdentifier.EndsWith("/bad-two", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("source unavailable");
            }
            if (!sourceIdentifier.EndsWith("/good", StringComparison.Ordinal))
                throw new InvalidOperationException($"unexpected source url: {sourceIdentifier}");

            return Task.FromResult(new Playlist
            {
                Id = "good",
                Name = "Good Mix",
                Tracks = new List<Track>
                {
                    new()
                    {
                        Title = "One",
                        Artist = "Artist",
                        SongID = new SongID(Platform.Spotify, "good-1"),
                        PlatformSongID = new SongID(Platform.Spotify, "good-1"),
                    },
                },
            });
        }
    }

    private sealed class SqliteFactory(string dbPath) : IDbContextFactory<MelodyBridgeDbContext>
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

    private sealed class EmptyRegistry : IDownloaderRegistry
    {
        public IReadOnlyList<IDownloader> GetAll() => Array.Empty<IDownloader>();
        public IDownloader? Get(string id) => null;
        public IReadOnlyList<IDownloader> GetEnabled() => Array.Empty<IDownloader>();
        public Task SetEnabledAsync(string id, bool enabled) => Task.CompletedTask;
        public bool IsEnabled(string id) => false;
        public Task<int> GetPriorityAsync(string id, CancellationToken ct = default) => Task.FromResult(0);
        public Task SetPriorityAsync(string id, int priority, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOrderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default) => Task.CompletedTask;
    public Task<string> GetConfigAsync(string id, string key, CancellationToken ct = default) => Task.FromResult("");
    public Task SetConfigAsync(string id, string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }
    [Test]
    public void Playlists_RendersRowsOnly_WithoutCardsViewSwitchOrCardSize()
    {
        SeedOnePlaylist("Test Mix", 12, Platform.Spotify);
        var cut = _ctx.Render<Playlists>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(1),
                "every playlist is one compact row");
            Assert.That(cut.FindAll(".playlist-card"), Is.Empty);
            Assert.That(cut.FindAll(".view-chip"), Is.Empty,
                "the cards/rows switch is gone");
            Assert.That(cut.FindAll("select[aria-label='Playlist card size']"), Is.Empty,
                "the card size picker is gone");
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Playlists_RowVerdict_ShowsQuietFractionAndFailedCount()
    {
        SeedOnePlaylist("Complete Mix", 2, Platform.Spotify);
        SeedOnePlaylist("Partial Mix", 3, Platform.Spotify);
        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
        {
            var completeId = db.Playlists.Single(p => p.Name == "Complete Mix").Id;
            var partialId = db.Playlists.Single(p => p.Name == "Partial Mix").Id;
            foreach (var track in db.Tracks.Where(t => t.PlaylistEntityId == completeId))
            {
                track.DownloadStatus = "downloaded";
                track.FileSizeBytes = 1_000_000;
            }
            var partial = db.Tracks.Where(t => t.PlaylistEntityId == partialId).ToList();
            partial[0].DownloadStatus = "downloaded";
            partial[0].FileSizeBytes = 2_000_000;
            partial[1].DownloadStatus = "failed";
            db.SaveChanges();
        }

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(5));

        var complete = cut.FindAll(".entity-row")
            .Single(r => r.TextContent.Contains("Complete Mix"));
        Assert.That(complete.QuerySelector(".playlist-verdict")!.TextContent.Trim(),
            Is.EqualTo("2/2"), "a finished playlist shows its fraction, nothing louder");
        Assert.That(complete.QuerySelector(".playlist-verdict")!.ClassList,
            Does.Not.Contain("ok").And.Not.Contain("warn").And.Not.Contain("err"),
            "the summary carries no tone class and no color coding of its own");
        Assert.That(complete.QuerySelectorAll(".progress-fill"), Is.Empty,
            "the progress bar under the verdict is gone");

        var partialRow = cut.FindAll(".entity-row")
            .Single(r => r.TextContent.Contains("Partial Mix"));
        Assert.That(partialRow.QuerySelector(".playlist-verdict")!.TextContent.Trim(),
            Is.EqualTo("1/3 · 1 failed"),
            "the fraction plus the spelled-out failed count is the whole summary");
        Assert.That(partialRow.QuerySelector(".verdict-failed")!.TextContent,
            Does.Contain("1 failed"),
            "the failed count is its own span, the one colored part of the summary");
        Assert.That(partialRow.QuerySelectorAll(".progress-fill"), Is.Empty,
            "no progress bar on a partial row either");
        Assert.That(partialRow.QuerySelector(".entity-row-meta")!.TextContent,
            Does.Contain("on disk"), "the meta line carries the size on disk");
    }

    [Test]
    public void Playlists_SortByName_ReordersCards_AndPersists()
    {
        SeedOnePlaylist("Zulu Mix", 2, Platform.Spotify);
        SeedOnePlaylist("Alpha Mix", 5, Platform.Spotify);
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(5));

        cut.Find(".sort-control select").Change("name");

        cut.WaitForAssertion(() =>
        {
            var names = cut.FindAll(".entity-row .entity-row-main strong").Select(h => h.TextContent.Trim()).ToList();
            Assert.That(names, Is.EqualTo(new[] { "Alpha Mix", "Zulu Mix" }),
                "the name order wins over the stored recency order");
        }, TimeSpan.FromSeconds(3));

        using var db = new SqliteFactory(_dbPath).CreateDbContext();
        Assert.That(db.DownloaderSettings.Any(s => s.Key == "playlists_sort" && s.Value == "name"),
            Is.True, "the chosen sort sticks for the next visit");
    }

    [Test]
    public void Playlists_CardMenu_OffersEverydayActions()
    {
        SeedOnePlaylist("Menu Mix", 4, Platform.Spotify);
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Menu Mix")), TimeSpan.FromSeconds(3));

        cut.Find("button.card-menu-trigger").Click();

        var labels = cut.FindAll(".card-menu-items button")
            .Select(b => b.TextContent.Trim()).ToList();
        Assert.That(labels, Is.EqualTo(new[]
        {
            "Pin to top", "Refresh", "Download missing", "Export CSV", "Remove",
        }), "the menu carries the pin and the everyday actions, not only removal");
    }

    [Test]
    public void Playlists_CardMenuRemove_KeepsFocusInTheDialogAndHandsBackTheTrigger()
    {
        SeedOnePlaylist("Menu Mix", 4, Platform.Spotify);
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Menu Mix")), TimeSpan.FromSeconds(3));

        cut.Find("button.card-menu-trigger").Click();
        cut.Find("button[title='Remove this playlist']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Delete 'Menu Mix'?"),
                "the Remove item opens the delete dialog");
            _ctx.JSInterop.VerifyFocusAsyncInvoke(1,
                "only the dialog focuses while it is open; the covered menu trigger must not take focus back");
            Assert.That(_ctx.JSInterop.Invocations["melody.rememberModalTrigger"].Count,
                Is.EqualTo(1),
                "the menu hands its trigger to the modal close path");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_CardMenuPlainAction_StillReturnsFocusToTheTrigger()
    {
        SeedOnePlaylist("Menu Mix", 4, Platform.Spotify);
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Menu Mix")), TimeSpan.FromSeconds(3));

        cut.Find("button.card-menu-trigger").Click();
        cut.FindAll(".card-menu-items button")
            .Single(b => b.TextContent.Contains("Pin to top")).Click();

        cut.WaitForAssertion(() =>
        {
            _ctx.JSInterop.VerifyFocusAsyncInvoke(1,
                "a plain menu action returns focus to the trigger");
            Assert.That(_ctx.JSInterop.Invocations.Identifiers,
                Does.Not.Contain("melody.rememberModalTrigger"),
                "no modal handoff is needed for a plain action");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_SelectMode_ShowsBulkActionsAndSelectsCards()
    {
        SeedOnePlaylist("First Mix", 2, Platform.Spotify);
        SeedOnePlaylist("Second Mix", 3, Platform.Spotify);
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(5));

        cut.FindAll(".list-toolbar button").Single(b => b.TextContent.Contains("Select")).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".selection-bar"), Has.Count.EqualTo(1));
            var labels = cut.FindAll(".selection-actions button")
                .Select(b => b.TextContent.Trim()).ToList();
            Assert.That(labels, Is.EqualTo(new[]
            {
                "Refresh", "Download missing", "Export CSV", "Remove", "Cancel",
            }), "the bulk bar offers the same everyday actions");
            Assert.That(cut.FindAll(".entity-row input.row-select"), Has.Count.EqualTo(2),
                "every row gets a selection checkbox");
            Assert.That(cut.Find(".selection-all input").GetAttribute("aria-label"),
                Is.EqualTo("Select all visible playlists"),
                "the select-all checkbox explains what it does");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll(".entity-row a.entity-row-link").First().Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".entity-row.selected"), Has.Count.EqualTo(1),
                "clicking a cover selects the card instead of navigating");
            Assert.That(cut.FindAll(".entity-row a.entity-row-link").First().GetAttribute("title"),
                Does.StartWith("Deselect ").Or.StartWith("Select "),
                "selection mode says what a click will do");
            Assert.That(cut.Find(".selection-all").TextContent, Does.Contain("1 selected"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_SelectMode_ExportsSeveralPlaylistsAsOneZip()
    {
        SeedOnePlaylist("First Mix", 2, Platform.Spotify);
        SeedOnePlaylist("Second Mix", 3, Platform.Spotify);
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(5));

        cut.FindAll(".list-toolbar button").Single(b => b.TextContent.Contains("Select")).Click();
        cut.FindAll(".entity-row a.entity-row-link")[0].Click();
        cut.FindAll(".entity-row a.entity-row-link")[1].Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Find(".selection-all").TextContent, Does.Contain("2 selected")),
            TimeSpan.FromSeconds(3));

        cut.FindAll(".selection-actions button").Single(b => b.TextContent.Contains("Export CSV")).Click();

        cut.WaitForAssertion(() =>
        {
            var call = _ctx.JSInterop.Invocations["melody.downloadFile"].Single();
            Assert.That(call.Arguments[0], Is.EqualTo("playlists-csv.zip"),
                "a bulk export is one download, not a burst the browser may block");
            Assert.That(call.Arguments[1], Is.EqualTo("application/zip"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_PinAction_MovesThePlaylistToTheTopAndPersists()
    {
        SeedOnePlaylist("Alpha Mix", 2, Platform.Spotify);
        SeedOnePlaylist("Zulu Mix", 3, Platform.Spotify);
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(5));

        var zulu = cut.FindAll(".entity-row").Single(c => c.TextContent.Contains("Zulu Mix"));
        zulu.QuerySelector("button.card-menu-trigger")!.Click();
        cut.FindAll("button").Single(b => b.TextContent.Contains("Pin to top")).Click();

        cut.WaitForAssertion(() =>
        {
            var names = cut.FindAll(".entity-row .entity-row-main strong").Select(h => h.TextContent.Trim()).ToList();
            Assert.That(names.First(), Does.EndWith("Zulu Mix"),
                "a pinned playlist sorts above the chosen order");
            Assert.That(names.First(), Does.Contain("Pinned:"),
                "the row name carries the screen reader pin text");
            Assert.That(cut.FindAll(".entity-row .pin-mark"), Has.Count.EqualTo(1),
                "the row shows why it is on top");
            Assert.That(cut.Markup, Does.Contain("Pinned:"),
                "the pin marker also has text for screen readers");
        }, TimeSpan.FromSeconds(3));

        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
            Assert.That(db.Playlists.Single(p => p.Name == "Zulu Mix").IsPinned, Is.True);

        cut.FindAll(".entity-row").First()
            .QuerySelector("button.card-menu-trigger")!.Click();
        cut.FindAll("button").Single(b => b.TextContent.Contains("Unpin")).Click();
        cut.WaitForAssertion(() =>
        {
            var names = cut.FindAll(".entity-row .entity-row-main strong").Select(h => h.TextContent.Trim()).ToList();
            Assert.That(names.First(), Does.EndWith("Alpha Mix"), "unpinning restores the normal order");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_NeedsAttention_FiltersToFailedSyncsAndTracks()
    {
        SeedOnePlaylist("Healthy Mix", 2, Platform.Spotify);
        SeedOnePlaylist("Failed Tracks", 3, Platform.Spotify);
        SeedOnePlaylist("Broken Sync", 1, Platform.Spotify);
        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
        {
            var failedTrack = db.Tracks.First(t => t.PlaylistEntityId ==
                db.Playlists.Single(p => p.Name == "Failed Tracks").Id);
            failedTrack.DownloadStatus = "failed";
            db.Playlists.Single(p => p.Name == "Broken Sync").LastSyncStatus = SyncStatus.Failed;
            db.SaveChanges();
        }

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(3)), TimeSpan.FromSeconds(5));

        var filter = cut.Find(".filter-chip.attention");
        Assert.That(filter.TextContent, Does.Contain("2"),
            "the chip counts both attention playlists");
        Assert.That(filter.GetAttribute("aria-pressed"), Is.EqualTo("false"),
            "the filter exposes its toggle state");
        filter.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Find(".filter-chip.attention").GetAttribute("aria-pressed"),
                Is.EqualTo("true"), "the active filter says it is pressed");
            var names = cut.FindAll(".entity-row .entity-row-main strong").Select(h => h.TextContent.Trim()).ToList();
            Assert.That(names, Is.EquivalentTo(new[] { "Failed Tracks", "Broken Sync" }),
                "the filter hides the healthy playlist");
            Assert.That(cut.Find(".list-count").TextContent, Does.Contain("2 playlists"));
        }, TimeSpan.FromSeconds(3));

        cut.Find(".filter-chip.attention").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(3),
                "turning the filter off restores the full list"), TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_PublishWizard_RefusesAnInvalidCustomCron()
    {
        SeedOnePlaylist("Jazz Classics", 3, Platform.Spotify);
        SeedProfile("Home Jellyfin");
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Jazz Classics")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(b => b.TextContent.Contains("Publish")).Click();
        cut.WaitForAssertion(() => Assert.That(cut.FindAll(".publish-option"), Is.Not.Empty),
            TimeSpan.FromSeconds(3));

        cut.FindAll(".publish-option")
            .Single(o => o.TextContent.Contains("Jazz Classics"))
            .QuerySelector("input")!.Change(true);
        cut.FindAll(".publish-option")
            .Single(o => o.TextContent.Contains("Home Jellyfin"))
            .QuerySelector("input")!.Change(true);
        cut.Find(".publish-schedule select").Change("Cron");
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".publish-schedule input"), Has.Count.EqualTo(1)),
            TimeSpan.FromSeconds(3));
        cut.Find(".publish-schedule input").Input("not a cron");

        cut.WaitForAssertion(() =>
        {
            var create = cut.FindAll(".wizard-footer button")
                .Single(b => b.TextContent.Contains("Create 1 sync job"));
            Assert.That(create.HasAttribute("disabled"), Is.True,
                "an invalid custom cron blocks creation");
            Assert.That(cut.Markup, Does.Contain("Enter a valid five-field cron expression"));
        }, TimeSpan.FromSeconds(3));

        cut.Find(".publish-schedule input").Input("5 4 * * *");

        cut.WaitForAssertion(() =>
        {
            var create = cut.FindAll(".wizard-footer button")
                .Single(b => b.TextContent.Contains("Create 1 sync job"));
            Assert.That(create.HasAttribute("disabled"), Is.False,
                "a valid expression enables creation again");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll(".wizard-footer button")
            .Single(b => b.TextContent.Contains("Create 1 sync job")).Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new SqliteFactory(_dbPath).CreateDbContext();
            var job = db.SyncJobs.Single();
            Assert.That(job.Schedule, Is.EqualTo("Cron"));
            Assert.That(job.CronExpression, Is.EqualTo("5 4 * * *"));
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Playlists_NeedsAttention_DropsARecoveredPlaylistFromTheSelection()
    {
        SeedOnePlaylist("Recovering Mix", 2, Platform.Spotify);
        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
        {
            db.Tracks.First(t => t.PlaylistEntityId == db.Playlists.Single().Id).DownloadStatus = "failed";
            db.SaveChanges();
        }

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(1)), TimeSpan.FromSeconds(5));

        cut.Find(".filter-chip.attention").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(1)), TimeSpan.FromSeconds(3));
        cut.FindAll(".list-toolbar button").Single(b => b.TextContent.Contains("Select")).Click();
        cut.FindAll(".entity-row a.entity-row-link").Single().Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Find(".selection-all").TextContent, Does.Contain("1 selected")),
            TimeSpan.FromSeconds(3));

        // The fix resolves while selection mode is open. The next stats
        // reload, which the timer drives in the running app, must remove
        // the now hidden id instead of leaving a phantom bulk action.
        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
        {
            db.Tracks.First(t => t.DownloadStatus == "failed").DownloadStatus = "downloaded";
            db.SaveChanges();
        }
        var load = typeof(Playlists).GetMethod("Load",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await cut.InvokeAsync(() => (Task)load.Invoke(cut.Instance, new object[] { false })!);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Find(".selection-all").TextContent, Does.Contain("0 selected"),
                "the hidden playlist is no longer part of the selection");
            Assert.That(cut.Markup, Does.Contain("Nothing needs attention"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_AccountImport_ListsCheckboxesAndCanSelectAll()
    {
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.Find("div.topbar-actions button.ghost").Click();

        var list = new List<UserPlaylist>
        {
            new("acc-1", "Chill Pop", "Warre", 24, false),
            new("acc-2", "Techno", "Warre", 40, false),
        };
        typeof(Playlists).GetField("accountPlaylists",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(cut.Instance, list);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".account-playlist-table tbody tr"), Has.Count.EqualTo(2),
                "the account's playlists are listed once");
            Assert.That(cut.FindAll(".account-playlist-table tbody input[type=checkbox]"),
                Has.Count.EqualTo(2), "every row can be ticked");
            Assert.That(cut.FindAll(".account-list-toolbar button").Single().HasAttribute("disabled"),
                Is.True, "import stays disabled while nothing is selected");
        }, TimeSpan.FromSeconds(3));

        cut.Find(".account-list-toolbar .selection-all input").Change(true);

        cut.WaitForAssertion(() =>
        {
            var import = cut.FindAll(".account-list-toolbar button").Single();
            Assert.That(import.TextContent, Does.Contain("Import 2 selected"));
            Assert.That(import.HasAttribute("disabled"), Is.False);
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_ReAddingASavedPlaylist_KeepsItsSavedSettings()
    {
        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-saved",
                Name = "Saved Mix",
                SourceUrl = "https://open.spotify.com/playlist/good",
                SourcePlatform = Platform.Spotify,
                ExternalId = "good",
                TargetDirectory = "/custom/{playlist}",
                PreferredFormat = "preset:saver",
                SyncMode = PlaylistSyncMode.Mirror.ToString(),
                ArchiveProfileIds = "[]",
                ArchiveEnabled = false,
            });
            db.SaveChanges();
        }

        var manager = new MelodyBridge.Application.Services.DownloadManager(
            new EmptyRegistry(),
            NullLogger<MelodyBridge.Application.Services.DownloadManager>.Instance);
        _ctx.Services.AddSingleton(new PlaylistStore(
            new SqliteFactory(_dbPath), new ISourceProvider[] { new StubSourceProvider() },
            manager, NullLogger<PlaylistStore>.Instance));

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Saved Mix")), TimeSpan.FromSeconds(3));
        cut.Find("div.topbar-actions button.primary").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Auto-sync schedule")), TimeSpan.FromSeconds(3));
        cut.Find("input[placeholder^='https://open.spotify.com']")
            .Input("https://open.spotify.com/playlist/good");
        cut.FindAll(".wizard-footer button")
            .Single(b => b.TextContent.Contains("Fetch & save")).Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("was already saved")), TimeSpan.FromSeconds(5));

        using var check = new SqliteFactory(_dbPath).CreateDbContext();
        var saved = check.Playlists.Single(p => p.Id == "pl-saved");
        Assert.Multiple(() =>
        {
            Assert.That(saved.TargetDirectory, Is.EqualTo("/custom/{playlist}"),
                "the add-form folder does not overwrite a saved playlist");
            Assert.That(saved.PreferredFormat, Is.EqualTo("preset:saver"),
                "the add-form quality does not overwrite a saved playlist");
            Assert.That(saved.SyncMode, Is.EqualTo(PlaylistSyncMode.Mirror.ToString()),
                "the add-form sync mode does not overwrite a saved playlist");
        });
    }

    [Test]
    public void Playlists_AccountImport_RejectsAFileDestination()
    {
        var invalid = Path.Combine(Path.GetTempPath(), $"mb-ui-file-{Guid.NewGuid():N}");
        File.WriteAllText(invalid, "x");
        try
        {
            var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(
                new SqliteFactory(_dbPath), NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
            _ctx.Services.AddSingleton<MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>(
                new StubSpotifyAccountProvider(tokenStore, new[]
                {
                    new UserPlaylist("good", "Good Mix", "Warre", 1, false),
                }));

            var manager = new MelodyBridge.Application.Services.DownloadManager(
                new EmptyRegistry(),
                NullLogger<MelodyBridge.Application.Services.DownloadManager>.Instance);
            _ctx.Services.AddSingleton(new PlaylistStore(
                new SqliteFactory(_dbPath), new ISourceProvider[] { new StubSourceProvider() },
                manager, NullLogger<PlaylistStore>.Instance));

            var cut = _ctx.Render<Playlists>();
            cut.WaitForAssertion(() =>
                Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
            cut.Find("div.topbar-actions button.ghost").Click();
            cut.WaitForAssertion(() =>
            {
                var card = cut.FindAll(".import-service")
                    .First(c => c.QuerySelector(".import-service-title strong")?.TextContent.Trim() == "Spotify");
                card.QuerySelectorAll("button")
                    .Single(b => b.TextContent.Contains("Show my playlists")).Click();
            }, TimeSpan.FromSeconds(3));
            cut.WaitForAssertion(() =>
                Assert.That(cut.FindAll(".account-playlist-table tbody tr"), Has.Count.EqualTo(1)),
                TimeSpan.FromSeconds(3));

            cut.FindAll(".storage-mode")
                .Single(m => m.TextContent.Contains("Custom folder"))
                .QuerySelector("input")!.Change(true);
            cut.Find(".storage-path input").Input(invalid);
            cut.Find(".account-list-toolbar .selection-all input").Change(true);
            cut.Find(".account-list-toolbar button").Click();

            cut.WaitForAssertion(() =>
            {
                Assert.That(cut.Markup, Does.Contain("This path is a file, not a folder."));
                using var db = new SqliteFactory(_dbPath).CreateDbContext();
                Assert.That(db.Playlists.Count(), Is.Zero,
                    "an invalid destination blocks every account import");
            }, TimeSpan.FromSeconds(3));
        }
        finally
        {
            try { File.Delete(invalid); } catch { /* best effort */ }
        }
    }

    [Test]
    public void Playlists_LikedImport_RejectsARelativeDestination()
    {
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(
            new SqliteFactory(_dbPath), NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
        _ctx.Services.AddSingleton<MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>(
            new StubSpotifyAccountProvider(tokenStore, Array.Empty<UserPlaylist>()));

        var manager = new MelodyBridge.Application.Services.DownloadManager(
            new EmptyRegistry(),
            NullLogger<MelodyBridge.Application.Services.DownloadManager>.Instance);
        _ctx.Services.AddSingleton(new PlaylistStore(
            new SqliteFactory(_dbPath), new ISourceProvider[] { new StubSourceProvider() },
            manager, NullLogger<PlaylistStore>.Instance));

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.Find("div.topbar-actions button.ghost").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".import-dest-option"), Has.Count.EqualTo(2)),
            TimeSpan.FromSeconds(3));
        cut.FindAll(".import-dest-option")
            .Single(option => option.TextContent.Contains("New playlist"))
            .QuerySelector("input")!.Change(true);
        cut.FindAll(".storage-mode")
            .Single(m => m.TextContent.Contains("Custom folder"))
            .QuerySelector("input")!.Change(true);
        cut.Find(".storage-path input").Input("relative/mix");
        var spotify = cut.FindAll(".import-service")
            .First(c => c.QuerySelector(".import-service-title strong")?.TextContent.Trim() == "Spotify");
        spotify.QuerySelectorAll("button")
            .Single(b => b.TextContent.Contains("Import as playlist")).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain(
                "Use an absolute path. Relative paths are resolved from the container root."));
            using var db = new SqliteFactory(_dbPath).CreateDbContext();
            Assert.That(db.Playlists.Count(), Is.Zero,
                "an invalid destination blocks the separate-liked import");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_AccountImport_BatchImportsGoodPlaylistsAndReportsFailures()
    {
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(
            new SqliteFactory(_dbPath), NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
        _ctx.Services.AddSingleton<MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>(
            new StubSpotifyAccountProvider(tokenStore, new[]
            {
                new UserPlaylist("good", "Good Mix", "Warre", 1, false),
                new UserPlaylist("bad", "Bad Mix", "Warre", 1, false),
            }));

        var manager = new MelodyBridge.Application.Services.DownloadManager(
            new EmptyRegistry(),
            NullLogger<MelodyBridge.Application.Services.DownloadManager>.Instance);
        _ctx.Services.AddSingleton(new PlaylistStore(
            new SqliteFactory(_dbPath), new ISourceProvider[] { new StubSourceProvider() },
            manager, NullLogger<PlaylistStore>.Instance));

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.Find("div.topbar-actions button.ghost").Click();
        cut.WaitForAssertion(() =>
        {
            var card = cut.FindAll(".import-service")
                .First(c => c.QuerySelector(".import-service-title strong")?.TextContent.Trim() == "Spotify");
            card.QuerySelectorAll("button")
                .Single(b => b.TextContent.Contains("Show my playlists")).Click();
        }, TimeSpan.FromSeconds(3));

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".account-playlist-table tbody tr"), Has.Count.EqualTo(2)),
            TimeSpan.FromSeconds(3));
        cut.Find(".account-list-toolbar .selection-all input").Change(true);
        cut.Find(".account-list-toolbar button").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".import-result"), Has.Count.EqualTo(1),
                "the successful playlist is listed in the result dialog");
            Assert.That(cut.Find(".import-result").TextContent, Does.Contain("Good Mix"));
            Assert.That(cut.Find(".import-result a").GetAttribute("href"), Does.StartWith("/playlists/"));
            Assert.That(cut.Markup, Does.Contain("Bad Mix: source unavailable"),
                "the failed playlist is named with its reason");
        }, TimeSpan.FromSeconds(5));

        using var db = new SqliteFactory(_dbPath).CreateDbContext();
        Assert.That(db.Playlists.Count(), Is.EqualTo(1), "only the successful import persists");
        Assert.That(db.Playlists.Single().Name, Is.EqualTo("Good Mix"));
    }

    [Test]
    public void Playlists_AccountImport_AllFailuresKeepTheImportPanelOpen()
    {
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(
            new SqliteFactory(_dbPath), NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
        _ctx.Services.AddSingleton<MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>(
            new StubSpotifyAccountProvider(tokenStore, new[]
            {
                new UserPlaylist("bad-one", "Bad One", "Warre", 1, false),
                new UserPlaylist("bad-two", "Bad Two", "Warre", 1, false),
            }));

        var manager = new MelodyBridge.Application.Services.DownloadManager(
            new EmptyRegistry(),
            NullLogger<MelodyBridge.Application.Services.DownloadManager>.Instance);
        _ctx.Services.AddSingleton(new PlaylistStore(
            new SqliteFactory(_dbPath), new ISourceProvider[] { new StubSourceProvider() },
            manager, NullLogger<PlaylistStore>.Instance));

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.Find("div.topbar-actions button.ghost").Click();
        cut.WaitForAssertion(() =>
        {
            var card = cut.FindAll(".import-service")
                .First(c => c.QuerySelector(".import-service-title strong")?.TextContent.Trim() == "Spotify");
            card.QuerySelectorAll("button")
                .Single(b => b.TextContent.Contains("Show my playlists")).Click();
        }, TimeSpan.FromSeconds(3));
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".account-playlist-table tbody tr"), Has.Count.EqualTo(2)),
            TimeSpan.FromSeconds(3));
        cut.Find(".account-list-toolbar .selection-all input").Change(true);
        cut.Find(".account-list-toolbar button").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Import your music"),
                "the import panel stays open when every playlist fails");
            Assert.That(cut.Markup, Does.Contain("Bad One: source unavailable"));
            Assert.That(cut.FindAll(".import-result"), Is.Empty);
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Playlists_SelectMode_DoubleClickChecksPendingWorkOnce()
    {
        SeedOnePlaylist("First Mix", 2, Platform.Spotify);
        SeedOnePlaylist("Second Mix", 3, Platform.Spotify);
        var coordinator = new YieldingCoordinator();
        _ctx.Services.AddSingleton<IDownloadCoordinator>(coordinator);

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".entity-row"), Has.Count.EqualTo(2)), TimeSpan.FromSeconds(5));
        cut.FindAll(".list-toolbar button").Single(b => b.TextContent.Contains("Select")).Click();
        cut.FindAll(".entity-row a.entity-row-link")[0].Click();
        cut.FindAll(".entity-row a.entity-row-link")[1].Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Find(".selection-all").TextContent, Does.Contain("2 selected")),
            TimeSpan.FromSeconds(3));

        var download = cut.FindAll(".selection-actions button")
            .Single(b => b.TextContent.Contains("Download missing"));
        var firstClick = download.ClickAsync();
        await coordinator.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        var secondClick = cut.FindAll(".selection-actions button")
            .Single(b => b.TextContent.Contains("Download missing")).ClickAsync();
        try
        {
            await secondClick.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.That(coordinator.PendingChecks, Is.EqualTo(1),
                "a double click while the first check is still running starts no second check");
        }
        finally
        {
            coordinator.Release.TrySetResult();
        }
        await firstClick;
    }

    [Test]
    public void AccountSourceUrl_UsesTheProviderPlatform()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Playlists.AccountSourceUrl(
                    MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider.ProviderName, "abc"),
                Is.EqualTo("https://open.spotify.com/playlist/abc"));
            Assert.That(Playlists.AccountSourceUrl(
                    MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider.ProviderName, "xyz"),
                Is.EqualTo("https://www.youtube.com/playlist?list=xyz"));
            Assert.That(Playlists.AccountSourceUrl(
                    MelodyBridge.Infrastructure.Accounts.AppleMusicAccountProvider.ProviderName, "pl.abc"),
                Is.EqualTo("https://music.apple.com/playlist/pl.abc"));
            Assert.That(Playlists.AccountSourceUrl(
                    MelodyBridge.Infrastructure.Accounts.AppleMusicAccountProvider.ProviderName,
                    "pl.abc", "gb"),
                Is.EqualTo("https://music.apple.com/gb/playlist/pl.abc"));
            Assert.That(Playlists.AccountSourceUrl(
                    MelodyBridge.Infrastructure.Accounts.AppleMusicAccountProvider.ProviderName, "p.abc"),
                Is.EqualTo("applemusic:library:p.abc"));
        });
    }

    [Test]
    public void Playlists_PublishWizard_OffersScheduleM3uAndAddProfile()
    {
        SeedOnePlaylist("Jazz Classics", 3, Platform.Spotify);
        SeedProfile("Home Jellyfin");

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Jazz Classics")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(b => b.TextContent.Contains("Publish")).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Default M3U"),
                "the quick publish dialog offers the default M3U publish profile");
            Assert.That(cut.Markup, Does.Contain("Home Jellyfin"),
                "the media server publish profile is offered too");
            Assert.That(cut.Markup, Does.Contain("Schedule for every job"),
                "one schedule applies to every created job");
            Assert.That(cut.Find("a[href='/sync-jobs']").TextContent,
                Does.Contain("Manage profiles"),
                "profiles can be managed without hunting through Settings");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll(".publish-option")
            .Single(o => o.TextContent.Contains("Jazz Classics"))
            .QuerySelector("input")!.Change(true);
        cut.FindAll(".publish-option")
            .Single(o => o.TextContent.Contains("Default M3U"))
            .QuerySelector("input")!.Change(true);
        cut.Find(".publish-schedule select").Change("Weekly");
        cut.FindAll("button").Single(b => b.TextContent.Contains("Create 1 sync job")).Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new SqliteFactory(_dbPath).CreateDbContext();
            var job = db.SyncJobs.Single();
            Assert.That(job.Schedule, Is.EqualTo("Weekly"),
                "the picked schedule applies to the created job");
            var targets = MelodyBridge.Infrastructure.Services.SyncJobMapping.TargetsOf(job);
            Assert.That(targets.Select(t => t.Kind), Is.EqualTo(new[] { OutputTargetType.M3uFile }),
                "M3U was the only ticked target");
            Assert.That(targets[0].M3uPath, Does.EndWith("Jazz Classics.m3u8"));
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Playlists_PublishWizard_DoesNotCountSystemDownloadsAsAlreadyPublished()
    {
        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = SystemPlaylists.DownloadsId,
                Name = "Downloads",
                SourceUrl = "melodybridge://system/downloads",
                SourcePlatform = Platform.Unknown,
                IsSystemDownloads = true,
            });
            db.Playlists.Add(new PlaylistEntity
            {
                Id = SystemPlaylists.LikedId,
                Name = "Liked Songs",
                SourceUrl = "melodybridge://system/liked",
                SourcePlatform = Platform.Unknown,
                IsSystemLiked = true,
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Liked Songs")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").First(b => b.TextContent.Contains("Publish")).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Send playlists to your servers"));
            Assert.That(cut.Markup, Does.Contain("Built-in"));
            Assert.That(cut.Markup, Does.Not.Contain("already has a sync job"),
                "System Downloads is excluded from publishing and must not be counted as already published.");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_PublishWizard_WithOnlySystemDownloads_ShowsNoPlaylistsSavedYet()
    {
        using (var db = new SqliteFactory(_dbPath).CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = SystemPlaylists.DownloadsId,
                Name = "Downloads",
                SourceUrl = "melodybridge://system/downloads",
                SourcePlatform = Platform.Unknown,
                IsSystemDownloads = true,
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Downloads")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").First(b => b.TextContent.Contains("Publish")).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("No playlists saved yet"));
            Assert.That(cut.Markup, Does.Not.Contain("Every playlist already has a sync job"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Playlists_PublishWizard_SearchFiltersAndSelectAllTargetsShownOnly()
    {
        for (var i = 1; i <= 7; i++)
        {
            SeedOnePlaylist(i <= 2 ? $"Ambient Mix {i}" : $"Workout {i}", 10, Platform.Spotify);
        }

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Ambient Mix 1")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").First(b => b.TextContent.Contains("Publish")).Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Find("input.publish-search"), Is.Not.Null), TimeSpan.FromSeconds(3));

        cut.Find("input.publish-search").Input("Ambient");
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Select 2 shown"));
            Assert.That(cut.FindAll(".publish-column[aria-label='Playlists to publish'] .publish-option"), Has.Count.EqualTo(2));
        }, TimeSpan.FromSeconds(3));

        cut.FindAll(".publish-column[aria-label='Playlists to publish'] .link-button").Single().Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("2 of 7"));
            Assert.That(cut.Markup, Does.Contain("Clear shown"));
        }, TimeSpan.FromSeconds(3));

        cut.Find("input.publish-search").Input("DoesNotExistXYZ");
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("No playlists match \"DoesNotExistXYZ\""));
            Assert.That(cut.Markup, Does.Contain("Select shown"));
            Assert.That(cut.Markup, Does.Not.Contain("Select 0 shown"));
        }, TimeSpan.FromSeconds(3));
    }

    /// <summary>Holds the first pending-work check open so a second click
    /// arrives while the first is still in flight.</summary>
    private sealed class YieldingCoordinator : IDownloadCoordinator
    {
        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int PendingChecks;

        public IReadOnlyList<DownloadRun> Snapshot() => Array.Empty<DownloadRun>();

        public DownloadRun? RunFor(string playlistId) => null;

        public bool IsActive(string playlistId) => false;

        public void Pause(string playlistId) { }

        public void Cancel(string playlistId) { }

        public async Task<bool> HasPendingWorkAsync(
            string playlistId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref PendingChecks);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return false;
        }

        public void Start(string playlistId) { }
    }
}
