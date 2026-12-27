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
/// Live UI round-trip: render the real Playlists page, click "Add playlist",
/// type a real Spotify URL and submit. The page runs the real provider stack
/// (real HTTP) and the real SQLite store: no stubs anywhere.
/// </summary>
[TestFixture]
[Category("Live")]
[Category("UI")]
public class PlaylistsLiveUITests
{
    private Bunit.BunitContext _ctx = null!;
    private string _dbPath = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-live-ui-{Guid.NewGuid():N}.db");
        var factory = new SqliteFactory(_dbPath);
        using (var db = factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(factory);
        // The add dialog now embeds the shared folder picker; the live UI
        // test renders the real page, so the browser service must exist.
        _ctx.Services.AddSingleton(new FolderBrowser(factory));

        var providers = new ISourceProvider[]
        {
            new SpotifySourceProvider(NullLogger<SpotifySourceProvider>.Instance),
        };

        // Download manager with zero plugins: the UI test covers fetching only.
        var downloadManager = new Application.Services.DownloadManager(
            new EmptyDownloaderRegistry(),
            NullLogger<Application.Services.DownloadManager>.Instance);

        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(factory, Microsoft.Extensions.Logging.Abstractions.NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
            _ctx.Services.AddSingleton(tokenStore);
            _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider(
                tokenStore, Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>.Instance));
            _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider(
                tokenStore, Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider>.Instance));
            _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.SpotifyUnofficialAccountProvider(
                tokenStore, Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    MelodyBridge.Infrastructure.Accounts.SpotifyUnofficialAccountProvider>.Instance));
            var appleTokens = new MelodyBridge.Infrastructure.AppleMusic.AppleMusicWebTokenProvider(
                new HttpClient(),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    MelodyBridge.Infrastructure.AppleMusic.AppleMusicWebTokenProvider>.Instance);
            var appleApi = new MelodyBridge.Infrastructure.AppleMusic.AppleMusicApiClient(
                new HttpClient(), appleTokens,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    MelodyBridge.Infrastructure.AppleMusic.AppleMusicApiClient>.Instance);
            _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.AppleMusicAccountProvider(
                tokenStore, appleApi,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    MelodyBridge.Infrastructure.Accounts.AppleMusicAccountProvider>.Instance));
            var store = new PlaylistStore(factory, providers, downloadManager, NullLogger<PlaylistStore>.Instance);
        _ctx.Services.AddSingleton(store);
        // The coordinator resolves the store and db factory from the
        // provider per run, like the real app does.
        _ctx.Services.AddSingleton<Application.Services.DownloadCoordinator>();
        _ctx.Services.AddSingleton<Application.Services.IDownloadCoordinator>(sp =>
            sp.GetRequiredService<Application.Services.DownloadCoordinator>());
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.SettingsStore(factory));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.SyncRuleProfileStore(factory));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.ArchiveProfileStore(factory));
        // The page renders the publish strip, which lists the configured
        // media servers.
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.MediaServerProfileStore(
            new MelodyBridge.Infrastructure.Services.SettingsStore(factory)));
        _ctx.Services.AddSingleton(new MelodyBridge.Server.Services.NotificationService());
        _ctx.Services.AddSingleton<MelodyBridge.Application.Services.Tasks.IManualOperationRunner>(sp =>
            new MelodyBridge.Application.Services.Tasks.ManualOperationRunner(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<MelodyBridge.Application.Services.Tasks.ManualOperationRunner>.Instance));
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
    public void AddPlaylistThroughUI_FetchesLiveSpotifyAndShowsSavedCard()
    {
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("No playlists yet")), TimeSpan.FromSeconds(5));

        // Open the add dialog.
        var addButton = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Add playlist");
        addButton.Click();
        Assert.That(cut.Markup, Does.Contain("Playlist link"));

        // Type a real public playlist URL and submit.
        var urlInput = cut.Find("input[placeholder^='https://open.spotify.com']");
        urlInput.Input("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M");

        var submit = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Fetch & save");
        submit.Click();

        // Poll the SQLite file until the snapshot lands (bUnit renders
        // synchronously, so the DB is the reliable completion signal).
        var deadline = DateTime.UtcNow.AddSeconds(60);
        PlaylistEntity? stored = null;
        while (DateTime.UtcNow < deadline)
        {
            using var db = new SqliteFactory(_dbPath).CreateDbContext();
            stored = db.Playlists.Include(p => p.Tracks).FirstOrDefault();
            if (stored is not null) break;
            Thread.Sleep(250);
        }

        Assert.That(stored, Is.Not.Null, "live fetch through the UI must persist the playlist");
        Assert.That(stored!.Name, Does.Contain("Today"), "expected Today's Top Hits metadata");
        Assert.That(stored.TrackCount, Is.GreaterThan(0));
        Assert.That(stored.ExternalId, Is.EqualTo("37i9dQZF1DXcBWIGoYBM5M"));
        Assert.That(stored.Tracks.All(t => !string.IsNullOrEmpty(t.ExternalId)), Is.True,
            "every stored track needs its Spotify ID");
        Assert.That(stored.Tracks.Select(t => t.Position), Is.EqualTo(Enumerable.Range(0, stored.TrackCount)),
            "stored tracks keep playlist order");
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

    private sealed class EmptyDownloaderRegistry : IDownloaderRegistry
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
}
