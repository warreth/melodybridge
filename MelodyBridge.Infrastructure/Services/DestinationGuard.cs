using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.MediaServers;
using Microsoft.EntityFrameworkCore;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>One folder the cleanup tool may read, with the setting or row
/// that owns it.</summary>
public sealed record CleanupRoot(string Path, string Kind);

/// <summary>
/// The allowlisted folders and the paths cleanup must never remove. One
/// place builds the list from music_path, scan locations, playlist targets,
/// archive_path, archive profiles, managed Jellyfin roots and the app data.
/// </summary>
public sealed class DestinationGuard
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SettingsStore _settings;
    private readonly ArchiveProfileStore _profiles;
    private readonly MediaServerProfileStore _mediaServers;
    private readonly PlaylistCoverStoreOptions _covers;

    public DestinationGuard(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        ArchiveProfileStore profiles,
        MediaServerProfileStore mediaServers,
        PlaylistCoverStoreOptions covers)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _profiles = profiles;
        _mediaServers = mediaServers;
        _covers = covers;
    }

    public async Task<DestinationSnapshot> LoadAsync(CancellationToken ct = default)
    {
        var musicPath = SafeAbsolute(await _settings.GetAsync("music_path", "/music", ct)) ?? "";
        var playlistFolders = await _settings.GetBoolAsync("playlist_folders", true, ct);
        var archivePath = SafeAbsolute(await _settings.GetAsync("archive_path", "", ct)) ?? "";

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var scanLocations = await db.ScanLocations.AsNoTracking()
            .Select(location => location.Path)
            .ToListAsync(ct);
        var playlists = await db.Playlists.AsNoTracking()
            .Select(playlist => new { playlist.TargetDirectory, playlist.Name })
            .ToListAsync(ct);
        var archiveProfiles = await _profiles.GetAllIncludingManagedAsync(ct);
        var mediaServers = await _mediaServers.GetAllAsync(ct);
        var database = db.Database.GetDbConnection().DataSource;

        var roots = new List<CleanupRoot>();
        void AddRoot(string? path, string kind)
        {
            var full = SafeAbsolute(path);
            if (full is null) return;
            if (PathEquals(full, Path.GetPathRoot(full) ?? "")) return;
            if (roots.Any(root => PathEquals(root.Path, full))) return;
            roots.Add(new CleanupRoot(full, kind));
        }

        AddRoot(musicPath, "Music path");
        foreach (var location in scanLocations) AddRoot(location, "Scan location");
        var playlistTargets = new List<string>();
        foreach (var playlist in playlists)
        {
            var target = PlaylistRules.ResolvePlaylistFolder(
                playlist.TargetDirectory, musicPath, playlist.Name, playlistFolders);
            if (SafeAbsolute(target) is { } safeTarget)
            {
                playlistTargets.Add(safeTarget);
                AddRoot(safeTarget, "Playlist target");
            }
        }

        AddRoot(archivePath, "Archive path");
        var archiveRoots = new List<string>();
        void AddArchive(string? path)
        {
            var full = SafeAbsolute(path);
            if (full is null) return;
            if (PathEquals(full, Path.GetPathRoot(full) ?? "")) return;
            if (!archiveRoots.Any(existing => PathEquals(existing, full)))
                archiveRoots.Add(full);
            AddRoot(full, "Archive root");
        }
        AddArchive(archivePath);
        foreach (var profile in archiveProfiles)
        {
            AddArchive(profile.RootPath);
        }
        foreach (var server in mediaServers)
        {
            if (!string.Equals(server.Kind, MediaServerKinds.Jellyfin, StringComparison.OrdinalIgnoreCase))
                continue;
            AddArchive(server.JellyfinLibraryPath);
        }

        var protectedPaths = roots.Select(root => root.Path)
            .Concat(playlistTargets)
            .Concat(archiveRoots)
            .Concat(new[] { Normalize(_covers.CacheDirectory) })
            .Where(path => path.Length > 0)
            .ToList();
        if (!string.IsNullOrWhiteSpace(database))
        {
            var dbPath = Normalize(database);
            protectedPaths.Add(dbPath);
            protectedPaths.Add(dbPath + "-wal");
            protectedPaths.Add(dbPath + "-shm");
        }

        return new DestinationSnapshot(
            roots,
            archiveRoots.Distinct(PathComparer).ToList(),
            protectedPaths.Distinct(PathComparer).ToList());
    }

    internal static string Normalize(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? string.Empty
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));

    internal static string? SafeAbsolute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        return Path.IsPathFullyQualified(trimmed) ? Normalize(trimmed) : null;
    }

    internal static bool PathEquals(string? first, string? second)
        => !string.IsNullOrWhiteSpace(first)
           && !string.IsNullOrWhiteSpace(second)
           && string.Equals(
               Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
               Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
               OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                   ? StringComparison.OrdinalIgnoreCase
                   : StringComparison.Ordinal);

    internal static bool PathIsUnder(string? path, string? root)
        => !string.IsNullOrWhiteSpace(path)
           && !string.IsNullOrWhiteSpace(root)
           && (PathEquals(path, root)
               || Path.GetFullPath(path).StartsWith(
                   Path.TrimEndingDirectorySeparator(Path.GetFullPath(root))
                   + Path.DirectorySeparatorChar,
                   OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                       ? StringComparison.OrdinalIgnoreCase
                       : StringComparison.Ordinal));

    internal static StringComparer PathComparer =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
}

/// <summary>The resolved allowlist and the paths cleanup must not remove.</summary>
public sealed record DestinationSnapshot(
    IReadOnlyList<CleanupRoot> Roots,
    IReadOnlyList<string> ArchiveRoots,
    IReadOnlyList<string> ProtectedPaths)
{
    public bool IsAllowed(string path)
        => Roots.Any(root => DestinationGuard.PathIsUnder(path, root.Path));

    public bool IsProtected(string path)
        => ProtectedPaths.Any(protectedPath => DestinationGuard.PathEquals(path, protectedPath));

    public bool IsArchiveRoot(string path)
        => ArchiveRoots.Any(root => DestinationGuard.PathIsUnder(path, root));
}
