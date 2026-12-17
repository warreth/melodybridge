using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>A finding the user selected for removal.</summary>
public sealed record LeftoverSelection(
    string Path, LeftoverKind Kind, LeftoverClassification Classification,
    bool IsDirectory)
{
    public static LeftoverSelection From(LeftoverFinding finding)
        => new(finding.Path, finding.Kind, finding.Classification, finding.IsDirectory);
}

public sealed record LeftoverDropped(string Path, string Reason);

public sealed record LeftoverCleanupProgress(int Done, int Total, string Current);

public sealed record LeftoverCleanupResult(
    IReadOnlyList<string> DeletedPaths,
    IReadOnlyList<LeftoverDropped> Dropped,
    IReadOnlyList<string> FailedPaths,
    IReadOnlyList<string> PrunedFolders)
{
    public int DeletedFiles { get; init; }
    public int DeletedFolders { get; init; }
}

/// <summary>
/// Deletes only reviewed leftovers. A fresh scan runs first, every selected
/// path is checked again immediately before its delete, and empty parents
/// are pruned only after the last file leaves. Configured roots, scan
/// locations, playlist targets and shared folders are protected throughout.
/// </summary>
public sealed class LeftoverCleanupService
{
    private readonly DestinationGuard _guard;
    private readonly LeftoverScanService _scan;
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly IHardLinkService _hardLinks;
    private readonly ITrackClaimRegistry _claims;
    private readonly DataChangeTracker _changes;
    private readonly ILogger _logger;

    public LeftoverCleanupService(
        DestinationGuard guard,
        LeftoverScanService scan,
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        IHardLinkService hardLinks,
        ITrackClaimRegistry claims,
        DataChangeTracker? changes = null,
        ILogger? logger = null)
    {
        _guard = guard;
        _scan = scan;
        _dbFactory = dbFactory;
        _hardLinks = hardLinks;
        _claims = claims;
        _changes = changes ?? new DataChangeTracker();
        _logger = logger ?? NullLogger.Instance;
    }

    public async Task<LeftoverCleanupResult> RemoveAsync(
        IReadOnlyCollection<LeftoverSelection> selected,
        IProgress<LeftoverCleanupProgress>? progress = null,
        CancellationToken ct = default)
    {
        var dropped = new List<LeftoverDropped>();
        var failed = new List<string>();
        var deleted = new List<string>();
        var pruned = new List<string>();
        var deletedFiles = 0;
        var deletedFolders = 0;
        if (selected.Count == 0)
        {
            return new LeftoverCleanupResult(
                deleted, dropped, failed, pruned);
        }

        var snapshot = await _guard.LoadAsync(ct);
        var fresh = await _scan.ScanAsync(ct: ct);
        var freshByPath = fresh.Findings.ToDictionary(
            finding => finding.Path, DestinationGuard.PathComparer);
        var files = new List<LeftoverFinding>();
        var folders = new List<LeftoverFinding>();
        foreach (var choice in selected)
        {
            var path = DestinationGuard.SafeAbsolute(choice.Path);
            if (path is null)
            {
                dropped.Add(new LeftoverDropped(choice.Path, "The path is no longer valid."));
                continue;
            }
            if (!freshByPath.TryGetValue(path, out var finding))
            {
                dropped.Add(new LeftoverDropped(
                    path, "The path is no longer a leftover or could not be read."));
                continue;
            }
            if (finding.Kind != choice.Kind
                || finding.Classification != choice.Classification)
            {
                dropped.Add(new LeftoverDropped(
                    path, "The file changed since the scan. It was not deleted."));
                continue;
            }
            if (finding.Classification == LeftoverClassification.Kept)
            {
                dropped.Add(new LeftoverDropped(path, "This item is kept."));
                continue;
            }
            (finding.IsDirectory ? folders : files).Add(finding);
        }

        var done = 0;
        var total = files.Count + folders.Count;
        foreach (var finding in files)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new LeftoverCleanupProgress(done, total, finding.Path));
            if (await ValidateFileAsync(finding, snapshot, ct) is { } reason)
            {
                dropped.Add(new LeftoverDropped(finding.Path, reason));
                done++;
                continue;
            }
            try
            {
                File.Delete(finding.Path);
                deleted.Add(finding.Path);
                deletedFiles++;
                PruneEmptyParents(
                    Path.GetDirectoryName(finding.Path), finding.Root, snapshot, pruned, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cleanup could not delete {Path}", finding.Path);
                failed.Add(finding.Path);
            }
            done++;
        }

