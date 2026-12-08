using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Infrastructure.Services;

public enum LeftoverClassification
{
    Safe,
    Review,
    Kept,
}

public enum LeftoverKind
{
    PartialDownload,
    TemporaryFile,
    OrphanArchiveCopy,
    EmptyFolder,
    UntrackedAudio,
    LastCopy,
    Symlink,
    Unreadable,
}

/// <summary>One classified leftover candidate.</summary>
public sealed record LeftoverFinding(
    string Path,
    string Root,
    LeftoverKind Kind,
    LeftoverClassification Classification,
    string Reason,
    long SizeBytes,
    long FreedBytes,
    bool IsDirectory = false)
{
    public bool Preselected => Classification == LeftoverClassification.Safe;
}

public sealed record LeftoverRootError(string Root, string Message);

public sealed record LeftoverScanProgress(int Done, int Total, string Root);

public sealed record LeftoverScanResult(
    DateTime CheckedAt,
    IReadOnlyList<CleanupRoot> Roots,
    IReadOnlyList<LeftoverFinding> Findings,
    IReadOnlyList<LeftoverRootError> Errors)
{
    public IReadOnlyList<LeftoverFinding> Files
        => Findings.Where(finding => !finding.IsDirectory).ToList();

    public IReadOnlyList<LeftoverFinding> EmptyFolders
        => Findings.Where(finding => finding.IsDirectory).ToList();

    public int SafeFileCount => Files.Count(finding =>
        finding.Classification == LeftoverClassification.Safe);

    public int ReviewFileCount => Files.Count(finding =>
        finding.Classification == LeftoverClassification.Review);

    public int KeptFileCount => Files.Count(finding =>
        finding.Classification == LeftoverClassification.Kept);

    public long SafeFreedBytes => Files
        .Where(finding => finding.Classification == LeftoverClassification.Safe)
        .Sum(finding => finding.FreedBytes);
}

/// <summary>
/// Read-only scan of the allowlisted library roots. Never follows a symlink
/// or a reparse point, never reads outside a configured root, and never
/// changes a database row or a file. A root that cannot be read is reported
/// without stopping the other roots.
/// </summary>
public sealed class LeftoverScanService
{
    private static readonly string[] AudioExtensions =
    {
        ".mp3", ".flac", ".ogg", ".opus", ".m4a", ".aac", ".wav", ".webm",
    };

    private static readonly string[] TempMarkers =
    {
        ".mb-tmp-", ".mb-old-", ".mb-previous-", ".mb-qobuz-", ".mb-tidal-",
        ".mb-case-probe-",
    };

    private readonly DestinationGuard _guard;
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly IHardLinkService _hardLinks;
    private readonly ITrackClaimRegistry _claims;
    private readonly ILogger _logger;

    public LeftoverScanService(
        DestinationGuard guard,
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        IHardLinkService hardLinks,
        ITrackClaimRegistry claims,
        ILogger? logger = null)
    {
        _guard = guard;
        _dbFactory = dbFactory;
        _hardLinks = hardLinks;
        _claims = claims;
        _logger = logger ?? NullLogger.Instance;
    }

    public async Task<LeftoverScanResult> ScanAsync(
        IProgress<LeftoverScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        var snapshot = await _guard.LoadAsync(ct);
        var references = await LoadReferencesAsync(ct);
        var findings = await Task.Run(
            () => ScanRoots(snapshot, references, progress, ct), ct);
        return new LeftoverScanResult(
            DateTime.UtcNow, snapshot.Roots, findings.Findings, findings.Errors);
    }

