using System.Text;
using System.Text.RegularExpressions;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// The pure rules of the playlist domain: quality parsing, sync-mode
/// parsing, the quality wording, the post-download warning, filename
/// slugging, the per-playlist folder names and path resolution, and the
/// source-track to row mapping. No database, no network, no state, so
/// every caller (the store, the snapshots service, the download pipeline
/// and the reconciler) shares one implementation.
/// </summary>
internal static class PlaylistRules
{
    /// <summary>
    /// Maps a playlist's PreferredFormat to the waterfall quality.
    /// "preset:saver" | "preset:high" | "preset:lossless" | "auto" name
    /// the shared presets; a raw container ("mp3", "flac", "opus", "aac")
    /// optionally suffixed with a bitrate ("mp3:192" cap, "mp3:192-320"
    /// band, open bands "-320" / "192-") is the advanced path.
    /// </summary>
    internal static DownloadQuality ParseQuality(string? preferredFormat)
    {
        if (QualityPresets.TryParse(preferredFormat, out var preset))
            return QualityPresets.ToQuality(preset);

        return ParseRawQuality(preferredFormat);
    }

    internal static DownloadQuality ParseRawQuality(string? preferredFormat)
    {
        preferredFormat ??= "auto";
        var parts = preferredFormat.Split(':', 2);
        var format = parts[0].ToLowerInvariant() switch
        {
            "mp3" => AudioFormat.Mp3,
            "flac" => AudioFormat.Flac,
            "opus" => AudioFormat.Opus,
            "aac" => AudioFormat.Aac,
            _ => AudioFormat.Auto,
        };

        if (parts.Length < 2)
            return new DownloadQuality(format);

        // "192" is a cap; "min-max", "-max" and "min-" are bands.
        var range = parts[1].Split('-', 2);
        var min = range.Length == 2 && int.TryParse(range[0], out var lo) && lo > 0 ? lo : (int?)null;
        var max = int.TryParse(range.Length == 2 ? range[1] : range[0], out var hi) && hi > 0 ? hi : (int?)null;
        return new DownloadQuality(format, min, max);
    }

    /// <summary>Human form of a quality request for warnings and logs.</summary>
    internal static string DescribeQuality(DownloadQuality q)
    {
        var container = DedupQuality.RequestedContainer(q);
        var band = (q.MinKbps, q.MaxKbps) switch
        {
            (null, null) => "any bitrate",
            (null, { } max) => $"up to {max} kbps",
            ({ } min, null) => $"{min}+ kbps",
            ({ } min, { } max) => $"{min}-{max} kbps",
        };
        return container is null ? band : $"{container}, {band}";
    }


    /// <summary>Filename-stable slug: lowercase letters/digits, rest to '-'.</summary>
    internal static string Slugify(string name)
    {
        var slug = new StringBuilder();
        foreach (var ch in name.ToLowerInvariant())
            slug.Append(char.IsAsciiLetterOrDigit(ch) ? ch : '-');
        return slug.ToString().Trim('-') is { Length: > 0 } s ? s : "import";
    }

    /// <summary>
    /// Folder name for a playlist's own directory under the music path.
    /// Readable (keeps case and spaces), only characters a filesystem
    /// rejects are replaced, and Windows' reserved device names get a
    /// prefix so a playlist called "aux" cannot break a library scan.
    /// The invalid set is the Windows one everywhere, so a library on a
    /// case- or character-sensitive filesystem still produces names that
    /// survive a copy to Windows.
    /// </summary>
    internal static string FolderNameFor(string? playlistName, string fallback = "playlist")
    {
        var raw = playlistName?.Trim() ?? "";
        if (raw.Length == 0) return fallback;

        var name = new StringBuilder(raw.Length);
        foreach (var ch in raw)
            name.Append(IsInvalidFolderChar(ch) ? '_' : ch);
        var safe = name.ToString().Trim().Trim(' ', '.');
        if (safe.Length == 0) return "playlist";
        if (safe.Length > 100) safe = safe[..100].TrimEnd(' ', '.');
        return ReservedDeviceNames.Contains(safe) ? "_" + safe : safe;
    }

