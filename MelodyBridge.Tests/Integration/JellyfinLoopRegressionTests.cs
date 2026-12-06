using System.Net;
using System.Text;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using MelodyBridge.Infrastructure.Playlists;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// Regression tests preventing Jellyfin scan loops: repeated no-op polls and
/// publish calls must not rewrite files or call Library/Refresh, bursts coalesce,
/// and JellyfinLibraryReader respects running scans and cooldowns.
/// </summary>
[TestFixture]
[Category("TwoWaySync")]
public class JellyfinLoopRegressionTests
{
    private DownloadsTestRig _rig = null!;

    [SetUp]
    public void Setup()
    {
        JellyfinLibraryReader.ResetScanCooldown();
        _rig = DownloadsTestRig.Create();
    }

    [TearDown]
    public async Task TearDown()
    {
        JellyfinLibraryReader.ResetScanCooldown();
        await _rig.DisposeAsync();
    }

    [Test]
    public async Task RepeatedNoOpPolls_TriggerZeroFileWritesZeroDownloadsAndZeroScans()
    {
        await _rig.Downloads.EnsureAsync();
        await _rig.AddPlaylistAsync("Liked Songs", sourceUrl: "spotify:liked", quality: "preset:lossless");

        var opus = _rig.AudioFile("loop-opus", "opus");
        _rig.Reader.Favorites.Add(new MediaServerLibraryTrack(
            "jf-loop-1", "Opus Song", "Artist", "Album", TimeSpan.FromSeconds(120),
            opus, null, null, true));
        // No search results so the auto-upgrade fails once and marks AutoUpgradeAttempted.

        await _rig.TwoWay.PollAsync();

        var mtimesAfterFirst = SnapshotManagedMtimes();
        var downloadsAfterFirst = _rig.DownloadManager.DownloadCalls;
        var scansAfterFirst = _rig.Reader.ScanCalls;

        // Even with a fresh timestamp check, two more identical polls do nothing.
        await Task.Delay(50);
        await _rig.TwoWay.PollAsync();
        await _rig.TwoWay.PollAsync();

        var mtimesAfterLater = SnapshotManagedMtimes();
        Assert.Multiple(() =>
        {
            Assert.That(_rig.Reader.ScanCalls, Is.EqualTo(scansAfterFirst),
                "repeated identical polls must not trigger extra Jellyfin scans");
            Assert.That(_rig.DownloadManager.DownloadCalls, Is.EqualTo(downloadsAfterFirst),
                "failed auto-upgrade attempts must not retry on subsequent polls");
            Assert.That(mtimesAfterLater, Is.EqualTo(mtimesAfterFirst),
                "no-op polls must not touch files inside managed folders");
        });
    }

    [Test]
    public async Task RepeatedNoOpPublishBatch_TriggersZeroScansAndZeroMtimeChanges_WhileBurstCoalesces()
    {
        await _rig.Downloads.EnsureAsync();
        var tracks = new List<TrackEntity>();
        for (var i = 1; i <= 3; i++)
        {
            var src = _rig.AudioFile($"burst-{i}", "flac");
            var dest = DownloadsTestRig.Place(
                src, Path.Combine(_rig.MusicPath, "Downloads"), $"Burst {i}.flac",
                $"isrc:USBURST000{i}", $"USBURST000{i}");
            var row = await _rig.AddTrackAsync(
                SystemPlaylists.DownloadsId, "Artist", $"Burst {i}", $"isrc:USBURST000{i}",
                dest, isrc: $"USBURST000{i}");
            tracks.Add(row);
        }

        _rig.Library.ScanDebounceOverride = TimeSpan.Zero;
        _rig.Library.BatchCoalesceDelayOverride = TimeSpan.FromMilliseconds(80);

        await _rig.Library.PublishBatchAsync(tracks.Select(t => t.Id).ToList());
        await _rig.Reader.WaitForScanAsync();

        var scansAfterBurst = _rig.Reader.ScanCalls;
        var mtimesBeforeRepeat = SnapshotManagedMtimes();
        Assert.That(scansAfterBurst, Is.EqualTo(1),
            "publishing a burst of tracks must coalesce into a single scan");

        // Second identical run changes zero links/files on disk -> zero scans and zero file writes.
        await Task.Delay(50);
        _rig.Library.BatchCoalesceDelayOverride = TimeSpan.Zero;
        await _rig.Library.PublishBatchAsync(tracks.Select(t => t.Id).ToList());
        foreach (var track in tracks)
            await _rig.Library.PublishTrackAsync(track.Id);
        await Task.Delay(120);

        var mtimesAfterRepeat = SnapshotManagedMtimes();
        Assert.Multiple(() =>
        {
            Assert.That(_rig.Reader.ScanCalls, Is.EqualTo(scansAfterBurst),
                "no-op publish calls must not trigger Jellyfin scans");
            Assert.That(mtimesAfterRepeat, Is.EqualTo(mtimesBeforeRepeat),
                "no-op publish calls must not touch hardlinked/copied files");
        });
    }

