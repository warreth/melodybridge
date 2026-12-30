using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

public sealed record PreflightWarning(
    string Code,
    string Title,
    string Message,
    string? Path = null,
    string? SecondaryPath = null);

public sealed record PreflightReport(
    DateTimeOffset CheckedAtUtc,
    IReadOnlyList<PreflightWarning> Warnings)
{
    public bool HasWarnings => Warnings.Count > 0;
}

/// <summary>
/// Checks startup folder permissions (PUID/PGID) and verifies that real
/// hardlinks work between configured storage roots (catching separate Docker
/// mounts such as /downloads and /library). Never throws or blocks startup.
/// </summary>
public sealed class StartupPreflightService
{
    public const string PathNotWritableCode = "path_not_writable";
    public const string HardLinkUnavailableCode = "hardlink_unavailable";

    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SettingsStore _settings;
    private readonly HardLinkService _hardLinks;
    private readonly ILogger<StartupPreflightService> _logger;
    private readonly Func<string, string?> _writeProbe;
    private readonly Func<string, string, (bool Ok, string? Reason)> _hardLinkProbe;
    private PreflightReport _latest = new(DateTimeOffset.MinValue, Array.Empty<PreflightWarning>());

    public StartupPreflightService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        HardLinkService hardLinks,
        ILogger<StartupPreflightService> logger)
        : this(dbFactory, settings, hardLinks, logger, null, null)
    {
    }

    /// <summary>Test seam for deterministic permission and cross-device checks.</summary>
    internal StartupPreflightService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        HardLinkService hardLinks,
        ILogger<StartupPreflightService> logger,
        Func<string, string?>? writeProbe,
        Func<string, string, (bool Ok, string? Reason)>? hardLinkProbe)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _hardLinks = hardLinks;
        _logger = logger;
        _writeProbe = writeProbe ?? DefaultWriteProbe;
        _hardLinkProbe = hardLinkProbe ?? DefaultHardLinkProbe;
    }

    public PreflightReport Latest => Volatile.Read(ref _latest);

    public async Task<PreflightReport> RunAsync(CancellationToken ct = default)
    {
        var warnings = new List<PreflightWarning>();
        var writableRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var defaultMusic = OperatingSystem.IsWindows() ? string.Empty : "/music";
            var musicPath = (await _settings.GetAsync("music_path", defaultMusic, ct))?.Trim() ?? string.Empty;
            var archivePath = (await _settings.GetAsync("archive_path", string.Empty, ct))?.Trim() ?? string.Empty;
            var playlistPath = (await _settings.GetAsync("playlist_path", string.Empty, ct))?.Trim() ?? string.Empty;

            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var downloadsPlaylist = await db.Playlists.AsNoTracking()
                .FirstOrDefaultAsync(p => p.IsSystemDownloads, ct);
            var archiveProfiles = await db.ArchiveProfiles.AsNoTracking().ToListAsync(ct);

            var pathsToCheck = new List<(string Label, string Path)>();
            if (!string.IsNullOrWhiteSpace(musicPath))
            {
                pathsToCheck.Add(("Music folder", musicPath));
            }
            if (!string.IsNullOrWhiteSpace(archivePath))
            {
                pathsToCheck.Add(("Default archive folder", archivePath));
            }
            if (!string.IsNullOrWhiteSpace(playlistPath))
            {
                pathsToCheck.Add(("Playlists folder", playlistPath));
            }

            var downloadsDir = downloadsPlaylist?.TargetDirectory?.Trim();
            if (!string.IsNullOrWhiteSpace(downloadsDir))
            {
                pathsToCheck.Add(("Downloads folder", downloadsDir));
            }

            foreach (var archive in archiveProfiles)
            {
                if (!archive.Enabled || string.IsNullOrWhiteSpace(archive.RootPath)) continue;
                var label = string.IsNullOrWhiteSpace(archive.ManagedBy)
                    ? $"Archive folder ({archive.Name})"
                    : $"Managed library ({archive.Name})";
                pathsToCheck.Add((label, archive.RootPath.Trim()));
            }

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (label, rawPath) in pathsToCheck)
            {
                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(rawPath);
                }
                catch
                {
                    continue;
                }
                if (!seenPaths.Add(fullPath)) continue;

                var probeError = _writeProbe(fullPath);
                if (probeError is not null)
                {
                    var message = $"MelodyBridge cannot write to {fullPath} ({label}). Fix folder permissions on the host or set PUID and PGID to match the folder owner.";
                    warnings.Add(new PreflightWarning(
                        PathNotWritableCode,
                        $"{label} is not writable",
                        message,
                        fullPath));
                    _logger.LogWarning("Startup pre-flight: {Message} (reason: {Reason})", message, probeError);
                }
                else
                {
                    writableRoots.Add(fullPath);
                }
            }

            // Hardlink checks across configured pairs that expect hardlinking.
            var profilesById = archiveProfiles
                .Where(p => !string.IsNullOrWhiteSpace(p.Id))
                .ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            var pairs = new List<(string Left, string Right, string Label)>();
            var fullMusic = string.IsNullOrWhiteSpace(musicPath) ? null : SafeFullPath(musicPath);
            var fullDefaultArchive = string.IsNullOrWhiteSpace(archivePath) ? null : SafeFullPath(archivePath);

            if (fullMusic is not null && fullDefaultArchive is not null && !PathsEqual(fullMusic, fullDefaultArchive))
            {
                pairs.Add((fullMusic, fullDefaultArchive, "music and default archive folders"));
            }

            if (fullMusic is not null && !string.IsNullOrWhiteSpace(downloadsDir))
            {
                var fullDownloads = SafeFullPath(downloadsDir);
                if (fullDownloads is not null && !PathsEqual(fullMusic, fullDownloads))
                {
                    pairs.Add((fullMusic, fullDownloads, "music and Downloads folders"));
                }
            }

            foreach (var archive in archiveProfiles)
            {
                if (!archive.Enabled || string.IsNullOrWhiteSpace(archive.RootPath)) continue;
                var isManaged = !string.IsNullOrWhiteSpace(archive.ManagedBy);
                if (!archive.HardLink && !isManaged) continue;

                var fullTarget = SafeFullPath(archive.RootPath);
                if (fullTarget is null) continue;

                string? sourceRoot = fullMusic;
                if (string.Equals(archive.SourceProfileId, "default", StringComparison.OrdinalIgnoreCase)
                    && fullDefaultArchive is not null)
                {
                    sourceRoot = fullDefaultArchive;
                }
                else if (!string.IsNullOrWhiteSpace(archive.SourceProfileId)
                         && !string.Equals(archive.SourceProfileId, "default", StringComparison.OrdinalIgnoreCase)
                         && profilesById.TryGetValue(archive.SourceProfileId, out var sourceProfile)
                         && !string.IsNullOrWhiteSpace(sourceProfile.RootPath))
                {
                    sourceRoot = SafeFullPath(sourceProfile.RootPath);
                }

                if (sourceRoot is not null && !PathsEqual(sourceRoot, fullTarget))
                {
                    var label = isManaged
                        ? $"managed library '{archive.Name}'"
                        : $"archive folder '{archive.Name}'";
                    pairs.Add((sourceRoot, fullTarget, label));
                }
            }

            var seenPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (left, right, label) in pairs)
            {
                if (!writableRoots.Contains(left) || !writableRoots.Contains(right)) continue;
                var pairKey = string.CompareOrdinal(left, right) <= 0 ? $"{left}|{right}" : $"{right}|{left}";
                if (!seenPairs.Add(pairKey)) continue;

                var (ok, reason) = _hardLinkProbe(left, right);
                if (!ok)
                {
                    var message = $"Hardlinks do not work between {left} and {right}. Mount one shared /music volume in Docker instead of separate folders so files link without copying.";
                    warnings.Add(new PreflightWarning(
                        HardLinkUnavailableCode,
                        $"Hardlinks unavailable ({label})",
                        message,
                        left,
                        right));
                    _logger.LogWarning("Startup pre-flight: {Message} (reason: {Reason})", message, reason);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Startup pre-flight checks failed unexpectedly");
        }

        var report = new PreflightReport(DateTimeOffset.UtcNow, warnings);
        Volatile.Write(ref _latest, report);
        return report;
    }

    private string? DefaultWriteProbe(string path)
    {
        try
        {
            // Refuse to probe through a regular file occupying the path.
            if (File.Exists(path))
            {
                return "Path points to an existing file instead of a directory.";
            }

            var probeDir = path;
            var created = false;
            if (!Directory.Exists(probeDir))
            {
                var ancestor = FindNearestExistingDirectory(probeDir);
                if (ancestor is null)
                {
                    return "Folder does not exist and no parent folder is accessible.";
                }
                probeDir = ancestor;
            }

            var probeFile = Path.Combine(probeDir, $".mb-preflight-{Guid.NewGuid():N}");
            try
            {
                File.WriteAllBytes(probeFile, new byte[] { 1 });
                created = true;
                return null;
            }
            finally
            {
                if (created)
                {
                    TryDelete(probeFile);
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
                                   or IOException
                                   or NotSupportedException
                                   or ArgumentException)
        {
            return ex.Message;
        }
    }

    private (bool Ok, string? Reason) DefaultHardLinkProbe(string dirA, string dirB)
    {
        var probeA = Directory.Exists(dirA) ? dirA : FindNearestExistingDirectory(dirA);
        var probeB = Directory.Exists(dirB) ? dirB : FindNearestExistingDirectory(dirB);
        if (probeA is null || probeB is null)
        {
            return (true, null);
        }
        dirA = probeA;
        dirB = probeB;

        if (!_hardLinks.SameFileSystem(dirA, dirB))
        {
            return (false, "Paths are on different filesystems.");
        }

        var id = Guid.NewGuid().ToString("N");
        var src = Path.Combine(dirA, $".mb-hl-src-{id}");
        var dst = Path.Combine(dirB, $".mb-hl-dst-{id}");
        try
        {
            File.WriteAllBytes(src, new byte[] { 1 });
            _hardLinks.Create(dst, src);
            return File.Exists(dst)
                ? (true, null)
                : (false, "Hardlink probe file was not created.");
        }
        catch (Exception ex) when (ex is IOException
                                   or UnauthorizedAccessException
                                   or PlatformNotSupportedException
                                   or NotSupportedException)
        {
            return (false, ex.Message);
        }
        finally
        {
            TryDelete(dst);
            TryDelete(src);
        }
    }

    private static string? FindNearestExistingDirectory(string path)
    {
        var current = path;
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (Directory.Exists(current)) return current;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) || PathsEqual(parent, current)) return null;
            current = parent;
        }
        return null;
    }

    private static string? SafeFullPath(string raw)
    {
        try
        {
            return Path.GetFullPath(raw.Trim());
        }
        catch
        {
            return null;
        }
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(
            a.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            b.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temp probe files.
        }
    }
}
