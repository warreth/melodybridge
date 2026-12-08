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
/// The storage editor on the playlist page and in the import dialog,
/// against real SQLite settings and real folders.
/// </summary>
[TestFixture]
[Category("UI")]
public class PlaylistStorageUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _root = null!;
    private string _music = null!;
    private string _archive = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.Services.AddPluginAuthMonitor();
        _ctx.Services.AddSingleton<IDownloaderRegistry>(new EmptyRegistry());
        _root = Path.Combine(Path.GetTempPath(), $"mb-storage-ui-{Guid.NewGuid():N}");
        _music = Path.Combine(_root, "music");
        _archive = Path.Combine(_root, "archive");
        Directory.CreateDirectory(_music);
        Directory.CreateDirectory(_archive);
        _dbPath = Path.Combine(_root, "library.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        var settings = new SettingsStore(_factory);
        settings.SetAsync("music_path", _music).GetAwaiter().GetResult();
        settings.SetAsync("playlist_folders", "true").GetAwaiter().GetResult();
        settings.SetAsync("archive_path", _archive).GetAwaiter().GetResult();
        settings.SetAsync("archive_format", "opus").GetAwaiter().GetResult();
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        _ctx.Services.AddDownloadPages(_factory);
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(
            _factory, NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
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
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private void SeedPlaylist(string? target, string quality = "mp3", string? archiveSelection = "[]")
    {
        using var db = _factory.CreateDbContext();
        db.Playlists.Add(new PlaylistEntity
        {
            Id = "pl-storage",
            Name = "Late Night Drive",
            SourceUrl = "https://example.com/storage",
            SourcePlatform = Platform.Spotify,
            TargetDirectory = target,
            PreferredFormat = quality,
            ArchiveProfileIds = archiveSelection,
            ArchiveEnabled = archiveSelection != "[]",
        });
        db.SaveChanges();
    }

    private IRenderedComponent<PlaylistDetails> RenderDetails()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-storage"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Where downloads go")), TimeSpan.FromSeconds(3));
        return cut;
    }

    [Test]
    public void StorageEditor_EmitsTheExplicitRoot_WhenTheTokenIsRemoved()
    {
        var values = new List<string?>();
        var cut = _ctx.Render<MelodyBridge.Server.Components.Shared.PlaylistStorageEditor>(p => p
            .Add(editor => editor.Value, _music + "/{playlist}")
            .Add(editor => editor.ValueChanged, value => values.Add(value))
            .Add(editor => editor.PlaylistName, "Late Night Drive")
            .Add(editor => editor.MusicPath, _music)
            .Add(editor => editor.ArchiveRoot, _archive)
            .Add(editor => editor.ArchiveRoots, new[]
            {
                new MelodyBridge.Server.Components.Shared.PlaylistArchiveRoot(
                    _archive, "opus", Managed: false),
            }));

        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Remove token").Click();

        Assert.That(values.Last(), Is.EqualTo(_music + "//"));
        Assert.That(cut.Find(".storage-preview").TextContent.Trim(),
            Is.EqualTo($"Uses this path exactly: {_music}"));
    }

    [Test]
    public void Details_ShowsTheThreeStorageModes_AndTheResolvedTokenPath()
    {
        SeedPlaylist(_music + "/{playlist}");
        var cut = RenderDetails();

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Music library"));
            Assert.That(cut.Markup, Does.Contain("Archive folder"));
            Assert.That(cut.Markup, Does.Contain("Custom folder"));
            Assert.That(cut.Markup, Does.Contain("{playlist}"));
            Assert.That(cut.Markup, Does.Contain(
                "Resolves to"));
            Assert.That(cut.Markup, Does.Contain(Path.Combine(_music, "Late Night Drive")));
        });
    }

    [Test]
    public void Details_TypingTheRoot_KeepsTheToken_AndRemoveTokenIsExplicit()
    {
        SeedPlaylist(_music + "/{playlist}");
        var cut = RenderDetails();
        var input = cut.Find(".storage-path input");
        var other = Path.Combine(_root, "other");

        input.Input(other);
        Thread.Sleep(700);
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("{playlist}"),
                "typing the root never drops the token");
            Assert.That(cut.Markup, Does.Contain(Path.Combine(other, "Late Night Drive")));
            using var db = _factory.CreateDbContext();
            Assert.That(db.Playlists.Single().TargetDirectory,
                Is.EqualTo(other + "/{playlist}"),
                "the typed root keeps the stored token");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Remove token").Click();
        Thread.Sleep(700);
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Find(".storage-preview").TextContent.Trim(),
                Is.EqualTo($"Uses this path exactly: {other}"));
            using var db = _factory.CreateDbContext();
            Assert.That(db.Playlists.Single().TargetDirectory!.TrimEnd('/', '\\'),
                Is.EqualTo(other),
                "the explicit path is stored without a token");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Use playlist folder").Click();
        Thread.Sleep(700);
        cut.Render();
        cut.WaitForAssertion(() =>
        {
            using var db = _factory.CreateDbContext();
            Assert.That(db.Playlists.Single().TargetDirectory,
                Is.EqualTo(other + "/{playlist}"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Details_ArchiveMode_PausesTheSecondCopy_AndWarnsAboutTheFormat()
    {
        SeedPlaylist(_music + "/{playlist}");
        var cut = RenderDetails();

        var archiveMode = cut.FindAll(".storage-mode")
            .Single(mode => mode.TextContent.Contains("Archive folder"));
        var archiveInput = archiveMode.QuerySelector("input")!;
        Assert.That(archiveInput.HasAttribute("disabled"), Is.False,
            $"archive mode must be selectable: {archiveMode.OuterHtml}");
        archiveInput.Change(true);
        Thread.Sleep(700);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Archive file location:"));
            Assert.That(cut.Markup, Does.Contain(
                "No transcode is made, so the archive will hold MP3."));
            using var db = _factory.CreateDbContext();
            var playlist = db.Playlists.Single();
            Assert.That(playlist.TargetDirectory!.TrimEnd('/', '\\'), Is.EqualTo(_archive));
            Assert.That(db.ScanLocations.Any(location => location.Path == _archive), Is.False,
                "an archive root never joins the library scan locations");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Details_FileInsteadOfFolder_ShowsTheValidationError()
    {
        var file = Path.Combine(_root, "not-a-folder");
        File.WriteAllText(file, "x");
        SeedPlaylist(_music + "/{playlist}");
        var cut = RenderDetails();

        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Remove token").Click();
        Thread.Sleep(700);
        cut.Render();
        Assert.That(cut.Markup, Does.Contain("Uses this path exactly"));
        cut.Find(".storage-path input").Input(file);
        Thread.Sleep(700);
        cut.Render();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("This path is a file, not a folder.")),
            TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Details_LegacyArchiveSelection_IsShownExplicitly_AndNotWrittenOnLoad()
    {
        SeedPlaylist(_music + "/{playlist}", archiveSelection: null);
        var cut = RenderDetails();

        Assert.That(cut.Markup, Does.Contain(
            "This playlist still uses the old archive default"));
        using var db = _factory.CreateDbContext();
        Assert.Multiple(() =>
        {
            Assert.That(db.Playlists.Single().ArchiveProfileIds, Is.Null,
                "opening the page does not rewrite the legacy row");
            Assert.That(db.Playlists.Single().ArchiveEnabled, Is.True);
        });
    }

    [Test]
    public void Import_StartsWithNoDestinationChecked_AndExplainsNewPlaylistsOnly()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "profile-1", Name = "Portable Opus",
                RootPath = Path.Combine(_archive, "opus"), Format = "opus:160",
            });
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "managed", Name = "Jellyfin Music",
                RootPath = Path.Combine(_root, "jellyfin"), Format = "auto",
                ManagedBy = "jellyfin:1", AlwaysInclude = true,
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Import").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("These choices apply to new playlists only."));
            Assert.That(cut.Markup, Does.Contain("Imported Playlist Name"));
            Assert.That(cut.Markup, Does.Contain("None selected."));
            Assert.That(cut.Markup, Does.Contain("Portable Opus"));
            Assert.That(cut.Markup, Does.Not.Contain("Jellyfin Music"),
                "the managed library is automatic, never a checkbox");
            var boxes = cut.FindAll(".import-archive input[type='checkbox']");
            Assert.That(boxes, Has.Count.EqualTo(1));
            Assert.That(boxes[0].HasAttribute("checked"), Is.False);
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void AddForm_UsesTheStorageModesToo()
    {
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Add playlist").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Where downloads go"));
            Assert.That(cut.Markup, Does.Contain("Music library"));
            Assert.That(cut.Markup, Does.Contain("{playlist}"));
        }, TimeSpan.FromSeconds(3));
    }

    private sealed class EmptyRegistry : MelodyBridge.Core.IDownloaderRegistry
    {
        public IReadOnlyList<MelodyBridge.Core.IDownloader> GetAll() => Array.Empty<MelodyBridge.Core.IDownloader>();
        public MelodyBridge.Core.IDownloader? Get(string id) => null;
        public IReadOnlyList<MelodyBridge.Core.IDownloader> GetEnabled() => Array.Empty<MelodyBridge.Core.IDownloader>();
        public Task SetEnabledAsync(string id, bool enabled) => Task.CompletedTask;
        public bool IsEnabled(string id) => false;
        public Task<int> GetPriorityAsync(string id, CancellationToken ct = default) => Task.FromResult(0);
        public Task SetPriorityAsync(string id, int priority, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOrderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GetConfigAsync(string id, string key, CancellationToken ct = default) => Task.FromResult("");
        public Task SetConfigAsync(string id, string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }
}
