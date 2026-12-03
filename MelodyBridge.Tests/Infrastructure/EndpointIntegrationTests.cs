using System.Net;
using System.Text;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.FlacMusic;
using MelodyBridge.Infrastructure.Rhythmax;
using MelodyBridge.Infrastructure.SearchProviders;
using MelodyBridge.Infrastructure.Tidal;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// Proves the community plugins actually read the manifest instead of only
/// having a catalog beside them. Each test points one plugin at a mirror
/// and looks at the request it makes.
/// </summary>
[TestFixture]
public class EndpointIntegrationTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(Respond(request));
        }
    }

    private sealed class FixedCatalog : IEndpointCatalog
    {
        private readonly Dictionary<(string, string), string> _values;

        public FixedCatalog(params (string Plugin, string Key, string Value)[] values)
        {
            _values = values.ToDictionary(v => (v.Plugin, v.Key), v => v.Value);
        }

        public Task<string> ResolveAsync(
            string pluginId, string key, string fallback, CancellationToken ct = default)
            => Task.FromResult(_values.GetValueOrDefault((pluginId, key), fallback));

        public EndpointManifestStatus Status => new(
            EndpointManifestSource.Remote, null, null, null, _values.Count);

        public Task<EndpointRefreshResult> RefreshAsync(CancellationToken ct = default)
            => Task.FromResult(new EndpointRefreshResult(false, null));
    }

    private sealed class StubSolver : IChallengeSolver
    {
        public Task<bool> IsAvailableAsync(CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<CloudflareCredentials?> SolveAsync(
            string url, CancellationToken ct = default)
            => Task.FromResult<CloudflareCredentials?>(
                new CloudflareCredentials("cf_clearance=test", "test-agent"));
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    [Test]
    public async Task Rhythmax_UsesTheManifestBaseUrl()
    {
        var handler = new RecordingHandler
        {
            Respond = _ => Json("""{"status":"FULL","active":1}"""),
        };
        var catalog = new FixedCatalog(
            ("rhythmax", "base_url", "https://rhythmax-mirror.example"));
        var downloader = new RhythmaxDownloader(
            new RhythmaxClient(new HttpClient(handler), "https://built-in.example",
                NullLogger<RhythmaxClient>.Instance),
            new StubPluginConfig(),
            NullLogger<RhythmaxDownloader>.Instance,
            catalog);

        var available = await downloader.IsAvailableAsync();

        Assert.Multiple(() =>
        {
            Assert.That(available, Is.True);
            Assert.That(handler.Requests.Single().ToString(),
                Is.EqualTo("https://rhythmax-mirror.example/health"));
        });
    }

    [Test]
    public async Task Monochrome_UsesTheManifestBaseUrl()
    {
        var handler = new RecordingHandler();
        var catalog = new FixedCatalog(
            ("monochrome", "base_url", "https://monochrome-mirror.example"));
        var provider = new MonochromeSearchProvider(
            new HttpClient(handler),
            new StubPluginConfig(),
            NullLogger<MonochromeSearchProvider>.Instance,
            catalog);

        await provider.SearchAsync("monochrome",
            new TrackQuery("Daft Punk", "One More Time", DownloadQuality.Any));

        Assert.That(handler.Requests.Single().ToString(),
            Does.StartWith("https://monochrome-mirror.example/search/tracks?"));
    }

    [Test]
    public async Task FlacMusic_UsesTheManifestBaseUrl()
    {
        var catalog = new FixedCatalog(
            ("flacmusic", "base_url", "https://flac-mirror.example"));
        var session = new FlacMusicSession(
            new FlacMusicClient(new HttpClient(new RecordingHandler()),
                NullLogger<FlacMusicClient>.Instance),
            new StubPluginConfig(),
            NullLogger<FlacMusicSession>.Instance,
            catalog);

        var baseUrl = await session.BaseUrlAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(baseUrl, Is.EqualTo("https://flac-mirror.example"));
            Assert.That(session.Client.BaseUrl, Is.EqualTo("https://flac-mirror.example"));
        });
    }

    [Test]
    public async Task Lucida_UsesTheManifestBaseAndWorkerDomain()
    {
        var catalog = new FixedCatalog(
            ("lucida", "base_url", "https://lucida-mirror.example"),
            ("lucida", "server_domain", "workers.example"));
        var session = new LucidaSession(
            new HttpClient(new RecordingHandler()),
            new StubSolver(),
            NullLogger<LucidaSession>.Instance,
            new StubPluginConfig(),
            catalog);

        await session.BaseUrlAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(session.CurrentBaseUrl, Is.EqualTo("https://lucida-mirror.example"));
            Assert.That(session.CurrentServerDomain, Is.EqualTo("workers.example"));
        });
    }

    [Test]
    public async Task TidalPublic_UsesTheManifestTokenUrl()
    {
        var handler = new RecordingHandler
        {
            Respond = request => request.RequestUri!.Host == "token-mirror.example"
                ? Json("""{"access_token":"test","expires_in":3600}""")
                : new HttpResponseMessage(HttpStatusCode.Unauthorized),
        };
        var catalog = new FixedCatalog(
            ("tidal-public", "token_url", "https://token-mirror.example/token"));
        var client = new TidalPublicCatalog(
            new HttpClient(handler), NullLogger<TidalPublicCatalog>.Instance,
            new StubPluginConfig(), catalog);

        await client.SearchByIsrcAsync("GBDUW0000053", "US");

        Assert.That(handler.Requests.First().ToString(),
            Is.EqualTo("https://token-mirror.example/token"));
    }
}
