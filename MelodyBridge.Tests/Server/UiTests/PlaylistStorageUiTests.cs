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
/// The storage editor on the playlist page and in the import dialog,
/// against real SQLite settings and real folders.
/// </summary>
[TestFixture]
[Category("UI")]
public class PlaylistStorageUiTests
{
    private Bunit.BunitContext _ctx = null!;
    private string _root = null!;
    private string _music = null!;
    private string _archive = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;

    [SetUp]
    public void Setup()
    {
        _ctx = new Bunit.BunitContext();
        _ctx.Services.AddPluginAuthMonitor();
        _ctx.Services.AddSingleton<IDownloaderRegistry>(new EmptyRegistry());
        _root = Path.Combine(Path.GetTempPath(), $"mb-storage-ui-{Guid.NewGuid():N}");
        _music = Path.Combine(_root, "music");
        _archive = Path.Combine(_root, "archive");
        Directory.CreateDirectory(_music);
        Directory.CreateDirectory(_archive);
        _dbPath = Path.Combine(_root, "library.db");
        _factory = new TestSqliteFactory(_dbPath);
        using (var db = _factory.CreateDbContext())
            db.Database.EnsureCreated();
        var settings = new SettingsStore(_factory);
        settings.SetAsync("music_path", _music).GetAwaiter().GetResult();
        settings.SetAsync("playlist_folders", "true").GetAwaiter().GetResult();
        settings.SetAsync("archive_path", _archive).GetAwaiter().GetResult();
        settings.SetAsync("archive_format", "opus").GetAwaiter().GetResult();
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
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { /* best effort */ }
        }
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private void SeedPlaylist(
        string? target, string quality = "mp3", string? archiveSelection = "[]",
        bool usePlaylistSubfolder = true, bool publishToMediaServer = true)
    {
        using var db = _factory.CreateDbContext();
        db.Playlists.Add(new PlaylistEntity
        {
            Id = "pl-storage",
            Name = "Late Night Drive",
            SourceUrl = "https://example.com/storage",
            SourcePlatform = Platform.Spotify,
            TargetDirectory = target,
            PreferredFormat = quality,
            ArchiveProfileIds = archiveSelection,
            ArchiveEnabled = archiveSelection != "[]",
            UsePlaylistSubfolder = usePlaylistSubfolder,
            PublishToMediaServer = publishToMediaServer,
        });
        db.SaveChanges();
    }

    private IRenderedComponent<PlaylistDetails> RenderDetails()
    {
        var cut = _ctx.Render<PlaylistDetails>(p => p.Add(p => p.PlaylistId, "pl-storage"));
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Destination")), TimeSpan.FromSeconds(3));
        return cut;
    }

    [Test]
    public void StorageEditor_TogglingSubfolderOff_EmitsCleanRootAndUpdatesPreview()
    {
        var values = new List<string?>();
        var subflags = new List<bool>();
        var sub = true;
        var cut = _ctx.Render<MelodyBridge.Server.Components.Shared.PlaylistStorageEditor>(p => p
            .Add(editor => editor.Value, _music)
            .Add(editor => editor.ValueChanged, value => values.Add(value))
            .Add(editor => editor.UsePlaylistSubfolder, sub)
            .Add(editor => editor.UsePlaylistSubfolderChanged, next => subflags.Add(next))
            .Add(editor => editor.AllowSubfolderToggle, true)
            .Add(editor => editor.PlaylistName, "Late Night Drive")
            .Add(editor => editor.MusicPath, _music)
            .Add(editor => editor.ArchiveRoot, _archive)
            .Add(editor => editor.ArchiveRoots, new[]
            {
                new MelodyBridge.Server.Components.Shared.PlaylistArchiveRoot(
                    _archive, "opus", Managed: false, Id: "__default__", Name: "Default archive"),
            }));

        cut.Find(".storage-subfolder-toggle input[type='checkbox']").Change(false);

        Assert.Multiple(() =>
        {
            Assert.That(subflags.Last(), Is.False);
            Assert.That(values.Last(), Is.EqualTo(_music));
            Assert.That(cut.Find(".storage-preview").TextContent.Trim(),
                Is.EqualTo($"Saves files directly in {_music}"));
        });
    }

