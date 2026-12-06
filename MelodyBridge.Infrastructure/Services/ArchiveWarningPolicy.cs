using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Resolves which archive destinations are active for a playlist and strips or
/// clears archive warnings whose destination (default archive or a named
/// archive profile) is disabled or not selected.
/// </summary>
public static class ArchiveWarningPolicy
{
    private const string ProfileFailedPrefix = "archive copy failed (";
    private const string ProfileUnverifiedPrefix = "archive copy unverified (";

    public static bool IsDefaultArchiveActive(
        bool isSystemDownloads,
        bool archiveEnabled,
        string? archiveDirectory,
        string? archiveProfileIds,
        string? globalArchivePath)
    {
        var selection = PlaylistArchiveSelection.Parse(archiveProfileIds);
        if (selection is null)
        {
            if (isSystemDownloads || !archiveEnabled) return false;
            return !string.IsNullOrWhiteSpace(archiveDirectory)
                || !string.IsNullOrWhiteSpace(globalArchivePath);
        }

        var legacySelected = selection.Contains(
            PlaylistArchiveSelection.LegacyId, StringComparer.Ordinal);
        var defaultSelected = selection.Contains(
            PlaylistArchiveSelection.DefaultId, StringComparer.Ordinal);
        if (legacySelected && (!string.IsNullOrWhiteSpace(archiveDirectory)
                || !string.IsNullOrWhiteSpace(globalArchivePath)))
        {
            return true;
        }
        return defaultSelected && !string.IsNullOrWhiteSpace(globalArchivePath);
    }

