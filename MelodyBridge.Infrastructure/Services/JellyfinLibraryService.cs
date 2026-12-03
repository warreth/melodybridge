using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>One folder check for the Jellyfin library editor.</summary>
public sealed record JellyfinLibraryCheck(
    bool Ok,
    string? Error,
    string? Warning,
    string AppPath,
    string ServerPath,
    bool SameFileSystem,
    bool FolderExists,
    bool CanCreate,
    string? SourceProfileId = null,
    string? SourceLabel = null);

/// <summary>What applying the managed Jellyfin library changed.</summary>
public sealed record JellyfinLibraryApplyResult(
    ArchiveProfileEntity ManagedProfile,
    bool SameFileSystem,
    int CustomSourceProfiles,
    bool BackfillStarted,
    string? PreviousPath = null);

/// <summary>
/// Owns the managed archive that gives Jellyfin its Artist/Album/Track
/// structure. The archive engine still does the copies and hardlinks; this
/// service validates the folder, creates or adopts the managed profile,
/// points Jellyfin publish profiles at it, and starts the background build.
/// </summary>
public sealed class JellyfinLibraryService
{
    private readonly ArchiveProfileStore _archiveProfiles;
    private readonly SyncRuleProfileStore _publishProfiles;
    private readonly ArchiveBackfillService _backfill;
    private readonly SettingsStore _settings;
    private readonly IHardLinkService _hardLinks;
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly ILogger<JellyfinLibraryService> _logger;

    public JellyfinLibraryService(
        ArchiveProfileStore archiveProfiles,
        SyncRuleProfileStore publishProfiles,
        ArchiveBackfillService backfill,
        SettingsStore settings,
        IHardLinkService hardLinks,
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        ILogger<JellyfinLibraryService> logger)
    {
        _archiveProfiles = archiveProfiles;
        _publishProfiles = publishProfiles;
        _backfill = backfill;
        _settings = settings;
        _hardLinks = hardLinks;
        _dbFactory = dbFactory;
        _logger = logger;
    }

