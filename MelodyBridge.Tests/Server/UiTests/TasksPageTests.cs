using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MelodyBridge.Application.Services.Tasks;
using MelodyBridge.Server.Components.Pages;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// The Tasks page states: empty (nothing registered), running with
/// progress, completed, failed and stopped. A fake registry feeds the
/// page canned snapshots; the real registry and its SQLite history are
/// covered by TaskRegistryTests.
/// </summary>
[TestFixture]
[Category("UI")]
public class TasksPageTests
{
    private BunitContext _ctx = null!;

    private sealed class FakeRegistry(IReadOnlyList<BackgroundTaskSnapshot> snapshots) : ITaskRegistry
    {
        public List<string> Started { get; } = new();
        public List<string> Stopped { get; } = new();

        public event Action? Changed;

        public bool TryStart(string taskId) => TryStart(taskId, TaskTrigger.Manual);

        public bool TryStart(string taskId, TaskTrigger trigger)
            => TryStart(taskId, trigger, null);

        public bool TryStart(string taskId, TaskTrigger trigger, string? argument)
        {
            Started.Add(argument is null ? taskId : $"{taskId}:{argument}");
            return true;
        }

        public void Stop(string taskId) => Stopped.Add(taskId);

        public bool IsRunning(string taskId)
            => snapshots.Any(s => s.Id == taskId && s.State == BackgroundTaskState.Running);

        public Task WaitForRunAsync(string taskId, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<BackgroundTaskSnapshot>> GetSnapshotsAsync(
            CancellationToken ct = default)
            => Task.FromResult(snapshots);

        public Task<ApiQueueSnapshot> GetApiQueueAsync(CancellationToken ct = default)
            => Task.FromResult(new ApiQueueSnapshot(3, 1, DateTimeOffset.UtcNow));

        public void RaiseChanged() => Changed?.Invoke();
    }

    private static BackgroundTaskSnapshot Snapshot(
        string id, string title, BackgroundTaskState state, string stateText,
        TaskProgress? progress = null, string? summary = null, bool canStart = true,
        string? trigger = null, TimeSpan? duration = null)
        => new(
            id, title, "Does fake work.", canStart, !canStart, state, stateText,
            progress,
            state == BackgroundTaskState.Idle ? null : DateTimeOffset.UtcNow.AddMinutes(-2),
            state == BackgroundTaskState.Idle ? null : DateTimeOffset.UtcNow.AddMinutes(-1),
            duration ?? (state == BackgroundTaskState.Idle ? null : TimeSpan.FromSeconds(42)),
            state == BackgroundTaskState.Succeeded ? "succeeded"
                : state == BackgroundTaskState.Failed ? "failed"
                : state == BackgroundTaskState.Cancelled ? "cancelled" : null,
            summary, trigger,
            canStart ? null : DateTimeOffset.UtcNow.AddMinutes(4),
            canStart ? "Manual only" : "Every minute",
            canStart ? null : DateTimeOffset.UtcNow.AddMinutes(-1));

    [SetUp]
    public void Setup() => _ctx = new BunitContext();

    [TearDown]
    public void TearDown() => _ctx.Dispose();

    private IRenderedComponent<Tasks> Render(FakeRegistry registry)
    {
        _ctx.Services.AddSingleton<ITaskRegistry>(registry);
        _ctx.Services.AddSingleton<IManualOperationRunner>(sp => new ManualOperationRunner(
            sp.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ManualOperationRunner>.Instance));
        var cut = _ctx.Render<Tasks>();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Tasks")),
            TimeSpan.FromSeconds(5));
        return cut;
    }

    [Test]
    public void EmptyRegistry_ShowsEmptyState()
    {
        var cut = Render(new FakeRegistry(Array.Empty<BackgroundTaskSnapshot>()));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("No background tasks yet"));
            Assert.That(cut.Markup, Does.Not.Contain("Run now"));
        });
    }

    [Test]
    public void RunningTask_ShowsProgressAndStop()
    {
        var registry = new FakeRegistry(new[]
        {
            Snapshot("fake-one", "Fake one", BackgroundTaskState.Running, "Running",
                new TaskProgress(3, 10, "Halfway there", null)),
            Snapshot("fake-loop", "Fake loop", BackgroundTaskState.Idle, "Monitoring", canStart: false),
        });
        var cut = Render(registry);

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Fake one"));
            Assert.That(cut.Markup, Does.Contain("Running"));
            Assert.That(cut.Markup, Does.Contain("3 of 10"));
            Assert.That(cut.Markup, Does.Contain("Halfway there"));
            Assert.That(cut.Markup, Does.Contain("progressbar"));
            Assert.That(cut.Markup, Does.Contain("Fake loop"));
            Assert.That(cut.Markup, Does.Contain("Monitoring"));
            Assert.That(cut.Markup, Does.Contain("queued"));
        });

        cut.FindAll("button").First(b => b.TextContent.Contains("Stop")).Click();
        Assert.That(registry.Stopped, Is.EqualTo(new[] { "fake-one" }));
    }

    [Test]
    public void CompletedTask_ShowsLastRunDurationAndSummary()
    {
        var cut = Render(new FakeRegistry(new[]
        {
            Snapshot("fake-one", "Fake one", BackgroundTaskState.Succeeded, "Succeeded",
                summary: "Did the fake work.", trigger: "manual"),
        }));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Succeeded"));
            Assert.That(cut.Markup, Does.Contain("Did the fake work."));
            Assert.That(cut.Markup, Does.Contain("42 s"));
            Assert.That(cut.Markup, Does.Contain("By hand"));
            Assert.That(cut.Markup, Does.Contain("Run now"));
        });
    }

    [Test]
    public void FailedTask_ShowsFailureWords()
    {
        var cut = Render(new FakeRegistry(new[]
        {
            Snapshot("fake-one", "Fake one", BackgroundTaskState.Failed, "Failed",
                summary: "Boom from the fake.", trigger: "schedule"),
        }));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Failed"));
            Assert.That(cut.Markup, Does.Contain("Boom from the fake."));
            Assert.That(cut.Markup, Does.Contain("Scheduled"));
        });
    }

    [Test]
    public void StoppedTask_ShowsCancelled()
    {
        var cut = Render(new FakeRegistry(new[]
        {
            Snapshot("fake-one", "Fake one", BackgroundTaskState.Cancelled, "Cancelled",
                summary: "Stopped.", trigger: "manual"),
        }));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Cancelled"));
            Assert.That(cut.Markup, Does.Contain("Stopped."));
            Assert.That(cut.Markup, Does.Contain("Run now"));
        });
    }

    [Test]
    public void RunNowButton_StartsTheTask()
    {
        var registry = new FakeRegistry(new[]
        {
            Snapshot("fake-one", "Fake one", BackgroundTaskState.Idle, "Never run"),
        });
        var cut = Render(registry);

        cut.FindAll("button").First(b => b.TextContent.Contains("Run now")).Click();

        Assert.That(registry.Started, Is.EqualTo(new[] { "fake-one" }));
    }

    [Test]
    public void ApiQueuePanel_ShowsQueuedAndRunningCounts()
    {
        var cut = Render(new FakeRegistry(new[]
        {
            Snapshot("fake-one", "Fake one", BackgroundTaskState.Idle, "Never run"),
        }));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("API job queue"));
            Assert.That(cut.Markup, Does.Contain("queued"));
            Assert.That(cut.Markup, Does.Contain("running"));
        });
    }
}