    private (List<LeftoverFinding> Findings, List<LeftoverRootError> Errors) ScanRoots(
        DestinationSnapshot snapshot, ScanReferences references,
        IProgress<LeftoverScanProgress>? progress, CancellationToken ct)
    {
        var findings = new Dictionary<string, LeftoverFinding>(
            DestinationGuard.PathComparer);
        var errors = new List<LeftoverRootError>();
        var roots = snapshot.Roots;
        for (var index = 0; index < roots.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var root = roots[index];
            progress?.Report(new LeftoverScanProgress(index, roots.Count, root.Path));
            if (!Directory.Exists(root.Path))
            {
                errors.Add(new LeftoverRootError(root.Path, "The folder does not exist."));
                continue;
            }
            if (IsSymlink(root.Path))
            {
                errors.Add(new LeftoverRootError(
                    root.Path, "The folder is a symbolic link and is not read."));
                continue;
            }

            var pending = new Stack<string>();
            pending.Push(root.Path);
            try
            {
                while (pending.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var directory = pending.Pop();
                    List<string> entries;
                    try
                    {
                        entries = Directory.EnumerateFileSystemEntries(directory).ToList();
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        errors.Add(new LeftoverRootError(root.Path, ex.Message));
                        break;
                    }
                    catch (IOException ex)
                    {
                        errors.Add(new LeftoverRootError(root.Path, ex.Message));
                        break;
                    }
                    if (entries.Count == 0
                        && !DestinationGuard.PathEquals(directory, root.Path)
                        && !snapshot.IsProtected(directory)
                        && !IsSymlink(directory))
                    {
                        Add(new LeftoverFinding(
                            directory, root.Path, LeftoverKind.EmptyFolder,
                            LeftoverClassification.Safe,
                            "No files, hidden files or subfolders remain. The configured roots are never removed.",
                            0, 0, IsDirectory: true));
                    }
                    foreach (var entry in entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (snapshot.IsProtected(entry)) continue;
                        if (IsSymlink(entry))
                        {
                            if (!references.Referenced.Contains(entry))
                            {
                                Add(new LeftoverFinding(
                                    entry, root.Path, LeftoverKind.Symlink,
                                    LeftoverClassification.Kept,
                                    "Symlinks are never followed or deleted.",
                                    0, 0));
                            }
                            continue;
                        }
                        FileAttributes attributes;
                        try { attributes = File.GetAttributes(entry); }
                        catch (Exception ex)
                        {
                            _logger.LogDebug(ex, "Cleanup could not read {Path}", entry);
                            Add(new LeftoverFinding(
                                entry, root.Path, LeftoverKind.Unreadable,
                                LeftoverClassification.Kept,
                                "This entry could not be read and is left alone.", 0, 0));
                            continue;
                        }
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            pending.Push(entry);
                            continue;
                        }
                        if (ClassifyFile(entry, root.Path, snapshot, references) is { } finding)
                            Add(finding);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Cleanup scan of {Root} stopped", root.Path);
                errors.Add(new LeftoverRootError(root.Path, ex.Message));
            }
        }

        progress?.Report(new LeftoverScanProgress(roots.Count, roots.Count, ""));
        return (findings.Values.ToList(), errors);

        void Add(LeftoverFinding finding)
            => findings.TryAdd(finding.Path, finding);
    }

    private LeftoverFinding? ClassifyFile(
        string path, string root, DestinationSnapshot snapshot, ScanReferences references)
    {
        var normalized = DestinationGuard.SafeAbsolute(path);
        if (normalized is null) return null;
        if (references.Referenced.Contains(normalized)) return null;
        var extension = Path.GetExtension(normalized);
        if (extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (references.ProtectedFiles.Contains(normalized)) return null;

        long size;
        DateTime lastWrite;
        try
        {
            var info = new FileInfo(normalized);
            if (!info.Exists) return null;
            size = info.Length;
            lastWrite = info.LastWriteTimeUtc;
        }
        catch (Exception)
        {
            return new LeftoverFinding(
                normalized, root, LeftoverKind.Unreadable,
                LeftoverClassification.Kept,
                "The file could not be read and is left alone.", 0, 0);
        }

        var name = Path.GetFileName(normalized);
        var isPartial = name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase);
        var isTemp = TempMarkers.Any(marker => name.Contains(
            marker, StringComparison.OrdinalIgnoreCase));
        var isAudio = AudioExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
        if (!isPartial && !isTemp && !isAudio) return null;

        var linkCount = _hardLinks.LinkCount(normalized);
        if (linkCount is null)
        {
            return new LeftoverFinding(
                normalized, root, LeftoverKind.Unreadable,
                LeftoverClassification.Kept,
                "The link count could not be read, so the file stays.", size, 0);
        }
        var freed = linkCount > 1 ? 0 : size;
        var age = DateTime.UtcNow - lastWrite;
        if (age < TimeSpan.FromMinutes(10))
        {
            return new LeftoverFinding(
                normalized, root,
                isPartial ? LeftoverKind.PartialDownload : isTemp
                    ? LeftoverKind.TemporaryFile
                    : snapshot.IsArchiveRoot(root)
                        ? LeftoverKind.OrphanArchiveCopy
                        : LeftoverKind.UntrackedAudio,
                LeftoverClassification.Kept,
                "Newer than 10 minutes. An active download or write may still use it.",
                size, 0);
        }

        if (isPartial || isTemp)
        {
            var kind = isPartial ? LeftoverKind.PartialDownload : LeftoverKind.TemporaryFile;
            if (_claims.ActiveCount > 0)
            {
                return new LeftoverFinding(
                    normalized, root, kind, LeftoverClassification.Kept,
                    "A download is running. Partial files stay for now.", size, 0);
            }
            if (age < TimeSpan.FromHours(24))
            {
                return new LeftoverFinding(
                    normalized, root, kind, LeftoverClassification.Kept,
                    "Less than 24 hours old. Kept until a later check.", size, 0);
            }
            return new LeftoverFinding(
                normalized, root, kind, LeftoverClassification.Safe,
                isPartial
                    ? "Older than 24 hours. No download is running."
                    : "Left by an interrupted archive write.",
                size, freed);
        }

        var tags = TaglibHelper.ReadTagFacts(normalized);
        if (tags is null)
        {
            return new LeftoverFinding(
                normalized, root, LeftoverKind.Unreadable,
                LeftoverClassification.Kept,
                "The tags could not be read. The file stays.", size, 0);
        }
        var isrcKey = MelodyIds.NormalizeIsrc(tags.Isrc);
        var dependent = references.Tracks.Any(track =>
            (track.CurrentPath is null || !File.Exists(track.CurrentPath))
            && (!string.IsNullOrWhiteSpace(tags.MelodyId)
                && string.Equals(track.MelodyId, tags.MelodyId,
                    StringComparison.OrdinalIgnoreCase)
                || isrcKey.Length > 0
                && string.Equals(MelodyIds.NormalizeIsrc(track.Isrc), isrcKey,
                    StringComparison.Ordinal)
                || !string.IsNullOrWhiteSpace(tags.RecordingMbid)
                && string.Equals(track.RecordingMbid, tags.RecordingMbid,
                    StringComparison.OrdinalIgnoreCase)));
        if (dependent && linkCount == 1)
        {
            return new LeftoverFinding(
                normalized, root, LeftoverKind.LastCopy,
                LeftoverClassification.Review,
                "The only link. Another playlist row has the same MELODY_ID but no file. Kept unless you select this item and confirm.",
                size, 0);
        }

        if (snapshot.IsArchiveRoot(root))
        {
            return new LeftoverFinding(
                normalized, root, LeftoverKind.OrphanArchiveCopy,
                LeftoverClassification.Safe,
                linkCount > 1
                    ? "An unreferenced archive name. Another hardlink keeps the bytes."
                    : "Their track rows are gone. No playlist points at these paths.",
                size, freed);
        }

        if (!string.IsNullOrWhiteSpace(tags.Artist)
            && !string.IsNullOrWhiteSpace(tags.Title))
        {
            return new LeftoverFinding(
                normalized, root, LeftoverKind.UntrackedAudio,
                LeftoverClassification.Review,
                "No database row. Tags name an artist and title. Use Repair file links to relink, or select the files to delete them.",
                size, freed);
        }
        return new LeftoverFinding(
            normalized, root, LeftoverKind.UntrackedAudio,
            LeftoverClassification.Kept,
            "No artist and title tags. No playlist row points at this file.", size, 0);
    }

    private async Task<ScanReferences> LoadReferencesAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var tracks = await db.Tracks.AsNoTracking()
            .Select(track => new TrackReference(
                track.Id, track.PlaylistEntityId, track.MelodyId, track.Isrc,
                track.RecordingMbid, track.CurrentPath))
            .ToListAsync(ct);
        var copies = await db.TrackArchiveCopies.AsNoTracking()
            .Where(copy => copy.Path != null && copy.Path != "")
            .Select(copy => copy.Path!)
            .ToListAsync(ct);
        var covers = await db.Playlists.AsNoTracking()
            .Where(playlist => playlist.CoverImagePath != null
                && playlist.CoverImagePath != "")
            .Select(playlist => playlist.CoverImagePath!)
            .ToListAsync(ct);

        var referenced = new HashSet<string>(DestinationGuard.PathComparer);
        foreach (var path in tracks.SelectMany(track => new[] { track.CurrentPath })
                     .Concat(copies).Concat(covers))
        {
            var full = DestinationGuard.SafeAbsolute(path);
            if (full is not null) referenced.Add(full);
        }
        // The archive path is selected separately from CurrentPath because
        // the projection above only carries the primary path.
        var archivePaths = await db.Tracks.AsNoTracking()
            .Where(track => track.ArchivePath != null && track.ArchivePath != "")
            .Select(track => track.ArchivePath!)
            .ToListAsync(ct);
        foreach (var path in archivePaths)
        {
            var full = DestinationGuard.SafeAbsolute(path);
            if (full is not null) referenced.Add(full);
        }

        return new ScanReferences(tracks, referenced);
    }

    internal static bool IsSymlink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private sealed record ScanReferences(
        IReadOnlyList<TrackReference> Tracks,
        HashSet<string> Referenced)
    {
        public HashSet<string> ProtectedFiles => Referenced;
    }

    private sealed record TrackReference(
        int Id, string? PlaylistEntityId, string? MelodyId, string? Isrc,
        string? RecordingMbid, string? CurrentPath);
}