    public static HashSet<string> ActiveProfileNames(
        bool isSystemDownloads,
        string? downloadsManagedConnectionId,
        bool archiveEnabled,
        string? archiveProfileIds,
        IReadOnlyList<ArchiveProfileEntity> profiles)
    {
        var selection = PlaylistArchiveSelection.Parse(archiveProfileIds);
        var wantedOwner = !string.IsNullOrWhiteSpace(downloadsManagedConnectionId)
            ? "jellyfin:" + downloadsManagedConnectionId
            : null;
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            if (!profile.Enabled) continue;
            if (isSystemDownloads)
            {
                if (profile.ManagedBy is not null)
                {
                    if (wantedOwner is null
                        || !string.Equals(profile.ManagedBy, wantedOwner, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (selection is null || profile.AlwaysInclude
                        || selection.Contains(profile.Id, StringComparer.Ordinal))
                    {
                        active.Add(profile.Name);
                    }
                    continue;
                }

                if (selection is not null
                    && (profile.AlwaysInclude
                        || selection.Contains(profile.Id, StringComparer.Ordinal)))
                {
                    active.Add(profile.Name);
                }
                continue;
            }

            if (selection is null)
            {
                if (profile.AlwaysInclude || archiveEnabled)
                    active.Add(profile.Name);
            }
            else if (profile.AlwaysInclude
                || selection.Contains(profile.Id, StringComparer.Ordinal))
            {
                active.Add(profile.Name);
            }
        }
        return active;
    }

    public static string? StripDisabledArchiveWarnings(
        string? warning,
        PlaylistEntity? playlist,
        string? globalArchivePath,
        IReadOnlyList<ArchiveProfileEntity> profiles)
    {
        if (playlist is null || string.IsNullOrWhiteSpace(warning))
            return string.IsNullOrWhiteSpace(warning) ? null : warning;

        return StripDisabledArchiveWarnings(
            warning,
            playlist.IsSystemDownloads,
            playlist.DownloadsManagedConnectionId,
            playlist.ArchiveEnabled,
            playlist.ArchiveDirectory,
            playlist.ArchiveProfileIds,
            globalArchivePath,
            profiles);
    }

    public static string? StripDisabledArchiveWarnings(
        string? warning,
        bool isSystemDownloads,
        string? downloadsManagedConnectionId,
        bool archiveEnabled,
        string? archiveDirectory,
        string? archiveProfileIds,
        string? globalArchivePath,
        IReadOnlyList<ArchiveProfileEntity> profiles)
    {
        if (string.IsNullOrWhiteSpace(warning)) return null;

        var defaultActive = IsDefaultArchiveActive(
            isSystemDownloads, archiveEnabled, archiveDirectory,
            archiveProfileIds, globalArchivePath);
        var activeNames = ActiveProfileNames(
            isSystemDownloads, downloadsManagedConnectionId, archiveEnabled,
            archiveProfileIds, profiles);
        var knownNames = profiles
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
        var hasExplicitSelection = PlaylistArchiveSelection.Parse(archiveProfileIds) is not null;

        var parts = warning.Split(';',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var kept = new List<string>(parts.Length);
        var lastWasStrippedArchive = false;

        foreach (var part in parts)
        {
            if (lastWasStrippedArchive
                && string.Equals(part, "the folder holds too many songs with this name",
                    StringComparison.OrdinalIgnoreCase))
            {
                lastWasStrippedArchive = false;
                continue;
            }
            lastWasStrippedArchive = false;

            if (TryExtractProfileName(part, out var profileName))
            {
                var keepProfile = activeNames.Contains(profileName)
                    || (!isSystemDownloads && archiveEnabled && !hasExplicitSelection
                        && !knownNames.Contains(profileName));
                if (keepProfile)
                    kept.Add(part);
                else
                    lastWasStrippedArchive = true;
                continue;
            }

            if (IsDefaultArchiveSegment(part))
            {
                if (defaultActive)
                    kept.Add(part);
                else
                    lastWasStrippedArchive = true;
                continue;
            }

            kept.Add(part);
        }

        return kept.Count == 0 ? null : string.Join("; ", kept);
    }

    public static async Task ClearDisabledArchiveWarningsAsync(
        MelodyBridgeDbContext db,
        string? globalArchivePath,
        string? playlistId = null,
        CancellationToken ct = default)
    {
        var profiles = await db.ArchiveProfiles.AsNoTracking().ToListAsync(ct);
        IQueryable<PlaylistEntity> playlistQuery = db.Playlists;
        if (!string.IsNullOrWhiteSpace(playlistId))
            playlistQuery = playlistQuery.Where(p => p.Id == playlistId);
        var playlists = (await playlistQuery.AsNoTracking().ToListAsync(ct))
            .ToDictionary(p => p.Id, StringComparer.Ordinal);
        if (playlists.Count == 0) return;

        var trackQuery = db.Tracks.Where(t => t.Warning != null && t.PlaylistEntityId != null);
        if (!string.IsNullOrWhiteSpace(playlistId))
            trackQuery = trackQuery.Where(t => t.PlaylistEntityId == playlistId);
        var tracks = await trackQuery.ToListAsync(ct);

        foreach (var track in tracks)
        {
            if (track.PlaylistEntityId is null
                || !playlists.TryGetValue(track.PlaylistEntityId, out var playlist))
            {
                continue;
            }
            var stripped = StripDisabledArchiveWarnings(
                track.Warning, playlist, globalArchivePath, profiles);
            if (!string.Equals(stripped, track.Warning, StringComparison.Ordinal))
                track.Warning = stripped;
        }
    }

    public static bool IsArchiveIssueWarning(string? warning)
        => !string.IsNullOrWhiteSpace(warning)
           && (warning.Contains("archive copy failed", StringComparison.OrdinalIgnoreCase)
               || warning.Contains("archive copy unverified", StringComparison.OrdinalIgnoreCase)
               || warning.Contains("already owns the archive file", StringComparison.OrdinalIgnoreCase)
               || warning.Contains("file lived in the archive folder", StringComparison.OrdinalIgnoreCase)
               || warning.Contains("could not verify the download", StringComparison.OrdinalIgnoreCase));

    public static async Task<int> CountActiveArchiveIssuesAsync(
        MelodyBridgeDbContext db,
        string? globalArchivePath,
        CancellationToken ct = default)
    {
        var candidates = await db.Tracks.AsNoTracking()
            .Where(t => t.DownloadStatus == "downloaded"
                && t.Warning != null
                && t.PlaylistEntityId != null
                && (t.Warning.Contains("archive copy failed")
                    || t.Warning.Contains("archive copy unverified")
                    || t.Warning.Contains("already owns the archive file")
                    || t.Warning.Contains("file lived in the archive folder")
                    || t.Warning.Contains("could not verify the download")))
            .Join(
                db.Playlists.AsNoTracking(),
                track => track.PlaylistEntityId,
                playlist => playlist.Id,
                (track, playlist) => new
                {
                    track.Warning,
                    playlist.IsSystemDownloads,
                    playlist.DownloadsManagedConnectionId,
                    playlist.ArchiveEnabled,
                    playlist.ArchiveDirectory,
                    playlist.ArchiveProfileIds,
                })
            .ToListAsync(ct);

        if (candidates.Count == 0) return 0;

        var profiles = await db.ArchiveProfiles.AsNoTracking().ToListAsync(ct);
        var count = 0;
        foreach (var row in candidates)
        {
            var effectiveWarning = StripDisabledArchiveWarnings(
                row.Warning,
                row.IsSystemDownloads,
                row.DownloadsManagedConnectionId,
                row.ArchiveEnabled,
                row.ArchiveDirectory,
                row.ArchiveProfileIds,
                globalArchivePath,
                profiles);
            if (IsArchiveIssueWarning(effectiveWarning))
                count++;
        }
        return count;
    }

    public static async Task ClearDisabledProfileWarningsAsync(
        MelodyBridgeDbContext db, string profileName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(profileName)) return;
        var failed = $"{ProfileFailedPrefix}{profileName}):";
        var unverified = $"{ProfileUnverifiedPrefix}{profileName}):";
        var warned = await db.Tracks
            .Where(track => track.Warning != null
                && (track.Warning.Contains(failed) || track.Warning.Contains(unverified)))
            .ToListAsync(ct);
        foreach (var track in warned)
            ArchiveCopyService.ClearWarning(track, profileName);
    }

    private static bool TryExtractProfileName(string segment, out string profileName)
    {
        foreach (var prefix in new[] { ProfileFailedPrefix, ProfileUnverifiedPrefix })
        {
            if (!segment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var close = segment.IndexOf("):", prefix.Length, StringComparison.Ordinal);
            if (close > prefix.Length)
            {
                profileName = segment[prefix.Length..close];
                return true;
            }
        }
        profileName = string.Empty;
        return false;
    }

    private static bool IsDefaultArchiveSegment(string segment)
        => segment.StartsWith("archive copy failed:", StringComparison.OrdinalIgnoreCase)
           || segment.StartsWith("archive copy unverified:", StringComparison.OrdinalIgnoreCase)
           || string.Equals(segment, "archive copy failed", StringComparison.OrdinalIgnoreCase)
           || string.Equals(segment, "archive copy unverified", StringComparison.OrdinalIgnoreCase)
           || segment.StartsWith("another track already owns the archive file",
               StringComparison.OrdinalIgnoreCase)
           || segment.StartsWith("no free archive name for ", StringComparison.OrdinalIgnoreCase)
           || string.Equals(segment, "no archive copy was made", StringComparison.OrdinalIgnoreCase);
}
