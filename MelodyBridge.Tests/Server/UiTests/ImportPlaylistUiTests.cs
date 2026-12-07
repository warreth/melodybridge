using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Pages;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.IO.Compression;
using System.Text;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// File imports (Exportify CSV, Spotify privacy export) are manual
/// snapshots: the UI must say so, and must not offer refresh or
/// auto-sync. Real SQLite behind every render.
/// </summary>
[TestFixture]
[Category("UI")]
public class ImportPlaylistUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private TestSqliteFactory _factory = null!;
    private string _dbPath = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.Services.AddPluginAuthMonitor();
        _ctx.Services.AddSingleton<IDownloaderRegistry>(new EmptyRegistry());
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-import-{Guid.NewGuid():N}.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        _ctx.Services.AddDownloadPages(_factory);
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(_factory,
            NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
        _ctx.Services.AddSingleton(tokenStore);
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider(
            tokenStore, NullLogger<MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>.Instance));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider(
            tokenStore, NullLogger<MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider>.Instance));
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [TearDown]
    public void TearDown()
    {
        _ctx.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best effort */ }
    }

    /// <summary>Import through the real store, exactly like the page does.</summary>
    private async Task<PlaylistEntity> ImportAsync(string name, params (string title, string artist)[] tracks)
    {
        var store = _ctx.Services.GetRequiredService<PlaylistStore>();
        var file = new ImportedFile("exportify",
        [
            new ImportedPlaylist(name, null, tracks.Select(t => new Track
            {
                Title = t.title,
                Artist = t.artist,
                SourcePlatform = Platform.Spotify,
                SyncStatus = SyncStatus.Pending,
            }).ToList()),
        ]);
        await store.ImportFileAsync(file, Path.Combine(Path.GetTempPath(), $"mb-import-{Guid.NewGuid():N}"));
        using var db = _factory.CreateDbContext();
        return db.Playlists.Include(p => p.Tracks).Single(p => p.Name == name);
    }

    [Test]
    public async Task ImportedPlaylist_ShowsAsImported_NotSpotify()
    {
        await ImportAsync("Summer 2024", ("Ride It", "Regard"));

        var cut = _ctx.Render<Playlists>();

        cut.WaitForAssertion(() =>
        {
            var card = cut.FindAll(".playlist-card, .content-grid > div")
                .FirstOrDefault(d => d.TextContent.Contains("Summer 2024"));
            Assert.That(card, Is.Not.Null, "the imported playlist renders a card");
            Assert.That(card!.TextContent, Does.Contain("Imported"),
                "the card eyebrow says where this list came from");
            Assert.That(card.QuerySelector(".eyebrow")!.TextContent.Trim(),
                Is.EqualTo("Imported"), "the eyebrow is the label, not Spotify");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task ImportedPlaylist_HasNoRefreshOrSchedule()
    {
        var playlist = await ImportAsync("Summer 2024", ("Ride It", "Regard"));

        // Details page: no refresh button, no schedule picker, no source link.
        var details = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, playlist.Id));
        details.WaitForAssertion(() =>
        {
            Assert.That(details.Markup, Does.Not.Contain(">Refresh<"),
                "an import has nothing to refresh from");
            Assert.That(details.Markup, Does.Not.Contain("Auto-sync schedule"),
                "auto-sync needs a live source");
            Assert.That(details.Markup, Does.Contain("re-import the file"),
                "the page says how updates work instead");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task ImportedPlaylist_Refresh_ThrowsInsteadOfPhantomSync()
    {
        var playlist = await ImportAsync("Summer 2024", ("Ride It", "Regard"));
        var store = _ctx.Services.GetRequiredService<PlaylistStore>();

        var ex = Assert.ThrowsAsync<InvalidOperationException>(
            () => store.RefreshAsync(playlist.Id));
        Assert.That(ex!.Message.ToLowerInvariant(), Does.Contain("re-import the file"),
            "the error tells the user what to do");
    }

    [Test]
    public async Task ImportedPlaylist_IsNeverDueForAutoSync()
    {
        var playlist = await ImportAsync("Summer 2024", ("Ride It", "Regard"));
        using (var db = _factory.CreateDbContext())
        {
            var row = db.Playlists.Single(p => p.Id == playlist.Id);
            row.ScheduleCron = "0 * * * *"; // even with a schedule set by an older release
            db.SaveChanges();
        }

        var store = _ctx.Services.GetRequiredService<PlaylistStore>();
        var due = await store.GetDueForAutoSyncAsync();

        Assert.That(due.Any(p => p.Id == playlist.Id), Is.False,
            "imported playlists are never auto-synced, whatever their row says");
    }

    [Test]
    public async Task ImportTwice_UpdatesSameRow_NoDuplicate()
    {
        await ImportAsync("Summer 2024", ("Ride It", "Regard"));
        await ImportAsync("Summer 2024", ("Ride It", "Regard"), ("Circles", "Post Malone"));

        using var db = _factory.CreateDbContext();
        var rows = db.Playlists.Where(p => p.Name == "Summer 2024").ToList();
        Assert.That(rows, Has.Exactly(1).Items, "re-import must update, not duplicate");
        Assert.That(rows[0].TrackCount, Is.EqualTo(2), "the track list follows the file");
    }

    [Test]
    public async Task SchemaPatcher_MovesOldImportRows_ToUnknown()
    {
        // An import made before this change: Spotify platform + import URL.
        using (var db = _factory.CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "legacy-1",
                Name = "Old import",
                SourceUrl = "spotify:import:old-import",
                SourcePlatform = Platform.Spotify,
                ExternalId = "old-import",
            });
            db.SaveChanges();
        }

        await SchemaPatcher.PatchAsync(_factory.CreateDbContext());

        using var verify = _factory.CreateDbContext();
        var row = verify.Playlists.Single(p => p.Id == "legacy-1");
        Assert.That(row.SourcePlatform, Is.EqualTo(Platform.Unknown),
            "the patcher moves legacy import rows so they stop acting like Spotify playlists");
        Assert.That(row.IsManualImport, Is.True);
    }
    [Test]
    public void UploadingAZip_ImportsEveryPlaylist_ThroughTheRealPage()
    {
        var cut = _ctx.Render<Playlists>();
        cut.Find("div.topbar-actions button.ghost").Click();
        cut.Find("button[data-tab='files']").Click();

        // The first file input is the Exportify card; both go through the
        // same handler, and the real InputFile component is driven here,
        // not a hand-called page method.
        var input = cut.FindComponents<InputFile>()[0];
        var zip = BuildZip(
            ("Exportify/Liked_Songs.csv", MiniCsv),
            ("Exportify/Summer 2024.csv", MiniCsv));
        input.UploadFiles(InputFileContent.CreateFromBinary(zip, "Exportify.zip"));

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Imported 2 playlists"),
                "the page counts both entries of the archive");
        }, TimeSpan.FromSeconds(5));

        using var db = _factory.CreateDbContext();
        var saved = db.Playlists
            .Include(p => p.Tracks)
            .Where(p => p.SourceUrl.StartsWith("spotify:import:"))
            .ToList();
        Assert.That(saved, Has.Count.EqualTo(2), "each CSV in the zip is its own playlist");
        Assert.That(saved.Select(p => p.Name),
            Is.EquivalentTo(new[] { "Liked_Songs", "Summer 2024" }));
        Assert.That(saved.All(p => p.Tracks.Count == 1), Is.True);
    }

    private const string MiniCsv =
        "Track URI,Track Name,Album Name,Artist Name(s),Duration (ms)\n" +
        "spotify:track:2jpKZFnBk98Ud3EoZiBOTf,Here With Me,Here With Me,Marshmello;CHVRCHES,156313\n";

    private static byte[] BuildZip(params (string Name, string Content)[] entries)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }
        return stream.ToArray();
    }

    [Test]
    public void ImportList_OwnPlaylistsFirst_ThenAlphabetical()
    {
        var items = new[]
        {
            new UserPlaylist("1", "Zebra", "me", 1, false, IsOwned: true),
            new UserPlaylist("2", "Apple", "someone", 1, false),
            new UserPlaylist("3", "banana", "me", 1, false, IsOwned: true),
        };

        var ordered = MelodyBridge.Server.Components.Pages.Playlists.OrderImportList(items)
            .Select(p => p.Name)
            .ToArray();

        Assert.That(ordered, Is.EqualTo(new[] { "banana", "Zebra", "Apple" }),
            "own playlists come first, each group alphabetical");
    }

}
