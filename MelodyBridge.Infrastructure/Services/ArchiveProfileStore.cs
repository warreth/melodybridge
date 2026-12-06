using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>The folder layout an extra archive profile writes.</summary>
public static class ArchiveProfileLayouts
{
    /// <summary>One folder per playlist, the original behaviour.</summary>
    public const string Playlist = "playlist";

    /// <summary>AlbumArtist/Album below the root, for Jellyfin's folder model.</summary>
    public const string Album = "album";

    public static string Normalize(string? layout)
        => string.Equals(layout, Album, StringComparison.OrdinalIgnoreCase)
            ? Album
            : Playlist;
}

/// <summary>
/// Named extra archive destinations. The original single archive stays
/// the default (archive_path + archive_format); these are additional
/// mirrors, each with its own root and format.
/// </summary>
public sealed class ArchiveProfileStore
{
    /// <summary>Owner marker for a managed library whose connection no
    /// longer uses it. The rows stay hidden from the editable list but keep
    /// their folder out of the music scan, because the files stay on disk.</summary>
    public const string RetiredOwner = "retired";

    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;

    public ArchiveProfileStore(IDbContextFactory<MelodyBridgeDbContext> dbFactory)
        => _dbFactory = dbFactory;

    public async Task<IReadOnlyList<ArchiveProfileEntity>> GetAllAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.ArchiveProfiles.AsNoTracking()
            .Where(profile => profile.ManagedBy == null)
            .OrderBy(profile => profile.Priority)
            .ThenBy(profile => profile.Name)
            .ToListAsync(ct);
    }

    /// <summary>Every profile, including the managed Jellyfin libraries.
    /// Services and labels use this; the editable archive list does not.</summary>
    public async Task<IReadOnlyList<ArchiveProfileEntity>> GetAllIncludingManagedAsync(
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.ArchiveProfiles.AsNoTracking()
            .OrderBy(profile => profile.Priority)
            .ThenBy(profile => profile.Name)
            .ToListAsync(ct);
    }

    /// <summary>The managed archive owned by one Jellyfin connection, if any.</summary>
    public async Task<ArchiveProfileEntity?> GetManagedAsync(
        string mediaServerProfileId, CancellationToken ct = default)
    {
        var owner = "jellyfin:" + mediaServerProfileId;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.ArchiveProfiles.AsNoTracking()
            .FirstOrDefaultAsync(profile => profile.ManagedBy == owner, ct);
    }

    /// <summary>Copy rows per profile: one grouped query for a whole page
    /// of profile cards, so a list does not cost a query per profile.</summary>
    public async Task<IReadOnlyDictionary<string, int>> CopyCountsAsync(
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.TrackArchiveCopies.AsNoTracking()
            .GroupBy(copy => copy.ProfileId)
            .Select(group => new { ProfileId = group.Key, Count = group.Count() })
            .ToListAsync(ct);
        return rows.ToDictionary(row => row.ProfileId, row => row.Count, StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<ArchiveProfileEntity>> GetEnabledAsync(CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.ArchiveProfiles.AsNoTracking()
            .Where(profile => profile.Enabled)
            .OrderBy(profile => profile.Priority)
            .ThenBy(profile => profile.Name)
            .ToListAsync(ct);
    }

    public async Task<ArchiveProfileEntity> SaveAsync(
        ArchiveProfileEntity profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var name = profile.Name.Trim();
        if (name.Length == 0) name = "Archive";
        var root = Path.TrimEndingDirectorySeparator(profile.RootPath.Trim());
        if (root.Length == 0)
            throw new InvalidOperationException("Choose a folder for this archive.");
        var format = ArchiveCopier.NormalizeFormat(profile.Format);
        var layout = ArchiveProfileLayouts.Normalize(profile.Layout);
        var spec = ArchiveCopier.ParseFormat(format);
        if (spec.Container.Length == 0)
            throw new InvalidOperationException("Choose a container for this archive.");
        if (spec.BitrateKbps is < 32 or > 512)
            throw new InvalidOperationException("A bitrate between 32 and 512 kbps is supported.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = string.IsNullOrWhiteSpace(profile.Id)
            ? null
            : await db.ArchiveProfiles.FirstOrDefaultAsync(p => p.Id == profile.Id, ct);

        if (row is not null && row.ManagedBy is not null)
            throw new InvalidOperationException(
                "This archive is managed by a Jellyfin connection. Change the folder in Settings, Media servers.");

        if (row is null)
        {
            row = new ArchiveProfileEntity
            {
                Id = string.IsNullOrWhiteSpace(profile.Id)
                    ? Guid.NewGuid().ToString("N")
                    : profile.Id,
                CreatedAt = DateTime.UtcNow,
                Priority = await db.ArchiveProfiles.AnyAsync(ct)
                    ? await db.ArchiveProfiles.MaxAsync(p => p.Priority, ct) + 1
                    : 0,
            };
            db.ArchiveProfiles.Add(row);
        }

        var others = await db.ArchiveProfiles.AsNoTracking()
            .Where(other => other.Id != row.Id && other.RootPath == root)
            .Select(other => new { other.ManagedBy, other.Format })
            .ToListAsync(ct);
        if (others.Any(other => other.ManagedBy is not null))
            throw new InvalidOperationException(
                "That folder belongs to a managed Jellyfin library. Choose another folder.");
        var duplicate = others.Any(other => ArchiveCopier.ExtensionsMayCollide(other.Format, format));
        if (duplicate)
            throw new InvalidOperationException(
                "Another archive profile already uses this folder and format.");

        var previousRoot = row.RootPath;
        row.Name = name;
        row.RootPath = root;
        row.Format = format;
        row.Layout = layout;
        row.HardLink = layout == ArchiveProfileLayouts.Album
            && format == "auto"
            && profile.HardLink;
        row.Enabled = profile.Enabled;
        if (!row.Enabled)
            await ArchiveWarningPolicy.ClearDisabledProfileWarningsAsync(db, row.Name, ct);
        await RegisterScanLocationAsync(db, row.Id, previousRoot, root, ct);
        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>
    /// Creates or updates the managed Jellyfin library profile. A normal
    /// album-layout/hardlink profile at the same folder is adopted instead of
    /// duplicated, so an install that already followed the advanced flow keeps
    /// its existing links.
    /// </summary>
    public async Task<ArchiveProfileEntity> SaveManagedAsync(
        ArchiveProfileEntity profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var owner = profile.ManagedBy?.Trim();
        if (string.IsNullOrWhiteSpace(owner))
            throw new InvalidOperationException("A managed profile needs an owner.");
        var root = Path.TrimEndingDirectorySeparator(profile.RootPath.Trim());
        if (root.Length == 0)
            throw new InvalidOperationException("Choose a folder for this archive.");
        var name = profile.Name.Trim();
        if (name.Length == 0) name = "Jellyfin library";
        var format = ArchiveCopier.NormalizeFormat(profile.Format);
        var layout = ArchiveProfileLayouts.Normalize(profile.Layout);
        if (layout != ArchiveProfileLayouts.Album)
            throw new InvalidOperationException(
                "A managed Jellyfin library must use artist and album folders.");
        if (format != "auto")
            throw new InvalidOperationException(
                "A managed Jellyfin library must use the Auto format.");

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.ArchiveProfiles
            .FirstOrDefaultAsync(p => p.ManagedBy == owner, ct);
        if (row is null && !string.IsNullOrWhiteSpace(profile.Id))
            row = await db.ArchiveProfiles.FirstOrDefaultAsync(p => p.Id == profile.Id, ct);

        var others = await db.ArchiveProfiles
            .Where(other => other.Id != (row == null ? "" : row.Id) && other.RootPath == root)
            .ToListAsync(ct);
        var otherManaged = others.FirstOrDefault(other =>
            other.ManagedBy is not null && other.ManagedBy != RetiredOwner);
        if (otherManaged is not null)
            throw new InvalidOperationException(
                "Another Jellyfin connection already uses this folder.");

        var retired = others.FirstOrDefault(other => other.ManagedBy == RetiredOwner);
        var loose = others.Where(other => other.ManagedBy == null).ToList();
        var adoptable = loose.Count == 1
            && ArchiveProfileLayouts.Normalize(loose[0].Layout) == ArchiveProfileLayouts.Album
            && loose[0].HardLink
            && ArchiveCopier.NormalizeFormat(loose[0].Format) == format;
        var adopt = row is null
            ? retired ?? (adoptable ? loose[0] : null)
            : null;
        if (adopt is not null)
        {
            if (adopt.ManagedBy == RetiredOwner && loose.Count > 0)
                throw new InvalidOperationException(
                    "Another archive destination already uses this folder.");
            row = adopt;
        }
        else if (loose.Count > 0)
        {
            throw new InvalidOperationException(
                "Another archive destination already uses this folder.");
        }

        if (row is null)
        {
            row = new ArchiveProfileEntity
            {
                Id = string.IsNullOrWhiteSpace(profile.Id) ? owner : profile.Id,
                CreatedAt = DateTime.UtcNow,
                Priority = await db.ArchiveProfiles.AnyAsync(ct)
                    ? await db.ArchiveProfiles.MaxAsync(p => p.Priority, ct) + 1
                    : 0,
            };
            db.ArchiveProfiles.Add(row);
        }

        var previousRoot = row.RootPath;
        if (previousRoot.Length > 0
            && !PlaylistRules.PathEquals(previousRoot, root))
        {
            // The old folder keeps its files. Leave a hidden archive root
            // behind so the scanner keeps skipping them.
            await EnsureRetiredRootAsync(db, previousRoot, row.Id, ct);
        }

        row.Name = name;
        row.RootPath = root;
        row.Format = format;
        row.Layout = layout;
        row.HardLink = true;
        row.ManagedBy = owner;
        row.AlwaysInclude = true;
        row.Enabled = true;
        row.SourceProfileId = string.IsNullOrWhiteSpace(profile.SourceProfileId)
            ? null
            : profile.SourceProfileId.Trim();
        await RegisterScanLocationAsync(db, row.Id, previousRoot, root, ct);
        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>
    /// The Library page lists the folders the app writes to. A new archive
    /// root becomes a scan location; an edited one takes its location
    /// along, unless another profile or the default archive still uses the
    /// old root.
    /// </summary>
    private static async Task RegisterScanLocationAsync(
        MelodyBridgeDbContext db, string profileId, string previousRoot, string root,
        CancellationToken ct)
    {
        var moved = previousRoot.Length > 0
            && !string.Equals(
                previousRoot, root,
                OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal);
        if (!moved)
        {
            await ScanLocations.EnsureAsync(db, root, ct);
            return;
        }

        var shared = await db.ArchiveProfiles.AsNoTracking()
                .AnyAsync(other => other.Id != profileId && other.RootPath == previousRoot, ct)
            || await db.DownloaderSettings.AsNoTracking()
                .AnyAsync(setting => setting.Key == "archive_path"
                    && setting.Value == previousRoot, ct);
        if (shared)
            await ScanLocations.EnsureAsync(db, root, ct);
        else
            await ScanLocations.ReplaceRootAsync(db, previousRoot, root, ct);
    }

    /// <summary>
    /// The old folder of a managed library stays on disk, so it needs a
    /// hidden archive root of its own. Otherwise the scanner would treat the
    /// leftover hardlinks as ordinary music files.
    /// </summary>
    private static async Task EnsureRetiredRootAsync(
        MelodyBridgeDbContext db, string root, string activeProfileId,
        CancellationToken ct)
    {
        var covered = await db.ArchiveProfiles.AsNoTracking()
            .AnyAsync(profile => profile.Id != activeProfileId
                && profile.RootPath == root, ct);
        if (covered) return;

        db.ArchiveProfiles.Add(new ArchiveProfileEntity
        {
            Id = "retired:" + Guid.NewGuid().ToString("N"),
            Name = "Jellyfin library (old)",
            RootPath = root,
            Format = "auto",
            Layout = ArchiveProfileLayouts.Album,
            HardLink = true,
            ManagedBy = RetiredOwner,
            AlwaysInclude = false,
            Enabled = false,
            CreatedAt = DateTime.UtcNow,
        });
    }

    /// <summary>
    /// Removes the profile and its copy rows. Files stay on disk on
    /// purpose: deleting a configuration must not delete a library. A
    /// managed Jellyfin library is retired instead, never deleted.
    /// </summary>
    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var profile = await db.ArchiveProfiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null) return;
        if (profile.ManagedBy is not null)
            throw new InvalidOperationException(
                "This archive is managed by a Jellyfin connection. Remove it in Settings, Media servers.");

        var copies = await db.TrackArchiveCopies
            .Where(copy => copy.ProfileId == id)
            .ToListAsync(ct);
        db.TrackArchiveCopies.RemoveRange(copies);

        // The auto-registered scan location must not outlive the archive
        // root: without the profile its copies would look like main files
        // and could be adopted by the scanner. A root another profile or
        // the default archive still uses keeps its location.
        var root = profile.RootPath;
        var shared = await db.ArchiveProfiles.AsNoTracking().AnyAsync(
                other => other.Id != id && other.RootPath == root, ct)
            || await db.DownloaderSettings.AsNoTracking().AnyAsync(
                setting => setting.Key == "archive_path" && setting.Value == root, ct);
        if (!shared)
        {
            var locations = await db.ScanLocations.ToListAsync(ct);
            db.ScanLocations.RemoveRange(locations.Where(location =>
                string.Equals(location.Path, root, StringComparison.OrdinalIgnoreCase)));
        }

        // A publish profile that used this archive falls back to the
        // primary file instead of failing every run.
        var linkedPublishProfiles = await db.SyncRuleProfiles
            .Where(publish => publish.SourceArchiveProfileId == id)
            .ToListAsync(ct);
        foreach (var publish in linkedPublishProfiles)
            publish.SourceArchiveProfileId = null;

        // A removed profile must not leave a warning that no retry can
        // clear. The copy rows are gone; the track text goes with them.
        var failed = $"archive copy failed ({profile.Name}):";
        var unverified = $"archive copy unverified ({profile.Name}):";
        var warned = await db.Tracks
            .Where(track => track.Warning != null
                && (track.Warning.Contains(failed) || track.Warning.Contains(unverified)))
            .ToListAsync(ct);
        foreach (var track in warned)
            ArchiveCopyService.ClearWarning(track, profile.Name);

        db.ArchiveProfiles.Remove(profile);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Stops maintaining a managed library but keeps its profile, copy rows
    /// and folder. The hidden row keeps the scanner out of the folder, and a
    /// later save can adopt it again. Files are never deleted.
    /// </summary>
    public async Task RetireManagedAsync(string id, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var profile = await db.ArchiveProfiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null
            || profile.ManagedBy is null
            || profile.ManagedBy == RetiredOwner)
        {
            return;
        }

        profile.ManagedBy = RetiredOwner;
        profile.AlwaysInclude = false;
        profile.Enabled = false;

        // A publish profile that used this archive falls back to the
        // primary file instead of failing every run.
        var linkedPublishProfiles = await db.SyncRuleProfiles
            .Where(publish => publish.SourceArchiveProfileId == id)
            .ToListAsync(ct);
        foreach (var publish in linkedPublishProfiles)
            publish.SourceArchiveProfileId = null;

        var failed = $"archive copy failed ({profile.Name}):";
        var unverified = $"archive copy unverified ({profile.Name}):";
        var warned = await db.Tracks
            .Where(track => track.Warning != null
                && (track.Warning.Contains(failed) || track.Warning.Contains(unverified)))
            .ToListAsync(ct);
        foreach (var track in warned)
            ArchiveCopyService.ClearWarning(track, profile.Name);

        await db.SaveChangesAsync(ct);
    }

    public async Task SetEnabledAsync(string id, bool enabled, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var profile = await db.ArchiveProfiles.FirstOrDefaultAsync(p => p.Id == id, ct);
        if (profile is null) return;
        profile.Enabled = enabled;
        if (!enabled)
            await ArchiveWarningPolicy.ClearDisabledProfileWarningsAsync(db, profile.Name, ct);
        await db.SaveChangesAsync(ct);
    }
}
