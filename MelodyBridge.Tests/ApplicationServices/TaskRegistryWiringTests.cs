using System.Reflection;
using MelodyBridge.Application.Services.Tasks;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Scanning;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.ApplicationServices;

/// <summary>
/// The entry-point wiring: runs started the way the Library, Advanced
/// and Attention pages start them (through the registry, with the
/// page's argument) record manual history, and a service held by a
/// scheduled or page-started run outside the registry shows Running
/// on the Tasks page and refuses a second start. Real SQLite files
/// and the real wrappers throughout.
/// </summary>
[TestFixture]
public class TaskRegistryWiringTests
{
    private string _dbPath = null!;
    private string _dir = null!;
    private TestSqliteFactory _factory = null!;
    private TaskHistoryStore _history = null!;
    private LoopHeartbeatStore _heartbeats = null!;
    private SettingsStore _settings = null!;

    private sealed class FakeExternalTask : IBackgroundTask
    {
        public bool External;
        public string Id => "fake-external";
        public string Title => "Fake external";
        public string Description => "Fake task for tests.";
        public bool CanStart => true;
        public string ScheduleLabel => "Manual only";
        public bool IsRunningExternally => External;
        public Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
            => Task.FromResult(new TaskRunResult("Ran."));
    }

    private sealed class FakeRepairRunner : IAttentionRepairRunner
    {
        private AttentionRepairRun? _current;
        private int _generation;
        public AttentionRepairPlan? StartedPlan { get; private set; }
        public TimeSpan FinishDelay { get; set; } = TimeSpan.FromMilliseconds(60);
        public int StopCalls { get; private set; }
        public event Action? Changed;
        public AttentionRepairRun? Current => _current;
        public bool IsRunning => _current?.State == AttentionRepairState.Running;

        public bool Start(AttentionRepairPlan plan)
        {
            StartedPlan = plan;
            var generation = Interlocked.Increment(ref _generation);
            _current = new AttentionRepairRun(
                plan.Total, 0, 0, 0, "Working", AttentionRepairState.Running,
                DateTime.UtcNow, null, null, null, Array.Empty<string>());
            Changed?.Invoke();
            _ = Task.Run(async () =>
            {
                await Task.Delay(FinishDelay);
                if (Volatile.Read(ref _generation) != generation) return;
                if (_current?.State != AttentionRepairState.Running) return;
                _current = _current with
                {
                    State = AttentionRepairState.Finished,
                    FinishedAtUtc = DateTime.UtcNow,
                    Summary = "Fake repair finished.",
                };
                Changed?.Invoke();
            });
            return true;
        }

        public void Stop()
        {
            StopCalls++;
            Interlocked.Increment(ref _generation);
            if (_current?.State == AttentionRepairState.Running)
            {
                _current = _current with
                {
                    State = AttentionRepairState.Stopped,
                    FinishedAtUtc = DateTime.UtcNow,
                    Summary = "Stopped by test.",
                };
            }
            Changed?.Invoke();
        }
    }

