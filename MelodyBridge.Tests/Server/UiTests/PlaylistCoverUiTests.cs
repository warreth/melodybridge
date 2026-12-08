using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Pages;
using MelodyBridge.Server.Components.Shared;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// The cover editor states from the design, plus the empty playlist resume,
/// against a real SQLite store and a real temporary cache folder.
/// </summary>
[TestFixture]
[Category("UI")]
public class PlaylistCoverUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _root = null!;
    private TestSqliteFactory _factory = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.Services.AddPluginAuthMonitor();
        _ctx.Services.AddSingleton<IDownloaderRegistry>(new EmptyRegistry());
        _root = Path.Combine(Path.GetTempPath(), $"mb-cover-ui-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _factory = new TestSqliteFactory(Path.Combine(_root, "library.db"));
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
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
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private void SeedPlaylist(bool withCover = false)
    {
        using var db = _factory.CreateDbContext();
        db.Playlists.Add(new PlaylistEntity
        {
            Id = "pl-cover",
            Name = "Late Night Drive",
            SourceUrl = "https://example.com/cover",
            SourcePlatform = Platform.Spotify,
            CoverImageUrl = "https://image.test/source.png",
            CoverImagePath = withCover
                ? Path.Combine(_root, "missing-cache.jpg")
                : null,
            CoverUpdatedAt = withCover ? DateTime.UtcNow : null,
        });
        db.SaveChanges();
    }

    private IRenderedComponent<PlaylistCoverEditor> RenderEditor(
        bool hasCover, bool custom, bool hasSourceUrl, bool hasSourceCache,
        IReadOnlyList<PlaylistCoverTargetState>? targets = null, bool wasRemoved = false)
    {
        return _ctx.Render<PlaylistCoverEditor>(parameters => parameters
            .Add(editor => editor.PlaylistId, "pl-cover")
            .Add(editor => editor.Name, "Late Night Drive")
            .Add(editor => editor.SourceLabel, "Spotify")
            .Add(editor => editor.HasSourceUrl, hasSourceUrl)
            .Add(editor => editor.HasSourceCache, hasSourceCache)
            .Add(editor => editor.HasCover, hasCover)
            .Add(editor => editor.WasRemoved, wasRemoved)
            .Add(editor => editor.IsCustom, custom)
            .Add(editor => editor.CoverSizeBytes, 184_000)
            .Add(editor => editor.CoverUrl, hasCover ? "/api/playlists/pl-cover/cover?v=1" : null)
            .Add(editor => editor.Targets, targets ?? Array.Empty<PlaylistCoverTargetState>()));
    }

    [Test]
    public void SourceState_ShowsCachedBadge_Actions_AndTargetStatuses()
    {
        var cut = RenderEditor(
            hasCover: true, custom: false, hasSourceUrl: true, hasSourceCache: true,
            targets: new[]
            {
                new PlaylistCoverTargetState("one", "Living Room",
                    PlaylistCoverUploadStatuses.Uploaded, null,
                    DateTime.UtcNow, "v1"),
                new PlaylistCoverTargetState("two", "Bedroom",
                    PlaylistCoverUploadStatuses.Queued, null, null, null),
                new PlaylistCoverTargetState("three", "Den",
                    PlaylistCoverUploadStatuses.Refused, 413, DateTime.UtcNow, "v1"),
            });

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Source cover"));
            Assert.That(cut.Markup, Does.Contain("Spotify"));
            Assert.That(cut.Markup, Does.Contain("Cached"));
            Assert.That(cut.Markup, Does.Contain("1200 x 1200 JPEG"));
            Assert.That(cut.Markup, Does.Contain("Replace cover"));
            Assert.That(cut.Markup, Does.Not.Contain("Replace image"),
                "the source state keeps the Replace cover label even when one target refused");
            Assert.That(cut.Markup, Does.Contain("Use source"));
            Assert.That(cut.Markup, Does.Contain("Remove"));
            Assert.That(cut.Markup, Does.Contain("Uploaded"));
            Assert.That(cut.Markup, Does.Contain("Uploads with the next publish"));
            Assert.That(cut.Find("img").GetAttribute("alt"), Is.EqualTo("Late Night Drive"));
            Assert.That(cut.FindAll("button")
                .Single(button => button.TextContent.Trim() == "Use source")
                .HasAttribute("disabled"), Is.True,
                "Use source is a no-op while the source is already active");
        });
    }

    [Test]
    public void CustomState_OffersUseSourceCover()
    {
        var cut = RenderEditor(
            hasCover: true, custom: true, hasSourceUrl: true, hasSourceCache: true);

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Custom cover"));
            Assert.That(cut.Markup, Does.Contain("Custom image. The source cover is still available."));
            Assert.That(cut.Markup, Does.Contain("Use source cover"));
        });
    }

    [Test]
    public void UnavailableState_ShowsTryAgainAndUpload()
    {
        var cut = RenderEditor(
            hasCover: false, custom: false, hasSourceUrl: true, hasSourceCache: false);

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("No cover"));
            Assert.That(cut.Markup, Does.Contain("No image"));
            Assert.That(cut.Markup, Does.Contain(
                "Source cover unavailable. The source image could not be loaded. Add a cover or try again."));
            Assert.That(cut.Markup, Does.Contain("Try again"));
            Assert.That(cut.Markup, Does.Contain("Upload cover"));
        });
    }

    [Test]
    public void NoCoverState_OffersUploadOnly()
    {
        var cut = RenderEditor(
            hasCover: false, custom: false, hasSourceUrl: false, hasSourceCache: false);

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain(
                "No cover yet. Add an image or leave the playlist without one."));
            Assert.That(cut.Markup, Does.Contain("Upload cover"));
            Assert.That(cut.Markup, Does.Not.Contain("Try again"));
        });
    }

    [Test]
    public void RemovedState_ShowsNoCover_AndOnlyUpload()
    {
        var cut = RenderEditor(
            hasCover: false, custom: false, hasSourceUrl: true, hasSourceCache: false,
            wasRemoved: true);

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain(
                "No cover yet. Add an image or leave the playlist without one."));
            Assert.That(cut.Markup, Does.Contain("Upload cover"));
            Assert.That(cut.Markup, Does.Not.Contain("Try again"));
        });
    }

    [Test]
    public void RefusedTarget_ShowsTheStatus_AndRetryQueues()
    {
        var profiles = _ctx.Services.GetRequiredService<MediaServerProfileStore>();
        profiles.SaveAsync(new MediaServerProfile
        {
            Id = "jellyfin-1",
            Name = "Living Room",
            Kind = "Jellyfin",
            BaseUrl = "http://jellyfin:8096",
            ApiKey = "key",
        }).GetAwaiter().GetResult();
        var status = _ctx.Services.GetRequiredService<PlaylistCoverStatusStore>();
        status.MarkRefusedAsync("pl-cover", "jellyfin-1", "Living Room", "v1", 413)
            .GetAwaiter().GetResult();
        var cut = RenderEditor(
            hasCover: true, custom: false, hasSourceUrl: true, hasSourceCache: true,
            targets: new[]
            {
                new PlaylistCoverTargetState("jellyfin-1", "Living Room",
                    PlaylistCoverUploadStatuses.Refused, 413, DateTime.UtcNow, "v1"),
            });

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Refused (413)"));
            Assert.That(cut.Markup, Does.Contain("Retry upload"));
            Assert.That(cut.Markup, Does.Contain("Replace image"));
        });

        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Retry upload").Click();
        var targets = status.GetTargetsAsync("pl-cover").GetAwaiter().GetResult();
        Assert.That(targets.Single().Status, Is.EqualTo(PlaylistCoverUploadStatuses.Queued));
    }

    [Test]
    public void EmptyPlaylist_RendersHeaderCoverTrigger_WithoutBulkyCoverSettingsCard()
    {
        SeedPlaylist();
        using (var db = _factory.CreateDbContext())
        {
            db.Playlists.Single().CoverImageUrl = null;
            db.SaveChanges();
        }

        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(x => x.PlaylistId, "pl-cover"));
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Not.Contain("Jellyfin has no separate cover"),
                "the bulky cover settings card is removed from Playlist setup");
            Assert.That(cut.Find("button.cover-trigger"), Is.Not.Null,
                "header cover tile offers the compact cover menu");
            Assert.That(cut.Markup, Does.Contain("No tracks in this snapshot."));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Upload_FromThePage_StoresACustomCover()
    {
        SeedPlaylist();
        using (var db = _factory.CreateDbContext())
        {
            db.Playlists.Single().CoverImageUrl = null;
            db.SaveChanges();
        }
        using var image = new Image<Rgba32>(400, 400);
        image.Mutate(context => context.BackgroundColor(new Rgba32(20, 120, 130)));
        using var buffer = new MemoryStream();
        image.Save(buffer, new PngEncoder());

        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(x => x.PlaylistId, "pl-cover"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Find("button.cover-trigger"), Is.Not.Null), TimeSpan.FromSeconds(3));

        cut.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>()
            .UploadFiles(InputFileContent.CreateFromBinary(
                buffer.ToArray(), "cover.png", contentType: "image/png"));

        cut.WaitForAssertion(() =>
        {
            using var db = _factory.CreateDbContext();
            var playlist = db.Playlists.Single();
            Assert.That(playlist.CoverIsCustom, Is.True);
            Assert.That(playlist.CoverImagePath, Is.Not.Null);
            Assert.That(File.Exists(playlist.CoverImagePath), Is.True);
        }, TimeSpan.FromSeconds(5));
    }
}
