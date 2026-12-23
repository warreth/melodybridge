using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Services;

[TestFixture]
public class PlaylistSourcesServiceTests
{
    private string _root = null!;
    private string _dbPath = null!;
    private TestSqliteFactory _factory = null!;
    private SettingsStore _settings = null!;
    private StubSourceProvider _spotifyStub = null!;
    private StubSourceProvider _youtubeStub = null!;
    private PlaylistStore _store = null!;
    private PlaylistSourcesService _sources = null!;

    [SetUp]
    public async Task Setup()
    {
        _root = Path.Combine(Path.GetTempPath(), $"mb-multi-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "state.db");
        _factory = new TestSqliteFactory(_dbPath);
        await using (var db = await _factory.CreateDbContextAsync())
            await db.Database.EnsureCreatedAsync();

        _settings = new SettingsStore(_factory);
        await _settings.SetAsync("music_path", Path.Combine(_root, "music"));
        _spotifyStub = new StubSourceProvider("Spotify", Platform.Spotify, url => url.Contains("spotify.com"));
        _youtubeStub = new StubSourceProvider("YouTube", Platform.YouTubeMusic, url => url.Contains("youtube.com"));

        var manager = new DownloadManager(
            new EmptyRegistry(), NullLogger<DownloadManager>.Instance);
        var changes = new DataChangeTracker();
        var hardLinks = new HardLinkService();
        var archiveCopies = new ArchiveCopyService(
            _factory, _settings, NullLogger<ArchiveCopyService>.Instance, changes: changes);
        var linker = new TrackLinker(
            _factory, _settings, hardLinks, NullLogger<TrackLinker>.Instance, changes,
            archiveCopies: archiveCopies);

        _store = new PlaylistStore(
            _factory,
            new ISourceProvider[] { _spotifyStub, _youtubeStub },
            manager,
            NullLogger<PlaylistStore>.Instance,
            settings: _settings,
            hardLinks: hardLinks,
            linker: linker,
            changes: changes,
            archiveCopies: archiveCopies);

        _sources = new PlaylistSourcesService(
            _factory,
            _store,
            NullLogger<PlaylistSourcesService>.Instance,
            linker: linker,
            archiveCopies: archiveCopies,
            changes: changes);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public async Task AddSource_SeedsPrimarySource_AndDeduplicatesSharedTracks()
    {
        var spUrl = "https://open.spotify.com/playlist/run1";
        var ytUrl = "https://music.youtube.com/playlist?list=PL_RUN2";

        _spotifyStub.SetPlaylist(spUrl, "Spotify Running",
            MakeTrack("sp-1", "Shared Track", "Runner", isrc: "USRUN00001", ms: 200_000),
            MakeTrack("sp-2", "Spotify Only", "Artist A", isrc: "USRUN00002", ms: 180_000));

        var playlist = await _store.AddOrRefreshAsync(spUrl);

        _youtubeStub.SetPlaylist(ytUrl, "YouTube Running",
            MakeTrack("yt-1", "Shared Track", "Runner", isrc: "USRUN00001", ms: 201_000),
            MakeTrack("yt-2", "YouTube Only", "Artist B", isrc: "USRUN00003", ms: 210_000));

        var res = await _sources.AddSourceAsync(playlist.Id, ytUrl);
        var summaries = await _sources.GetSourcesAsync(playlist.Id);
        var badges = await _sources.GetTrackSourceBadgesAsync(playlist.Id);

        await using var db = await _factory.CreateDbContextAsync();
        var tracks = await db.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == playlist.Id)
            .ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(res.Added, Is.EqualTo(1));
            Assert.That(res.Merged, Is.EqualTo(1));
            Assert.That(tracks, Has.Count.EqualTo(3), "shared recording must deduplicate into 3 total tracks");
            Assert.That(summaries, Has.Count.EqualTo(2));
            Assert.That(summaries[0].ClaimedTracks, Is.EqualTo(2));
            Assert.That(summaries[0].ExclusiveTracks, Is.EqualTo(1));
            Assert.That(summaries[0].SharedTracks, Is.EqualTo(1));
            Assert.That(summaries[1].ClaimedTracks, Is.EqualTo(2));
            Assert.That(summaries[1].ExclusiveTracks, Is.EqualTo(1));
            Assert.That(summaries[1].SharedTracks, Is.EqualTo(1));

            var sharedRow = tracks.Single(t => t.Title == "Shared Track");
            Assert.That(badges[sharedRow.Id], Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task MirrorMode_DeletesExclusiveRemovedTracks_KeepsSharedAndPinnedTracks_AndPreservesDiskFiles()
    {
        var spUrl = "https://open.spotify.com/playlist/sp-mir";
        var ytUrl = "https://music.youtube.com/playlist?list=PL_MIR";
        _spotifyStub.SetPlaylist(spUrl, "Spotify Mix",
            MakeTrack("sp-shared", "Shared Song", "Band", isrc: "USMIR0001"),
            MakeTrack("sp-drop", "Dropped Song", "Solo", isrc: "USMIR0002"));
        _youtubeStub.SetPlaylist(ytUrl, "YouTube Mix",
            MakeTrack("yt-shared", "Shared Song", "Band", isrc: "USMIR0001"));

        var playlist = await _store.AddOrRefreshAsync(spUrl);
        await _sources.AddSourceAsync(playlist.Id, ytUrl);

        var droppedFile = Path.Combine(_root, "music", "Dropped Song.mp3");
        Directory.CreateDirectory(Path.GetDirectoryName(droppedFile)!);
        await File.WriteAllBytesAsync(droppedFile, TestAudio.MinimalMp3());

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var p = await db.Playlists.FirstAsync(x => x.Id == playlist.Id);
            p.SyncMode = "Mirror";
            var droppedRow = await db.Tracks.FirstAsync(t => t.PlaylistEntityId == playlist.Id && t.Title == "Dropped Song");
            droppedRow.DownloadStatus = "downloaded";
            droppedRow.CurrentPath = droppedFile;

            db.Tracks.Add(new TrackEntity
            {
                PlaylistEntityId = playlist.Id,
                MelodyId = "pinned-1",
                Title = "Pinned Local Track",
                Artist = "Local",
                PinnedLocal = true,
                Origin = TrackOrigins.Local,
                Position = 99,
            });
            await db.SaveChangesAsync();
        }

        // Spotify removes BOTH "Shared Song" and "Dropped Song"; YouTube still holds "Shared Song".
        _spotifyStub.SetPlaylist(spUrl, "Spotify Mix");

        await _sources.SyncAllSourcesAsync(playlist.Id);

        await using var check = await _factory.CreateDbContextAsync();
        var survivingTitles = await check.Tracks.AsNoTracking()
            .Where(t => t.PlaylistEntityId == playlist.Id)
            .Select(t => t.Title)
            .ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(survivingTitles, Does.Contain("Shared Song"), "shared track claimed by YouTube must survive");
            Assert.That(survivingTitles, Does.Contain("Pinned Local Track"), "pinned local track must survive");
            Assert.That(survivingTitles, Does.Not.Contain("Dropped Song"), "unclaimed exclusive track is removed");
            Assert.That(File.Exists(droppedFile), Is.True, "audio files on disk are never deleted by source Mirror sync");
        });
    }

