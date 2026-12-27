using System.Net;
using System.Text;
using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Library;
using MelodyBridge.Server.Components.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Server.UiTests;

[TestFixture]
[Category("UI")]
public class SyncHubAndLibraryRedesignUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _root = null!;
    private TestSqliteFactory _factory = null!;
    private FakeSpotifyWriteHttp _spotifyHttp = null!;

    [SetUp]
    public async Task SetUp()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        _ctx.Services.AddPluginAuthMonitor();
        _root = Path.Combine(Path.GetTempPath(), $"mb-ui-redesign-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _factory = new TestSqliteFactory(Path.Combine(_root, "state.db"));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.DownloaderSettings.AddRange(
                new DownloaderSettingEntity { Key = "music_path", Value = _root },
                new DownloaderSettingEntity { Key = "archive_path", Value = Path.Combine(_root, "default-archive") },
                new DownloaderSettingEntity { Key = "archive_format", Value = "opus:128" });
            db.ArchiveProfiles.AddRange(
                new ArchiveProfileEntity
                {
                    Id = "mp3-prof",
                    Name = "MP3 archive",
                    RootPath = Path.Combine(_root, "mp3"),
                    Format = "mp3:256",
                    Enabled = true,
                },
                new ArchiveProfileEntity
                {
                    Id = "opus-prof",
                    Name = "Opus archive",
                    RootPath = Path.Combine(_root, "opus"),
                    Format = "opus:128",
                    Enabled = true,
                },
                new ArchiveProfileEntity
                {
                    Id = "jf-managed",
                    Name = "Structured library",
                    RootPath = Path.Combine(_root, "structured"),
                    SourceProfileId = "mp3-prof",
                    ManagedBy = "jellyfin:conn-1",
                    Enabled = true,
                });
            db.Playlists.AddRange(
                new PlaylistEntity
                {
                    Id = SystemPlaylists.DownloadsId,
                    Name = SystemPlaylists.DownloadsName,
                    SourceUrl = SystemPlaylists.DownloadsSourceUrl,
                    IsSystemDownloads = true,
                    PreferredFormat = SystemPlaylists.DownloadsQuality,
                    PreferredDownloaderId = SystemPlaylists.DownloadsPreferredDownloaderId,
                    PublishToMediaServer = true,
                    DownloadsManagedConnectionId = "conn-1",
                },
                new PlaylistEntity
                {
                    Id = "pl-opus-only",
                    Name = "Gym Mix",
                    SourcePlatform = Platform.Spotify,
                    SourceUrl = "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M",
                    ExternalId = "37i9dQZF1DXcBWIGoYBM5M",
                    PreferredFormat = "flac",
                    ArchiveProfileIds = PlaylistArchiveSelection.Serialize(new[] { "opus-prof" }),
                    PublishToMediaServer = true,
                    TwoWaySyncEnabled = false,
                });
            await db.SaveChangesAsync();
        }

        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        _ctx.Services.AddDownloadPages(_factory);

        var tokens = new AccountTokenStore(_factory, NullLogger<AccountTokenStore>.Instance);
        await tokens.SaveSettingAsync(SpotifyUnofficialAccountProvider.ProviderName, "cookie", "ui-test-cookie");
        await tokens.SaveSettingAsync(SpotifyUnofficialAccountProvider.ProviderName, "secrets_url", "https://secrets.test/list.json");
        _spotifyHttp = new FakeSpotifyWriteHttp();
        var httpClient = new HttpClient(_spotifyHttp);
        var session = new SpotifyWebSession(httpClient, NullLogger<SpotifyWebSession>.Instance);
        var writeClient = new SpotifyWebWriteClient(
            tokens, session, httpClient, NullLogger<SpotifyWebWriteClient>.Instance,
            settingsStore: new SettingsStore(_factory));
        _ctx.Services.AddScoped(_ => new SpotifyWriteBackService(
            _factory, writeClient, NullLogger<SpotifyWriteBackService>.Instance));
    }

    [TearDown]
    public void TearDown()
    {
        _ctx.Dispose();
        _spotifyHttp.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Test]
    public void JellyfinPlaylistMatrix_UsesStructuredTerminologyAndRestrictsBuiltArchives()
    {
        var cut = _ctx.Render<JellyfinPlaylistMatrix>();
        cut.WaitForState(() => cut.Markup.Contains("Gym Mix"), TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Playlists in structured library"));
            Assert.That(cut.Markup, Does.Not.Contain("Inherit connection default"));
        });

        var gymRow = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains("Gym Mix"));
        var gymOptions = gymRow.QuerySelectorAll("select option").Select(o => o.GetAttribute("value")).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(gymOptions, Does.Contain(SyncSourceVariants.Primary));
            Assert.That(gymOptions, Does.Contain("opus-prof"));
            Assert.That(gymOptions, Does.Not.Contain("mp3-prof"),
                "a playlist that does not build mp3 must not be offered mp3");
            Assert.That(gymOptions, Does.Not.Contain(""),
                "connection default mp3 is not built for Gym Mix");
        });

        var downloadsRow = cut.FindAll("tbody tr").Single(r => r.TextContent.Contains(SystemPlaylists.DownloadsName));
        var downloadsOptions = downloadsRow.QuerySelectorAll("select option").Select(o => o.GetAttribute("value")).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(downloadsOptions, Does.Contain(SyncSourceVariants.Primary));
            Assert.That(downloadsOptions, Does.Not.Contain("mp3-prof"));
            Assert.That(downloadsOptions, Does.Not.Contain("opus-prof"));
        });
    }

    [Test]
    public void SpotifyWriteBackPanel_ShowsReadBackCalloutAndSoleSourceAutoDefaultWithoutApiCall()
    {
        var cut = _ctx.Render<SpotifyWriteBackPanel>(p => p
            .Add(x => x.PlaylistId, "pl-opus-only")
            .Add(x => x.PlaylistName, "Gym Mix")
            .Add(x => x.IsSystemLiked, false)
            .Add(x => x.ReadBackEnabled, false));

        cut.WaitForState(() => cut.Markup.Contains("Auto-matched from this playlist's Spotify source"), TimeSpan.FromSeconds(5));

        // Enable Spotify write-back; read-back warning + one-click button appear.
        var enableToggle = cut.FindAll("label.toggle-switch.wide")
            .Single(l => l.TextContent.Contains("Enable push to Spotify"))
            .QuerySelector("input")!;
        enableToggle.Change(true);

        cut.WaitForState(() => cut.Markup.Contains("Media server read-back is off."), TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(_spotifyHttp.OwnedPlaylistCalls, Is.EqualTo(0),
                "sole Spotify source must auto-default without calling Spotify API");
            Assert.That(cut.Find("select[aria-label='Spotify push frequency']").GetAttribute("value"),
                Is.EqualTo("1440"), "default Spotify write-back schedule is Daily");
        });

        cut.FindAll("button").Single(b => b.TextContent.Contains("Enable read-back")).Click();
        cut.WaitForState(() =>
        {
            using var db = _factory.CreateDbContext();
            return db.Playlists.AsNoTracking().Single(p => p.Id == "pl-opus-only").TwoWaySyncEnabled;
        }, TimeSpan.FromSeconds(5));

        using var verifyDb = _factory.CreateDbContext();
        Assert.That(verifyDb.Playlists.AsNoTracking().Single(p => p.Id == "pl-opus-only").TwoWaySyncEnabled, Is.True);
    }

    [Test]
    public async Task BulkReadBackAndSpotifyPanels_ShareSingleSourceOfTruth()
    {
        var readBack = _ctx.Render<BulkReadBackPanel>();
        readBack.WaitForState(() => readBack.Markup.Contains("Gym Mix"), TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(readBack.Markup, Does.Contain("Preview all"));
            Assert.That(readBack.Markup, Does.Contain("Sync all now"));
        });

        var rbRow = readBack.FindAll("tbody tr").Single(r => r.TextContent.Contains("Gym Mix"));
        rbRow.QuerySelector("input[type='checkbox']")!.Change(true);
        readBack.WaitForState(() =>
        {
            using var db = _factory.CreateDbContext();
            return db.Playlists.AsNoTracking().Single(p => p.Id == "pl-opus-only").TwoWaySyncEnabled;
        }, TimeSpan.FromSeconds(5));

        var spotifyBulk = _ctx.Render<BulkSpotifyWriteBackPanel>();
        spotifyBulk.WaitForState(() => spotifyBulk.Markup.Contains("Gym Mix"), TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(spotifyBulk.Markup, Does.Contain("Preview enabled"));
            Assert.That(spotifyBulk.Markup, Does.Contain("Sync enabled now"));
        });

        var spRow = spotifyBulk.FindAll("tbody tr").Single(r => r.TextContent.Contains("Gym Mix"));
        spRow.QuerySelector("input[type='checkbox']")!.Change(true);
        spotifyBulk.WaitForState(() =>
        {
            using var db = _factory.CreateDbContext();
            return db.SpotifyWriteBackTargets.AsNoTracking().Any(t => t.PlaylistEntityId == "pl-opus-only" && t.Enabled);
        }, TimeSpan.FromSeconds(5));

        await using var verify = await _factory.CreateDbContextAsync();
        var target = await verify.SpotifyWriteBackTargets.AsNoTracking().SingleAsync(t => t.PlaylistEntityId == "pl-opus-only");
        Assert.Multiple(() =>
        {
            Assert.That(target.Enabled, Is.True);
            Assert.That(target.PushIntervalMinutes, Is.EqualTo(SpotifyWriteBackService.DefaultPushIntervalMinutes));
        });
    }

    [Test]
    public void MelodyBrainCompanionDialog_LinksToMainSite()
    {
        var cut = _ctx.Render<MelodyBrainCompanionDialog>();
        var links = cut.FindAll("a[href]");
        Assert.Multiple(() =>
        {
            Assert.That(links.Any(a => a.GetAttribute("href") == "https://brain.melodybridge.app"), Is.True);
            Assert.That(links.Any(a => a.GetAttribute("href")?.Contains("guide.html") == true), Is.False);
            Assert.That(cut.Markup, Does.Contain("Visit MelodyBrain"));
        });
    }

    private sealed class FakeSpotifyWriteHttp : HttpMessageHandler
    {
        public int OwnedPlaylistCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (url.Contains("libraryV3", StringComparison.OrdinalIgnoreCase)
                || url.Contains("me/playlists", StringComparison.OrdinalIgnoreCase))
            {
                OwnedPlaylistCalls++;
            }
            if (url == "https://secrets.test/list.json")
                return Task.FromResult(Json("[{\"version\":61,\"secret\":[1,2,3,4]}]"));
            if (url.StartsWith("https://open.spotify.com/api/token", StringComparison.Ordinal))
                return Task.FromResult(Json("{\"isAnonymous\":false,\"accessToken\":\"fake-bearer\",\"accessTokenExpirationTimestampMs\":4102444800000}"));
            return Task.FromResult(Json("{\"data\":{}}"));
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
    }
}