    /// <summary>
    /// Validates the app-side folder and reports whether hardlinks are
    /// possible. It does not create the folder; Apply does that after the user
    /// saves. A different filesystem is a warning, not an invalid path.
    /// </summary>
    public async Task<JellyfinLibraryCheck> CheckAsync(
        MediaServerProfile profile, CancellationToken ct = default)
    {
        var raw = profile.JellyfinLibraryPath?.Trim() ?? "";
        if (raw.Length == 0)
            return new(false, "Choose a music library folder.", null, "", "", false, false, false);
        if (!Path.IsPathFullyQualified(raw))
            return new(false, "Use an absolute folder path.", null, raw, "", false, false, false);

        string appPath;
        try
        {
            appPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
        }
        catch (Exception ex)
        {
            return new(false, "That folder path is not valid: " + ex.Message,
                null, raw, "", false, false, false);
        }

        var source = await ResolveSourceAsync(profile, ct);
        if (source.Error is { Length: > 0 } sourceError)
            return new(false, sourceError, null, appPath, "", false, false, false);
        if (source.ProfileId is not null
            && !string.IsNullOrWhiteSpace(source.RootPath)
            && (PlaylistRules.PathEquals(appPath, source.RootPath)
                || PlaylistRules.PathIsUnder(appPath, new[] { source.RootPath })
                || PlaylistRules.PathIsUnder(source.RootPath, new[] { appPath })))
        {
            return new(false,
                "Choose a Jellyfin folder outside the selected source archive.",
                null, appPath, "", false, false, false);
        }
        if (source.ProfileId is null
            && (string.IsNullOrWhiteSpace(source.RootPath)
                || !Directory.Exists(source.RootPath)))
        {
            return new(false,
                "The music folder is not set or does not exist. Check Settings, Default paths.",
                null, appPath, "", false, false, false);
        }

        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var sameDisk = true;
        if (!string.IsNullOrWhiteSpace(musicPath))
        {
            string musicFull;
            try { musicFull = Path.GetFullPath(musicPath.Trim()); }
            catch { musicFull = musicPath.Trim(); }

            if (PlaylistRules.PathEquals(appPath, musicFull))
            {
                return new(false,
                    "Choose a folder inside the music root, not the root itself. For example /music/jellyfin.",
                    null, appPath, "", false, false, false);
            }
            // A folder above the music root would hide every primary file
            // from the scanner, so it is never a valid library folder.
            if (PlaylistRules.PathIsUnder(musicFull, new[] { appPath }))
            {
                return new(false,
                    "Choose a folder inside the music root, not a folder that contains it.",
                    null, appPath, "", false, false, false);
            }
        }

        if (!string.IsNullOrWhiteSpace(source.RootPath))
        {
            var sourceAncestor = NearestExistingDirectory(source.RootPath);
            var targetAncestor = NearestExistingDirectory(appPath);
            sameDisk = sourceAncestor is not null
                && targetAncestor is not null
                && _hardLinks.SameFileSystem(sourceAncestor, targetAncestor);
        }

        // An existing scan location under the new managed root would be
        // hidden by the archive-root exclusion, which can clear the
        // CurrentPath of real tracks. Own managed and retired roots are the
        // exception: saving the same folder again must work.
        var existing = await _archiveProfiles.GetManagedAsync(profile.Id, ct);
        var exemptRoots = new List<string>();
        if (existing is not null) exemptRoots.Add(existing.RootPath);
        await using (var db = await _dbFactory.CreateDbContextAsync(ct))
        {
            exemptRoots.AddRange(await db.ArchiveProfiles.AsNoTracking()
                .Where(other => other.ManagedBy == ArchiveProfileStore.RetiredOwner)
                .Select(other => other.RootPath)
                .ToListAsync(ct));
            var locations = await db.ScanLocations.AsNoTracking()
                .Select(location => location.Path)
                .ToListAsync(ct);
            var archiveRoots = await db.ArchiveProfiles.AsNoTracking()
                .Where(other => other.RootPath != "")
                .Select(other => other.RootPath)
                .ToListAsync(ct);
            var playlistRoots = await db.Playlists.AsNoTracking()
                .Select(playlist => new { playlist.TargetDirectory, playlist.ArchiveDirectory })
                .ToListAsync(ct);
            var protectedLocations = locations
                .Concat(playlistRoots.SelectMany(playlist => new[]
                {
                    playlist.TargetDirectory,
                    playlist.ArchiveDirectory,
                }).Where(path => !string.IsNullOrWhiteSpace(path))
                    .Select(path => path!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var blocking = protectedLocations.FirstOrDefault(location =>
                (PlaylistRules.PathEquals(location, appPath)
                    || PlaylistRules.PathIsUnder(location, new[] { appPath }))
                && !exemptRoots.Any(root => PlaylistRules.PathEquals(root, location))
                && !archiveRoots.Any(root => PlaylistRules.PathEquals(root, location)
                    || PlaylistRules.PathIsUnder(location, new[] { root })));
            if (blocking is not null)
            {
                return new(false,
                    $"That folder contains the existing folder {blocking}. Choose a folder that does not hide existing music.",
                    null, appPath, "", sameDisk, false, false);
            }
        }

        var serverRaw = string.IsNullOrWhiteSpace(profile.JellyfinLibraryPathInServer)
            ? raw
            : profile.JellyfinLibraryPathInServer.Trim();
        // The Jellyfin path belongs to the Jellyfin host, which may run
        // another OS than this app. Accept a POSIX root or a Windows drive
        // or UNC path, whatever this host would call it. Normalize trailing
        // separators so the remap and the managed root agree.
        serverRaw = TrimServerSeparators(serverRaw);
        if (!IsAbsoluteServerPath(serverRaw))
            return new(false, "The Jellyfin path must be absolute.", null,
                appPath, serverRaw, sameDisk, Directory.Exists(appPath),
                NearestExistingDirectory(appPath) is not null);

        var warning = sameDisk
            ? null
            : "This folder is on a different disk than the selected source. Hardlinks are impossible; enable Allow copies or choose another folder.";
        return new(true, null, warning, appPath, serverRaw, sameDisk,
            Directory.Exists(appPath), NearestExistingDirectory(appPath) is not null,
            source.ProfileId, source.Label);
    }

    /// <summary>
    /// Resolves the connection's chosen files: the primary download, the
    /// default archive, or a named archive destination.
    /// </summary>
    private async Task<SourceChoice> ResolveSourceAsync(
        MediaServerProfile profile, CancellationToken ct)
    {
        var raw = profile.JellyfinLibrarySource?.Trim() ?? "";
        if (raw.Length == 0)
        {
            var musicPath = await _settings.GetAsync("music_path", "/music", ct);
            return new SourceChoice(null, musicPath, "Primary downloads", null);
        }

        if (string.Equals(raw, SyncSourceVariants.DefaultArchive,
                StringComparison.OrdinalIgnoreCase))
        {
            var path = await _settings.GetAsync("archive_path", "", ct);
            if (string.IsNullOrWhiteSpace(path))
            {
                return new SourceChoice(null, null, "Default archive",
                    "The default archive is not set up. Choose another source or create it on the Library page.");
            }
            if (!Directory.Exists(path))
            {
                return new SourceChoice(null, null, "Default archive",
                    "The default archive folder does not exist. Create it or choose another source.");
            }
            var format = await _settings.GetAsync("archive_format", "auto", ct);
            return new SourceChoice(SyncSourceVariants.DefaultArchive, path,
                $"Default archive ({SourceFormat(format)})", null);
        }

        var archive = (await _archiveProfiles.GetAllAsync(ct))
            .FirstOrDefault(other => string.Equals(other.Id, raw, StringComparison.Ordinal));
        if (archive is null)
        {
            return new SourceChoice(null, null, "Archive",
                "The selected archive destination no longer exists. Choose another source.");
        }
        if (!archive.Enabled)
        {
            return new SourceChoice(null, null, archive.Name,
                "The selected archive destination is switched off. Switch it on or choose another source.");
        }
        if (!Directory.Exists(archive.RootPath))
        {
            return new SourceChoice(null, null, archive.Name,
                "The selected archive folder does not exist. Create it or choose another source.");
        }
        return new SourceChoice(archive.Id, archive.RootPath,
            $"{archive.Name} ({SourceFormat(archive.Format)})", null);
    }

    private static string SourceFormat(string? format)
        => string.Equals(ArchiveCopier.NormalizeFormat(format), "auto",
            StringComparison.OrdinalIgnoreCase)
            ? "same file"
            : ArchiveCopier.DescribeFormat(format);

    /// <summary>
    /// Creates or updates the managed history for one Jellyfin connection and
    /// starts the background build. The caller saves the connection first.
    /// </summary>
    public async Task<JellyfinLibraryApplyResult> ApplyAsync(
        MediaServerProfile profile, CancellationToken ct = default)
    {
        var check = await CheckAsync(profile, ct);
        if (!check.Ok)
            throw new InvalidOperationException(check.Error ?? "The Jellyfin library folder is not usable.");
        if (!check.SameFileSystem && !profile.JellyfinLibraryAllowCopies)
            throw new InvalidOperationException(
                "This folder is on a different disk than the selected source. Hardlinks are impossible; enable Allow copies or choose another folder.");

        try
        {
            Directory.CreateDirectory(check.AppPath);
            var test = Path.Combine(check.AppPath, $".mb-write-test-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(test, "ok", ct);
            File.Delete(test);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"MelodyBridge cannot write to {check.AppPath}. Check the folder permissions and the container volume.",
                ex);
        }

        var owner = "jellyfin:" + profile.Id;
        var previous = await _archiveProfiles.GetManagedAsync(profile.Id, ct);
        var managedName = previous?.Name is { Length: > 0 } existingName
            && !string.Equals(existingName, "Jellyfin library", StringComparison.Ordinal)
                ? existingName
                : string.IsNullOrWhiteSpace(profile.Name)
                    ? "Jellyfin library"
                    : $"Jellyfin library ({profile.Name})";
        var nameChanged = previous is null
            || !string.Equals(previous.Name, managedName, StringComparison.Ordinal);
        var otherManaged = await _archiveProfiles.GetAllIncludingManagedAsync(ct);
        if (nameChanged
            && otherManaged.Any(other => other.ManagedBy is not null
                && other.ManagedBy != ArchiveProfileStore.RetiredOwner
                && other.ManagedBy != owner
                && string.Equals(other.Name, managedName, StringComparison.Ordinal)))
        {
            // Two connections with the same display name need distinct
            // warning keys, or one copy clears the other's warning.
            managedName = $"Jellyfin library ({profile.Name}, {profile.Id[..Math.Min(8, profile.Id.Length)]})";
        }

        if (previous is not null
            && !string.Equals(previous.Name, managedName, StringComparison.Ordinal)
            && !otherManaged.Any(other => other.ManagedBy is not null
                && other.ManagedBy != ArchiveProfileStore.RetiredOwner
                && other.ManagedBy != owner
                && string.Equals(other.Name, previous.Name, StringComparison.Ordinal)))
        {
            // A profile created before managed names were unique can change
            // name on this save. Clear the old key only when no other
            // connection still uses it, and before the new name is saved so
            // a failed cleanup can be retried.
            await ClearWarningsAsync(previous.Name, ct);
        }

        var managed = await _archiveProfiles.SaveManagedAsync(new ArchiveProfileEntity
        {
            Id = owner,
            Name = managedName,
            RootPath = check.AppPath,
            Format = "auto",
            Layout = ArchiveProfileLayouts.Album,
            HardLink = true,
            ManagedBy = owner,
            AlwaysInclude = true,
            Enabled = true,
            SourceProfileId = check.SourceProfileId,
        }, ct);

        var customSources = 0;
        foreach (var publish in await _publishProfiles.GetAllAsync(ct))
        {
            if (publish.Kind != OutputTargetType.JellyfinApi
                || !string.Equals(publish.MediaServerProfileId, profile.Id,
                    StringComparison.Ordinal))
                continue;

            var changed = false;
            if (string.IsNullOrWhiteSpace(publish.SourceArchiveProfileId))
            {
                publish.SourceArchiveProfileId = managed.Id;
                changed = true;
            }
            else if (!string.Equals(publish.SourceArchiveProfileId, managed.Id,
                StringComparison.Ordinal))
            {
                // A custom archive is an advanced choice. Leave it alone and
                // tell the settings page instead of silently rewriting it.
                customSources++;
            }

            if (SetRemap(publish.PathRemapRules, check.AppPath, check.ServerPath))
                changed = true;

            if (changed)
                await _publishProfiles.SaveAsync(publish, ct);
        }

        var backfillStarted = _backfill.Start(managed.Id, managed.Name);
        var previousPath = previous is not null
            && !PlaylistRules.PathEquals(previous.RootPath, check.AppPath)
                ? previous.RootPath
                : null;
        _logger.LogInformation(
            "Managed Jellyfin library for {Name}: {Path} ({Storage})",
            profile.Name, check.AppPath,
            check.SameFileSystem ? "hardlinks" : "copies, different filesystem");

        return new JellyfinLibraryApplyResult(
            managed, check.SameFileSystem, customSources, backfillStarted, previousPath);
    }

    /// <summary>Stops maintaining the managed profile but keeps its folder
    /// and files. The hidden row keeps the scan away from the old links.</summary>
    public async Task RemoveAsync(string mediaServerProfileId, CancellationToken ct = default)
    {
        var managed = await _archiveProfiles.GetManagedAsync(mediaServerProfileId, ct);
        if (managed is null) return;
        await _archiveProfiles.RetireManagedAsync(managed.Id, ct);
        _logger.LogInformation(
            "Managed Jellyfin library retired for {Id}; files and scan exclusion kept",
            mediaServerProfileId);
    }

    /// <summary>
    /// Keeps one remap for the managed folder. Clearing the Jellyfin path
    /// removes the mapping instead of leaving a stale rewrite behind.
    /// </summary>
    private static bool SetRemap(
        Dictionary<string, string> rules, string appPath, string serverPath)
    {
        var existing = rules.Keys.FirstOrDefault(key => PlaylistRules.PathEquals(key, appPath));
        if (PlaylistRules.PathEquals(appPath, serverPath))
        {
            if (existing is null) return false;
            rules.Remove(existing);
            return true;
        }

        if (existing is not null)
        {
            if (PlaylistRules.PathEquals(rules[existing], serverPath)
                && string.Equals(existing, appPath, StringComparison.Ordinal))
            {
                return false;
            }
            rules.Remove(existing);
        }

        rules[appPath] = serverPath;
        return true;
    }

    private async Task ClearWarningsAsync(string profileName, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var failed = $"archive copy failed ({profileName}):";
        var unverified = $"archive copy unverified ({profileName}):";
        var warned = await db.Tracks
            .Where(track => track.Warning != null
                && (track.Warning.Contains(failed) || track.Warning.Contains(unverified)))
            .ToListAsync(ct);
        if (warned.Count == 0) return;
        foreach (var track in warned)
            ArchiveCopyService.ClearWarning(track, profileName);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The nearest directory that exists. A new folder still needs a same-disk
    /// check against its parent, not against a path that cannot be stat'ed.
    /// </summary>
    private static string? NearestExistingDirectory(string path)
    {
        var current = path;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (Directory.Exists(current)) return current;
            current = Path.GetDirectoryName(current);
        }
        return null;
    }

    /// <summary>
    /// Removes trailing path separators for either host, while keeping a
    /// POSIX root and a Windows drive root intact.
    /// </summary>
    private static string TrimServerSeparators(string path)
    {
        var trimmed = path.TrimEnd('/', '\\');
        if (trimmed.Length == 0)
            return path.Length > 0 ? path[..1] : path;
        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            return trimmed + "\\";
        return trimmed;
    }

    /// <summary>
    /// True for a POSIX root, a Windows drive root or a UNC path. The
    /// Jellyfin path is resolved on the Jellyfin host, not here, so it is
    /// not checked against this machine's path rules.
    /// </summary>
    private static bool IsAbsoluteServerPath(string path)
    {
        if (path.StartsWith('/')) return true;
        if (path.StartsWith(@"\\")) return true;
        return path.Length >= 3
            && char.IsLetter(path[0])
            && path[1] == ':'
            && (path[2] == '\\' || path[2] == '/');
    }

    private sealed record SourceChoice(
        string? ProfileId,
        string? RootPath,
        string Label,
        string? Error);
}