    [Test]
    public async Task PartialFetch_InMirrorMode_DoesNotRemoveTracks()
    {
        var spUrl = "https://open.spotify.com/playlist/sp-partial";
        _spotifyStub.SetPlaylist(spUrl, "Partial",
            MakeTrack("p-1", "One", "A"),
            MakeTrack("p-2", "Two", "B"));

        var playlist = await _store.AddOrRefreshAsync(spUrl);
        await _sources.EnsurePrimarySourceSeededAsync(playlist.Id);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var p = await db.Playlists.FirstAsync(x => x.Id == playlist.Id);
            p.SyncMode = "Mirror";
            await db.SaveChangesAsync();
        }

        _spotifyStub.SetPlaylist(spUrl, "Partial",
            warning: "partial fetch: rate limited",
            declaredCount: 2,
            MakeTrack("p-1", "One", "A"));

        await _sources.SyncAllSourcesAsync(playlist.Id);

        await using var check = await _factory.CreateDbContextAsync();
        var count = await check.Tracks.CountAsync(t => t.PlaylistEntityId == playlist.Id);
        Assert.That(count, Is.EqualTo(2), "incomplete fetch must never drop tracks in Mirror mode");
    }

    [Test]
    public async Task RemoveSource_KeepAllDefaultVsRemoveExclusive_WorksAndCleansUpOnPlaylistDelete()
    {
        var spUrl = "https://open.spotify.com/playlist/sp-rm";
        var ytUrl = "https://music.youtube.com/playlist?list=PL_RM";
        _spotifyStub.SetPlaylist(spUrl, "Spotify List",
            MakeTrack("s1", "Shared", "Art", isrc: "USRM0001"),
            MakeTrack("s2", "Spotify Exclusive", "Art", isrc: "USRM0002"));
        _youtubeStub.SetPlaylist(ytUrl, "YouTube List",
            MakeTrack("y1", "Shared", "Art", isrc: "USRM0001"),
            MakeTrack("y2", "YouTube Exclusive", "Art", isrc: "USRM0003"));

        var playlist = await _store.AddOrRefreshAsync(spUrl);
        var addRes = await _sources.AddSourceAsync(playlist.Id, ytUrl);

        var preview = await _sources.PreviewRemoveSourceAsync(playlist.Id, addRes.SourceId);
        Assert.That(preview, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(preview!.ClaimedTracks, Is.EqualTo(2));
            Assert.That(preview.ExclusiveTracks, Is.EqualTo(1));
            Assert.That(preview.SharedTracks, Is.EqualTo(1));
        });

        // First: add a 3rd source, then remove it with keep-all (removeExclusiveTracks: false).
        var ytUrl2 = "https://music.youtube.com/playlist?list=PL_RM2";
        _youtubeStub.SetPlaylist(ytUrl2, "Extra YT",
            MakeTrack("y3", "Keep Me Track", "Art", isrc: "USRM0004"));
        var addRes2 = await _sources.AddSourceAsync(playlist.Id, ytUrl2);
        var keepResult = await _sources.RemoveSourceAsync(playlist.Id, addRes2.SourceId, removeExclusiveTracks: false);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var titlesAfterKeep = await db.Tracks
                .Where(t => t.PlaylistEntityId == playlist.Id)
                .Select(t => t.Title)
                .ToListAsync();
            Assert.That(keepResult.Removed, Is.True);
            Assert.That(keepResult.RemovedTracks, Is.Zero);
            Assert.That(titlesAfterKeep, Does.Contain("Keep Me Track"));
        }

        // Now remove YouTube List WITH removeExclusiveTracks: true.
        var dropResult = await _sources.RemoveSourceAsync(playlist.Id, addRes.SourceId, removeExclusiveTracks: true);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var titlesAfterDrop = await db.Tracks
                .Where(t => t.PlaylistEntityId == playlist.Id)
                .Select(t => t.Title)
                .ToListAsync();
            Assert.That(dropResult.RemovedTracks, Is.EqualTo(1));
            Assert.That(titlesAfterDrop, Does.Not.Contain("YouTube Exclusive"));
            Assert.That(titlesAfterDrop, Does.Contain("Shared"), "shared track stays when another source claims it");
        }

        // Deleting the playlist must leave zero orphaned PlaylistSources or PlaylistTrackSources rows.
        await _store.DeletePlannedAsync(playlist.Id, new PlaylistDeleteOptions(false, false));
        await using var check = await _factory.CreateDbContextAsync();
        Assert.Multiple(() =>
        {
            Assert.That(check.PlaylistSources.Any(s => s.PlaylistEntityId == playlist.Id), Is.False);
            Assert.That(check.PlaylistTrackSources.Count(), Is.Zero);
        });
    }

    [Test]
    public async Task ReimportPrimarySource_DoesNotDeleteSiblingSourceTracks()
    {
        var spUrl = "https://open.spotify.com/playlist/sp-reimport";
        var ytUrl = "https://music.youtube.com/playlist?list=PL_SIBLING";
        _spotifyStub.SetPlaylist(spUrl, "Main List",
            MakeTrack("s1", "Spotify Track", "Art", isrc: "USRE0001"));
        _youtubeStub.SetPlaylist(ytUrl, "Extra YT",
            MakeTrack("y1", "YouTube Exclusive", "Art", isrc: "USRE0002"));

        var playlist = await _store.AddOrRefreshAsync(spUrl);
        await _sources.AddSourceAsync(playlist.Id, ytUrl);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var p = await db.Playlists.FirstAsync(x => x.Id == playlist.Id);
            p.SyncMode = "Mirror";
            await db.SaveChangesAsync();
        }

        await _store.AddOrRefreshAsync(spUrl);

        await using var check = await _factory.CreateDbContextAsync();
        var titles = await check.Tracks
            .Where(t => t.PlaylistEntityId == playlist.Id)
            .Select(t => t.Title)
            .ToListAsync();
        Assert.That(titles, Is.EquivalentTo(new[] { "Spotify Track", "YouTube Exclusive" }));
    }

    [Test]
    public async Task AddSource_CanonicalDuplicate_IsRejected()
    {
        var spUrl = "https://open.spotify.com/playlist/sp-dup123";
        _spotifyStub.SetPlaylist(spUrl, "Dup List",
            MakeTrack("d1", "Track One", "Art"));
        var playlist = await _store.AddOrRefreshAsync(spUrl);

        var dupUrl = "https://open.spotify.com/playlist/sp-dup123/?si=sharetoken&utm_source=copy";
        Assert.ThrowsAsync<InvalidOperationException>(
            () => _sources.AddSourceAsync(playlist.Id, dupUrl));
    }

    [Test]
    public async Task SyncAllSources_PartialFetchWithoutWarning_MarksCompletedWithWarning()
    {
        var spUrl = "https://open.spotify.com/playlist/sp-silent-partial";
        _spotifyStub.SetPlaylist(spUrl, "Silent Partial",
            MakeTrack("p1", "One", "Art"),
            MakeTrack("p2", "Two", "Art"));
        var playlist = await _store.AddOrRefreshAsync(spUrl);
        await _sources.EnsurePrimarySourceSeededAsync(playlist.Id);

        _spotifyStub.SetPlaylist(spUrl, "Silent Partial",
            warning: null,
            declaredCount: 2,
            MakeTrack("p1", "One", "Art"));

        await _sources.SyncAllSourcesAsync(playlist.Id);

        await using var check = await _factory.CreateDbContextAsync();
        var row = await check.Playlists.FirstAsync(p => p.Id == playlist.Id);
        Assert.Multiple(() =>
        {
            Assert.That(row.LastSyncStatus, Is.EqualTo(SyncStatus.CompletedWithWarning));
            Assert.That(row.SyncWarning, Does.Contain("partial fetch"));
        });
    }

    [Test]
    public void CanonicalizeAndDisplayProvider_HandleAllProvidersAndTrackingParams()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                PlaylistSourcesService.CanonicalizeSourceUrl("https://open.spotify.com/playlist/abc123/?si=xyz&utm_source=copy"),
                Is.EqualTo("https://open.spotify.com/playlist/abc123"));
            Assert.That(PlaylistSourcesService.PlatformForProvider("tidal"), Is.EqualTo(Platform.Tidal));
            Assert.That(PlaylistSourcesService.PlatformForProvider("qobuz"), Is.EqualTo(Platform.Qobuz));
            Assert.That(PlaylistSourcesService.PlatformForProvider("deezer"), Is.EqualTo(Platform.Deezer));
            Assert.That(PlaylistSourcesService.PlatformForProvider("soundcloud"), Is.EqualTo(Platform.Soundcloud));
            Assert.That(PlaylistSourcesService.PlatformForProvider("listenbrainz"), Is.EqualTo(Platform.Unknown));
            Assert.That(PlaylistSourcesService.DisplayProvider("tidal"), Is.EqualTo("Tidal"));
            Assert.That(PlaylistSourcesService.DisplayProvider("qobuz"), Is.EqualTo("Qobuz"));
        });
    }

    private static Track MakeTrack(
        string id, string title, string artist, string? isrc = null, int ms = 180_000)
        => new()
        {
            Title = title,
            Artist = artist,
            Isrc = isrc,
            Duration = TimeSpan.FromMilliseconds(ms),
            SongID = new SongID(Platform.Spotify, id),
            PlatformSongID = new SongID(Platform.Spotify, id),
        };

    private sealed class StubSourceProvider(
        string name, Platform platform, Func<string, bool> matcher) : ISourceProvider
    {
        private readonly Dictionary<string, Playlist> _playlists = new(StringComparer.OrdinalIgnoreCase);
        public string Name => name;
        public Platform Platform => platform;
        public bool CanHandle(string sourceIdentifier) => matcher(sourceIdentifier);

        public void SetPlaylist(string url, string title, params Track[] tracks)
            => SetPlaylist(url, title, null, null, tracks);

        public void SetPlaylist(
            string url, string title, string? warning, int? declaredCount, params Track[] tracks)
        {
            _playlists[url] = new Playlist
            {
                Id = url,
                Name = title,
                SourceUrl = url,
                Warning = warning,
                TrackCount = declaredCount ?? tracks.Length,
                Tracks = tracks.ToList(),
            };
        }

        public Task<Playlist> GetPlaylistAsync(string sourceIdentifier)
            => Task.FromResult(_playlists.TryGetValue(sourceIdentifier, out var pl)
                ? pl
                : new Playlist { Id = sourceIdentifier, Name = "Missing", Tracks = new List<Track>() });
    }
}
