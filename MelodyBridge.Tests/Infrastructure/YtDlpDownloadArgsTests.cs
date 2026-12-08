using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Downloaders;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// The yt-dlp command line per quality request; the floor-only Opus path is the regression.
/// </summary>
[TestFixture]
public class YtDlpDownloadArgsTests
{
    private static string ValueAfter(IReadOnlyList<string> args, string option)
    {
        var index = args.ToList().IndexOf(option);
        Assert.That(index, Is.GreaterThanOrEqualTo(0), $"'{option}' is missing");
        Assert.That(index + 1, Is.LessThan(args.Count), $"'{option}' has no value");
        return args[index + 1];
    }

    private static int IndexOf(IReadOnlyList<string> args, string option)
        => args.ToList().IndexOf(option);

    private static List<string> Build(DownloadQuality quality)
        => YtDlpProcess.BuildDownloadArgs("/music/%(id)s.%(ext)s", "https://youtu.be/abc", quality);

    [Test]
    public void OpusWithFloor_AsksYtDlpForTheFloorAndFiltersLowSources()
    {
        var args = Build(new DownloadQuality(AudioFormat.Opus, MinKbps: 128));

        Assert.Multiple(() =>
        {
            Assert.That(ValueAfter(args, "--audio-format"), Is.EqualTo("opus"));
            Assert.That(ValueAfter(args, "--audio-quality"), Is.EqualTo("128K"),
                "a floor-only Opus request must target the floor, not VBR 0");
            Assert.That(ValueAfter(args, "-f"), Is.EqualTo("bestaudio[abr>=128]/best[abr>=128]"),
                "the source stream itself must report the floor, so an impossible floor fails before a download");
        });
    }

    [Test]
    public void PlainOpus_KeepsTheOldCommandLine()
    {
        var args = Build(new DownloadQuality(AudioFormat.Opus));

        Assert.Multiple(() =>
        {
            Assert.That(ValueAfter(args, "--audio-quality"), Is.EqualTo("0"));
            Assert.That(ValueAfter(args, "-f"), Is.EqualTo("bestaudio/best"));
        });
    }

    [Test]
    public void OpusCap_KeepsTheCapAndDoesNotFilterSources()
    {
        var args = Build(new DownloadQuality(AudioFormat.Opus, MaxKbps: 160));

        Assert.Multiple(() =>
        {
            Assert.That(ValueAfter(args, "--audio-quality"), Is.EqualTo("160K"));
            Assert.That(ValueAfter(args, "-f"), Is.EqualTo("bestaudio/best"));
        });
    }

    [Test]
    public void OpusBand_UsesTheFloorForSelectionAndTheCapForEncoding()
    {
        var args = Build(new DownloadQuality(AudioFormat.Opus, MinKbps: 128, MaxKbps: 160));

        Assert.Multiple(() =>
        {
            Assert.That(ValueAfter(args, "--audio-quality"), Is.EqualTo("160K"));
            Assert.That(ValueAfter(args, "-f"), Is.EqualTo("bestaudio[abr>=128]/best[abr>=128]"));
        });
    }

    [Test]
    public void Mp3WithFloor_IsUnchanged()
    {
        // Only the Opus path changed. MP3 keeps VBR 0; the post-download gate decides.
        var args = Build(new DownloadQuality(AudioFormat.Mp3, MinKbps: 192));

        Assert.Multiple(() =>
        {
            Assert.That(ValueAfter(args, "--audio-quality"), Is.EqualTo("0"));
            Assert.That(ValueAfter(args, "-f"), Is.EqualTo("bestaudio/best"));
        });
    }

    [Test]
    public void Mp3Cap_IsUnchanged()
    {
        var args = Build(new DownloadQuality(AudioFormat.Mp3, MaxKbps: 320));

        Assert.That(ValueAfter(args, "--audio-quality"), Is.EqualTo("320K"));
    }

    [Test]
    public void AutoRequest_HasNoTranscodeArguments()
    {
        var args = Build(DownloadQuality.Any);

        Assert.Multiple(() =>
        {
            Assert.That(IndexOf(args, "-x"), Is.LessThan(0));
            Assert.That(IndexOf(args, "--audio-format"), Is.LessThan(0));
            Assert.That(ValueAfter(args, "-f"), Is.EqualTo("bestaudio/best"));
        });
    }

    [Test]
    public void FloorFailure_IsExplainedInTheUsersTerms()
    {
        var stderr = "ERROR: [youtube] abc: Requested format is not available. "
            + "Use --list-formats for a list of available formats";

        Assert.Multiple(() =>
        {
            Assert.That(YtDlpProcess.DescribeFloorFailure(
                    new DownloadQuality(AudioFormat.Opus, MinKbps: 400), stderr),
                Is.EqualTo("yt-dlp found no audio at or above the requested 400 kbps minimum"));
            Assert.That(YtDlpProcess.DescribeFloorFailure(
                    new DownloadQuality(AudioFormat.Opus), stderr), Is.Null,
                "a plain Opus request has no floor to explain");
            Assert.That(YtDlpProcess.DescribeFloorFailure(
                    new DownloadQuality(AudioFormat.Mp3, MinKbps: 400), stderr), Is.Null,
                "the MP3 path keeps its existing failure text");
            Assert.That(YtDlpProcess.DescribeFloorFailure(
                    new DownloadQuality(AudioFormat.Opus, MinKbps: 400), "ERROR: something else"), Is.Null);
        });
    }
}
