using MelodyBridge.Core;
using MelodyBridge.Application.Services;
using MelodyBridge.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.ApplicationServices;

/// <summary>
/// Quality-cap behavior of the waterfall, with the real DownloadManager
/// and a real registry stub: search hits above the requested cap are
/// skipped, the next plugin wins, and a file that measures above the
/// cap after download is rejected and deleted.
/// </summary>
[TestFixture]
public class DownloadManagerQualityTests
{
    /// <summary>Downloads a real file from disk so the post-download measurement works.</summary>
    private sealed class FileDownloader : IDownloader
    {
        private readonly DownloaderSearchHit? _hit;
        private readonly string? _file;
        public string LastArgs { get; private set; } = "";

        public FileDownloader(string id, string name, DownloaderSearchHit? hit, string? file = null,
            AudioFormat format = AudioFormat.Mp3)
        {
            Id = id; Name = name; _hit = hit; _file = file;
            Capabilities = PluginCapabilities.Lossy(format);
        }
        public string Id { get; }
        public string Name { get; }
        public string Description => string.Empty;
        // Honest manifest: this stub only ever writes the declared container.
        public PluginCapabilities Capabilities { get; }
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<DownloaderSearchHit?> SearchAsync(TrackQuery query, CancellationToken ct = default)
            => Task.FromResult(_hit);
        public Task<DownloaderDownloadResult> DownloadAsync(string sourceUrl, string outputDirectory, string? melodyId, DownloadQuality? quality = null, CancellationToken ct = default)
        {
            LastArgs = quality?.YtDlpAudioQuality ?? "any";
            if (_file is null) return Task.FromResult(new DownloaderDownloadResult(false, null, "stub"));
            var path = Path.Combine(outputDirectory, $"{Id}-{Path.GetFileName(_file)}");
            File.Copy(_file, path, overwrite: true);
            return Task.FromResult(new DownloaderDownloadResult(true, path, null));
        }
    }

    private string _dir = null!;

