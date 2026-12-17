using MelodyBridge.Infrastructure.Tagging;

namespace MelodyBridge.Infrastructure.Audio;

/// <summary>Outcome of one archive attempt. Never throws: a failed
/// archive copy is a warning on the track, not a failed download.</summary>
/// <param name="Ok">True when the archive file exists at the target path.</param>
/// <param name="ArchivePath">The path written, or the intended one on failure.</param>
/// <param name="Reason">Terse failure or unverified reason; null when the
/// copy is verified.</param>
/// <param name="Unverified">True when the copy exists but ffprobe could not
/// check it. The caller keeps the file and records the warning.</param>
public record ArchiveResult(
    bool Ok, string ArchivePath, string? Reason, bool Unverified = false,
    bool CopiedWithoutUpscale = false);

/// <summary>
/// Produces the secondary archive copy of an already downloaded track:
/// a plain copy when the archive format is Auto, or one local
/// ffmpeg transcode into the requested container. One internet download,
/// two library files. Every failure (missing ffmpeg, full disk, bad
/// target path) degrades to a track warning; the primary file is never
/// touched and never at risk.
/// </summary>
public static class ArchiveCopier
{
    /// <summary>The formats the UI offers as presets. Any other value is a
    /// custom container extension ffmpeg has to understand.</summary>
    private static readonly HashSet<string> PresetFormats =
        new(StringComparer.OrdinalIgnoreCase) { "auto", "opus", "flac", "mp3", "aac" };

    /// <summary>True for the named presets, including auto. Custom container
    /// names return false so the UI can show its text field.</summary>
    public static bool IsPresetFormat(string? format)
    {
        var normalized = NormalizeFormat(format);
        return PresetFormats.Contains(normalized);
    }

    /// <summary>Trimmed lower-case format, with a leading dot removed. Empty
    /// becomes auto, the plain copy. A custom format may name a
    /// codec after a colon ("m4a:alac").</summary>
    public static string NormalizeFormat(string? format)
    {
        var normalized = format?.Trim().TrimStart('.').ToLowerInvariant() ?? "";
        return normalized.Length == 0 ? "auto" : normalized;
    }

    /// <summary>
    /// A parsed archive format: the container extension, an optional codec
    /// and an optional bitrate. The colon syntax accepts either order:
    /// "opus:128" (bitrate), "m4a:alac" (codec), "m4a:alac:192" (both).
    /// </summary>
    public sealed record ArchiveFormatSpec(string Container, string? Codec, int? BitrateKbps);

    /// <summary>
    /// A short human label for a stored archive format: what a profile row
    /// shows. One wording for every page that lists formats.
    /// </summary>
    public static string DescribeFormat(string? format)
    {
        var spec = ParseFormat(format);
        return spec.Container switch
        {
            "auto" => "Auto (same file)",
            "flac" => "FLAC lossless",
            // The container names are acronyms: Opus is a word, the rest
            // are spelled in capitals.
            "opus" => $"Opus {spec.BitrateKbps ?? DefaultBitrateKbps(spec.Container)} kbps",
            "mp3" or "aac" =>
                $"{spec.Container.ToUpperInvariant()} "
                + $"{spec.BitrateKbps ?? DefaultBitrateKbps(spec.Container)} kbps",
            _ => spec.Container
                + (spec.Codec is { Length: > 0 } ? " / " + spec.Codec : "")
                + (spec.BitrateKbps is { } rate ? $" / {rate} kbps" : ""),
        };
    }

    /// <summary>The bitrate a container uses when a format names none.</summary>
    public static int DefaultBitrateKbps(string container) => container switch
    {
        "opus" => 128,
        "mp3" => 256,
        "aac" => 192,
        _ => 128,
    };

    /// <summary>The format options the editor offers, as value and label.</summary>
    public static readonly (string Value, string Label)[] FormatOptions =
    [
        ("auto", "Auto: copy the downloaded file as-is"),
        ("opus", "Opus: small and efficient (128k)"),
        ("opus:192", "Opus: higher quality (192k)"),
        ("flac", "FLAC: lossless (level 5)"),
        ("mp3", "MP3: widely compatible (256k)"),
        ("mp3:128", "MP3: compact (128k)"),
        ("mp3:160", "MP3: balanced (160k)"),
        ("mp3:320", "MP3: high quality (320k)"),
        ("aac", "AAC: small and modern (192k)"),
        ("aac:256", "AAC: higher quality (256k)"),
        ("custom", "Custom container..."),
    ];

