using AngleSharp.Dom;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Bunit;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Server.Components.Shared;

namespace MelodyBridge.Tests.Server.UiTests;

/// <summary>
/// TrackTable and PlaylistActionsHeader component tests: sorting
/// (click, direction, aria state, stability), row action callbacks,
/// badge states for every download status and the queue overlay, the
/// optional File column, and the header's button set per run state.
/// Everything renders the real components with in-memory entities.
/// </summary>
[TestFixture]
[Category("UI")]
public class TrackTableTests
{
    private Bunit.BunitContext _ctx = null!;

    public static List<TrackEntity> SampleTracks() => new()
    {
        new() { Title = "Charlie", Artist = "C Artist", Position = 2, DownloadStatus = "downloaded", Bitrate = 320, SampleRateHz = 44100, MediaType = "mp3", FileSizeBytes = 9_000_000, DurationMs = 200_000, CurrentPath = "/music/c.mp3" },
        new() { Title = "Alpha", Artist = "A Artist", Position = 0, DownloadStatus = "failed", DownloadError = "No match found through any plugin", FileSizeBytes = 0, DurationMs = 0 },
        new() { Title = "Bravo", Artist = "B Artist", Position = 1, DownloadStatus = "queued", FileSizeBytes = 2_000_000, DurationMs = 100_000 },
        new() { Title = "Delta", Artist = "D Artist", Position = 3, DownloadStatus = null, Warning = "low match confidence" },
    };

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [TearDown]
    public void TearDown() => _ctx.Dispose();

    private IRenderedComponent<TrackTable> Render(
        IReadOnlyList<TrackEntity>? tracks = null,
        bool busy = false,
        bool fileColumn = false,
        bool archiveState = false,
        IReadOnlyDictionary<string, bool>? archiveStates = null,
        Func<TrackEntity, string?>? queueLabel = null,
        Action<TrackEntity>? onRetry = null,
        Action<TrackEntity>? onRemove = null,
        Action<TrackEntity>? onArchive = null,
        Action<TrackEntity>? onWarning = null)
        => _ctx.Render<TrackTable>(pb =>
        {
            pb.Add(t => t.Tracks, tracks ?? SampleTracks());
            pb.Add(t => t.Busy, busy);
            pb.Add(t => t.ShowFilenameColumn, fileColumn);
            pb.Add(t => t.ShowArchiveState, archiveState);
            if (archiveStates is not null) pb.Add(t => t.ArchiveStates, archiveStates);
            if (queueLabel is not null) pb.Add(t => t.QueueLabel, queueLabel);
            if (onRetry is not null) pb.Add(t => t.OnRetry, t => { onRetry(t); return Task.CompletedTask; });
            if (onRemove is not null) pb.Add(t => t.OnRemove, t => { onRemove(t); return Task.CompletedTask; });
            if (onArchive is not null) pb.Add(t => t.OnArchiveAction, t => { onArchive(t); return Task.CompletedTask; });
            if (onWarning is not null) pb.Add(t => t.OnWarning, t => { onWarning(t); return Task.CompletedTask; });
        });

    private IElement ThFor(IRenderedComponent<TrackTable> cut, string label)
        => cut.FindAll("th").Single(th => th.TextContent
            .Replace("▴", "").Replace("▾", "").Trim() == label);

    private string[] TitleCells(IRenderedComponent<TrackTable> cut)
        => cut.FindAll(".cell-title strong").Select(e => e.TextContent).ToArray();

    private IElement SortButton(IRenderedComponent<TrackTable> cut, string label)
        => cut.FindAll(".th-sort").Single(b => b.TextContent
            .Replace("▴", "").Replace("▾", "").Trim() == label);

    // ── Sorting ─────────────────────────────────────────────────────

