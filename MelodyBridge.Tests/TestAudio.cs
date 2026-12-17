namespace MelodyBridge.Tests;

/// <summary>
/// A minimal but valid MP3 (empty ID3v2.3 header + silence frames,
/// MPEG-1 Layer III 128 kbps 44.1 kHz) for downloader stubs. The
/// download pipeline ffprobes every finished file, so test files must
/// be real audio or they fail the integrity gate.
/// </summary>
public static class TestAudio
{
    public static byte[] MinimalMp3()
    {
        var id3Header = new byte[]
        {
            0x49, 0x44, 0x33, 0x03, 0x00, 0x00, // "ID3" v2.3, no flags
            0x00, 0x00, 0x00, 0x00,             // tag size = 0 (syncsafe)
        };
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;

        var fileBytes = new byte[id3Header.Length + frame.Length * 40];
        id3Header.CopyTo(fileBytes, 0);
        for (var i = 0; i < 40; i++)
            frame.CopyTo(fileBytes, id3Header.Length + frame.Length * i);
        return fileBytes;
    }

    /// <summary>
    /// A minimal valid FLAC (STREAMINFO + silence frames, 44.1 kHz mono)
    /// that passes AudioSignature, TagLib#, and ffprobe integrity checks.
    /// </summary>
    public static byte[] MinimalFlac()
        => Convert.FromBase64String(
            "ZkxhQ4AAACIEAAQAAAALAAAMCsRA8AAACJ1Rbz+oPZd9RMBQ4p5aHzQQ//ipCABQAAAAA5//+KkIAVcAAABv5//4aQgCnOoAAADFrw==");

    /// <summary>
    /// A real one second opus-in-webm on disk. WebM tags are not writable,
    /// which makes it the fixture for "the file cannot carry its id".
    /// </summary>
    public static void WriteWebm(string path)
    {
        var ffmpeg = MelodyBridge.Infrastructure.Audio.SpectrumAnalyzer.FindBinary("ffmpeg");
        if (ffmpeg is null) throw new InvalidOperationException("ffmpeg is required for a webm fixture");
        if (!HasEncoder(ffmpeg, "libopus"))
            Assert.Ignore("this ffmpeg has no libopus encoder, so it cannot make the webm fixture");
        var info = new System.Diagnostics.ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
                 {
                     "-y", "-v", "error", "-f", "lavfi", "-i",
                     "anullsrc=r=48000:cl=mono", "-t", "1", "-c:a", "libopus", path,
                 })
        {
            info.ArgumentList.Add(argument);
        }
        using var proc = System.Diagnostics.Process.Start(info)!;
        proc.WaitForExit(30000);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException("the webm fixture did not encode");
    }

    /// <summary>True when this ffmpeg build lists the encoder.</summary>
    private static bool HasEncoder(string ffmpeg, string name)
    {
        var info = new System.Diagnostics.ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("-hide_banner");
        info.ArgumentList.Add("-encoders");
        using var proc = System.Diagnostics.Process.Start(info)!;
        var output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(10000);
        return output.Contains(name, StringComparison.Ordinal);
    }
}
