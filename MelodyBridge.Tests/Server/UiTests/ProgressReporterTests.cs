using Bunit;
using MelodyBridge.Application.Services;
using MelodyBridge.Server.Components.Shared;

namespace MelodyBridge.Tests.Server.UiTests;

[TestFixture]
[Category("UI")]
public class ProgressReporterTests
{
    private Bunit.BunitContext _ctx = null!;

    [SetUp]
    public void Setup() => _ctx = new Bunit.BunitContext();

    [TearDown]
    public void TearDown() => _ctx.Dispose();

    [Test]
    public void Determinate_RendersCountsAndAriaValueText()
    {
        var cut = _ctx.Render<ProgressReporter>(parameters => parameters
            .Add(p => p.Title, "Importing Liked Songs")
            .Add(p => p.Subtitle, "Spotify · Official API")
            .Add(p => p.Done, 34)
            .Add(p => p.Total, 128)
            .Add(p => p.Failed, 3)
            .Add(p => p.Unit, "songs")
            .Add(p => p.Current, "M83 - Midnight City")
            .Add(p => p.EtaLabel, "about 2 min left"));

        var bar = cut.Find(".pr-track");
        Assert.Multiple(() =>
        {
            Assert.That(bar.GetAttribute("aria-valuemin"), Is.EqualTo("0"));
            Assert.That(bar.GetAttribute("aria-valuemax"), Is.EqualTo("128"));
            Assert.That(bar.GetAttribute("aria-valuenow"), Is.EqualTo("37"),
                "failed attempts count as processed");
            Assert.That(bar.GetAttribute("aria-valuetext"),
                Is.EqualTo("37 of 128 songs, M83 - Midnight City"));
            Assert.That(cut.Find(".pr-meta").TextContent,
                Does.Contain("37 of 128 songs"),
                "the count text follows the bar, which counts failed attempts as processed");
            Assert.That(cut.Find(".pr-eta").TextContent, Does.Contain("about 2 min left"));
            Assert.That(cut.Find(".pr-fail").TextContent, Is.EqualTo("3 failed"));
            Assert.That(cut.Find(".pr-fill").GetAttribute("style"), Does.Contain("28.9"));
        });
    }

    [Test]
    public void Indeterminate_OmitsValueNow_AndKeepsTheCurrentItemInValueText()
    {
        var cut = _ctx.Render<ProgressReporter>(parameters => parameters
            .Add(p => p.Title, "Finding a source")
            .Add(p => p.State, ProgressReporterState.Indeterminate)
            .Add(p => p.Current, "2 results so far"));

        var bar = cut.Find(".pr-track");
        Assert.Multiple(() =>
        {
            Assert.That(bar.ClassList, Does.Contain("is-indeterminate"));
            Assert.That(bar.HasAttribute("aria-valuenow"), Is.False);
            Assert.That(bar.GetAttribute("aria-valuetext"), Is.EqualTo("2 results so far"));
        });
    }

    [Test]
    public void StageChips_ShowDoneActiveAndPending()
    {
        var cut = _ctx.Render<ProgressReporter>(parameters => parameters
            .Add(p => p.Title, "Downloading")
            .Add(p => p.Subtitle, "Qobuz · Boards of Canada - Roygbiv")
            .Add(p => p.State, ProgressReporterState.Indeterminate)
            .Add(p => p.Stages, new[]
            {
                new ProgressStage("Search", ProgressStageState.Done),
                new ProgressStage("Download", ProgressStageState.Active),
                new ProgressStage("Verify"),
            }));

        var stages = cut.FindAll(".pr-stage");
        Assert.Multiple(() =>
        {
            Assert.That(stages, Has.Count.EqualTo(3));
            Assert.That(stages[0].ClassList, Does.Contain("done"));
            Assert.That(stages[1].ClassList, Does.Contain("on"));
            Assert.That(stages[2].ClassList, Does.Not.Contain("done"));
            Assert.That(stages[2].ClassList, Does.Not.Contain("on"));
        });
    }