    [SetUp]
    public void Setup()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-tasks-wiring-{Guid.NewGuid():N}.db");
        _dir = Path.Combine(Path.GetTempPath(), $"mb-tasks-wiring-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }
        _history = new TaskHistoryStore(_factory);
        _heartbeats = new LoopHeartbeatStore();
        _settings = new SettingsStore(_factory);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { /* best effort */ }
        }
    }

    private TaskRegistry Registry(params IBackgroundTask[] tasks)
        => new(tasks, _history, _factory, _heartbeats,
            NullLogger<TaskRegistry>.Instance);

    private static IServiceScopeFactory EmptyScopes()
        => new ServiceCollection().BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    private static SemaphoreSlim StaticGate(Type type, string field)
    {
        var info = type.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"No static gate {field} on {type.Name}");
        return (SemaphoreSlim)info.GetValue(null)!;
    }

    private static SemaphoreSlim InstanceGate(object instance, string field)
    {
        var info = instance.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"No gate {field} on {instance.GetType().Name}");
        return (SemaphoreSlim)info.GetValue(instance)!;
    }

    [Test]
    public async Task ExternalRun_ShowsRunning_AndRejectsStart()
    {
        var task = new FakeExternalTask { External = true };
        var registry = Registry(task);

        var running = (await registry.GetSnapshotsAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(running.State, Is.EqualTo(BackgroundTaskState.Running));
            Assert.That(running.StateText, Is.EqualTo("Running"));
            Assert.That(registry.TryStart("fake-external"), Is.False);
        });

        task.External = false;
        Assert.That(registry.TryStart("fake-external"), Is.True);
        await registry.WaitForRunAsync("fake-external");
    }

    [Test]
    public async Task GateHeld_DownloadsCleanupShowsRunningAndRejectsStart()
    {
        var gate = StaticGate(typeof(DownloadsCleanupService), "RunGate");
        Assert.That(gate.Wait(0), Is.True);
        try
        {
            var registry = Registry(new DownloadsCleanupTask(EmptyScopes(), _heartbeats));
            var snapshot = (await registry.GetSnapshotsAsync()).Single();

            Assert.Multiple(() =>
            {
                Assert.That(DownloadsCleanupService.IsRunning, Is.True);
                Assert.That(snapshot.State, Is.EqualTo(BackgroundTaskState.Running));
                Assert.That(registry.TryStart("downloads-cleanup"), Is.False);
            });
        }
        finally
        {
            gate.Release();
        }
        Assert.That(DownloadsCleanupService.IsRunning, Is.False);
    }

    [Test]
    public async Task GateHeld_ScannerShowsRunningAndRejectsStart()
    {
        var gate = StaticGate(typeof(LibraryScanner), "ScanGate");
        Assert.That(gate.Wait(0), Is.True);
        try
        {
            var registry = Registry(new LibraryScanTask(
                EmptyScopes(), NullLogger<LibraryScanTask>.Instance));
            var snapshot = (await registry.GetSnapshotsAsync()).Single();

            Assert.Multiple(() =>
            {
                Assert.That(LibraryScanner.AnyScanRunning, Is.True);
                Assert.That(snapshot.State, Is.EqualTo(BackgroundTaskState.Running));
                Assert.That(registry.TryStart("library-scan"), Is.False);
            });
        }
        finally
        {
            gate.Release();
        }
        Assert.That(LibraryScanner.AnyScanRunning, Is.False);
    }

    [Test]
    public async Task GateHeld_TwoWaySyncShowsRunningAndRejectsStart()
    {
        var gate = StaticGate(typeof(TwoWaySyncService), "PollGate");
        Assert.That(gate.Wait(0), Is.True);
        try
        {
            var registry = Registry(new TwoWaySyncTask(
                EmptyScopes(), _settings, _heartbeats));
            var snapshot = (await registry.GetSnapshotsAsync()).Single();

            Assert.Multiple(() =>
            {
                Assert.That(TwoWaySyncService.IsRunning, Is.True);
                Assert.That(snapshot.State, Is.EqualTo(BackgroundTaskState.Running));
                Assert.That(registry.TryStart("two-way-sync"), Is.False);
            });
        }
        finally
        {
            gate.Release();
        }
        Assert.That(TwoWaySyncService.IsRunning, Is.False);
    }

    [Test]
    public async Task GateHeld_FileRenameShowsRunningAndRejectsStart()
    {
        var renamer = new FileNameRenamer(_factory, _settings,
            NullLogger<FileNameRenamer>.Instance);
        var gate = InstanceGate(renamer, "_runGate");
        Assert.That(gate.Wait(0), Is.True);
        try
        {
            var registry = Registry(new FileRenameTask(renamer));
            var snapshot = (await registry.GetSnapshotsAsync()).Single();

            Assert.Multiple(() =>
            {
                Assert.That(renamer.IsRunning, Is.True);
                Assert.That(snapshot.State, Is.EqualTo(BackgroundTaskState.Running));
                Assert.That(registry.TryStart("file-rename"), Is.False);
            });
        }
        finally
        {
            gate.Release();
        }
        Assert.That(renamer.IsRunning, Is.False);
    }

    [Test]
    public async Task PagePath_LibraryScan_RecordsManualHistory()
    {
        using var db = _factory.CreateDbContext();
        db.ScanLocations.Add(new ScanLocationEntity { Path = _dir });
        db.SaveChanges();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        services.AddSingleton(_settings);
        services.AddSingleton(new DataChangeTracker());
        services.AddScoped<MelodyBridgeDbContext>(_ => _factory.CreateDbContext());
        services.AddScoped<ILibraryScanner, LibraryScanner>();
        services.AddSingleton(sp => new LocalScanService(
            _factory, _settings, sp.GetRequiredService<DataChangeTracker>(),
            NullLogger<LocalScanService>.Instance));
        using var provider = services.BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();

        var registry = Registry(new LibraryScanTask(
            scopes, NullLogger<LibraryScanTask>.Instance));

        // The Library page button path: registry start, then wait.
        Assert.That(registry.TryStart("library-scan"), Is.True);
        await registry.WaitForRunAsync("library-scan");

        var recent = await _history.GetRecentAsync("library-scan", 5);
        Assert.Multiple(() =>
        {
            Assert.That(recent, Has.Count.EqualTo(1));
            Assert.That(recent[0].Trigger, Is.EqualTo(TaskRunOutcomes.Manual));
            Assert.That(recent[0].Outcome, Is.EqualTo(TaskRunOutcomes.Succeeded));
            Assert.That(recent[0].Summary, Does.Contain("Scanned 1 location(s): 0 files with MELODY_ID"));
        });
    }

    [Test]
    public async Task PagePath_FileRename_RecordsManualHistory()
    {
        var renamer = new FileNameRenamer(_factory, _settings,
            NullLogger<FileNameRenamer>.Instance);
        var registry = Registry(new FileRenameTask(renamer));

        // The Advanced page button path.
        Assert.That(registry.TryStart("file-rename"), Is.True);
        await registry.WaitForRunAsync("file-rename");

        var recent = await _history.GetRecentAsync("file-rename", 5);
        Assert.Multiple(() =>
        {
            Assert.That(recent, Has.Count.EqualTo(1));
            Assert.That(recent[0].Trigger, Is.EqualTo(TaskRunOutcomes.Manual));
            Assert.That(recent[0].Outcome, Is.EqualTo(TaskRunOutcomes.Succeeded));
            Assert.That(recent[0].Summary, Does.Contain("Renamed 0 tracks"));
        });
    }

    [Test]
    public async Task PagePath_ArchiveBackfillProfileArgument_RunsOnlyThatProfile()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "prof-a", Name = "Alpha", RootPath = _dir, Enabled = true,
            });
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "prof-b", Name = "Beta", RootPath = _dir, Enabled = true,
            });
            db.SaveChanges();
        }

        var copies = new ArchiveCopyService(_factory, _settings,
            NullLogger<ArchiveCopyService>.Instance);
        var backfill = new ArchiveBackfillService(copies,
            NullLogger<ArchiveBackfillService>.Instance);
        var registry = Registry(new ArchiveBackfillTask(backfill, _factory));

        // The Library destination button path: one profile id argument.
        Assert.That(registry.TryStart("archive-backfill", TaskTrigger.Manual, "prof-b"), Is.True);
        await registry.WaitForRunAsync("archive-backfill");

        var recent = await _history.GetRecentAsync("archive-backfill", 5);
        Assert.Multiple(() =>
        {
            Assert.That(recent, Has.Count.EqualTo(1));
            Assert.That(recent[0].Trigger, Is.EqualTo(TaskRunOutcomes.Manual));
            Assert.That(recent[0].Outcome, Is.EqualTo(TaskRunOutcomes.Succeeded));
            Assert.That(recent[0].Summary, Does.Contain("1 archive profile"));
        });

        // An unknown profile id answers honestly instead of running all.
        Assert.That(registry.TryStart("archive-backfill", TaskTrigger.Manual, "missing"), Is.True);
        await registry.WaitForRunAsync("archive-backfill");
        var after = await _history.GetRecentAsync("archive-backfill", 5);
        Assert.That(after[0].Summary, Does.Contain("not found"));
    }

    [Test]
    public async Task PagePath_AttentionRepairSafeArgument_SkipsUnsafeSteps()
    {
        using (var db = _factory.CreateDbContext())
        {
            var playlist = new PlaylistEntity
            {
                Id = "pl-attention", Name = "Attention test",
                SourceUrl = "https://example.com/list",
            };
            db.Playlists.Add(playlist);
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "att-failed", Title = "Failed song", Artist = "Artist",
                PlaylistEntityId = playlist.Id, DownloadStatus = "failed",
                DownloadError = "no source had this track",
            });
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "att-review", Title = "Review song", Artist = "Artist",
                PlaylistEntityId = playlist.Id, DownloadStatus = "needs-review",
                ReviewKind = "length", ReviewText = "wrong length",
            });
            db.SaveChanges();
        }

        var runner = new FakeRepairRunner();
        var task = new AttentionRepairTask(runner, new AttentionService(_factory),
            NullLogger<AttentionRepairTask>.Instance);
        var registry = Registry(task);

        // The Attention page Fix all path in Simple mode: "safe".
        Assert.That(registry.TryStart("attention-repair", TaskTrigger.Manual, "safe"), Is.True);
        await registry.WaitForRunAsync("attention-repair");

        var safePlan = runner.StartedPlan;
        Assert.Multiple(() =>
        {
            Assert.That(safePlan, Is.Not.Null);
            Assert.That(safePlan!.Steps.SelectMany(s => s.TrackIds),
                Does.Contain(dbTrackId("att-failed")));
            Assert.That(safePlan.Steps.SelectMany(s => s.TrackIds),
                Does.Not.Contain(dbTrackId("att-review")));
        });

        // Full argument runs every group, unsafe included.
        Assert.That(registry.TryStart("attention-repair"), Is.True);
        await registry.WaitForRunAsync("attention-repair");
        var fullPlan = runner.StartedPlan;
        Assert.That(fullPlan!.Steps.SelectMany(s => s.TrackIds),
            Does.Contain(dbTrackId("att-review")));

        var recent = await _history.GetRecentAsync("attention-repair", 5);
        Assert.Multiple(() =>
        {
            Assert.That(recent, Has.Count.EqualTo(2));
            Assert.That(recent.All(r => r.Trigger == TaskRunOutcomes.Manual
                && r.Outcome == TaskRunOutcomes.Succeeded), Is.True);
        });

        int dbTrackId(string melodyId)
        {
            using var db = _factory.CreateDbContext();
            return db.Tracks.AsNoTracking()
                .Single(t => t.MelodyId == melodyId).Id;
        }
    }

    [Test]
    public async Task RegistryStop_AttentionRepair_RecordsCancelledNotFailed()
    {
        using (var db = _factory.CreateDbContext())
        {
            var playlist = new PlaylistEntity
            {
                Id = "pl-attention-stop", Name = "Stop test",
                SourceUrl = "https://example.com/list",
            };
            db.Playlists.Add(playlist);
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "att-stop", Title = "Stop song", Artist = "Artist",
                PlaylistEntityId = playlist.Id, DownloadStatus = "failed",
                DownloadError = "no source had this track",
            });
            db.SaveChanges();
        }

        var runner = new FakeRepairRunner { FinishDelay = TimeSpan.FromMinutes(1) };
        var task = new AttentionRepairTask(runner, new AttentionService(_factory),
            NullLogger<AttentionRepairTask>.Instance);
        var registry = Registry(task);

        Assert.That(registry.TryStart("attention-repair"), Is.True);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!runner.IsRunning && DateTime.UtcNow < deadline)
            await Task.Delay(25);
        Assert.That(runner.IsRunning, Is.True, "the fake repair must be running before the stop");

        // The Tasks page and Attention page stop path: registry stop
        // cancels the run token, which stops the runner through the
        // task's own registration.
        registry.Stop("attention-repair");
        await registry.WaitForRunAsync("attention-repair");

        var recent = await _history.GetRecentAsync("attention-repair", 5);
        Assert.Multiple(() =>
        {
            Assert.That(runner.StopCalls, Is.GreaterThanOrEqualTo(1),
                "registry stop must reach the runner through the task token");
            Assert.That(recent, Has.Count.EqualTo(1));
            Assert.That(recent[0].Outcome, Is.EqualTo(TaskRunOutcomes.Cancelled),
                "a user stop is cancelled, not failed");
            Assert.That(recent[0].Trigger, Is.EqualTo(TaskRunOutcomes.Manual));
        });
    }

    [Test]
    public async Task PagePath_TwoWaySyncOff_RecordsManualHistory()
    {
        await _settings.SetAsync("two_way_sync_enabled", "false");
        var registry = Registry(new TwoWaySyncTask(
            EmptyScopes(), _settings, _heartbeats));

        Assert.That(registry.TryStart("two-way-sync"), Is.True);
        await registry.WaitForRunAsync("two-way-sync");

        var recent = await _history.GetRecentAsync("two-way-sync", 5);
        Assert.Multiple(() =>
        {
            Assert.That(recent, Has.Count.EqualTo(1));
            Assert.That(recent[0].Trigger, Is.EqualTo(TaskRunOutcomes.Manual));
            Assert.That(recent[0].Outcome, Is.EqualTo(TaskRunOutcomes.Succeeded));
            Assert.That(recent[0].Summary, Does.Contain("off in Settings"));
        });
    }
}