    public static ArchiveFormatSpec ParseFormat(string? format)
    {
        var normalized = NormalizeFormat(format);
        var parts = normalized.Split(':', StringSplitOptions.TrimEntries);
        var container = parts[0];
        string? codec = null;
        int? bitrate = null;
        for (var i = 1; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length == 0) continue;
            if (part.All(char.IsDigit) && int.TryParse(part, out var parsed))
                bitrate = parsed;
            else
                codec = part;
        }
        return new ArchiveFormatSpec(container, codec, bitrate);
    }

    /// <summary>
    /// The path a copy lands on: the primary's filename in the archive
    /// folder, with the archive format's extension. Callers that need to
    /// know where a copy would go (to check that the name is free)
    /// use this, so the check and the write always agree.
    /// </summary>
    public static string TargetPath(string primaryPath, string archiveDirectory, string? archiveFormat)
        => Path.Combine(archiveDirectory, BuildTargetName(primaryPath, archiveFormat));

    /// <summary>
    /// Resolves the actual output path including direct-copy no-upscale
    /// fallback, so callers compute locks, collisions, and up-to-date
    /// checks against the real extension Copy writes.
    /// </summary>
    public static string EffectiveTargetPath(string primaryPath, string archiveDirectory, string? archiveFormat)
    {
        var effectiveFormat = File.Exists(primaryPath)
            && ShouldCopyDirectlyInsteadOfTranscode(primaryPath, archiveFormat, out _)
            ? "auto"
            : archiveFormat;
        return TargetPath(primaryPath, archiveDirectory, effectiveFormat);
    }

    /// <summary>
    /// The preferred name first, then numbered variants that the filesystem
    /// keeps apart: "Song.opus", "Song (2).opus", "Song (3).opus". A flat
    /// archive folder gives two different songs the same name; the second
    /// one takes the next number instead of being refused forever.
    /// </summary>
    public static IEnumerable<string> TargetVariants(string targetPath, int limit = 100)
    {
        yield return targetPath;
        var directory = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrEmpty(directory)) yield break;
        var baseName = Path.GetFileNameWithoutExtension(targetPath);
        var extension = Path.GetExtension(targetPath);
        for (var i = 2; i <= limit; i++)
            yield return Path.Combine(directory, $"{baseName} ({i}){extension}");
    }

    /// <summary>
    /// Copies or transcodes <paramref name="primaryPath"/> into
    /// <paramref name="archiveDirectory"/> using the container implied by
    /// <paramref name="archiveFormat"/> ("auto" copies the file as-is).
    /// The output keeps the primary's filename with the archive format's
    /// extension, so re-runs replace instead of duplicate.
    /// </summary>
    /// <param name="melodyId">Written into the archive copy when the
    /// transcode dropped the MELODY_ID tag, same rule as the primary path.</param>
    /// <param name="title">Passed to the tag rewrite when it must run.</param>
    /// <param name="artist">Passed to the tag rewrite when it must run.</param>
    /// <param name="album">Passed to the tag rewrite when it must run.</param>
    /// <param name="expectedDuration">The primary's advertised length, used
    /// for the transcode timeout when it is known.</param>
    /// <param name="targetPath">The exact file to write. The caller picks it
    /// (see <see cref="TargetVariants"/>) so a flat archive folder can give
    /// two songs the same name without one overwriting the other.</param>
    public static ArchiveResult Copy(
        string primaryPath,
        string archiveDirectory,
        string? archiveFormat,
        string? melodyId,
        string? title,
        string? artist,
        string? album,
        uint? trackNumber,
        TimeSpan? expectedDuration = null,
        string? targetPath = null,
        string? albumArtist = null,
        string? lyrics = null,
        string? isrc = null,
        string? recordingMbid = null)
    {
        var copyDirectly = ShouldCopyDirectlyInsteadOfTranscode(primaryPath, archiveFormat, out var directCopyNote);
        var effectiveFormat = copyDirectly ? "auto" : archiveFormat;
        if (targetPath is not null && copyDirectly)
        {
            var primaryExt = Path.GetExtension(primaryPath);
            if (!string.IsNullOrEmpty(primaryExt)
                && !string.Equals(Path.GetExtension(targetPath), primaryExt, StringComparison.OrdinalIgnoreCase))
            {
                targetPath = Path.ChangeExtension(targetPath, primaryExt);
            }
        }
        var targetName = Path.GetFileName(targetPath) ?? BuildTargetName(primaryPath, effectiveFormat);
        targetPath ??= TargetPath(primaryPath, archiveDirectory, effectiveFormat);

        // Copying a file onto itself destroys it: File.Copy fails, the
        // failure cleanup below would delete the target, and the target
        // is the primary download. Refuse before touching anything and
        // let the track warning name the fix.
        if (PathsEqual(primaryPath, targetPath))
        {
            return new(false, targetPath,
                "archive directory is the same as the download directory; set a different archive folder");
        }

        try
        {
            Directory.CreateDirectory(archiveDirectory);

            // Build under a unique temp name that keeps the target's
            // extension (ffmpeg infers the muxer from it) and move it over
            // the target only when everything succeeded. The old archive
            // stays in place on any failure, and the rename replaces the
            // directory entry instead of truncating the inode a hardlinked
            // twin still points at.
            var tempPath = Path.Combine(archiveDirectory,
                Path.GetFileNameWithoutExtension(targetName)
                + ".mb-tmp-" + Guid.NewGuid().ToString("N")
                + Path.GetExtension(targetName));
            string? unverified = null;
            try
            {
                if (string.IsNullOrWhiteSpace(effectiveFormat)
                    || effectiveFormat.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
                {
                    // Auto archive or direct no-upscale copy: plain copy,
                    // preserving original quality and tags.
                    File.Copy(primaryPath, tempPath, overwrite: false);
                }
                else
                {
                    var ffmpeg = FindFfmpeg();
                    if (ffmpeg is null)
                        return new(false, targetPath, "ffmpeg not found on this host");

                    var args = BuildArgs(primaryPath, tempPath, effectiveFormat);
                    var (exit, _, stderr) = Run(ffmpeg, args,
                        expectedDuration is { } d ? (int)d.TotalMilliseconds + 30000 : 120000);

                    if (exit != 0)
                        return new(false, targetPath, $"ffmpeg exited {exit}: {Truncate(stderr, 300)}");

                    // The file must exist and be parseable, exactly like the
                    // primary's integrity gate. A zero-byte or corrupt output
                    // is removed so the next run starts clean.
                    if (!File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
                        return new(false, targetPath, "ffmpeg produced no output");

                    // The archive mirrors the primary, so the primary's own
                    // measured length is the yardstick, never the playlist's
                    // expectation: a flagged wrong-length file must still get
                    // its archive copy, while a silently truncated transcode
                    // is caught. The tight window allows codec padding; only
                    // unreadable output counts as corrupt.
                    var primaryDuration = FileIntegrity.MeasureDuration(primaryPath);
                    var tolerance = primaryDuration is { } source
                        ? TimeSpan.FromSeconds(Math.Max(2, source.TotalSeconds * 0.02))
                        : (TimeSpan?)null;
                    var integrity = FileIntegrity.Check(tempPath, primaryDuration, tolerance);
                    // A missing or failed ffprobe is not proof that the
                    // copy is broken: keep it and say it was not checked.
                    if (!integrity.Ok)
                    {
                        if (integrity.ToolMissing || integrity.ToolFailed)
                        {
                            unverified = $"could not verify the transcode: {integrity.Reason}";
                        }
                        else
                        {
                            return new(false, targetPath,
                                integrity.Issue == IntegrityIssue.Corrupt
                                    ? $"archive transcode looks corrupt: {integrity.Reason}"
                                    : $"archive transcode does not match the source: {integrity.Reason}");
                        }
                    }
                }

                // Metadata handover: ffmpeg keeps Vorbis and ID3 tags in
                // most conversions, but a container switch can drop them.
                // Ensure MELODY_ID plus AlbumArtist, Lyrics, ISRC, and MBID
                // always survive in the archive copy.
                var (srcAlbumArtist, srcLyrics, srcIsrc, srcMbid) = ReadPreservedMetadata(
                    primaryPath, albumArtist, lyrics, isrc, recordingMbid);
                if (!string.IsNullOrEmpty(melodyId)
                    && TaglibHelper.ReadMelodyId(tempPath) != melodyId)
                {
                    TaglibHelper.WriteTags(
                        tempPath, title, artist, album, albumArtist: srcAlbumArtist,
                        track: trackNumber, lyrics: srcLyrics);
                    TaglibHelper.WriteMelodyId(tempPath, melodyId);
                }
                else if (!string.IsNullOrWhiteSpace(srcAlbumArtist) || !string.IsNullOrWhiteSpace(srcLyrics))
                {
                    TaglibHelper.WriteTags(tempPath, albumArtist: srcAlbumArtist, lyrics: srcLyrics);
                }
                TaglibHelper.WriteExternalIds(tempPath, srcIsrc, srcMbid);

                // ffmpeg -vn deliberately drops the attached picture, so a
                // transcode would otherwise lose the cover. TagLib writes it
                // into the target container after the fact, which keeps the
                // audio bytes and every other metadata field untouched.
                if (!TaglibHelper.HasPictures(tempPath))
                {
                    var cover = TaglibHelper.ReadFirstPicture(primaryPath);
                    if (cover is { Length: > 0 })
                        TaglibHelper.WriteTags(tempPath, coverArt: cover);
                }

                File.Move(tempPath, targetPath, overwrite: true);
                var note = unverified ?? directCopyNote;
                return new(true, targetPath, note, Unverified: unverified is not null,
                    CopiedWithoutUpscale: copyDirectly && unverified is null);
            }
            finally
            {
                // A failed attempt leaves no partial file behind; on success
                // the move already consumed the temp name.
                TryDelete(tempPath);
            }
        }
        catch (Exception ex)
        {
            return new(false, targetPath, Truncate(ex.Message, 300));
        }
    }

    /// <summary>
    /// Returns true when transcoding would fake-upscale lossy audio to lossless
    /// or inflate/re-encode the same lossy codec at the same or higher bitrate.
    /// In those cases the original file is copied directly instead.
    /// </summary>
    public static bool ShouldCopyDirectlyInsteadOfTranscode(
        string primaryPath, string? archiveFormat, out string? note)
    {
        note = null;
        var spec = ParseFormat(archiveFormat);
        if (spec.Container == "auto") return false;

        var probed = AudioFactsProbe.Probe(primaryPath);
        var ext = Path.GetExtension(primaryPath).TrimStart('.').ToLowerInvariant();
        var primaryCodec = CanonicalCodec(probed.Codec, ext);
        if (string.IsNullOrEmpty(primaryCodec)) return false;

        var primaryIsLossy = IsLossyCodec(primaryCodec);
        var targetIsLossless = IsLosslessTarget(spec);
        var sourceKbps = probed.BitrateKbps ?? BitrateProbe.MeasureKbps(primaryPath);

        if (primaryIsLossy && targetIsLossless)
        {
            var srcLabel = FormatSourceLabel(primaryCodec, sourceKbps);
            note = $"Copied original {srcLabel} file without upscaling to {DescribeFormat(archiveFormat)}.";
            return true;
        }

        if (primaryIsLossy && string.Equals(primaryCodec, CanonicalTargetCodec(spec), StringComparison.OrdinalIgnoreCase))
        {
            var targetKbps = spec.BitrateKbps ?? DefaultBitrateKbps(spec.Container);
            if (sourceKbps is > 0 && targetKbps >= sourceKbps)
            {
                var srcLabel = FormatSourceLabel(primaryCodec, sourceKbps);
                note = $"Copied original {srcLabel} file directly instead of re-encoding.";
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Compares a playlist's download quality against an archive's target format
    /// and reports whether saving to that archive would provide no extra quality.
    /// </summary>
    public static bool IsPlaylistLowerThanArchive(
        string? playlistQuality, string? archiveFormat,
        out string playlistLabel, out string archiveLabel)
    {
        playlistLabel = string.Empty;
        archiveLabel = string.Empty;
        if (string.IsNullOrWhiteSpace(playlistQuality) || string.IsNullOrWhiteSpace(archiveFormat))
            return false;
        var archSpec = ParseFormat(archiveFormat);
        if (archSpec.Container == "auto") return false;

        var quality = Core.QualityPresets.TryParse(playlistQuality, out var preset)
            ? Core.QualityPresets.ToQuality(preset)
            : ParsePlaylistQualityLoose(playlistQuality);

        archiveLabel = DescribeFormat(archiveFormat);
        var targetLossless = IsLosslessTarget(archSpec);
        if (quality.Format == Core.AudioFormat.Flac)
            return false;

        var playlistIsLossyOnly = quality.Format is Core.AudioFormat.Mp3 or Core.AudioFormat.Opus or Core.AudioFormat.Aac
            || quality.MaxKbps is > 0 and <= 320;
        if (!playlistIsLossyOnly) return false;

        if (targetLossless)
        {
            playlistLabel = Core.QualityPresets.LabelFor(playlistQuality);
            return true;
        }

        var playlistMax = quality.MaxKbps;
        var targetKbps = archSpec.BitrateKbps ?? DefaultBitrateKbps(archSpec.Container);
        if (playlistMax is > 0 && targetKbps > playlistMax)
        {
            playlistLabel = Core.QualityPresets.LabelFor(playlistQuality);
            return true;
        }
        return false;
    }

    private static Core.DownloadQuality ParsePlaylistQualityLoose(string value)
    {
        var parts = value.Split(':', 2);
        var fmt = parts[0].Trim().ToLowerInvariant() switch
        {
            "mp3" => Core.AudioFormat.Mp3,
            "flac" => Core.AudioFormat.Flac,
            "opus" => Core.AudioFormat.Opus,
            "aac" or "m4a" => Core.AudioFormat.Aac,
            _ => Core.AudioFormat.Auto,
        };
        if (parts.Length < 2) return new Core.DownloadQuality(fmt);
        var range = parts[1].Split('-', 2);
        var min = range.Length == 2 && int.TryParse(range[0], out var lo) && lo > 0 ? lo : (int?)null;
        var max = int.TryParse(range.Length == 2 ? range[1] : range[0], out var hi) && hi > 0 ? hi : (int?)null;
        return new Core.DownloadQuality(fmt, min, max);
    }

    private static (string? AlbumArtist, string? Lyrics, string? Isrc, string? RecordingMbid) ReadPreservedMetadata(
        string primaryPath, string? albumArtist, string? lyrics, string? isrc, string? recordingMbid)
    {
        try
        {
            using var file = TagLib.File.Create(primaryPath);
            albumArtist ??= file.Tag.FirstAlbumArtist;
            lyrics ??= file.Tag.Lyrics;
        }
        catch { /* best effort */ }
        isrc ??= TaglibHelper.ReadExternalId(primaryPath, "ISRC");
        recordingMbid ??= TaglibHelper.ReadExternalId(primaryPath, "MUSICBRAINZ_TRACKID");
        return (albumArtist, lyrics, isrc, recordingMbid);
    }

    private static string CanonicalCodec(string? probedCodec, string ext)
    {
        var raw = (probedCodec ?? ext).Trim().ToLowerInvariant();
        return raw switch
        {
            "mp3" or "mpeg" or "mpeg3" => "mp3",
            "opus" => "opus",
            "vorbis" or "ogg" => "vorbis",
            "aac" or "m4a" or "mp4a" => "aac",
            "flac" => "flac",
            "alac" => "alac",
            "wav" or "pcm_s16le" or "pcm_s24le" or "pcm_s32le" => "wav",
            "aiff" => "aiff",
            _ => raw,
        };
    }

    private static string CanonicalTargetCodec(ArchiveFormatSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(spec.Codec))
        {
            return spec.Codec.ToLowerInvariant() switch
            {
                "libopus" or "opus" => "opus",
                "libmp3lame" or "mp3" => "mp3",
                "aac" => "aac",
                "flac" => "flac",
                "alac" => "alac",
                var other => other,
            };
        }
        return CanonicalCodec(null, spec.Container);
    }

    private static bool IsLossyCodec(string codec)
        => codec is "mp3" or "opus" or "aac" or "vorbis" or "wma";

    private static bool IsLosslessTarget(ArchiveFormatSpec spec)
        => spec.Container is "flac" or "wav" or "aiff"
           || string.Equals(spec.Codec, "alac", StringComparison.OrdinalIgnoreCase)
           || string.Equals(spec.Codec, "flac", StringComparison.OrdinalIgnoreCase);

    private static string FormatSourceLabel(string codec, int? kbps)
    {
        var name = codec switch
        {
            "opus" => "Opus",
            "mp3" => "MP3",
            "aac" => "AAC",
            "vorbis" => "Vorbis",
            _ => codec.ToUpperInvariant(),
        };
        return kbps is > 0 ? $"{name} {kbps} kbps" : name;
    }

    /// <summary>
    /// ffmpeg arguments per container. FLAC and Opus carry cover art and
    /// text in Vorbis comments; -map_metadata 0 keeps them across the
    /// transcode. mp3 keeps ID3v2 the same way. Arguments travel as a
    /// list, so paths with spaces stay single arguments.
    /// </summary>
    private static List<string> BuildArgs(string primaryPath, string targetPath, string archiveFormat)
    {
        var args = new List<string>
        {
            "-nostdin", "-y", "-i", primaryPath, "-map_metadata", "0", "-vn",
        };
        var spec = ParseFormat(archiveFormat);
        void AddBitrate(int fallback)
        {
            var kbps = spec.BitrateKbps ?? fallback;
            args.AddRange(new[] { "-b:a", $"{kbps}k" });
        }

        switch (spec.Container)
        {
            case "opus":
                args.AddRange(new[] { "-c:a", spec.Codec ?? "libopus" });
                AddBitrate(128);
                break;
            case "flac":
                args.AddRange(new[] { "-c:a", spec.Codec ?? "flac", "-compression_level", "5" });
                break;
            case "mp3":
                args.AddRange(new[] { "-c:a", spec.Codec ?? "libmp3lame" });
                AddBitrate(256);
                break;
            case "aac":
                args.AddRange(new[] { "-c:a", spec.Codec ?? "aac" });
                AddBitrate(192);
                break;
            // Custom container: an explicit codec wins; without one ffmpeg
            // picks the container's default. A bitrate is passed when set.
            default:
                if (spec.Codec is not null) args.AddRange(new[] { "-c:a", spec.Codec });
                if (spec.BitrateKbps is > 0) args.AddRange(new[] { "-b:a", $"{spec.BitrateKbps}k" });
                break;
        }
        args.Add(targetPath);
        return args;
    }

    /// <summary>
    /// Same filename as the primary, extension of the archive format
    /// (Auto keeps the primary's). Deterministic: a re-run replaces.
    /// </summary>
    private static string BuildTargetName(string primaryPath, string? archiveFormat)
        => Path.GetFileNameWithoutExtension(primaryPath) + TargetExtension(primaryPath, archiveFormat);

    /// <summary>
    /// The extension an archive copy lands with: the format's (AAC lands
    /// as .m4a), or the primary's own for Auto. Callers outside the copier
    /// use it to tell whether an existing archive file already matches
    /// this playlist's configured format.
    /// </summary>
    public static string TargetExtension(string primaryPath, string? archiveFormat)
    {
        var container = ParseFormat(archiveFormat).Container;
        return container == "auto"
            ? Path.GetExtension(primaryPath)
            : container == "aac" ? ".m4a" : "." + container;
    }

    /// <summary>
    /// True when two archive formats would write the same file name for
    /// the same primary. A shared folder is only safe when the extensions
    /// differ; Auto is a wildcard because it keeps the primary's extension.
    /// </summary>
    public static bool ExtensionsMayCollide(string? first, string? second)
    {
        var a = ParseFormat(first).Container;
        var b = ParseFormat(second).Container;
        if (a == "auto" || b == "auto") return true;
        return string.Equals(
            TargetExtension("primary.flac", first),
            TargetExtension("primary.flac", second),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>ffmpeg path on this host, mirroring FindFfprobe's discovery.</summary>
    public static string? FindFfmpeg() => SpectrumAnalyzer.FindBinary("ffmpeg");

    private static (int exit, string stdout, string stderr) Run(
        string ffmpeg, IReadOnlyList<string> args, int timeoutMs)
    {
        var result = ToolProcessRunner.Run(ffmpeg, args, timeoutMs);
        return result.TimedOut
            ? (-1, string.Empty, "ffmpeg timed out")
            : (result.ExitCode, result.Stdout, result.Stderr);
    }

    /// <summary>Full-path comparison; case-insensitive on Windows/macOS-style filesystems.</summary>
    private static bool PathsEqual(string first, string second)
    {
        var a = Path.GetFullPath(first);
        var b = Path.GetFullPath(second);
        return string.Equals(a, b,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    private static string Truncate(string value, int max)
        => string.IsNullOrEmpty(value) ? "" : value.Length <= max ? value : value[..max];
}
