using Bunit;
using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Pages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>The grouped Spotify row in the import dialog: one service, one
/// active route, one primary action per service.</summary>
[TestFixture]
[Category("UI")]
public class ImportDialogUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private AccountTokenStore _tokens = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-import-ui-{Guid.NewGuid():N}.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext()) db.Database.EnsureCreated();
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        _ctx.Services.AddDownloadPages(_factory);
        _tokens = new AccountTokenStore(_factory, NullLogger<AccountTokenStore>.Instance);
        _ctx.Services.AddSingleton(_tokens);
        _ctx.Services.AddSingleton(new SpotifyAccountProvider(
            _tokens, NullLogger<SpotifyAccountProvider>.Instance));
        _ctx.Services.AddSingleton(new YouTubeAccountProvider(
            _tokens, NullLogger<YouTubeAccountProvider>.Instance));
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

    private async Task ConnectOfficialAsync()
        => await _tokens.SaveTokensAsync(SpotifyAccountProvider.ProviderName,
            new AccountTokens("access", null, DateTime.UtcNow.AddHours(1)));

    private async Task ConnectWebAsync()
    {
        await _tokens.SaveSettingAsync(SpotifyUnofficialAccountProvider.ProviderName,
            "enabled", "true");
        await _tokens.SaveSettingAsync(SpotifyUnofficialAccountProvider.ProviderName,
            "cookie", "sp_dc=test-cookie");
    }

    private IRenderedComponent<Playlists> OpenImport()
    {
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.Find("div.topbar-actions button.ghost").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".import-service"), Has.Count.EqualTo(3)),
            TimeSpan.FromSeconds(3));
        return cut;
    }

    private static AngleSharp.Dom.IElement SpotifyRow(IRenderedComponent<Playlists> cut)
        => cut.FindAll(".import-service").Single(row =>
            row.QuerySelector(".import-service-title strong")?.TextContent.Trim() == "Spotify");

    [Test]
    public async Task OfficialConnected_WinsOverTheWebSession_AndDrivesThePlaylistList()
    {
        await ConnectOfficialAsync();
        await ConnectWebAsync();
        _ctx.Services.AddSingleton<SpotifyAccountProvider>(
            new StubSpotifyAccountProvider(_tokens, new[]
            {
                new UserPlaylist("official-1", "Official list", "me", 2, false, IsOwned: true),
            }));

        var cut = OpenImport();
        var row = SpotifyRow(cut);

        Assert.Multiple(() =>
        {
            Assert.That(cut.FindAll(".import-service").Count(r =>
                    r.TextContent.Contains("Spotify")), Is.EqualTo(1),
                "Spotify appears once even with both account routes connected");
            Assert.That(row.QuerySelector(".import-route")!.TextContent.Trim(),
                Is.EqualTo("Official API"));
            Assert.That(row.TextContent, Does.Not.Contain("Web session"));
        });

        row.QuerySelectorAll(".import-service-actions button")
            .Single(button => button.TextContent.Contains("Show my playlists")).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".account-playlist-table tbody tr"), Has.Count.EqualTo(1));
            Assert.That(cut.Find(".account-playlist-table").TextContent,
                Does.Contain("Official list"),
                "the grouped row asked the official provider for the list");
            Assert.That(cut.FindAll(".import-busy"), Is.Empty,
                "loading a playlist list never opens the import busy panel");
            Assert.That(cut.FindAll(".import-dest"), Is.Not.Empty,
                "the destination stays visible while the list loads");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task WebSession_IsTheFallbackBadge_WhenOnlyTheUnofficialRouteIsConnected()
    {
        await ConnectWebAsync();
        var cut = OpenImport();
        var row = SpotifyRow(cut);

        var services = (System.Collections.IEnumerable)typeof(Playlists)
            .GetField("importServices",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(cut.Instance)!;
        var spotify = services.Cast<object>().Single(service =>
            (string)service.GetType().GetProperty("Name")!.GetValue(service)! == "Spotify");

        Assert.Multiple(() =>
        {
            Assert.That(row.QuerySelector(".import-route")!.TextContent.Trim(),
                Is.EqualTo("Web session"));
            Assert.That(row.TextContent, Does.Not.Contain("Official API"));
            Assert.That(row.TextContent, Does.Contain("browser session"));
            Assert.That(spotify.GetType().GetProperty("ProviderName")!.GetValue(spotify),
                Is.EqualTo(SpotifyUnofficialAccountProvider.ProviderName),
                "the row keeps the web provider name for its import and source url");
        });
    }

    [Test]
    public void NeitherConnected_ShowsOneNeutralRowAndOneSettingsLink()
    {
        var cut = OpenImport();
        var row = SpotifyRow(cut);

        Assert.Multiple(() =>
        {
            Assert.That(cut.FindAll(".import-service").Count(service =>
                    service.TextContent.Contains("Spotify")), Is.EqualTo(1));
            Assert.That(row.TextContent, Does.Contain("not connected"));
            Assert.That(row.QuerySelectorAll(".import-route"), Is.Empty,
                "a route badge only names a connected route");
            Assert.That(row.QuerySelectorAll(".import-service-actions .btn-modern.primary"),
                Is.Empty, "a disconnected service offers no primary import");
            Assert.That(row.QuerySelector("a.btn-modern.primary-outline")!.GetAttribute("href"),
                Is.EqualTo("/settings#accounts"));
        });
    }

    [Test]
    public async Task DestinationSwitch_ChangesThePrimaryActionLabel()
    {
        await ConnectOfficialAsync();
        var cut = OpenImport();
        var row = SpotifyRow(cut);

        Assert.That(row.QuerySelector(".import-service-actions .btn-modern.primary")!.TextContent.Trim(),
            Is.EqualTo("Add to Liked Songs"));

        cut.FindAll("input[name='likedImport']")[1].Change(true);

        cut.WaitForAssertion(() =>
        {
            var primary = SpotifyRow(cut).QuerySelector(".import-service-actions .btn-modern.primary")!;
            Assert.That(primary.TextContent.Trim(), Is.EqualTo("Import as playlist"));
            Assert.That(cut.FindAll(".import-dest-option")[1].ClassList, Does.Contain("is-on"));
            Assert.That(cut.Find(".import-dest-summary").TextContent,
                Does.Contain("Each service's liked songs become a new playlist"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task DestinationSwitch_KeepsTheFullSecondaryLabelAccessible()
    {
        await ConnectOfficialAsync();
        var cut = OpenImport();
        var row = SpotifyRow(cut);
        var secondary = row.QuerySelector(".import-service-actions .import-secondary")!;

        Assert.Multiple(() =>
        {
            Assert.That(secondary.GetAttribute("aria-label"), Is.EqualTo("Show my playlists"));
            Assert.That(secondary.GetAttribute("title"), Is.EqualTo("Show my playlists"));
            Assert.That(secondary.TextContent, Does.Contain("Show my playlists"));
            Assert.That(secondary.TextContent, Does.Contain("Show playlists"),
                "the short phone label stays inside the accessible full name");
        });
    }

    [Test]
    public async Task WebSeparateImport_OverAnOfficialRow_ReportsUpdated()
    {
        await ConnectWebAsync();
        var fake = new GatedLikedAccount();
        fake.Release();
        foreach (var descriptor in _ctx.Services
                     .Where(service => service.ServiceType == typeof(IAccountSourceProvider))
                     .ToList())
        {
            _ctx.Services.Remove(descriptor);
        }
        _ctx.Services.AddSingleton<IAccountSourceProvider>(fake);

        var dbFactory = (IDbContextFactory<MelodyBridgeDbContext>)_factory;
        var store = new PlaylistStore(
            dbFactory,
            Array.Empty<ISourceProvider>(),
            new DownloadManager(new MelodyBridge.Tests.EmptyRegistry(),
                NullLogger<DownloadManager>.Instance),
            NullLogger<PlaylistStore>.Instance,
            accountProviders: new IAccountSourceProvider[] { fake });
        _ctx.Services.AddSingleton(store);

        string existingId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var existing = new PlaylistEntity
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Liked songs (Spotify)",
                SourceUrl = SpotifyAccountProvider.LikedSourceUrl,
                SourcePlatform = Platform.Spotify,
                ExternalId = SpotifyAccountProvider.LikedId,
                TrackCount = 1,
            };
            db.Playlists.Add(existing);
            await db.SaveChangesAsync();
            existingId = existing.Id;
        }

        var cut = OpenImport();
        cut.FindAll("input[name='likedImport']")[1].Change(true);
        SpotifyRow(cut).QuerySelector(".import-service-actions .btn-modern.primary")!.Click();

        cut.WaitForAssertion(() =>
        {
            var result = cut.Find(".import-result small");
            Assert.That(result.TextContent, Does.Contain("updated"),
                "the official row already exists, so the web import updates it");
        }, TimeSpan.FromSeconds(5));

        await using var check = await dbFactory.CreateDbContextAsync();
        var rows = await check.Playlists.AsNoTracking()
            .Where(playlist => playlist.SourcePlatform == Platform.Spotify
                && (playlist.ExternalId == SpotifyAccountProvider.LikedId
                    || playlist.ExternalId == SpotifyUnofficialAccountProvider.LikedId))
            .ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(rows, Has.Count.EqualTo(1));
            Assert.That(rows[0].Id, Is.EqualTo(existingId));
            Assert.That(rows[0].ExternalId,
                Is.EqualTo(SpotifyUnofficialAccountProvider.LikedId));
        });
    }

    [Test]
    public async Task BusyPanel_StaysVisible_WhenTheFilesTabIsSelected()
    {
        await ConnectWebAsync();
        var fake = new GatedLikedAccount();
        foreach (var descriptor in _ctx.Services
                     .Where(service => service.ServiceType == typeof(IAccountSourceProvider))
                     .ToList())
        {
            _ctx.Services.Remove(descriptor);
        }
        _ctx.Services.AddSingleton<IAccountSourceProvider>(fake);

        var cut = OpenImport();
        SpotifyRow(cut).QuerySelector(".import-service-actions .btn-modern.primary")!.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".import-busy"), Has.Count.EqualTo(1));
            Assert.That(cut.FindAll(".import-dest"), Is.Empty,
                "the destination is hidden while the import runs");
            Assert.That(cut.FindAll(".import-service-list"), Is.Empty,
                "the service list is hidden while the import runs");
        }, TimeSpan.FromSeconds(3));

        cut.Find("button[data-tab='files']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".import-busy"), Has.Count.EqualTo(1),
                "the busy panel sits above the tabs and survives the switch");
            Assert.That(cut.FindAll(".import-options"), Is.Not.Empty,
                "the Files tab content is visible below the busy panel");
            Assert.That(cut.FindAll(".import-dest"), Is.Empty);
            Assert.That(cut.FindAll(".import-service-list"), Is.Empty);
        }, TimeSpan.FromSeconds(3));

        await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        fake.Release();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (cut.FindAll(".import-busy").Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            cut.Render();
        }
        Assert.That(cut.FindAll(".import-busy"), Is.Empty,
            "the import finishes after the gated fetch is released");
    }

    private sealed class GatedLikedAccount : IAccountSourceProvider
    {
        private readonly TaskCompletionSource _gate =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Name => SpotifyUnofficialAccountProvider.ProviderName;
        public void Release() => _gate.TrySetResult();

        public Task<bool> IsConnectedAsync(CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<string> BeginLoginAsync(string redirectUrl, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<string> CompleteLoginAsync(
            string redirectQuery, string redirectUrl, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task LogoutAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
            => Task.FromResult<string?>(null);

        public Task SaveSettingAsync(
            string key, string value, CancellationToken ct = default)
            => Task.CompletedTask;

        public async Task<Playlist> GetLikedPlaylistAsync(CancellationToken ct = default)
        {
            Started.TrySetResult();
            await _gate.Task.WaitAsync(ct);
            return new Playlist
            {
                Id = SpotifyUnofficialAccountProvider.LikedId,
                Name = "Liked songs (web session)",
                SourceUrl = SpotifyUnofficialAccountProvider.LikedSourceUrl,
                Tracks = new List<Track>(),
            };
        }

        public Task<IReadOnlyList<UserPlaylist>> GetUserPlaylistsAsync(
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<UserPlaylist>>(Array.Empty<UserPlaylist>());
    }

    private sealed class StubSpotifyAccountProvider : SpotifyAccountProvider
    {
        private readonly IReadOnlyList<UserPlaylist> _playlists;

        public StubSpotifyAccountProvider(
            AccountTokenStore tokens, IReadOnlyList<UserPlaylist> playlists)
            : base(tokens, NullLogger<SpotifyAccountProvider>.Instance)
            => _playlists = playlists;

        public override Task<bool> IsConnectedAsync(CancellationToken ct = default)
            => Task.FromResult(true);

        public override Task<IReadOnlyList<UserPlaylist>> GetUserPlaylistsAsync(
            CancellationToken ct = default)
            => Task.FromResult(_playlists);
    }
}
