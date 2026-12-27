using System.Text;
using System.Text.Json;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// One canonical pipeline from source URL to persisted playlist:
/// resolve provider → fetch live playlist → replace track snapshot in SQLite.
/// Track rows keep their platform IDs and ordering so later stages
/// (downloaders, library scans, sync jobs) can join on them.
/// </summary>
public partial class PlaylistStore
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly ISourceProvider[] _providers;
    private readonly IAccountSourceProvider[] _accountProviders;
    private readonly IDownloadManager _downloadManager;
    private readonly ILogger<PlaylistStore> _logger;
    private readonly SettingsStore _settings;
    private readonly HardLinkService _hardLinks;
    private readonly TrackLinker _linker;
    private readonly DataChangeTracker _changes;
    private readonly IsrcResolver? _isrcResolver;
    private readonly CoverArtFetcher? _coverArt;
    private readonly LyricsResolver? _lyrics;
    private readonly ITrackClaimRegistry _claims;

    // The split-out services. Queries first: the others grow out of it.
    private readonly PlaylistQueries _queries;
    private readonly PlaylistSnapshots _snapshots;
    private readonly PlaylistTransfer _transfer;
    private readonly DownloadPipeline _pipeline;
    private readonly PlaylistDeletionService _deletion;
    private readonly PlaylistCoverStore? _covers;
    private readonly PlaylistCoverStatusStore? _status;

    /// <summary>
    /// Post-download verification settings: spectral mode and class gap,
    /// length tolerances. Static: one app-wide value that the Server sets
    /// at startup and the Settings page can replace without touching DI
    /// lifetimes.
    /// </summary>
    public static Func<VerificationOptions> Verification { get; set; } = () => new();

    /// <summary>Settings key for the dedup toggle; default on.</summary>
    public const string DedupSettingKey = "dedup_enabled";

    /// <summary>Base format values shown in the UI dropdown.</summary>
    public static readonly string[] FormatOptions = PlaylistRules.FormatOptions;

    /// <summary>Validates a PreferredFormat string; the rules live in <see cref="PlaylistRules"/>.</summary>
    public static bool IsValidFormat(string value) => PlaylistRules.IsValidFormat(value);

    /// <summary>The folder name a playlist's own directory uses (UI hint).</summary>
    public static string FolderNameFor(string? playlistName) => PlaylistRules.FolderNameFor(playlistName);

    /// <summary>True when the stored folder carries the playlist token.</summary>
    public static bool HasPlaylistToken(string? path) => PlaylistRules.HasPlaylistToken(path);

    /// <summary>True when the path carries the explicit-root double separator.</summary>
    public static bool HasExplicitFolderMarker(string? path)
        => PlaylistRules.HasExplicitFolderMarker(path);

    /// <summary>Trims trailing separators without losing the filesystem root.</summary>
    public static string TrimTrailingSeparators(string path)
        => PlaylistRules.TrimTrailingSeparators(path);

    /// <summary>Expands {playlist} or {playlist name} with the same folder rule as a download.</summary>
    public static string ExpandPlaylistToken(string path, string? playlistName)
        => PlaylistRules.ExpandPlaylistToken(path, playlistName);

    /// <summary>Removes the playlist token without touching the rest of the path.</summary>
    public static string StripPlaylistToken(string path) => PlaylistRules.StripPlaylistToken(path);

    /// <summary>The folder validation message, or null when the folder can be saved.</summary>
    public static string? ValidatePlaylistFolder(
        string? targetDirectory, string musicPath, string? playlistName, bool playlistFolders = true,
        bool requireWritable = true)
        => PlaylistRules.ValidatePlaylistFolder(
            targetDirectory, musicPath, playlistName, playlistFolders, requireWritable);

    /// <summary>True when a path sits in one of the roots, root included.</summary>
    public static bool PathIsUnder(string? path, IEnumerable<string> roots)
        => PlaylistRules.PathIsUnder(path, roots);

    /// <summary>True when a resolved folder is an archive root or inside one.</summary>
    public static bool IsArchiveFolder(string? path, IEnumerable<string> archiveRoots)
        => PlaylistRules.PathIsUnder(path, archiveRoots);

    /// <summary>
    /// The folder a playlist's downloads land in: the explicit folder, or
    /// the music path with a subfolder named after the playlist (UI hint).
    /// </summary>
    public static string EffectivePlaylistFolder(string? targetDirectory, string musicPath, string? playlistName,
        bool playlistFolders = true)
        => PlaylistRules.ResolvePlaylistFolder(targetDirectory, musicPath, playlistName, playlistFolders);

    public static string EffectivePlaylistFolder(PlaylistEntity? playlist, string musicPath,
        bool globalPlaylistFolders = true)
        => PlaylistRules.ResolvePlaylistFolder(playlist, musicPath, globalPlaylistFolders);

    public static string EffectivePlaylistFolderWithSubfolder(string? baseDirectory, string musicPath,
        string? playlistName, bool usePlaylistSubfolder)
        => PlaylistRules.ResolvePlaylistFolderWithSubfolder(
            baseDirectory, musicPath, playlistName, usePlaylistSubfolder);

    public static string? ValidatePlaylistFolderWithSubfolder(
        string? baseDirectory, string musicPath, string? playlistName,
        bool usePlaylistSubfolder, bool requireWritable = true)
        => PlaylistRules.ValidatePlaylistFolderWithSubfolder(
            baseDirectory, musicPath, playlistName, usePlaylistSubfolder, requireWritable);

    /// <summary>The playlist's effective archive folder (UI hint).</summary>
    public static string EffectiveArchiveFolder(string? archiveDirectory, string archivePath, string? playlistName,
        bool playlistFolders = true)
        => PlaylistRules.ResolveArchiveFolder(archiveDirectory, archivePath, playlistName, playlistFolders);

    /// <summary>Path equality as the folder rules apply it (UI hint).</summary>
    public static bool PathsEqual(string? first, string? second)
        => PlaylistRules.PathEquals(first, second);

    public PlaylistStore(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        IEnumerable<ISourceProvider> providers,
        IDownloadManager downloadManager,
        ILogger<PlaylistStore> logger,
        IEnumerable<IAccountSourceProvider>? accountProviders = null,
        SettingsStore? settings = null,
        HardLinkService? hardLinks = null,
        IsrcResolver? isrcResolver = null,
        CoverArtFetcher? coverArt = null,
        LyricsResolver? lyrics = null,
        TrackLinker? linker = null,
        DataChangeTracker? changes = null,
        ITrackClaimRegistry? claims = null,
        DownloadThrottle? throttle = null,
        ArchiveCopyService? archiveCopies = null,
        LibraryFileRepair? repair = null,
        DownloadsLibraryService? downloadsLibrary = null,
        PlaylistDeletionService? deletion = null,
        PlaylistCoverStore? covers = null,
        PlaylistCoverStatusStore? coverStatus = null)
    {
        _dbFactory = dbFactory;
        _providers = providers.ToArray();
        _accountProviders = accountProviders?.ToArray() ?? Array.Empty<IAccountSourceProvider>();
        _downloadManager = downloadManager;
        _logger = logger;
        // Settings live in the same database the injected singleton reads.
        _settings = settings ?? new SettingsStore(dbFactory);
        // The OS hard link wrapper has no state; one instance shared by
        // every store, or a private one for tests that never inject it.
        _hardLinks = hardLinks ?? new HardLinkService();
        // The write stamp the pages poll: one instance app-wide in
        // production, a private one for tests that never wire it.
        _changes = changes ?? new DataChangeTracker();
        // The claims that are live in this process, shared by the linker
        // and the download pipeline.
        _claims = claims ?? new LiveTrackClaims();
        // The linking half of dedup (hardlink shared tracks, archive copies)
        // is one module; tests that do not wire one get a private instance.
        _linker = linker ?? new TrackLinker(
            dbFactory, _settings, _hardLinks, NullLogger<TrackLinker>.Instance, _changes, _claims,
            archiveCopies: archiveCopies);
        _repair = repair ?? new LibraryFileRepair(dbFactory, _settings, _linker, NullLogger<LibraryFileRepair>.Instance);
        // Optional: without a resolver, tracks simply download without an ISRC like before.
        _isrcResolver = isrcResolver;
        // Optional download metadata: a cover to embed and lyrics to resolve.
        // Without them the file is tagged exactly as before.
        _coverArt = coverArt;
        _lyrics = lyrics;
        _queries = new PlaylistQueries(
            dbFactory, _settings, coverArt, lyrics, logger, _changes, () => Verification(), archiveCopies);
        _snapshots = new PlaylistSnapshots(
            dbFactory, _providers, _accountProviders, _settings, logger, _linker, _changes, covers, archiveCopies);
        _transfer = new PlaylistTransfer(dbFactory, _queries, _snapshots);
        _pipeline = new DownloadPipeline(
            dbFactory, downloadManager, _settings, _linker,
            isrcResolver, coverArt, lyrics, logger, () => Verification(), _changes, _claims,
            throttle: throttle, archiveCopies: archiveCopies, downloadsLibrary: downloadsLibrary);
        _deletion = deletion ?? new PlaylistDeletionService(
            dbFactory, _settings, _hardLinks, _changes, logger, covers, archiveCopies);
        _covers = covers;
        _status = coverStatus;
    }

    public Task<(int downloaded, int failed)> DownloadMissingAsync(
        string playlistId, string? outputDirectoryOverride = null, int limit = int.MaxValue, CancellationToken ct = default)
        => _pipeline.DownloadMissingAsync(playlistId, outputDirectoryOverride, limit, ct);

    public virtual Task<string> DownloadTrackAsync(
        int trackId, CancellationToken ct = default, bool avoidLastProvider = false)
        => _pipeline.DownloadTrackAsync(trackId, ct, avoidLastProvider);

    /// <summary>One track with an explicit quality request, used by the
    /// external API when its Format field overrides the playlist default.</summary>
    public Task<string> DownloadTrackAsync(
        int trackId, DownloadQuality quality, CancellationToken ct = default)
        => _pipeline.DownloadTrackAsync(trackId, ct, avoidLastProvider: false, qualityOverride: quality);

    /// <summary>One track with an explicit quality and strictness. The v1
    /// API uses it when the caller names a format, so the format is a
    /// promise rather than a suggestion the playlist can soften.</summary>
    public Task<string> DownloadTrackAsync(
        int trackId, DownloadQuality quality, bool? strict, CancellationToken ct = default,
        DownloadPriority priority = DownloadPriority.Normal)
        => _pipeline.DownloadTrackAsync(
            trackId, ct, avoidLastProvider: false, qualityOverride: quality,
            strictOverride: strict, priority: priority);

    /// <summary>
    /// Adds a finished manual download to a playlist as a pinned local
    /// row, including its archive copies and managed library link.
    /// </summary>
    public Task<TrackEntity> AddManualDownloadAsync(
        string playlistId, Track metadata, string melodyId, string path,
        string origin = TrackOrigins.Local, CancellationToken ct = default)
        => _snapshots.AddDownloadedTrackAsync(
            playlistId, metadata, melodyId, path, origin, ct);

    /// <summary>Links an existing library file into a playlist, for the v1
    /// request that already finds the song locally.</summary>
    public Task<TrackEntity> ImportExistingFileAsync(
        string playlistId, Track metadata, string melodyId, string sourcePath,
        DownloadQuality requested, string origin, CancellationToken ct = default)
        => _snapshots.ImportExistingFileAsync(
            playlistId, metadata, melodyId, sourcePath, requested, origin, ct);

    /// <summary>Candidates every enabled plugin offers for one track; the optional callback streams hits.</summary>
    public Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(
        int trackId, Action<DownloadCandidate>? onCandidate = null, CancellationToken ct = default)
        => _pipeline.SearchCandidatesAsync(trackId, onCandidate, ct);

    /// <summary>The same search plus the plugins that could not be searched.</summary>
    public Task<SourceSearchOutcome> SearchCandidatesDetailedAsync(
        int trackId, Action<DownloadCandidate>? onCandidate = null, CancellationToken ct = default)
        => _pipeline.SearchCandidatesDetailedAsync(trackId, onCandidate, ct);

    /// <summary>The exact audio facts one candidate's plugin can read before
    /// a download, for the picker's quality line. Null when it cannot know.</summary>
    public Task<CandidateAudioQuality?> ProbeCandidateQualityAsync(
        string pluginId, string sourceUrl, CancellationToken ct = default)
        => _pipeline.ProbeCandidateQualityAsync(pluginId, sourceUrl, ct);

    /// <summary>Downloads one candidate a human picked by hand.</summary>
    public Task<string> DownloadCandidateAsync(
        int trackId, DownloadCandidate candidate,
        IProgress<SourcePickPhase>? phases = null, CancellationToken ct = default)
        => _pipeline.DownloadChosenTrackAsync(trackId, candidate, phases, ct);

    /// <summary>Rebuilds the archive copy of one downloaded track. Used by
    /// the row's archive action after a failed or missing copy.</summary>
    public virtual Task<(bool Ok, string? Reason)> RetryArchiveAsync(
        int trackId, CancellationToken ct = default)
        => _pipeline.RetryArchiveAsync(trackId, ct);

    /// <summary>Stamp of the last committed change to the stored library
    /// state; the playlist page reloads when it moves.</summary>
    public long DataVersion => _changes.Version;

    /// <summary>Hardlinks a playlist's existing library files, no download.</summary>
    public Task<int> LinkSharedTracksAsync(string playlistId, CancellationToken ct = default)
        => _linker.LinkSharedTracksAsync(playlistId, ct);

    public Task<DedupMatch?> FindDedupCandidateAsync(
        string melodyId, int excludingTrackId, CancellationToken ct = default)
        => _pipeline.FindDedupCandidateAsync(melodyId, excludingTrackId, ct);
    public virtual Task<bool> ResolveReviewAsync(int trackId, bool hardlinkExisting, CancellationToken ct = default)
        => _pipeline.ResolveReviewAsync(trackId, hardlinkExisting, ct);

    public virtual Task<bool> LinkTrackAsync(int trackId, CancellationToken ct = default)
        => _pipeline.LinkTrackAsync(trackId, ct);

    public virtual Task<bool> ResolveQualityReviewAsync(
        int trackId, QualityReviewAction action, CancellationToken ct = default)
        => _pipeline.ResolveQualityReviewAsync(trackId, action, ct);

    /// <summary>Re-runs the audio checks for a downloaded file and clears the unverified state.</summary>
    public virtual Task<(bool Ok, string? Reason)> ReverifyAsync(
        int trackId, CancellationToken ct = default)
        => _pipeline.ReverifyAsync(trackId, ct);

    /// <summary>
    /// Maps a playlist's PreferredFormat to the waterfall quality. The rules
    /// live in <see cref="PlaylistRules"/>; this keeps the name the pages
    /// and tests call.
    /// </summary>
    public static DownloadQuality ParseQuality(string? preferredFormat)
        => PlaylistRules.ParseQuality(preferredFormat);

    public Task<List<PlaylistEntity>> GetAllAsync(CancellationToken ct = default)
        => _queries.GetAllAsync(ct);

    public Task<Dictionary<string, (int downloaded, int failed, int total, long sizeBytes, int attention)>> GetDownloadStatsAsync(CancellationToken ct = default)
        => _queries.GetDownloadStatsAsync(ct);

    public Task<HashSet<string>> GetSavedExternalIdsAsync(
        Platform platform, CancellationToken ct = default)
        => _queries.GetSavedExternalIdsAsync(platform, ct);

    /// <summary>Pins or unpins a playlist for the top of the list.</summary>
    public Task SetPinnedAsync(string playlistId, bool pinned, CancellationToken ct = default)
        => _queries.SetPinnedAsync(playlistId, pinned, ct);

    public Task<bool> RemoveTrackAsync(string playlistId, int trackId, bool deleteFile, CancellationToken ct = default)
        => _queries.RemoveTrackAsync(playlistId, trackId, deleteFile, ct);

    /// <summary>Deletes a track's files but keeps the row, back to pending.</summary>
    public Task<TrackFileDeleteResult> DeleteTrackFilesAsync(
        string playlistId, int trackId, CancellationToken ct = default)
        => _queries.DeleteTrackFilesAsync(playlistId, trackId, ct);

    /// <summary>One playlist with the columns the pages read.</summary>
    public Task<PlaylistEntity?> GetForDisplayAsync(string id, CancellationToken ct = default)
        => _queries.GetForDisplayAsync(id, ct);

    /// <summary>The files and bytes a playlist deletion with files touches.</summary>
    public Task<(int Files, long Bytes)> GetDeleteImpactAsync(
        string playlistId, CancellationToken ct = default)
        => _queries.GetDeleteImpactAsync(playlistId, ct);

    /// <summary>
    /// What deleting this playlist would touch, hardlinks included. Null
    /// for a missing or built-in playlist.
    /// </summary>
    public Task<PlaylistDeletePlan?> PlanDeleteAsync(
        string playlistId, CancellationToken ct = default)
        => _deletion.PlanAsync(playlistId, ct);

    /// <summary>The planned delete with explicit file choices.</summary>
    public Task<PlaylistDeleteResult> DeletePlannedAsync(
        string playlistId, PlaylistDeleteOptions options, CancellationToken ct = default)
        => _deletion.DeleteAsync(playlistId, options, ct);

    /// <summary>Normalizes and stores a custom cover.</summary>
    public Task<CoverActionResult> SaveCustomCoverAsync(
        string playlistId, Stream stream, CancellationToken ct = default)
        => _covers is null
            ? Task.FromResult(CoverActionResult.Fail("The cover cache is not configured."))
            : _covers.SaveCustomAsync(playlistId, stream, ct);

    /// <summary>Fetches the source cover once, or retries it on request.</summary>
    public Task<CoverActionResult> CacheSourceCoverAsync(
        string playlistId, bool force = false, CancellationToken ct = default)
        => _covers is null
            ? Task.FromResult(CoverActionResult.Fail("The cover cache is not configured."))
            : _covers.EnsureSourceCachedAsync(playlistId, force, ct);

    public Task<CoverActionResult> UseSourceCoverAsync(
        string playlistId, CancellationToken ct = default)
        => _covers is null
            ? Task.FromResult(CoverActionResult.Fail("The cover cache is not configured."))
            : _covers.UseSourceAsync(playlistId, ct);

    public Task RemoveCoverAsync(string playlistId, CancellationToken ct = default)
        => _covers?.RemoveAsync(playlistId, ct) ?? Task.CompletedTask;

    /// <summary>Marks every known Jellyfin target as waiting for the next
    /// publish. Retry upload uses the same queue as a replaced cover.</summary>
    public Task QueueCoverUploadsAsync(string playlistId, CancellationToken ct = default)
        => _status?.QueueForConfiguredTargetsAsync(playlistId, ct) ?? Task.CompletedTask;

    public Task<IReadOnlyList<PlaylistCoverTargetState>> GetCoverTargetsAsync(
        string playlistId, CancellationToken ct = default)
        => _covers is null
            ? Task.FromResult<IReadOnlyList<PlaylistCoverTargetState>>(
                Array.Empty<PlaylistCoverTargetState>())
            : _status?.GetTargetsAsync(playlistId, ct)
              ?? Task.FromResult<IReadOnlyList<PlaylistCoverTargetState>>(
                  Array.Empty<PlaylistCoverTargetState>());

    public async Task<bool> DeleteAsync(
        string playlistId, bool deleteFiles = false, CancellationToken ct = default)
    {
        var result = await _deletion.DeleteAsync(
            playlistId, new PlaylistDeleteOptions(deleteFiles, deleteFiles), ct);
        return result.Removed;
    }

    public Task UpdateSettingsAsync(string playlistId, string? name, bool autoSync, int? intervalMinutes, string? targetDirectory, CancellationToken ct = default)
        => _queries.UpdateSettingsAsync(playlistId, name, autoSync, intervalMinutes, targetDirectory, ct);

    public Task UpdateSettingsAsync(string playlistId, string? name, bool autoSync, int? intervalMinutes, string? targetDirectory, PlaylistSyncMode? syncMode, string? preferredFormat = null, CancellationToken ct = default)
        => _queries.UpdateSettingsAsync(playlistId, name, autoSync, intervalMinutes, targetDirectory, syncMode, preferredFormat, ct);

    /// <summary>Writes the Downloads-only cleanup and connection policy.</summary>
    public Task UpdateDownloadsSettingsAsync(
        string playlistId, int? retentionDays, long? maxBytes,
        string? managedConnectionId, bool? twoWaySync, CancellationToken ct = default,
        string? preferredDownloaderId = null)
        => _queries.UpdateDownloadsSettingsAsync(
            playlistId, retentionDays, maxBytes, managedConnectionId, twoWaySync, ct, preferredDownloaderId);

    /// <summary>Turns the 2-way sync poller on or off for one playlist.</summary>
    public Task SetTwoWaySyncAsync(string playlistId, bool enabled, CancellationToken ct = default)
        => _queries.SetTwoWaySyncAsync(playlistId, enabled, ct);

    public virtual Task UpdateScheduleAsync(
        string playlistId, string? name, ScanSchedule schedule,
        string? targetDirectory = null, PlaylistSyncMode? syncMode = null,
        string? preferredFormat = null, string? archiveDirectory = null,
        string? archiveFormat = null, bool? autoDownload = null,
        bool? strictQuality = null, bool? allowContainerChange = null,
        bool? archiveEnabled = null, IReadOnlyList<string>? archiveProfileIds = null,
        CancellationToken ct = default)
        => _queries.UpdateScheduleAsync(playlistId, name, schedule, targetDirectory, syncMode, preferredFormat, archiveDirectory, archiveFormat, autoDownload, strictQuality, allowContainerChange, archiveEnabled, archiveProfileIds, ct);

    public Task UpdateStoragePolicyAsync(
        string playlistId, bool? usePlaylistSubfolder = null,
        bool? publishToMediaServer = null, bool? allowCrossDiskPublishCopy = null,
        CancellationToken ct = default,
        string? jellyfinSourceArchiveProfileId = null)
        => _queries.UpdateStoragePolicyAsync(
            playlistId, usePlaylistSubfolder, publishToMediaServer, allowCrossDiskPublishCopy, ct,
            jellyfinSourceArchiveProfileId);

    public Task<List<PlaylistEntity>> GetDueForAutoSyncAsync(
        CancellationToken ct = default, bool forceAll = false)
        => _queries.GetDueForAutoSyncAsync(ct, forceAll);

    /// <summary>Stamps an auto-sync attempt (success or failure).</summary>
    public Task RecordSyncAttemptAsync(string playlistId, CancellationToken ct = default)
        => _queries.RecordSyncAttemptAsync(playlistId, ct);

    public virtual Task<(int updated, int skipped, int failed)> RetagLibraryAsync(CancellationToken ct = default)
        => _queries.RetagLibraryAsync(ct);

    public Task<(int recomputed, int missing, int flagged)> RecomputeMissingFactsAsync(CancellationToken ct = default)
        => _queries.RecomputeMissingFactsAsync(ct);

    public Task<PlaylistEntity> AddOrRefreshAsync(string sourceUrl, string? targetDirectory = null, CancellationToken ct = default)
        => _snapshots.AddOrRefreshAsync(sourceUrl, targetDirectory, ct);

    public bool CanHandleSourceUrl(string sourceUrl)
        => _snapshots.CanHandleSourceUrl(sourceUrl);

    internal Task<(Playlist Playlist, Platform Platform)> FetchLiveAsync(
        string sourceUrl, CancellationToken ct = default)
        => _snapshots.FetchLiveAsync(sourceUrl, ct);

    public Task<(PlaylistEntity Playlist, bool NewlySaved)> AddOrRefreshDetailedAsync(
        string sourceUrl, string? targetDirectory = null, CancellationToken ct = default,
        PlaylistStorageOptions? storage = null)
        => _snapshots.AddOrRefreshDetailedAsync(sourceUrl, targetDirectory, ct, storage);

    public Task<PlaylistEntity> AddOrRefreshLikedAsync(
        string providerName, string? targetDirectory = null,
        string? existingPlaylistId = null, CancellationToken ct = default,
        IProgress<LikedImportProgress>? progress = null,
        PlaylistStorageOptions? storage = null)
        => _snapshots.AddOrRefreshLikedAsync(
            providerName, targetDirectory, existingPlaylistId, ct, progress, storage);

    public Task<(int playlists, int tracks)> ImportFileAsync(
        ImportedFile file, string? targetDirectory = null, CancellationToken ct = default,
        PlaylistStorageOptions? storage = null)
        => _snapshots.ImportFileAsync(file, targetDirectory, ct, storage);

    public Task<(int playlists, int tracks)> ImportFilesAsync(
        IEnumerable<ImportedFile> files, string? targetDirectory = null, CancellationToken ct = default,
        PlaylistStorageOptions? storage = null)
        => _snapshots.ImportFilesAsync(files, targetDirectory, ct, storage);

    public Task<PlaylistEntity> RefreshAsync(string playlistId, CancellationToken ct = default)
        => _snapshots.RefreshAsync(playlistId, ct);

    public Task<PlaylistEntity> RefreshAsync(string playlistId, string targetDirectory, CancellationToken ct = default)
        => _snapshots.RefreshAsync(playlistId, targetDirectory, ct);

    public Task<string> ExportAsync(IEnumerable<string>? playlistIds = null, CancellationToken ct = default)
        => _transfer.ExportAsync(playlistIds, ct);

    public Task<byte[]> ExportCsvAsync(string playlistId, CancellationToken ct = default)
        => _transfer.ExportCsvAsync(playlistId, ct);

    public Task<byte[]> ExportCsvZipAsync(IEnumerable<string> playlistIds, CancellationToken ct = default)
        => _transfer.ExportCsvZipAsync(playlistIds, ct);

    public Task<int> ImportAsync(string json, CancellationToken ct = default)
        => _transfer.ImportAsync(json, ct);
}
