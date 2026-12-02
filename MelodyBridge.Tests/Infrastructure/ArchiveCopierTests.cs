using System.Diagnostics;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Tagging;

namespace MelodyBridge.Tests.Infrastructure;

/// <summary>
/// ArchiveCopier against real files and a real ffmpeg: a valid WAV
/// written entirely from C# (RIFF header plus seconds of silence)
/// copied as-is for format auto (plus the MELODY_ID tag when one is
/// given), transcoded to opus and mp3
/// with the MELODY_ID handover and the ffprobe integrity gate, and the
/// failure isolation when the primary path does not exist. Tests that
/// transcode skip honestly on hosts without ffmpeg or ffprobe.
/// </summary>
[TestFixture]
[Category("Live")]
public class ArchiveCopierTests
{
    private string _dir = null!;

    [SetUp]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"mb-archive-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// A valid PCM WAV built from C# only: the 44-byte RIFF header plus
    /// seconds of 16-bit mono silence at 44.1 kHz. ffmpeg and TagLib
    /// both accept it as a genuine audio file.
    /// </summary>
    private string MakeSilentWav(int seconds = 2)
    {
        const int sampleRate = 44100;
        var dataBytes = sampleRate * seconds * 2;
        var path = Path.Combine(_dir, $"primary-{Guid.NewGuid():N}.wav");
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataBytes);
        writer.Write(new byte[dataBytes]);
        return path;
    }

    /// <summary>An archive directory that does not exist yet: Copy must create it.</summary>
    private string FreshArchiveDir() => Path.Combine(_dir, $"archive-{Guid.NewGuid():N}");

    /// <summary>Transcodes need ffmpeg, the integrity probe needs ffprobe.</summary>
    private static bool MediaToolsAvailable()
        => ArchiveCopier.FindFfmpeg() is not null
            && SpectrumAnalyzer.FindFfprobe() is not null;

    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    /// <summary>
    /// A real FLAC with a real embedded picture, the state a downloaded
    /// primary reaches the archive copier in. ffmpeg makes the FLAC from
    /// the WAV fixture and TagLib writes the picture into it.
    /// </summary>
    private string MakeFlacWithCover()
    {
        var wav = MakeSilentWav();
        var flac = Path.Combine(_dir, $"covered-{Guid.NewGuid():N}.flac");
        var ffmpeg = ArchiveCopier.FindFfmpeg()!;
        var info = new ProcessStartInfo
        {
            FileName = ffmpeg,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add("-nostdin");
        info.ArgumentList.Add("-y");
        info.ArgumentList.Add("-i");
        info.ArgumentList.Add(wav);
        info.ArgumentList.Add("-c:a");
        info.ArgumentList.Add("flac");
        info.ArgumentList.Add(flac);
        using var process = Process.Start(info)!;
        Assert.That(process.WaitForExit(30000), Is.True, "ffmpeg did not finish");
        Assert.That(process.ExitCode, Is.Zero, process.StandardError.ReadToEnd());
        Assert.That(File.Exists(flac), Is.True);

        TaglibHelper.WriteTags(flac, title: "Covered", artist: "Artist", album: "Album",
            coverArt: TinyPng());
        Assert.That(TaglibHelper.HasPictures(flac), Is.True,
            "the test fixture must carry the cover for the assertion to mean anything");
        return flac;
    }

    [Test]
    public void Mp3Bitrate_IsPassedToFfmpeg()
    {
        if (!MediaToolsAvailable()) Assert.Ignore("ffmpeg and ffprobe are required");
        var primary = MakeSilentWav();
        var archiveDir = FreshArchiveDir();

        var result = ArchiveCopier.Copy(primary, archiveDir, "mp3:160",
            melodyId: null, title: null, artist: null, album: null, trackNumber: null);

        Assert.That(result.Ok, Is.True, result.Reason);
        var kbps = BitrateProbe.MeasureKbps(result.ArchivePath);
        Assert.That(kbps, Is.InRange(140, 180),
            "the profile bitrate reaches libmp3lame instead of the old 256k preset");
    }

    [Test]
    public void AutoCopy_WritesIdenticalBytesWithSameExtension()
    {
        var primary = MakeSilentWav();
        var archiveDir = FreshArchiveDir();

        var result = ArchiveCopier.Copy(primary, archiveDir, "auto",
            melodyId: null, title: null, artist: null, album: null, trackNumber: null);

        Assert.Multiple(() =>
        {
            Assert.That(result.Ok, Is.True, $"auto copy must succeed; reason: {result.Reason}");
            Assert.That(result.Reason, Is.Null, "a success carries no reason");
            Assert.That(File.Exists(result.ArchivePath), Is.True,
                "the archive copy must exist on disk");
            Assert.That(Path.GetExtension(result.ArchivePath), Is.EqualTo(".wav"),
                "auto keeps the primary's extension");
            Assert.That(Path.GetDirectoryName(result.ArchivePath),
                Is.EqualTo(Path.GetFullPath(archiveDir)),
                "the copy lands inside the archive directory");
            Assert.That(File.ReadAllBytes(result.ArchivePath),
                Is.EqualTo(File.ReadAllBytes(primary)),
                "auto copies the primary bytes, no re-encode");
        });
    }

    [Test]
    public void CustomFormat_TargetExtensionUsesTheContainerNotTheCodec()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ArchiveCopier.TargetExtension("/x/song.wav", "m4a:alac"),
                Is.EqualTo(".m4a"));
            Assert.That(ArchiveCopier.TargetExtension("/x/song.wav", ".ogg"),
                Is.EqualTo(".ogg"));
            Assert.That(ArchiveCopier.TargetExtension("/x/song.wav", "auto"),
                Is.EqualTo(".wav"));
        });
    }

    [Test]
    public void CustomContainer_UsesFfmpegDefaultEncoder()
    {
        if (!MediaToolsAvailable()) Assert.Ignore("ffmpeg or ffprobe not installed on this host");

        var primary = MakeSilentWav();
        var archiveDir = FreshArchiveDir();

        var result = ArchiveCopier.Copy(primary, archiveDir, ".ogg",
            melodyId: null, title: null, artist: null, album: null, trackNumber: null,
            expectedDuration: TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(result.Ok, Is.True, $"custom ogg transcode must succeed; reason: {result.Reason}");
            Assert.That(Path.GetExtension(result.ArchivePath), Is.EqualTo(".ogg"),
                "the custom container decides the extension");
            Assert.That(File.Exists(result.ArchivePath), Is.True);
        });
    }

    [Test]
    public void OpusCopy_TranscodesTagsAndPassesIntegrity()
    {
        if (!MediaToolsAvailable()) Assert.Ignore("ffmpeg or ffprobe not installed on this host");

        var primary = MakeSilentWav();
        var archiveDir = FreshArchiveDir();

        var result = ArchiveCopier.Copy(primary, archiveDir, "opus",
            melodyId: "mel-opus-1", title: "Silence", artist: "No One",
            album: "Quiet", trackNumber: 1,
            expectedDuration: TimeSpan.FromSeconds(2));

        Assert.That(result.Ok, Is.True, $"opus transcode must succeed; reason: {result.Reason}");
        Assert.That(Path.GetExtension(result.ArchivePath), Is.EqualTo(".opus"),
            "the archive format decides the extension");

        // The source WAV carries no tags, so ffmpeg dropped the MELODY_ID
        // and the handover must have rewritten the full tag set.
        var tags = TagLib.File.Create(result.ArchivePath);
        Assert.That(tags.Tag.Title, Is.EqualTo("Silence"),
            "the melodyId handover rewrites the standard tags too");
        Assert.That(TaglibHelper.ReadMelodyId(result.ArchivePath), Is.EqualTo("mel-opus-1"),
            "the archive copy joins reconciliation on MELODY_ID");
        Assert.That(tags.Tag.Pictures, Is.Empty,
            "a source without art stays without art");

        var integrity = FileIntegrity.Check(result.ArchivePath, TimeSpan.FromSeconds(2));
        Assert.That(integrity.Ok, Is.True,
            $"ffprobe must parse the archive copy; reason: {integrity.Reason}");
    }

    [Test]
    public void Mp3Copy_TranscodesToMp3AndParses()
    {
        if (!MediaToolsAvailable()) Assert.Ignore("ffmpeg or ffprobe not installed on this host");

        var primary = MakeSilentWav();

        var result = ArchiveCopier.Copy(primary, FreshArchiveDir(), "mp3",
            melodyId: "mel-mp3-1", title: "Silence", artist: "No One",
            album: null, trackNumber: null,
            expectedDuration: TimeSpan.FromSeconds(2));

        Assert.That(result.Ok, Is.True, $"mp3 transcode must succeed; reason: {result.Reason}");
        Assert.That(Path.GetExtension(result.ArchivePath), Is.EqualTo(".mp3"));
        Assert.That(new FileInfo(result.ArchivePath).Length, Is.GreaterThan(0),
            "the copy must be a real file, not a zero-byte stub");

        var integrity = FileIntegrity.Check(result.ArchivePath, TimeSpan.FromSeconds(2));
        Assert.That(integrity.Ok, Is.True,
            $"the mp3 archive copy must be parseable audio; reason: {integrity.Reason}");
    }

    [Test]
    public void LengthMismatchedPrimary_StillGetsItsArchiveCopy()
    {
        if (!MediaToolsAvailable()) Assert.Ignore("ffmpeg or ffprobe not installed on this host");

        // The playlist expects 60s but the file is 2s: exactly the state a
        // length review flags. The archive check must compare against the
        // primary's own duration, not the (wrong) expectation, so the
        // flagged file still gets its archive copy.
        var primary = MakeSilentWav(2);
        var archiveDir = FreshArchiveDir();

        var result = ArchiveCopier.Copy(primary, archiveDir, "opus",
            melodyId: "mel-review-archive", title: "Short", artist: "No One",
            album: null, trackNumber: null,
            expectedDuration: TimeSpan.FromSeconds(60));

        Assert.That(result.Ok, Is.True,
            $"a flagged primary keeps its archive copy; reason: {result.Reason}");
        Assert.That(File.Exists(result.ArchivePath), Is.True);

        var primaryDuration = FileIntegrity.MeasureDuration(primary);
        var archiveDuration = FileIntegrity.MeasureDuration(result.ArchivePath);
        Assert.That(primaryDuration, Is.Not.Null);
        Assert.That(archiveDuration, Is.Not.Null);
        Assert.That(
            Math.Abs((archiveDuration!.Value - primaryDuration!.Value).TotalSeconds),
            Is.LessThan(2.0),
            "the archive mirrors the primary's own length, not the playlist expectation");
    }

    [TestCase("opus")]
    [TestCase("mp3")]
    [TestCase("flac")]
    [TestCase("aac")]
    public void Transcode_KeepsThePrimaryCover(string format)
    {
        if (!MediaToolsAvailable()) Assert.Ignore("ffmpeg and ffprobe are required");

        var primary = MakeFlacWithCover();
        var result = ArchiveCopier.Copy(primary, FreshArchiveDir(), format,
            melodyId: "mel-cover-1", title: "Covered", artist: "Artist",
            album: "Album", trackNumber: 1,
            expectedDuration: TimeSpan.FromSeconds(2));

        Assert.That(result.Ok, Is.True, result.Reason);
        using var archive = TagLib.File.Create(result.ArchivePath);
        Assert.Multiple(() =>
        {
            Assert.That(archive.Tag.Pictures, Has.Length.EqualTo(1),
                "the transcode must carry the primary's embedded cover");
            Assert.That(archive.Tag.Pictures[0].Data.Data, Is.EqualTo(TinyPng()),
                "the picture bytes are the primary's, not a placeholder");
        });
    }

    [Test]
    public void AutoCopy_KeepsThePrimaryCover()
    {
        var primary = MakeFlacWithCover();
        var result = ArchiveCopier.Copy(primary, FreshArchiveDir(), "auto",
            melodyId: null, title: null, artist: null, album: null, trackNumber: null);

        Assert.That(result.Ok, Is.True, result.Reason);
        using var archive = TagLib.File.Create(result.ArchivePath);
        Assert.That(archive.Tag.Pictures, Has.Length.EqualTo(1),
            "a plain copy already carries the picture; the cover pass must not remove it");
    }

    [Test]
    public void MissingPrimary_ReturnsFailureInsteadOfThrowing()
    {
        var archiveDir = FreshArchiveDir();
        var missing = Path.Combine(_dir, "never-existed.wav");

        // No assert.Throws wrapper: the contract is that nothing escapes.
        var result = ArchiveCopier.Copy(missing, archiveDir, "auto",
            melodyId: null, title: null, artist: null, album: null, trackNumber: null);

        Assert.Multiple(() =>
        {
            Assert.That(result.Ok, Is.False, "a missing primary must not report success");
            Assert.That(result.Reason, Is.Not.Null.And.Not.Empty,
                "the failure carries a terse reason for the track warning");
            Assert.That(File.Exists(Path.Combine(archiveDir, "never-existed.wav")), Is.False,
                "nothing is left behind in the archive directory");
        });
    }
}
