using System.Text.RegularExpressions;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

public sealed record HygieneIssueItem(
    string Category,
    string Path,
    string Reason,
    long SizeBytes,
    bool SafeToDelete,
    int? LinkCount = null,
    string? RelatedPath = null);

public sealed record HygieneAuditReport(
    DateTime GeneratedAtUtc,
    int MissingScanLocations,
    int DuplicateSuffixFiles,
    int DualFormatManagedFiles,
    int UnknownMetadataFiles,
    int StalePlaylistFiles,
    int EmptyFolders,
    IReadOnlyList<HygieneIssueItem> Items,
    int StaleTempFiles = 0)
{
    public int TotalIssues => Items.Count;
}

/// <summary>
/// Strictly read-only on-demand audit of music folders, managed Jellyfin
/// libraries, and database scan locations. Never deletes automatically;
/// explicit user-confirmed deletion refuses to remove the last copy of a
/// file or any file referenced by a track row.
/// </summary>
public sealed class LibraryHygieneAuditService
{
    private static readonly Regex DupSuffixRegex = new(
        @" \(\d+\)\.[a-z0-9]+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DuplicateNameSuffixRegex = new(
        @" \(\d+\)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MbOldBackupRegex = new(
        @"\.mb-old-[a-z0-9]{6,}$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly TimeSpan StaleTempAge = TimeSpan.FromHours(24);

    private static readonly HashSet<string> TempExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".part", ".ytdl", ".tmp",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".opus", ".ogg", ".m4a", ".aac", ".wav", ".webm",
    };

    private static readonly HardLinkService HardLinks = new();

    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly SettingsStore _settings;
    private readonly ILogger<LibraryHygieneAuditService> _logger;

