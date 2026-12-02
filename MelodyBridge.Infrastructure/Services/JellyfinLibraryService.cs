using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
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
    bool CanCreate);

/// <summary>What applying the managed Jellyfin library changed.</summary>
public sealed record JellyfinLibraryApplyResult(
    ArchiveProfileEntity ManagedProfile,
    bool SameFileSystem,
    int CustomSourceProfiles,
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
    private readonly ILogger<JellyfinLibraryService> _logger;

    public JellyfinLibraryService(
        ArchiveProfileStore archiveProfiles,
        SyncRuleProfileStore publishProfiles,
        ArchiveBackfillService backfill,
        SettingsStore settings,
        IHardLinkService hardLinks,
        ILogger<JellyfinLibraryService> logger)
    {
        _archiveProfiles = archiveProfiles;
        _publishProfiles = publishProfiles;
        _backfill = backfill;
        _settings = settings;
        _hardLinks = hardLinks;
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
            appPath = Path.GetFullPath(raw);
        }
        catch (Exception ex)
        {
            return new(false, "That folder path is not valid: " + ex.Message,
                null, raw, "", false, false, false);
        }

        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var sameDisk = true;
        if (!string.IsNullOrWhiteSpace(musicPath))
        {
            string musicFull;
            try { musicFull = Path.GetFullPath(musicPath.Trim()); }
            catch { musicFull = musicPath.Trim(); }

            // A folder inside the music root is fine: the scanner skips
            // archive roots and the managed root gets its own location. The
            // root itself is not, because that would put the library next to
            // the playlist folders instead of in its own folder.
            if (PlaylistRules.PathEquals(appPath, musicFull))
            {
                return new(false,
                    "Choose a folder inside the music root, not the root itself. For example /music/jellyfin.",
                    null, appPath, "", false, false, false);
            }

            var ancestor = NearestExistingDirectory(appPath);
            sameDisk = ancestor is not null && _hardLinks.SameFileSystem(musicFull, ancestor);
        }

        var serverRaw = string.IsNullOrWhiteSpace(profile.JellyfinLibraryPathInServer)
            ? raw
            : profile.JellyfinLibraryPathInServer.Trim();
        // The Jellyfin path belongs to the Jellyfin host, which may run
        // another OS than this app. Accept a POSIX root or a Windows drive
        // or UNC path, whatever this host would call it.
        if (!IsAbsoluteServerPath(serverRaw))
            return new(false, "The Jellyfin path must be absolute.", null,
                appPath, serverRaw, sameDisk, Directory.Exists(appPath),
                NearestExistingDirectory(appPath) is not null);

        var warning = sameDisk
            ? null
            : "This folder is on a different disk. Hardlinks are impossible; enable Allow copies or choose another folder.";
        return new(true, null, warning, appPath, serverRaw, sameDisk,
            Directory.Exists(appPath), NearestExistingDirectory(appPath) is not null);
    }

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
                "This folder is on a different disk. Hardlinks are impossible; enable Allow copies or choose another folder.");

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
        var managed = await _archiveProfiles.SaveManagedAsync(new ArchiveProfileEntity
        {
            Id = owner,
            Name = "Jellyfin library",
            RootPath = check.AppPath,
            Format = "auto",
            Layout = ArchiveProfileLayouts.Album,
            HardLink = true,
            ManagedBy = owner,
            AlwaysInclude = true,
            Enabled = true,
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

            if (!PlaylistRules.PathEquals(check.AppPath, check.ServerPath))
            {
                if (!publish.PathRemapRules.TryGetValue(check.AppPath, out var mapped)
                    || !PlaylistRules.PathEquals(mapped, check.ServerPath))
                {
                    publish.PathRemapRules[check.AppPath] = check.ServerPath;
                    changed = true;
                }
            }

            if (changed)
                await _publishProfiles.SaveAsync(publish, ct);
        }

        _backfill.Start(managed.Id, "Jellyfin library");
        var previousPath = previous is not null
            && !PlaylistRules.PathEquals(previous.RootPath, check.AppPath)
                ? previous.RootPath
                : null;
        _logger.LogInformation(
            "Managed Jellyfin library for {Name}: {Path} ({Storage})",
            profile.Name, check.AppPath,
            check.SameFileSystem ? "hardlinks" : "copies, different filesystem");

        return new JellyfinLibraryApplyResult(
            managed, check.SameFileSystem, customSources, previousPath);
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
}
