using System.Net;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// The Jellyfin cover upload keeps the playlist publish best effort while
/// recording a real per-target result. The HTTP layer is scripted, the
/// database and JPEG are real.
/// </summary>
[TestFixture]
[Category("MediaServer")]
public class JellyfinCoverUploadTests
{
    private string _root = null!;
    private TestSqliteFactory _factory = null!;
    private PlaylistCoverStatusStore _status = null!;

    private sealed class FixedSettings : IJellyfinSettings
    {
        public Task<string> GetBaseUrlAsync(CancellationToken ct = default) => Task.FromResult("http://jellyfin:8096");
        public Task<string> GetApiKeyAsync(CancellationToken ct = default) => Task.FromResult("test-key");
        public Task<string?> GetUserIdAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
    }

    [SetUp]
    public async Task Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-cover-jelly-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        var dbPath = Path.Combine(_root, "library.db");
        _factory = new TestSqliteFactory(dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        var settings = new SettingsStore(_factory);
        var profiles = new MediaServerProfileStore(settings);
        await profiles.SaveAsync(new MediaServerProfile
        {
            Id = "jellyfin-1",
            Name = "Living Room",
            Kind = "Jellyfin",
            BaseUrl = "http://jellyfin:8096",
            ApiKey = "test-key",
        });
        _status = new PlaylistCoverStatusStore(_factory, profiles);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private string CoverFile()
    {
        var path = Path.Combine(_root, "cover.jpg");
        using var image = new Image<Rgba32>(1200, 1200);
        image.Mutate(context => context.BackgroundColor(new Rgba32(30, 140, 150)));
        image.Save(path, new JpegEncoder { Quality = 90 });
        return path;
    }

    [Test]
    public async Task Upload_SendsBase64Jpeg_AndStoresUploadedThenRefused()
    {
        var cover = CoverFile();
        var expected = await File.ReadAllBytesAsync(cover);
        var calls = 0;
        string? contentType = null;
        string? body = null;
        var mock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                contentType = request.Content?.Headers.ContentType?.MediaType;
                body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            })
            .ReturnsAsync(() =>
            {
                calls++;
                return calls == 1
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    : new HttpResponseMessage(HttpStatusCode.RequestEntityTooLarge);
            });
        var sync = new JellyfinSync(
            new HttpClient(mock.Object),
            NullLogger<JellyfinSync>.Instance,
            new FixedSettings(),
            _status);
        var connection = new MediaServerConnection(
            "http://jellyfin:8096", "test-key", null, "jellyfin-1", "Living Room");
        var playlist = new Playlist
        {
            Id = "pl-cover",
            Name = "Late Night Drive",
            CoverImagePath = cover,
            CoverVersion = "v1",
        };

        await sync.UploadPlaylistCoverAsync(
            "http://jellyfin:8096", "test-key", "jellyfin-item", playlist, connection,
            CancellationToken.None);
        var afterOk = await _status.GetTargetsAsync("pl-cover");

        playlist.CoverVersion = "v2";
        await sync.UploadPlaylistCoverAsync(
            "http://jellyfin:8096", "test-key", "jellyfin-item", playlist, connection,
            CancellationToken.None);
        var afterRefused = await _status.GetTargetsAsync("pl-cover");

        Assert.Multiple(() =>
        {
            Assert.That(contentType, Is.EqualTo("image/jpeg"));
            Assert.That(Convert.FromBase64String(body!), Is.EqualTo(expected),
                "Jellyfin receives the normalized bytes as base64");
            Assert.That(afterOk.Single().Status, Is.EqualTo(PlaylistCoverUploadStatuses.Uploaded));
            Assert.That(afterRefused.Single().Status, Is.EqualTo(PlaylistCoverUploadStatuses.Refused));
            Assert.That(afterRefused.Single().HttpStatus, Is.EqualTo(413));
        });
    }

    [Test]
    public async Task MissingLocalCover_MarksNotPublished_AndDoesNotFail()
    {
        var mock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        var sync = new JellyfinSync(
            new HttpClient(mock.Object),
            NullLogger<JellyfinSync>.Instance,
            new FixedSettings(),
            _status);
        var connection = new MediaServerConnection(
            "http://jellyfin:8096", "test-key", null, "jellyfin-1", "Living Room");
        var playlist = new Playlist
        {
            Id = "pl-cover",
            Name = "Late Night Drive",
            CoverImagePath = Path.Combine(_root, "missing.jpg"),
        };

        await sync.UploadPlaylistCoverAsync(
            "http://jellyfin:8096", "test-key", "jellyfin-item", playlist, connection,
            CancellationToken.None);

        var targets = await _status.GetTargetsAsync("pl-cover");
        Assert.That(targets.Single().Status,
            Is.EqualTo(PlaylistCoverUploadStatuses.NotPublished));
    }

    [Test]
    public async Task RemovedCover_SendsDeletePrimaryImage_AndDistinctKeysUploadSeparately()
    {
        var cover = CoverFile();
        var sentMethods = new List<(HttpMethod Method, string Url)>();
        var mock = new Mock<HttpMessageHandler>(MockBehavior.Strict);
        mock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((request, _) =>
            {
                sentMethods.Add((request.Method, request.RequestUri!.PathAndQuery));
            })
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.NoContent));
        var sync = new JellyfinSync(
            new HttpClient(mock.Object),
            NullLogger<JellyfinSync>.Instance,
            new FixedSettings(),
            _status);
        var connection = new MediaServerConnection(
            "http://jellyfin:8096", "test-key", null, "jellyfin-1", "Living Room");

        // Two distinct playlists/variants on the same server both upload their covers.
        var p = new Playlist { Id = "pl-cover", Name = "Chill", CoverImagePath = cover, CoverVersion = "v1" };
        await sync.UploadPlaylistCoverAsync("http://jellyfin:8096", "test-key", "item-a", p, connection, CancellationToken.None);
        await sync.UploadPlaylistCoverAsync("http://jellyfin:8096", "test-key", "item-b", p, connection, CancellationToken.None);

        // Removing the local cover sends DELETE /Images/Primary on publish.
        p.CoverImagePath = null;
        p.CoverVersion = "v-removed";
        await sync.UploadPlaylistCoverAsync("http://jellyfin:8096", "test-key", "item-a", p, connection, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(sentMethods.Count(x => x.Method == HttpMethod.Post && x.Url.Contains("item-a")), Is.EqualTo(1));
            Assert.That(sentMethods.Count(x => x.Method == HttpMethod.Post && x.Url.Contains("item-b")), Is.EqualTo(1));
            Assert.That(sentMethods.Count(x => x.Method == HttpMethod.Delete && x.Url.Contains("/Items/item-a/Images/Primary")), Is.EqualTo(1));
        });
    }
}
