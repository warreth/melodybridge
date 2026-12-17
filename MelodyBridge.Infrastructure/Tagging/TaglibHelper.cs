using System.Text.RegularExpressions;
using TagLib;

namespace MelodyBridge.Infrastructure.Tagging;

/// <summary>The tag facts one file carries, for adoption and duplicate matching.</summary>
public readonly record struct AudioFileIdentity(
    string? MelodyId,
    string? Title,
    string? Artist,
    TimeSpan? Duration,
    string? Album);

/// <summary>The tags a leftover check matches rows with. Null when the file
/// cannot be opened, so an unreadable file is never treated as unclaimed.</summary>
public sealed record AudioTagFacts(
    string? MelodyId,
    string? Isrc,
    string? RecordingMbid,
    string? Artist,
    string? Title);

public static class TaglibHelper
{
    // Marker format used in the Comment fallback: "MELODY_ID={id}" on its own line.
    private const string MelodyIdField = "MELODY_ID";

    // Matches "MELODY_ID=value" when it appears as the start of a line
    // (multiline), so a marker embedded in a longer comment is found.
    private static readonly Regex CommentMarkerRegex =
        new("^MELODY_ID=([^\\s]+)", RegexOptions.Multiline | RegexOptions.Compiled);

    // Write a MELODY_ID into an ID3v2 TXXX frame (UserTextInformationFrame) for
    // ID3 formats, a Xiph comment field for Ogg/FLAC/Opus, and an idempotent
    // Comment marker fallback for MP4 and anything else.
    public static void WriteMelodyId(string filePath, string melodyId)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            if (string.Equals(ReadMelodyId(file), melodyId, StringComparison.Ordinal))
                return;

            // Path 1: Xiph comment (Ogg Vorbis, Opus, FLAC). Checked first because
            // GetTag(Id3v2, create:true) would fabricate an ID3v2 tag inside FLAC,
            // hijacking the native storage for those formats.
            try
            {
                var xiph = file.GetTag(TagTypes.Xiph, true) as TagLib.Ogg.XiphComment;
                if (xiph != null)
                {
                    xiph.SetField(MelodyIdField, melodyId);
                    file.Save();
                    return;
                }
            }
            catch { }

            // Path 2: ID3v2 TXXX (mp3, and anything else carrying an ID3v2 tag).
            try
            {
                var id3v2 = file.GetTag(TagTypes.Id3v2, true) as TagLib.Id3v2.Tag;
                if (id3v2 != null)
                {
                    var frame = TagLib.Id3v2.UserTextInformationFrame.Get(id3v2, MelodyIdField, true);
                    frame.Text = new[] { melodyId };
                    file.Save();
                    return;
                }
            }
            catch { }

