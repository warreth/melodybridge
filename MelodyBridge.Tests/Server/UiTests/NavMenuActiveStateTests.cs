using Bunit;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Layout;
using MelodyBridge.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NavigationManager = Microsoft.AspNetCore.Components.NavigationManager;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// The sidebar's current-page marker: NavLink renders .active on the
/// link matching the current route and nothing else, so the existing
/// accent-soft CSS paints exactly one entry. The dashboard link must
/// only light up on an exact "/" match, not on every page.
/// </summary>
[TestFixture]
[Category("UI")]
public class NavMenuActiveStateTests
{
    private Bunit.BunitContext _ctx = null!;
    private readonly List<string> _dbs = new();
    private TestSqliteFactory _factory = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.Services.AddPluginAuthMonitor();
        var dbPath = Path.Combine(Path.GetTempPath(), $"mb-nav-{Guid.NewGuid():N}.db");
        _dbs.Add(dbPath);
        _factory = new TestSqliteFactory(dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
    }

    [TearDown]
    public void TearDown()
    {
        _ctx.Dispose();
        foreach (var dbPath in _dbs)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { File.Delete(dbPath + suffix); } catch { /* best effort */ }
            }
        }
        _dbs.Clear();
    }

    private static string[] ActiveHrefs(IRenderedComponent<NavMenu> nav)
        => nav.FindAll("a.nav-link.active")
            .Select(a => a.GetAttribute("href"))
            .ToArray()!;

    private IRenderedComponent<NavMenu> RenderNavAt(string uri)
    {
        var nav = _ctx.Render<NavMenu>();
        _ctx.Services.GetRequiredService<NavigationManager>().NavigateTo(uri);
        return nav;
    }

    [Test]
    public void PlaylistsRoute_MarksOnlyThePlaylistsLink()
    {
        var nav = RenderNavAt("/playlists");

        Assert.That(ActiveHrefs(nav), Is.EqualTo(new[] { "/playlists" }),
            "exactly the playlists entry carries the active class");
    }

    [Test]
    public void SettingsRoute_MarksOnlyTheSettingsLink()
    {
        var nav = RenderNavAt("/settings");

        Assert.That(ActiveHrefs(nav), Is.EqualTo(new[] { "/settings" }));
    }

    [Test]
    public void LogsRoute_MarksOnlyTheLogsLink()
    {
        var nav = RenderNavAt("/logs");

        Assert.That(ActiveHrefs(nav), Is.EqualTo(new[] { "/logs" }));
    }

    [Test]
    public void SimpleMode_HidesAdvancedLinksAndCanSwitchBack()
    {
        var settings = new SettingsStore(_factory);
        _ctx.Services.AddSingleton(settings);
        _ctx.Services.AddSingleton(new InstallState(DatabaseExistedAtStartup: false));
        _ctx.Services.AddSingleton(new UiModeService(
            settings, new InstallState(DatabaseExistedAtStartup: false)));
        var nav = _ctx.Render<NavMenu>();

        nav.WaitForAssertion(() =>
        {
            Assert.That(nav.FindAll("a[href='/library']"), Has.Count.EqualTo(1),
                "simple mode keeps Library accessible in the sidebar");
            Assert.That(nav.FindAll("a[href='/sync-jobs']"), Has.Count.EqualTo(1),
                "simple mode keeps the basic sync jobs page");
            Assert.That(nav.FindAll("a[href='/advanced']"), Is.Empty);
            Assert.That(nav.FindAll("a[href='/logs']"), Is.Empty);
            Assert.That(nav.FindAll("a[href='/playlists']"), Has.Count.EqualTo(1));
            Assert.That(nav.Find("button.nav-mode-section").GetAttribute("aria-checked"), Is.EqualTo("true"));
            Assert.That(nav.Find("button.nav-mode-section").GetAttribute("role"), Is.EqualTo("switch"),
                "the whole sidebar row is the switch, not only the small knob");
        }, TimeSpan.FromSeconds(3));

        nav.Find("button.nav-mode-section").Click();

        nav.WaitForAssertion(() =>
        {
            Assert.That(nav.FindAll("a[href='/library']"), Has.Count.EqualTo(1));
            Assert.That(nav.FindAll("a[href='/sync-jobs']"), Has.Count.EqualTo(1));
            Assert.That(nav.FindAll("a[href='/advanced']"), Has.Count.EqualTo(1));
            Assert.That(nav.FindAll("a[href='/logs']"), Has.Count.EqualTo(1));
            Assert.That(nav.Find("button.nav-mode-section").GetAttribute("aria-checked"), Is.EqualTo("false"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void PluginLoginProblem_ShowsAndClearsTheNavFlag()
    {
        var monitor = _ctx.Services.GetRequiredService<PluginAuthMonitor>();
        var nav = _ctx.Render<NavMenu>();

        monitor.Report("qobuz", "Qobuz", "The Qobuz token expired");

        nav.WaitForAssertion(() =>
        {
            var flag = nav.FindAll(".nav-auth-flag").Single();
            Assert.That(flag.TextContent, Is.EqualTo("!"));
            Assert.That(flag.GetAttribute("aria-label"), Does.Contain("1 plugin"));
        }, TimeSpan.FromSeconds(3));

        monitor.Clear("qobuz");

        nav.WaitForAssertion(() =>
            Assert.That(nav.FindAll(".nav-auth-flag"), Is.Empty),
            TimeSpan.FromSeconds(3));
    }

    [Test]
    public void RootRoute_MarksOnlyTheDashboardLink()
    {
        var nav = RenderNavAt("/");

        Assert.That(ActiveHrefs(nav), Is.EqualTo(new[] { "" }),
            "the dashboard entry (href empty, Match All) is the one active link");
    }

    [Test]
    public void DeepRoute_MarksItsSectionLink()
    {
        // A playlist details page sits under the Playlists section:
        // NavLink's prefix match keeps the section entry lit, so the
        // sidebar still answers "you are in Your music".
        var nav = RenderNavAt("/playlists/pl-123");

        Assert.That(ActiveHrefs(nav), Is.EqualTo(new[] { "/playlists" }),
            "the section link stays marked on its child pages");
    }

    [Test]
    public void Navigating_MovesTheActiveLink()
    {
        var nav = RenderNavAt("/playlists");

        _ctx.Services.GetRequiredService<NavigationManager>().NavigateTo("/library");

        Assert.That(ActiveHrefs(nav), Is.EqualTo(new[] { "/library" }),
            "the marker follows the route, no reload needed");
    }

    [Test]
    public void ActiveLink_KeepsTheIconInsideIt()
    {
        // The .active CSS colors the icon through the link; the svg must
        // stay a child of the marked anchor.
        var nav = RenderNavAt("/plugins");

        var active = nav.FindAll("a.nav-link.active").Single();
        Assert.That(active.QuerySelector(".nav-icon"), Is.Not.Null,
            "the entry icon travels with the active link");
        Assert.That(active.TextContent, Does.Contain("Plugins"));
    }
}
