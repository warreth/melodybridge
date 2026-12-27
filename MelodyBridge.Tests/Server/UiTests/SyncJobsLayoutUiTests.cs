using TestContext = Bunit.BunitContext;
using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Server.Components.Pages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// Layout regression tests for the sync job editor: the three-column
/// quick grid, the unified error region, the footer action group and
/// the card footer toolbar. These assert real rendered markup after the
/// same UI events the visual review exercised; they fail if the
/// structure the CSS depends on goes missing.
/// </summary>
[TestFixture]
[Category("UI")]
public class SyncJobsLayoutUiTests
{
    private TestContext _ctx = null!;
    private Mock<ISyncJobRunner> _jobRunner = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new TestContext();
        _jobRunner = new Mock<ISyncJobRunner>();

        var options = new DbContextOptionsBuilder<MelodyBridgeDbContext>()
            .UseInMemoryDatabase($"SyncJobsLayout_{Guid.NewGuid()}")
            .Options;
        var dbFactory = new InMemFactory(options);

        using (var db = dbFactory.CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "src-1",
                Name = "Layout Source",
                SourceUrl = "stub:src-1",
            });
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "j1",
                Name = "Layout Job",
                SourceId = "src-1",
                SearchLocationPaths = "[]",
                Schedule = "Daily",
                OutputTarget = "M3uFile",
                M3uOutputPath = "/app/playlists/layout.m3u",
                LastRunAt = DateTime.UtcNow.AddDays(-1),
                LastRunStatus = "Completed",
            });
            db.SaveChanges();
        }

        _ctx.Services.AddSingleton<ISyncJobRunner>(_jobRunner.Object);
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(dbFactory);
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.SettingsStore(dbFactory));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.SyncRuleProfileStore(dbFactory));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.ArchiveProfileStore(dbFactory));
        _ctx.Services.AddSingleton(new MelodyBridge.Server.Services.NotificationService());
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.MediaServerProfileStore(
            new MelodyBridge.Infrastructure.Services.SettingsStore(dbFactory)));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Services.LibraryPathMover(dbFactory,
            NullLogger<MelodyBridge.Infrastructure.Services.LibraryPathMover>.Instance));
        _ctx.Services.AddSingleton<MelodyBridge.Infrastructure.MediaServers.JellyfinLoginService>(
            new TestServices.StubJellyfinLogin());
        _ctx.Services.AddSingleton<MelodyBridge.Application.Services.Tasks.IManualOperationRunner>(sp =>
            new MelodyBridge.Application.Services.Tasks.ManualOperationRunner(
                sp.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<MelodyBridge.Application.Services.Tasks.ManualOperationRunner>.Instance));
    }

    [TearDown]
    public void TearDown() => _ctx.Dispose();

    private IRenderedComponent<SyncJobs> OpenEditor()
    {
        var cut = _ctx.Render<SyncJobs>();
        cut.FindAll("button").First(b => b.TextContent.Trim().Contains("New sync job")).Click();
        return cut;
    }

    [Test]
    public void Editor_Body_HasThreeSectionGrid()
    {
        // Basics, publish targets and rules sit in one scannable grid;
        // the CSS rhythm depends on this container.
        var cut = OpenEditor();
        Assert.That(cut.FindAll(".job-quick-modal .job-quick-grid .quick-section").Count,
            Is.EqualTo(3));
        Assert.That(cut.FindAll(".job-quick-modal .quick-section .profile-targets").Count,
            Is.EqualTo(1), "one target list holds every publish profile");
    }

    [Test]
    public void Editor_Validation_FailsWithoutSource_ErrorInUnifiedRegion()
    {
        var cut = OpenEditor();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Create sync job").Click();
        var err = cut.FindAll(".job-quick-modal .hint-box.danger");
        Assert.That(err, Has.Count.EqualTo(1), "exactly one unified error region");
        Assert.That(err[0].TextContent, Does.Contain("Choose a playlist first"));
    }

    [Test]
    public void Editor_Footer_ActionsGroupedRightOfBack()
    {
        var cut = OpenEditor();
        var footer = cut.Find(".wizard-footer");
        var actions = footer.QuerySelector(".wizard-actions");
        Assert.That(actions, Is.Not.Null, "primary action must sit in the .wizard-actions group");
        Assert.That(actions.TextContent, Does.Contain("Create sync job"));
        Assert.That(footer.TextContent, Does.Contain("Cancel"));
        Assert.That(footer.QuerySelector("span:empty"), Is.Null,
            "the old empty-span spacer must be gone");
    }

    [Test]
    public void JobCard_Actions_FormOneFooterToolbar()
    {
        var cut = _ctx.Render<SyncJobs>();
        var card = cut.FindAll(".panel-card").First(c => c.TextContent.Contains("Layout Job"));
        var footer = card.QuerySelector(".job-footer");
        Assert.That(footer, Is.Not.Null, "card actions must live in a .job-footer toolbar");
        var labels = footer.QuerySelectorAll("button.btn-modern").Select(b => b.TextContent.Trim()).ToList();
        Assert.That(labels, Is.EqualTo(new[] { "Run now" }),
            "the primary run action stays visible");
        footer.QuerySelector("button.card-menu-trigger")!.Click();
        var opened = cut.Find(".job-footer");
        var menuLabels = opened.QuerySelectorAll(".card-menu-items button")
            .Select(b => b.TextContent.Trim()).ToList();
        Assert.That(menuLabels, Is.EqualTo(new[] { "Edit", "Log", "Delete" }),
            "the secondary actions live behind the shared menu");
    }

    [Test]
    public void JobCard_ListsEveryTargetOfTheJob()
    {
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        using (var db = factory.CreateDbContext())
        {
            var job = db.SyncJobs.Single(j => j.Id == "j1");
            MelodyBridge.Infrastructure.Services.SyncJobMapping.ApplyTargets(job, new[]
            {
                new SyncTarget(OutputTargetType.M3uFile, M3uPath: "/out/layout.m3u"),
                new SyncTarget(OutputTargetType.JellyfinApi, ProfileId: "p-jf"),
                new SyncTarget(OutputTargetType.PlexApi, ProfileId: "p-px"),
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<SyncJobs>();
        var card = cut.FindAll(".panel-card").First(c => c.TextContent.Contains("Layout Job"));
        var chips = card.QuerySelectorAll(".target-chips .target-chip")
            .Select(c => c.TextContent.Trim()).ToList();
        Assert.That(chips, Is.EqualTo(new[] { "M3U file", "Jellyfin", "Plex" }),
            "the card names every target as a compact chip; profiles without a name fall back to the kind");
    }

    [Test]
    public void JobCard_ShowsTheNextRun()
    {
        var cut = _ctx.Render<SyncJobs>();
        var card = cut.FindAll(".panel-card").First(c => c.TextContent.Contains("Layout Job"));
        var meta = card.QuerySelector(".job-meta");
        Assert.That(meta, Is.Not.Null);
        Assert.That(meta!.TextContent, Does.Contain("Schedule: Daily"));
        Assert.That(meta.TextContent, Does.Contain("next run").Or.Contain("due now"),
            "a scheduled job must say when it runs next");
    }

    [Test]
    public async Task JobCard_RunNow_ShowsRunningState_ThenRecovers()
    {
        // gate the runner so the run is observably in flight when asserted
        var gate = new TaskCompletionSource<SyncJobRunLog>();
        _jobRunner.Setup(r => r.RunJobAsync(It.IsAny<SyncJob>(), It.IsAny<CancellationToken>()))
            .Returns(gate.Task);
        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Layout Job")), TimeSpan.FromSeconds(3));

        var run = cut.FindAll("button").Single(b => b.TextContent.Trim() == "Run now");
        var click = cut.InvokeAsync(() => run.Click());

        // while gated: the label flips and the button carries the disabled
        // attribute in the rendered markup (fresh query each poll; bUnit
        // replaces DOM nodes on re-render)
        cut.WaitForAssertion(() =>
        {
            var inFlight = cut.FindAll("button").FirstOrDefault(b => b.TextContent.Trim() == "Running...");
            Assert.That(inFlight, Is.Not.Null, "label flips to Running... while the run is in flight");
            Assert.That(inFlight!.GetAttribute("disabled"), Is.Not.Null,
                "Run now must disable itself while the job runs");
        }, TimeSpan.FromSeconds(3));

        gate.SetResult(new SyncJobRunLog(DateTime.UtcNow, SyncStatus.Completed, "stub", 0, 0));
        await click;
        cut.WaitForAssertion(() =>
        {
            var back = cut.FindAll("button").FirstOrDefault(b => b.TextContent.Trim() == "Run now");
            Assert.That(back, Is.Not.Null, "label returns to Run now after completion");
            Assert.That(back!.GetAttribute("disabled"), Is.Null,
                "Run now re-enables after the run completes");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task JobCard_OrderStaysPut_WhenARunFinishesAndAnotherJobBecomesNewer()
    {
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        using (var db = factory.CreateDbContext())
        {
            db.SyncJobs.Add(new SyncJobEntity
            {
                Id = "j-later",
                Name = "Later Job",
                SourceId = "src-1",
                SearchLocationPaths = "[]",
                Schedule = "Manual",
                OutputTarget = "M3uFile",
                M3uOutputPath = "/app/playlists/later.m3u",
                LastRunAt = DateTime.UtcNow.AddDays(-2),
                LastRunStatus = "Completed",
            });
            db.SaveChanges();
        }

        var gate = new TaskCompletionSource<SyncJobRunLog>();
        _jobRunner.Setup(r => r.RunJobAsync(It.IsAny<SyncJob>(), It.IsAny<CancellationToken>()))
            .Returns(gate.Task);
        var cut = _ctx.Render<SyncJobs>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".panel-card h2").Select(h => h.TextContent.Trim()),
                Is.EqualTo(new[] { "Layout Job", "Later Job" })), TimeSpan.FromSeconds(3));

        var firstRun = cut.FindAll(".panel-card")
            .Single(c => c.TextContent.Contains("Layout Job"))
            .QuerySelector("button.btn-modern.primary")!;
        var click = cut.InvokeAsync(() => firstRun.Click());

        using (var db = factory.CreateDbContext())
        {
            db.SyncJobs.Single(j => j.Id == "j-later").LastRunAt = DateTime.UtcNow;
            db.SaveChanges();
        }
        gate.SetResult(new SyncJobRunLog(DateTime.UtcNow, SyncStatus.Completed, "ok", 1, 1));
        await click;

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".panel-card h2").Select(h => h.TextContent.Trim()),
                Is.EqualTo(new[] { "Layout Job", "Later Job" }),
                "a finished run must not teleport cards while the user is looking at them"),
            TimeSpan.FromSeconds(3));
    }

    private class InMemFactory : IDbContextFactory<MelodyBridgeDbContext>
    {
        private readonly DbContextOptions<MelodyBridgeDbContext> _options;
        public InMemFactory(DbContextOptions<MelodyBridgeDbContext> options) => _options = options;
        public MelodyBridgeDbContext CreateDbContext() => new(_options);
    }
}