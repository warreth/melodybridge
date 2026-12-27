using MelodyBridge.Application.Services;
using MelodyBridge.Application.Services.Tasks;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public sealed class SyncAndLibraryImprovementsTests
{
    private string _tempDir = "";
    private string _dbPath = "";
    private TestSqliteFactory _dbFactory = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mb_improvements_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.sqlite");
        _dbFactory = new TestSqliteFactory(_dbPath);
        using var db = _dbFactory.CreateDbContext();
        db.Database.EnsureCreated();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Test]
    public void ArchiveSelection_RestrictsSourcesToBuiltArchives()
    {
        var enabledIds = new HashSet<string>(StringComparer.Ordinal) { "mp3-prof", "opus-prof" };
        var opusOnlyJson = PlaylistArchiveSelection.Serialize(new[] { "opus-prof" });

        Assert.Multiple(() =>
        {
            Assert.That(PlaylistArchiveSelection.IsSourceBuiltForPlaylist(
                SyncSourceVariants.Primary, "mp3-prof", opusOnlyJson, false, false, "/archive", enabledIds), Is.True);
            Assert.That(PlaylistArchiveSelection.IsSourceBuiltForPlaylist(
                "opus-prof", "mp3-prof", opusOnlyJson, false, false, "/archive", enabledIds), Is.True);
            Assert.That(PlaylistArchiveSelection.IsSourceBuiltForPlaylist(
                "mp3-prof", "mp3-prof", opusOnlyJson, false, false, "/archive", enabledIds), Is.False,
                "a playlist that does not build mp3 must not allow selecting mp3");
            Assert.That(PlaylistArchiveSelection.IsSourceBuiltForPlaylist(
                null, "mp3-prof", opusOnlyJson, false, false, "/archive", enabledIds), Is.False,
                "inheriting a connection default the playlist does not build is invalid");
            Assert.That(PlaylistArchiveSelection.IsSourceBuiltForPlaylist(
                SyncSourceVariants.DefaultArchive, "default", opusOnlyJson, false, false, "/archive", enabledIds), Is.False);
            Assert.That(PlaylistArchiveSelection.IsSourceBuiltForPlaylist(
                "opus-prof", null, null, true, true, "/archive", enabledIds), Is.False,
                "Downloads never builds named archive profiles");
            Assert.That(PlaylistArchiveSelection.IsSourceBuiltForPlaylist(
                SyncSourceVariants.Primary, null, null, true, true, "/archive", enabledIds), Is.True);
        });
    }

    [Test]
    public void EffectiveSourceProfileId_DownloadsDefaultsToPrimaryFiles()
    {
        var managed = new ArchiveProfileEntity
        {
            Id = "jf-managed",
            Name = "Structured",
            RootPath = "/music/structured",
            SourceProfileId = SyncSourceVariants.DefaultArchive,
            ManagedBy = "jellyfin:conn1",
        };
        var downloads = new PlaylistEntity { Id = SystemPlaylists.DownloadsId, IsSystemDownloads = true };
        Assert.That(ArchiveCopyService.EffectiveSourceProfileId(managed, downloads), Is.Null);
    }

    [Test]
    public void DownloadsDefaults_UseOpusAndYtDlp()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SystemPlaylists.DownloadsQuality, Is.EqualTo("opus"));
            Assert.That(SystemPlaylists.DownloadsPreferredDownloaderId, Is.EqualTo("ytdlp"));
        });
    }

    [Test]
    public async Task DownloadsStoragePolicy_KeepsPublishAndConnectionAligned()
    {
        var settings = new SettingsStore(_dbFactory);
        var queries = new PlaylistQueries(_dbFactory, settings, null, null, NullLogger<PlaylistQueries>.Instance, new DataChangeTracker());
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "jf-1",
                Name = "Structured JF",
                RootPath = "/music/jf",
                ManagedBy = "jellyfin:conn-1",
                Enabled = true,
            });
            db.Playlists.Add(new PlaylistEntity
            {
                Id = SystemPlaylists.DownloadsId,
                Name = SystemPlaylists.DownloadsName,
                SourceUrl = SystemPlaylists.DownloadsSourceUrl,
                IsSystemDownloads = true,
                PublishToMediaServer = false,
                DownloadsManagedConnectionId = null,
            });
            await db.SaveChangesAsync();
        }

        await queries.UpdateStoragePolicyAsync(SystemPlaylists.DownloadsId, null, true, null);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            var row = await db.Playlists.AsNoTracking().SingleAsync(p => p.Id == SystemPlaylists.DownloadsId);
            Assert.That(row.PublishToMediaServer, Is.True);
            Assert.That(row.DownloadsManagedConnectionId, Is.EqualTo("conn-1"));
        }

        await queries.UpdateDownloadsSettingsAsync(SystemPlaylists.DownloadsId, null, null, "", null);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            var row = await db.Playlists.AsNoTracking().SingleAsync(p => p.Id == SystemPlaylists.DownloadsId);
            Assert.That(row.PublishToMediaServer, Is.False);
            Assert.That(row.DownloadsManagedConnectionId, Is.Null);
        }
    }

    [Test]
    public void SpotifyWriteBack_FindMatchingOwnedPlaylist_MatchesCaseInsensitiveTrimmed()
    {
        var owned = new List<SpotifyOwnedPlaylist>
        {
            new("id-1", "Gym Mix", 20, false),
            new("id-2", "Roadtrip Vibes", 12, false),
        };
        var match = SpotifyWriteBackService.FindMatchingOwnedPlaylist("  roadtrip vibes ", owned);
        Assert.That(match?.Id, Is.EqualTo("id-2"));
        Assert.That(SpotifyWriteBackService.FindMatchingOwnedPlaylist("Missing", owned), Is.Null);
    }

    [Test]
    public async Task SpotifyWriteBack_DetectsSoleSpotifyPlaylistSource_WithoutApiCalls()
    {
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.Playlists.AddRange(
                new PlaylistEntity
                {
                    Id = "pl-sole",
                    Name = "Summer Hits",
                    SourcePlatform = Platform.Spotify,
                    SourceUrl = "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M",
                    ExternalId = "37i9dQZF1DXcBWIGoYBM5M",
                },
                new PlaylistEntity
                {
                    Id = "pl-multi",
                    Name = "Combined",
                    SourcePlatform = Platform.Spotify,
                    SourceUrl = "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M",
                },
                new PlaylistEntity
                {
                    Id = SystemPlaylists.LikedId,
                    Name = "Liked Songs",
                    SourcePlatform = Platform.Spotify,
                    SourceUrl = "spotify:liked",
                    IsSystemLiked = true,
                });
            db.PlaylistSources.AddRange(
                new PlaylistSourceEntity
                {
                    Id = "s1",
                    PlaylistEntityId = "pl-multi",
                    Provider = "spotify",
                    SourceUrl = "https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M",
                },
                new PlaylistSourceEntity
                {
                    Id = "s2",
                    PlaylistEntityId = "pl-multi",
                    Provider = "youtube",
                    SourceUrl = "https://music.youtube.com/playlist?list=PL123",
                });
            await db.SaveChangesAsync();
        }

        var tokenStore = new AccountTokenStore(_dbFactory, NullLogger<AccountTokenStore>.Instance);
        var client = new SpotifyWebWriteClient(tokenStore, NullLogger<SpotifyWebWriteClient>.Instance);
        var service = new SpotifyWriteBackService(_dbFactory, client, NullLogger<SpotifyWriteBackService>.Instance);

        var sole = await service.DetectSoleSpotifyPlaylistSourceAsync("pl-sole");
        var multi = await service.DetectSoleSpotifyPlaylistSourceAsync("pl-multi");
        var liked = await service.DetectSoleSpotifyPlaylistSourceAsync(SystemPlaylists.LikedId);

        Assert.Multiple(() =>
        {
            Assert.That(sole?.SpotifyPlaylistId, Is.EqualTo("37i9dQZF1DXcBWIGoYBM5M"));
            Assert.That(multi, Is.Null);
            Assert.That(liked, Is.Null);
        });
    }

    [Test]
    public async Task ManualOperationRunner_PreventsOverlapAndRetainsOutcome()
    {
        var services = new ServiceCollection();
        var sp = services.BuildServiceProvider();
        var runner = new ManualOperationRunner(sp.GetRequiredService<IServiceScopeFactory>());
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = runner.TryStart(
            "test:op",
            "Test op",
            async (_, progress, _) =>
            {
                progress.Report(new ManualOperationProgress(1, 2, "working"));
                await gate.Task;
                return "ok-result";
            },
            res => res);
        var duplicate = runner.TryStart(
            "test:op",
            "Test op duplicate",
            (_, _, _) => Task.FromResult("should-not-run"));

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.True);
            Assert.That(duplicate, Is.False);
            Assert.That(runner.IsRunning("test:op"), Is.True);
        });

        gate.SetResult();
        await runner.WaitForAsync("test:op");

        var snapshot = runner.Get("test:op");
        Assert.Multiple(() =>
        {
            Assert.That(snapshot?.State, Is.EqualTo(ManualOperationState.Succeeded));
            Assert.That(snapshot?.Summary, Is.EqualTo("ok-result"));
            Assert.That(runner.IsRunning("test:op"), Is.False);
        });
    }

    [Test]
    public void ApiJobQueue_TracksAndClearsLiveStages()
    {
        var queue = new ApiJobQueue();
        queue.SetStage("job-1", "searching", "melody:1", null, null);
        Assert.That(queue.SnapshotStages()["job-1"].Stage, Is.EqualTo("searching"));

        queue.SetStage("job-1", "downloading", "melody:1", "ytdlp", null);
        Assert.That(queue.SnapshotStages()["job-1"].Stage, Is.EqualTo("downloading"));

        queue.ClearStage("job-1");
        Assert.That(queue.SnapshotStages().ContainsKey("job-1"), Is.False);
    }

    [Test]
    public async Task ManualOperationRunner_StopCancelsCooperatively_AndSurvivesCallerScopeDisposal()
    {
        var services = new ServiceCollection();
        var sp = services.BuildServiceProvider();
        var runner = new ManualOperationRunner(sp.GetRequiredService<IServiceScopeFactory>());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bool startedOk;
        using (var callerScope = sp.CreateScope())
        {
            using var callerCts = new CancellationTokenSource();
            startedOk = runner.TryStart(
                "test:cancel",
                "Cancellable op",
                async (_, _, ct) =>
                {
                    started.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    return "should-not-finish";
                },
                res => res);
            callerCts.Cancel();
        }

        Assert.That(startedOk, Is.True);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(runner.IsRunning("test:cancel"), Is.True,
            "cancelling or disposing caller scope must not cancel the runner");

        Assert.That(runner.Stop("test:cancel"), Is.True);
        await runner.WaitForAsync("test:cancel");

        var snapshot = runner.Get("test:cancel");
        Assert.That(snapshot?.State, Is.EqualTo(ManualOperationState.Cancelled));
    }

    [Test]
    public async Task DownloadManager_PreferredDownloaderId_OnlyRoutesPreferredFirst_WhenProvided()
    {
        var order = new List<string>();
        var first = new RecordingDownloader("other", "Other Provider", order);
        var preferred = new RecordingDownloader("ytdlp", "yt-dlp (YouTube)", order);
        var registry = new ListDownloaderRegistry(new IDownloader[] { first, preferred });
        var manager = new DownloadManager(registry, NullLogger<DownloadManager>.Instance);

        var outDir = Path.Combine(_tempDir, "dl-route");
        Directory.CreateDirectory(outDir);

        await manager.DownloadTrackAsync(
            new TrackQuery("Artist", "Song", DownloadQuality.Any, PreferredDownloaderId: "ytdlp"),
            outDir,
            "mel-pref-1");
        Assert.That(order.FirstOrDefault(), Is.EqualTo("ytdlp"));

        order.Clear();
        await manager.DownloadTrackAsync(
            new TrackQuery("Artist", "Song", DownloadQuality.Any, PreferredDownloaderId: null),
            outDir,
            "mel-pref-2");
        Assert.That(order.FirstOrDefault(), Is.EqualTo("other"));
    }

    [Test]
    public async Task ManualDownloadService_ForwardsPreferredDownloader_OnlyForDownloadsPlaylist()
    {
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.Playlists.AddRange(
                new PlaylistEntity
                {
                    Id = SystemPlaylists.DownloadsId,
                    Name = SystemPlaylists.DownloadsName,
                    SourceUrl = SystemPlaylists.DownloadsSourceUrl,
                    IsSystemDownloads = true,
                    PreferredFormat = SystemPlaylists.DownloadsQuality,
                    PreferredDownloaderId = "ytdlp",
                },
                new PlaylistEntity
                {
                    Id = "pl-regular",
                    Name = "Regular",
                    SourceUrl = "stub:regular",
                    PreferredFormat = "auto",
                    PreferredDownloaderId = "ytdlp",
                });
            await db.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_dbFactory);
        services.AddSingleton<SettingsStore>();
        services.AddScoped(sp => new PlaylistStore(
            _dbFactory,
            Array.Empty<ISourceProvider>(),
            new DownloadManager(new EmptyRegistry(), NullLogger<DownloadManager>.Instance),
            NullLogger<PlaylistStore>.Instance));
        using var sp = services.BuildServiceProvider();

        var fakeManager = new CapturingDownloadManager();
        var manual = new ManualDownloadService(
            fakeManager,
            new EmptyRegistry(),
            new NullUrlMetadataResolver(),
            NullLogger<ManualDownloadService>.Instance,
            scopes: sp.GetRequiredService<IServiceScopeFactory>());

        var dir = Path.Combine(_tempDir, "manual-pref");
        Directory.CreateDirectory(dir);

        await manual.DownloadQueryAsync("Artist - Song", dir, DownloadQuality.Any, SystemPlaylists.DownloadsId);
        var downloadsPref = fakeManager.LastQuery?.PreferredDownloaderId;

        await manual.DownloadQueryAsync("Artist - Song", dir, DownloadQuality.Any, "pl-regular");
        var regularPref = fakeManager.LastQuery?.PreferredDownloaderId;

        Assert.Multiple(() =>
        {
            Assert.That(downloadsPref, Is.EqualTo("ytdlp"),
                "Downloads playlist forwards its preferred downloader");
            Assert.That(regularPref, Is.Null,
                "regular playlists must never receive PreferredDownloaderId");
        });
    }

    [Test]
    public async Task PlaylistSnapshots_AddDownloadedTrack_InsertsAtTopContiguouslyWithAddedAt()
    {
        var olderTime = DateTime.UtcNow.AddDays(-2);
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-order",
                Name = "Order Test",
                SourceUrl = "stub:order",
                Tracks = new List<TrackEntity>
                {
                    new() { MelodyId = "old-0", Title = "Old First", Artist = "A", Position = 0, AddedAt = olderTime },
                    new() { MelodyId = "old-1", Title = "Old Second", Artist = "A", Position = 1, AddedAt = olderTime.AddMinutes(-1) },
                },
            });
            await db.SaveChangesAsync();
        }

        var store = new PlaylistStore(
            _dbFactory,
            Array.Empty<ISourceProvider>(),
            new DownloadManager(new EmptyRegistry(), NullLogger<DownloadManager>.Instance),
            NullLogger<PlaylistStore>.Instance);

        var file = Path.Combine(_tempDir, "new.mp3");
        await File.WriteAllBytesAsync(file, TestAudio.MinimalMp3());

        await store.AddManualDownloadAsync(
            "pl-order",
            new Track { Title = "Brand New", Artist = "B", AddedAt = DateTime.UtcNow },
            "new-1",
            file,
            TrackOrigins.Local);

        await using var verify = await _dbFactory.CreateDbContextAsync();
        var rows = await verify.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == "pl-order")
            .OrderBy(t => t.Position)
            .ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(rows.Select(r => r.Position).ToArray(), Is.EqualTo(new[] { 0, 1, 2 }));
            Assert.That(rows.Select(r => r.Title).ToArray(), Is.EqualTo(new[] { "Brand New", "Old First", "Old Second" }));
            Assert.That(rows[0].AddedAt, Is.Not.Null);
            Assert.That(rows[1].AddedAt, Is.EqualTo(olderTime));
        });
    }

    [Test]
    public async Task ApiTrackService_SingleProgressEntryAndClearsStageOnAlreadyExistsAndFailure()
    {
        var manager = new DownloadManager(new EmptyRegistry(), NullLogger<DownloadManager>.Instance);
        var queue = new ApiJobQueue();
        var settings = new SettingsStore(_dbFactory);
        var profiles = new MediaServerProfileStore(settings);
        var downloads = new DownloadsPlaylistService(
            _dbFactory, profiles, settings, NullLogger<DownloadsPlaylistService>.Instance);
        await downloads.EnsureAsync();

        var existingFile = Path.Combine(_tempDir, "existing.mp3");
        await File.WriteAllBytesAsync(existingFile, TestAudio.MinimalMp3());
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.Tracks.Add(new TrackEntity
            {
                PlaylistEntityId = SystemPlaylists.DownloadsId,
                MelodyId = "mel-existing",
                Title = "Existing Song",
                Artist = "The Artist",
                CurrentPath = existingFile,
                DownloadStatus = "downloaded",
                MediaType = "mp3",
                Bitrate = 128,
                Position = 0,
            });
            db.ApiJobs.Add(new ApiJobEntity
            {
                Id = "job-exists",
                Status = "queued",
                Artist = "The Artist",
                Title = "Existing Song",
                RecordingKey = "k-exists",
                TargetPlaylistId = SystemPlaylists.DownloadsId,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            db.ApiJobs.Add(new ApiJobEntity
            {
                Id = "job-missing-pl",
                Status = "queued",
                Artist = "Nobody",
                Title = "Nowhere",
                RecordingKey = "k-missing",
                TargetPlaylistId = "does-not-exist",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var store = new PlaylistStore(
            _dbFactory,
            Array.Empty<ISourceProvider>(),
            manager,
            NullLogger<PlaylistStore>.Instance);
        var library = new DownloadsLibraryService(
            _dbFactory,
            downloads,
            profiles,
            new ArchiveProfileStore(_dbFactory),
            new ArchiveCopyService(_dbFactory, settings, NullLogger<ArchiveCopyService>.Instance),
            new MelodyBridge.Infrastructure.MediaServers.MediaServerLibraryReaderFactory(
                Array.Empty<IMediaServerLibraryReader>()),
            NullLogger<DownloadsLibraryService>.Instance);
        var service = new ApiTrackService(
            _dbFactory, store, downloads, library, queue, manager,
            NullLogger<ApiTrackService>.Instance);

        await service.ProcessJobAsync("job-exists");
        await service.ProcessJobAsync("job-missing-pl");

        Assert.Multiple(() =>
        {
            Assert.That(queue.SnapshotStages().ContainsKey("job-exists"), Is.False,
                "already-exists job must clear live stage");
            Assert.That(queue.SnapshotStages().ContainsKey("job-missing-pl"), Is.False,
                "failed job must clear live stage");
            Assert.That(manager.SnapshotProgress().Any(p => p.MelodyId.StartsWith("api:", StringComparison.Ordinal)), Is.False,
                "ApiTrackService must not emit duplicate api:<jobId> rows into DownloadManager");
        });
    }

    private sealed class RecordingDownloader(string id, string name, List<string> order) : IDownloader
    {
        public string Id => id;
        public string Name => name;
        public PluginCapabilities Capabilities => PluginCapabilities.Any;
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<DownloaderSearchHit?> SearchAsync(TrackQuery query, CancellationToken ct = default)
        {
            order.Add(id);
            return Task.FromResult<DownloaderSearchHit?>(null);
        }
        public Task<DownloaderDownloadResult> DownloadAsync(
            string sourceUrl, string outputDirectory, string? melodyId,
            DownloadQuality? quality = null, CancellationToken ct = default)
            => Task.FromResult(new DownloaderDownloadResult(false, null, "unused"));
    }

    private sealed class ListDownloaderRegistry(IReadOnlyList<IDownloader> list) : IDownloaderRegistry
    {
        public IReadOnlyList<IDownloader> GetAll() => list;
        public IDownloader? Get(string id) => list.FirstOrDefault(d => d.Id == id);
        public IReadOnlyList<IDownloader> GetEnabled() => list;
        public Task SetEnabledAsync(string id, bool enabled) => Task.CompletedTask;
        public bool IsEnabled(string id) => true;
        public Task<int> GetPriorityAsync(string id, CancellationToken ct = default) => Task.FromResult(0);
        public Task SetPriorityAsync(string id, int priority, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOrderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GetConfigAsync(string id, string key, CancellationToken ct = default) => Task.FromResult("");
        public Task SetConfigAsync(string id, string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NullUrlMetadataResolver : IUrlMetadataResolver
    {
        public Task<UrlTrackMetadata?> ResolveAsync(string url, CancellationToken ct = default)
            => Task.FromResult<UrlTrackMetadata?>(null);
    }

    private sealed class CapturingDownloadManager : IDownloadManager
    {
        public TrackQuery? LastQuery { get; private set; }
        public Task<string?> DownloadAsync(string sourceUrl, string outputDirectory, string melodyId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
        public Task<string?> DownloadAsync(string sourceUrl, string outputDirectory, string melodyId, DownloadQuality? quality, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
        public Task<string?> DownloadTrackAsync(TrackQuery query, string outputDirectory, string melodyId, DownloadFallback? fallback = null, string? avoidPluginId = null, CancellationToken ct = default, DownloadJournal? journal = null)
        {
            LastQuery = query;
            return Task.FromResult<string?>(null);
        }
        public Task<string?> DownloadCandidateAsync(DownloadCandidate candidate, TrackQuery query, string outputDirectory, string melodyId, CancellationToken ct = default)
            => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(TrackQuery query, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DownloadCandidate>>(Array.Empty<DownloadCandidate>());
        public Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(TrackQuery query, Action<DownloadCandidate>? onCandidate, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DownloadCandidate>>(Array.Empty<DownloadCandidate>());
        public Task<SourceSearchOutcome> SearchCandidatesDetailedAsync(TrackQuery query, Action<DownloadCandidate>? onCandidate = null, CancellationToken ct = default)
            => Task.FromResult(new SourceSearchOutcome(Array.Empty<DownloadCandidate>(), Array.Empty<SourceSearchProblem>()));
        public Task<CandidateAudioQuality?> ProbeQualityAsync(string pluginId, string sourceUrl, CancellationToken ct = default)
            => Task.FromResult<CandidateAudioQuality?>(null);
        public IReadOnlyList<DownloadProgress> SnapshotProgress() => Array.Empty<DownloadProgress>();
        public void ReportProgress(DownloadProgress progress) { }
        public void UpdateProgressPath(string melodyId, string filePath) { }
        public string? LastFailure(string melodyId) => "stub";
        public string? LastPluginId(string melodyId) => null;
        public string? LastAttemptedPluginId(string melodyId) => null;
    }
}