        foreach (var finding in folders)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new LeftoverCleanupProgress(done, total, finding.Path));
            if (await ValidateFolderAsync(finding, snapshot) is { } reason)
            {
                dropped.Add(new LeftoverDropped(finding.Path, reason));
                done++;
                continue;
            }
            try
            {
                Directory.Delete(finding.Path);
                deleted.Add(finding.Path);
                deletedFolders++;
                PruneEmptyParents(
                    Path.GetDirectoryName(finding.Path), finding.Root, snapshot, pruned, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Cleanup could not delete folder {Path}", finding.Path);
                failed.Add(finding.Path);
            }
            done++;
        }

        _changes.Bump();
        return new LeftoverCleanupResult(deleted, dropped, failed, pruned)
        {
            DeletedFiles = deletedFiles,
            DeletedFolders = deletedFolders,
        };
    }

    /// <summary>The immediate pre-delete check for one file.</summary>
    private async Task<string?> ValidateFileAsync(
        LeftoverFinding finding, DestinationSnapshot snapshot, CancellationToken ct)
    {
        try
        {
            return await ValidateFileCoreAsync(finding, snapshot, ct);
        }
        catch (Exception)
        {
            return "The file could not be checked again.";
        }
    }

    private async Task<string?> ValidateFileCoreAsync(
        LeftoverFinding finding, DestinationSnapshot snapshot, CancellationToken ct)
    {
        if (!snapshot.IsAllowed(finding.Path) || snapshot.IsProtected(finding.Path))
            return "The path is outside the configured roots or protected.";
        if (!File.Exists(finding.Path)) return "The file is gone.";
        if (LeftoverScanService.IsSymlink(finding.Path))
            return "The path is a symbolic link.";
        var extension = Path.GetExtension(finding.Path);
        if (extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase))
            return "M3U files are never removed by cleanup.";
        var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(finding.Path);
        if (age < TimeSpan.FromMinutes(10))
            return "The file is newer than 10 minutes.";
        if (finding.Kind is LeftoverKind.PartialDownload or LeftoverKind.TemporaryFile)
        {
            if (_claims.ActiveCount > 0)
                return "A download is running.";
            if (age < TimeSpan.FromHours(24))
                return "The file is less than 24 hours old.";
        }
        if (finding.Kind == LeftoverKind.LastCopy)
        {
            var links = _hardLinks.LinkCount(finding.Path);
            if (links != 1)
                return "The file is no longer the last link.";
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var referenced = await db.Tracks.AsNoTracking().AnyAsync(track =>
                track.CurrentPath == finding.Path || track.ArchivePath == finding.Path, ct)
            || await db.TrackArchiveCopies.AsNoTracking()
                .AnyAsync(copy => copy.Path == finding.Path, ct)
            || await db.Playlists.AsNoTracking()
                .AnyAsync(playlist => playlist.CoverImagePath == finding.Path, ct);
        return referenced
            ? "A playlist, track row or archive copy now references this path."
            : null;
    }

    private static Task<string?> ValidateFolderAsync(
        LeftoverFinding finding, DestinationSnapshot snapshot)
    {
        if (!snapshot.IsAllowed(finding.Path) || snapshot.IsProtected(finding.Path))
            return Task.FromResult<string?>(
                "The folder is a configured root, scan location or playlist target.");
        if (!Directory.Exists(finding.Path))
            return Task.FromResult<string?>("The folder is gone.");
        if (LeftoverScanService.IsSymlink(finding.Path))
            return Task.FromResult<string?>("The folder is a symbolic link.");
        try
        {
            if (Directory.EnumerateFileSystemEntries(finding.Path).Any())
                return Task.FromResult<string?>("The folder is no longer empty.");
        }
        catch (Exception)
        {
            return Task.FromResult<string?>("The folder could not be read.");
        }
        return Task.FromResult<string?>(null);
    }

    private void PruneEmptyParents(
        string? directory, string root, DestinationSnapshot snapshot,
        List<string> pruned, CancellationToken ct)
    {
        while (!string.IsNullOrWhiteSpace(directory)
               && DestinationGuard.PathIsUnder(directory, root)
               && !DestinationGuard.PathEquals(directory, root)
               && !snapshot.IsProtected(directory)
               && !LeftoverScanService.IsSymlink(directory))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!Directory.Exists(directory)) break;
                if (Directory.EnumerateFileSystemEntries(directory).Any()) break;
                Directory.Delete(directory);
                pruned.Add(directory);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Cleanup could not prune {Path}", directory);
                break;
            }
            directory = Path.GetDirectoryName(directory);
        }
    }
}
