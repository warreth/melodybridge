using MelodyBridge.Application.Services.Tasks;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.ApplicationServices;

/// <summary>
/// The Tasks page registry and its SQLite history: a run records its
/// outcome, trigger and duration where a restart can still read them;
/// a second start while a task runs is refused; stop ends the run as
/// cancelled. Real SQLite files throughout, no InMemory provider.
/// </summary>
[TestFixture]
public class TaskRegistryTests
{
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private TaskHistoryStore _history = null!;
    private LoopHeartbeatStore _heartbeats = null!;

    private sealed class FakeTask(
        string id,
        string title,
        Func<CancellationToken, IProgress<TaskProgress>, Task<TaskRunResult>> run,
        bool canStart = true) : IBackgroundTask
    {
        public string Id => id;
        public string Title => title;
        public string Description => "Fake task for tests.";
        public bool CanStart => canStart;
        public string ScheduleLabel => canStart ? "Manual only" : "Every minute";
        public Task<TaskRunResult> RunAsync(CancellationToken ct, IProgress<TaskProgress> progress)
            => run(ct, progress);
    }

    [SetUp]
    public void Setup()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-tasks-{Guid.NewGuid():N}.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
        }
        _history = new TaskHistoryStore(_factory);
        _heartbeats = new LoopHeartbeatStore();
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { /* best effort */ }
        }
    }

    private TaskRegistry Registry(params IBackgroundTask[] tasks)
        => new(tasks, _history, _factory, _heartbeats,
            NullLogger<TaskRegistry>.Instance);

    private static async Task WaitUntilStoppedAsync(TaskRegistry registry, string id)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (registry.IsRunning(id) && DateTime.UtcNow < deadline)
            await Task.Delay(50);
    }

    [Test]
    public async Task Run_RecordsSucceededHistory_AndSnapshotShowsLastRun()
    {
        var registry = Registry(new FakeTask("fake-one", "Fake one",
            (ct, progress) =>
            {
                progress.Report(new TaskProgress(1, 2, "Halfway", null));
                return Task.FromResult(new TaskRunResult("Did the fake work."));
            }));

        Assert.That(registry.TryStart("fake-one"), Is.True);
        await WaitUntilStoppedAsync(registry, "fake-one");

        var recent = await _history.GetRecentAsync("fake-one", 5);
        var snapshot = (await registry.GetSnapshotsAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(recent, Has.Count.EqualTo(1));
            Assert.That(recent[0].Outcome, Is.EqualTo(TaskRunOutcomes.Succeeded));
            Assert.That(recent[0].Trigger, Is.EqualTo(TaskRunOutcomes.Manual));
            Assert.That(recent[0].Summary, Is.EqualTo("Did the fake work."));
            Assert.That(snapshot.State, Is.EqualTo(BackgroundTaskState.Succeeded));
            Assert.That(snapshot.StateText, Is.EqualTo("Succeeded"));
            Assert.That(snapshot.LastDuration, Is.Not.Null);
            Assert.That(snapshot.LastStartedUtc, Is.Not.Null);
        });
    }

    [Test]
    public async Task History_SurvivesANewStoreOverTheSameFile()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-3);
        await _history.RecordRunAsync(new TaskRunRecord(
            "fake-one", started, started + TimeSpan.FromSeconds(42),
            TaskRunOutcomes.Succeeded, "Earlier run.", TaskRunOutcomes.Schedule));

        // A restart is a new store over the same file.
        var reopened = new TaskHistoryStore(_factory);
        var last = await reopened.GetLastPerTaskAsync();

        Assert.Multiple(() =>
        {
            Assert.That(last, Contains.Key("fake-one"));
            Assert.That(last["fake-one"].Duration, Is.EqualTo(TimeSpan.FromSeconds(42)));
            Assert.That(last["fake-one"].Trigger, Is.EqualTo(TaskRunOutcomes.Schedule));
            Assert.That(last["fake-one"].Summary, Is.EqualTo("Earlier run."));
        });
    }

    [Test]
    public async Task History_KeepsOnlyTheLast50RunsPerTask()
    {
        var first = DateTimeOffset.UtcNow.AddHours(-2);
        for (var i = 0; i < 55; i++)
        {
            var started = first.AddSeconds(i);
            await _history.RecordRunAsync(new TaskRunRecord(
                "fake-one", started, started.AddSeconds(1),
                TaskRunOutcomes.Succeeded, $"Run {i}.", TaskRunOutcomes.Manual));
        }

        await using var db = await _factory.CreateDbContextAsync();
        var count = await db.TaskRuns.CountAsync(r => r.TaskKey == "fake-one");
        var recent = await _history.GetRecentAsync("fake-one", 60);

        Assert.Multiple(() =>
        {
            Assert.That(count, Is.EqualTo(50));
            Assert.That(recent, Has.Count.EqualTo(50));
            Assert.That(recent[0].Summary, Is.EqualTo("Run 54."));
            Assert.That(recent.Select(r => r.Summary), Does.Not.Contain("Run 0."));
        });
    }

    [Test]
    public async Task SecondStartWhileRunning_IsRejected()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = Registry(new FakeTask("fake-one", "Fake one",
            async (ct, progress) =>
            {
                progress.Report(new TaskProgress(0, 1, "Waiting", null));
                entered.TrySetResult();
                try { await release.Task.WaitAsync(ct); }
                catch (OperationCanceledException) { throw; }
                return new TaskRunResult("Released.");
            }));

        Assert.That(registry.TryStart("fake-one"), Is.True);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var running = (await registry.GetSnapshotsAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(running.State, Is.EqualTo(BackgroundTaskState.Running));
            Assert.That(running.Progress?.Current, Is.EqualTo("Waiting"));
            Assert.That(registry.TryStart("fake-one"), Is.False,
                "a task may never run twice at once");
        });

        release.SetResult();
        await WaitUntilStoppedAsync(registry, "fake-one");
        var after = await _history.GetRecentAsync("fake-one", 5);
        Assert.That(after.Single().Outcome, Is.EqualTo(TaskRunOutcomes.Succeeded));
    }

    [Test]
    public async Task Stop_CancelsCooperatively_AndRecordsCancelled()
    {
        var registry = Registry(new FakeTask("fake-one", "Fake one",
            async (ct, progress) =>
            {
                await Task.Delay(TimeSpan.FromMinutes(5), ct);
                return new TaskRunResult("Should not get here.");
            }));

        Assert.That(registry.TryStart("fake-one"), Is.True);
        // Give the run a moment to start, then stop it.
        await Task.Delay(200);
        registry.Stop("fake-one");
        await WaitUntilStoppedAsync(registry, "fake-one");

        var recent = await _history.GetRecentAsync("fake-one", 5);
        var snapshot = (await registry.GetSnapshotsAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(recent, Has.Count.EqualTo(1));
            Assert.That(recent[0].Outcome, Is.EqualTo(TaskRunOutcomes.Cancelled));
            Assert.That(snapshot.State, Is.EqualTo(BackgroundTaskState.Cancelled));
            Assert.That(snapshot.StateText, Is.EqualTo("Cancelled"));
        });
    }

    [Test]
    public async Task Failure_RecordsFailedWithTheMessage()
    {
        var registry = Registry(new FakeTask("fake-one", "Fake one",
            (ct, progress) => throw new InvalidOperationException("Boom from the fake.")));

        Assert.That(registry.TryStart("fake-one"), Is.True);
        await WaitUntilStoppedAsync(registry, "fake-one");

        var recent = await _history.GetRecentAsync("fake-one", 5);
        var snapshot = (await registry.GetSnapshotsAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(recent[0].Outcome, Is.EqualTo(TaskRunOutcomes.Failed));
            Assert.That(recent[0].Summary, Does.Contain("Boom from the fake."));
            Assert.That(snapshot.State, Is.EqualTo(BackgroundTaskState.Failed));
        });
    }

    [Test]
    public async Task ScheduleTrigger_IsRecordedAsSchedule()
    {
        var registry = Registry(new FakeTask("fake-one", "Fake one",
            (ct, progress) => Task.FromResult(new TaskRunResult("Scheduled pass."))));

        Assert.That(registry.TryStart("fake-one", TaskTrigger.Schedule), Is.True);
        await WaitUntilStoppedAsync(registry, "fake-one");

        var recent = await _history.GetRecentAsync("fake-one", 5);
        Assert.That(recent[0].Trigger, Is.EqualTo(TaskRunOutcomes.Schedule));
    }

    [Test]
    public async Task WatcherTask_ShowsHeartbeatAndNextRun_AndCannotStart()
    {
        _heartbeats.Beat("fake-loop");
        var watcher = new WatcherTask(
            "fake-loop", "Fake loop", "Watches things.",
            _heartbeats, TimeSpan.FromMinutes(5), "Every 5 minutes");
        var registry = Registry(watcher);

        var snapshot = (await registry.GetSnapshotsAsync()).Single();

        Assert.Multiple(() =>
        {
            Assert.That(registry.TryStart("fake-loop"), Is.False);
            Assert.That(snapshot.IsWatcher, Is.True);
            Assert.That(snapshot.StateText, Is.EqualTo("Monitoring"));
            Assert.That(snapshot.HeartbeatUtc, Is.Not.Null);
            Assert.That(snapshot.NextRunUtc,
                Is.GreaterThan(DateTimeOffset.UtcNow).And.LessThan(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(6)));
        });
    }

    [Test]
    public async Task ApiQueue_CountsQueuedAndRunningJobs()
    {
        _heartbeats.Beat(LoopHeartbeatStore.Keys.ApiJobWorker);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ApiJobs.Add(new ApiJobEntity { Status = "queued" });
            db.ApiJobs.Add(new ApiJobEntity { Status = "queued" });
            db.ApiJobs.Add(new ApiJobEntity { Status = "downloading" });
            db.ApiJobs.Add(new ApiJobEntity { Status = "completed" });
            await db.SaveChangesAsync();
        }
        var registry = Registry();

        var queue = await registry.GetApiQueueAsync();

        Assert.Multiple(() =>
        {
            Assert.That(queue.Queued, Is.EqualTo(2));
            Assert.That(queue.Running, Is.EqualTo(1));
            Assert.That(queue.WorkerHeartbeatUtc, Is.Not.Null);
        });
    }
}
