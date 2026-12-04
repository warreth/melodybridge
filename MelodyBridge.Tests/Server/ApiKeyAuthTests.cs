using System.Net;
using System.Net.Http.Headers;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MelodyBridge.Tests.Server;

/// <summary>
/// The v1 auth gate over real HTTP: no key, a wrong key and both accepted
/// header forms. The probe controller uses the same attribute and route
/// prefix as the API.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ApiKeyAuthTests
{
    private string _dbPath = null!;
    private WebApplication _app = null!;
    private string? _previousEnvironment;

    [SetUp]
    public async Task Setup()
    {
        _previousEnvironment = Environment.GetEnvironmentVariable(ApiKeyStore.EnvironmentVariable);
        Environment.SetEnvironmentVariable(ApiKeyStore.EnvironmentVariable, null);

        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-auth-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddDbContextFactory<MelodyBridgeDbContext>(options =>
            options.UseSqlite($"Data Source={_dbPath};Pooling=False"));
        var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();
        var settings = new SettingsStore(factory);
        await settings.SetAsync(ApiKeyStore.SettingKey, "secret-key");

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers().AddApplicationPart(typeof(ApiKeyProbeController).Assembly);
        builder.Services.AddSingleton(new ApiKeyStore(settings));
        _app = builder.Build();
        _app.MapControllers();
        await _app.StartAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        Environment.SetEnvironmentVariable(ApiKeyStore.EnvironmentVariable, _previousEnvironment);
        await _app.DisposeAsync();
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    [Test]
    public async Task MissingWrongAndAcceptedKeys_ReturnExpectedStatus()
    {
        using var client = _app.GetTestClient();

        var missing = await client.GetAsync("/api/v1/probe");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        using (var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/v1/probe"))
        {
            wrong.Headers.Add("X-Api-Key", "wrong");
            var response = await client.SendAsync(wrong);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }

        using (var header = new HttpRequestMessage(HttpMethod.Get, "/api/v1/probe"))
        {
            header.Headers.Add("X-Api-Key", "secret-key");
            var response = await client.SendAsync(header);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }

        using (var bearer = new HttpRequestMessage(HttpMethod.Get, "/api/v1/probe"))
        {
            bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "secret-key");
            var response = await client.SendAsync(bearer);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
    }

    [Test]
    public async Task EnvironmentKey_WinsOverTheStoredKey()
    {
        Environment.SetEnvironmentVariable(ApiKeyStore.EnvironmentVariable, "docker-key");
        using var client = _app.GetTestClient();

        using (var stored = new HttpRequestMessage(HttpMethod.Get, "/api/v1/probe"))
        {
            stored.Headers.Add("X-Api-Key", "secret-key");
            var response = await client.SendAsync(stored);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized),
                "the compose-managed key is the active key");
        }

        using (var environment = new HttpRequestMessage(HttpMethod.Get, "/api/v1/probe"))
        {
            environment.Headers.Add("X-Api-Key", "docker-key");
            var response = await client.SendAsync(environment);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
    }
}

[ApiController]
[Route("api/v1/probe")]
[ApiKeyAuth]
public sealed class ApiKeyProbeController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => Ok(new { ok = true });
}