    public LibraryHygieneAuditService(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        SettingsStore settings,
        ILogger<LibraryHygieneAuditService> logger)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _logger = logger;
    }

    public async Task<HygieneAuditReport> ScanAsync(CancellationToken ct = default)
    {
        var items = new List<HygieneIssueItem>();
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        var scanLocations = await db.ScanLocations.AsNoTracking().ToListAsync(ct);
        var playlists = await db.Playlists.AsNoTracking().ToListAsync(ct);
        var managedProfiles = await db.ArchiveProfiles.AsNoTracking()
            .Where(p => p.Enabled && p.ManagedBy != null && p.RootPath != "")
            .ToListAsync(ct);
        var allArchiveRoots = await db.ArchiveProfiles.AsNoTracking()
            .Where(p => p.Enabled && p.RootPath != "")
            .Select(p => p.RootPath)
            .ToListAsync(ct);
        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        var hasActiveDownload = await db.Tracks.AsNoTracking()
            .AnyAsync(t => t.DownloadStatus == "in_progress", ct);
        var tempCutoffUtc = DateTime.UtcNow - StaleTempAge;

        var referencedPaths = new HashSet<string>(FileRelocator.PathComparer);
        foreach (var p in await db.Tracks.AsNoTracking()
                     .Where(t => t.CurrentPath != null || t.ArchivePath != null)
                     .Select(t => new { t.CurrentPath, t.ArchivePath })
                     .ToListAsync(ct))
        {
            if (!string.IsNullOrWhiteSpace(p.CurrentPath)) referencedPaths.Add(p.CurrentPath);
            if (!string.IsNullOrWhiteSpace(p.ArchivePath)) referencedPaths.Add(p.ArchivePath);
        }
        foreach (var cp in await db.TrackArchiveCopies.AsNoTracking()
                     .Where(c => c.Path != null)
                     .Select(c => c.Path!)
                     .ToListAsync(ct))
        {
            referencedPaths.Add(cp);
        }
        var configuredM3uFolders = new HashSet<string>(FileRelocator.PathComparer);
        foreach (var jobM3u in await db.SyncJobs.AsNoTracking()
                     .Where(j => j.M3uOutputPath != null && j.M3uOutputPath != "")
                     .Select(j => j.M3uOutputPath!)
                     .ToListAsync(ct))
        {
            referencedPaths.Add(jobM3u);
        }
        foreach (var ruleFolder in await db.SyncRuleProfiles.AsNoTracking()
                     .Where(r => r.M3uOutputFolder != null && r.M3uOutputFolder != "")
                     .Select(r => r.M3uOutputFolder!)
                     .ToListAsync(ct))
        {
            configuredM3uFolders.Add(ruleFolder);
        }

        // 1. Missing scan locations
        foreach (var loc in scanLocations)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(loc.Path) && !Directory.Exists(loc.Path))
            {
                items.Add(new HygieneIssueItem(
                    "missing_scan_location",
                    loc.Path,
                    "Configured scan folder does not exist on disk.",
                    0,
                    SafeToDelete: false));
            }
        }

        // 2. Managed Jellyfin libraries: dual .flac/.opus, (2)/(3) duplicates, Unknown Artist/Album, empty dirs
        var seenEmptyDirs = new HashSet<string>(FileRelocator.PathComparer);
        foreach (var profile in managedProfiles)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(profile.RootPath)) continue;

            foreach (var dir in SafeEnumerateDirs(profile.RootPath))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any() && seenEmptyDirs.Add(dir))
                    {
                        items.Add(new HygieneIssueItem(
                            "empty_folder",
                            dir,
                            "Empty folder inside managed Jellyfin library.",
                            0,
                            SafeToDelete: true));
                    }
                }
                catch
                {
                    // Ignore unreadable directories during read-only audit.
                }
            }

            var opusBases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var files = SafeEnumerateFiles(profile.RootPath);
            foreach (var file in files)
            {
                if (string.Equals(Path.GetExtension(file), ".opus", StringComparison.OrdinalIgnoreCase))
                {
                    var key = $"{Path.GetDirectoryName(file)}|{Path.GetFileNameWithoutExtension(file)}";
                    opusBases.TryAdd(key, file);
                }
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var ext = Path.GetExtension(file);
                if (!AudioExtensions.Contains(ext)) continue;
                var size = SafeFileSize(file);
                var links = HardLinks.LinkCount(file);
                var isReferenced = referencedPaths.Contains(file);
                var safeRedundant = !isReferenced && links is > 1;

                if (string.Equals(ext, ".flac", StringComparison.OrdinalIgnoreCase))
                {
                    var key = $"{Path.GetDirectoryName(file)}|{Path.GetFileNameWithoutExtension(file)}";
                    if (opusBases.TryGetValue(key, out var opusTwin))
                    {
                        items.Add(new HygieneIssueItem(
                            "dual_format_managed",
                            file,
                            "FLAC file sits alongside a matching Opus file in the managed Jellyfin library.",
                            size,
                            SafeToDelete: safeRedundant,
                            LinkCount: links,
                            RelatedPath: opusTwin));
                    }
                }

                if (DupSuffixRegex.IsMatch(file))
                {
                    items.Add(new HygieneIssueItem(
                        "duplicate_suffix",
                        file,
                        isReferenced
                            ? "Filename has a duplicate suffix like (2) and is still referenced in the database."
                            : "Filename has a duplicate suffix like (2) and has no database reference.",
                        size,
                        SafeToDelete: safeRedundant,
                        LinkCount: links));
                }

                if (file.Contains($"{Path.DirectorySeparatorChar}Unknown Artist{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                    || file.Contains($"{Path.DirectorySeparatorChar}Unknown Album{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    var melodyId = TaglibHelper.ReadMelodyId(file);
                    var reason = string.IsNullOrWhiteSpace(melodyId)
                        ? "Missing artist/album folder metadata and no MELODY_ID tag."
                        : "Missing artist or album tag (placed in Unknown folder).";
                    items.Add(new HygieneIssueItem(
                        "unknown_metadata",
                        file,
                        reason,
                        size,
                        SafeToDelete: false,
                        LinkCount: links));
                }
            }
        }

        // 3. Stale .m3u/.m3u8 files, stale partial/temp files & empty folders under music_path and enabled archive roots
        var seenTempFiles = new HashSet<string>(FileRelocator.PathComparer);
        var tempScanRoots = new HashSet<string>(FileRelocator.PathComparer);
        if (!string.IsNullOrWhiteSpace(musicPath) && Directory.Exists(musicPath))
            tempScanRoots.Add(musicPath);
        foreach (var root in allArchiveRoots)
        {
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                tempScanRoots.Add(root);
        }

        foreach (var scanRoot in tempScanRoots)
        {
            foreach (var file in SafeEnumerateFiles(scanRoot))
            {
                ct.ThrowIfCancellationRequested();
                if (!seenTempFiles.Add(file)) continue;
                if (!IsStaleTempFileName(file)) continue;
                if (referencedPaths.Contains(file)) continue;
                if (!IsOlderThan(file, tempCutoffUtc)) continue;

                items.Add(new HygieneIssueItem(
                    "stale_temp",
                    file,
                    hasActiveDownload
                        ? "Temporary or partial download older than 24 hours (review while a download is running)."
                        : "Temporary or partial download older than 24 hours with no database reference.",
                    SafeFileSize(file),
                    SafeToDelete: !hasActiveDownload));
            }
        }

        if (!string.IsNullOrWhiteSpace(musicPath) && Directory.Exists(musicPath))
        {
            var playlistNames = playlists
                .Select(p => PlaylistRules.FolderNameFor(p.Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var m3u in SafeEnumerateFiles(musicPath)
                         .Where(f => f.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)))
            {
                ct.ThrowIfCancellationRequested();
                var isConfiguredM3u = referencedPaths.Contains(m3u)
                    || configuredM3uFolders.Any(folder => PlaylistRules.PathIsUnder(m3u, new[] { folder }));
                if (isConfiguredM3u)
                {
                    continue;
                }
                items.Add(new HygieneIssueItem(
                    "stale_m3u",
                    m3u,
                    "Playlist file sitting inside the music folder.",
                    SafeFileSize(m3u),
                    SafeToDelete: true));
            }

            foreach (var dir in SafeEnumerateDirs(musicPath))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any() && seenEmptyDirs.Add(dir))
                    {
                        var leaf = Path.GetFileName(dir);
                        var isPlaylistHome = playlistNames.Contains(leaf);
                        items.Add(new HygieneIssueItem(
                            "empty_folder",
                            dir,
                            isPlaylistHome
                                ? "Empty playlist folder."
                                : "Empty folder not referenced by any file.",
                            0,
                            SafeToDelete: !isPlaylistHome));
                    }
                }
                catch
                {
                    // Ignore unreadable directories during read-only audit.
                }
            }
        }

        var report = new HygieneAuditReport(
            DateTime.UtcNow,
            items.Count(i => i.Category == "missing_scan_location"),
            items.Count(i => i.Category == "duplicate_suffix"),
            items.Count(i => i.Category == "dual_format_managed"),
            items.Count(i => i.Category == "unknown_metadata"),
            items.Count(i => i.Category == "stale_m3u"),
            items.Count(i => i.Category == "empty_folder"),
            items,
            items.Count(i => i.Category == "stale_temp"));

        _logger.LogInformation(
            "Library hygiene audit completed: {Total} findings ({Missing} missing scan folders, {Dual} dual-format, {Dup} duplicate suffixes, {Unknown} unknown metadata, {M3u} stale m3u, {Temp} stale temp, {Empty} empty folders)",
            report.TotalIssues, report.MissingScanLocations, report.DualFormatManagedFiles,
            report.DuplicateSuffixFiles, report.UnknownMetadataFiles, report.StalePlaylistFiles,
            report.StaleTempFiles, report.EmptyFolders);

        return report;
    }

    /// <summary>
    /// Removes only explicitly confirmed items that pass safety checks:
    /// never deletes a track's last copy on disk (LinkCount must be > 1 for
    /// audio files) and never deletes a path still referenced in SQLite.
    /// </summary>
    public async Task<(int Deleted, int Skipped, IReadOnlyList<string> Errors)> DeleteConfirmedAsync(
        IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        if (paths.Count == 0) return (0, 0, Array.Empty<string>());

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var referencedPaths = new HashSet<string>(FileRelocator.PathComparer);
        foreach (var p in await db.Tracks.AsNoTracking()
                     .Where(t => t.CurrentPath != null || t.ArchivePath != null)
                     .Select(t => new { t.CurrentPath, t.ArchivePath })
                     .ToListAsync(ct))
        {
            if (!string.IsNullOrWhiteSpace(p.CurrentPath)) referencedPaths.Add(p.CurrentPath);
            if (!string.IsNullOrWhiteSpace(p.ArchivePath)) referencedPaths.Add(p.ArchivePath);
        }
        foreach (var cp in await db.TrackArchiveCopies.AsNoTracking()
                     .Where(c => c.Path != null)
                     .Select(c => c.Path!)
                     .ToListAsync(ct))
        {
            referencedPaths.Add(cp);
        }
        foreach (var jobM3u in await db.SyncJobs.AsNoTracking()
                     .Where(j => j.M3uOutputPath != null && j.M3uOutputPath != "")
                     .Select(j => j.M3uOutputPath!)
                     .ToListAsync(ct))
        {
            referencedPaths.Add(jobM3u);
        }
        var configuredM3uFolders = (await db.SyncRuleProfiles.AsNoTracking()
            .Where(r => r.M3uOutputFolder != null && r.M3uOutputFolder != "")
            .Select(r => r.M3uOutputFolder!)
            .ToListAsync(ct)).ToArray();
        var managedRoots = await db.ArchiveProfiles.AsNoTracking()
            .Where(p => p.Enabled && p.ManagedBy != null && p.RootPath != "")
            .Select(p => p.RootPath)
            .ToListAsync(ct);
        var protectedRoots = new HashSet<string>(FileRelocator.PathComparer);
        var musicPath = await _settings.GetAsync("music_path", "/music", ct);
        if (!string.IsNullOrWhiteSpace(musicPath)) protectedRoots.Add(NormalizePath(musicPath));
        foreach (var loc in await db.ScanLocations.AsNoTracking().Select(l => l.Path).ToListAsync(ct))
        {
            if (!string.IsNullOrWhiteSpace(loc)) protectedRoots.Add(NormalizePath(loc));
        }
        foreach (var root in await db.ArchiveProfiles.AsNoTracking().Where(p => p.RootPath != "").Select(p => p.RootPath).ToListAsync(ct))
        {
            if (!string.IsNullOrWhiteSpace(root)) protectedRoots.Add(NormalizePath(root));
        }
        var hasActiveDownload = await db.Tracks.AsNoTracking()
            .AnyAsync(t => t.DownloadStatus == "in_progress", ct);
        var tempCutoffUtc = DateTime.UtcNow - StaleTempAge;

        var deleted = 0;
        var skipped = 0;
        var errors = new List<string>();
        foreach (var raw in paths.Distinct(FileRelocator.PathComparer))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (string.IsNullOrWhiteSpace(raw) || referencedPaths.Contains(raw) || IsReparsePoint(raw))
                {
                    skipped++;
                    continue;
                }

                if (Directory.Exists(raw))
                {
                    if (protectedRoots.Contains(NormalizePath(raw)) || Directory.EnumerateFileSystemEntries(raw).Any())
                    {
                        skipped++;
                        continue;
                    }
                    Directory.Delete(raw);
                    deleted++;
                    continue;
                }

                if (!File.Exists(raw))
                {
                    skipped++;
                    continue;
                }

                var ext = Path.GetExtension(raw);
                if (IsStaleTempFileName(raw))
                {
                    if (hasActiveDownload || !IsOlderThan(raw, tempCutoffUtc))
                    {
                        skipped++;
                        continue;
                    }
                    File.Delete(raw);
                    deleted++;
                    continue;
                }
                if ((ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase)
                     || ext.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
                    && configuredM3uFolders.Length > 0
                    && PlaylistRules.PathIsUnder(raw, configuredM3uFolders))
                {
                    skipped++;
                    continue;
                }
                // Re-read the link count right before deleting each file so selecting
                // multiple hardlinks of the same recording in one batch never removes
                // the last copy on disk.
                if (AudioExtensions.Contains(ext) && HardLinks.LinkCount(raw) is not > 1)
                {
                    var inManagedRoot = managedRoots.Count > 0 && PlaylistRules.PathIsUnder(raw, managedRoots);
                    var hasHealthySibling = inManagedRoot && HasSiblingAudioInDirectory(raw, referencedPaths);
                    if (!hasHealthySibling)
                    {
                        skipped++;
                        continue;
                    }
                }

                File.Delete(raw);
                deleted++;
            }
            catch (Exception ex)
            {
                errors.Add($"{raw}: {ex.Message}");
                _logger.LogWarning(ex, "Hygiene cleanup could not remove {Path}", raw);
            }
        }

        _logger.LogInformation(
            "Library hygiene cleanup finished: {Deleted} removed, {Skipped} skipped safely, {Errors} errors",
            deleted, skipped, errors.Count);
        return (deleted, skipped, errors);
    }

    private static bool HasSiblingAudioInDirectory(string path, HashSet<string> referencedPaths)
    {
        var dir = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        var baseName = StripDuplicateSuffix(Path.GetFileNameWithoutExtension(path));
        if (baseName.Length == 0) return false;
        foreach (var other in Directory.EnumerateFiles(dir))
        {
            if (FileRelocator.PathComparer.Equals(other, path)) continue;
            if (!AudioExtensions.Contains(Path.GetExtension(other))) continue;
            if (!referencedPaths.Contains(other)) continue;
            var otherBase = StripDuplicateSuffix(Path.GetFileNameWithoutExtension(other));
            if (string.Equals(otherBase, baseName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string StripDuplicateSuffix(string name)
    {
        var match = DuplicateNameSuffixRegex.Match(name);
        return match.Success ? name[..match.Index].Trim() : name.Trim();
    }

    internal static bool IsStaleTempFileName(string path)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(name)) return false;
        var ext = Path.GetExtension(name);
        if (TempExtensions.Contains(ext)) return true;
        return MbOldBackupRegex.IsMatch(name);
    }

    private static bool IsOlderThan(string path, DateTime cutoffUtc)
    {
        try { return File.GetLastWriteTimeUtc(path) < cutoffUtc; }
        catch { return false; }
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
        catch { return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string root)
    {
        var results = new List<string>();
        var pending = new Stack<string>();
        if (!IsReparsePoint(root))
            pending.Push(root);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current); }
            catch { continue; }
            foreach (var file in files)
            {
                if (!IsReparsePoint(file))
                    results.Add(file);
            }

            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(current); }
            catch { continue; }
            foreach (var dir in dirs)
            {
                if (!IsReparsePoint(dir))
                    pending.Push(dir);
            }
        }
        return results;
    }

    private static IEnumerable<string> SafeEnumerateDirs(string root)
    {
        var results = new List<string>();
        var pending = new Stack<string>();
        if (!IsReparsePoint(root))
            pending.Push(root);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(current); }
            catch { continue; }
            foreach (var dir in dirs)
            {
                if (IsReparsePoint(dir)) continue;
                results.Add(dir);
                pending.Push(dir);
            }
        }
        return results;
    }

    private static long SafeFileSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }
}
