using System.Net;
using System.Net.Http.Headers;
using MelodyBridge.Server.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace MelodyBridge.Tests.Server;

/// <summary>
/// The real HTTP pipeline: unknown API routes stay JSON, wrong methods
/// return 405, and the log export uses the same key gate as /api/v1.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ApiRoutingTests
{
    private string _dbPath = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string? _previousDb;
    private string? _previousKey;

    [SetUp]
    public void SetUp()
    {
        _previousDb = Environment.GetEnvironmentVariable("MELODYBRIDGE_DB");
        _previousKey = Environment.GetEnvironmentVariable(ApiKeyStore.EnvironmentVariable);
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-routing-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("MELODYBRIDGE_DB", _dbPath);
        Environment.SetEnvironmentVariable(ApiKeyStore.EnvironmentVariable, "route-key");
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Development"));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
    }

    [TearDown]
    public async Task TearDown()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        Environment.SetEnvironmentVariable("MELODYBRIDGE_DB", _previousDb);
        Environment.SetEnvironmentVariable(ApiKeyStore.EnvironmentVariable, _previousKey);
        try { File.Delete(_dbPath); } catch { }
        try { File.Delete(_dbPath + "-wal"); } catch { }
        try { File.Delete(_dbPath + "-shm"); } catch { }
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
        request.Headers.Add("X-Api-Key", "route-key");
        var response = await _client.SendAsync(request);

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.MethodNotAllowed));
            Assert.That(response.Content.Headers.ContentType?.MediaType,
                Is.EqualTo("application/json"));
        });
    }

    [Test]
    public async Task LogExport_RequiresTheApiKey()
    {
        var unauthorized = await _client.GetAsync("/api/logs/export");
        Assert.That(unauthorized.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using var authorized = new HttpRequestMessage(HttpMethod.Get, "/api/logs/export");
        authorized.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "route-key");
        var response = await _client.SendAsync(authorized);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }
}
