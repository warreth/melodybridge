using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Tagging;
using MelodyBridge.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// Live waterfall test: the app's own DownloadManager over the app's own
/// composition (every shipped plugin, resolved from AddMelodyBridge), real
/// network, real file validation. Proves the full path a playlist track
/// takes: search (ranked), duration gate, download, signature check,
/// MELODY_ID tagging. No test-local plugin list: if the shipped waterfall
/// changes, this fixture follows it.
/// </summary>
[TestFixture]
[Category("Live")]
public class DownloadManagerLiveTests
{
    private AppDownloadHost _app = null!;
    private string _outDir = null!;

    [OneTimeSetUp]
    public void Setup()
    {
        _app = AppDownloadHost.Create();
        _outDir = Path.Combine(Path.GetTempPath(), $"mb-mgr-live-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_outDir);
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        _app.Dispose();
        try { Directory.Delete(_outDir, recursive: true); } catch { /* best effort */ }
    }

    [Test]
    public async Task DownloadTrack_ThroughTheRealWaterfall_WritesTaggedAudio()
    {
        var manager = _app.DownloadManager;

        var path = await manager.DownloadTrackAsync(
            new TrackQuery("Rick Astley", "Never Gonna Give You Up", DownloadQuality.Any,
                ExpectedDuration: TimeSpan.FromSeconds(214)), _outDir, "mb-live-mgr-1");

        Assert.That(path, Is.Not.Null, manager.LastFailure("mb-live-mgr-1"));
        Assert.That(File.Exists(path), Is.True);

        // The manager's one tagging point: the id lives inside the bytes.
        Assert.That(TaglibHelper.ReadMelodyId(path!), Is.EqualTo("mb-live-mgr-1"));

        // And the file is the right track, not a snippet: ~3:33 of audio.
        using var ffprobe = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ffprobe",
            Arguments = $"-v quiet -show_entries format=duration -of csv=p=0 \"{path}\"",
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        var duration = await ffprobe!.StandardOutput.ReadToEndAsync();
        await ffprobe.WaitForExitAsync();
        // Invariant culture: ffprobe prints a dot decimal; a Dutch locale
        // would read "213.58" as 213,580,000.
        Assert.That(double.TryParse(duration.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var seconds), Is.True);
        Assert.That(seconds, Is.InRange(195, 235), "the official 3:33 track, nothing shorter or longer");

        var progress = manager.SnapshotProgress().Single(p => p.MelodyId == "mb-live-mgr-1");
        Assert.That(progress.Status, Is.EqualTo("done"));
        Assert.That(progress.MatchConfidence, Is.EqualTo(MatchConfidence.High));
    }

    [Test]
    public async Task DownloadTrack_ThroughTheSoundCloudProvider_FromTheRealWaterfall()
    {
        // One real self-search provider behind the app's own router. Every
        // other source is off, so a hit can only come from SoundCloudSearchProvider.
        var registry = _app.Registry;
        foreach (var plugin in registry.GetAll().Where(p => p.Id != "soundcloud"))
            await registry.SetEnabledAsync(plugin.Id, false);

        try
        {
            var manager = _app.DownloadManager;
            var path = await manager.DownloadTrackAsync(
                new TrackQuery("Forss", "Flickermood", DownloadQuality.Any),
                _outDir, "mb-live-mgr-soundcloud");

            Assert.That(path, Is.Not.Null, manager.LastFailure("mb-live-mgr-soundcloud"));
            Assert.That(File.Exists(path!), Is.True);
            Assert.That(manager.LastPluginId("mb-live-mgr-soundcloud"),
                Is.EqualTo("soundcloud"), "the real registry routed the search to the provider");
        }
        finally
        {
            foreach (var plugin in registry.GetAll())
                await registry.SetEnabledAsync(plugin.Id, true);
        }
    }

    [Test]
    public async Task DownloadTrack_WrongLengthExpectation_RejectsEveryCandidate()
    {
        var manager = _app.DownloadManager;

        // The playlist claims 80 seconds. The real versions run 171s and
        // 213s, and the catalogues also surface a 39s ringtone edit; all
        // three are outside the plausible window around 80. The duration
        // gate only runs from 45s up, so a smaller claim would be ignored
        // as too little signal.
        var path = await manager.DownloadTrackAsync(
            new TrackQuery("Rick Astley", "Never Gonna Give You Up", DownloadQuality.Any,
                ExpectedDuration: TimeSpan.FromSeconds(80)), _outDir, "mb-live-mgr-2");

        Assert.That(path, Is.Null, "a gross duration mismatch must not download");
        Assert.That(manager.LastFailure("mb-live-mgr-2"), Does.Contain("wrong length"));
    }

    [Test]
    public async Task DownloadTrack_FlacRequest_ThroughMonochromeAlone_StreamsLossless()
    {
        // Force the lossless path: every other plugin off, Monochrome on.
        // The waterfall is only ever changed the way a user changes it,
        // through the registry (enable/disable), never a test-local list.
        var registry = _app.Registry;
        foreach (var plugin in registry.GetAll().Where(p => p.Id != "monochrome"))
            await registry.SetEnabledAsync(plugin.Id, false);

        try
        {
            var manager = _app.DownloadManager;
            var path = await manager.DownloadTrackAsync(
                new TrackQuery("Rick Astley", "Never Gonna Give You Up",
                    new DownloadQuality(AudioFormat.Flac),
                    ExpectedDuration: TimeSpan.FromSeconds(214)),
                _outDir, "mb-live-mgr-flac");

            if (path is null && _app.Logs.Snapshot().Any(line =>
                    line.Contains("Monochrome", StringComparison.OrdinalIgnoreCase)
                    && (line.Contains("prematurely", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("429")
                        || line.Contains("HTTP 401", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("HTTP 403", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("session required", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("HTTP 5", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("502")
                        || line.Contains("503")
                        || line.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("exceeded its", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("health probe failed", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("TaskCanceledException", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("unavailable", StringComparison.OrdinalIgnoreCase))))
                Assert.Ignore("the Monochrome API did not complete a stream this run: "
                    + manager.LastFailure("mb-live-mgr-flac"));
            Assert.That(path, Is.Not.Null, manager.LastFailure("mb-live-mgr-flac") + " | " + _app.Logs.Tail(12));
            Assert.That(TaglibHelper.ReadMelodyId(path!), Is.EqualTo("mb-live-mgr-flac"),
                "the manager's one tagging point wrote the id into the real file");

            // Lossless, and nothing else: the file really came from the
            // official API's FLAC stream, not an error page or a lossy rip.
            var codec = await FfprobeAsync("-v error -show_entries stream=codec_name -of csv=p=0", path!);
            var codecs = codec.Split(new[] { ',', '\n', '\r' },
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.That(codecs, Is.All.EqualTo("flac"));

            var duration = await FfprobeAsync("-v quiet -show_entries format=duration -of csv=p=0", path!);
            Assert.That(double.TryParse(duration.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds), Is.True);
            Assert.That(seconds, Is.InRange(195, 235), "the 3:33 studio recording");
        }
        finally
        {
            foreach (var plugin in registry.GetAll())
                await registry.SetEnabledAsync(plugin.Id, true);
        }
    }

    [Test]
    public async Task DownloadTrack_OpusMinimum128_ThroughYtDlp_StaysAboveTheFloor()
    {
        // Regression: a floor-only Opus request used quality 0, so the file failed the floor
        // and the waterfall walked runner-ups. Real yt-dlp only.
        var registry = _app.Registry;
        foreach (var plugin in registry.GetAll().Where(p => p.Id != "ytdlp"))
            await registry.SetEnabledAsync(plugin.Id, false);

        try
        {
            var manager = _app.DownloadManager;
            var started = System.Diagnostics.Stopwatch.StartNew();
            var path = await manager.DownloadTrackAsync(
                new TrackQuery("Rick Astley", "Never Gonna Give You Up",
                    new DownloadQuality(AudioFormat.Opus, MinKbps: 128),
                    ExpectedDuration: TimeSpan.FromSeconds(214)),
                _outDir, "mb-live-opus-min");

            var failure = manager.LastFailure("mb-live-opus-min");
            if (path is null) SkipWhenYouTubeRefused(failure);

            Assert.That(path, Is.Not.Null, failure + " | " + _app.Logs.Tail(12));
            Assert.That(started.Elapsed, Is.LessThan(TimeSpan.FromMinutes(2)),
                "a satisfiable floor must finish in one download, not a runner-up cascade");
            Assert.That(File.Exists(path), Is.True);
            Assert.That(DedupQuality.FormatEquals(
                    MelodyBridge.Infrastructure.Audio.AudioSignature.DetectContainer(path!) ?? "",
                    "opus"),
                Is.True, "the delivered file is the requested container");

            var measured = MelodyBridge.Infrastructure.Audio.BitrateProbe.MeasureKbps(path!);
            Assert.That(measured, Is.GreaterThanOrEqualTo(
                    128 - DownloadQuality.OpusFloorToleranceKbps),
                "the real downloaded file must be in the requested 128 kbps class");
        }
        finally
        {
            foreach (var plugin in registry.GetAll())
                await registry.SetEnabledAsync(plugin.Id, true);
        }
    }

    [Test]
    public async Task DownloadTrack_OpusFloorAboveTheSource_FailsFastWithTheFloorInTheMessage()
    {
        // 300 kbps is inside the declared band but above any YouTube stream; the format
        // filter must fail before a download and keep the floor in the message.
        var registry = _app.Registry;
        foreach (var plugin in registry.GetAll().Where(p => p.Id != "ytdlp"))
            await registry.SetEnabledAsync(plugin.Id, false);

        try
        {
            var manager = _app.DownloadManager;
            var started = System.Diagnostics.Stopwatch.StartNew();
            var logCountBefore = _app.Logs.Snapshot().Count;
            var path = await manager.DownloadTrackAsync(
                new TrackQuery("Rick Astley", "Never Gonna Give You Up",
                    new DownloadQuality(AudioFormat.Opus, MinKbps: 300),
                    ExpectedDuration: TimeSpan.FromSeconds(214)),
                _outDir, "mb-live-opus-impossible");

            var impossibleFailure = manager.LastFailure("mb-live-opus-impossible");
            // Only this download's log lines count (the host keeps logs for
            // the whole fixture): a bot-check here waits out the 90s
            // cooldown before yt-dlp reports the floor, so the elapsed
            // bound below cannot hold and the test skips as refused.
            SkipWhenYouTubeRefused(impossibleFailure, logCountBefore);
            Assert.Multiple(() =>
            {
                Assert.That(path, Is.Null);
                Assert.That(impossibleFailure,
                    Does.Contain("300 kbps minimum"),
                    "the failure names the floor that could not be met");
                Assert.That(started.Elapsed, Is.LessThan(TimeSpan.FromMinutes(1)),
                    "the floor is checked during extraction, before any bytes are downloaded");
            });
        }
        finally
        {
            foreach (var plugin in registry.GetAll())
                await registry.SetEnabledAsync(plugin.Id, true);
        }
    }

    /// <summary>Skip a live YouTube check when the runner's IP was refused.</summary>
    private void SkipWhenYouTubeRefused(string? failure, int logCountBefore = 0)
    {
        if ((failure is not null && IsYouTubeBotCheck(failure))
            || _app.Logs.Snapshot().Skip(logCountBefore).Any(IsYouTubeBotCheck))
        {
            Assert.Ignore("YouTube refused this runner: " + (failure ?? "see the live test log"));
        }
    }

    // Internal for the offline bot-check tests. "YouTube bot-check" matches
    // the recovery log lines YtDlpProcess writes before its cooldown retry;
    // after a recovered extraction the failure text no longer carries the
    // yt-dlp bot-check wording.
    internal static bool IsYouTubeBotCheck(string error) =>
        error.Contains("Sign in to confirm", StringComparison.OrdinalIgnoreCase)
        || error.Contains("not a bot", StringComparison.OrdinalIgnoreCase)
        || error.Contains("YouTube bot-check", StringComparison.OrdinalIgnoreCase)
        || error.Contains("429", StringComparison.OrdinalIgnoreCase)
        || error.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase);

    private static async Task<string> FfprobeAsync(string arguments, string file)
    {
        using var ffprobe = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ffprobe",
            Arguments = $"{arguments} \"{file}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var stdout = await ffprobe.StandardOutput.ReadToEndAsync();
        await ffprobe.WaitForExitAsync();
        return stdout;
    }
}