    [Test]
    public async Task JellyfinLibraryReader_SkipsScanWhenTaskRunning_AndRespectsCooldown()
    {
        var refreshPosts = 0;
        var taskState = "Running";
        var handler = new ScriptedHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path.EndsWith("/ScheduledTasks", StringComparison.OrdinalIgnoreCase))
            {
                var json = $"[{{\"Key\":\"RefreshLibrary\",\"State\":\"{taskState}\"}}]";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Post && path.EndsWith("/Library/Refresh", StringComparison.OrdinalIgnoreCase))
            {
                refreshPosts++;
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        using var http = new HttpClient(handler);
        var reader = new JellyfinLibraryReader(http, NullLogger<JellyfinLibraryReader>.Instance);
        var conn = new MediaServerConnection("http://jf.local", "key-1", "user-1");

        // Running RefreshLibrary task suppresses scan.
        await reader.TriggerScanAsync(conn);
        Assert.That(refreshPosts, Is.Zero, "must skip Refresh when Jellyfin already has a library scan running");

        // Idle task allows the first scan; immediate repeat is suppressed by cooldown.
        taskState = "Idle";
        JellyfinLibraryReader.ScanCooldown = TimeSpan.FromSeconds(60);
        await reader.TriggerScanAsync(conn);
        Assert.That(JellyfinLibraryReader.IsScanCooldownActive(conn), Is.True);
        await reader.TriggerScanAsync(conn);
        Assert.That(refreshPosts, Is.EqualTo(1), "cooldown must suppress back-to-back Library/Refresh calls");

        JellyfinLibraryReader.ResetScanCooldown();
        Assert.That(JellyfinLibraryReader.IsScanCooldownActive(conn), Is.False);

        // Bursts during a short cooldown coalesce into one deferred refresh right after expiry.
        JellyfinLibraryReader.ScanCooldown = TimeSpan.FromMilliseconds(150);
        refreshPosts = 0;
        await reader.TriggerScanAsync(conn);
        await reader.TriggerScanAsync(conn);
        await reader.TriggerScanAsync(conn);
        await reader.TriggerScanAsync(conn);
        Assert.That(refreshPosts, Is.EqualTo(1), "only the initial scan should fire immediately");

        await Task.Delay(300);
        Assert.That(refreshPosts, Is.EqualTo(2),
            "all skipped scans during cooldown must coalesce into exactly one deferred refresh");

        JellyfinLibraryReader.ResetScanCooldown();
    }

    [Test]
    public async Task M3uAndTagWriters_DoNotTouchMtimeWhenContentMatches()
    {
        var audio = _rig.AudioFile("idempotent-tags", "flac");
        TaglibHelper.WriteMelodyId(audio, "mel-same-1");
        TaglibHelper.WriteExternalIds(audio, "USSAME0001", "mbid-same-1");
        TaglibHelper.WriteTags(audio, title: "Same Title", artist: "Same Artist", album: "Same Album", track: 2, year: 2024);

        var past = DateTime.UtcNow.AddMinutes(-10);
        File.SetLastWriteTimeUtc(audio, past);
        var recordedAudioMtime = File.GetLastWriteTimeUtc(audio);

        TaglibHelper.WriteMelodyId(audio, "mel-same-1");
        TaglibHelper.WriteExternalIds(audio, "USSAME0001", "mbid-same-1");
        TaglibHelper.WriteTags(audio, title: "Same Title", artist: "Same Artist", album: "Same Album", track: 2, year: 2024);

        var m3uPath = Path.Combine(_rig.Root, "same.m3u8");
        var playlist = new MelodyBridge.Core.Playlist
        {
            Id = "pl-1",
            Name = "Same",
            Tracks =
            [
                new Track
                {
                    Title = "Same Title",
                    Artist = "Same Artist",
                    Duration = TimeSpan.FromSeconds(180),
                    CurrentTrackLocation = new FileLocation(audio)
                }
            ]
        };
        var options = new PlaylistOutputOptions(m3uPath, false, null);
        var generator = new M3uGenerator(NullLogger<M3uGenerator>.Instance);
        await generator.GenerateM3uAsync(playlist, Array.Empty<ScanLocation>(), options);
        File.SetLastWriteTimeUtc(m3uPath, past);
        var recordedM3uMtime = File.GetLastWriteTimeUtc(m3uPath);

        await generator.GenerateM3uAsync(playlist, Array.Empty<ScanLocation>(), options);

        Assert.Multiple(() =>
        {
            Assert.That(File.GetLastWriteTimeUtc(audio), Is.EqualTo(recordedAudioMtime),
                "TaglibHelper must not resave audio file when tags already match");
            Assert.That(File.GetLastWriteTimeUtc(m3uPath), Is.EqualTo(recordedM3uMtime),
                "M3uGenerator must not overwrite .m3u8 when bytes are identical");
        });
    }

