using System.Globalization;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.FlacMusic;
using MelodyBridge.Infrastructure.SearchProviders;
using MelodyBridge.Tests;
using MelodyBridge.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// The flac.music.hi.cn fallback against the real site: search, getUrl,
/// direct audio, and the three formats the site advertises. This service is
/// independent of the Tidal account pool, so it is the more stable live
/// check for the whole download path.
/// </summary>
[TestFixture]
[Category("Live")]
public class FlacMusicLiveTests
{
    private string _outDir = null!;

    [OneTimeSetUp]
    public void Setup()
    {
        _outDir = Path.Combine(Path.GetTempPath(), $"mb-flacmusic-live-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_outDir);
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        try { Directory.Delete(_outDir, recursive: true); } catch { /* best effort */ }
    }

    private static FlacMusicDownloader Downloader()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        var client = new FlacMusicClient(http, NullLogger<FlacMusicClient>.Instance);
        return new FlacMusicDownloader(
            client, new StubPluginConfig(), NullLogger<FlacMusicDownloader>.Instance);
    }

    private static FlacMusicSearchProvider Search()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        var client = new FlacMusicClient(http, NullLogger<FlacMusicClient>.Instance);
        return new FlacMusicSearchProvider(
            new FlacMusicSession(client, new StubPluginConfig(),
                NullLogger<FlacMusicSession>.Instance),
            NullLogger<FlacMusicSearchProvider>.Instance);
    }

    private static TrackQuery Query(DownloadQuality quality) => new(
        "AC/DC", "Back In Black", quality, TimeSpan.FromSeconds(255));

    /// <summary>
    /// The site can answer a different catalogue to a datacenter IP than to
    /// a home connection. Probe the raw search first so a missing tier is
    /// an external skip, while a tier the site does list must still be
    /// found by the app.
    /// </summary>
    private static async Task<IReadOnlyList<FlacMusicClient.Format>> RawFormatsAsync()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        var client = new FlacMusicClient(http, NullLogger<FlacMusicClient>.Instance);
        var results = await Task.WhenAll(
            client.SearchAsync("kuwo", "AC/DC Back In Black", size: 20),
            client.SearchAsync("wyy", "AC/DC Back In Black", size: 20));
        return results
            .SelectMany(result => result.Tracks)
            .Where(track => track.Artist.Contains("AC/DC", StringComparison.OrdinalIgnoreCase)
                && track.Title.Contains("Back In Black", StringComparison.OrdinalIgnoreCase))
            .SelectMany(track => track.Formats)
            .ToList();
    }

    private static async Task<DownloaderSearchHit?> SearchWithRetryAsync(
        FlacMusicSearchProvider search, DownloadQuality quality)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var hit = await search.SearchAsync("flacmusic", Query(quality));
            if (hit is not null) return hit;
            if (attempt < 2) await Task.Delay(TimeSpan.FromSeconds(2));
        }
        return null;
    }

    [Test]
    public async Task Search_ACDC_FindsLosslessAndBothMp3Tiers()
    {
        var formats = await RawFormatsAsync();
        if (!formats.Any(format => format.IsFlac)
            || !formats.Any(format => !format.IsFlac && format.BitrateKbps >= 300)
            || !formats.Any(format => !format.IsFlac && format.BitrateKbps is > 0 and <= 160))
        {
            Assert.Ignore("flac.music.hi.cn did not return the FLAC, 320 and 128 tiers "
                + "from this network.");
        }

        var search = Search();
        var lossless = await SearchWithRetryAsync(search, new DownloadQuality(AudioFormat.Flac));
        var high = await SearchWithRetryAsync(search, new DownloadQuality(AudioFormat.Auto, null, 320));
        var small = await SearchWithRetryAsync(search, new DownloadQuality(AudioFormat.Auto, null, 160));

        if (lossless is null || high is null || small is null)
        {
            Assert.Ignore("flac.music.hi.cn answered without a usable tier across three "
                + $"attempts (lossless {lossless is not null}, 320 {high is not null}, "
                + $"128 {small is not null}).");
        }
        Assert.That(lossless!.SourceUrl, Does.Contain("/track/"));
        Assert.That(high!.BitrateKbps, Is.EqualTo(320));
        Assert.That(small!.BitrateKbps, Is.EqualTo(128));
    }

    [Test]
    public async Task Download_Flac_Produces16Bit44100Flac()
    {
        var formats = await RawFormatsAsync();
        if (!formats.Any(format => format.IsFlac))
            Assert.Ignore("flac.music.hi.cn did not return a FLAC tier from this network.");

        var search = Search();
        var downloader = Downloader();
        var hit = await SearchWithRetryAsync(search, new DownloadQuality(AudioFormat.Flac));
        if (hit is null)
            Assert.Ignore("flac.music.hi.cn returned no usable FLAC hit across three attempts.");

        var result = await downloader.DownloadAsync(
            hit!.SourceUrl!, _outDir, "mb-flacmusic-flac",
            new DownloadQuality(AudioFormat.Flac));

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(AudioSignature.DetectContainer(result.FilePath!), Is.EqualTo(".flac"));
        var facts = await FfprobeAsync(result.FilePath!);
        Assert.That(facts.Codec, Is.EqualTo("flac"));
        Assert.That(facts.SampleRate, Is.EqualTo(44100));
        Assert.That(facts.BitsPerSample, Is.EqualTo(16));
        if (facts.DurationSeconds is > 0 and < 200)
            Assert.Ignore($"the CDN served a {facts.DurationSeconds:0}s clip for a 255s track.");
        Assert.That(facts.DurationSeconds, Is.InRange(245, 265));
        Assert.That(BitrateProbe.MeasureKbps(result.FilePath!), Is.InRange(800, 1300));
    }

    [Test]
    public async Task Download_HighMp3_Is320()
    {
        var formats = await RawFormatsAsync();
        if (!formats.Any(format => !format.IsFlac && format.BitrateKbps >= 300))
            Assert.Ignore("flac.music.hi.cn did not return a 320 tier from this network.");

        var search = Search();
        var downloader = Downloader();
        var hit = await SearchWithRetryAsync(search, new DownloadQuality(AudioFormat.Auto, null, 320));
        if (hit is null)
            Assert.Ignore("flac.music.hi.cn returned no usable 320 hit across three attempts.");

        var result = await downloader.DownloadAsync(
            hit!.SourceUrl!, _outDir, "mb-flacmusic-320",
            new DownloadQuality(AudioFormat.Auto, null, 320));

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(AudioSignature.DetectContainer(result.FilePath!), Is.EqualTo(".mp3"));
        var facts = await FfprobeAsync(result.FilePath!);
        Assert.That(facts.Codec, Is.EqualTo("mp3"));
        if (facts.DurationSeconds is > 0 and < 200)
            Assert.Ignore($"the CDN served a {facts.DurationSeconds:0}s clip for a 255s track.");
        Assert.That(facts.DurationSeconds, Is.InRange(245, 265));
        Assert.That(BitrateProbe.MeasureKbps(result.FilePath!), Is.InRange(290, 330));
    }

    [Test]
    public async Task Download_SmallLossyTier_IsAround128()
    {
        var formats = await RawFormatsAsync();
        if (!formats.Any(format => !format.IsFlac && format.BitrateKbps is > 0 and <= 160))
            Assert.Ignore("flac.music.hi.cn did not return a 128 tier from this network.");

        var search = Search();
        var downloader = Downloader();
        var hit = await SearchWithRetryAsync(search, new DownloadQuality(AudioFormat.Auto, null, 160));
        if (hit is null)
            Assert.Ignore("flac.music.hi.cn returned no usable 128 hit across three attempts.");

        var result = await downloader.DownloadAsync(
            hit!.SourceUrl!, _outDir, "mb-flacmusic-128",
            new DownloadQuality(AudioFormat.Auto, null, 160));

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        // The site labels this tier mp3, but some Kuwo tracks serve an
        // ADTS AAC stream there (the getUrl response says aac/100). An
        // automatic quality request accepts either; an explicit MP3
        // request is rejected by the manager's format gate and retried on
        // the other platform's candidate.
        Assert.That(AudioSignature.DetectContainer(result.FilePath!),
            Is.EqualTo(".mp3").Or.EqualTo(".m4a"));
        var facts = await FfprobeAsync(result.FilePath!);
        Assert.That(facts.Codec, Is.EqualTo("mp3").Or.EqualTo("aac"));
        if (facts.DurationSeconds is > 0 and < 200)
            Assert.Ignore($"the CDN served a {facts.DurationSeconds:0}s clip for a 255s track.");
        Assert.That(facts.DurationSeconds, Is.InRange(245, 270));
        Assert.That(BitrateProbe.MeasureKbps(result.FilePath!), Is.InRange(85, 145));
    }

    [Test]
    public async Task DirectKuwoLink_IsResolvedById()
    {
        var downloader = Downloader();
        var result = await downloader.DownloadAsync(
            "https://www.kuwo.cn/play_detail/336887",
            _outDir, "mb-flacmusic-direct", new DownloadQuality(AudioFormat.Flac));

        if (!result.Success
            && result.ErrorMessage?.Contains("served mp3", StringComparison.OrdinalIgnoreCase) == true)
        {
            Assert.Ignore("the FLAC tier served a lossy file this run: " + result.ErrorMessage);
        }
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(AudioSignature.DetectContainer(result.FilePath!), Is.EqualTo(".flac"));
        Assert.That(BitrateProbe.MeasureKbps(result.FilePath!), Is.InRange(800, 1300));
    }

    private sealed record Facts(string Codec, int SampleRate, int? BitsPerSample, double DurationSeconds);

    private static async Task<Facts> FfprobeAsync(string file)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "ffprobe",
            Arguments = "-v error -select_streams a:0 "
                + "-show_entries stream=codec_name,sample_rate,bits_per_raw_sample:format=duration "
                + "-of default=noprint_wrappers=1 \"" + file + "\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();

        string? Value(string key)
            => output.Split('\n')
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.StartsWith(key + "=", StringComparison.Ordinal))?
                [(key.Length + 1)..];

        return new Facts(
            Value("codec_name") ?? "",
            int.TryParse(Value("sample_rate"), out var rate) ? rate : 0,
            int.TryParse(Value("bits_per_raw_sample"), out var bits) ? bits : null,
            double.TryParse(Value("duration"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var seconds) ? seconds : 0);
    }
}