    [Test]
    public void LargePlaylist_RendersOnlyOnePage_AndMovesThroughTheRest()
    {
        var tracks = Enumerable.Range(0, 3000)
            .Select(i => new TrackEntity
            {
                Id = i + 1,
                Title = $"Track {i}",
                Artist = "Artist",
                Position = i,
                DownloadStatus = "pending",
            })
            .ToList();
        var visibleSizes = new List<int>();
        var cut = _ctx.Render<TrackTable>(pb =>
        {
            pb.Add(t => t.Tracks, tracks);
            pb.Add(t => t.OnVisibleTracksChanged, (IReadOnlyList<TrackEntity> visible) =>
            {
                visibleSizes.Add(visible.Count);
                return Task.CompletedTask;
            });
        });

        Assert.Multiple(() =>
        {
            Assert.That(cut.FindAll("tbody tr"), Has.Count.EqualTo(100),
                "only one page of rows is rendered for a 3000-track playlist");
            Assert.That(cut.Markup.Length, Is.LessThan(500_000),
                "the old whole-list render produced over 4 MB of markup");
            Assert.That(cut.Find(".table-pager-page").TextContent.Trim(), Is.EqualTo("Page 1 of 30"));
            Assert.That(visibleSizes, Is.Not.Empty);
            Assert.That(visibleSizes[0], Is.EqualTo(100),
                "the page gets only the visible slice for archive checks");
        });

        cut.Find("button[aria-label='Next page']").Click();

        Assert.Multiple(() =>
        {
            Assert.That(TitleCells(cut)[0], Is.EqualTo("Track 100"));
            Assert.That(cut.Find(".table-pager-page").TextContent.Trim(), Is.EqualTo("Page 2 of 30"));
            Assert.That(visibleSizes[^1], Is.EqualTo(100));
        });
    }