    [Test]
    public async Task NoOpHourlyLikedSongsSync_TriggersZeroFavoritePushesZeroFileWritesAndZeroScans()
    {
        var spotify = new FakeLikedAccount("Spotify", "spotify:liked",
            new Track
            {
                SongID = new SongID(Platform.Spotify, "sp-loop-1"),
                PlatformSongID = new SongID(Platform.Spotify, "sp-loop-1"),
                Artist = "Loop Artist",
                Title = "Loop Song",
                Isrc = "USLOOP00001",
                Duration = TimeSpan.FromSeconds(180),
            });
        await using var rig = DownloadsTestRig.Create(spotify);
        await rig.Downloads.EnsureAsync();

        // Pre-seed a downloaded file in another playlist so Liked import links & reuses it.
        var src = rig.AudioFile("liked-existing", "flac");
        var dest = DownloadsTestRig.Place(
            src, Path.Combine(rig.MusicPath, "Other"), "Loop Song.flac",
            "isrc:USLOOP00001", "USLOOP00001");
        await rig.AddTrackAsync(SystemPlaylists.DownloadsId, "Loop Artist", "Loop Song", "isrc:USLOOP00001", dest, isrc: "USLOOP00001");

        rig.Library.ScanDebounceOverride = TimeSpan.Zero;
        rig.Library.BatchCoalesceDelayOverride = TimeSpan.Zero;

        var first = await rig.Songs.ImportLikedAsync("Spotify");
        await Task.Delay(50);
        Assert.That(first.Added, Is.EqualTo(1));
        Assert.That(first.FilesReused, Is.EqualTo(1));

        var favCallsAfterFirst = rig.FavoriteWriter.Calls;
        var scansAfterFirst = rig.Reader.ScanCalls;
        var mtimesAfterFirst = Directory.Exists(rig.ManagedPath)
            ? Directory.EnumerateFiles(rig.ManagedPath, "*", SearchOption.AllDirectories)
                .ToDictionary(p => p, File.GetLastWriteTimeUtc, StringComparer.Ordinal)
            : new Dictionary<string, DateTime>(StringComparer.Ordinal);
        Assert.That(favCallsAfterFirst, Is.EqualTo(1));

        // Repeat hourly sync with identical liked tracks (FilesReused == 1, Added == 0, newly linked == 0).
        await Task.Delay(50);
        var second = await rig.Songs.SyncSourceAsync(first.SourceId!);
        var third = await rig.Songs.SyncSourceAsync(first.SourceId!);
        await Task.Delay(80);

        var mtimesAfterLater = Directory.Exists(rig.ManagedPath)
            ? Directory.EnumerateFiles(rig.ManagedPath, "*", SearchOption.AllDirectories)
                .ToDictionary(p => p, File.GetLastWriteTimeUtc, StringComparer.Ordinal)
            : new Dictionary<string, DateTime>(StringComparer.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(second!.Added, Is.Zero);
            Assert.That(second.FilesReused, Is.EqualTo(1));
            Assert.That(second.ChangedTrackIds, Is.Empty);
            Assert.That(third!.ChangedTrackIds, Is.Empty);
            Assert.That(rig.FavoriteWriter.Calls, Is.EqualTo(favCallsAfterFirst),
                "no-op hourly LikedSongsService sync must perform zero favorite push/GET calls");
            Assert.That(rig.Reader.ScanCalls, Is.EqualTo(scansAfterFirst),
                "no-op hourly LikedSongsService sync must trigger zero Jellyfin scans");
            Assert.That(mtimesAfterLater, Is.EqualTo(mtimesAfterFirst),
                "no-op hourly LikedSongsService sync must touch zero files");
        });
    }

    private Dictionary<string, DateTime> SnapshotManagedMtimes()
    {
        if (!Directory.Exists(_rig.ManagedPath)) return new();
        return Directory.EnumerateFiles(_rig.ManagedPath, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToDictionary(p => p, File.GetLastWriteTimeUtc, StringComparer.Ordinal);
    }

    private sealed class ScriptedHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