            // Path 3 (fallback, MP4 and others): comment marker. Replace the whole
            // comment with a single marker so rewriting never duplicates or grows.
            var comment = file.Tag.Comment ?? string.Empty;
            var marker = MelodyIdField + "=" + melodyId;
            file.Tag.Comment = CommentMarkerRegex.IsMatch(comment)
                ? CommentMarkerRegex.Replace(comment, marker)
                : marker;
            file.Save();
        }
        catch
        {
            // Non-fatal: tagging failure
        }
    }

    /// <summary>
    /// Writes the recording identifiers a media server and external tools
    /// match on: ISRC and MUSICBRAINZ_TRACKID in the native tag field for
    /// the container, with the comment fallback for MP4 and the rest.
    /// Missing values are left untouched; failures never break a download.
    /// </summary>
    public static void WriteExternalIds(string filePath, string? isrc, string? recordingMbid)
    {
        isrc = CleanId(isrc);
        recordingMbid = CleanId(recordingMbid);
        if (string.IsNullOrWhiteSpace(isrc) && string.IsNullOrWhiteSpace(recordingMbid)) return;
        try
        {
            using var file = TagLib.File.Create(filePath);
            var existingIsrc = ReadExternalId(file, "ISRC");
            var existingMbid = ReadExternalId(file, "MUSICBRAINZ_TRACKID");
            var needIsrc = !string.IsNullOrWhiteSpace(isrc)
                && !string.Equals(existingIsrc, isrc, StringComparison.Ordinal);
            var needMbid = !string.IsNullOrWhiteSpace(recordingMbid)
                && !string.Equals(existingMbid, recordingMbid, StringComparison.Ordinal);
            if (!needIsrc && !needMbid) return;

            var wrote = false;
            try
            {
                var xiph = file.GetTag(TagTypes.Xiph, false) as TagLib.Ogg.XiphComment;
                if (xiph is not null)
                {
                    if (needIsrc) xiph.SetField("ISRC", isrc!);
                    if (needMbid) xiph.SetField("MUSICBRAINZ_TRACKID", recordingMbid!);
                    wrote = true;
                }
            }
            catch { }

            if (!wrote)
            {
                try
                {
                    var id3v2 = file.GetTag(TagTypes.Id3v2, false) as TagLib.Id3v2.Tag;
                    if (id3v2 is not null)
                    {
                        if (needIsrc)
                            TagLib.Id3v2.UserTextInformationFrame.Get(id3v2, "ISRC", true).Text =
                                new[] { isrc! };
                        if (needMbid)
                            TagLib.Id3v2.UserTextInformationFrame.Get(
                                id3v2, "MUSICBRAINZ_TRACKID", true).Text = new[] { recordingMbid! };
                        wrote = true;
                    }
                }
                catch { }
            }

            if (!wrote)
            {
                var lines = (file.Tag.Comment ?? string.Empty)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Where(line => (!needIsrc || !line.StartsWith("ISRC=", StringComparison.Ordinal))
                        && (!needMbid || !line.StartsWith("MUSICBRAINZ_TRACKID=", StringComparison.Ordinal)))
                    .ToList();
                if (needIsrc) lines.Add("ISRC=" + isrc);
                if (needMbid) lines.Add("MUSICBRAINZ_TRACKID=" + recordingMbid);
                file.Tag.Comment = string.Join("\n", lines);
            }

            file.Save();
        }
        catch
        {
            // Non-fatal: tagging failure
        }
    }

    private static string? CleanId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var cleaned = new string(value.Where(character => !char.IsControl(character)).ToArray());
        return cleaned.Trim();
    }

    /// <summary>The ISRC or MusicBrainz field an external tool wrote, read back.</summary>
    public static string? ReadExternalId(string filePath, string field)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            return ReadExternalId(file, field);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The recording identifiers one file carries (MELODY_ID, ISRC and
    /// MUSICBRAINZ_TRACKID), read in a single open for callers that need
    /// all three per file. Same per-field fallbacks as the single reads;
    /// an unreadable file comes back as all nulls.
    /// </summary>
    public static (string? MelodyId, string? Isrc, string? RecordingMbid) ReadRecordingIds(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            return (ReadMelodyId(file), ReadExternalId(file, "ISRC"),
                ReadExternalId(file, "MUSICBRAINZ_TRACKID"));
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static string? ReadExternalId(TagLib.File file, string field)
    {
        try
        {
            var xiph = file.GetTag(TagTypes.Xiph, false) as TagLib.Ogg.XiphComment;
            var fromXiph = xiph?.GetField(field)?.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(fromXiph)) return fromXiph;

            var id3v2 = file.GetTag(TagTypes.Id3v2, false) as TagLib.Id3v2.Tag;
            if (id3v2 is not null)
            {
                var frame = TagLib.Id3v2.UserTextInformationFrame.Get(
                    id3v2, field, false);
                var text = frame?.Text.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }

            var prefix = field + "=";
            return (file.Tag.Comment ?? string.Empty)
                .Split('\n')
                .FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))
                ?[prefix.Length..];
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Writes standard tags. Missing values are left untouched.
    /// Non-fatal: failures are swallowed (tagging must never break a download).
    /// </summary>
    public static void WriteTags(
        string filePath, string? title = null, string? artist = null,
        string? album = null, string? albumArtist = null, uint? track = null,
        uint? year = null, byte[]? coverArt = null, string? lyrics = null)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            var changed = false;
            if (!string.IsNullOrWhiteSpace(title)
                && !string.Equals(file.Tag.Title, title, StringComparison.Ordinal))
            {
                file.Tag.Title = title;
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(artist)
                && !(file.Tag.Performers is { Length: 1 } p && string.Equals(p[0], artist, StringComparison.Ordinal)))
            {
                file.Tag.Performers = new[] { artist };
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(album)
                && !string.Equals(file.Tag.Album, album, StringComparison.Ordinal))
            {
                file.Tag.Album = album;
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(albumArtist)
                && !(file.Tag.AlbumArtists is { Length: 1 } a && string.Equals(a[0], albumArtist, StringComparison.Ordinal)))
            {
                file.Tag.AlbumArtists = new[] { albumArtist };
                changed = true;
            }
            if (track is > 0 && file.Tag.Track != track.Value)
            {
                file.Tag.Track = track.Value;
                changed = true;
            }
            if (year is > 0 && file.Tag.Year != year.Value)
            {
                file.Tag.Year = year.Value;
                changed = true;
            }
            if (coverArt is { Length: > 0 }
                && !(file.Tag.Pictures is { Length: 1 } pics
                     && pics[0].Data?.Data is { } existingBytes
                     && existingBytes.AsSpan().SequenceEqual(coverArt)))
            {
                file.Tag.Pictures = new[] { new TagLib.Picture(coverArt) };
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(lyrics)
                && !string.Equals(file.Tag.Lyrics, lyrics, StringComparison.Ordinal))
            {
                file.Tag.Lyrics = lyrics;
                changed = true;
            }
            if (changed)
                file.Save();
        }
        catch
        {
            // Non-fatal: tagging failure
        }
    }

    /// <summary>
    /// True when the file already carries embedded cover art, so a fetched
    /// cover never overwrites art a plugin already wrote.
    /// </summary>
    public static bool HasPictures(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            return file.Tag.Pictures.Length > 0;
        }
        catch
        {
            // Unreadable file: report "no art" is wrong, but the caller only
            // uses this to decide whether to embed; embedding is harmless.
            return false;
        }
    }

    /// <summary>
    /// The first embedded picture's bytes, or null when the file has none
    /// or cannot be read. Archive transcodes use this to carry the primary's
    /// art into the copy without a second network fetch.
    /// </summary>
    public static byte[]? ReadFirstPicture(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            var pictures = file.Tag.Pictures;
            return pictures.Length > 0 ? pictures[0].Data.Data : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when the file already carries a real title tag (not a filename
    /// stub), so the caller can decide whether to overwrite it.
    /// </summary>
    public static bool HasTitleTag(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            return !string.IsNullOrWhiteSpace(file.Tag.Title);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The tag facts an adoption pass needs, read in one open: the stored
    /// MELODY_ID, the title, the first performer and the audio duration.
    /// A file that cannot be read comes back as an empty identity.
    /// </summary>
    public static AudioFileIdentity ReadIdentity(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            return new AudioFileIdentity(
                ReadMelodyId(file),
                file.Tag.Title,
                file.Tag.FirstPerformer,
                file.Properties?.Duration,
                file.Tag.Album);
        }
        catch
        {
            return default;
        }
    }

    /// <summary>
    /// All tags the leftover check needs, read in one open. Null means the
    /// file could not be opened at all.
    /// </summary>
    public static AudioTagFacts? ReadTagFacts(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            return new AudioTagFacts(
                ReadMelodyId(file),
                ReadExternalId(file, "ISRC"),
                ReadExternalId(file, "MUSICBRAINZ_TRACKID"),
                file.Tag.FirstPerformer ?? file.Tag.FirstAlbumArtist,
                file.Tag.Title);
        }
        catch
        {
            return null;
        }
    }

    public static string? ReadMelodyId(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            return ReadMelodyId(file);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The album and track number a file already carries, read in one open.
    /// A manual download has no track row to take them from, so the file's
    /// own tags are the only source for the {album} and {track} tokens.
    /// An unreadable file, or a track number of zero, comes back as null.
    /// </summary>
    public static (string? Album, int? Track) ReadAlbumAndTrack(string filePath)
    {
        try
        {
            using var file = TagLib.File.Create(filePath);
            var track = file.Tag.Track;
            return (file.Tag.Album, track > 0 ? (int)track : null);
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? ReadMelodyId(TagLib.File file)
    {
        // ID3v2 TXXX
        try
        {
            var id3v2 = file.GetTag(TagTypes.Id3v2) as TagLib.Id3v2.Tag;
            if (id3v2 != null)
            {
                var frame = TagLib.Id3v2.UserTextInformationFrame.Get(id3v2, MelodyIdField, false);
                if (frame != null && frame.Text?.Length > 0)
                    return frame.Text[0];
            }
        }
        catch { }

        // Xiph comment field (Ogg Vorbis/Opus, FLAC)
        try
        {
            var xiph = file.GetTag(TagTypes.Xiph) as TagLib.Ogg.XiphComment;
            var field = xiph?.GetFirstField(MelodyIdField);
            if (!string.IsNullOrEmpty(field))
                return field;
        }
        catch { }

        // Comment marker
        var comment = file.Tag.Comment ?? string.Empty;
        var match = CommentMarkerRegex.Match(comment);
        return match.Success ? match.Groups[1].Value : null;
    }

}