    [Test]
    public async Task Another_Playlist_Sends_The_Pager_Back_To_The_First_Page()
    {
        // The component is reused when the user moves to another playlist.
        // The page number belongs to the old list, so it goes back to one.
        var tracks = Enumerable.Range(0, 3000)
            .Select(i => new TrackEntity
            {
                Id = i + 1,
                Title = $"Track {i}",
                Artist = "Artist",
                Position = i,
                DownloadStatus = "pending",
            })
            .ToList();
        var cut = _ctx.Render<TrackTable>(pb =>
        {
            pb.Add(t => t.Tracks, tracks);
            pb.Add(t => t.ResetKey, "playlist-a");
        });

        cut.Find("button[aria-label='Next page']").Click();
        cut.Find("button[aria-label='Next page']").Click();
        Assert.That(cut.Find(".table-pager-page").TextContent.Trim(), Is.EqualTo("Page 3 of 30"));

        // The route changed: the same component, a different playlist.
        await cut.InvokeAsync(async () =>
            await cut.Instance.SetParametersAsync(ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    [nameof(TrackTable.Tracks)] = tracks,
                    [nameof(TrackTable.ResetKey)] = "playlist-b",
                })));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Find(".table-pager-page").TextContent.Trim(), Is.EqualTo("Page 1 of 30"),
                "the pager starts over for the new playlist");
            Assert.That(TitleCells(cut)[0], Is.EqualTo("Track 0"));
        });
    }

    [Test]
    public void Default_Order_Follows_Position()
    {
        var cut = Render();
        Assert.That(TitleCells(cut), Is.EqualTo(new[] { "Alpha", "Bravo", "Charlie", "Delta" }));
    }

    [Test]
    public void Sort_By_Title_Clicks_Ascending_Then_Descending()
    {
        var cut = Render();
        SortButton(cut, "Title").Click();
        Assert.That(TitleCells(cut), Is.EqualTo(new[] { "Alpha", "Bravo", "Charlie", "Delta" }));

        SortButton(cut, "Title").Click();
        Assert.That(TitleCells(cut), Is.EqualTo(new[] { "Delta", "Charlie", "Bravo", "Alpha" }));
        Assert.That(cut.Instance.SortKey, Is.EqualTo("Title"));
        Assert.That(cut.Instance.SortDescending, Is.True);
    }

    [Test]
    public void Sort_By_Duration_Nulls_First_Ascending()
    {
        // Alpha and Delta carry no duration; the tiebreak keeps their
        // playlist order, then Bravo (100s), then Charlie (200s).
        var cut = Render();
        SortButton(cut, "Length").Click();
        Assert.That(TitleCells(cut), Is.EqualTo(new[] { "Alpha", "Delta", "Bravo", "Charlie" }));
    }

    [Test]
    public void Sort_By_Status_Groups_Failed_First()
    {
        var cut = Render();
        SortButton(cut, "Status").Click();
        // failed -> queued -> pending(null) -> downloaded
        Assert.That(TitleCells(cut), Is.EqualTo(new[] { "Alpha", "Bravo", "Delta", "Charlie" }));
    }

    [Test]
    public void Sort_Equal_Keys_Keep_Position_Tiebreak_Descending()
    {
        var tracks = new List<TrackEntity>
        {
            new() { Title = "same", Artist = "X", Position = 0 },
            new() { Title = "same", Artist = "Y", Position = 1 },
            new() { Title = "same", Artist = "Z", Position = 2 },
        };
        var cut = Render(tracks);
        SortButton(cut, "Title").Click();  // asc
        SortButton(cut, "Title").Click();  // desc: primary flips, tiebreak stays 0,1,2
        Assert.That(TitleCells(cut), Is.EqualTo(new[] { "same", "same", "same" }));
        var artists = cut.FindAll(".cell-artist").Select(e => e.TextContent).ToArray();
        Assert.That(artists, Is.EqualTo(new[] { "X", "Y", "Z" }));
    }

    [Test]
    public void Every_Column_Header_Is_Sortable()
    {
        var cut = Render();
        var sortable = cut.FindAll(".th-sort").Select(b => b.TextContent.Replace("▴", "").Replace("▾", "").Trim()).ToList();
        Assert.That(sortable, Is.EqualTo(new[]
        {
            "Added", "Title", "Artist", "Length", "Size", "Bitrate", "Rate", "Format", "Status",
        }));
    }

    [Test]
    public void File_Column_Header_Is_Sortable_When_Shown()
    {
        var cut = Render(fileColumn: true);
        var fileButton = cut.FindAll(".th-sort").Single(b => b.TextContent
            .Replace("▴", "").Replace("▾", "").Trim() == "File");
        fileButton.Click();
        Assert.That(cut.Instance.SortKey, Is.EqualTo("File"),
            "the optional File column joins the sort");
    }

    [Test]
    public void Sort_By_Bitrate_Puts_Measured_Rows_First_Ascending()
    {
        var tracks = new List<TrackEntity>
        {
            new() { Title = "High", Position = 0, DownloadStatus = "downloaded", Bitrate = 320 },
            new() { Title = "None", Position = 1, DownloadStatus = "pending" },
            new() { Title = "Low", Position = 2, DownloadStatus = "downloaded", Bitrate = 128 },
        };
        var cut = Render(tracks);
        SortButton(cut, "Bitrate").Click();
        Assert.That(TitleCells(cut), Is.EqualTo(new[] { "None", "Low", "High" }));

        SortButton(cut, "Bitrate").Click();
        Assert.That(TitleCells(cut), Is.EqualTo(new[] { "High", "Low", "None" }));
    }

    [Test]
    public void Sort_By_Rate_And_Format_Use_The_Stored_Facts()
    {
        var tracks = new List<TrackEntity>
        {
            new() { Title = "Cd", Position = 0, DownloadStatus = "downloaded", SampleRateHz = 44100, MediaType = "flac" },
            new() { Title = "Hi", Position = 1, DownloadStatus = "downloaded", SampleRateHz = 96000, MediaType = "mp3" },
            new() { Title = "Unknown", Position = 2, DownloadStatus = "downloaded" },
        };
        var byRate = Render(tracks);
        SortButton(byRate, "Rate").Click();
        Assert.That(TitleCells(byRate), Is.EqualTo(new[] { "Unknown", "Cd", "Hi" }));

        var byFormat = Render(tracks);
        SortButton(byFormat, "Format").Click();
        Assert.That(TitleCells(byFormat), Is.EqualTo(new[] { "Unknown", "Cd", "Hi" }));
    }

    [Test]
    public void Sort_By_File_Uses_The_Basename()
    {
        var tracks = new List<TrackEntity>
        {
            new() { Title = "B", Position = 0, DownloadStatus = "downloaded", CurrentPath = "/music/b.mp3" },
            new() { Title = "A", Position = 1, DownloadStatus = "downloaded", CurrentPath = "/music/a.flac" },
            new() { Title = "None", Position = 2, DownloadStatus = "pending" },
        };
        var cut = Render(tracks, fileColumn: true);
        SortButton(cut, "File").Click();
        Assert.That(TitleCells(cut), Is.EqualTo(new[] { "None", "A", "B" }));
    }

    [Test]
    public void Aria_Sort_Reflects_Active_Column_And_Direction()
    {
        var cut = Render();
        Assert.That(ThFor(cut, "Title").GetAttribute("aria-sort"), Is.EqualTo("none"));

        SortButton(cut, "Title").Click();
        Assert.That(ThFor(cut, "Title").GetAttribute("aria-sort"), Is.EqualTo("ascending"));

        SortButton(cut, "Title").Click();
        Assert.That(ThFor(cut, "Title").GetAttribute("aria-sort"), Is.EqualTo("descending"));

        Assert.That(ThFor(cut, "Artist").GetAttribute("aria-sort"), Is.EqualTo("none"));
    }

    // ── Row actions ────────────────────────────────────────────────

    [Test]
    public void Download_Button_Shown_For_Retriable_States_And_Fires_OnRetry()
    {
        TrackEntity? retryPayload = null;
        var tracks = SampleTracks();
        var cut = Render(tracks, onRetry: t => retryPayload = t);

        var row = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Alpha"));
        var download = row.QuerySelector("button[title='Download this track now']");
        Assert.That(download, Is.Not.Null, "failed rows offer a retry");
        download!.Click();
        Assert.That(ReferenceEquals(retryPayload, tracks[1]), Is.True,
            "the callback receives the exact entity instance");
    }

    [Test]
    public void Remove_Button_Shown_When_Status_Set_And_Fires_OnRemove()
    {
        TrackEntity? removePayload = null;
        var tracks = SampleTracks();
        var cut = Render(tracks, onRemove: t => removePayload = t);

        var row = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Charlie"));
        row.QuerySelector("button[title='Remove the track or delete its file: choose in the dialog']")!.Click();
        Assert.That(ReferenceEquals(removePayload, tracks[0]), Is.True);

        var pendingRow = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Delta"));
        Assert.That(pendingRow.QuerySelector("button[title='Remove from the playlist']"),
            Is.Null, "a track without a status has nothing to remove");
    }

    // ── Archive state check ────────────────────────────────────────

    [Test]
    public void Archive_Check_ShowsGreen_WhenTheCopyExistsOnDisk()
    {
        var archiveFile = Path.Combine(Path.GetTempPath(), $"mb-tt-archive-{Guid.NewGuid():N}.mp3");
        File.WriteAllBytes(archiveFile, new byte[] { 1, 2, 3 });
        try
        {
            var tracks = SampleTracks();
            tracks[0].ArchivePath = archiveFile;
            // The page stats the paths off the render path and passes the
            // verdicts in; the table itself must never touch the disk.
            var cut = Render(tracks, archiveState: true,
                archiveStates: new Dictionary<string, bool> { [archiveFile] = true });

            var row = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Charlie"));
            var pill = row.QuerySelectorAll("span.pill")
                .Single(p => p.GetAttribute("title")?.StartsWith("Archive copy present") == true);
            Assert.That(pill.ClassList, Does.Contain("ok"));
            Assert.That(pill.GetAttribute("title"), Does.Contain(archiveFile));
        }
        finally
        {
            try { File.Delete(archiveFile); } catch { /* best effort */ }
        }
    }

    [Test]
    public void Archive_Check_Idle_WhenTheTrackHasNoCopyYet()
    {
        var tracks = SampleTracks();
        var cut = Render(tracks, archiveState: true);

        var row = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Charlie"));
        var pill = row.QuerySelectorAll("span.pill")
            .Single(p => p.GetAttribute("title")?.Contains("No archive copy") == true);
        Assert.That(pill.ClassList, Does.Contain("neutral"),
            "no copy yet is a calm state, not a warning");

        // A recorded copy that vanished is the real problem: warn, and
        // say which file is gone.
        tracks[0].ArchivePath = "/does/not/exist.mp3";
        var cut2 = Render(tracks, archiveState: true,
            archiveStates: new Dictionary<string, bool> { ["/does/not/exist.mp3"] = false });
        var warn = cut2.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Charlie"))
            .QuerySelectorAll("span.pill")
            .Single(p => p.GetAttribute("title")?.Contains("missing from disk") == true);
        Assert.That(warn.ClassList, Does.Contain("warn"));
        Assert.That(warn.GetAttribute("title"), Does.Contain("/does/not/exist.mp3"));
    }

    [Test]
    public void Archive_Check_UnknownPath_RendersNoPillYet()
    {
        // The check is still running: a wrong state would be worse than
        // none, so the pill appears with the verdict (next render).
        var tracks = SampleTracks();
        tracks[0].ArchivePath = "/music/archive/charlie.mp3";
        var cut = Render(tracks, archiveState: true);

        var row = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Charlie"));
        Assert.That(row.QuerySelectorAll("span.pill")
            .Any(p => p.GetAttribute("title")?.Contains("Archive copy") == true), Is.False);
    }

    [Test]
    public void Archive_Check_Hidden_WithoutTheParameter()
    {
        var cut = Render(SampleTracks());
        Assert.That(cut.Markup, Does.Not.Contain("Archive copy present"));
        Assert.That(cut.Markup, Does.Not.Contain("No archive copy"));
    }

    [Test]
    public void ClickablePills_HaveAnAccessibleName()
    {
        var cut = Render(archiveState: true,
            onArchive: _ => { }, onWarning: _ => { });

        var warning = cut.FindAll("button.pill-button")
            .Single(b => b.GetAttribute("aria-label")?.StartsWith("Issue:") == true);
        Assert.That(warning.GetAttribute("aria-label"), Does.Contain("low match confidence"),
            "the warning button names the problem instead of reading as an exclamation mark");

        var archive = cut.FindAll("button.pill-button")
            .Single(b => b.GetAttribute("aria-label") == "No archive copy for this track yet");
        Assert.That(archive, Is.Not.Null,
            "the icon-only archive button has an accessible name");
    }

    [Test]
    public void Busy_Disables_Row_Buttons()
    {
        var cut = Render(busy: true);
        var buttons = cut.FindAll("tbody button");
        Assert.That(buttons, Is.Not.Empty);
        Assert.That(buttons.All(b => b.HasAttribute("disabled")), Is.True);
    }

    // ── Badge states ───────────────────────────────────────────────

    [Test]
    public void Status_Pills_Map_Every_State()
    {
        var cut = Render();
        var row = cut.Find("tbody tr");

        var pill = row.QuerySelector("span.pill")!;
        Assert.That(pill.ClassList, Does.Contain("err"));
        Assert.That(pill.TextContent, Is.EqualTo("failed"));
        Assert.That(pill.GetAttribute("title"), Is.EqualTo("No match found through any plugin"));

        var bang = row.QuerySelector("span.pill.pill-tight")!;
        Assert.That(bang.ClassList, Does.Contain("err"), "the failed row carries the error bang pill");
        Assert.That(bang.TextContent.Trim(), Is.EqualTo("!"));
    }

    [Test]
    public void Warning_Renders_Bang_Pill_Beside_Status()
    {
        var cut = Render();
        var row = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Delta"));
        var bang = row.QuerySelector("span.pill.warn")!;
        Assert.That(bang.GetAttribute("title"), Is.EqualTo("low match confidence"));
    }

    [Test]
    public void QueueLabel_Downloading_Shows_Pulsing_Warn_Pill()
    {
        var cut = Render(queueLabel: t => t.Title == "Bravo" ? "downloading" : null);
        var row = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Bravo"));
        var pill = row.QuerySelector("span.pill.warn")!;
        Assert.That(pill.ClassList, Does.Contain("pulse"));
        Assert.That(pill.TextContent, Is.EqualTo("downloading"));
    }

    [Test]
    public void QueueLabel_InQueue_Shows_Info_Pill()
    {
        var cut = Render(queueLabel: t => t.Title == "Bravo" ? "in queue · #2" : null);
        var row = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Bravo"));
        Assert.That(row.QuerySelector("span.pill.info")!.TextContent, Is.EqualTo("in queue · #2"));
    }

    [Test]
    public void Queued_And_Downloaded_States_Render_Correct_Pills()
    {
        var cut = Render();
        var queued = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Bravo"));
        Assert.That(queued.QuerySelector("span.pill.neutral")!.TextContent, Is.EqualTo("queued"));

        var downloaded = cut.FindAll("tbody tr").Single(tr => tr.TextContent.Contains("Charlie"));
        Assert.That(downloaded.QuerySelector("span.pill.ok")!.TextContent, Is.EqualTo("downloaded"));
    }

    // ── File column and empty state ────────────────────────────────

    [Test]
    public void Filename_Column_Optional_And_Shows_Basename()
    {
        var with = Render(fileColumn: true);
        Assert.That(with.FindAll("th.col-file"), Is.Not.Empty, "the File column header shows");
        Assert.That(with.Markup, Does.Contain("c.mp3"), "the cell shows the basename only");

        var without = Render();
        Assert.That(without.FindAll("th.col-file"), Is.Empty, "the File column stays away");
    }

    [Test]
    public void Empty_Tracks_Show_The_Filter_Empty_Row()
    {
        var cut = Render(tracks: new List<TrackEntity>());
        var empty = cut.Find("td.empty-row");
        Assert.That(empty.TextContent, Is.EqualTo("No tracks match the filter."));
        Assert.That(empty.GetAttribute("colspan"), Is.EqualTo("10"));
    }

    [Test]
    public void Cells_Carry_The_Clip_Classes()
    {
        var cut = Render();
        Assert.That(cut.Find(".cell-title").ClassList, Does.Contain("cell-title"));
        Assert.That(cut.Find(".cell-artist").ClassList, Does.Contain("cell-artist"));
    }

    // ── PlaylistActionsHeader ──────────────────────────────────────

    private IRenderedComponent<PlaylistActionsHeader> RenderHeader(
        bool showRefresh = false,
        bool showDownloadGroup = false,
        Application.Services.DownloadRunState state = Application.Services.DownloadRunState.Finished,
        bool busy = false,
        int failedCount = 0,
        bool withScan = false,
        Action? onDelete = null)
        => _ctx.Render<PlaylistActionsHeader>(pb =>
        {
            pb.Add(h => h.Eyebrow, "Spotify playlist");
            pb.Add(h => h.Name, "Test playlist");
            pb.Add(h => h.ShowRefresh, showRefresh);
            pb.Add(h => h.ShowDownloadGroup, showDownloadGroup);
            pb.Add(h => h.DownloadState, state);
            pb.Add(h => h.Busy, busy);
            pb.Add(h => h.FailedCount, failedCount);
            if (withScan)
                pb.Add(h => h.OnScanLocal, EventCallback.Factory.Create(new object(), () => { }));
            if (onDelete is not null)
                pb.Add(h => h.OnDelete, EventCallback.Factory.Create(new object(), onDelete));
        });

    private static string ButtonLabels(IRenderedComponent<PlaylistActionsHeader> cut)
        => string.Join("|", cut.FindAll(".detail-actions button").Select(b => b.TextContent.Trim()));

    [Test]
    public void Header_Shows_Idle_Button_Set()
    {
        var cut = RenderHeader();
        Assert.That(ButtonLabels(cut), Is.EqualTo("Download missing|More actions"),
            "idle: the primary download action plus the More actions trigger, nothing else");
        Assert.That(cut.FindAll(".card-menu-items"), Is.Empty,
            "the menu starts closed");
    }

    [Test]
    public void Header_Refresh_Only_With_Live_Source()
    {
        var with = RenderHeader(showRefresh: true);
        Assert.That(ButtonLabels(with), Is.EqualTo("Download missing|Refresh|More actions"));

        var without = RenderHeader();
        Assert.That(ButtonLabels(without), Does.Not.Contains("Refresh"));
    }

    [Test]
    public void Header_Active_Run_Shows_Pause_And_Cancel()
    {
        var cut = RenderHeader(showDownloadGroup: true,
            state: Application.Services.DownloadRunState.Running);
        Assert.That(ButtonLabels(cut), Is.EqualTo("Pause|Cancel|More actions"));
    }

    [Test]
    public void Header_Paused_Run_Shows_Resume_And_Cancel()
    {
        var cut = RenderHeader(showDownloadGroup: true,
            state: Application.Services.DownloadRunState.Paused);
        Assert.That(ButtonLabels(cut), Is.EqualTo("Resume|Cancel|More actions"));
    }

    [Test]
    public void Header_Busy_Disables_Sensitive_Buttons()
    {
        var cut = RenderHeader(showRefresh: true, busy: true);
        var disabled = cut.FindAll(".detail-actions button[disabled]")
            .Select(b => b.TextContent.Trim()).ToList();
        Assert.That(disabled, Is.EqualTo(new[] { "Fetching…" }),
            "the visible buttons disable while busy");

        cut.Find("button.card-menu-trigger").Click();
        var menuDisabled = cut.FindAll(".card-menu-items button[disabled]")
            .Select(b => b.TextContent.Trim()).ToList();
        Assert.That(menuDisabled, Is.EqualTo(new[] { "Export CSV", "Remove playlist" }),
            "the menu actions disable too");
    }

    [Test]
    public void Header_MoreActions_OpensWithTheSecondaryActions()
    {
        var cut = RenderHeader(showRefresh: true, failedCount: 2, withScan: true);
        Assert.That(ButtonLabels(cut), Is.EqualTo("Download missing|Retry failed (2)|Refresh|More actions"),
            "failed tracks promote their retry next to the primary action");

        cut.Find("button.card-menu-trigger").Click();
        var labels = cut.FindAll(".card-menu-items button")
            .Select(b => b.TextContent.Trim()).ToList();
        Assert.That(labels, Is.EqualTo(new[]
        {
            "Retry elsewhere", "Scan local files", "Export CSV", "Remove playlist",
        }), "the menu carries the rest, in the order the old header row used");
    }

    [Test]
    public void Header_MoreActions_EscapeClosesAndReturnsFocusToTheTrigger()
    {
        var cut = RenderHeader();
        var trigger = cut.Find("button.card-menu-trigger");
        trigger.Click();
        Assert.That(cut.FindAll(".card-menu-items button"), Is.Not.Empty);
        Assert.That(trigger.GetAttribute("aria-expanded"), Is.EqualTo("true"));

        cut.Find(".card-menu").KeyDown(new KeyboardEventArgs { Key = "Escape" });

        Assert.That(cut.FindAll(".card-menu-items"), Is.Empty, "Escape closes the menu");
        Assert.That(cut.Find("button.card-menu-trigger").GetAttribute("aria-expanded"), Is.EqualTo("false"));
        _ctx.JSInterop.VerifyFocusAsyncInvoke(1,
            "Escape returns focus to the More actions trigger");
    }

    [Test]
    public void Header_MoreActions_ArrowDownOpensTheMenuAndFocusesTheFirstItem()
    {
        var cut = RenderHeader();
        cut.Find("button.card-menu-trigger")
            .KeyDown(new KeyboardEventArgs { Key = "ArrowDown" });

        Assert.That(cut.FindAll(".card-menu-items button"), Is.Not.Empty,
            "ArrowDown on the trigger opens the menu for keyboard users");
        Assert.That(_ctx.JSInterop.Invocations["melody.focusMenuItem"].Count, Is.EqualTo(1),
            "focus moves into the menu instead of staying on the trigger");
    }

    [Test]
    public void Header_MoreActions_RemoveItemHandsFocusToTheDialog()
    {
        var deleted = false;
        var cut = RenderHeader(onDelete: () => deleted = true);
        cut.Find("button.card-menu-trigger").Click();
        cut.FindAll(".card-menu-items button")
            .Single(b => b.TextContent.Trim() == "Remove playlist").Click();

        Assert.That(deleted, Is.True, "the menu item fires the delete action");
        Assert.That(_ctx.JSInterop.Invocations["melody.rememberModalTrigger"].Count, Is.EqualTo(1),
            "the menu hands its trigger to the dialog close path");
        Assert.That(_ctx.JSInterop.Invocations.Identifiers,
            Does.Not.Contain("FocusAsync"),
            "the covered trigger does not steal focus from the dialog");
    }
}
