using System.Net;
using System.Text;
using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Pages;
using MelodyBridge.Server.Components.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Server.UiTests;

[TestFixture]
[Category("UI")]
public class MultiSourceAndSpotifyWriteBackUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _root = null!;
    private TestSqliteFactory _factory = null!;
    private FakeBulkBlockHttp _writeHttp = null!;

    [SetUp]
    public async Task Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.Services.AddPluginAuthMonitor();
        _root = Path.Combine(Path.GetTempPath(), $"mb-ui-ms-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        var dbPath = Path.Combine(_root, "state.db");
        _factory = new TestSqliteFactory(dbPath);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-ms-ui",
                Name = "Running Mix",
                SourceUrl = "https://open.spotify.com/playlist/sp1",
                SourcePlatform = Platform.Spotify,
                SyncMode = "Additive",
                TargetDirectory = Path.Combine(_root, "music"),
            });
            var s1 = new PlaylistSourceEntity
            {
                Id = "src-1",
                PlaylistEntityId = "pl-ms-ui",
                Provider = "spotify",
                SourceUrl = "https://open.spotify.com/playlist/sp1",
                DisplayName = "Spotify Running",
                SyncMode = "Additive",
            };
            var s2 = new PlaylistSourceEntity
            {
                Id = "src-2",
                PlaylistEntityId = "pl-ms-ui",
                Provider = "youtube",
                SourceUrl = "https://music.youtube.com/playlist?list=yt2",
                DisplayName = "YouTube Running",
                SyncMode = "Additive",
            };
            db.PlaylistSources.AddRange(s1, s2);
            var shared = new TrackEntity
            {
                PlaylistEntityId = "pl-ms-ui",
                MelodyId = "mel-shared",
                Title = "Shared Runner",
                Artist = "Runner",
                ExternalPlatform = "Spotify",
                ExternalId = "spKeep00000001",
                Position = 0,
            };
            var ytOnly = new TrackEntity
            {
                PlaylistEntityId = "pl-ms-ui",
                MelodyId = "mel-yt-only",
                Title = "YouTube Exclusive",
                Artist = "Runner",
                Position = 1,
            };
            db.Tracks.AddRange(shared, ytOnly);
            await db.SaveChangesAsync();

            db.PlaylistTrackSources.AddRange(
                new PlaylistTrackSourceEntity { TrackId = shared.Id, PlaylistSourceId = "src-1", ExternalId = "spKeep00000001" },
                new PlaylistTrackSourceEntity { TrackId = shared.Id, PlaylistSourceId = "src-2", ExternalId = "yt1" },
                new PlaylistTrackSourceEntity { TrackId = ytOnly.Id, PlaylistSourceId = "src-2", ExternalId = "yt2" });
            await db.SaveChangesAsync();
        }

        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        _ctx.Services.AddDownloadPages(_factory);

        // Wire a fake SpotifyWriteBackService so UI interactions run completely offline.
        var tokens = new AccountTokenStore(_factory, NullLogger<AccountTokenStore>.Instance);
        await tokens.SaveSettingAsync(SpotifyUnofficialAccountProvider.ProviderName, "cookie", "ui-test-cookie");
        await tokens.SaveSettingAsync(SpotifyUnofficialAccountProvider.ProviderName, "secrets_url", "https://secrets.test/list.json");
        _writeHttp = new FakeBulkBlockHttp();
        var httpClient = new HttpClient(_writeHttp);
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
        _writeHttp.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public async Task PlaylistSourcesPanel_ShowsPlaylistSyncModeAndSafeRemoveModalDefaults()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(x => x.PlaylistId, "pl-ms-ui"));
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Sources (Pull from)"));
            Assert.That(cut.Markup, Does.Contain("2 sources"));
            Assert.That(cut.Markup, Does.Contain("1 shared across sources"));
            Assert.That(cut.Markup, Does.Contain("Spotify Sync-Back (Push to Spotify)"));
            Assert.That(cut.Markup, Does.Contain("MelodyBridge -> Spotify"));
        }, TimeSpan.FromSeconds(5));

        // Clicking Mirror in the segmented control saves Mirror as the playlist-level SyncMode.
        await cut.InvokeAsync(() =>
        {
            var mirrorBtn = cut.FindAll(".playlist-sources-panel .mode-btn")
                .First(b => b.TextContent.Trim() == "Mirror");
            mirrorBtn.Click();
        });
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Mirror mode:")), TimeSpan.FromSeconds(5));

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var playlist = await db.Playlists.AsNoTracking().SingleAsync(p => p.Id == "pl-ms-ui");
            Assert.That(playlist.SyncMode, Is.EqualTo("Mirror"));
        }

        // Open Remove modal for YouTube Running (2nd source card): Keep all must be checked by default.
        await cut.InvokeAsync(() =>
        {
            var removeBtns = cut.FindAll(".source-card button")
                .Where(b => b.TextContent.Trim() == "Remove")
                .ToList();
            removeBtns[1].Click();
        });

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Keep all tracks in playlist"));
            Assert.That(cut.Markup, Does.Contain("Remove tracks exclusive to this source (1)"));
        }, TimeSpan.FromSeconds(5));

        var radios = cut.FindAll("input[name='remove-source-choice']");
        Assert.Multiple(() =>
        {
            Assert.That(radios, Has.Count.EqualTo(2));
            Assert.That(radios[0].HasAttribute("checked"), Is.True, "Keep all tracks must be pre-selected");
            Assert.That(radios[1].HasAttribute("checked"), Is.False);
        });
    }

    [Test]
    public async Task SpotifyWriteBackPanel_SurfacesBulkDeletionSafetyGuard()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SpotifyWriteBackTargets.Add(new SpotifyWriteBackTargetEntity
            {
                PlaylistEntityId = "pl-ms-ui",
                Enabled = true,
                TargetMode = SpotifyWriteBackModes.ExistingPlaylist,
                SpotifyPlaylistId = "spRemoteBulk1",
                SpotifyPlaylistName = "Remote Bulk",
                PushMode = "Mirror",
            });
            await db.SaveChangesAsync();
        }

        var cut = _ctx.Render<SpotifyWriteBackPanel>(p => p
            .Add(x => x.PlaylistId, "pl-ms-ui")
            .Add(x => x.PlaylistName, "Running Mix")
            .Add(x => x.IsSystemLiked, false));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Push to Spotify now")), TimeSpan.FromSeconds(5));

        var pushBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Push to Spotify now"));
        await cut.InvokeAsync(() => pushBtn.Click());

        cut.WaitForState(() =>
            cut.Markup.Contains("Bulk deletion blocked by safety guard")
            && cut.Markup.Contains("Confirm and push removals once"),
            TimeSpan.FromSeconds(10));
        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Bulk deletion blocked by safety guard"));
            Assert.That(cut.Markup, Does.Contain("Confirm and push removals once"));
        });
    }

    [Test]
    public async Task SpotifyWriteBackPanel_ShowsLastErrorEvenAfterPreviousSuccess()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.SpotifyWriteBackTargets.Add(new SpotifyWriteBackTargetEntity
            {
                PlaylistEntityId = "pl-ms-ui",
                Enabled = true,
                TargetMode = SpotifyWriteBackModes.ExistingPlaylist,
                SpotifyPlaylistId = "spRemoteBulk1",
                SpotifyPlaylistName = "Remote Bulk",
                PushMode = "Mirror",
                LastPushedAt = DateTime.UtcNow.AddHours(-2),
                LastSummary = "Pushed: 1 added, 0 removed",
                LastStatus = "failed",
                LastError = "Scheduled push failed: HTTP 429",
            });
            await db.SaveChangesAsync();
        }

        var cut = _ctx.Render<SpotifyWriteBackPanel>(p => p
            .Add(x => x.PlaylistId, "pl-ms-ui")
            .Add(x => x.PlaylistName, "Running Mix")
            .Add(x => x.IsSystemLiked, false));

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Pushed: 1 added, 0 removed"));
            Assert.That(cut.Markup, Does.Contain("Scheduled push failed: HTTP 429"));
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task SpotifyWriteBackPanel_PreviewWorksWithoutPriorSave()
    {
        var cut = _ctx.Render<SpotifyWriteBackPanel>(p => p
            .Add(x => x.PlaylistId, "pl-ms-ui")
            .Add(x => x.PlaylistName, "Running Mix")
            .Add(x => x.IsSystemLiked, false));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Preview changes")), TimeSpan.FromSeconds(5));

        var previewBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Preview changes"));
        await cut.InvokeAsync(() => previewBtn.Click());

        cut.WaitForState(() => cut.Markup.Contains("Preview:"), TimeSpan.FromSeconds(10));
        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Not.Contain("Configure Spotify write-back settings first"));
            Assert.That(cut.Markup, Does.Contain("Preview:"));
        });
    }

    private sealed class FakeBulkBlockHttp : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            if (url == "https://secrets.test/list.json")
                return Json("[{\"version\":61,\"secret\":[1,2,3,4]}]");
            if (url.StartsWith("https://open.spotify.com/api/token", StringComparison.Ordinal))
                return Json("{\"isAnonymous\":false,\"accessToken\":\"fake-bearer\",\"accessTokenExpirationTimestampMs\":4102444800000}");
            if (request.Method == HttpMethod.Head)
                return new HttpResponseMessage(HttpStatusCode.OK);
            if (url == SpotifyWebGraphQl.QueryUrl && body is not null)
            {
                if (body.Contains("\"fetchPlaylist\"", StringComparison.Ordinal))
                {
                    // 4 tracks on Spotify vs 1 resolved locally -> triggers 75% bulk-delete safety guard.
                    return Json(
                        "{\"data\":{\"playlistV2\":{\"__typename\":\"Playlist\",\"content\":{\"totalCount\":4,\"items\":[{\"uid\":\"u1\",\"itemV2\":{\"data\":{\"__typename\":\"Track\",\"uri\":\"spotify:track:spKeep00000001\"}}},{\"uid\":\"u2\",\"itemV2\":{\"data\":{\"__typename\":\"Track\",\"uri\":\"spotify:track:spDrop00000001\"}}},{\"uid\":\"u3\",\"itemV2\":{\"data\":{\"__typename\":\"Track\",\"uri\":\"spotify:track:spDrop00000002\"}}},{\"uid\":\"u4\",\"itemV2\":{\"data\":{\"__typename\":\"Track\",\"uri\":\"spotify:track:spDrop00000003\"}}}]}}}}");
                }
                if (body.Contains("\"assistedCurationSearch\"", StringComparison.Ordinal))
                {
                    return Json("{\"data\":{\"searchV2\":{\"tracksV2\":{\"items\":[]}}}}");
                }
            }
            return Json("{\"data\":{}}");
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
    }
}
