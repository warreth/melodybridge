using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Endpoints;
using MelodyBridge.Infrastructure.Jumo;
using MelodyBridge.Infrastructure.SearchProviders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// The signed endpoint manifest: verification, last-known-good caching,
/// user precedence and the values this repository ships. The tests sign
/// with a throwaway key through the catalog's test seam; the committed
/// file is checked against the embedded production key.
/// </summary>
[TestFixture]
public class EndpointCatalogTests
{
    private string _dbPath = null!;
    private TestSqliteFactory _db = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-endpoints-{Guid.NewGuid():N}.db");
        _db = new TestSqliteFactory(_dbPath);
        using var db = _db.CreateDbContext();
        db.Database.EnsureCreated();
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            try { File.Delete(_dbPath + suffix); } catch { /* best effort */ }
    }

    private sealed class StubHandler : HttpMessageHandler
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

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
            => throw new HttpRequestException("offline");
    }

    private EndpointCatalog CreateCatalog(
        HttpMessageHandler handler, ECDsa key)
        => new(
            new HttpClient(handler),
            _db,
            NullLogger<EndpointCatalog>.Instance,
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()));

    private static byte[] SignManifest(string json, ECDsa key)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var signature = key.SignData(
            payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = 1,
            algorithm = "ECDSA-P256-SHA256",
            keyId = "test",
            payload = Convert.ToBase64String(payload),
            signature = Convert.ToBase64String(signature),
        });
    }

    private static HttpResponseMessage SignedResponse(string json, ECDsa key)
        => new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(SignManifest(json, key)),
        };

    private static string Manifest(string plugin, string key, string value)
        => JsonSerializer.Serialize(new
        {
            schema = 1,
            updated = "2026-12-03T17:30:00Z",
            plugins = new Dictionary<string, Dictionary<string, string>>
            {
                [plugin] = new() { [key] = value },
            },
        });

    [Test]
    public async Task ResolveAsync_WithoutAManifest_ReturnsTheFallback()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var catalog = CreateCatalog(new StubHandler(), key);

        var value = await catalog.ResolveAsync(
            "a-plugin-from-the-future", "base_url", "https://default.example");

        Assert.Multiple(() =>
        {
            Assert.That(value, Is.EqualTo("https://default.example"));
            Assert.That(catalog.Status.Source, Is.EqualTo(EndpointManifestSource.Bundled));
        });
    }

    [Test]
    public async Task RefreshAsync_AppliesASignedManifest_AndCachesIt()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var json = """
            {
              "schema": 1,
              "updated": "2026-12-03T17:30:00Z",
              "plugins": {
                "jumo": { "search_path": "/new-search" },
                "a-plugin-from-the-future": { "base_url": "https://future.example" }
              }
            }
            """;
        var catalog = CreateCatalog(new StubHandler
        {
            Respond = _ => SignedResponse(json, key),
        }, key);

        var result = await catalog.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Error, Is.Null);
            Assert.That(result.Changed, Is.True);
            Assert.That(catalog.Status.Source, Is.EqualTo(EndpointManifestSource.Remote));
            Assert.That(catalog.Status.PluginCount, Is.EqualTo(2));
        });
        Assert.That(await catalog.ResolveAsync("jumo", "search_path", "/old"),
            Is.EqualTo("/new-search"));
        Assert.That(await catalog.ResolveAsync(
                "a-plugin-from-the-future", "base_url", "https://default.example"),
            Is.EqualTo("https://future.example"));

        // A fresh process must read the same verified copy from SQLite.
        var restarted = CreateCatalog(new ThrowingHandler(), key);
        Assert.That(await restarted.ResolveAsync("jumo", "search_path", "/old"),
            Is.EqualTo("/new-search"));
        Assert.That(restarted.Status.Source, Is.EqualTo(EndpointManifestSource.Cache));
    }

    [Test]
    public async Task RefreshAsync_RejectsATamperedPayload_AndKeepsTheLastKnownGood()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var handler = new StubHandler { Respond = _ => SignedResponse(Manifest("jumo", "search_path", "/good"), key) };
        var catalog = CreateCatalog(handler, key);
        Assert.That((await catalog.RefreshAsync()).Error, Is.Null);

        // Same signature, different payload: the one change an attacker
        // could make without the private key.
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        handler.Respond = _ => SignedResponse(Manifest("jumo", "search_path", "/evil"), other);

        var result = await catalog.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(result.Error, Does.Contain("signature"));
            Assert.That(catalog.Status.Source, Is.EqualTo(EndpointManifestSource.Remote),
                "the rejected copy must not replace the verified one");
        });
        Assert.That(await catalog.ResolveAsync("jumo", "search_path", "/default"),
            Is.EqualTo("/good"));
    }

    [Test]
    public async Task RefreshAsync_WhenTheHostIsOffline_KeepsTheLastKnownGood()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var catalog = CreateCatalog(new StubHandler
        {
            Respond = _ => SignedResponse(Manifest("jumo", "search_path", "/good"), key),
        }, key);
        Assert.That((await catalog.RefreshAsync()).Error, Is.Null);

        var offline = CreateCatalog(new ThrowingHandler(), key);
        await offline.EnsureLoadedForTestAsync();
        var result = await offline.RefreshAsync();

        Assert.That(result.Error, Is.Not.Null);
        Assert.That(await offline.ResolveAsync("jumo", "search_path", "/default"),
            Is.EqualTo("/good"), "the cached copy is the offline fallback");
    }

    [Test]
    public async Task ResolveAsync_IgnoresANonHttpValue()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var json = Manifest("jumo", "base_url", "javascript:alert(1)");
        var catalog = CreateCatalog(new StubHandler
        {
            Respond = _ => SignedResponse(json, key),
        }, key);
        await catalog.RefreshAsync();

        var value = await catalog.ResolveAsync("jumo", "base_url", JumoClient.Origin);

        Assert.That(value, Is.EqualTo(JumoClient.Origin));
    }

    [Test]
    public async Task EndpointResolver_PrefersAUserSetting_OverTheManifest()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var catalog = CreateCatalog(new StubHandler
        {
            Respond = _ => SignedResponse(Manifest("jumo", "base_url", "https://manifest.example"), key),
        }, key);
        await catalog.RefreshAsync();
        var config = new StubPluginConfig();
        config.Set("jumo", "base_url", "https://user.example");

        var value = await EndpointResolver.ResolveAsync(
            config, catalog, "jumo", "base_url", "https://default.example");

        Assert.That(value, Is.EqualTo("https://user.example"));
    }

    [Test]
    public async Task EndpointResolver_WithoutAUserSetting_UsesTheManifest()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var catalog = CreateCatalog(new StubHandler
        {
            Respond = _ => SignedResponse(Manifest("jumo", "base_url", "https://manifest.example"), key),
        }, key);
        await catalog.RefreshAsync();

        var value = await EndpointResolver.ResolveAsync(
            new StubPluginConfig(), catalog, "jumo", "base_url", "https://default.example");

        Assert.That(value, Is.EqualTo("https://manifest.example"));
    }

    [Test]
    public async Task JumoSession_UsesTheManifestHostAndPaths()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var json = """
            {
              "schema": 1,
              "plugins": {
                "jumo": {
                  "base_url": "https://jumo-mirror.example",
                  "regions_path": "/regions-x",
                  "search_path": "/search-x",
                  "fetch_path": "/fetch-x",
                  "album_path": "/album-x"
                }
              }
            }
            """;
        var catalog = CreateCatalog(new StubHandler
        {
            Respond = _ => SignedResponse(json, key),
        }, key);
        await catalog.RefreshAsync();

        var handler = new StubHandler
        {
            Respond = request => request.RequestUri!.AbsolutePath == "/regions-x"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"regions":[{"code":"US","available":true}],"default":"US"}""",
                        Encoding.UTF8, "application/json"),
                }
                : new HttpResponseMessage(HttpStatusCode.NotFound),
        };
        var session = new JumoSession(
            new JumoClient(new HttpClient(handler), NullLogger<JumoClient>.Instance),
            new StubPluginConfig(),
            NullLogger<JumoSession>.Instance,
            catalog);

        var available = await session.IsAvailableAsync();

        Assert.Multiple(() =>
        {
            Assert.That(available, Is.True);
            Assert.That(handler.Requests.Single().ToString(),
                Is.EqualTo("https://jumo-mirror.example/regions-x"));
        });
    }

    [Test]
    public void RepositoryManifest_IsSignedAndCarriesTheLiveJumoPaths()
    {
        var signedPath = Path.Combine(RepoRoot(), "endpoints", "endpoints.signed.json");
        var bytes = File.ReadAllBytes(signedPath);

        Assert.That(EndpointManifestVerifier.TryVerify(bytes, out var manifest, out var error),
            Is.True, error);
        Assert.That(manifest, Is.Not.Null);

        var jumo = manifest!.Plugins["jumo"];
        Assert.Multiple(() =>
        {
            Assert.That(jumo["search_path"], Is.EqualTo(JumoClient.SearchPath));
            Assert.That(jumo["fetch_path"], Is.EqualTo(JumoClient.FetchPath));
            Assert.That(jumo["album_path"], Is.EqualTo(JumoClient.AlbumPath));
            Assert.That(jumo["regions_path"], Is.EqualTo(JumoClient.RegionsPath));
            Assert.That(manifest.Plugins["spotify-web"]["secrets_url"],
                Is.EqualTo("https://raw.githubusercontent.com/xyloflake/spot-secrets-go/refs/heads/main/secrets/secretBytes.json"));
            Assert.That(manifest.Plugins["rhythmax"]["base_url"],
                Is.EqualTo("https://hifi.odskyler.com"));
        });
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MelodyBridge.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}

internal static class EndpointCatalogTestExtensions
{
    /// <summary>Loads the cached copy without a network call.</summary>
    public static Task EnsureLoadedForTestAsync(this EndpointCatalog catalog)
        => catalog.ResolveAsync("__warmup__", "__warmup__", "missing");
}
