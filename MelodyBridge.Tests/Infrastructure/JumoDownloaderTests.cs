using System.Net;
using System.Text;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Jumo;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// Jumo plugin tests: parsing of live-shaped responses (search items,
/// track and album ids, descriptor manifests, source identifiers) plus an
/// offline download run against a stubbed service, covering album paging
/// and the stream write path end to end. No network access needed.
/// </summary>
[TestFixture]
public class JumoDownloaderTests
{
    private readonly List<string> _tempDirs = new();

    [TearDown]
    public void TearDown()
    {
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
        _tempDirs.Clear();
    }

    private string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mb-jumo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    [Test]
    public void ParseManifest_ReadsTheStreamDescriptor()
    {
        const string json = """
        {
          "track_id": "9140024",
          "previewDetected": false,
          "qb": {
            "track_id": "9140024", "format_id": "27", "effective_format": "7", "region": "CA",
            "duration": 274.4, "n_segments": 28, "preview": false,
            "content_key": "327e101a8c4db79b17f5d57b501021ae",
            "url_template": "https://streaming-qobuz-sec.akamaized.net/file?uid=1&eid=2&s=$SEGMENT$&hmac=abc",
            "container": "flac",
            "segmentProxyUrl": "https://jumo-dl.pages.dev/ygbxgtasashrkcylu?p=xyz"
          }
        }
        """;

        var manifest = JumoDownloader.ParseManifest(json);

        Assert.That(manifest, Is.Not.Null);
        Assert.That(manifest!.EffectiveFormat, Is.EqualTo("7"));
        Assert.That(manifest.SegmentCount, Is.EqualTo(28));
        Assert.That(manifest.Preview, Is.False);
        Assert.That(manifest.ContentKey, Has.Length.EqualTo(32));
        Assert.That(manifest.UrlTemplate, Does.Contain("$SEGMENT$"));
    }

    [Test]
    public void ParseManifest_PreviewStream_IsFlagged()
    {
        const string json = """
        { "qb": { "effective_format": "5", "container": "mp3", "preview": true,
          "content_key": "00112233445566778899aabbccddeeff",
          "url_template": "https://example.com/$SEGMENT$", "n_segments": 2 } }
        """;

        Assert.That(JumoDownloader.ParseManifest(json)!.Preview, Is.True);
    }

