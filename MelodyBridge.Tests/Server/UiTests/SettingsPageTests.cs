using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Server.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// The tabbed Settings page: each tab reveals its own section, and the
/// FlareSolverr tester lives on the Network tab.
/// </summary>
[TestFixture]
[Category("UI")]
public class SettingsPageTests
{
    private Bunit.BunitContext _ctx = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();

        var factory = TestHelpers.CreateInMemFactory();
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(factory);
        _ctx.Services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        _ctx.Services.AddDownloadPages(factory);
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(factory, NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
        _ctx.Services.AddSingleton(tokenStore);
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider(
            tokenStore, NullLogger<MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>.Instance));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider(
            tokenStore, NullLogger<MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider>.Instance));
        var collector = new MelodyBridge.Server.Services.LogCollector();
        _ctx.Services.AddSingleton<MelodyBridge.Core.Logging.ILogCollector>(collector);
        _ctx.Services.AddSingleton(new MelodyBridge.Server.Services.LogExporter(collector));
        // Pages inject the directory; default mock does nothing until a test sets it up.
        _ctx.Services.AddSingleton(new Moq.Mock<MelodyBridge.Core.IMediaServerDirectory>().Object);
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [TearDown]
    public void TearDown() => _ctx.Dispose();

    /// <summary>Swaps the setup's default directory mock for a test's own.</summary>
    private void ReplaceService(Mock<MelodyBridge.Core.IMediaServerDirectory> directory)
    {
        var descriptor = _ctx.Services.FirstOrDefault(d =>
            d.ServiceType == typeof(MelodyBridge.Core.IMediaServerDirectory));
        if (descriptor is not null) _ctx.Services.Remove(descriptor);
        _ctx.Services.AddSingleton<MelodyBridge.Core.IMediaServerDirectory>(directory.Object);
    }

    [Test]
    public void PathsTab_HandsEveryArchiveSettingToTheLibrary()
    {
        var cut = _ctx.Render<Settings>();
        cut.Find("button[data-tab='paths']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("href=\"/library\""),
                "the archive section points at the page that owns it now");
            Assert.That(cut.FindAll(".archive-profile-row"), Is.Empty,
                "no archive field is left on Settings");
            Assert.That(cut.FindAll("input[placeholder='/archive-music']"), Is.Empty,
                "the default archive path moved with the rest");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task InterfaceMode_FollowsASidebarSwitch()
    {
        var cut = _ctx.Render<Settings>();
        await cut.InvokeAsync(() => cut.Find("button[data-tab='appearance']").Click());
        var mode = _ctx.Services.GetRequiredService<MelodyBridge.Server.Services.UiModeService>();

        await mode.SetAsync(advanced: false);

        cut.WaitForAssertion(() =>
        {
            var simple = cut.FindAll(".theme-choice[aria-label='Interface mode'] .theme-choice-option")
                .Single(option => option.TextContent.Contains("Simple"));
            Assert.That(simple.GetAttribute("class"), Does.Contain("active"));
            Assert.That(simple.GetAttribute("aria-checked"), Is.EqualTo("true"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task InterfaceMode_CanSwitchToSimple()
    {
        var cut = _ctx.Render<Settings>();
        await cut.InvokeAsync(() => cut.Find("button[data-tab='appearance']").Click());

        var mode = cut.Find(".theme-choice[aria-label='Interface mode']");
        var simple = mode.QuerySelectorAll(".theme-choice-option")
            .Single(option => option.TextContent.Contains("Simple"));
        await cut.InvokeAsync(() => simple.Click());

        cut.WaitForAssertion(() =>
        {
            using var db = _ctx.Services
                .GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>()
                .CreateDbContext();
            Assert.That(db.DownloaderSettings
                    .Single(s => s.Key == "ui_mode").Value,
                Is.EqualTo("simple"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task SettingsSearch_FindsThemeAndOpensAppearance()
    {
        var cut = _ctx.Render<Settings>();

        cut.Find(".settings-search-input").Input("theme");

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll(".settings-search-result").Count, Is.GreaterThan(0));
            Assert.That(cut.Find(".settings-search-results").TextContent, Does.Contain("Theme"));
        });

        await cut.InvokeAsync(() => cut.FindAll(".settings-search-result")
            .Single(result => result.TextContent.Contains("Theme"))
            .Click());

        Assert.Multiple(() =>
        {
            Assert.That(cut.Find("button[data-tab='appearance']").GetAttribute("class"), Does.Contain("active"));
            Assert.That(cut.Markup, Does.Contain("Theme and color"));
            Assert.That(cut.Find(".settings-search-input").GetAttribute("value"), Is.Empty,
                "the search clears after a jump");
        });
    }

    [Test]
    public void SettingsSearch_NoMatch_SaysSo()
    {
        var cut = _ctx.Render<Settings>();

        cut.Find(".settings-search-input").Input("nothing-matches-this");

        Assert.That(cut.Find(".settings-search-empty").TextContent,
            Does.Contain("No setting matches"));
    }

    [Test]
    public async Task ThemeChoice_OffersLightDarkAuto_AndStoresTheClick()
    {
        _ctx.JSInterop.Setup<string>("melody.setTheme", _ => true).SetResult("dark");
        var cut = _ctx.Render<Settings>();
        await cut.InvokeAsync(() => cut.Find("button[data-tab='appearance']").Click());

        var options = cut.FindAll(".theme-choice[aria-label='Theme'] .theme-choice-option");
        Assert.That(options.Select(option => option.TextContent.Trim()),
            Is.EquivalentTo(new[] { "Light", "Dark", "Auto" }));

        await cut.InvokeAsync(() => options.Single(option => option.TextContent.Contains("Dark")).Click());
        var dark = cut.FindAll(".theme-choice[aria-label='Theme'] .theme-choice-option")
            .Single(option => option.TextContent.Contains("Dark"));

        Assert.Multiple(() =>
        {
            Assert.That(dark.GetAttribute("class"), Does.Contain("active"));
            Assert.That(dark.GetAttribute("aria-checked"), Is.EqualTo("true"));
            Assert.That(_ctx.JSInterop.Invocations.Any(invocation =>
                invocation.Identifier == "melody.setTheme"
                && invocation.Arguments.Contains("dark")), Is.True);
        });
    }

    [Test]
    public void Settings_Renders_Title_And_Tabs()
    {
        var cut = _ctx.Render<Settings>();
        Assert.That(cut.Markup, Does.Contain("Settings"));
        Assert.That(cut.Markup, Does.Contain("Accounts"));
        Assert.That(cut.Markup, Does.Contain("Quality"));
        Assert.That(cut.Markup, Does.Contain("Network"));
    }

    [Test]
    public void Settings_AccountsTab_ShowsByDefault()
    {
        var cut = _ctx.Render<Settings>();
        Assert.That(cut.Markup, Does.Contain("Connect Spotify"));
        Assert.That(cut.Markup, Does.Contain("Connect YouTube"));
        Assert.That(cut.Markup, Does.Contain("not connected"));
    }

    [Test]
    public void Settings_SpotifyHelp_AnswersTheApiPicker()
    {
        // Spotify's create-app dialog asks "which APIs are you planning to
        // use" with five cards; the help text must name the right one.
        var cut = _ctx.Render<Settings>();
        Assert.That(cut.Markup, Does.Contain("Web API"),
            "the Spotify steps must tell the user to pick Web API");
        Assert.That(cut.Markup, Does.Contain("development mode"),
            "dev mode (Premium owner, allowlist) must be explained");
    }

    [Test]
    public void Settings_YouTubeHelp_MentionsTestUserAndConsentScreen()
    {
        var cut = _ctx.Render<Settings>();
        Assert.That(cut.Markup, Does.Contain("Test user"),
            "the YouTube steps must mention adding yourself as test user");
        Assert.That(cut.Markup, Does.Contain("unverified app"),
            "the unverified-app warning must be explained, not a surprise");
    }

    [Test]
    public void Settings_NoStandaloneJellyfinTab_MediaServersInstead()
    {
        var cut = _ctx.Render<Settings>();

        var labels = cut.FindAll("button.tab-link").Select(b => b.TextContent.Trim()).ToList();
        Assert.That(labels, Does.Not.Contain("Jellyfin"),
            "the standalone Jellyfin tab is gone; profiles own servers now");
        Assert.That(labels, Does.Contain("Media servers"),
            "the connections tab is labelled Media servers");
    }

    [Test]
    public void Settings_PathsTab_ShowsPathFields()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Default paths").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Music path"));
            Assert.That(cut.Markup, Does.Contain("Playlist output folder"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_PathsTab_HasAFolderBrowseButton()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Default paths").Click();

        cut.WaitForAssertion(() =>
        {
            var browse = cut.FindAll("button.path-browse");
            Assert.That(browse, Is.Not.Empty, "path fields expose the folder picker");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_NetworkTab_NoLongerOwnsTheSpotifyCookie()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Network").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("FlareSolverr"));
            Assert.That(cut.Markup, Does.Not.Contain("Spotify web session"),
                "the one cookie lives on Accounts now");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_QualityTab_ShowsDefaultPresetAndSpectrum()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Quality").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Default audio quality"));
            Assert.That(cut.Markup, Does.Contain("Real quality check"));
            Assert.That(cut.Markup, Does.Contain("Spectrum check"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_QualityTab_ShowsVerificationToleranceKnobs()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Quality").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Spectrum strictness"),
                "the class gap is configurable");
            Assert.That(cut.Markup, Does.Contain("Length tolerance (seconds)"));
            Assert.That(cut.Markup, Does.Contain("Length tolerance (percent)"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_SaveAll_PersistsVerificationKnobs_AndWiresTheStore()
    {
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        var saved = MelodyBridge.Infrastructure.Services.PlaylistStore.Verification;
        try
        {
            var cut = _ctx.Render<Settings>();
            cut.FindAll("button.tab-link").First(b => b.TextContent == "Quality").Click();
            cut.WaitForAssertion(() =>
                Assert.That(cut.Markup, Does.Contain("Length tolerance (seconds)")), TimeSpan.FromSeconds(3));

            var seconds = cut.FindAll("input[type=number]")
                .First(i => i.ParentElement!.TextContent.Contains("Length tolerance (seconds)"));
            seconds.Change("45");
            var strictness = cut.FindAll("select")
                .First(s => s.TextContent.Contains("Balanced"));
            strictness.Change("1");

            cut.FindAll("button").First(b => b.TextContent.Trim() == "Save settings").Click();
            cut.WaitForAssertion(() =>
            {
                using var db = factory.CreateDbContext();
                var settings = db.DownloaderSettings.AsNoTracking().ToDictionary(s => s.Key, s => s.Value);
                Assert.That(settings.GetValueOrDefault("quality_length_tolerance_seconds"), Is.EqualTo("45"));
                Assert.That(settings.GetValueOrDefault("spectrum_class_gap"), Is.EqualTo("1"));

                var live = MelodyBridge.Infrastructure.Services.PlaylistStore.Verification();
                Assert.That(live.LengthToleranceSeconds, Is.EqualTo(45),
                    "the stored value is live without a restart");
                Assert.That(live.SpectrumClassGap, Is.EqualTo(1));
            }, TimeSpan.FromSeconds(3));
        }
        finally
        {
            MelodyBridge.Infrastructure.Services.PlaylistStore.Verification = saved;
        }
    }

    [Test]
    public void Settings_NetworkTab_ShowsFlareSolverrTester()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Network").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("FlareSolverr"));
            Assert.That(cut.Markup, Does.Contain("Test connection"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_NetworkTab_AutoIsTheDefaultWhenNoRowExists()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Network").Click();

        cut.WaitForAssertion(() =>
        {
            // No flaresolverr_url row: the appsettings "auto" must land
            // in the field so compose users never touch it.
            var field = cut.Find("input[placeholder='auto, http://flaresolverr:8191 or off']");
            Assert.That(field.GetAttribute("value"), Is.EqualTo("auto"),
                "the URL field starts at auto when no DB row overrides it");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_NetworkTab_HintExplainsAutoDetection()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Network").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("looks for that container on the Docker network"),
                "the hint must tell compose users they can leave auto alone");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_NetworkTab_TestButtonExistsAndIsEnabled()
    {
        // The auto sweep itself is covered by FlareSolverrSolverTests with
        // stubbed HTTP; the page's own HttpClient is not stubbable here,
        // so the UI side only pins the button down.
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Network").Click();

        cut.WaitForAssertion(() =>
        {
            var button = cut.FindAll("button").First(b => b.TextContent.Trim() == "Test connection");
            Assert.That(button.HasAttribute("disabled"), Is.False,
                "the tester starts enabled, ready to probe");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_ConnectionsTab_ManagesProfilesThroughRealStore()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("No profiles yet"),
                "a fresh database shows the empty state"), TimeSpan.FromSeconds(3));

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add connection").Click();

        var name = cut.Find("input[placeholder='Living room Jellyfin']");
        name.Change("Main server");
        var url = cut.Find("input[placeholder='http://jellyfin:8096']");
        url.Change("http://media:8096");
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Save profile").Click();

        // The saved profile must exist through the real store, not just markup.
        var profiles = _ctx.Services.GetRequiredService<MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        cut.WaitForAssertion(() =>
        {
            var all = profiles.GetAllAsync().GetAwaiter().GetResult();
            Assert.That(all.Count, Is.EqualTo(1), "the profile was persisted");
            Assert.That(all[0].Name, Is.EqualTo("Main server"));
            Assert.That(all[0].BaseUrl, Is.EqualTo("http://media:8096"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_JellyfinLibraryStatus_ReflectsTheManagedRoot()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"mb-jellyfin-status-{Guid.NewGuid():N}");
        _ctx.Services.GetRequiredService<MelodyBridge.Infrastructure.Services.SettingsStore>()
            .SetAsync("music_path", Path.GetTempPath()).GetAwaiter().GetResult();
        var profiles = _ctx.Services.GetRequiredService<
            MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        profiles.SaveAsync(new MelodyBridge.Infrastructure.Services.MediaServerProfile
        {
            Id = "jf-status",
            Name = "Living room",
            Kind = "Jellyfin",
            BaseUrl = "http://media:8096",
            ApiKey = "key",
            JellyfinLibraryPath = folder,
        }).GetAwaiter().GetResult();

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("library needs repair"),
                "a folder without a managed row is not shown as healthy");
        }, TimeSpan.FromSeconds(3));

        var archives = _ctx.Services.GetRequiredService<
            MelodyBridge.Infrastructure.Services.ArchiveProfileStore>();
        archives.SaveManagedAsync(new MelodyBridge.Infrastructure.Data.ArchiveProfileEntity
        {
            Id = "jellyfin:jf-status",
            Name = "Jellyfin library (Living room)",
            RootPath = folder,
            Format = "auto",
            Layout = MelodyBridge.Infrastructure.Services.ArchiveProfileLayouts.Album,
            HardLink = true,
            ManagedBy = "jellyfin:jf-status",
            AlwaysInclude = true,
            Enabled = true,
        }).GetAwaiter().GetResult();

        cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Not.Contain("library needs repair"));
            Assert.That(cut.Markup, Does.Contain("Jellyfin library"),
                "the matching managed root turns the row green");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_SavingAJellyfinFolder_AppliesTheManagedLibrary()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"mb-settings-library-{Guid.NewGuid():N}");
        var archiveFolder = Path.Combine(Path.GetTempPath(), $"mb-settings-archive-{Guid.NewGuid():N}");
        Directory.CreateDirectory(archiveFolder);
        try
        {
            var profiles = _ctx.Services.GetRequiredService<
                MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
            var archives = _ctx.Services.GetRequiredService<
                MelodyBridge.Infrastructure.Services.ArchiveProfileStore>();
            _ctx.Services.GetRequiredService<MelodyBridge.Infrastructure.Services.SettingsStore>()
                .SetAsync("music_path", Path.GetTempPath()).GetAwaiter().GetResult();
            var archive = archives.SaveAsync(new MelodyBridge.Infrastructure.Data.ArchiveProfileEntity
            {
                Name = "Opus archive",
                RootPath = archiveFolder,
                Format = "opus:128",
                Layout = MelodyBridge.Infrastructure.Services.ArchiveProfileLayouts.Playlist,
                Enabled = true,
            }).GetAwaiter().GetResult();
            profiles.SaveAsync(new MelodyBridge.Infrastructure.Services.MediaServerProfile
            {
                Id = "jf-save",
                Name = "Living room",
                Kind = "Jellyfin",
                BaseUrl = "http://media:8096",
                ApiKey = "key",
                JellyfinLibraryPath = folder,
                JellyfinLibrarySource = archive.Id,
            }).GetAwaiter().GetResult();

            var cut = _ctx.Render<Settings>();
            cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();
            cut.WaitForAssertion(() =>
                Assert.That(cut.Markup, Does.Contain("library needs repair")),
                TimeSpan.FromSeconds(3));
            cut.FindAll("button").First(b => b.TextContent.Trim() == "Edit").Click();
            cut.WaitForAssertion(() =>
            {
                Assert.That(cut.Markup, Does.Contain("Music library folder"));
                Assert.That(cut.Markup, Does.Contain("Opus archive"));
            }, TimeSpan.FromSeconds(3));
            cut.WaitForAssertion(() =>
            {
                var saves = cut.FindAll("button")
                    .Where(b => b.TextContent.Trim() == "Save profile").ToList();
                Assert.That(saves, Has.Count.EqualTo(1),
                    "the profile editor is ready before it is saved");
                Assert.That(saves[0].HasAttribute("disabled"), Is.False);
            }, TimeSpan.FromSeconds(3));
            cut.FindAll("button").Single(b => b.TextContent.Trim() == "Save profile").Click();
            cut.WaitForAssertion(() =>
                Assert.That(cut.FindAll("button")
                        .Any(b => b.TextContent.Trim() == "Save profile"), Is.False,
                    "the save closed the profile editor"),
                TimeSpan.FromSeconds(5));

            cut.WaitForAssertion(() =>
            {
                var managed = archives.GetAllIncludingManagedAsync().GetAwaiter().GetResult()
                    .Where(profile => profile.ManagedBy is not null)
                    .ToList();
                Assert.That(managed, Has.Count.EqualTo(1),
                    "saving the connection applies the managed library");
                Assert.Multiple(() =>
                {
                    Assert.That(managed[0].ManagedBy, Is.EqualTo("jellyfin:jf-save"));
                    Assert.That(managed[0].SourceProfileId, Is.EqualTo(archive.Id),
                        "the chosen archive is stored on the managed profile");
                });
            }, TimeSpan.FromSeconds(5));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
            try { Directory.Delete(archiveFolder, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public void Settings_DuplicateManagedOwnerRows_DoNotBreakThePage()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"mb-jellyfin-duplicate-{Guid.NewGuid():N}");
        var profiles = _ctx.Services.GetRequiredService<
            MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        profiles.SaveAsync(new MelodyBridge.Infrastructure.Services.MediaServerProfile
        {
            Id = "jf-duplicate",
            Name = "Living room",
            Kind = "Jellyfin",
            BaseUrl = "http://media:8096",
            ApiKey = "key",
            JellyfinLibraryPath = folder,
        }).GetAwaiter().GetResult();
        var factory = _ctx.Services.GetRequiredService<
            Microsoft.EntityFrameworkCore.IDbContextFactory<MelodyBridge.Infrastructure.Data.MelodyBridgeDbContext>>();
        using (var db = factory.CreateDbContext())
        {
            foreach (var id in new[] { "dup-a", "dup-b" })
            {
                db.ArchiveProfiles.Add(new MelodyBridge.Infrastructure.Data.ArchiveProfileEntity
                {
                    Id = id,
                    Name = "Jellyfin library (Living room)",
                    RootPath = folder,
                    Format = "auto",
                    Layout = MelodyBridge.Infrastructure.Services.ArchiveProfileLayouts.Album,
                    HardLink = true,
                    ManagedBy = "jellyfin:jf-duplicate",
                    AlwaysInclude = true,
                    Enabled = true,
                });
            }
            db.SaveChanges();
        }

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Living room"),
                "duplicate owner rows must not throw during load"),
            TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_MissingSourceRoot_ShowsRepair()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"mb-jellyfin-source-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var profiles = _ctx.Services.GetRequiredService<
                MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
            var settings = _ctx.Services.GetRequiredService<
                MelodyBridge.Infrastructure.Services.SettingsStore>();
            profiles.SaveAsync(new MelodyBridge.Infrastructure.Services.MediaServerProfile
            {
                Id = "jf-source",
                Name = "Living room",
                Kind = "Jellyfin",
                BaseUrl = "http://media:8096",
                ApiKey = "key",
                JellyfinLibraryPath = folder,
                JellyfinLibrarySource = "default",
            }).GetAwaiter().GetResult();
            settings.SetAsync("archive_path",
                Path.Combine(Path.GetTempPath(), $"mb-missing-archive-{Guid.NewGuid():N}"))
                .GetAwaiter().GetResult();
            _ctx.Services.GetRequiredService<
                    MelodyBridge.Infrastructure.Services.ArchiveProfileStore>()
                .SaveManagedAsync(new MelodyBridge.Infrastructure.Data.ArchiveProfileEntity
                {
                    Id = "jellyfin:jf-source",
                    Name = "Jellyfin library (Living room)",
                    RootPath = folder,
                    Format = "auto",
                    Layout = MelodyBridge.Infrastructure.Services.ArchiveProfileLayouts.Album,
                    HardLink = true,
                    ManagedBy = "jellyfin:jf-source",
                    AlwaysInclude = true,
                    Enabled = true,
                    SourceProfileId = "default",
                }).GetAwaiter().GetResult();

            var cut = _ctx.Render<Settings>();
            cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

            cut.WaitForAssertion(() =>
            {
                Assert.That(cut.Markup, Does.Contain("library needs repair"),
                    "a missing source root is a repair state");
            }, TimeSpan.FromSeconds(3));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public void Settings_MissingPrimarySource_ShowsRepair()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"mb-jellyfin-primary-source-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var profiles = _ctx.Services.GetRequiredService<
                MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
            var settings = _ctx.Services.GetRequiredService<
                MelodyBridge.Infrastructure.Services.SettingsStore>();
            settings.SetAsync("music_path",
                Path.Combine(Path.GetTempPath(), $"mb-missing-music-{Guid.NewGuid():N}"))
                .GetAwaiter().GetResult();
            profiles.SaveAsync(new MelodyBridge.Infrastructure.Services.MediaServerProfile
            {
                Id = "jf-primary-source",
                Name = "Living room",
                Kind = "Jellyfin",
                BaseUrl = "http://media:8096",
                ApiKey = "key",
                JellyfinLibraryPath = folder,
            }).GetAwaiter().GetResult();
            _ctx.Services.GetRequiredService<
                    MelodyBridge.Infrastructure.Services.ArchiveProfileStore>()
                .SaveManagedAsync(new MelodyBridge.Infrastructure.Data.ArchiveProfileEntity
                {
                    Id = "jellyfin:jf-primary-source",
                    Name = "Jellyfin library (Living room)",
                    RootPath = folder,
                    Format = "auto",
                    Layout = MelodyBridge.Infrastructure.Services.ArchiveProfileLayouts.Album,
                    HardLink = true,
                    ManagedBy = "jellyfin:jf-primary-source",
                    AlwaysInclude = true,
                    Enabled = true,
                }).GetAwaiter().GetResult();

            var cut = _ctx.Render<Settings>();
            cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

            cut.WaitForAssertion(() =>
                Assert.That(cut.Markup, Does.Contain("library needs repair"),
                    "a missing primary music folder is a repair state"),
                TimeSpan.FromSeconds(3));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public void Settings_JellyfinProfile_ExplainsTheManagedLibraryAndAllowsSkipping()
    {
        var profiles = _ctx.Services.GetRequiredService<
            MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        profiles.SaveAsync(new MelodyBridge.Infrastructure.Services.MediaServerProfile
        {
            Id = "jf-old",
            Name = "Old Jellyfin",
            Kind = "Jellyfin",
            BaseUrl = "http://media:8096",
            ApiKey = "key",
        }).GetAwaiter().GetResult();

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Jellyfin needs a music library folder"),
                "an upgraded profile gets a clear setup callout");
            Assert.That(cut.Markup, Does.Contain("library folder needed"),
                "the row itself names the missing folder");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Edit").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Music library folder"));
            Assert.That(cut.Markup, Does.Contain("managed archive"));
            Assert.That(cut.Markup, Does.Contain("leave this empty and save now"),
                "the folder is optional and skippable");
            Assert.That(cut.Markup, Does.Contain("Add this folder as a Music library"),
                "the manual Jellyfin step is documented in place");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Save profile").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindAll("input[placeholder='/music/jellyfin']"), Is.Empty,
                "the editor closes after saving without the optional folder");
        }, TimeSpan.FromSeconds(3));

        var saved = profiles.GetAllAsync().GetAwaiter().GetResult()
            .Single(profile => profile.Id == "jf-old");
        Assert.That(saved.JellyfinLibraryPath, Is.Null);
    }

    [Test]
    public void Settings_ConnectionsTab_SignIn_StoresTheSessionToken()
    {
        var login = new TestServices.StubJellyfinLogin();
        _ctx.Services.AddSingleton<MelodyBridge.Infrastructure.MediaServers.JellyfinLoginService>(login);

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add connection").Click();
        cut.Find("input[placeholder='Living room Jellyfin']").Change("Main server");
        cut.Find("input[placeholder='http://jellyfin:8096']").Change("http://media:8096");
        cut.Find("input[placeholder='jellyfin user']").Change("mbadmin");
        cut.Find("input[placeholder='password (not stored)']").Change("secret");

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Sign in").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(login.Calls, Is.EqualTo(1), "the button runs the sign-in");
            Assert.That(cut.Markup, Does.Contain("Signed in as mbadmin"));
        }, TimeSpan.FromSeconds(3));

        // Saving keeps the token on the profile, which is what the sync uses.
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Save profile").Click();
        var profiles = _ctx.Services.GetRequiredService<MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        cut.WaitForAssertion(() =>
        {
            var all = profiles.GetAllAsync().GetAwaiter().GetResult();
            Assert.That(all, Has.Count.EqualTo(1));
            Assert.That(all[0].ApiKey, Is.EqualTo("session-token"));
            Assert.That(all[0].Username, Is.EqualTo("mbadmin"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task Settings_ConnectionsTab_QuickConnect_ShowsTheCodeThenSignsIn()
    {
        var login = new TestServices.StubJellyfinLogin { QuickConnectPendingFirst = true };
        _ctx.Services.AddSingleton<MelodyBridge.Infrastructure.MediaServers.JellyfinLoginService>(login);

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Add connection").Click();
        cut.Find("input[placeholder='Living room Jellyfin']").Change("Main server");
        cut.Find("input[placeholder='http://jellyfin:8096']").Change("http://media:8096");

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Quick Connect").Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("ABCDEF"),
                "the code to type into Jellyfin is shown"), TimeSpan.FromSeconds(3));

        // Yield-poll: the poll continuation is scheduled on the renderer's
        // sync context, which WaitForAssertion does not pump.
        for (var i = 0; i < 60 && !cut.Markup.Contains("Signed in as mbadmin"); i++)
            await Task.Delay(100);

        Assert.Multiple(() =>
        {
            Assert.That(login.QuickConnectStarts, Is.EqualTo(1));
            Assert.That(cut.Markup, Does.Contain("Signed in as mbadmin"),
                "the approved request signs in");
        });
    }

    [Test]
    public void Settings_ConnectionsTab_TestButton_UsesJellyfinDirectory()
    {
        var directory = new Mock<MelodyBridge.Core.IMediaServerDirectory>();
        directory.SetupGet(d => d.Kind).Returns("Jellyfin");
        directory.Setup(d => d.TestConnectionAsync(
                It.Is<MediaServerConnection>(c => c.BaseUrl == "http://media:8096" && c.ApiKey == "key1"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        ReplaceService(directory);

        var profileStore = _ctx.Services.GetRequiredService<MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        profileStore.SaveAsync(new MelodyBridge.Infrastructure.Services.MediaServerProfile
        {
            Name = "Main server",
            BaseUrl = "http://media:8096",
            ApiKey = "key1",
            Kind = "Jellyfin",
        }).GetAwaiter().GetResult();

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Main server")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Test").Click();

        cut.WaitForAssertion(() =>
        {
            directory.Verify(d => d.TestConnectionAsync(
                It.Is<MediaServerConnection>(c => c.BaseUrl == "http://media:8096" && c.ApiKey == "key1"),
                It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(cut.Markup, Does.Contain("connected"),
                "the ok pill shows next to the row after a passing test");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_ConnectionsTab_MakeAppDefault_WritesGlobalJellyfinRows()
    {
        var profileStore = _ctx.Services.GetRequiredService<MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        profileStore.SaveAsync(new MelodyBridge.Infrastructure.Services.MediaServerProfile
        {
            Name = "Main server",
            BaseUrl = "http://media:8096",
            ApiKey = "key1",
            Kind = "Jellyfin",
        }).GetAwaiter().GetResult();

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Main server")), TimeSpan.FromSeconds(3));

        Assert.That(cut.Markup, Does.Not.Contain(">default<"),
            "no default pill before the user picks one");

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Use as app default").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain(">default<"),
                "the active profile carries the default pill");
        }, TimeSpan.FromSeconds(3));

        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        using (var db = factory.CreateDbContext())
        {
            var settings = db.DownloaderSettings.ToList();
            Assert.That(settings.First(s => s.Key == "jellyfin_url").Value,
                Is.EqualTo("http://media:8096"), "jellyfin_url row written from the profile");
            Assert.That(settings.First(s => s.Key == "jellyfin_key").Value,
                Is.EqualTo("key1"), "jellyfin_key row written from the profile");
        }
    }

    [Test]
    public void Settings_ConnectionsTab_MakeAppDefault_WritesNavidromeUsername()
    {
        var profileStore = _ctx.Services.GetRequiredService<MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        profileStore.SaveAsync(new MelodyBridge.Infrastructure.Services.MediaServerProfile
        {
            Name = "Nav server",
            BaseUrl = "http://nav:4533",
            ApiKey = "pw1",
            Kind = "Navidrome",
            Username = "alice",
        }).GetAwaiter().GetResult();

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Nav server")), TimeSpan.FromSeconds(3));

        cut.FindAll("button").First(b => b.TextContent.Trim() == "Use as app default").Click();

        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        using (var db = factory.CreateDbContext())
        {
            var settings = db.DownloaderSettings.ToList();
            Assert.That(settings.First(s => s.Key == "navidrome_url").Value,
                Is.EqualTo("http://nav:4533"), "navidrome_url row written from the profile");
            Assert.That(settings.First(s => s.Key == "navidrome_password").Value,
                Is.EqualTo("pw1"), "navidrome_password row written from the profile");
            Assert.That(settings.FirstOrDefault(s => s.Key == "navidrome_user")?.Value,
                Is.EqualTo("alice"),
                "a Navidrome default without its username cannot authenticate");
        }
    }

    [Test]
    public void Settings_ConnectionsTab_SeedsDefaultProfile_FromOldJellyfinSettings()
    {
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        using (var db = factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.DownloaderSettings.Add(new DownloaderSettingEntity
            { Key = "jellyfin_url", Value = "http://old-jellyfin:8096" });
            db.DownloaderSettings.Add(new DownloaderSettingEntity
            { Key = "jellyfin_key", Value = "old-key" });
            db.SaveChanges();
        }

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "Media servers").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Default"),
                "the old single-server settings became one profile");
            Assert.That(cut.Markup, Does.Contain("old single-server Jellyfin settings moved into a profile"),
                "the hint explains the migration");
        }, TimeSpan.FromSeconds(3));

        var profileStore = _ctx.Services.GetRequiredService<MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        var all = profileStore.GetAllAsync().GetAwaiter().GetResult();
        Assert.That(all.Count, Is.EqualTo(1), "exactly one seeded profile");
        Assert.That(all[0].Name, Is.EqualTo("Default"));
        Assert.That(all[0].BaseUrl, Is.EqualTo("http://old-jellyfin:8096"));
        Assert.That(all[0].ApiKey, Is.EqualTo("old-key"));
    }

    [Test]
    public void Settings_AboutTab_ShowsVersionUpdateCheckAndBackup()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent == "About").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain($"MelodyBridge {MelodyBridge.Core.AppInfo.Version}"),
                "the About tab shows the running version");
            Assert.That(cut.Markup, Does.Contain("Check for updates"));
            Assert.That(cut.Markup, Does.Contain("Export zip"));
            Assert.That(cut.Markup, Does.Contain("guided tour"));
            Assert.That(cut.Markup, Does.Contain("Export logs"),
                "logs export moved from Network to About");
            Assert.That(cut.Markup, Does.Contain("Check GitHub automatically"),
                "automatic update checks have a visible switch");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task Settings_AboutTab_UpdateCheckTogglePersists()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent.Trim() == "About").Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Check GitHub automatically")),
            TimeSpan.FromSeconds(3));
        var toggle = cut.FindAll("label.toggle-switch.wide")
            .Single(l => l.TextContent.Contains("Check GitHub automatically"))
            .QuerySelector("input[type='checkbox']")!;
        Assert.That(toggle.HasAttribute("checked"), Is.True,
            "automatic checks are on by default");

        toggle.Change(false);

        cut.WaitForAssertion(() =>
        {
            using var db = _ctx.Services
                .GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>()
                .CreateDbContext();
            Assert.That(db.DownloaderSettings
                    .Single(s => s.Key == MelodyBridge.Server.Services.UpdateService.EnabledKey)
                    .Value,
                Is.EqualTo("false"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_HasSaveButton()
    {
        var cut = _ctx.Render<Settings>();
        var btns = cut.FindAll("button");
        Assert.That(btns.Any(b => b.TextContent.Trim().Contains("Save settings")), Is.True);
    }

    [Test]
    public async Task Settings_SaveAll_NoLongerWritesJellyfinRows()
    {
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        var notifications = _ctx.Services
            .GetRequiredService<MelodyBridge.Server.Services.NotificationService>();
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Save settings").Click();

        cut.WaitForAssertion(() =>
            Assert.That(notifications.Snapshot().Any(n => n.Message == "Settings saved."), Is.True,
                "the save confirmation rides the shared toast stack"), TimeSpan.FromSeconds(3));

        using (var db = factory.CreateDbContext())
        {
            var keys = db.DownloaderSettings.Select(s => s.Key).ToList();
            Assert.That(keys, Does.Not.Contain("jellyfin_url"),
                "the old jellyfin fields are gone from SaveAll");
            Assert.That(keys, Does.Not.Contain("jellyfin_key"));
            Assert.That(keys, Does.Not.Contain("jellyfin_user"));
            Assert.That(keys, Does.Contain("music_path"),
                "the remaining settings still save");
        }
    }

    [Test]
    public async Task Settings_SaveAll_PersistsAccountCredentialFields()
    {
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        var cut = _ctx.Render<Settings>();

        cut.Find("input[placeholder='Spotify app Client ID']").Change("zz-spotify-client");
        cut.Find("input[placeholder='OAuth client ID']").Change("zz-youtube-client");
        cut.Find("input[placeholder='OAuth client secret']").Change("zz-youtube-secret");

        var notifications = _ctx.Services
            .GetRequiredService<MelodyBridge.Server.Services.NotificationService>();
        await cut.InvokeAsync(() =>
            cut.FindAll("button").First(b => b.TextContent.Trim() == "Save settings").Click());

        cut.WaitForAssertion(() =>
            Assert.That(notifications.Snapshot().Any(n => n.Message == "Settings saved."), Is.True),
            TimeSpan.FromSeconds(3));

        using var db = factory.CreateDbContext();
        var settings = db.DownloaderSettings.AsNoTracking().ToDictionary(s => s.Key, s => s.Value);
        Assert.That(settings.GetValueOrDefault("account:spotify:client_id"), Is.EqualTo("zz-spotify-client"),
            "Save settings owns every field on the page, credentials included");
        Assert.That(settings.GetValueOrDefault("account:youtube:client_id"), Is.EqualTo("zz-youtube-client"));
        Assert.That(settings.GetValueOrDefault("account:youtube:client_secret"), Is.EqualTo("zz-youtube-secret"));
    }

    [Test]
    public void Settings_TabStrip_ArrowKeysMoveToTheNextTab()
    {
        var cut = _ctx.Render<Settings>();
        Assert.That(cut.FindAll("button.tab-link.active").Single().TextContent.Trim(),
            Is.EqualTo("Accounts"), "Accounts is the default tab");

        cut.Find("button.tab-link.active").KeyDown(
            new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowRight" });

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("button.tab-link.active").Single().TextContent.Trim(),
                Is.EqualTo("Media servers"), "ArrowRight selects the next tab"), TimeSpan.FromSeconds(3));

        cut.Find("button.tab-link.active").KeyDown(
            new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowLeft" });
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("button.tab-link.active").Single().TextContent.Trim(),
                Is.EqualTo("Accounts"), "ArrowLeft walks back"), TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task Settings_AccountStatus_ReflectsRealStoredTokens()
    {
        var tokenStore = _ctx.Services
            .GetRequiredService<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>();
        await tokenStore.SaveTokensAsync("Spotify", new MelodyBridge.Core.AccountTokens(
            "access", "refresh", DateTime.UtcNow.AddHours(1)));

        var cut = _ctx.Render<Settings>();
        Assert.That(cut.Markup, Does.Contain("Disconnect"),
            "a connected account shows a disconnect button");
    }

    [Test]
    public void Settings_DefaultTab_IsMarkedActiveExactlyOnce()
    {
        var cut = _ctx.Render<Settings>();

        var active = cut.FindAll("button.tab-link.active");
        Assert.That(active.Count, Is.EqualTo(1),
            "exactly one tab carries the active class");
        Assert.That(active[0].TextContent.Trim(), Is.EqualTo("Accounts"),
            "the Accounts tab is active by default");
        Assert.That(active[0].GetAttribute("aria-current"), Is.EqualTo("tab"),
            "the active tab announces itself to screen readers");

        var selected = cut.FindAll("button.tab-link[aria-selected='true']");
        Assert.That(selected.Count, Is.EqualTo(1),
            "exactly one tab is aria-selected");
    }

    [Test]
    public void Settings_TabClick_MovesActiveStateAndPanel()
    {
        var cut = _ctx.Render<Settings>();

        cut.FindAll("button.tab-link").Single(b => b.TextContent.Trim() == "About").Click();

        var active = cut.FindAll("button.tab-link.active").Single();
        Assert.That(active.TextContent.Trim(), Is.EqualTo("About"),
            "clicking a tab moves the active marker");

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Check for updates"),
                "the About panel is visible");
            Assert.That(cut.Markup, Does.Not.Contain("Connect Spotify"),
                "the Accounts panel is hidden");
        }, TimeSpan.FromSeconds(3));

        cut.FindAll("button.tab-link").Single(b => b.TextContent.Trim() == "Accounts").Click();

        cut.WaitForAssertion(() =>
        {
            var back = cut.FindAll("button.tab-link.active").Single();
            Assert.That(back.TextContent.Trim(), Is.EqualTo("Accounts"),
                "clicking back returns the marker");
            Assert.That(cut.Markup, Does.Contain("Connect Spotify"),
                "the Accounts panel is back");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_TabClick_RewritesUrlFragment()
    {
        var cut = _ctx.Render<Settings>();

        cut.FindAll("button.tab-link").Single(b => b.TextContent.Trim() == "Quality").Click();

        var nav = _ctx.Services.GetRequiredService<NavigationManager>();
        Assert.That(nav.Uri, Does.EndWith("#quality"),
            "the tab id lands in the fragment so refresh keeps the tab");
    }

    [Test]
    public void Settings_Fragment_OpensTheNamedTab()
    {
        // The auth callback links /settings#accounts; the dashboard links
        // other sections. The fragment must pick the tab, not the default.
        var fixedNav = new FixedUriNavigationManager("http://localhost/", "http://localhost/settings#quality");
        var navDescriptor = _ctx.Services.FirstOrDefault(
            d => d.ServiceType == typeof(Microsoft.AspNetCore.Components.NavigationManager));
        if (navDescriptor is not null) _ctx.Services.Remove(navDescriptor);
        _ctx.Services.AddSingleton<Microsoft.AspNetCore.Components.NavigationManager>(fixedNav);

        var cut = _ctx.Render<Settings>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Audio quality"),
                "the #quality fragment opens the quality tab");
            Assert.That(cut.Markup, Does.Contain("Space Saver"),
                "the quality tab carries the preset dropdown");
            Assert.That(cut.Markup, Does.Not.Contain("Media server connections"),
                "and not the media servers tab");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_TabClick_UpdatesTheUrlFragment()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent.Trim() == "Network").Click();

        cut.WaitForAssertion(() =>
            Assert.That(_ctx.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>().Uri,
                Does.EndWith("#network"),
                "the fragment follows the tab, so refresh keeps it"),
            TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_AppearanceTab_ShowsAccentPickerWithAllPalettes()
    {
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent.Trim() == "Appearance").Click();

        var group = cut.Find(".accent-picker");
        Assert.That(group.GetAttribute("role"), Is.EqualTo("radiogroup"),
            "the picker announces itself as a radio group");

        var swatches = cut.FindAll("button.accent-swatch");
        Assert.That(swatches.Count, Is.EqualTo(9),
            "all nine palettes are offered");
        Assert.That(
            swatches.Select(s => s.GetAttribute("title")!.ToLowerInvariant()),
            Is.EquivalentTo(new[] { "teal", "cyan", "blue", "green", "violet", "rose", "orange", "amber", "slate" }),
            "the swatches carry their palette names");
    }

    [Test]
    public void Settings_AppearanceTab_MarksStoredAccentAsActive()
    {
        // The browser reports violet as the stored accent; the swatch must
        // reflect it instead of the default teal.
        _ctx.JSInterop.Setup<string>("melody.getAccent").SetResult("violet");

        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent.Trim() == "Appearance").Click();

        cut.WaitForAssertion(() =>
        {
            var active = cut.FindAll("button.accent-swatch.active").Single();
            Assert.That(active.GetAttribute("title"), Is.EqualTo("Violet"),
                "the stored accent carries the active class");
            Assert.That(active.GetAttribute("aria-checked"), Is.EqualTo("true"),
                "and announces itself as checked");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_DirectAppearanceLoad_ShowsStoredThemeAndAccent()
    {
        _ctx.JSInterop.Setup<string>("melody.getAccent").SetResult("violet");
        _ctx.JSInterop.Setup<string>("melody.getThemePreference").SetResult("dark");
        _ctx.Services.GetRequiredService<NavigationManager>()
            .NavigateTo("/settings#appearance");

        var cut = _ctx.Render<Settings>();

        cut.WaitForAssertion(() =>
        {
            var theme = cut.FindAll(".theme-choice[aria-label='Theme'] .theme-choice-option.active").Single();
            Assert.That(theme.TextContent.Trim(), Is.EqualTo("Dark"),
                "a direct #appearance request still shows the stored theme");
            var accent = cut.FindAll("button.accent-swatch.active").Single();
            Assert.That(accent.GetAttribute("title"), Is.EqualTo("Violet"),
                "and the stored accent");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Settings_AppearanceTab_ClickingSwatchCallsSetAccentAndMovesActive()
    {
        var setAccent = _ctx.JSInterop.SetupVoid("melody.setAccent", "rose");
        var cut = _ctx.Render<Settings>();
        cut.FindAll("button.tab-link").First(b => b.TextContent.Trim() == "Appearance").Click();

        cut.FindAll("button.accent-swatch").First(b => b.GetAttribute("title") == "Rose").Click();

        Assert.That(setAccent.Invocations.Count, Is.EqualTo(1),
            "the click hands the palette to the client script");
        cut.WaitForAssertion(() =>
        {
            var active = cut.FindAll("button.accent-swatch.active").Single();
            Assert.That(active.GetAttribute("title"), Is.EqualTo("Rose"),
                "the active marker moves to the clicked swatch");
            Assert.That(cut.FindAll("button.accent-swatch[aria-checked='true']").Single()
                .GetAttribute("title"), Is.EqualTo("Rose"),
                "the radio state moves with it");
        }, TimeSpan.FromSeconds(3));
    }
}