    [TestCase(ProgressReporterState.Paused, "is-paused")]
    [TestCase(ProgressReporterState.Stalled, "is-stalled")]
    [TestCase(ProgressReporterState.Complete, "is-complete")]
    [TestCase(ProgressReporterState.Failed, "is-failed")]
    public void State_AddsItsClassAndFullBarForTerminalStates(
        ProgressReporterState state, string expectedClass)
    {
        var cut = _ctx.Render<ProgressReporter>(parameters => parameters
            .Add(p => p.Title, "A job")
            .Add(p => p.State, state)
            .Add(p => p.Done, 3)
            .Add(p => p.Total, 10));

        Assert.That(cut.Find(".progress-reporter").ClassList, Does.Contain(expectedClass));
        var width = cut.Find(".pr-fill").GetAttribute("style") ?? "";
        if (state is ProgressReporterState.Complete or ProgressReporterState.Failed)
            Assert.That(width, Does.Contain("100"), "a terminal run fills the bar");
    }

    [TestCase(ProgressReporterState.Complete, "Complete")]
    [TestCase(ProgressReporterState.Failed, "Failed")]
    public void TerminalState_WithoutATotal_IsFullAndDeterminate(
        ProgressReporterState state, string expectedValueText)
    {
        var cut = _ctx.Render<ProgressReporter>(parameters => parameters
            .Add(p => p.Title, "A finished job")
            .Add(p => p.State, state));

        var bar = cut.Find(".pr-track");
        Assert.Multiple(() =>
        {
            Assert.That(bar.ClassList, Does.Not.Contain("is-indeterminate"),
                "a terminal state is never indeterminate");
            Assert.That(bar.GetAttribute("aria-valuemin"), Is.EqualTo("0"));
            Assert.That(bar.GetAttribute("aria-valuemax"), Is.EqualTo("1"));
            Assert.That(bar.GetAttribute("aria-valuenow"), Is.EqualTo("1"));
            Assert.That(bar.GetAttribute("aria-valuetext"), Is.EqualTo(expectedValueText));
            Assert.That(cut.Find(".pr-fill").GetAttribute("style"), Does.Contain("100"),
                "the bar is full even without a known total");
        });
    }

    [Test]
    public void LiveText_UsesASinglePoliteStatusLine()
    {
        var cut = _ctx.Render<ProgressReporter>(parameters => parameters
            .Add(p => p.Title, "A job")
            .Add(p => p.Done, 1)
            .Add(p => p.Total, 4)
            .Add(p => p.LiveText, "Import started."));

        var live = cut.Find("[aria-live='polite']");
        Assert.Multiple(() =>
        {
            Assert.That(live.TextContent, Is.EqualTo("Import started."));
            Assert.That(live.ClassList, Does.Contain("visually-hidden"));
            Assert.That(cut.Find(".progress-reporter").HasAttribute("aria-live"), Is.False,
                "the whole reporter is not a live region");
        });
    }

    [Test]
    public void DownloadRunReporter_HidesTheQueueLeadWhenItEqualsTheTotal()
    {
        var run = new DownloadRun(
            "road-trip", "Road trip", 42, 0, 2, "Road song 2", null,
            DownloadRunState.Running, DateTime.UtcNow,
            QueueLength: 42, EtaSeconds: 120);
        var cut = _ctx.Render<DownloadRunReporter>(parameters =>
            parameters.Add(p => p.Run, run));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Find(".pr-meta").TextContent, Does.Contain("2 of 42 tracks"),
                "failed attempts count as processed in the same text as the bar");
            Assert.That(cut.Find(".pr-meta").TextContent, Does.Not.Contain("in queue"),
                "a full queue adds no information next to the total");
        });

        var partial = _ctx.Render<DownloadRunReporter>(parameters =>
            parameters.Add(p => p.Run, run with { QueueLength = 40 }));

        Assert.Multiple(() =>
        {
            Assert.That(partial.Find(".pr-meta").TextContent, Does.Contain("40 in queue"));
            Assert.That(partial.Find(".pr-meta").TextContent, Does.Contain("2 of 42 tracks"));
        });
    }
}
