using AngleSharp.Dom;
using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using MelodyBridge.Server.Components.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// The Advanced leftover panel against a real SQLite store and real files.
/// The scan is real, so the group rendering, preselection and confirmation
/// exercise the same services the page uses.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("UI")]
public class LeftoverFilesUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _root = null!;
    private string _music = null!;
    private string _archive = null!;
    private TestSqliteFactory _factory = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.Services.AddPluginAuthMonitor();
        _ctx.Services.AddSingleton<IDownloaderRegistry>(new EmptyRegistry());
        _root = Path.Combine(Path.GetTempPath(), $"mb-leftover-ui-{Guid.NewGuid():N}");
        _music = Path.Combine(_root, "music");
        _archive = Path.Combine(_root, "archive");
        Directory.CreateDirectory(_music);
        Directory.CreateDirectory(_archive);
        _factory = new TestSqliteFactory(Path.Combine(_root, "library.db"));
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        var settings = new SettingsStore(_factory);
        settings.SetAsync("music_path", _music).GetAwaiter().GetResult();
        settings.SetAsync("archive_path", _archive).GetAwaiter().GetResult();
        settings.SetAsync("playlist_folders", "true").GetAwaiter().GetResult();
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(_factory);
        _ctx.Services.AddDownloadPages(_factory);
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(
            _factory, NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
        _ctx.Services.AddSingleton(tokenStore);
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider(
            tokenStore, NullLogger<MelodyBridge.Infrastructure.Accounts.SpotifyAccountProvider>.Instance));
        _ctx.Services.AddSingleton(new MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider(
            tokenStore, NullLogger<MelodyBridge.Infrastructure.Accounts.YouTubeAccountProvider>.Instance));
    }

    [TearDown]
    public void TearDown()
    {
        _ctx.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static void Old(string path)
        => File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-30));

    private string SafeLeftover(string relative, string body = "leftover")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, body);
        Old(path);
        return path;
    }

    private string TaggedAudio(string relative)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, TestAudio.MinimalMp3());
        TaglibHelper.WriteMelodyId(path, "mb-ui-untracked");
        using (var file = TagLib.File.Create(path))
        {
            file.Tag.Title = "Untitled";
            file.Tag.Performers = new[] { "Someone" };
            file.Save();
        }
        Old(path);
        return path;
    }

    private IRenderedComponent<LeftoverFilesPanel> RenderPanel()
    {
        var cut = _ctx.Render<LeftoverFilesPanel>();
        WaitForScan(cut);
        return cut;
    }

    // The first scan starts after the first render and needs the render
    // queue to advance. Redraw while waiting instead of blocking it.
    private static void WaitForScan(IRenderedComponent<LeftoverFilesPanel> cut)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            Thread.Sleep(100);
            cut.Render();
            if (!cut.Markup.Contains("No scan yet")
                && !cut.Markup.Contains("Checking leftover files"))
            {
                return;
            }
        }
    }

    [Test]
    public void PopulatedPanel_PreselectsSafeRows_AndLeavesReviewAndKeptAlone()
    {
        var partial = SafeLeftover("music/Playlist A/.track-04f2.opus.part");
        var empty = Path.Combine(_music, "Playlist A", "Artwork");
        Directory.CreateDirectory(empty);
        var untracked = TaggedAudio("music/Unsorted/04 - Untitled.mp3");
        var young = Path.Combine(_music, "Playlist A", "young.opus.part");
        File.WriteAllText(young, "young");

        var cut = RenderPanel();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Safe to remove")), TimeSpan.FromSeconds(15));

        var safeRow = cut.FindAll("label.leftover-row.safe")
            .Single(row => row.TextContent.Contains("1 partial download"));
        var safeInput = safeRow.QuerySelector("input[type='checkbox']")!;
        Assert.Multiple(() =>
        {
            Assert.That(safeRow.TagName, Is.EqualTo("LABEL"),
                "the whole row is the label for the checkbox");
            Assert.That(safeInput.HasAttribute("checked"), Is.True,
                "safe items are preselected");
            Assert.That(safeInput.HasAttribute("disabled"), Is.False);

            var reviewRow = cut.FindAll("label.leftover-row.review")
                .Single(row => row.TextContent.Contains("1 untracked audio file"));
            Assert.That(reviewRow.QuerySelector("input")!.HasAttribute("checked"), Is.False,
                "review items are never preselected");

            var keptRow = cut.FindAll("label.leftover-row.kept")
                .Single(row => row.TextContent.Contains("young"));
            Assert.That(keptRow.QuerySelector("input")!.HasAttribute("disabled"), Is.True,
                "kept items are not offered");
        });
        Assert.That(cut.Markup, Does.Contain("Preselected"));
        Assert.That(cut.Markup, Does.Contain("Never preselected"));
        Assert.That(cut.Markup, Does.Contain("Remove selected,"));
        Assert.That(File.Exists(partial), Is.True);
        Assert.That(Directory.Exists(empty), Is.True);
        Assert.That(File.Exists(untracked), Is.True);
    }

    [Test]
    public void GroupRow_SelectsAndClearsEveryItemInTheGroup()
    {
        SafeLeftover("music/Playlist A/one.opus.part");
        SafeLeftover("music/Playlist A/two.opus.part");
        var cut = RenderPanel();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("2 partial downloads")), TimeSpan.FromSeconds(5));

        IElement GroupInput() => cut.FindAll("label.leftover-row.safe")
            .Single(row => row.TextContent.Contains("2 partial downloads"))
            .QuerySelector("input")!;

        GroupInput().Change(false);

        cut.WaitForAssertion(() =>
        {
            Assert.That(GroupInput().HasAttribute("checked"), Is.False);
            Assert.That(cut.Markup, Does.Contain("Remove selected, 0 files"));
        }, TimeSpan.FromSeconds(3));

        GroupInput().Change(true);

        cut.WaitForAssertion(() =>
        {
            Assert.That(GroupInput().HasAttribute("checked"), Is.True);
            Assert.That(cut.Markup, Does.Contain("Remove selected, 2 files"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void RowsAreNativeCheckboxesInLabels_AndActionsUseSharedButtonStyles()
    {
        SafeLeftover("music/Playlist A/one.opus.part");
        var cut = RenderPanel();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Remove selected,")), TimeSpan.FromSeconds(5));

        var row = cut.FindAll("label.leftover-row.safe")
            .Single(label => label.TextContent.Contains("1 partial download"));
        var checkbox = row.QuerySelector("input[type='checkbox']");

        Assert.Multiple(() =>
        {
            Assert.That(checkbox, Is.Not.Null);
            Assert.That(checkbox!.HasAttribute("disabled"), Is.False,
                "a safe checkbox is a native keyboard stop");
            Assert.That(checkbox.GetAttribute("tabindex"), Is.Not.EqualTo("-1"));
            Assert.That(checkbox.ParentElement?.TagName, Is.EqualTo("LABEL"),
                "the label activates the checkbox with a click or the keyboard");
            Assert.That(cut.FindAll("button")
                .All(button => button.ClassList.Contains("btn-modern")), Is.True,
                "every action keeps the shared 44px touch target");
        });

        var cssPath = Path.GetFullPath(Path.Combine(
            NUnit.Framework.TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..",
            "MelodyBridge.Server", "Components", "Shared", "LeftoverFilesPanel.razor.css"));
        Assert.That(File.ReadAllText(cssPath), Does.Contain("@media (pointer: coarse)"));
        Assert.That(File.ReadAllText(cssPath), Does.Contain(".leftover-row { min-height: 44px; }"));
    }

    [Test]
    public void Confirmation_NamesTheCounts_AndCancelKeepsFiles()
    {
        var partial = SafeLeftover("music/Playlist A/old.opus.part");
        var empty = Path.Combine(_music, "Playlist A", "Empty");
        Directory.CreateDirectory(empty);
        var cut = RenderPanel();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Remove selected,")), TimeSpan.FromSeconds(5));

        cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Remove selected,")).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Remove 1 selected file and 1 empty folder?"));
            Assert.That(cut.Markup, Does.Contain("These files are not used by any playlist"));
            Assert.That(cut.Markup, Does.Contain("Remove selected files"));
        }, TimeSpan.FromSeconds(3));

        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Cancel").Click();
        Assert.That(File.Exists(partial), Is.True);
        Assert.That(Directory.Exists(empty), Is.True);
    }

    [Test]
    public void Confirm_DeletesSelectedFilesAndFolder()
    {
        var partial = SafeLeftover("music/Playlist A/old.opus.part");
        var empty = Path.Combine(_music, "Playlist A", "Empty");
        Directory.CreateDirectory(empty);
        var cut = RenderPanel();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Remove selected,")), TimeSpan.FromSeconds(5));

        cut.FindAll("button")
            .Single(button => button.TextContent.Contains("Remove selected,")).Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Remove selected files")), TimeSpan.FromSeconds(3));
        cut.FindAll("button")
            .Single(button => button.TextContent.Trim() == "Remove selected files").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(File.Exists(partial), Is.False);
            Assert.That(Directory.Exists(empty), Is.False);
            Assert.That(cut.Markup, Does.Match("No leftovers found|Removed"));
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void EmptyState_ShowsCheckedRoots_AndNothingDeleted()
    {
        var cut = RenderPanel();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("No leftovers found"));
            Assert.That(cut.Markup, Does.Contain("Nothing was deleted"));
            Assert.That(cut.Markup, Does.Contain("Check again"));
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void MissingRoot_ShowsTheError_WithRetryAndSettings()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.ScanLocations.Add(new ScanLocationEntity
            {
                Path = Path.Combine(_root, "missing-folder"),
            });
            db.SaveChanges();
        }

        var cut = RenderPanel();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Could not read"));
            Assert.That(cut.Markup, Does.Contain("Retry root"));
            Assert.That(cut.Markup, Does.Contain("Open settings"));
            Assert.That(cut.Markup, Does.Contain("Nothing was deleted"));
        }, TimeSpan.FromSeconds(15));
    }

    [Test]
    public void RootError_RetryRoot_RunsAnotherScan()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.ScanLocations.Add(new ScanLocationEntity
            {
                Path = Path.Combine(_root, "missing-folder"),
            });
            db.SaveChanges();
        }
        var cut = RenderPanel();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Retry root")), TimeSpan.FromSeconds(5));

        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Retry root")
            .Click();
        WaitForScan(cut);

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Could not read")), TimeSpan.FromSeconds(5));
    }
}
