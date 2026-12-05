using MelodyBridge.Core;

namespace MelodyBridge.Tests.Core;

[TestFixture]
public class RollingEtaTests
{
    [Test]
    public void NoEstimate_BeforeThreeSamples_ThenUsesTheirAverage()
    {
        var now = TimeSpan.Zero;
        var eta = new RollingEta(() => now);
        eta.Start(10);

        now += TimeSpan.FromSeconds(5);
        eta.Complete();
        Assert.That(eta.Remaining, Is.Null, "one sample is not enough");

        now += TimeSpan.FromSeconds(5);
        eta.Complete();
        Assert.That(eta.Remaining, Is.EqualTo(TimeSpan.FromSeconds(40)),
            "at ten seconds the overall pace bridges the last missing sample");

        now += TimeSpan.FromSeconds(5);
        eta.Complete();

        Assert.That(eta.AverageSeconds, Is.EqualTo(5).Within(0.01));
        Assert.That(eta.Remaining, Is.EqualTo(TimeSpan.FromSeconds(35)),
            "seven items at five seconds each");
    }

    [Test]
    public void ElapsedFallback_StartsAfterTenSeconds_UntilThreeSamplesExist()
    {
        var now = TimeSpan.Zero;
        var eta = new RollingEta(() => now);
        eta.Start(10);

        now += TimeSpan.FromSeconds(6);
        eta.Complete();
        Assert.That(eta.Remaining, Is.Null, "under ten seconds and one sample");

        now += TimeSpan.FromSeconds(6);
        eta.Complete();
        Assert.That(eta.Remaining, Is.EqualTo(TimeSpan.FromSeconds(48)),
            "twelve seconds over two items, eight remaining");
    }

    [Test]
    public void Estimate_ClampsToFiveSecondsAndSixHours()
    {
        var now = TimeSpan.Zero;
        var fast = new RollingEta(() => now);
        fast.Start(5);
        for (var i = 0; i < 3; i++)
        {
            now += TimeSpan.FromSeconds(1);
            fast.Complete();
        }
        Assert.That(fast.Remaining, Is.EqualTo(TimeSpan.FromSeconds(5)),
            "two remaining items at one second each never promise less than five seconds");

        now = TimeSpan.Zero;
        var slow = new RollingEta(() => now);
        slow.Start(100_000);
        for (var i = 0; i < 3; i++)
        {
            now += TimeSpan.FromSeconds(600);
            slow.Complete();
        }
        Assert.That(slow.Remaining, Is.EqualTo(TimeSpan.FromHours(6)),
            "a huge remaining count is capped at six hours");
    }

    [Test]
    public void Pause_DoesNotBecomeOneHugeSample()
    {
        var now = TimeSpan.Zero;
        var eta = new RollingEta(() => now);
        eta.Start(10);
        now += TimeSpan.FromSeconds(2);
        eta.Complete();
        eta.Pause();
        now += TimeSpan.FromMinutes(10);
        eta.Resume();
        now += TimeSpan.FromSeconds(3);
        eta.Complete();

        Assert.Multiple(() =>
        {
            Assert.That(eta.AverageSeconds, Is.EqualTo(2.5).Within(0.01),
                "the paused ten minutes are not an item interval");
            Assert.That(eta.Elapsed, Is.EqualTo(TimeSpan.FromSeconds(5)),
                "paused time stays out of the elapsed clock");
            Assert.That(eta.IsPaused, Is.False);
        });
    }

    [Test]
    public void Stalled_AfterTheLongerOfThirtySecondsOrThreeAverages()
    {
        var now = TimeSpan.Zero;
        var eta = new RollingEta(() => now);
        eta.Start(10);
        for (var i = 0; i < 3; i++)
        {
            now += TimeSpan.FromSeconds(5);
            eta.Complete();
        }

        now += TimeSpan.FromSeconds(29);
        Assert.That(eta.IsStalled, Is.False, "thirty seconds is the floor");

        now += TimeSpan.FromSeconds(2);
        Assert.That(eta.IsStalled, Is.True);

        now += TimeSpan.FromSeconds(1);
        eta.Complete();
        Assert.That(eta.IsStalled, Is.False, "a completion clears the stalled state");
    }

    [Test]
    public void FailedAttempts_CountAsProcessed()
    {
        var now = TimeSpan.Zero;
        var eta = new RollingEta(() => now);
        eta.Start(3);
        now += TimeSpan.FromSeconds(5);
        eta.Complete(failed: true);
        now += TimeSpan.FromSeconds(5);
        eta.Complete();
        now += TimeSpan.FromSeconds(5);
        eta.Complete();

        Assert.Multiple(() =>
        {
            Assert.That(eta.Failed, Is.EqualTo(1));
            Assert.That(eta.Done, Is.EqualTo(2));
            Assert.That(eta.Processed, Is.EqualTo(3));
            Assert.That(eta.IsComplete, Is.True);
            Assert.That(eta.Remaining, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [Test]
    public void ZeroTotal_IsIndeterminate_NotComplete()
    {
        var eta = new RollingEta(() => TimeSpan.Zero);
        eta.Start(0);

        Assert.Multiple(() =>
        {
            Assert.That(eta.Remaining, Is.Null);
            Assert.That(eta.IsComplete, Is.False);
            Assert.That(ProgressEtaText.LabelFor(eta), Is.EqualTo("Estimating"));
        });
    }

    [TestCase(20, "under a minute left")]
    [TestCase(90, "about 1.5 min left")]
    [TestCase(300, "about 5 min left")]
    [TestCase(3900, "about 1 h 5 min left")]
    [TestCase(7200, "about 2 h left")]
    public void EtaFormatting_MatchesTheReport(int seconds, string expected)
        => Assert.That(
            ProgressEtaText.FormatEta(TimeSpan.FromSeconds(seconds), false, TimeSpan.Zero),
            Is.EqualTo(expected));

    [Test]
    public void EtaFormatting_HandlesEstimatingFinishingAndDone()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ProgressEtaText.FormatEta(null, false, TimeSpan.Zero),
                Is.EqualTo("Estimating"));
            Assert.That(ProgressEtaText.FormatEta(TimeSpan.Zero, false, TimeSpan.Zero),
                Is.EqualTo("Finishing"));
            Assert.That(ProgressEtaText.FormatEta(null, true, TimeSpan.FromSeconds(252)),
                Is.EqualTo("Done in 4 min 12 s"));
        });
    }

    [Test]
    public void LabelFor_ReportsPausedStalledAndStopping()
    {
        var now = TimeSpan.Zero;
        var eta = new RollingEta(() => now);
        eta.Start(10);
        eta.Pause();
        Assert.That(ProgressEtaText.LabelFor(eta), Is.EqualTo("Paused"));
        Assert.That(ProgressEtaText.LabelFor(eta, stopping: true), Is.EqualTo("Stopping"));

        eta.Resume();
        now += TimeSpan.FromSeconds(31);
        Assert.That(ProgressEtaText.LabelFor(eta), Is.EqualTo("Still working"));
    }
}