    [Test]
    public void ConfigFields_OfferRegionAndFlacQuality()
    {
        var downloader = new JumoDownloader(
            new JumoClient(new HttpClient(new UnusedHandler()), Microsoft.Extensions.Logging.Abstractions.NullLogger<JumoClient>.Instance),
            new StubPluginConfig(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<JumoDownloader>.Instance);

        Assert.That(downloader.Id, Is.EqualTo("jumo"));
        Assert.That(downloader.ConfigFields.Any(f => f.Key == JumoDownloader.RegionKey), Is.True);

        var quality = downloader.ConfigFields.Single(f => f.Key == JumoDownloader.FlacQualityKey);
        Assert.That(quality.Options, Is.Not.Null);
        Assert.That(quality.Options!.Select(o => o.Value), Is.EqualTo(new[] { "6", "7", "27" }));
    }

    [Test]
    public void Caps_DeclareLosslessAndMp3()
    {
        Assert.That(JumoDownloader.Caps.SupportsLossless, Is.True);
        Assert.That(JumoDownloader.Caps.ServesControlled(new DownloadQuality(AudioFormat.Flac)), Is.True);
        Assert.That(JumoDownloader.Caps.ServesControlled(new DownloadQuality(AudioFormat.Mp3, 320, 320)), Is.True);
        Assert.That(JumoDownloader.Caps.ServesControlled(new DownloadQuality(AudioFormat.Opus)), Is.False);
    }

    [Test]
    public async Task DownloadAsync_PagesThroughTheAlbum_WritesTheDecryptedFlac()
    {
        // The wanted track sits on the second album page; the first page
        // must not satisfy the lookup. The descriptor and the "CDN" are
        // served by the stub, so the whole write path runs for real.
        var handler = new StubJumoHandler();
        var downloader = new JumoDownloader(
            new JumoClient(new HttpClient(handler), Microsoft.Extensions.Logging.Abstractions.NullLogger<JumoClient>.Instance),
            new StubPluginConfig(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<JumoDownloader>.Instance);

        var dir = NewDir();
        var result = await downloader.DownloadAsync(
            "jumo:0886443927087:9140024", dir, "mb-jumo-test", new DownloadQuality(AudioFormat.Flac));

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.FilePath, Does.EndWith(".flac"));
        Assert.That(File.ReadAllBytes(result.FilePath!), Is.EqualTo(JumoFixtures.ExpectedFlac()),
            "the file on disk must be the exact decrypted stream");

        var albumRequests = handler.Requests.Where(r => r.Contains(JumoClient.AlbumPath)).ToList();
        Assert.That(albumRequests, Has.Count.EqualTo(2),
            "the long album must be paged until the track is found");
        Assert.That(albumRequests[0], Does.Contain("track_offset=0"));
        Assert.That(albumRequests[1], Does.Contain("track_offset=2"));
    }

    private static JumoDownloader CreateDownloader(StubJumoHandler handler)
        => new(
            new JumoClient(
                new HttpClient(handler),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<JumoClient>.Instance,
                (_, _) => Task.CompletedTask),
            new StubPluginConfig(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<JumoDownloader>.Instance);

    private static HttpResponseMessage StatusText(int status, string body)
        => new((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain"),
        };

    [Test]
    public async Task DownloadAsync_Descriptor502Once_Then200_Succeeds()
    {
        // The first descriptor answer is a plain gateway error page, as an
        // upstream proxy would send; the retry must fetch a fresh descriptor
        // and complete the download.
        var handler = new StubJumoHandler
        {
            DescriptorResponder = attempt => attempt == 1 ? StatusText(502, "Bad Gateway") : null,
        };
        var downloader = CreateDownloader(handler);

        var dir = NewDir();
        var result = await downloader.DownloadAsync(
            "jumo:0886443927087:9140024", dir, "mb-jumo-test", new DownloadQuality(AudioFormat.Flac));

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(File.Exists(result.FilePath!), Is.True, "the downloaded file must exist on disk");
        Assert.That(File.ReadAllBytes(result.FilePath!), Is.EqualTo(JumoFixtures.ExpectedFlac()));

        var descriptorRequests = handler.Requests.Count(r => r.Contains(JumoClient.FetchPath));
        Assert.That(descriptorRequests, Is.EqualTo(2),
            "one 502 descriptor response, then one successful descriptor request");
    }

    [Test]
    public async Task DownloadAsync_PersistentDescriptor502_FailsAfterBoundedAttempts()
    {
        var handler = new StubJumoHandler
        {
            DescriptorResponder = _ => StatusText(502, "Bad Gateway"),
        };
        var downloader = CreateDownloader(handler);

        var dir = NewDir();
        var result = await downloader.DownloadAsync(
            "jumo:0886443927087:9140024", dir, "mb-jumo-test", new DownloadQuality(AudioFormat.Flac));

        Assert.That(result.Success, Is.False);
        Assert.That(result.ErrorMessage,
            Is.EqualTo("Jumo descriptor for track 9140024 returned HTTP 502"));
        Assert.That(result.FilePath, Is.Null);
        Assert.That(Directory.GetFiles(dir), Is.Empty,
            "no partial file may be left behind after the bounded retries fail");

        var descriptorRequests = handler.Requests.Count(r => r.Contains(JumoClient.FetchPath));
        Assert.That(descriptorRequests, Is.EqualTo(6),
            "the client retry bound is six attempts in total, then the download fails");
    }

    [TestCase(404)]
    [TestCase(400)]
    public async Task DownloadAsync_DescriptorClientError_IsNotRetried(int status)
    {
        var handler = new StubJumoHandler
        {
            DescriptorResponder = _ => StatusText(status, "client error"),
        };
        var downloader = CreateDownloader(handler);

        var dir = NewDir();
        var result = await downloader.DownloadAsync(
            "jumo:0886443927087:9140024", dir, "mb-jumo-test", new DownloadQuality(AudioFormat.Flac));

        Assert.That(result.Success, Is.False);
        Assert.That(result.ErrorMessage,
            Is.EqualTo($"Jumo descriptor for track 9140024 returned HTTP {status}"));
        Assert.That(handler.Requests.Count(r => r.Contains(JumoClient.FetchPath)), Is.EqualTo(1),
            "client errors must not be retried");
    }

    /// <summary>
    /// A stubbed Jumo service: regions, a two-page album, one descriptor
    /// and the fixture segments as the "CDN".
    /// </summary>
    private sealed class StubJumoHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        /// <summary>
        /// Optional descriptor responder keyed by the 1-based descriptor
        /// attempt number. Returning null keeps the default valid descriptor.
        /// </summary>
        public Func<int, HttpResponseMessage?>? DescriptorResponder { get; set; }

        private int _descriptorAttempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);

            if (url.Contains(JumoClient.RegionsPath))
                return Json("""{"regions":[{"code":"CA","available":true}],"default":"CA"}""");

            if (url.Contains(JumoClient.AlbumPath))
            {
                if (url.Contains("track_offset=0"))
                    return Json("""
                    { "tracks": { "total": 60, "items": [
                      { "id": 1, "title": "Other One" },
                      { "id": 2, "title": "Other Two" }
                    ] } }
                    """);
                var fetchUrl = JumoClient.Origin + JumoClient.FetchPath;
                return Json("""
                { "tracks": { "total": 60, "items": [
                  { "id": 9140024, "title": "One More Time",
                    "fetchUrls": { "27": "FETCH_URL?p=test" } }
                ] } }
                """.Replace("FETCH_URL", fetchUrl));
            }

            if (url.Contains(JumoClient.FetchPath))
            {
                _descriptorAttempts++;
                var custom = DescriptorResponder?.Invoke(_descriptorAttempts);
                return custom is not null
                    ? Task.FromResult(custom)
                    : Json(JumoFixtures.DescriptorJson());
            }

            if (url.Contains("cdn.melodybridge.test/seg"))
            {
                var index = url[(url.IndexOf("i=", StringComparison.Ordinal) + 2)..];
                var bytes = index switch
                {
                    "0" => JumoFixtures.Init(),
                    "1" => JumoFixtures.MediaSegments()[0],
                    "2" => JumoFixtures.MediaSegments()[1],
                    _ => throw new InvalidOperationException("unexpected segment " + index),
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        }

        private static Task<HttpResponseMessage> Json(string body)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class UnusedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => throw new InvalidOperationException("no HTTP expected in this test");
    }
}
