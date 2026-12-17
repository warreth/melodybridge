using System.Net;
using System.Text;
using System.Text.Json;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public class SpotifyWriteBackServiceTests
{
    private string _root = null!;
    private TestSqliteFactory _factory = null!;
    private AccountTokenStore _tokens = null!;
    private FakeSpotifyWriteHttp _http = null!;
    private SpotifyWriteBackService _service = null!;

    [SetUp]
    public async Task Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-wb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _factory = new TestSqliteFactory(Path.Combine(_root, "state.db"));
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();

        _tokens = new AccountTokenStore(_factory, NullLogger<AccountTokenStore>.Instance);
        await _tokens.SaveSettingAsync(SpotifyUnofficialAccountProvider.ProviderName, "cookie", "test-spdc");
        await _tokens.SaveSettingAsync(
            SpotifyUnofficialAccountProvider.ProviderName, "secrets_url", "https://secrets.test/list.json");

        _http = new FakeSpotifyWriteHttp();
        var client = new HttpClient(_http);
        var session = new SpotifyWebSession(client, NullLogger<SpotifyWebSession>.Instance);
        var writeClient = new SpotifyWebWriteClient(
            _tokens, session, client, NullLogger<SpotifyWebWriteClient>.Instance,
            settingsStore: new SettingsStore(_factory));
        _service = new SpotifyWriteBackService(
            _factory, writeClient, NullLogger<SpotifyWriteBackService>.Instance, new DataChangeTracker());
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public async Task CreatePrivate_CreatesPlaylistOnce_CachesSearchMatches_AndNeverWritesDuplicates()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-wb-1",
                Name = "Gym Mix",
                SourceUrl = "https://example.com/gym",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "mel-1",
                        Title = "Direct Track",
                        Artist = "Artist 1",
                        ExternalPlatform = "Spotify",
                        ExternalId = "spDirectId12345",
                        Position = 0,
                    },
                    new()
                    {
                        MelodyId = "mel-2",
                        Title = "Searched Song",
                        Artist = "Artist 2",
                        Isrc = "USWB00000002",
                        DurationMs = 190_000,
                        Position = 1,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        _http.SearchResults["isrc:USWB00000002"] = ("spSearchId67890", "Searched Song", "Artist 2", 190_000);

        await _service.SaveTargetAsync(
            "pl-wb-1", enabled: true, SpotifyWriteBackModes.CreatePrivate,
            null, "Gym Mix (MB)", "Additive");

        var preview = await _service.PreviewAsync("pl-wb-1");
        Assert.Multiple(() =>
        {
            Assert.That(preview.Succeeded, Is.True);
            Assert.That(preview.DryRun, Is.True);
            Assert.That(preview.AddedCount, Is.EqualTo(2));
            Assert.That(_http.CreatedPlaylists, Has.Count.EqualTo(0), "dry run must never create playlists on Spotify");
        });

        var firstPush = await _service.PushAsync("pl-wb-1");
        var secondPush = await _service.PushAsync("pl-wb-1");

        Assert.Multiple(() =>
        {
            Assert.That(firstPush.Succeeded, Is.True);
            Assert.That(firstPush.AddedCount, Is.EqualTo(2));
            Assert.That(_http.CreatedPlaylists, Has.Count.EqualTo(1));
            Assert.That(secondPush.Succeeded, Is.True);
            Assert.That(secondPush.AddedCount, Is.Zero, "second push reuses bound playlist id cleanly");
            Assert.That(_http.SearchCalls, Is.EqualTo(1), "SpotifyTrackMatches cache avoids repeat search calls");
        });
    }

    [Test]
    public async Task ZeroMatchGuard_AbortsWithoutMutatingSpotify()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-zero",
                Name = "Zero Match",
                SourceUrl = "https://example.com/zero",
                Tracks = new List<TrackEntity>
                {
                    new() { MelodyId = "m-z1", Title = "Unknown Obscure Song", Artist = "Nobody", Position = 0 },
                },
            });
            await db.SaveChangesAsync();
        }
        _http.SeedPlaylist("pl-existing-1", "Existing", "keep-me-1", "keep-me-2");
        await _service.SaveTargetAsync(
            "pl-zero", enabled: true, SpotifyWriteBackModes.ExistingPlaylist,
            "pl-existing-1", "Existing", "Mirror");

        var result = await _service.PushAsync("pl-zero");

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.BlockedBySafetyGuard, Is.True);
            Assert.That(result.RequiresBulkDeleteConfirm, Is.False);
            Assert.That(_http.Playlists["pl-existing-1"], Has.Count.EqualTo(2));
            Assert.That(_http.RemovedCalls, Is.Zero);
        });
    }

    [Test]
    public async Task IncompleteRemoteRead_InMirrorMode_AbortsBeforeDeletions()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-inc",
                Name = "Incomplete Remote",
                SourceUrl = "https://example.com/inc",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m-inc1", Title = "Keep", Artist = "A",
                        ExternalPlatform = "Spotify", ExternalId = "idKeep12345678", Position = 0,
                    },
                },
            });
            await db.SaveChangesAsync();
        }
        _http.SeedPlaylist("pl-remote-inc", "Remote", "idKeep12345678", "idDelete1234567");
        _http.TruncatePlaylistRead = "pl-remote-inc";

        await _service.SaveTargetAsync(
            "pl-inc", enabled: true, SpotifyWriteBackModes.ExistingPlaylist,
            "pl-remote-inc", "Remote", "Mirror");

        var result = await _service.PushAsync("pl-inc");

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.BlockedBySafetyGuard, Is.True);
            Assert.That(result.Error, Does.Contain("incomplete remote playlist"));
            Assert.That(_http.RemovedCalls, Is.Zero);
        });
    }

    [Test]
    public async Task MirrorMode_BulkDeleteGuard_BlocksAboveThreshold_AndAllowsExplicitOneTimeOverride()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-bulk",
                Name = "Bulk Test",
                SourceUrl = "https://example.com/bulk",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m-b1", Title = "Keep 1", Artist = "A",
                        ExternalPlatform = "Spotify", ExternalId = "spKeep00000001", Position = 0,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        // 4 remote tracks, local has 1 -> would delete 3/4 (75% > 25% threshold).
        _http.SeedPlaylist("pl-remote-bulk", "Remote Bulk",
            "spKeep00000001", "spDrop00000002", "spDrop00000003", "spDrop00000004");

        await _service.SaveTargetAsync(
            "pl-bulk", enabled: true, SpotifyWriteBackModes.ExistingPlaylist,
            "pl-remote-bulk", "Remote Bulk", "Mirror");

        var blocked = await _service.PushAsync("pl-bulk");
        Assert.Multiple(() =>
        {
            Assert.That(blocked.Succeeded, Is.False);
            Assert.That(blocked.BlockedBySafetyGuard, Is.True);
            Assert.That(blocked.RequiresBulkDeleteConfirm, Is.True);
            Assert.That(_http.Playlists["pl-remote-bulk"], Has.Count.EqualTo(4), "remote playlist stays untouched");
        });

        var confirmed = await _service.PushAsync("pl-bulk", allowLargeRemovalsOnce: true);
        Assert.Multiple(() =>
        {
            Assert.That(confirmed.Succeeded, Is.True);
            Assert.That(confirmed.RemovedCount, Is.EqualTo(3));
            Assert.That(_http.Playlists["pl-remote-bulk"], Is.EqualTo(new[] { "spKeep00000001" }));
        });
    }

    [Test]
    public async Task LikedSongs_OptInPush_AddsAndMirrorsHearts()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = SystemPlaylists.LikedId,
                Name = SystemPlaylists.LikedName,
                SourceUrl = SystemPlaylists.LikedSourceUrl,
                IsSystemLiked = true,
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m-lk1", Title = "Liked 1", Artist = "A",
                        ExternalPlatform = "Spotify", ExternalId = "spLiked0000001", Position = 0,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        _http.LikedIds.Add("spLiked0000001");
        _http.LikedIds.Add("spLikedDrop002");
        for (var i = 0; i < 6; i++)
            _http.LikedIds.Add($"spExtraKeep00{i}"); // Keep ratio below 25% so mirror removal is safe.
        // Include spExtraKeep000..spExtraKeep005 locally too:
        await using (var db = await _factory.CreateDbContextAsync())
        {
            for (var i = 0; i < 6; i++)
            {
                db.Tracks.Add(new TrackEntity
                {
                    PlaylistEntityId = SystemPlaylists.LikedId,
                    MelodyId = $"m-lk-ex{i}",
                    Title = $"Liked Extra {i}",
                    Artist = "A",
                    ExternalPlatform = "Spotify",
                    ExternalId = $"spExtraKeep00{i}",
                    Position = i + 1,
                });
            }
            db.Tracks.Add(new TrackEntity
            {
                PlaylistEntityId = SystemPlaylists.LikedId,
                MelodyId = "m-lk-new",
                Title = "New Like",
                Artist = "B",
                ExternalPlatform = "Spotify",
                ExternalId = "spLikedNew0003",
                Position = 99,
            });
            await db.SaveChangesAsync();
        }

        await _service.SaveTargetAsync(
            SystemPlaylists.LikedId, enabled: true, SpotifyWriteBackModes.LikedSongs,
            null, "Liked Songs", "Mirror");

        var res = await _service.PushAsync(SystemPlaylists.LikedId);

        Assert.Multiple(() =>
        {
            Assert.That(res.Succeeded, Is.True);
            Assert.That(res.AddedCount, Is.EqualTo(1));
            Assert.That(res.RemovedCount, Is.EqualTo(1));
            Assert.That(_http.LikedIds, Does.Contain("spLikedNew0003"));
            Assert.That(_http.LikedIds, Does.Not.Contain("spLikedDrop002"));
        });
    }

    private sealed class FakeSpotifyWriteHttp : HttpMessageHandler
    {
        public Dictionary<string, List<string>> Playlists { get; } = new(StringComparer.Ordinal);
        public List<string> CreatedPlaylists { get; } = new();
        public HashSet<string> LikedIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (string Id, string Name, string Artist, long DurationMs)> SearchResults { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public string? TruncatePlaylistRead { get; set; }
        public int SearchCalls { get; private set; }
        public int RemovedCalls { get; private set; }

        public void SeedPlaylist(string id, string name, params string[] trackIds)
            => Playlists[id] = trackIds.ToList();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;

            if (url == "https://secrets.test/list.json")
                return JsonResp("[{\"version\":61,\"secret\":[1,2,3,4]}]");

            if (url.StartsWith("https://open.spotify.com/api/token", StringComparison.Ordinal))
                return JsonResp("{\"isAnonymous\":false,\"accessToken\":\"fake-bearer\",\"accessTokenExpirationTimestampMs\":4102444800000}");

            if (request.Method == HttpMethod.Head)
                return new HttpResponseMessage(HttpStatusCode.OK);

            if (url == "https://api.spotify.com/v1/me")
                return JsonResp("{\"id\":\"user-1\"}");

            if (url.StartsWith("https://api.spotify.com/v1/users/user-1/playlists", StringComparison.Ordinal)
                && request.Method == HttpMethod.Post)
            {
                using var req = JsonDocument.Parse(body!);
                var name = req.RootElement.GetProperty("name").GetString() ?? "Created";
                var createdId = $"created-pl-{CreatedPlaylists.Count + 1}";
                CreatedPlaylists.Add(createdId);
                Playlists[createdId] = new List<string>();
                return JsonResp(JsonSerializer.Serialize(new { id = createdId, name }));
            }

            if (url.StartsWith("https://api.spotify.com/v1/search?", StringComparison.Ordinal))
            {
                SearchCalls++;
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["q"] ?? string.Empty;
                if (SearchResults.TryGetValue(query, out var hit))
                {
                    return JsonResp(JsonSerializer.Serialize(new
                    {
                        tracks = new
                        {
                            items = new[]
                            {
                                new
                                {
                                    id = hit.Id,
                                    name = hit.Name,
                                    duration_ms = hit.DurationMs,
                                    artists = new[] { new { name = hit.Artist } },
                                },
                            },
                        },
                    }));
                }
                return JsonResp("{\"tracks\":{\"items\":[]}}");
            }

            if (url.StartsWith("https://api.spotify.com/v1/playlists/", StringComparison.Ordinal))
            {
                var after = url["https://api.spotify.com/v1/playlists/".Length..];
                var plId = after.Split('/', '?')[0];
                if (request.Method == HttpMethod.Get)
                {
                    var ids = Playlists.TryGetValue(plId, out var list) ? list : new List<string>();
                    var reportedTotal = TruncatePlaylistRead == plId ? ids.Count + 5 : ids.Count;
                    return JsonResp(JsonSerializer.Serialize(new
                    {
                        total = reportedTotal,
                        items = ids.Select(id => new { track = new { id } }),
                        next = (string?)null,
                    }));
                }
                if (request.Method == HttpMethod.Post)
                {
                    using var doc = JsonDocument.Parse(body!);
                    var target = Playlists.GetValueOrDefault(plId) ?? (Playlists[plId] = new List<string>());
                    foreach (var uri in doc.RootElement.GetProperty("uris").EnumerateArray())
                    {
                        var trackId = uri.GetString()!.Split(':').Last();
                        if (!target.Contains(trackId)) target.Add(trackId);
                    }
                    return new HttpResponseMessage(HttpStatusCode.Created);
                }
                if (request.Method == HttpMethod.Delete)
                {
                    RemovedCalls++;
                    using var doc = JsonDocument.Parse(body!);
                    if (Playlists.TryGetValue(plId, out var target))
                    {
                        foreach (var tr in doc.RootElement.GetProperty("tracks").EnumerateArray())
                            target.Remove(tr.GetProperty("uri").GetString()!.Split(':').Last());
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
            }

            if (url.StartsWith("https://api.spotify.com/v1/me/tracks", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Get)
                {
                    return JsonResp(JsonSerializer.Serialize(new
                    {
                        total = LikedIds.Count,
                        items = LikedIds.Select(id => new { track = new { id } }),
                        next = (string?)null,
                    }));
                }
                using var doc = JsonDocument.Parse(body!);
                if (request.Method == HttpMethod.Put)
                {
                    foreach (var id in doc.RootElement.GetProperty("ids").EnumerateArray())
                        LikedIds.Add(id.GetString()!);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (request.Method == HttpMethod.Delete)
                {
                    RemovedCalls++;
                    foreach (var id in doc.RootElement.GetProperty("ids").EnumerateArray())
                        LikedIds.Remove(id.GetString()!);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResp(string json)
            => new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
    }
}
