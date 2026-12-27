using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Services;

namespace MelodyBridge.Tests.Services;

/// <summary>
/// One slot pool for every download in the process. The limit must hold
/// across callers, not per playlist run, and a cancelled waiter must not
/// leak a slot.
/// </summary>
[TestFixture]
public class DownloadThrottleTests
{
    [Test]
    public async Task Acquire_RespectsTheLimitAcrossCallers()
    {
        var throttle = new DownloadThrottle(2);
        var first = await throttle.AcquireAsync(CancellationToken.None);
        var second = await throttle.AcquireAsync(CancellationToken.None);

        var third = throttle.AcquireAsync(CancellationToken.None);
        await Task.Delay(250);
        Assert.That(third.IsCompleted, Is.False, "a third download must wait for a slot");

        first.Dispose();
        var acquired = await third.WaitAsync(TimeSpan.FromSeconds(5));
        acquired.Dispose();
        second.Dispose();
    }

    [Test]
    public async Task CancelledWaiter_DoesNotConsumeASlot()
    {
        var throttle = new DownloadThrottle(1);
        using var held = await throttle.AcquireAsync(CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await throttle.AcquireAsync(cts.Token));

        // The cancelled wait left the pool alone: giving the slot back and
        // taking it again succeeds at once.
        held.Dispose();
        using var again = await throttle.AcquireAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(throttle.Limit, Is.EqualTo(1));
    }

    [Test]
    public async Task Configure_BeforeTheNextDownload_ChangesTheLimit()
    {
        var throttle = new DownloadThrottle(2);
        throttle.Configure(1);

        using var first = await throttle.AcquireAsync(CancellationToken.None);
        var second = throttle.AcquireAsync(CancellationToken.None);
        await Task.Delay(250);
        Assert.That(second.IsCompleted, Is.False, "the new limit applies to the next download");

        first.Dispose();
        using var acquired = await second.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Configure_ClampsToTheSettingsRange()
    {
        var throttle = new DownloadThrottle(2);
        throttle.Configure(99);
        Assert.That(throttle.Limit, Is.EqualTo(8));
        throttle.Configure(0);
        Assert.That(throttle.Limit, Is.EqualTo(1));
    }

    [Test]
    public async Task Acquire_WakesHighThenNormalThenLow()
    {
        var throttle = new DownloadThrottle(1);
        var held = await throttle.AcquireAsync(DownloadPriority.Normal, CancellationToken.None);
        var order = new List<string>();
        var gate = new object();

        Task QueueWaiter(string label, DownloadPriority priority) => Task.Run(async () =>
        {
            using var slot = await throttle.AcquireAsync(priority, CancellationToken.None);
            lock (gate) order.Add(label);
            await Task.Delay(25);
        });

        var low1 = QueueWaiter("low-1", DownloadPriority.Low);
        await WaitUntil(() => throttle.Waiters == 1);

        var low2 = QueueWaiter("low-2", DownloadPriority.Low);
        await WaitUntil(() => throttle.Waiters == 2);

        var normal = QueueWaiter("normal", DownloadPriority.Normal);
        await WaitUntil(() => throttle.Waiters == 3);

        var high = QueueWaiter("high", DownloadPriority.High);
        await WaitUntil(() => throttle.Waiters == 4);

        held.Dispose();
        await Task.WhenAll(low1, low2, normal, high).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(order, Is.EqualTo(new[] { "high", "normal", "low-1", "low-2" }));
    }

    [Test]
    public async Task CancelledHighWaiter_WakesNormalWithoutLosingSlot()
    {
        var throttle = new DownloadThrottle(1);
        var held = await throttle.AcquireAsync(DownloadPriority.Normal, CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var high = throttle.AcquireAsync(DownloadPriority.High, cts.Token);
        await WaitUntil(() => throttle.Waiters == 1);
        var normal = throttle.AcquireAsync(DownloadPriority.Normal, CancellationToken.None);
        await WaitUntil(() => throttle.Waiters == 2);

        cts.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await high);

        held.Dispose();
        using var acquired = await normal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task ApiJobQueue_DequeuesHighBeforeNormalBeforeLow()
    {
        var queue = new ApiJobQueue();
        Assert.That(queue.TryEnqueue("low-1", DownloadPriority.Low), Is.True);
        Assert.That(queue.TryEnqueue("low-2", DownloadPriority.Low), Is.True);
        Assert.That(queue.TryEnqueue("normal-1", DownloadPriority.Normal), Is.True);
        Assert.That(queue.TryEnqueue("high-1", DownloadPriority.High), Is.True);

        var dequeued = new[]
        {
            await queue.DequeueAsync(CancellationToken.None),
            await queue.DequeueAsync(CancellationToken.None),
            await queue.DequeueAsync(CancellationToken.None),
            await queue.DequeueAsync(CancellationToken.None),
        };

        Assert.That(dequeued, Is.EqualTo(new[] { "high-1", "normal-1", "low-1", "low-2" }));
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.That(condition(), Is.True, "timed out waiting for expected waiter count");
    }
}