    [Test]
    public void Details_ShowsUnifiedDestinations_SubfolderPreview_AndPublishToggle()
    {
        SeedPlaylist(_music);
        var cut = RenderDetails();

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Main music library"));
            Assert.That(cut.Markup, Does.Contain("Default archive"));
            Assert.That(cut.Markup, Does.Contain("Custom folder"));
            Assert.That(cut.Markup, Does.Contain("Create a folder named after this playlist"));
            Assert.That(cut.Markup, Does.Contain("Publish this playlist to connected media servers"));
            Assert.That(cut.Markup, Does.Contain("Saves files to"));
            Assert.That(cut.Markup, Does.Contain(Path.Combine(_music, "Late Night Drive")));
        });
    }

    [Test]
    public void Details_CustomFolder_TracksSubfolderToggle_InDatabase()
    {
        SeedPlaylist(_music);
        var cut = RenderDetails();
        var other = Path.Combine(_root, "other");

        var custom = cut.FindAll(".storage-mode")
            .Single(mode => mode.TextContent.Contains("Custom folder"));
        custom.QuerySelector("input")!.Change(true);
        cut.Find(".storage-path input").Input(other);
        Thread.Sleep(700);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Find(".storage-preview").TextContent.Trim(),
                Is.EqualTo($"Saves files to {Path.Combine(other, "Late Night Drive")}"));
            using var db = _factory.CreateDbContext();
            var pl = db.Playlists.Single();
            Assert.That(pl.TargetDirectory, Is.EqualTo(other));
            Assert.That(pl.UsePlaylistSubfolder, Is.True);
        }, TimeSpan.FromSeconds(3));

        cut.Find(".storage-subfolder-toggle input[type='checkbox']").Change(false);
        Thread.Sleep(700);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Find(".storage-preview").TextContent.Trim(),
                Is.EqualTo($"Saves files directly in {other}"));
            using var db = _factory.CreateDbContext();
            var pl = db.Playlists.Single();
            Assert.That(pl.TargetDirectory, Is.EqualTo(other));
            Assert.That(pl.UsePlaylistSubfolder, Is.False);
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Details_ArchiveDestination_DisablesSelfCopy_JoinsScanLocations_AndWarnsOnFormat()
    {
        SeedPlaylist(_music);
        var cut = RenderDetails();

        var archiveMode = cut.FindAll(".storage-mode")
            .Single(mode => mode.TextContent.Contains("Default archive"));
        var archiveInput = archiveMode.QuerySelector("input")!;
        Assert.That(archiveInput.HasAttribute("disabled"), Is.False);
        archiveInput.Change(true);
        Thread.Sleep(700);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain(
                "This playlist downloads MP3 into an archive folder set to Opus."));
            Assert.That(cut.Markup, Does.Contain("Primary destination above; skipped as a duplicate copy."));
            using var db = _factory.CreateDbContext();
            var playlist = db.Playlists.Single();
            Assert.That(playlist.TargetDirectory!.TrimEnd('/', '\\'), Is.EqualTo(_archive));
            Assert.That(playlist.UsePlaylistSubfolder, Is.True);
            Assert.That(db.ScanLocations.Any(location => location.Path == _archive), Is.True,
                "archive-primary playlists register in scan locations so local scans find their files");
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Details_FileInsteadOfFolder_ShowsTheValidationError()
    {
        var file = Path.Combine(_root, "not-a-folder");
        File.WriteAllText(file, "x");
        SeedPlaylist(_music, usePlaylistSubfolder: false);
        var cut = RenderDetails();

        var custom = cut.FindAll(".storage-mode")
            .Single(mode => mode.TextContent.Contains("Custom folder"));
        custom.QuerySelector("input")!.Change(true);
        cut.Find(".storage-path input").Input(file);
        Thread.Sleep(700);
        cut.Render();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("This path is a file, not a folder.")),
            TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Details_LegacyArchiveSelection_IsShownExplicitly_AndNotWrittenOnLoad()
    {
        SeedPlaylist(_music + "/{playlist}", archiveSelection: null);
        var cut = RenderDetails();

        Assert.That(cut.Markup, Does.Contain(
            "This playlist still uses the old archive default"));
        using var db = _factory.CreateDbContext();
        Assert.Multiple(() =>
        {
            Assert.That(db.Playlists.Single().ArchiveProfileIds, Is.Null,
                "opening the page does not rewrite the legacy row");
            Assert.That(db.Playlists.Single().ArchiveEnabled, Is.True);
        });
    }

    [Test]
    public void Import_StartsWithNoDestinationChecked_AndExplainsNewPlaylistsOnly()
    {
        using (var db = _factory.CreateDbContext())
        {
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "profile-1", Name = "Portable Opus",
                RootPath = Path.Combine(_archive, "opus"), Format = "opus:160",
            });
            db.ArchiveProfiles.Add(new ArchiveProfileEntity
            {
                Id = "managed", Name = "Jellyfin Music",
                RootPath = Path.Combine(_root, "jellyfin"), Format = "auto",
                ManagedBy = "jellyfin:1", AlwaysInclude = true,
            });
            db.SaveChanges();
        }

        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Import").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("For liked songs")), TimeSpan.FromSeconds(3));
        cut.FindAll(".import-dest-option")
            .Single(opt => opt.TextContent.Contains("New playlist"))
            .QuerySelector("input")!.Change(true);

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("These choices apply to new playlists only."));
            Assert.That(cut.Markup, Does.Contain("Imported Playlist Name"));
            Assert.That(cut.Markup, Does.Contain("None selected."));
            Assert.That(cut.Markup, Does.Contain("Portable Opus"));
            Assert.That(cut.Markup, Does.Not.Contain("Jellyfin Music"),
                "the managed library is automatic, never a checkbox");
            var boxes = cut.FindAll(".import-archive input[type='checkbox']");
            Assert.That(boxes, Has.Count.EqualTo(1));
            Assert.That(boxes[0].HasAttribute("checked"), Is.False);
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void AddForm_UsesUnifiedDestinationsAndSubfolderToggle()
    {
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(button => button.TextContent.Trim() == "Add playlist").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Destination"));
            Assert.That(cut.Markup, Does.Contain("Main music library"));
            Assert.That(cut.Markup, Does.Contain("Default archive"));
            Assert.That(cut.Markup, Does.Contain("Create a folder named after this playlist"));
            Assert.That(cut.Markup, Does.Contain(Path.Combine(_music, "New Playlist")));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void StorageEditor_TogglingSubfolder_DoesNotUseDoubleSlashOrTokenHacks()
    {
        var values = new List<string?>();
        var subflags = new List<bool>();
        var cut = _ctx.Render<MelodyBridge.Server.Components.Shared.PlaylistStorageEditor>(p => p
            .Add(editor => editor.Value, _music)
            .Add(editor => editor.ValueChanged, value => values.Add(value))
            .Add(editor => editor.UsePlaylistSubfolder, true)
            .Add(editor => editor.UsePlaylistSubfolderChanged, next => subflags.Add(next))
            .Add(editor => editor.PlaylistName, "Mix")
            .Add(editor => editor.MusicPath, _music)
            .Add(editor => editor.ArchiveRoot, _archive));

        var custom = cut.FindAll(".storage-mode")
            .Single(mode => mode.TextContent.Contains("Custom folder"));
        custom.QuerySelector("input")!.Change(true);

        Assert.That(values.Last(), Is.EqualTo(_music));
        Assert.That(cut.Find(".storage-path input").GetAttribute("value"), Is.EqualTo(_music));
    }

    [Test]
    public void StorageEditor_PreservesTheFilesystemRoot_WithoutToken()
    {
        var values = new List<string?>();
        var cut = _ctx.Render<MelodyBridge.Server.Components.Shared.PlaylistStorageEditor>(p => p
            .Add(editor => editor.Value, "/")
            .Add(editor => editor.ValueChanged, value => values.Add(value))
            .Add(editor => editor.UsePlaylistSubfolder, false)
            .Add(editor => editor.PlaylistName, "Mix")
            .Add(editor => editor.MusicPath, "/")
            .Add(editor => editor.ArchiveRoot, _archive));

        Assert.That(cut.Find(".storage-preview").TextContent.Trim(),
            Is.EqualTo("Saves files directly in /"));
        Assert.That(PlaylistStore.EffectivePlaylistFolderWithSubfolder(
                "/", "/", "Mix", usePlaylistSubfolder: false),
            Is.EqualTo("/"));
    }

    [Test]
    public void Details_FlatSubfolderFlag_SurvivesLoadAndAnUnrelatedSave()
    {
        SeedPlaylist(_music, usePlaylistSubfolder: false);
        var cut = RenderDetails();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Find(".storage-preview").TextContent.Trim(),
                Is.EqualTo($"Saves files directly in {_music}"));
        }, TimeSpan.FromSeconds(3));

        cut.Find(".playlist-settings-column .form-grid input").Input("Renamed");
        Thread.Sleep(700);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            using var db = _factory.CreateDbContext();
            var playlist = db.Playlists.Single();
            Assert.That(playlist.TargetDirectory, Is.EqualTo(_music));
            Assert.That(playlist.UsePlaylistSubfolder, Is.False);
            Assert.That(playlist.Name, Is.EqualTo("Renamed"));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void Details_RenameThatChangesSubfolderDestination_IsValidated()
    {
        var custom = Path.Combine(_root, "custom");
        Directory.CreateDirectory(custom);
        var blocked = Path.Combine(custom, "Blocked");
        File.WriteAllText(blocked, "x");
        SeedPlaylist(custom, usePlaylistSubfolder: true);
        var cut = RenderDetails();

        cut.Find(".playlist-settings-column .form-grid input").Input("Blocked");
        Thread.Sleep(700);
        cut.Render();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("This path is a file, not a folder."));
            using var db = _factory.CreateDbContext();
            var playlist = db.Playlists.Single();
            Assert.That(playlist.Name, Is.EqualTo("Late Night Drive"),
                "the rejected rename is rolled back");
            Assert.That(playlist.TargetDirectory, Is.EqualTo(custom));
        }, TimeSpan.FromSeconds(3));
    }

    [Test]
    public void AddForm_ShowsTheArchiveFormatWarning()
    {
        new SettingsStore(_factory).SetAsync("default_quality", "mp3")
            .GetAwaiter().GetResult();
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(button =>
            button.TextContent.Contains("Add playlist")).Click();

        var archiveMode = cut.FindAll(".storage-mode")
            .Single(mode => mode.TextContent.Contains("Default archive"));
        archiveMode.QuerySelector("input")!.Change(true);

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain(
                "This playlist downloads MP3 into an archive folder set to Opus.")),
            TimeSpan.FromSeconds(3));
    }

    private string SeedPlaylistWithDownloadedFile()
    {
        var oldSub = Path.Combine(_music, "Late Night Drive");
        Directory.CreateDirectory(oldSub);
        var existingFile = Path.Combine(oldSub, "song.mp3");
        File.WriteAllText(existingFile, "song-data");

        using (var db = _factory.CreateDbContext())
        {
            db.Playlists.Add(new PlaylistEntity
            {
                Id = "pl-storage",
                Name = "Late Night Drive",
                SourceUrl = "https://example.com/storage",
                SourcePlatform = Platform.Spotify,
                TargetDirectory = _music,
                PreferredFormat = "mp3",
                UsePlaylistSubfolder = true,
                PublishToMediaServer = true,
                Tracks = new List<TrackEntity>
                {
                    new()
                    {
                        MelodyId = "m1", Title = "Song", Artist = "A", Position = 0,
                        DownloadStatus = "downloaded", CurrentPath = existingFile,
                    },
                },
            });
            db.SaveChanges();
        }
        return existingFile;
    }

    private IRenderedComponent<PlaylistDetails> OpenFolderChangePrompt(string destRoot)
    {
        var cut = RenderDetails();
        Directory.CreateDirectory(destRoot);
        var custom = cut.FindAll(".storage-mode")
            .Single(mode => mode.TextContent.Contains("Custom folder"));
        custom.QuerySelector("input")!.Change(true);
        cut.Find(".storage-path input").Input(destRoot);
        cut.WaitForState(() => cut.Markup.Contains("Move existing files?"), TimeSpan.FromSeconds(4));
        return cut;
    }

    private static AngleSharp.Dom.IElement PromptButton(
        IRenderedComponent<PlaylistDetails> cut, string label)
        => cut.FindAll("button").Single(b => b.TextContent.Trim() == label);

    [Test]
    public void Details_MovingFolderWithExistingFile_PromptsMoveOrLeave_AndMovesOnConfirm()
    {
        var existingFile = SeedPlaylistWithDownloadedFile();
        var destRoot = Path.Combine(_root, "moved");
        var cut = OpenFolderChangePrompt(destRoot);

        // The prompt renders after the save that opened it clears its
        // in-flight flag. Rendering it with the flag still set leaves all
        // three buttons disabled forever, because no later render runs.
        foreach (var label in new[] { "Cancel", "Leave files behind", "Move files" })
        {
            Assert.That(PromptButton(cut, label).HasAttribute("disabled"), Is.False,
                $"{label} must be clickable on the folder prompt");
        }

        PromptButton(cut, "Move files").Click();

        var expectedNew = Path.Combine(destRoot, "Late Night Drive", "song.mp3");
        cut.WaitForState(() => File.Exists(expectedNew) && !File.Exists(existingFile), TimeSpan.FromSeconds(4));
        cut.WaitForState(() => !cut.Markup.Contains("Move existing files?"), TimeSpan.FromSeconds(4));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(expectedNew), Is.True, "confirmed Move moved file on disk");
            Assert.That(File.Exists(existingFile), Is.False, "old file relocated");
            using var db = _factory.CreateDbContext();
            Assert.That(db.Tracks.Single().CurrentPath, Is.EqualTo(expectedNew));
            Assert.That(db.Playlists.Single().TargetDirectory, Is.EqualTo(destRoot));
        });
    }

    [Test]
    public void Details_FolderChangeCancel_ClosesPromptAndKeepsStoredFolder()
    {
        var existingFile = SeedPlaylistWithDownloadedFile();
        var destRoot = Path.Combine(_root, "moved");
        var cut = OpenFolderChangePrompt(destRoot);

        PromptButton(cut, "Cancel").Click();

        cut.WaitForState(() => !cut.Markup.Contains("Move existing files?"), TimeSpan.FromSeconds(4));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(existingFile), Is.True, "Cancel keeps the file in the old folder");
            using var db = _factory.CreateDbContext();
            Assert.That(db.Playlists.Single().TargetDirectory, Is.EqualTo(_music),
                "Cancel writes no folder change");
            Assert.That(db.Tracks.Single().CurrentPath, Is.EqualTo(existingFile));
        });
    }

    [Test]
    public void Details_FolderChangeLeaveBehind_SavesFolderAndKeepsFiles()
    {
        var existingFile = SeedPlaylistWithDownloadedFile();
        var destRoot = Path.Combine(_root, "moved");
        var cut = OpenFolderChangePrompt(destRoot);

        PromptButton(cut, "Leave files behind").Click();

        cut.WaitForState(() => !cut.Markup.Contains("Move existing files?"), TimeSpan.FromSeconds(4));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(existingFile), Is.True, "Leave behind keeps the file in the old folder");
            using var db = _factory.CreateDbContext();
            Assert.That(db.Playlists.Single().TargetDirectory, Is.EqualTo(destRoot),
                "Leave behind still saves the new folder");
            Assert.That(db.Tracks.Single().CurrentPath, Is.EqualTo(existingFile),
                "Leave behind does not rewrite track paths");
        });
    }

    [Test]
    public void Details_AfterConfirmedMove_NavigatingToPlaylists_Loads()
    {
        var existingFile = SeedPlaylistWithDownloadedFile();
        var destRoot = Path.Combine(_root, "moved");
        var cut = OpenFolderChangePrompt(destRoot);

        PromptButton(cut, "Move files").Click();
        var expectedNew = Path.Combine(destRoot, "Late Night Drive", "song.mp3");
        cut.WaitForState(() => File.Exists(expectedNew) && !File.Exists(existingFile), TimeSpan.FromSeconds(4));

        // Navigating away disposes this page. The playlists page must then
        // load on the moved state instead of losing the circuit.
        cut.Dispose();
        var list = _ctx.Render<Playlists>();
        list.WaitForAssertion(() =>
            Assert.That(list.Markup, Does.Contain("Late Night Drive")), TimeSpan.FromSeconds(4));
    }

    [Test]
    public async Task Details_DisposingWhileDebouncedSavePending_DoesNotThrow()
    {
        SeedPlaylist(_music);
        var cut = RenderDetails();
        var destRoot = Path.Combine(_root, "moved");
        Directory.CreateDirectory(destRoot);

        var custom = cut.FindAll(".storage-mode")
            .Single(mode => mode.TextContent.Contains("Custom folder"));
        custom.QuerySelector("input")!.Change(true);
        cut.Find(".storage-path input").Input(destRoot);

        // Navigating away inside the debounce window disposes the page
        // while its save timer is still pending.
        cut.Instance.Dispose();
        await Task.Delay(1200);

        var unhandled = _ctx.Renderer.UnhandledException;
        var first = await Task.WhenAny(unhandled, Task.Delay(500));
        Assert.That(first, Is.Not.SameAs(unhandled),
            unhandled.IsCompleted
                ? $"disposing during the debounced save threw: {unhandled.Result}"
                : "disposing during the debounced save must not throw");
    }

    [Test]
    public void ImportDialog_ShowsTheArchiveFormatWarning()
    {
        new SettingsStore(_factory).SetAsync("default_quality", "mp3")
            .GetAwaiter().GetResult();
        var cut = _ctx.Render<Playlists>();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("Add playlist")), TimeSpan.FromSeconds(3));
        cut.FindAll("button").Single(button =>
            button.TextContent.Trim() == "Import").Click();
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("For liked songs")), TimeSpan.FromSeconds(3));
        cut.FindAll(".import-dest-option")
            .Single(opt => opt.TextContent.Contains("New playlist"))
            .QuerySelector("input")!.Change(true);

        var archiveMode = cut.FindAll(".storage-mode")
            .Single(mode => mode.TextContent.Contains("Default archive"));
        archiveMode.QuerySelector("input")!.Change(true);

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain(
                "This playlist downloads MP3 into an archive folder set to Opus.")),
            TimeSpan.FromSeconds(3));
    }

    private sealed class EmptyRegistry : MelodyBridge.Core.IDownloaderRegistry
    {
        public IReadOnlyList<MelodyBridge.Core.IDownloader> GetAll() => Array.Empty<MelodyBridge.Core.IDownloader>();
        public MelodyBridge.Core.IDownloader? Get(string id) => null;
        public IReadOnlyList<MelodyBridge.Core.IDownloader> GetEnabled() => Array.Empty<MelodyBridge.Core.IDownloader>();
        public Task SetEnabledAsync(string id, bool enabled) => Task.CompletedTask;
        public bool IsEnabled(string id) => false;
        public Task<int> GetPriorityAsync(string id, CancellationToken ct = default) => Task.FromResult(0);
        public Task SetPriorityAsync(string id, int priority, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetOrderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GetConfigAsync(string id, string key, CancellationToken ct = default) => Task.FromResult("");
        public Task SetConfigAsync(string id, string key, string? value, CancellationToken ct = default) => Task.CompletedTask;
    }
}
