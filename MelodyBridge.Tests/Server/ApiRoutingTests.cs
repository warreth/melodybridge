using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MelodyBridge.Tests.Server;

/// <summary>
/// The real HTTP pipeline: unknown API routes stay JSON, wrong methods
/// return 405, /api/v1 endpoints and /api/logs/export answer without API
/// keys, and removed credential-exchange routes return JSON 404.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ApiRoutingTests
{
    private string _dbPath = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string? _previousDb;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _previousDb = Environment.GetEnvironmentVariable("MELODYBRIDGE_DB");
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-routing-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("MELODYBRIDGE_DB", _dbPath);
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        Environment.SetEnvironmentVariable("MELODYBRIDGE_DB", _previousDb);
        try { File.Delete(_dbPath); } catch { }
        try { File.Delete(_dbPath + "-wal"); } catch { }
        try { File.Delete(_dbPath + "-shm"); } catch { }
    }

    [Test]
    public async Task Health_WorksWithoutApiKey()
    {
        var response = await _client.GetAsync("/api/v1/health");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(body, Does.Contain("\"status\":\"ok\""));
            Assert.That(body, Does.Not.Contain("shared_connections"));
        });
    }

    [Test]
    public async Task ConnectionsDefault_IsRemovedAndReturnsJsonNotFound()
    {
        var response = await _client.GetAsync("/api/v1/connections/default");

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(response.Content.Headers.ContentType?.MediaType,
                Is.EqualTo("application/json"));
        });
    }

    [Test]
    public async Task UnknownApiRoute_IsJsonNotFound()
    {
        var response = await _client.GetAsync("/api/v1/does-not-exist");

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(response.Content.Headers.ContentType?.MediaType,
                Is.EqualTo("application/json"));
            Assert.That(response.Content.ReadAsStringAsync().Result,
                Does.Contain("not found"));
        });
    }

    [Test]
    public async Task WrongMethodOnKnownApiRoute_IsJsonMethodNotAllowed()
    {
        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/health");
        var response = await _client.SendAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
            Assert.That(response.Content.Headers.ContentType?.MediaType,
                Is.EqualTo("application/json"));
        });
    }

    [Test]
    public async Task LogExport_WorksWithoutApiKey()
    {
        var response = await _client.GetAsync("/api/logs/export");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task PlaylistsAndDownloadStatus_WorkWithoutApiKey()
    {
        var playlistsResp = await _client.GetAsync("/api/v1/playlists");
        var playlistsBody = await playlistsResp.Content.ReadAsStringAsync();

        var downloadsStatusResp = await _client.GetAsync("/api/v1/downloads/status");
        var downloadsStatusBody = await downloadsStatusResp.Content.ReadAsStringAsync();

        var requestsStatusResp = await _client.GetAsync("/api/v1/requests/status");
        var requestsStatusBody = await requestsStatusResp.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(playlistsResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(playlistsBody, Does.Contain("\"is_system_downloads\":true"));
            Assert.That(playlistsBody, Does.Contain("\"is_system_liked\":true"));
            Assert.That(downloadsStatusResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(downloadsStatusBody, Does.Contain("\"summary\""));
            Assert.That(downloadsStatusBody, Does.Contain("\"items\""));
            Assert.That(requestsStatusResp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(requestsStatusBody, Does.Contain("\"items\""));
        });
    }
}