    [SetUp]
    public void Setup() => _dir = Path.Combine(Path.GetTempPath(), $"mb-quality-{Guid.NewGuid():N}");

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_dir))
            try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    /// <summary>A real MP3 produced with ffmpeg: 128 kbps CBR, 2 seconds of silence.</summary>
    private string MakeRealMp3(int kbps)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, $"src-{kbps}.mp3");
        var ffmpeg = MelodyBridge.Infrastructure.Audio.SpectrumAnalyzer.FindFfprobe() is { } probe
            ? Path.Combine(Path.GetDirectoryName(probe)!, "ffmpeg")
            : "ffmpeg";
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = $"-hide_banner -loglevel error -f lavfi -i anullsrc=r=44100:cl=stereo -t 2 -c:a libmp3lame -b:a {kbps}k \"{path}\"",
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        proc.StandardError.ReadToEnd();
        proc.WaitForExit(10000);
        return path;
    }

    /// <summary>
    /// A real Ogg Opus file produced with ffmpeg. A sine at a fixed CBR
    /// rate mirrors the YouTube source: the container puts it a fraction
    /// under the nominal rate (126 kbps becomes about 127.6 measured).
    /// </summary>
    private string MakeRealOpus(int kbps)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, $"src-{kbps}.opus");
        var ffmpeg = MelodyBridge.Infrastructure.Audio.SpectrumAnalyzer.FindFfprobe() is { } probe
            ? Path.Combine(Path.GetDirectoryName(probe)!, "ffmpeg")
            : "ffmpeg";
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffmpeg,
            Arguments = $"-hide_banner -loglevel error -f lavfi -i sine=frequency=440:duration=5 -c:a libopus -b:a {kbps}k -vbr off \"{path}\"",
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10000);
        Assert.That(proc.ExitCode, Is.EqualTo(0), $"ffmpeg failed to make the Opus fixture: {stderr}");
        return path;
    }

    [Test]
    public async Task HitAboveCap_IsSkipped_NextPluginWins()
    {
        var fatHit = new DownloaderSearchHit("Fat Rip", "Artist", "https://fat.example/1", TimeSpan.FromSeconds(200), BitrateKbps: 320);
        var fitHit = new DownloaderSearchHit("Fit Rip", "Artist", "https://fit.example/1", TimeSpan.FromSeconds(200), BitrateKbps: 192);
        var fitFile = MakeRealMp3(192);

        var manager = new DownloadManager(
            new ListDownloaderRegistry(
                new FileDownloader("fat", "Fat Plugin", fatHit),
                new FileDownloader("fit", "Fit Plugin", fitHit, file: fitFile)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Mp3, MinKbps: null, MaxKbps: 256)), _dir, "mel-1");

        Assert.That(path, Does.StartWith(Path.Combine(_dir, "fit")),
            "the 320 kbps hit is above the 256 cap: the 192 kbps plugin must win");
    }

    [Test]
    public async Task HitWithUnknownBitrate_IsAllowed()
    {
        // Search hits without bitrate info (YouTube flat entries) stay usable.
        var unknown = new DownloaderSearchHit("Mystery Rip", "Artist", "https://unknown.example/1", null);
        var manager = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("u", "Unknown Plugin", unknown)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Mp3, MinKbps: null, MaxKbps: 128)), _dir, "mel-2");

        Assert.That(path, Is.Null, "no file was produced by the stub, so no path is returned");
    }

    [Test]
    public async Task DownloadedFileAboveCap_IsRejectedAndDeleted()
    {
        // Real 320 kbps file, requested cap 128: the post-download
        // measurement must reject and delete it.
        var fat = MakeRealMp3(320);
        var hit = new DownloaderSearchHit("Fat", "Artist", "https://fat.example/1", null, BitrateKbps: null);
        var manager = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("d", "D Plugin", hit, file: fat)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Mp3, MinKbps: null, MaxKbps: 128)), _dir, "mel-3");

        Assert.That(path, Is.Null, "a measured 320 kbps file must not survive a 128 kbps cap");
        var copies = Directory.EnumerateFiles(_dir, "d-*.mp3").ToList();
        Assert.That(copies, Is.Empty, "the rejected file must be deleted");
    }

    [Test]
    public async Task DownloadedFileWithinCap_IsKept()
    {
        // Real 128 kbps file, requested cap 320: accepted.
        var fit = MakeRealMp3(128);
        var hit = new DownloaderSearchHit("Fit", "Artist", "https://fit.example/1", null);
        var manager = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("d", "D Plugin", hit, file: fit)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Mp3, MinKbps: null, MaxKbps: 320)), _dir, "mel-4");

        Assert.That(path, Is.Not.Null, "a measured 128 kbps file is within a 320 kbps cap");
        Assert.That(path, Does.StartWith(Path.Combine(_dir, "d-")));
        Assert.That(File.Exists(path), Is.True);
    }

    [Test]
    public async Task FormatRequest_RejectsAContainerThePluginOnlyClaims()
    {
        // Lucida claims lossless capability but ignores the quality
        // parameter; a lossless request must not accept its MP3 silently,
        // or the documented lossy fallback never runs.
        var mp3 = MakeRealMp3(320);
        var hit = new DownloaderSearchHit("Lossy In Disguise", "Artist", "https://lie.example/1", null);
        var manager = new DownloadManager(
            new ListDownloaderRegistry(new FormatLyingDownloader(mp3, hit)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(
            new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Flac)), _dir, "mel-format");

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.Null, "an mp3 for a flac request is not a lossless file");
            Assert.That(manager.LastFailure("mel-format"), Does.Contain("format"),
                "the failure names the real reason");
            Assert.That(Directory.EnumerateFiles(_dir, "lie-*").ToList(), Is.Empty,
                "the rejected file is deleted");
        });
    }

    /// <summary>Claims lossless capability but serves whatever file it was given.</summary>
    private sealed class FormatLyingDownloader(string file, DownloaderSearchHit hit) : IDownloader
    {
        public string Id => "lie";
        public string Name => "Lossy In Disguise";
        public string Description => "";
        public PluginCapabilities Capabilities { get; } =
            new(
            [
                new QualityDeliverable(AudioFormat.Flac, Lossless: true, 900, 10000),
                new QualityDeliverable(AudioFormat.Mp3, Lossless: false, 128, 320),
            ]);
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<DownloaderSearchHit?> SearchAsync(TrackQuery query, CancellationToken ct = default)
            => Task.FromResult<DownloaderSearchHit?>(hit);
        public Task<DownloaderDownloadResult> DownloadAsync(
            string sourceUrl, string outputDirectory, string? melodyId,
            DownloadQuality? quality = null, CancellationToken ct = default)
        {
            var path = Path.Combine(outputDirectory, $"lie-{Path.GetFileName(file)}");
            File.Copy(file, path, overwrite: true);
            return Task.FromResult(new DownloaderDownloadResult(true, path, null));
        }
    }

    [Test]
    public async Task HitBelowMin_IsSkipped_NextPluginWins()
    {
        var thinHit = new DownloaderSearchHit("Thin Rip", "Artist", "https://thin.example/1", TimeSpan.FromSeconds(200), BitrateKbps: 96);
        var fatHit = new DownloaderSearchHit("Fit Rip", "Artist", "https://fit.example/1", TimeSpan.FromSeconds(200), BitrateKbps: 320);
        var fatFile = MakeRealMp3(320);

        var manager = new DownloadManager(
            new ListDownloaderRegistry(
                new FileDownloader("thin", "Thin Plugin", thinHit),
                new FileDownloader("fat", "Fat Plugin", fatHit, file: fatFile)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Mp3, MinKbps: 192, MaxKbps: 320)), _dir, "mel-5");

        Assert.That(path, Does.StartWith(Path.Combine(_dir, "fat")),
            "the 96 kbps hit is below the 192 kbps floor: the 320 kbps plugin must win");
    }

    [Test]
    public async Task DownloadedFileBelowMin_IsRejectedAndDeleted()
    {
        // Real 96 kbps file, requested band 192-320: the post-download
        // measurement must reject and delete it: min is as hard as the cap.
        var thin = MakeRealMp3(96);
        var hit = new DownloaderSearchHit("Thin", "Artist", "https://thin.example/1", null);
        var manager = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("d", "D Plugin", hit, file: thin)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Mp3, MinKbps: 192, MaxKbps: 320)), _dir, "mel-6");

        Assert.That(path, Is.Null, "a measured 96 kbps file must not survive a 192 kbps floor");
        var copies = Directory.EnumerateFiles(_dir, "d-*.mp3").ToList();
        Assert.That(copies, Is.Empty, "the rejected file must be deleted");
    }

    [Test]
    public async Task DownloadedFileWithinBand_IsKept()
    {
        var fit = MakeRealMp3(256);
        var hit = new DownloaderSearchHit("Fit", "Artist", "https://fit.example/1", null);
        var manager = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("d", "D Plugin", hit, file: fit)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Mp3, MinKbps: 192, MaxKbps: 320)), _dir, "mel-7");

        Assert.That(path, Is.Not.Null, "a measured 256 kbps file is within the 192-320 band");
        Assert.That(File.Exists(path), Is.True);
    }

    [Test]
    public async Task LastFailure_DistinguishesFilterSkipsFromMissingTracks()
    {
        // Every source has the track, but only outside the band.
        var fatHit = new DownloaderSearchHit("Fat Rip", "Artist", "https://fat.example/1", null, BitrateKbps: 320);
        var manager = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("d", "D Plugin", fatHit)),
            NullLogger<DownloadManager>.Instance);

        await manager.DownloadTrackAsync(new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Auto, MinKbps: null, MaxKbps: 160)), _dir, "mel-8");

        Assert.That(manager.LastFailure("mel-8"), Does.Contain("outside your quality filters"),
            "the failure names the filter conflict, the fixable case");

        // Nothing has the track at all.
        var empty = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("e", "E Plugin", null)),
            NullLogger<DownloadManager>.Instance);
        await empty.DownloadTrackAsync(new TrackQuery("Artist", "Gone", DownloadQuality.Any), _dir, "mel-9");
        Assert.That(empty.LastFailure("mel-9"), Does.Contain("no source had this track"),
            "the missing-track case says so, not the filters");

        // A success clears the reason.
        var fitHit = new DownloaderSearchHit("Fit", "Artist", "https://fit.example/1", null);
        var fitFile = MakeRealMp3(128);
        var lucky = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("f", "F Plugin", fitHit, file: fitFile)),
            NullLogger<DownloadManager>.Instance);
        var path = await lucky.DownloadTrackAsync(new TrackQuery("Artist", "Song", DownloadQuality.Any), _dir, "mel-10");
        Assert.That(path, Is.Not.Null);
        Assert.That(lucky.LastFailure("mel-10"), Is.Null,
            "no failure reason lingers after a success");
    }

    [Test]
    public async Task OpusFloor_AllowsContainerOverhead_ButRejectsARealDowngrade()
    {
        // A nominal 126 kbps Opus stream measures 127 in Ogg; the floor allows that noise.
        var near = MakeRealOpus(126);
        var nearKbps = MelodyBridge.Infrastructure.Audio.BitrateProbe.MeasureKbps(near);
        Assert.That(nearKbps, Is.Not.Null.And.LessThan(128),
            "precondition: the nominal 126 kbps stream measures under the 128 floor");
        Assert.That(nearKbps, Is.GreaterThanOrEqualTo(128 - DownloadQuality.OpusFloorToleranceKbps),
            "precondition: the stream fits the documented tolerance");

        var nearHit = new DownloaderSearchHit("Near", "Artist", "https://near.example/1", null);
        var manager = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("near", "Near Plugin", nearHit,
                file: near, format: AudioFormat.Opus)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(
            new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Opus, MinKbps: 128)),
            _dir, "mel-opus-near");

        Assert.That(path, Is.Not.Null,
            "a real Opus source at the 128 kbps class must not fail on container overhead");
        Assert.That(File.Exists(path), Is.True);

        var thin = MakeRealOpus(96);
        var thinHit = new DownloaderSearchHit("Thin", "Artist", "https://thin.example/1", null);
        var strict = new DownloadManager(
            new ListDownloaderRegistry(new FileDownloader("thin", "Thin Plugin", thinHit,
                file: thin, format: AudioFormat.Opus)),
            NullLogger<DownloadManager>.Instance);

        var rejected = await strict.DownloadTrackAsync(
            new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Opus, MinKbps: 128)),
            _dir, "mel-opus-thin");

        Assert.That(rejected, Is.Null,
            "a 96 kbps Opus source is a real downgrade and must not pass a 128 floor");
        Assert.That(Directory.EnumerateFiles(_dir, "thin-*.opus"), Is.Empty,
            "the rejected file must be deleted");
    }

    [Test]
    public async Task OpusFloorMiss_ReportsThePluginReason_NotTheGenericMissingTrack()
    {
        var hit = new DownloaderSearchHit("Song", "Artist", "https://floor.example/1", null);
        var manager = new DownloadManager(
            new ListDownloaderRegistry(new FloorMissedDownloader(hit)),
            NullLogger<DownloadManager>.Instance);

        var path = await manager.DownloadTrackAsync(
            new TrackQuery("Artist", "Song", new DownloadQuality(AudioFormat.Opus, MinKbps: 300)),
            _dir, "mel-opus-floor-miss");

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.Null);
            Assert.That(manager.LastFailure("mel-opus-floor-miss"),
                Does.Contain("300 kbps minimum"),
                "the user sees the floor that could not be met");
        });
    }

    /// <summary>A plugin whose source cannot meet the requested floor.</summary>
    private sealed class FloorMissedDownloader(DownloaderSearchHit hit) : IDownloader
    {
        public string Id => "floor";
        public string Name => "Floor Plugin";
        public string Description => "";
        public PluginCapabilities Capabilities { get; } =
            PluginCapabilities.Lossy(AudioFormat.Opus, 64, 320);
        public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<DownloaderSearchHit?> SearchAsync(TrackQuery query, CancellationToken ct = default)
            => Task.FromResult<DownloaderSearchHit?>(hit);
        public Task<DownloaderDownloadResult> DownloadAsync(
            string sourceUrl, string outputDirectory, string? melodyId,
            DownloadQuality? quality = null, CancellationToken ct = default)
            => Task.FromResult(new DownloaderDownloadResult(false, null,
                "yt-dlp found no audio at or above the requested 300 kbps minimum")
            {
                QualityFloorMissed = true,
            });
    }

    [Test]
    public void Quality_PassesCapToPlugins()
    {
        var downloader = new FileDownloader("q", "Q", null);
        var _ = new DownloadQuality(AudioFormat.Mp3, MinKbps: null, MaxKbps: 192);
        Assert.That(_.YtDlpAudioQuality, Is.EqualTo("192K"));
        Assert.That(new DownloadQuality(AudioFormat.Mp3).YtDlpAudioQuality, Is.EqualTo("0"), "no cap = best VBR");
        Assert.That(new DownloadQuality(AudioFormat.Auto).NeedsTranscode, Is.False, "auto keeps the source codec");
    }
}