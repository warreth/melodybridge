using AngleSharp.Dom;
using Bunit;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Components.Pages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// PlaylistDetails page quality UI: the preset selector reflects the
/// stored quality string, real measured facts appear per track in their
/// own Bitrate/Rate/Format columns, the optional File column shows the
/// filename, and the inflation warning pill shows for flagged files.
/// </summary>
[TestFixture]
[Category("UI")]
public class PlaylistDetailsQualityTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _dbPath = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.Services.AddPluginAuthMonitor();
        _ctx.Services.AddSingleton<IDownloaderRegistry>(new EmptyRegistry());
        _dbPath = Path.Combine(Path.GetTempPath(), $"mb-q-{Guid.NewGuid():N}.db");
        var factory = new TestSqliteFactory(_dbPath);
        using (var db = factory.CreateDbContext())
        {
            db.Database.EnsureCreated();
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-1",
                Name = "Quality UI test",
                SourceUrl = "https://example.com/pl",
                TargetDirectory = "/tmp",
                PreferredFormat = "mp3:192",
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m1",
                        Title = "Fine track",
                        Artist = "Artist",
                        Position = 0,
                        DownloadStatus = "downloaded",
                        Bitrate = 320,
                        SampleRateHz = 44100,
                        FileSizeBytes = 9_000_000,
                        MediaType = "mp3",
                        CurrentPath = "/tmp/fine-track.mp3",
                    },
                    new()
                    {
                        MelodyId = "m2",
                        Title = "Doubtful track",
                        Artist = "Artist",
                        Position = 1,
                        DownloadStatus = "downloaded",
                        ReviewKind = TrackReview.Spectrum,
                        ReviewText = "bitrate looks inflated: bandwidth stops at 11.0 kHz, far below what 320 kbps needs",
                        SourcePluginId = "yt-dlp",
                    },
                },
            });
            db.SaveChanges();
        }
        _ctx.Services.AddSingleton<IDbContextFactory<MelodyBridgeDbContext>>(factory);
        _ctx.Services.AddDownloadPages(factory);
        var tokenStore = new MelodyBridge.Infrastructure.Accounts.AccountTokenStore(factory, NullLogger<MelodyBridge.Infrastructure.Accounts.AccountTokenStore>.Instance);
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
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { /* best effort */ }
        }
    }

    /// <summary>The first data row of the track table, parsed from the DOM.</summary>
    private static IElement RowFor(IRenderedComponent<PlaylistDetails> cut, string title)
        => cut.FindAll("table tbody tr")
            .Single(tr => tr.QuerySelector("td strong")?.TextContent == title);

    /// <summary>Maps header names to cell indexes so assertions read by column.</summary>
    private static Dictionary<string, int> HeaderIndexes(IRenderedComponent<PlaylistDetails> cut)
        => cut.FindAll("table thead th")
            .Select((th, i) => (name: th.TextContent.Trim(), i))
            .Where(t => t.name.Length > 0)
            .ToDictionary(t => t.name, t => t.i);

    [Test]
    public void QualitySelector_ShowsStoredPreset()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Audio quality")), TimeSpan.FromSeconds(3));

        // One label, not two: the page no longer wraps the picker in its
        // own "Audio quality" label.
        var labelCount = System.Text.RegularExpressions.Regex
            .Matches(cut.Markup, "Audio quality").Count;
        Assert.That(labelCount, Is.EqualTo(1),
            "the picker carries the single quality label");

        // Two selects now: container and bitrate cap. The stored "mp3:192"
        // must land as MP3 + 192 kbps.
        var selects = cut.FindAll("select");
        Assert.That(selects.Count, Is.GreaterThanOrEqualTo(2));
        Assert.That(cut.Markup, Does.Contain("<option value=\"mp3\""),
            "the container select must carry the stored MP3 choice");
        Assert.That(cut.Markup, Does.Contain("<option value=\"192\""),
            "the bitrate select must offer the stored 192 kbps cap");
    }

    [Test]
    public void StrictQuality_Toggle_Renders_AndPersistsThroughTheStore()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Fail instead of stepping down if exact quality is unavailable")), TimeSpan.FromSeconds(3));

        Assert.That(cut.Markup, Does.Contain("only the exact quality above is accepted"),
            "the question mark explains what strict means");
        Assert.That(cut.Markup, Does.Not.Contain("Allow container changes"),
            "the container choice only appears when strict is off");

        var toggle = cut.FindAll("input[type=checkbox]")
            .First(i => i.ParentElement!.TextContent.Contains("Fail instead of stepping down if exact quality is unavailable"));
        toggle.Change(false);

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Allow container changes")), TimeSpan.FromSeconds(3));

        using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
        var saved = db.Playlists.Single(p => p.Id == "pl-1");
        Assert.That(saved.StrictQuality, Is.False, "the toggle persists on the playlist row");
        Assert.That(saved.AllowContainerChange, Is.True, "the container default stays on");
    }

    [Test]
    public void ScheduleSelect_SavesThePickedPreset()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Auto-sync schedule")), TimeSpan.FromSeconds(3));

        // Same six options everywhere; pick Weekly and save.
        var select = cut.FindAll("select").First(s => s.TextContent.Contains("Cron"));
        Assert.That(select.TextContent, Does.Contain("Manual"));
        Assert.That(select.TextContent, Does.Contain("Hourly"));
        Assert.That(select.TextContent, Does.Contain("Daily"));
        Assert.That(select.TextContent, Does.Contain("Monthly"));

        select.Change("Weekly");
        // Selects auto-save: the schedule persists without a Save button.
        cut.WaitForAssertion(() =>
        {
            using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
            var saved = db.Playlists.Find("pl-1")!;
            Assert.That(saved.ScheduleCron, Is.EqualTo("0 3 * * 1"),
                "the Weekly preset lands as its cron equivalent in the DB");
        }, TimeSpan.FromSeconds(3));
        using var db2 = new TestSqliteFactory(_dbPath).CreateDbContext();
        Assert.That(db2.Playlists.Find("pl-1")!.AutoSyncEnabled, Is.True,
            "the legacy boolean stays in sync for older readers");
    }

    [Test]
    public void HeaderEyebrow_UsesTheDisplayName()
    {
        using (var db = new TestSqliteFactory(_dbPath).CreateDbContext())
        {
            db.Playlists.Find("pl-1")!.SourcePlatform = Platform.AppleMusic;
            db.SaveChanges();
        }

        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Apple Music playlist"),
                "the header reads the display name, not the enum member");
            Assert.That(cut.Markup, Does.Not.Contain("AppleMusic playlist"),
                "source platforms render with their human name");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void TrackTable_ShowsFileSizeColumn()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Fine track")), TimeSpan.FromSeconds(3));

        Assert.That(cut.FindAll("th").Any(th => th.TextContent.Trim() == "Size"),
            Is.True, "the track table has a size column");
        Assert.That(cut.Markup, Does.Contain("8.6 MB"),
            "the 9,000,000 byte file renders as 8.6 MB next to the track");
    }

    [Test]
    public void TrackTable_SplitsQualityIntoSeparateColumns()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Fine track")), TimeSpan.FromSeconds(3));

        var headers = cut.FindAll("table thead th").Select(th => th.TextContent.Trim()).ToList();
        Assert.That(headers, Does.Contain("Bitrate"), "bitrate is its own column");
        Assert.That(headers, Does.Contain("Rate"), "sample rate is its own column");
        Assert.That(headers, Does.Contain("Format"), "the container is its own column");
        Assert.That(headers, Does.Not.Contains("Quality"),
            "the old combined Quality column is gone");

        // Parse the cells of the measured track by header index.
        var index = HeaderIndexes(cut);
        var cells = RowFor(cut, "Fine track").QuerySelectorAll("td");
        Assert.That(cells[index["Bitrate"]].TextContent.Trim(), Is.EqualTo("320 kbps"),
            "the measured bitrate sits in the Bitrate cell");
        Assert.That(cells[index["Rate"]].TextContent.Trim(), Is.EqualTo("44.1 kHz"),
            "the measured sample rate sits in the Rate cell");
        Assert.That(cells[index["Format"]].TextContent.Trim(), Is.EqualTo("MP3"),
            "the upper-cased container sits in the Format cell");
    }

    [Test]
    public void TrackTable_UnmeasuredTrack_ShowsDashInQualityColumns()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Doubtful track")), TimeSpan.FromSeconds(3));

        var index = HeaderIndexes(cut);
        var cells = RowFor(cut, "Doubtful track").QuerySelectorAll("td");
        // The track is marked downloaded but was never measured, so every
        // fact column renders the dash.
        Assert.That(cells[index["Bitrate"]].TextContent.Trim(), Is.EqualTo("-"));
        Assert.That(cells[index["Rate"]].TextContent.Trim(), Is.EqualTo("-"));
        Assert.That(cells[index["Format"]].TextContent.Trim(), Is.EqualTo("-"));
    }

    [Test]
    public void TrackTable_ShowsFilenameInOwnCell_WhenSettingOn()
    {
        using (var db = new TestSqliteFactory(_dbPath).CreateDbContext())
        {
            db.DownloaderSettings.Add(new DownloaderSettingEntity { Key = "show_filename", Value = "true" });
            db.SaveChanges();
        }

        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("fine-track.mp3")), TimeSpan.FromSeconds(3));

        var headers = cut.FindAll("table thead th").Select(th => th.TextContent.Trim()).ToList();
        Assert.That(headers, Does.Contain("File"),
            "the filename toggle adds its own column");

        var index = HeaderIndexes(cut);
        var cell = RowFor(cut, "Fine track").QuerySelectorAll("td")[index["File"]];
        Assert.That(cell.TextContent.Trim(), Is.EqualTo("fine-track.mp3"),
            "the filename lives in the File cell, not under the title");
        Assert.That(cell.QuerySelector("span")?.GetAttribute("title"),
            Is.EqualTo("/tmp/fine-track.mp3"),
            "hovering shows the full path");
    }

    [Test]
    public void TrackTable_HasNoFileColumn_WhenSettingOff()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Fine track")), TimeSpan.FromSeconds(3));

        var headers = cut.FindAll("table thead th").Select(th => th.TextContent.Trim()).ToList();
        Assert.That(headers, Does.Not.Contains("File"),
            "with show_filename off the column disappears entirely");
        Assert.That(cut.Markup, Does.Not.Contain("fine-track.mp3"),
            "the filename must not leak into the title cell either");
    }

    [Test]
    public void TrackTable_ShowsWarningPill_ForFlaggedTrack()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Doubtful track")), TimeSpan.FromSeconds(3));

        var warned = cut.FindAll("span.pill.warn");
        Assert.That(warned.Count, Is.EqualTo(1),
            "exactly the flagged track shows the warning pill");
        Assert.That(warned[0].GetAttribute("title"), Does.Contain("inflated"),
            "hovering the pill explains the doubt");
    }

    [Test]
    public void TrackTable_ShowsInflatedSummaryHint()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Fine track")), TimeSpan.FromSeconds(3));

        Assert.That(cut.Markup, Does.Contain("1 downloaded track needs a quality decision"),
            "the playlist summary explains the open review, with honest grammar");
        Assert.That(cut.Markup, Does.Contain("Keep"),
            "and names the two ways to settle it");
    }

    [Test]
    public void TrackTable_ReviewSummaryHint_CountsEveryKindButNotInformationalWarnings()
    {
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        using (var db = factory.CreateDbContext())
        {
            // The doubtful track is flagged for its length.
            var doubtful = db.Tracks.Single(t => t.MelodyId == "m2");
            doubtful.ReviewKind = TrackReview.Length;
            doubtful.ReviewText = "duration mismatch: 345.2s vs expected 300s";
            // A third track carries a spectrum review.
            db.Tracks.Add(new TrackEntity
            {
                MelodyId = "m3",
                Title = "Inflated track",
                Artist = "Artist",
                Position = 2,
                PlaylistEntityId = "pl-1",
                DownloadStatus = "downloaded",
                ReviewKind = TrackReview.Spectrum,
                ReviewText = "bitrate looks inflated: bandwidth stops at 11.0 kHz",
            });
            // The first track carries only an advisory quality hint.
            var fine = db.Tracks.Single(t => t.MelodyId == "m1");
            fine.Warning = "quality hint: bandwidth drops off at 15.0 kHz, about 160 kbps of real detail";
            db.SaveChanges();
        }

        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("2 downloaded tracks need a quality decision")),
            TimeSpan.FromSeconds(3));
        Assert.That(cut.Markup, Does.Contain("quality hint"),
            "the advisory hint still shows in the row, it just does not count as a decision");
    }

    [Test]
    public void TrackTable_ReviewSummaryHint_DisappearsWhenAllAreSettled()
    {
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        using (var db = factory.CreateDbContext())
        {
            var doubtful = db.Tracks.Single(t => t.MelodyId == "m2");
            doubtful.ReviewKind = null;
            doubtful.ReviewText = null;
            db.SaveChanges();
        }

        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Fine track")), TimeSpan.FromSeconds(3));

        Assert.That(cut.Markup, Does.Not.Contain("quality decision"),
            "a playlist without open reviews shows no decision hint");
    }

    [Test]
    public void Keep_OnTheTrackRow_ClearsTheReviewInTheDatabase()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Doubtful track")), TimeSpan.FromSeconds(3));

        var row = RowFor(cut, "Doubtful track");
        row.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Keep").Click();

        cut.WaitForAssertion(() =>
        {
            using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
            var settled = db.Tracks.Single(t => t.MelodyId == "m2");
            Assert.That(settled.ReviewKind, Is.Null, "Keep settles the review on the row");
            Assert.That(settled.DownloadStatus, Is.EqualTo("downloaded"),
                "and the file stays in the library");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Retry_OnTheTrackRow_RequeuesTheDownload()
    {
        // Seed a real path so the retry has a file to replace.
        var flaggedPath = Path.Combine(Path.GetTempPath(), $"mb-ui-review-{Guid.NewGuid():N}.mp3");
        File.WriteAllBytes(flaggedPath, new byte[64]);
        var factory = _ctx.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        using (var db = factory.CreateDbContext())
        {
            var doubtful = db.Tracks.Single(t => t.MelodyId == "m2");
            doubtful.CurrentPath = flaggedPath;
            db.SaveChanges();
        }

        try
        {
            var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));
            cut.WaitForAssertion(() =>
                Assert.That(cut.Markup, Does.Contain("Doubtful track")), TimeSpan.FromSeconds(3));

            var row = RowFor(cut, "Doubtful track");
            row.QuerySelectorAll("button").Single(b => b.TextContent.Trim() == "Retry").Click();

            cut.WaitForAssertion(() =>
            {
                using var db = new TestSqliteFactory(_dbPath).CreateDbContext();
                var retried = db.Tracks.Single(t => t.MelodyId == "m2");
                Assert.That(retried.ReviewKind, Is.Null, "the decision settled the review");
                Assert.That(retried.AvoidPluginId, Is.Null,
                    "the attempt ran and consumed the one-shot avoid hint");
            }, TimeSpan.FromSeconds(5));
            Assert.That(File.Exists(flaggedPath), Is.False,
                "Retry replaces the flagged file");
        }
        finally
        {
            try { File.Delete(flaggedPath); } catch { /* best effort */ }
        }
    }

    [Test]
    public void StatusSentence_SummarizesCountsWithoutChips()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("2 of 2 downloaded.")), TimeSpan.FromSeconds(3));

        var sentence = cut.Find(".playlist-status-sentence");
        Assert.That(sentence.TextContent, Does.Contain("1 waiting for a quality review"),
            "the flagged track is named in the sentence, not a chip");
        Assert.That(sentence.TextContent, Does.Contain("publishing to media servers is on"));
        Assert.That(cut.FindAll(".status-chip"), Is.Empty,
            "the five settings-head chips are gone");
    }

    [Test]
    public void SetupDisclosure_SitsAboveTracks_AndStartsCollapsed()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Tracks (2)")), TimeSpan.FromSeconds(3));

        var setupIndex = cut.Markup.IndexOf("Playlist setup", StringComparison.Ordinal);
        Assert.That(setupIndex, Is.GreaterThanOrEqualTo(0),
            "the setup disclosure is on the page");
        Assert.That(setupIndex,
            Is.LessThan(cut.Markup.IndexOf("Tracks (2)", StringComparison.Ordinal)),
            "the setup disclosure sits above the tracks, reachable without scrolling past them");
        Assert.That(cut.Markup.IndexOf("playlist-status-sentence", StringComparison.Ordinal),
            Is.LessThan(setupIndex),
            "the status sentence sits between the header and the setup disclosure");

        var details = cut.Find("details.playlist-setup-details");
        Assert.That(details.HasAttribute("open"), Is.False,
            "the setup starts folded away, so the tracks stay first on the page");
        var summary = details.QuerySelector("summary.playlist-setup-summary");
        Assert.That(summary, Is.Not.Null, "the disclosure bar is a summary row");
        Assert.That(summary!.TextContent, Does.Contain("Playlist setup"));
        Assert.That(summary.TextContent, Does.Contain("publishing on"),
            "the folded bar shows the current values, not just a label");
        Assert.That(summary.TextContent, Does.Contain("manual"),
            "the folded bar names the sync schedule");
        Assert.That(details.QuerySelectorAll("input").Count, Is.GreaterThan(0),
            "the setup controls themselves live inside the disclosure");
    }

    [Test]
    public void SyncSection_IsExpandedByDefaultAndKeepsItsControls()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));
        cut.WaitForState(() => cut.Markup.Contains("Auto-sync schedule"), TimeSpan.FromSeconds(3));

        var section = cut.Find("details.playlist-sync-section");
        Assert.Multiple(() =>
        {
            Assert.That(section.HasAttribute("open"), Is.True,
                "the sync schedule section starts expanded and visible");
            Assert.That(section.QuerySelector("summary")!.TextContent,
                Does.Contain("Auto-sync schedule"));
            Assert.That(section.QuerySelectorAll("select"), Is.Not.Empty,
                "the schedule control stays inside the section");
            Assert.That(section.TextContent, Does.Contain("Download new tracks after auto-sync"),
                "the auto-download toggle stays in the sync section");
            Assert.That(cut.Markup, Does.Contain("Sources (Pull from)"),
                "sync mode lives in the Pull in drawer");
            Assert.That(cut.Markup, Does.Contain("Media Server Read-Back"),
                "read-back lives in its dedicated Read back drawer");
        });
    }

    [Test]
    public void DownloadButtons_ReachTheCoordinator()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Download missing")), TimeSpan.FromSeconds(3));

        var coordinator = _ctx.Services.GetRequiredService<Application.Services.DownloadCoordinator>();
        var buttons = cut.FindAll("button").Where(b => b.TextContent.Contains("Download missing"));
        Assert.That(buttons.Count(), Is.EqualTo(1));
        buttons.First().Click();

        cut.WaitForAssertion(() =>
            Assert.That(coordinator.IsActive("pl-1"), Is.True),
            TimeSpan.FromSeconds(3));
    }
}
