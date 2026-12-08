using System.Net;
using System.Net.Http.Headers;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace MelodyBridge.Tests.Services;

/// <summary>
/// The cover cache against real SQLite and real image files. Every cache
/// assertion reads the file from disk and the row from a fresh context.
/// </summary>
[TestFixture]
[Category("PlaylistStore")]
public class PlaylistCoverStoreTests
{
    private string _root = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private SettingsStore _settings = null!;
    private MediaServerProfileStore _profiles = null!;
    private PlaylistCoverStatusStore _status = null!;
    private string _cacheDir = null!;

    private sealed class StubHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    [SetUp]
    public async Task Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-cover-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _cacheDir = Path.Combine(_root, "covers");
        _dbPath = Path.Combine(_root, "library.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        _settings = new SettingsStore(_factory);
        _profiles = new MediaServerProfileStore(_settings);
        await _profiles.SaveAsync(new MediaServerProfile
        {
            Id = "jellyfin-1",
            Name = "Living Room",
            Kind = "Jellyfin",
            BaseUrl = "http://jellyfin:8096",
            ApiKey = "key",
        });
        _status = new PlaylistCoverStatusStore(_factory, _profiles);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private PlaylistCoverStore Store(Func<HttpRequestMessage, HttpResponseMessage>? respond = null)
        => new(_factory,
            new HttpClient(new StubHandler(respond ?? (_ => new HttpResponseMessage(HttpStatusCode.NotFound)))),
            new PlaylistCoverStoreOptions(_cacheDir),
            _status,
            new DataChangeTracker(),
            NullLogger<PlaylistCoverStore>.Instance);

    private void Seed(string? sourceUrl = "https://image.test/cover.png",
        string? coverPath = null, bool custom = false, DateTime? updated = null)
    {
        using var db = _factory.CreateDbContext();
        db.Playlists.Add(new PlaylistEntity
        {
            Id = "pl-cover",
            Name = "Late Night Drive",
            SourceUrl = "https://example.com/playlist",
            SourcePlatform = Platform.Spotify,
            CoverImageUrl = sourceUrl,
            CoverImagePath = coverPath,
            CoverIsCustom = custom,
            CoverUpdatedAt = updated,
        });
        db.SaveChanges();
    }

    private static byte[] ImageBytes(int width, int height, string format)
    {
        using var image = new Image<Rgba32>(width, height);
        image.Mutate(context => context.BackgroundColor(new Rgba32(120, 80, 200)));
        using var buffer = new MemoryStream();
        switch (format)
        {
            case "png": image.Save(buffer, new PngEncoder()); break;
            case "webp": image.Save(buffer, new WebpEncoder()); break;
            default: image.Save(buffer, new JpegEncoder { Quality = 90 }); break;
        }
        return buffer.ToArray();
    }

    [Test]
    public async Task Source_IsFetchedOnce_AndStoredAsNormalizedJpeg()
    {
        Seed();
        var bytes = ImageBytes(600, 400, "png");
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes),
        });
        var store = new PlaylistCoverStore(_factory,
            new HttpClient(handler), new PlaylistCoverStoreOptions(_cacheDir),
            _status, new DataChangeTracker(), NullLogger<PlaylistCoverStore>.Instance);

        var first = await store.EnsureSourceCachedAsync("pl-cover");
        var second = await store.EnsureSourceCachedAsync("pl-cover");

        using var db = _factory.CreateDbContext();
        var playlist = db.Playlists.Single();
        Assert.Multiple(() =>
        {
            Assert.That(first.Ok, Is.True, first.Error);
            Assert.That(second.Ok, Is.True);
            Assert.That(handler.Calls, Is.EqualTo(1), "the source is fetched once");
            Assert.That(playlist.CoverImagePath, Is.Not.Null);
            Assert.That(File.Exists(playlist.CoverImagePath), Is.True);
            Assert.That(playlist.CoverIsCustom, Is.False);
            Assert.That(playlist.CoverUpdatedAt, Is.Not.Null);
        });

        using var image = Image.Load(playlist.CoverImagePath!);
        Assert.Multiple(() =>
        {
            Assert.That(image.Width, Is.EqualTo(1200));
            Assert.That(image.Height, Is.EqualTo(1200));
            Assert.That(image.Metadata.ExifProfile, Is.Null);
            Assert.That(image.Metadata.IccProfile, Is.Null);
            Assert.That(image.Metadata.XmpProfile, Is.Null);
        });
    }

    [Test]
    public async Task HtmlSource_LeavesThePlaylistUsable_AndUnavailable()
    {
        Seed();
        var store = Store(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            // A lying image content type must not pass: the bytes are HTML.
            Content = new StringContent(
                "<html>not an image</html>", System.Text.Encoding.UTF8, "image/png"),
        });

        var result = await store.EnsureSourceCachedAsync("pl-cover");

        using var db = _factory.CreateDbContext();
        Assert.Multiple(() =>
        {
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error, Does.Contain("Source cover unavailable"));
            Assert.That(db.Playlists.Single().CoverImagePath, Is.Null);
            Assert.That(Directory.Exists(_cacheDir), Is.False);
        });
    }

    [Test]
    public async Task OversizedSource_IsRefused()
    {
        Seed();
        var tooLarge = new byte[8_000_001];
        var store = Store(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(tooLarge),
        });

        var result = await store.EnsureSourceCachedAsync("pl-cover");

        Assert.That(result.Ok, Is.False);
        Assert.That(result.Error, Does.Contain("too large"));
    }

    [TestCase("jpg")]
    [TestCase("png")]
    [TestCase("webp")]
    public async Task CustomUpload_AcceptsTheThreeFormats_AndNormalizes(string format)
    {
        Seed(sourceUrl: null);
        var store = Store();
        using var input = new MemoryStream(ImageBytes(800, 600, format));

        var result = await store.SaveCustomAsync("pl-cover", input);

        using var db = _factory.CreateDbContext();
        var playlist = db.Playlists.Single();
        Assert.Multiple(() =>
        {
            Assert.That(result.Ok, Is.True, result.Error);
            Assert.That(playlist.CoverIsCustom, Is.True);
            Assert.That(playlist.CoverImagePath, Is.Not.Null);
            Assert.That(File.Exists(playlist.CoverImagePath), Is.True);
        });
        using var image = Image.Load(playlist.CoverImagePath!);
        Assert.Multiple(() =>
        {
            Assert.That(image.Width, Is.EqualTo(1200));
            Assert.That(image.Height, Is.EqualTo(1200));
        });
    }

    [Test]
    public async Task CustomUpload_TooSmall_OrNotAnImage_KeepsTheOldCover()
    {
        var source = ImageBytes(600, 600, "png");
        Seed();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(source),
        });
        var store = new PlaylistCoverStore(_factory, new HttpClient(handler),
            new PlaylistCoverStoreOptions(_cacheDir), _status, new DataChangeTracker(),
            NullLogger<PlaylistCoverStore>.Instance);
        await store.EnsureSourceCachedAsync("pl-cover");
        string oldPath;
        using (var db = _factory.CreateDbContext())
            oldPath = db.Playlists.Single().CoverImagePath!;

        using var small = new MemoryStream(ImageBytes(200, 200, "png"));
        var smallResult = await store.SaveCustomAsync("pl-cover", small);
        using var html = new MemoryStream("<html>broken</html>"u8.ToArray());
        var htmlResult = await store.SaveCustomAsync("pl-cover", html);
        using var oversized = new MemoryStream(new byte[8_000_001]);
        var oversizedResult = await store.SaveCustomAsync("pl-cover", oversized);
        using var tooWide = new MemoryStream(ImageBytes(10001, 300, "png"));
        var wideResult = await store.SaveCustomAsync("pl-cover", tooWide);

        using var check = _factory.CreateDbContext();
        Assert.Multiple(() =>
        {
            Assert.That(smallResult.Ok, Is.False);
            Assert.That(smallResult.Error, Does.Contain("300 x 300"));
            Assert.That(htmlResult.Ok, Is.False);
            Assert.That(htmlResult.Error, Does.Contain("not a JPG, PNG or WebP"));
            Assert.That(oversizedResult.Ok, Is.False);
            Assert.That(oversizedResult.Error, Does.Contain("8 MB"));
            Assert.That(wideResult.Ok, Is.False);
            Assert.That(wideResult.Error, Does.Contain("10000"));
            Assert.That(check.Playlists.Single().CoverImagePath, Is.EqualTo(oldPath));
            Assert.That(File.Exists(oldPath), Is.True);
        });
    }

    [Test]
    public async Task FailedSource_CanBeRetried()
    {
        Seed();
        var calls = 0;
        var store = Store(_ =>
        {
            calls++;
            return calls == 1
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(ImageBytes(600, 600, "png")),
                };
        });

        var first = await store.EnsureSourceCachedAsync("pl-cover");
        var second = await store.EnsureSourceCachedAsync("pl-cover", force: true);

        using var db = _factory.CreateDbContext();
        Assert.Multiple(() =>
        {
            Assert.That(first.Ok, Is.False);
            Assert.That(second.Ok, Is.True);
            Assert.That(calls, Is.EqualTo(2));
            Assert.That(File.Exists(db.Playlists.Single().CoverImagePath), Is.True);
        });
    }

    [Test]
    public async Task CustomThenUseSource_RestoresTheSourceCache()
    {
        Seed();
        var store = Store(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(ImageBytes(600, 600, "png")),
        });
        await store.EnsureSourceCachedAsync("pl-cover");
        using (var custom = new MemoryStream(ImageBytes(600, 600, "jpg")))
            await store.SaveCustomAsync("pl-cover", custom);

        var used = await store.UseSourceAsync("pl-cover");

        using var db = _factory.CreateDbContext();
        var playlist = db.Playlists.Single();
        Assert.Multiple(() =>
        {
            Assert.That(used.Ok, Is.True);
            Assert.That(playlist.CoverIsCustom, Is.False);
            Assert.That(playlist.CoverImagePath, Is.EqualTo(store.SourcePath("pl-cover")));
            Assert.That(File.Exists(playlist.CoverImagePath), Is.True);
        });
    }

    [Test]
    public async Task Remove_DeletesLocalFiles_AndQueuesTheNextPublish()
    {
        Seed();
        var store = Store(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(ImageBytes(600, 600, "png")),
        });
        await store.EnsureSourceCachedAsync("pl-cover");
        await _status.MarkUploadedAsync("pl-cover", "jellyfin-1", "Living Room",
            "old-version");

        await store.RemoveAsync("pl-cover");

        using var db = _factory.CreateDbContext();
        var playlist = db.Playlists.Single();
        var targets = await _status.GetTargetsAsync("pl-cover");
        Assert.Multiple(() =>
        {
            Assert.That(playlist.CoverImagePath, Is.Null);
            Assert.That(playlist.CoverIsCustom, Is.False);
            Assert.That(playlist.CoverUpdatedAt, Is.Not.Null);
            Assert.That(File.Exists(store.SourcePath("pl-cover")), Is.False);
            Assert.That(File.Exists(store.CustomPath("pl-cover")), Is.False);
            Assert.That(targets.Single().Status, Is.EqualTo(PlaylistCoverUploadStatuses.Queued));
        });
    }

    [Test]
    public async Task ReadActive_RefusesAPathOutsideTheCacheRoot()
    {
        var outside = Path.Combine(_root, "outside.jpg");
        File.WriteAllBytes(outside, ImageBytes(600, 600, "jpg"));
        Seed(coverPath: outside);
        var store = Store();

        var bytes = await store.ReadActiveAsync("pl-cover");

        Assert.That(bytes, Is.Null);
    }

    [Test]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task CoverDeleteFailure_IsReportedInFailedPaths()
    {
        Seed();
        var store = Store();
        var source = store.SourcePath("pl-cover");
        Directory.CreateDirectory(_cacheDir);
        File.WriteAllBytes(source, ImageBytes(600, 600, "jpg"));
        using (var db = _factory.CreateDbContext())
        {
            var playlist = db.Playlists.Single();
            playlist.CoverImagePath = source;
            playlist.CoverUpdatedAt = DateTime.UtcNow;
            db.SaveChanges();
        }
        File.SetUnixFileMode(_cacheDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var deletion = new PlaylistDeletionService(
                _factory, _settings, new HardLinkService(),
                logger: NullLogger<PlaylistDeletionService>.Instance, covers: store);
            var result = await deletion.DeleteAsync(
                "pl-cover", new PlaylistDeleteOptions(false, false));

            Assert.Multiple(() =>
            {
                Assert.That(result.Removed, Is.True);
                Assert.That(result.FailedPaths, Does.Contain(source),
                    "a local cover that cannot be removed is reported");
                Assert.That(File.Exists(source), Is.True);
            });
        }
        finally
        {
            File.SetUnixFileMode(_cacheDir,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task Delete_RemovesCoverFilesAndUploadRows_ButNotThePlaylistRowOfAnotherServer()
    {
        Seed();
        var store = Store(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(ImageBytes(600, 600, "png")),
        });
        await store.EnsureSourceCachedAsync("pl-cover");
        await _status.MarkUploadedAsync("pl-cover", "jellyfin-1", "Living Room", "v1");
        using (var db = _factory.CreateDbContext())
        {
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "mb-1", Title = "Song",
                PlaylistEntityId = "pl-cover", DownloadStatus = "pending",
            });
            db.SaveChanges();
        }
        var deletion = new PlaylistDeletionService(
            _factory, _settings, new HardLinkService(),
            logger: NullLogger<PlaylistDeletionService>.Instance, covers: store);

        var result = await deletion.DeleteAsync(
            "pl-cover", new PlaylistDeleteOptions(false, false));

        using var check = _factory.CreateDbContext();
        Assert.Multiple(() =>
        {
            Assert.That(result.Removed, Is.True);
            Assert.That(check.Playlists.Count(), Is.Zero);
            Assert.That(check.PlaylistCoverUploads.Count(), Is.Zero);
            Assert.That(File.Exists(store.SourcePath("pl-cover")), Is.False);
            Assert.That(File.Exists(store.CustomPath("pl-cover")), Is.False);
        });
    }
}
