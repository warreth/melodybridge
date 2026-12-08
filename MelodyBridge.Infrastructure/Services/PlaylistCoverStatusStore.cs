using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// One Jellyfin target as the playlist cover panel shows it. A target with
/// no upload row is honestly "Not published".
/// </summary>
public sealed record PlaylistCoverTargetState(
    string TargetId,
    string TargetName,
    string Status,
    int? HttpStatus,
    DateTime? UpdatedAt,
    string? CoverVersion);

/// <summary>
/// Persists the last cover upload result per playlist and Jellyfin target,
/// so the panel can show Uploaded, queued, refused or not published after
/// a restart instead of keeping a second in-memory progress model.
/// </summary>
public sealed class PlaylistCoverStatusStore
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly MediaServerProfileStore _profiles;

    public PlaylistCoverStatusStore(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        MediaServerProfileStore profiles)
    {
        _dbFactory = dbFactory;
        _profiles = profiles;
    }

    /// <summary>The version string the upload rows compare against.</summary>
    public static string? VersionOf(PlaylistEntity playlist)
        => playlist.CoverUpdatedAt?.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)
           ?? (string.IsNullOrWhiteSpace(playlist.CoverImagePath) ? null : playlist.CoverImagePath);

    /// <summary>Configured Jellyfin profiles plus any target from an older
    /// upload row. A target can be absent from settings after a server was
    /// removed; its last result is still useful.</summary>
    public async Task<IReadOnlyList<PlaylistCoverTargetState>> GetTargetsAsync(
        string playlistId, CancellationToken ct = default)
    {
        var profiles = (await _profiles.GetAllAsync(ct))
            .Where(profile => string.Equals(
                profile.Kind, MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase))
            .OrderBy(profile => profile.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.PlaylistCoverUploads.AsNoTracking()
            .Where(upload => upload.PlaylistId == playlistId)
            .ToListAsync(ct);

        var targets = new List<PlaylistCoverTargetState>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            var row = rows
                .Where(candidate => string.Equals(candidate.TargetId, profile.Id, StringComparison.Ordinal))
                .OrderByDescending(candidate => candidate.UpdatedAt)
                .FirstOrDefault();
            targets.Add(new PlaylistCoverTargetState(
                profile.Id,
                string.IsNullOrWhiteSpace(profile.Name) ? "Jellyfin" : profile.Name,
                row?.Status ?? PlaylistCoverUploadStatuses.NotPublished,
                row?.HttpStatus,
                row?.UpdatedAt,
                row?.CoverVersion));
            seen.Add(profile.Id);
        }
        foreach (var group in rows.GroupBy(row => row.TargetId, StringComparer.Ordinal)
                     .OrderBy(g => g.First().TargetName))
        {
            if (!seen.Add(group.Key)) continue;
            var row = group.OrderByDescending(r => r.UpdatedAt).First();
            targets.Add(new PlaylistCoverTargetState(
                row.TargetId,
                string.IsNullOrWhiteSpace(row.TargetName) ? "Jellyfin" : row.TargetName,
                row.Status, row.HttpStatus, row.UpdatedAt, row.CoverVersion));
        }
        return targets;
    }

    /// <summary>Marks every known Jellyfin target as waiting for the next
    /// publish. Called when the active cover changes or is removed.</summary>
    public async Task QueueForConfiguredTargetsAsync(
        string playlistId, CancellationToken ct = default)
    {
        var profiles = (await _profiles.GetAllAsync(ct))
            .Where(profile => string.Equals(
                profile.Kind, MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase))
            .ToList();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.PlaylistCoverUploads
            .Where(upload => upload.PlaylistId == playlistId)
            .ToListAsync(ct);

        foreach (var profile in profiles)
        {
            var row = rows.FirstOrDefault(candidate => string.Equals(
                candidate.TargetId, profile.Id, StringComparison.Ordinal));
            if (row is null)
            {
                row = new PlaylistCoverUploadEntity
                {
                    PlaylistId = playlistId,
                    TargetId = profile.Id,
                    TargetName = profile.Name,
                };
                db.PlaylistCoverUploads.Add(row);
            }
            row.TargetName = profile.Name;
            row.Status = PlaylistCoverUploadStatuses.Queued;
            row.HttpStatus = null;
            row.UpdatedAt = DateTime.UtcNow;
        }
        foreach (var row in rows)
        {
            // A target removed from Settings keeps its row, but the pending
            // state still belongs to this playlist's next publish.
            row.Status = PlaylistCoverUploadStatuses.Queued;
            row.HttpStatus = null;
            row.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkUploadedAsync(
        string playlistId, string targetId, string targetName, string? version,
        CancellationToken ct = default, string? remotePlaylistKey = null)
        => await UpsertAsync(playlistId, targetId, targetName,
            PlaylistCoverUploadStatuses.Uploaded, null, version, remotePlaylistKey, ct);

    public async Task MarkRefusedAsync(
        string playlistId, string targetId, string targetName, string? version,
        int httpStatus, CancellationToken ct = default, string? remotePlaylistKey = null)
        => await UpsertAsync(playlistId, targetId, targetName,
            PlaylistCoverUploadStatuses.Refused, httpStatus, version, remotePlaylistKey, ct);

    public async Task MarkNotPublishedAsync(
        string playlistId, string targetId, string targetName,
        CancellationToken ct = default, string? remotePlaylistKey = null)
        => await UpsertAsync(playlistId, targetId, targetName,
            PlaylistCoverUploadStatuses.NotPublished, null, null, remotePlaylistKey, ct);

    public async Task MarkFailedAsync(
        string playlistId, string targetId, string targetName, string? version,
        CancellationToken ct = default, string? remotePlaylistKey = null)
        => await UpsertAsync(playlistId, targetId, targetName,
            PlaylistCoverUploadStatuses.Failed, null, version, remotePlaylistKey, ct);

    /// <summary>True when the stored result already covers these exact
    /// bytes. A queued or refused row always retries.</summary>
    public async Task<bool> IsCurrentUploadAsync(
        string playlistId, string targetId, string? version,
        CancellationToken ct = default, string? remotePlaylistKey = null)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        var key = NormalizeKey(remotePlaylistKey);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.PlaylistCoverUploads.AsNoTracking()
            .FirstOrDefaultAsync(upload => upload.PlaylistId == playlistId
                && upload.TargetId == targetId
                && upload.RemotePlaylistKey == key, ct);
        return row is not null
               && string.Equals(row.Status, PlaylistCoverUploadStatuses.Uploaded,
                   StringComparison.Ordinal)
               && string.Equals(row.CoverVersion, version, StringComparison.Ordinal);
    }

    private async Task UpsertAsync(
        string playlistId, string targetId, string targetName, string status,
        int? httpStatus, string? version, string? remotePlaylistKey, CancellationToken ct)
    {
        var key = NormalizeKey(remotePlaylistKey);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.PlaylistCoverUploads.FirstOrDefaultAsync(upload =>
            upload.PlaylistId == playlistId
            && upload.TargetId == targetId
            && upload.RemotePlaylistKey == key, ct);
        if (row is null && key.Length > 0)
        {
            row = await db.PlaylistCoverUploads.FirstOrDefaultAsync(upload =>
                upload.PlaylistId == playlistId
                && upload.TargetId == targetId
                && upload.RemotePlaylistKey == "", ct);
            if (row is not null)
                row.RemotePlaylistKey = key;
        }
        if (row is null)
        {
            row = new PlaylistCoverUploadEntity
            {
                PlaylistId = playlistId,
                TargetId = targetId,
                RemotePlaylistKey = key,
            };
            db.PlaylistCoverUploads.Add(row);
        }
        row.TargetName = string.IsNullOrWhiteSpace(targetName) ? "Jellyfin" : targetName;
        row.Status = status;
        row.HttpStatus = httpStatus;
        row.CoverVersion = version;
        row.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private static string NormalizeKey(string? remotePlaylistKey)
        => string.IsNullOrWhiteSpace(remotePlaylistKey) ? string.Empty : remotePlaylistKey.Trim();
}
