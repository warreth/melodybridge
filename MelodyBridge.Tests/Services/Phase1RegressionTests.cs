using System.Net;
using System.Text;
using MelodyBridge.Application.Services.Tasks;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using MelodyBridge.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public sealed class Phase1RegressionTests
{
    private string _tempDir = "";
    private string _dbPath = "";
    private TestSqliteFactory _dbFactory = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mb_phase1_{Guid.NewGuid():N}");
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
    public void EffectiveSourceProfileId_HonorsPerPlaylistOverrideAndPrimary()
    {
        var profile = new ArchiveProfileEntity
        {
            Id = "jf-managed",
            Name = "Jellyfin",
            RootPath = "/music/jf",
            SourceProfileId = "opus-default",
            ManagedBy = "jellyfin",
        };

        Assert.That(ArchiveCopyService.EffectiveSourceProfileId(profile, null), Is.EqualTo("opus-default"));
        Assert.That(ArchiveCopyService.EffectiveSourceProfileId(profile, new PlaylistEntity()), Is.EqualTo("opus-default"));

        var customPlaylist = new PlaylistEntity { JellyfinSourceArchiveProfileId = "mp3-car" };
        Assert.That(ArchiveCopyService.EffectiveSourceProfileId(profile, customPlaylist), Is.EqualTo("mp3-car"));

        var primaryPlaylist = new PlaylistEntity { JellyfinSourceArchiveProfileId = SyncSourceVariants.Primary };
        Assert.That(ArchiveCopyService.EffectiveSourceProfileId(profile, primaryPlaylist), Is.Null);
    }

    [Test]
    public async Task LibraryHygieneAudit_FlagsIssuesAndRefusesUnsafeDeletes()
    {
        var managedRoot = Path.Combine(_tempDir, "jf-managed");
        var artistDir = Path.Combine(managedRoot, "Artist", "Album");
        var emptyDir = Path.Combine(managedRoot, "EmptyArtist");
        Directory.CreateDirectory(artistDir);
        Directory.CreateDirectory(emptyDir);

        var opusPath = Path.Combine(artistDir, "Song.opus");
        var flacPath = Path.Combine(artistDir, "Song.flac");
        var dupPath = Path.Combine(artistDir, "Song (2).opus");
        var soloUnrefPath = Path.Combine(artistDir, "OnlyCopy.opus");
        await File.WriteAllBytesAsync(opusPath, [1, 2, 3, 4]);
        await File.WriteAllBytesAsync(flacPath, [5, 6, 7, 8]);
        await File.WriteAllBytesAsync(dupPath, [9, 10, 11, 12]);
        await File.WriteAllBytesAsync(soloUnrefPath, [13, 14, 15, 16]);

        var missingScanDir = Path.Combine(_tempDir, "does-not-exist");

        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.ScanLocations.Add(new ScanLocationEntity { Path = missingScanDir });
            db.Playlists.Add(new PlaylistEntity { Id = "pl-1", Name = "Test Playlist", SourceUrl = "https://example.com/pl-1" });
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "jf-1",
                Name = "Jellyfin",
                RootPath = managedRoot,
                ManagedBy = "jellyfin",
                Enabled = true,
            });
            db.Tracks.Add(new TrackEntity
            {
                PlaylistEntityId = "pl-1",
                Title = "Song",
                Artist = "Artist",
                DownloadStatus = "downloaded",
                CurrentPath = opusPath,
            });
            await db.SaveChangesAsync();
        }

        var settings = new SettingsStore(_dbFactory);
        var service = new LibraryHygieneAuditService(
            _dbFactory, settings, NullLogger<LibraryHygieneAuditService>.Instance);

        var report = await service.ScanAsync();

        Assert.That(report.MissingScanLocations, Is.EqualTo(1));
        Assert.That(report.DualFormatManagedFiles, Is.EqualTo(1));
        Assert.That(report.DuplicateSuffixFiles, Is.EqualTo(1));
        Assert.That(report.EmptyFolders, Is.GreaterThanOrEqualTo(1));

        var (deleted, skipped, errors) = await service.DeleteConfirmedAsync([opusPath, flacPath, dupPath, soloUnrefPath, emptyDir]);
        Assert.That(errors, Is.Empty);
        // Referenced opusPath and unreferenced soloUnrefPath (no healthy sibling) stay safe;
        // flacPath, dupPath (siblings of referenced opusPath in managed root), and emptyDir are removed.
        Assert.That(deleted, Is.EqualTo(3));
        Assert.That(skipped, Is.EqualTo(2));
        Assert.That(File.Exists(opusPath), Is.True);
        Assert.That(File.Exists(soloUnrefPath), Is.True);
        Assert.That(File.Exists(flacPath), Is.False);
        Assert.That(File.Exists(dupPath), Is.False);
        Assert.That(Directory.Exists(emptyDir), Is.False);
    }

    [Test]
    public async Task JellyfinLibraryReader_CachesUserIdAndSkipsUnchangedPlaylist()
    {
        JellyfinLibraryReader.ResetScanCooldown();
        var userCalls = 0;
        var catalogCalls = 0;
        var itemsCalls = 0;

        var handler = new FakeHttpHandler(req =>
        {
            var path = req.RequestUri?.PathAndQuery ?? "";
            if (path.Contains("/Users", StringComparison.OrdinalIgnoreCase) && !path.Contains("/Items", StringComparison.OrdinalIgnoreCase))
            {
                userCalls++;
                return JsonResponse("[{\"Id\":\"user-1\",\"Name\":\"Admin\",\"Policy\":{\"IsAdministrator\":true}}]");
            }
            if (path.Contains("IncludeItemTypes=Playlist", StringComparison.OrdinalIgnoreCase))
            {
                catalogCalls++;
                return JsonResponse("{\"Items\":[{\"Id\":\"pl-1\",\"Name\":\"Gym\",\"Etag\":\"etag-1\",\"ChildCount\":1,\"DateLastMediaAdded\":\"2026-01-01T00:00:00Z\"}]}");
            }
            if (path.Contains("/Playlists/pl-1/Items", StringComparison.OrdinalIgnoreCase))
            {
                itemsCalls++;
                return JsonResponse("{\"Items\":[{\"Id\":\"t-1\",\"Name\":\"Track\",\"Artists\":[\"Artist\"],\"Path\":\"/music/t.opus\"}],\"TotalRecordCount\":1}");
            }
            return JsonResponse("{}");
        });

        using var http = new HttpClient(handler);
        var reader = new JellyfinLibraryReader(http, NullLogger<JellyfinLibraryReader>.Instance);
        var conn = new MediaServerConnection("http://jf-test.local", "key", "user-1");

        var first = await reader.ReadPlaylistAsync(conn, "Gym", skipIfUnchanged: true);
        Assert.That(first.Complete, Is.True);
        Assert.That(first.Tracks, Has.Count.EqualTo(1));
        Assert.That(itemsCalls, Is.EqualTo(1));

        var second = await reader.ReadPlaylistAsync(conn, "Gym", skipIfUnchanged: true);
        Assert.That(second.Complete, Is.False);
        Assert.That(second.Tracks, Is.Empty);
        Assert.That(itemsCalls, Is.EqualTo(1));
        Assert.That(userCalls, Is.EqualTo(0));
        Assert.That(catalogCalls, Is.GreaterThanOrEqualTo(1));

        JellyfinLibraryReader.ResetScanCooldown();
    }

    [Test]
    public void LogAreasAndSources_MapNewCategoriesCorrectly()
    {
        Assert.That(LogAreas.FromCategory("MelodyBridge.Infrastructure.Services.SpotifyWriteBackService"), Is.EqualTo("Sync"));
        Assert.That(LogAreas.FromCategory("MelodyBridge.Infrastructure.Services.DownloadsLibraryService"), Is.EqualTo("Sync"));
        Assert.That(LogAreas.FromCategory("MelodyBridge.Infrastructure.Services.LibraryHygieneAuditService"), Is.EqualTo("Library"));
        Assert.That(LogSources.FromCategory("MelodyBridge.Infrastructure.Services.DownloadsLibraryService"), Is.Not.EqualTo("Waterfall"));
    }

    [Test]
    public async Task TaskHistoryStore_GetLastPerTaskAsync_ReturnsLatestRowPerKey()
    {
        var store = new TaskHistoryStore(_dbFactory);
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        await store.RecordRunAsync(new TaskRunRecord("alpha", t0, t0.AddSeconds(5), TaskRunOutcomes.Failed, "old", TaskRunOutcomes.Manual));
        await store.RecordRunAsync(new TaskRunRecord("alpha", t0.AddMinutes(5), t0.AddMinutes(5).AddSeconds(3), TaskRunOutcomes.Succeeded, "new", TaskRunOutcomes.Manual));
        await store.RecordRunAsync(new TaskRunRecord("beta", t0, t0.AddSeconds(2), TaskRunOutcomes.Succeeded, "only", TaskRunOutcomes.Schedule));

        var latest = await store.GetLastPerTaskAsync();
        Assert.That(latest, Has.Count.EqualTo(2));
        Assert.That(latest["alpha"].Summary, Is.EqualTo("new"));
        Assert.That(latest["alpha"].Outcome, Is.EqualTo(TaskRunOutcomes.Succeeded));
        Assert.That(latest["beta"].Summary, Is.EqualTo("only"));
    }

    [Test]
    public void AutoSyncCycleSummary_IncludesSpotifyTargets()
    {
        var summary = AutoSyncBackgroundService.CycleSummary(
            new AutoSyncCycleResult(2, 1, 0, false, SpotifyTargetsPushed: 3));
        Assert.That(summary, Does.Contain("2 playlists"));
        Assert.That(summary, Does.Contain("1 liked source"));
        Assert.That(summary, Does.Contain("3 Spotify targets"));
    }

    [Test]
    public async Task TaskRegistry_OneShotWatcherAndExternalCancel()
    {
        var beats = new LoopHeartbeatStore();
        beats.Beat("cover-warmup");
        var oneShot = new WatcherTask("cover-warmup", "Cover warmup", "Runs once.", beats, null, "Startup", isOneShot: true);
        var externalTask = new FakeExternalTask();
        var history = new TaskHistoryStore(_dbFactory);
        var registry = new TaskRegistry([oneShot, externalTask], history, _dbFactory, beats);

        var snapshots = await registry.GetSnapshotsAsync();
        var warmupSnap = snapshots.Single(s => s.Id == "cover-warmup");
        Assert.That(warmupSnap.StateText, Is.EqualTo("Completed"));

        registry.Stop(externalTask.Id);
        Assert.That(externalTask.CancelRequested, Is.True);
    }

    [Test]
    public async Task LibraryHygieneAudit_DoesNotFlagConfiguredSyncJobM3uAsStale()
    {
        var musicRoot = Path.Combine(_tempDir, "music");
        Directory.CreateDirectory(musicRoot);
        var activeM3u = Path.Combine(musicRoot, "Active.m3u");
        var staleM3u = Path.Combine(musicRoot, "Orphan.m3u");
        await File.WriteAllTextAsync(activeM3u, "#EXTM3U\n");
        await File.WriteAllTextAsync(staleM3u, "#EXTM3U\n");

        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            db.DownloaderSettings.Add(new DownloaderSettingEntity { ProviderId = "", Key = "music_path", Value = musicRoot });
            db.Playlists.Add(new PlaylistEntity { Id = "pl-m3u", Name = "Active", SourceUrl = "https://example.com/pl-m3u" });
            db.SyncJobs.Add(new SyncJobEntity
            {
                Name = "Active M3U",
                SourceId = "pl-m3u",
                M3uOutputPath = activeM3u,
            });
            await db.SaveChangesAsync();
        }

        var service = new LibraryHygieneAuditService(
            _dbFactory, new SettingsStore(_dbFactory), NullLogger<LibraryHygieneAuditService>.Instance);
        var report = await service.ScanAsync();

        Assert.That(report.Items.Any(i => i.Category == "stale_m3u" && i.Path == activeM3u), Is.False);
        Assert.That(report.Items.Any(i => i.Category == "stale_m3u" && i.Path == staleM3u && i.SafeToDelete), Is.True);

        var (deleted, skipped, errors) = await service.DeleteConfirmedAsync([activeM3u, staleM3u]);
        Assert.That(errors, Is.Empty);
        Assert.That(deleted, Is.EqualTo(1));
        Assert.That(skipped, Is.EqualTo(1));
        Assert.That(File.Exists(activeM3u), Is.True);
        Assert.That(File.Exists(staleM3u), Is.False);
    }

    [Test]
    public async Task JellyfinLibraryReader_TriggerPathRefreshAsync_UsesMediaUpdatedAndMusicOnlyFallback()
    {
        JellyfinLibraryReader.ResetScanCooldown();
        var calls = new List<(HttpMethod Method, string Path)>();

        var handler = new FakeHttpHandler(req =>
        {
            var path = req.RequestUri?.PathAndQuery ?? "";
            calls.Add((req.Method, path));
            if (path.Contains("/Library/VirtualFolders", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("[{\"Name\":\"Music\",\"CollectionType\":\"music\",\"ItemId\":\"music-lib-1\",\"Locations\":[\"/music/jf\"]},{\"Name\":\"Movies\",\"CollectionType\":\"movies\",\"ItemId\":\"movies-1\",\"Locations\":[\"/movies\"]}]");
            }
            if (path.Contains("/ScheduledTasks", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("[]");
            }
            return JsonResponse("{}");
        });

        using var http = new HttpClient(handler);
        var reader = new JellyfinLibraryReader(http, NullLogger<JellyfinLibraryReader>.Instance);
        var conn = new MediaServerConnection("http://jf-path.local", "key", "user-1");

        // Matching path uses POST /Library/Media/Updated without full scan.
        var okPath = await reader.TriggerPathRefreshAsync(conn, ["/music/jf/Artist/Album/Track.opus"]);
        Assert.That(okPath, Is.True);
        Assert.That(calls.Any(c => c.Method == HttpMethod.Post && c.Path.Contains("/Library/Media/Updated", StringComparison.OrdinalIgnoreCase)), Is.True);
        Assert.That(calls.Any(c => c.Path.Contains("/Library/Refresh", StringComparison.OrdinalIgnoreCase)), Is.False);

        // Non-matching path falls back to Music-only POST /Items/music-lib-1/Refresh, never /Library/Refresh.
        calls.Clear();
        var okFallback = await reader.TriggerPathRefreshAsync(conn, ["/other/folder/Track.opus"]);
        Assert.That(okFallback, Is.True);
        Assert.That(calls.Any(c => c.Method == HttpMethod.Post && c.Path.Contains("/Items/music-lib-1/Refresh", StringComparison.OrdinalIgnoreCase)), Is.True);
        Assert.That(calls.Any(c => c.Path.Contains("/Library/Refresh", StringComparison.OrdinalIgnoreCase)), Is.False);

        JellyfinLibraryReader.ResetScanCooldown();
    }

    private sealed class FakeExternalTask : IBackgroundTask
    {
        public bool CancelRequested { get; private set; }
        public string Id => "ext-job";
        public string Title => "Ext";
        public string Description => "External";
        public bool CanStart => true;
        public string ScheduleLabel => "Manual";
        public bool IsRunningExternally => true;
        public bool TryCancelExternal()
        {
            CancelRequested = true;
            return true;
        }
        public Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
            => Task.FromResult(new TaskRunResult("ok"));
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
}