    /// <summary>The union of characters Windows rejects plus control characters.</summary>
    private static bool IsInvalidFolderChar(char ch)
        => ch < ' ' || ch is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*';

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>The persisted playlist folder token.</summary>
    internal const string PlaylistToken = "{playlist}";

    /// <summary>The older token spelling, still accepted in stored paths.</summary>
    internal const string PlaylistNameToken = "{playlist name}";

    /// <summary>True when a path carries either playlist folder token.</summary>
    internal static bool HasPlaylistToken(string? path)
        => path is not null
           && (path.Contains(PlaylistToken, StringComparison.OrdinalIgnoreCase)
               || path.Contains(PlaylistNameToken, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Replaces the playlist folder token with the folder name the download
    /// rules use. Both spellings are accepted so a row written by an older
    /// build resolves the same way.
    /// </summary>
    internal static string ExpandPlaylistToken(string path, string? playlistName)
    {
        if (!HasPlaylistToken(path)) return path;
        var folder = FolderNameFor(playlistName);
        // One pass over the original template: a playlist name that itself
        // contains a token spelling must not be expanded a second time.
        return PlaylistTokenPattern.Replace(path, _ => folder);
    }

    private static readonly Regex PlaylistTokenPattern = new(
        $"{Regex.Escape(PlaylistNameToken)}|{Regex.Escape(PlaylistToken)}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// True when a stored path ends in a double separator. That is the
    /// persisted mark of an explicit folder that happens to equal the
    /// music root, so the resolver must not add the playlist folder again.
    /// </summary>
    internal static bool HasExplicitFolderMarker(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim();
        if (trimmed.Length < 2) return false;
        if (trimmed[^1] is not ('/' or '\\')) return false;
        var beforeLast = trimmed[..^1];
        return beforeLast.EndsWith('/') || beforeLast.EndsWith('\\');
    }

    /// <summary>Trims trailing separators without turning a filesystem root into an empty string.</summary>
    internal static string TrimTrailingSeparators(string path)
    {
        var trimmed = path.Trim();
        var cut = trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (cut.Length > 0) return cut;
        if (trimmed.StartsWith('/')) return "/";
        if (trimmed.StartsWith('\\')) return "\\";
        var root = Path.GetPathRoot(trimmed);
        return string.IsNullOrEmpty(root) ? trimmed : root;
    }

    private static int IndexOfFirstToken(string path)
    {
        var modern = path.IndexOf(PlaylistToken, StringComparison.OrdinalIgnoreCase);
        var legacy = path.IndexOf(PlaylistNameToken, StringComparison.OrdinalIgnoreCase);
        if (modern < 0) return legacy;
        if (legacy < 0) return modern;
        return Math.Min(modern, legacy);
    }

    internal static string ResolveScanLocation(PlaylistEntity playlist, string defaultMusicPath, bool globalPlaylistFolders)
    {
        if (playlist.IsSystemDownloads)
            return ResolvePlaylistFolder(playlist, defaultMusicPath, globalPlaylistFolders);

        var target = playlist.TargetDirectory?.Trim();
        if (!string.IsNullOrWhiteSpace(target) && HasPlaylistToken(target))
        {
            var index = IndexOfFirstToken(target);
            if (index <= 0) return string.Empty;
            return TrimTrailingSeparators(target[..index]);
        }

        var root = string.IsNullOrWhiteSpace(target) ? defaultMusicPath : target;
        return string.IsNullOrWhiteSpace(root) ? string.Empty : TrimTrailingSeparators(root);
    }

    internal static string ResolvePlaylistFolder(PlaylistEntity? playlist, string defaultMusicPath, bool globalPlaylistFolders = true)
    {
        if (playlist is null)
            return ResolveWithPlaylistFolder(null, defaultMusicPath, null, globalPlaylistFolders);

        if (playlist.IsSystemDownloads)
        {
            if (!string.IsNullOrWhiteSpace(playlist.TargetDirectory))
                return TrimTrailingSeparators(playlist.TargetDirectory);
            var dlRoot = TrimTrailingSeparators(defaultMusicPath);
            return dlRoot.Length == 0 ? string.Empty : Path.Combine(dlRoot, FolderNameFor(playlist.Name));
        }

        return ResolvePlaylistFolderWithSubfolder(
            playlist.TargetDirectory, defaultMusicPath, playlist.Name, playlist.UsePlaylistSubfolder);
    }

    internal static string ResolvePlaylistFolderWithSubfolder(
        string? baseDirectory, string defaultMusicPath, string? playlistName, bool usePlaylistSubfolder)
    {
        if (!string.IsNullOrWhiteSpace(baseDirectory))
        {
            var explicitPath = baseDirectory.Trim();
            if (HasPlaylistToken(explicitPath))
                return ExpandPlaylistToken(explicitPath, playlistName);
            if (HasExplicitFolderMarker(explicitPath))
                return TrimTrailingSeparators(explicitPath);
            var trimmed = TrimTrailingSeparators(explicitPath);
            if (trimmed.Length == 0) return string.Empty;
            var folderName = FolderNameFor(playlistName);
            if (!usePlaylistSubfolder
                || string.Equals(Path.GetFileName(trimmed), folderName, StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
            return Path.Combine(trimmed, folderName);
        }
        var root = TrimTrailingSeparators(defaultMusicPath ?? string.Empty);
        if (root.Length == 0) return string.Empty;
        return usePlaylistSubfolder ? Path.Combine(root, FolderNameFor(playlistName)) : root;
    }

    internal static string? ValidatePlaylistFolderWithSubfolder(
        string? baseDirectory, string musicPath, string? playlistName,
        bool usePlaylistSubfolder, bool requireWritable = true)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            return "Enter an absolute folder path.";
        var resolved = ResolvePlaylistFolderWithSubfolder(
            baseDirectory, musicPath, playlistName, usePlaylistSubfolder);
        return ValidateResolvedFolder(resolved, requireWritable);
    }

    /// <summary>
    /// Checks a resolved folder path for validity and writability.
    /// </summary>
    internal static string? ValidateResolvedFolder(string? resolved, bool requireWritable = true)
    {
        if (string.IsNullOrWhiteSpace(resolved))
            return "Enter an absolute folder path.";
        if (!Path.IsPathRooted(resolved))
            return "Use an absolute path. Relative paths are resolved from the container root.";
        if (File.Exists(resolved))
            return "This path is a file, not a folder.";

        var probe = resolved;
        while (!Directory.Exists(probe))
        {
            if (File.Exists(probe))
                return "This path is a file, not a folder.";
            var parent = Path.GetDirectoryName(probe.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(parent) || PathEquals(parent, probe))
                break;
            probe = parent;
        }
        if (!requireWritable) return null;
        if (OperatingSystem.IsWindows() && resolved.StartsWith('/') && probe is "\\" or "/")
            return null;
        if (!Directory.Exists(probe))
            return "This folder cannot be written. Choose another folder or fix its permissions.";

        var probeFile = Path.Combine(probe, $".mb-write-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probeFile, 1, FileOptions.DeleteOnClose)) { }
        }
        catch (Exception)
        {
            return "This folder cannot be written. Choose another folder or fix its permissions.";
        }
        finally
        {
            try { File.Delete(probeFile); } catch { /* DeleteOnClose already did */ }
        }
        return null;
    }

    /// <summary>
    /// Removes the archive root that owns <paramref name="downloadFolder"/> so
    /// primary files stored directly inside one archive root are not treated
    /// as forbidden secondary archive copies, while all other archive roots
    /// remain protected.
    /// </summary>
    internal static IReadOnlyList<string> SecondaryArchiveRoots(
        string? downloadFolder, IEnumerable<string> allArchiveRoots)
    {
        var roots = new List<string>();
        foreach (var root in allArchiveRoots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            if (!string.IsNullOrWhiteSpace(downloadFolder)
                && PathIsUnder(downloadFolder, new[] { root }))
                continue;
            roots.Add(root);
        }
        return roots;
    }

    /// <summary>Removes both token spellings from a stored path.</summary>
    internal static string StripPlaylistToken(string path)
        => path
            .Replace(PlaylistToken, string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(PlaylistNameToken, string.Empty, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The folder a playlist's downloads actually land in. An explicit
    /// folder (anything other than the app-wide music path) is used as it
    /// is, except that a playlist token is expanded first. The app-wide
    /// default counts as "no choice" and gets a subfolder named after the
    /// playlist, so every playlist owns its folder and its dedup links.
    /// Empty when nothing is configured.
    /// </summary>
    internal static string ResolvePlaylistFolder(string? targetDirectory, string defaultMusicPath, string? playlistName,
        bool playlistFolders = true)
        => ResolveWithPlaylistFolder(targetDirectory, defaultMusicPath, playlistName, playlistFolders);

    /// <summary>
    /// The playlist's effective archive folder, same rule as the download
    /// folder: an explicit folder wins, the app-wide archive path gets a
    /// subfolder per playlist. Empty when no archive path is configured.
    /// </summary>
    internal static string ResolveArchiveFolder(string? archiveDirectory, string defaultArchivePath, string? playlistName,
        bool playlistFolders = true)
        => ResolveWithPlaylistFolder(archiveDirectory, defaultArchivePath, playlistName, playlistFolders);

    /// <summary>
    /// The folder an extra archive profile writes when it targets a Jellyfin
    /// style album library: root/AlbumArtist/Album. Missing tags get stable
    /// fallbacks so every track still lands somewhere. A playlist layout
    /// keeps the old per-playlist folder rule.
    /// </summary>
    internal static string ResolveProfileFolder(
        string root, string? layout, string? playlistName, bool playlistFolders,
        string? albumArtist, string? artist, string? album)
    {
        var trimmed = root?.Trim() ?? "";
        if (trimmed.Length == 0) return "";
        if (!string.Equals(layout, ArchiveProfileLayouts.Album, StringComparison.OrdinalIgnoreCase))
            return ResolveWithPlaylistFolder(null, trimmed, playlistName, playlistFolders);

        var artistName = string.IsNullOrWhiteSpace(albumArtist) ? artist : albumArtist;
        return Path.Combine(
            trimmed,
            FolderNameFor(artistName, "Unknown Artist"),
            FolderNameFor(album, "Unknown Album"));
    }

    private static string ResolveWithPlaylistFolder(string? explicitFolder, string defaultRoot, string? playlistName,
        bool playlistFolders)
    {
        if (!string.IsNullOrWhiteSpace(explicitFolder))
        {
            var explicitPath = explicitFolder.Trim();
            if (HasPlaylistToken(explicitPath))
                return ExpandPlaylistToken(explicitPath, playlistName);
            // A double trailing separator is the persisted mark of an
            // explicit path that happens to equal the music root (token
            // removed). A single trailing separator is a legacy row and
            // still means "no choice"; old rows keep their playlist folder.
            if (HasExplicitFolderMarker(explicitPath))
                return TrimTrailingSeparators(explicitPath);
            if (!PathEquals(explicitPath, defaultRoot))
                return explicitPath;
        }
        var root = TrimTrailingSeparators(defaultRoot?.Trim() ?? "");
        if (root.Length == 0) return string.Empty;
        // Sorting off means one flat library: the root itself is the home.
        return playlistFolders ? Path.Combine(root, FolderNameFor(playlistName)) : root;
    }

    /// <summary>
    /// Checks a folder as the storage editor would save it. The resolved
    /// path must be absolute, must not be an existing file, and its nearest
    /// existing parent must accept a write. A missing target may still be
    /// created later; the probe only proves the parent is writable.
    /// </summary>
    internal static string? ValidatePlaylistFolder(string? targetDirectory, string musicPath,
        string? playlistName, bool playlistFolders, bool requireWritable = true)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
            return "Enter an absolute folder path.";
        var resolved = ResolvePlaylistFolder(
            targetDirectory, musicPath, playlistName, playlistFolders);
        return ValidateResolvedFolder(resolved, requireWritable);
    }

    /// <summary>
    /// True when a path lives inside one of the archive roots. Archive
    /// copies must never be adopted or linked as a track's main file.
    /// </summary>
    internal static bool PathIsUnder(string? path, IEnumerable<string> roots)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            // Same semantics as the mover: full-path normalization and the
            // filesystem's own case rules, so a sibling differing only in
            // case is not mistaken for an archive copy on Linux.
            if (FileRelocator.IsUnder(path, root) || FileRelocator.PathsEqual(path, root))
                return true;
        }
        return false;
    }

    /// <summary>Path equality ignoring a trailing separator; case-insensitive on Windows/macOS.</summary>
    internal static bool PathEquals(string? first, string? second)
    {
        if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
        var a = first.Trim().Replace('\\', '/').TrimEnd('/');
        var b = second.Trim().Replace('\\', '/').TrimEnd('/');
        return string.Equals(a, b,
            OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal);
    }

    /// <summary>Base format values shown in the UI dropdown.</summary>
    public static readonly string[] FormatOptions = { "auto", "mp3", "flac", "opus", "aac" };

    /// <summary>Validates a PreferredFormat string ("auto", "preset:saver", "mp3:192", legacy "mp3:192-320").</summary>
    public static bool IsValidFormat(string value)
    {
        if (QualityPresets.IsPreset(value)) return true;
        var parts = value.Split(':', 2);
        if (!FormatOptions.Contains(parts[0].ToLowerInvariant())) return false;
        if (parts.Length == 1) return true;

        var range = parts[1].Split('-', 2);
        foreach (var side in range)
            if (side.Length > 0 && (!int.TryParse(side, out var n) || n <= 0))
                return false;
        return true;
    }

    internal static PlaylistSyncMode ParseSyncMode(string? raw)
        => Enum.TryParse<PlaylistSyncMode>(raw, true, out var mode) ? mode : PlaylistSyncMode.Additive;

    /// <summary>
    /// Which of the tags this action fills are not on the file yet. An
    /// unreadable file throws and the caller counts it as failed.
    /// </summary>
    internal static (bool Album, bool AlbumArtist, bool Lyrics, bool Cover) MissingTags(string path)
    {
        using var file = TagLib.File.Create(path);
        return (string.IsNullOrWhiteSpace(file.Tag.Album),
            file.Tag.AlbumArtists.Length == 0,
            string.IsNullOrWhiteSpace(file.Tag.Lyrics),
            file.Tag.Pictures.Length == 0);
    }

    internal static TrackEntity MapTrack(Track track, Platform platform, string playlistId, int position)
    {
        var externalId = track.PlatformSongID?.ID ?? track.SongID?.ID;
        var songId = track.PlatformSongID ?? track.SongID;
        return new TrackEntity
        {
            // Deterministic per source track: wiping the database and
            // re-adding the same playlist yields the same ids, so the
            // files already on disk keep matching and nothing re-downloads.
            // No native id: import rows hash their metadata (csv:), any
            // other row falls back to the mbh: hash.
            MelodyId = songId is not null
                ? MelodyIds.For(songId)
                : platform == Platform.Unknown
                    ? MelodyIds.ForCsv(track.Artist, track.Title, track.Duration)
                    : MelodyIds.ForUnknown(track.Artist, track.Title, track.Duration),
            ExternalId = externalId,
            ExternalPlatform = platform.ToString(),
            Title = track.Title,
            Artist = track.Artist,
            Album = track.Album,
            AlbumArtist = track.AlbumArtist,
            CoverUrl = track.CoverUrl,
            Lyrics = track.Lyrics,
            Isrc = track.Isrc,
            DurationMs = (long?)track.Duration?.TotalMilliseconds,
            MediaType = track.MediaType.ToString(),
            SourceUrl = track.CurrentTrackLocation?.Path,
            Platform = platform.ToString(),
            Origin = TrackOrigins.Source,
            Position = position,
            DownloadStatus = "pending",
            PlaylistSnapshotId = null,
            CurrentPath = null,
        };
    }

    internal static bool ClearStaleMissingFileWarning(TrackEntity track)
    {
        if (string.IsNullOrWhiteSpace(track.Warning))
            return false;
        if (track.Warning.Contains("file missing on disk", StringComparison.OrdinalIgnoreCase)
            || track.Warning.Contains("the file lived in the archive folder", StringComparison.OrdinalIgnoreCase))
        {
            track.Warning = null;
            return true;
        }
        return false;
    }

    internal static bool ClearStaleLocalQualityWarning(TrackEntity track)
    {
        if (string.IsNullOrWhiteSpace(track.Warning))
            return false;
        if (track.Warning.StartsWith("Local file is ", StringComparison.Ordinal)
            || track.Warning.StartsWith("Local file kept after one upgrade attempt", StringComparison.Ordinal))
        {
            track.Warning = null;
            return true;
        }
        return false;
    }
}
