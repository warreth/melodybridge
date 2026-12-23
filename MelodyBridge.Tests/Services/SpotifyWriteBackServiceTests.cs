using System.Net;
using System.Text;
using System.Text.Json;
using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public class SpotifyWriteBackServiceTests
{
    private string _root = null!;
    private TestSqliteFactory _factory = null!;
    private AccountTokenStore _tokens = null!;
    private FakeSpotifyWriteHttp _http = null!;
    private SpotifyWebWriteClient _client = null!;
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
        _client = new SpotifyWebWriteClient(
            _tokens, session, client, NullLogger<SpotifyWebWriteClient>.Instance,
            settingsStore: new SettingsStore(_factory));
        _service = new SpotifyWriteBackService(
            _factory, _client, NullLogger<SpotifyWriteBackService>.Instance, new DataChangeTracker());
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

    [Test]
    public void CookieParser_ExtractsOnlySpDc_FromNetscapeHeaderAndBareInput()
    {
        const string netscape = """
        # Netscape HTTP Cookie File
        .spotify.com	TRUE	/	TRUE	1829034833	sp_t	ignored-t
        .spotify.com	TRUE	/	TRUE	1829034832	sp_dc	AQ_netscape_secret_token
        .spotify.com	TRUE	/	TRUE	1829034832	sp_key	ignored-key
        """;

        Assert.Multiple(() =>
        {
            Assert.That(SpotifyCookieParser.ExtractSpDc(netscape), Is.EqualTo("AQ_netscape_secret_token"));
            Assert.That(SpotifyCookieParser.ExtractSpDc("sp_t=foo; sp_dc=AQ_header_val; sp_key=bar"),
                Is.EqualTo("AQ_header_val"));
            Assert.That(SpotifyCookieParser.ExtractSpDc("sp_dc=\"AQ_quoted\""), Is.EqualTo("AQ_quoted"));
            Assert.That(SpotifyCookieParser.ExtractSpDc("AQ_bare_val"), Is.EqualTo("AQ_bare_val"));
        });
    }

    [Test]
    public async Task GetOwnedPlaylists_ExcludesPlaylistsOwnedByOtherUsers()
    {
        _http.SeedLibraryEntry("pl-owned-1", "My Playlist", ownerUsername: "user-1", ownerName: "Me");
        _http.SeedLibraryEntry("pl-other-w", "W Playlist", ownerUsername: "other-user-w", ownerName: "W");

        var owned = await _service.GetOwnedPlaylistsAsync();

        Assert.That(owned.Select(p => p.Id), Is.EqualTo(new[] { "pl-owned-1" }));
    }

    [Test]
    public async Task PushDueTargets_RespectsScheduleAndCooldown_UnlessForced()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-due",
                Name = "Due Push",
                SourceUrl = "https://example.com/due",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m-due1", Title = "Due Track", Artist = "A",
                        ExternalPlatform = "Spotify", ExternalId = "spDueTrack0001", Position = 0,
                    },
                },
            });
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-fresh",
                Name = "Fresh Push",
                SourceUrl = "https://example.com/fresh",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m-fr1", Title = "Fresh Track", Artist = "A",
                        ExternalPlatform = "Spotify", ExternalId = "spFreshTrack01", Position = 0,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        _http.SeedPlaylist("pl-remote-due", "Due");
        _http.SeedPlaylist("pl-remote-fresh", "Fresh");

        await _service.SaveTargetAsync(
            "pl-due", enabled: true, SpotifyWriteBackModes.ExistingPlaylist,
            "pl-remote-due", "Due", "Additive", autoPushEnabled: true, pushIntervalMinutes: 60);
        await _service.SaveTargetAsync(
            "pl-fresh", enabled: true, SpotifyWriteBackModes.ExistingPlaylist,
            "pl-remote-fresh", "Fresh", "Additive", autoPushEnabled: true, pushIntervalMinutes: 60);

        // Mark pl-fresh as recently attempted/pushed.
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var fresh = await db.SpotifyWriteBackTargets.FirstAsync(t => t.PlaylistEntityId == "pl-fresh");
            fresh.LastPushedAt = DateTime.UtcNow.AddMinutes(-5);
            fresh.LastAttemptAt = DateTime.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();
        }

        var dueCycle = await _service.PushDueTargetsAsync(forceAll: false);
        Assert.Multiple(() =>
        {
            Assert.That(dueCycle.Pushed, Is.EqualTo(1));
            Assert.That(_http.Playlists["pl-remote-due"], Is.EqualTo(new[] { "spDueTrack0001" }));
            Assert.That(_http.Playlists["pl-remote-fresh"], Is.Empty);
        });

        var forcedCycle = await _service.PushDueTargetsAsync(forceAll: true);
        Assert.Multiple(() =>
        {
            Assert.That(forcedCycle.Pushed, Is.EqualTo(2));
            Assert.That(_http.Playlists["pl-remote-fresh"], Is.EqualTo(new[] { "spFreshTrack01" }));
        });
    }

    [Test]
    public async Task AutoSyncCycle_PushesDueSpotifyWriteBackTargets()
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-cron-wb",
                Name = "Cron Target",
                SourceUrl = "https://example.com/cron",
                AutoSyncEnabled = false,
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m-cr1", Title = "Cron Track", Artist = "A",
                        ExternalPlatform = "Spotify", ExternalId = "spCronTrack001", Position = 0,
                    },
                },
            });
            await db.SaveChangesAsync();
        }

        _http.SeedPlaylist("pl-remote-cron", "Cron Target");
        await _service.SaveTargetAsync(
            "pl-cron-wb", enabled: true, SpotifyWriteBackModes.ExistingPlaylist,
            "pl-remote-cron", "Cron Target", "Additive", autoPushEnabled: true, pushIntervalMinutes: 60);

        var manager = new DownloadManager(new EmptyRegistry(), NullLogger<DownloadManager>.Instance);
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        services.AddSingleton(new PlaylistStore(
            _factory, Array.Empty<ISourceProvider>(), manager, NullLogger<PlaylistStore>.Instance));
        services.AddSingleton(_service);
        await using var sp = services.BuildServiceProvider();

        var autoSync = new AutoSyncBackgroundService(sp, NullLogger<AutoSyncBackgroundService>.Instance);
        var cycle = await autoSync.RunCycleAsync();

        Assert.Multiple(() =>
        {
            Assert.That(cycle.SpotifyTargetsPushed, Is.EqualTo(1));
            Assert.That(_http.Playlists["pl-remote-cron"], Is.EqualTo(new[] { "spCronTrack001" }));
        });
    }

    [Test]
    public async Task SpotifyWebSession_CookieChange_MintsFreshToken()
    {
        var tokenCalls = 0;
        var handler = new FakeSpotifyWriteHttp
        {
            OnTokenRequest = req =>
            {
                tokenCalls++;
                var cookieHeader = req.Headers.TryGetValues("Cookie", out var vals) ? string.Join(";", vals) : "";
                var token = cookieHeader.Contains("cookie-two") ? "tok-two" : "tok-one";
                return $"{{\"isAnonymous\":false,\"accessToken\":\"{token}\",\"accessTokenExpirationTimestampMs\":4102444800000}}";
            },
        };
        using var http = new HttpClient(handler);
        var session = new SpotifyWebSession(http, NullLogger<SpotifyWebSession>.Instance);

        var first = await session.GetAccessTokenAsync("cookie-one", "https://secrets.test/list.json");
        var firstCached = await session.GetAccessTokenAsync("cookie-one", "https://secrets.test/list.json");
        var second = await session.GetAccessTokenAsync("cookie-two", "https://secrets.test/list.json");

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo("tok-one"));
            Assert.That(firstCached, Is.EqualTo("tok-one"));
            Assert.That(second, Is.EqualTo("tok-two"));
            Assert.That(tokenCalls, Is.EqualTo(2));
        });
    }

    [Test]
    public void AddPlaylistTracks_MutationUnionError_ThrowsClearError()
    {
        _http.AddItemsOverrideJson = "{\"data\":{\"addItemsToPlaylist\":{\"__typename\":\"PlaylistPermissionError\",\"message\":\"Read-only playlist\"}}}";
        Assert.ThrowsAsync<InvalidOperationException>(
            () => _client.AddPlaylistTracksAsync("pl-ro", new[] { "spTrack0000001" }));
    }

    private sealed class FakeSpotifyWriteHttp : HttpMessageHandler
    {
        public Dictionary<string, List<(string Uid, string TrackId)>> PlaylistEntries { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<string>> Playlists
            => PlaylistEntries.ToDictionary(k => k.Key, v => v.Value.Select(e => e.TrackId).ToList(), StringComparer.Ordinal);
        public List<(string Id, string Name, string OwnerUsername, string OwnerName)> LibraryEntries { get; } = new();
        public List<string> CreatedPlaylists { get; } = new();
        public HashSet<string> LikedIds { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (string Id, string Name, string Artist, long DurationMs)> SearchResults { get; } =
            new(StringComparer.OrdinalIgnoreCase);
        public string? TruncatePlaylistRead { get; set; }
        public string? AddItemsOverrideJson { get; set; }
        public Func<HttpRequestMessage, string>? OnTokenRequest { get; set; }
        public int SearchCalls { get; private set; }
        public int RemovedCalls { get; private set; }
        private int _uidSeq;

        public void SeedPlaylist(string id, string name, params string[] trackIds)
        {
            PlaylistEntries[id] = trackIds.Select(t => ($"uid-{++_uidSeq}", t)).ToList();
        }

        public void SeedLibraryEntry(string id, string name, string ownerUsername, string ownerName)
        {
            LibraryEntries.Add((id, name, ownerUsername, ownerName));
        }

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
            {
                var payload = OnTokenRequest is not null
                    ? OnTokenRequest(request)
                    : "{\"isAnonymous\":false,\"accessToken\":\"fake-bearer\",\"accessTokenExpirationTimestampMs\":4102444800000}";
                return JsonResp(payload);
            }

            if (request.Method == HttpMethod.Head)
                return new HttpResponseMessage(HttpStatusCode.OK);

            if (url == "https://spclient.wg.spotify.com/playlist/v2/playlist"
                && request.Method == HttpMethod.Post)
            {
                using var doc = JsonDocument.Parse(body!);
                var name = doc.RootElement.GetProperty("ops")[0]
                    .GetProperty("updateListAttributes")
                    .GetProperty("newAttributes")
                    .GetProperty("values")
                    .GetProperty("name").GetString() ?? "Created";
                var createdId = $"created_pl_{CreatedPlaylists.Count + 1}";
                CreatedPlaylists.Add(createdId);
                PlaylistEntries[createdId] = new List<(string, string)>();
                SeedLibraryEntry(createdId, name, "user-1", "User One");
                return JsonResp(JsonSerializer.Serialize(new { uri = $"spotify:playlist:{createdId}" }));
            }

            if (url.StartsWith("https://spclient.wg.spotify.com/playlist/v2/user/", StringComparison.Ordinal)
                && url.EndsWith("/rootlist/changes", StringComparison.Ordinal)
                && request.Method == HttpMethod.Post)
            {
                return JsonResp("{\"revision\":\"rev1\"}");
            }

            if (url == SpotifyWebGraphQl.QueryUrl && request.Method == HttpMethod.Post)
            {
                using var doc = JsonDocument.Parse(body!);
                var op = doc.RootElement.GetProperty("operationName").GetString();
                var vars = doc.RootElement.GetProperty("variables");

                switch (op)
                {
                    case "addToPlaylist" when AddItemsOverrideJson is not null:
                        return JsonResp(AddItemsOverrideJson);

                    case "profileAttributes":
                        return JsonResp("""
                        {
                          "data": {
                            "me": {
                              "profile": {
                                "name": "User One",
                                "username": "user-1",
                                "uri": "spotify:user:user-1"
                              }
                            }
                          }
                        }
                        """);

                    case "libraryV3":
                        return JsonResp(JsonSerializer.Serialize(new
                        {
                            data = new
                            {
                                me = new
                                {
                                    libraryV3 = new
                                    {
                                        totalCount = LibraryEntries.Count,
                                        items = LibraryEntries.Select(e => new
                                        {
                                            item = new
                                            {
                                                _uri = $"spotify:playlist:{e.Id}",
                                                data = new
                                                {
                                                    __typename = "Playlist",
                                                    name = e.Name,
                                                    ownerV2 = new
                                                    {
                                                        data = new
                                                        {
                                                            name = e.OwnerName,
                                                            username = e.OwnerUsername,
                                                        },
                                                    },
                                                },
                                            },
                                        }),
                                    },
                                },
                            },
                        }));

                    case "fetchPlaylist":
                    {
                        var plUri = vars.GetProperty("uri").GetString() ?? string.Empty;
                        var plId = plUri.Split(':').Last();
                        var offset = vars.TryGetProperty("offset", out var offP) ? offP.GetInt32() : 0;
                        var limit = vars.TryGetProperty("limit", out var limP) ? limP.GetInt32() : 50;
                        var list = PlaylistEntries.TryGetValue(plId, out var entries)
                            ? entries
                            : new List<(string Uid, string TrackId)>();
                        var reportedTotal = TruncatePlaylistRead == plId ? list.Count + 5 : list.Count;
                        var slice = list.Skip(offset).Take(limit);
                        return JsonResp(JsonSerializer.Serialize(new
                        {
                            data = new
                            {
                                playlistV2 = new
                                {
                                    __typename = "Playlist",
                                    content = new
                                    {
                                        totalCount = reportedTotal,
                                        items = slice.Select(e => new
                                        {
                                            uid = e.Uid,
                                            itemV2 = new
                                            {
                                                __typename = "TrackResponseWrapper",
                                                data = new
                                                {
                                                    __typename = "Track",
                                                    uri = $"spotify:track:{e.TrackId}",
                                                },
                                            },
                                        }),
                                    },
                                },
                            },
                        }));
                    }

                    case "fetchLibraryTracks":
                        return JsonResp(JsonSerializer.Serialize(new
                        {
                            data = new
                            {
                                me = new
                                {
                                    library = new
                                    {
                                        tracks = new
                                        {
                                            totalCount = LikedIds.Count,
                                            items = LikedIds.Select(id => new
                                            {
                                                track = new
                                                {
                                                    _uri = $"spotify:track:{id}",
                                                    data = new { __typename = "Track" },
                                                },
                                            }),
                                        },
                                    },
                                },
                            },
                        }));

                    case "addToPlaylist":
                    {
                        var plId = (vars.GetProperty("playlistUri").GetString() ?? string.Empty).Split(':').Last();
                        var list = PlaylistEntries.GetValueOrDefault(plId)
                            ?? (PlaylistEntries[plId] = new List<(string, string)>());
                        foreach (var uri in vars.GetProperty("playlistItemUris").EnumerateArray())
                        {
                            var trackId = uri.GetString()!.Split(':').Last();
                            if (list.All(x => x.TrackId != trackId))
                                list.Add(($"uid-{++_uidSeq}", trackId));
                        }
                        return JsonResp("{\"data\":{\"addItemsToPlaylist\":{\"__typename\":\"PlaylistAddItemsSuccess\"}}}");
                    }

                    case "removeFromPlaylist":
                    {
                        RemovedCalls++;
                        var plId = (vars.GetProperty("playlistUri").GetString() ?? string.Empty).Split(':').Last();
                        var uidsToRemove = vars.GetProperty("uids").EnumerateArray()
                            .Select(u => u.GetString()!)
                            .ToHashSet(StringComparer.Ordinal);
                        if (PlaylistEntries.TryGetValue(plId, out var list))
                            list.RemoveAll(x => uidsToRemove.Contains(x.Uid));
                        return JsonResp("{\"data\":{\"removeItemsFromPlaylist\":{\"__typename\":\"PlaylistRemoveItemsSuccess\"}}}");
                    }

                    case "addToLibrary":
                        foreach (var uri in vars.GetProperty("libraryItemUris").EnumerateArray())
                            LikedIds.Add(uri.GetString()!.Split(':').Last());
                        return JsonResp("{\"data\":{\"addToLibrary\":{\"__typename\":\"AddToLibrarySuccess\"}}}");

                    case "removeFromLibrary":
                        RemovedCalls++;
                        foreach (var uri in vars.GetProperty("libraryItemUris").EnumerateArray())
                            LikedIds.Remove(uri.GetString()!.Split(':').Last());
                        return JsonResp("{\"data\":{\"removeFromLibrary\":{\"__typename\":\"RemoveFromLibrarySuccess\"}}}");

                    case "assistedCurationSearch":
                    {
                        SearchCalls++;
                        var term = vars.GetProperty("term").GetString() ?? string.Empty;
                        if (SearchResults.TryGetValue(term, out var hit))
                        {
                            return JsonResp(JsonSerializer.Serialize(new
                            {
                                data = new
                                {
                                    searchV2 = new
                                    {
                                        tracksV2 = new
                                        {
                                            items = new[]
                                            {
                                                new { item = new { data = new { uri = $"spotify:track:{hit.Id}" } } },
                                            },
                                        },
                                    },
                                },
                            }));
                        }
                        return JsonResp("{\"data\":{\"searchV2\":{\"tracksV2\":{\"items\":[]}}}}");
                    }

                    case "decorateContextTracks":
                    {
                        var decorated = new List<object>();
                        foreach (var uriEl in vars.GetProperty("uris").EnumerateArray())
                        {
                            var id = uriEl.GetString()!.Split(':').Last();
                            var hit = SearchResults.Values.FirstOrDefault(v => v.Id == id);
                            if (hit.Id == id)
                            {
                                decorated.Add(new
                                {
                                    uri = $"spotify:track:{hit.Id}",
                                    name = hit.Name,
                                    duration = new { totalMilliseconds = hit.DurationMs },
                                    artists = new { items = new[] { new { profile = new { name = hit.Artist } } } },
                                });
                            }
                        }
                        return JsonResp(JsonSerializer.Serialize(new { data = new { tracks = decorated } }));
                    }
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
