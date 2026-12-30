using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.AppleMusic;
using MelodyBridge.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Services;

/// <summary>
/// Everything that turns a source into a stored playlist: fetching it
/// (account first, public fallback), reconciling the snapshot, refreshing,
/// importing files and resolving which source provider handles a URL.
/// </summary>
internal sealed class PlaylistSnapshots
{
    private readonly IDbContextFactory<MelodyBridgeDbContext> _dbFactory;
    private readonly ISourceProvider[] _providers;
    private readonly IAccountSourceProvider[] _accountProviders;
    private readonly SettingsStore _settings;
    private readonly ILogger _logger;
    private readonly TrackLinker? _linker;
    private readonly DataChangeTracker _changes;
    private readonly PlaylistCoverStore? _covers;
    private readonly ArchiveCopyService? _archiveCopies;

    public PlaylistSnapshots(
        IDbContextFactory<MelodyBridgeDbContext> dbFactory,
        ISourceProvider[] providers,
        IAccountSourceProvider[] accountProviders,
        SettingsStore settings,
        ILogger logger,
        TrackLinker? linker = null,
        DataChangeTracker? changes = null,
        PlaylistCoverStore? covers = null,
        ArchiveCopyService? archiveCopies = null)
    {
        _dbFactory = dbFactory;
        _providers = providers;
        _accountProviders = accountProviders;
        _settings = settings;
        _logger = logger;
        _linker = linker;
        _changes = changes ?? new DataChangeTracker();
        _covers = covers;
        _archiveCopies = archiveCopies;
    }

    /// <summary>
    /// Fetches a playlist: the account path first (private playlists, fresh
    /// metadata), the public path as the independent fallback. The public
    /// fetcher needs no account and keeps working when the auth flow or the
    /// account breaks.
    ///
    /// Spotify can have two connections at once: the official OAuth app and
    /// the unofficial web session. Both are tried, official first, in that
    /// order regardless of how DI listed them.
    /// </summary>
    private async Task<Playlist> FetchWithAccountFallbackAsync(
        ISourceProvider provider, string sourceIdentifier, CancellationToken ct)
    {
        var candidates = _accountProviders
            .Where(a => a.Name.Equals(provider.Name, StringComparison.OrdinalIgnoreCase)
                        || provider.Platform == Platform.Spotify
                        && a is SpotifyUnofficialAccountProvider)
            .OrderBy(a => a is SpotifyAccountProvider ? 0
                : a is SpotifyUnofficialAccountProvider ? 1
                : 2)
            .ToList();

        foreach (var account in candidates)
        {
            try
            {
                // A settings read can fail too; the public path must not be
                // lost because one account could not answer that question.
                if (!await account.IsConnectedAsync(ct)) continue;

                var viaAccount = provider.Platform switch
                {
                    Platform.Spotify when account is SpotifyAccountProvider spotify =>
                        await spotify.TryGetPlaylistViaAccountAsync(
                            SpotifySourceProvider.ExtractPlaylistId(sourceIdentifier), ct),
                    Platform.Spotify when account is SpotifyUnofficialAccountProvider unofficial =>
                        await unofficial.TryGetPlaylistViaAccountAsync(
                            SpotifySourceProvider.ExtractPlaylistId(sourceIdentifier), ct),
                    Platform.YouTubeMusic when account is YouTubeAccountProvider youtube =>
                        await youtube.TryGetPlaylistViaAccountAsync(
                            YouTubeSourceProvider.GetPlaylistId(sourceIdentifier), ct),
                    Platform.AppleMusic when account is AppleMusicAccountProvider apple =>
                        await apple.TryGetPlaylistViaAccountAsync(sourceIdentifier, ct),
                    _ => null,
                };
                if (viaAccount is not null) return viaAccount;

                _logger.LogInformation(
                    "Account fetch for '{Source}' through {Account} returned nothing; trying the next path",
                    sourceIdentifier, account.Name);
            }
            catch (AppleMusicStorefrontException)
            {
                // A storefront-less Apple link cannot be safely answered by
                // the public US catalog. Surface the account's clear error
                // instead of silently importing the wrong country edition.
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogInformation(
                    "Account fetch for '{Source}' through {Account} failed ({Message}); trying the next path",
                    sourceIdentifier, account.Name, ex.Message);
            }
        }

        return await provider.GetPlaylistAsync(sourceIdentifier);
    }

    /// <summary>
    /// Fetch a playlist live from its source platform and persist it.
    /// Reuses the existing row when the playlist was saved before (match on
    /// platform + external ID), so re-syncing updates instead of duplicating.
    /// </summary>
    public async Task<PlaylistEntity> AddOrRefreshAsync(string sourceUrl, string? targetDirectory = null, CancellationToken ct = default)
        => (await AddOrRefreshDetailedAsync(sourceUrl, targetDirectory, ct)).Playlist;

    /// <summary>True when a registered provider or account route can fetch the URL.</summary>
    internal bool CanHandleSourceUrl(string sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(sourceUrl)) return false;
        if (ResolveLikedAccount(sourceUrl) is not null) return true;
        if (sourceUrl.StartsWith(AppleMusicUrls.LibraryPrefix, StringComparison.OrdinalIgnoreCase))
            return _accountProviders.OfType<AppleMusicAccountProvider>().Any();
        return ResolveProvider(sourceUrl) is not null;
    }

    /// <summary>
    /// Fetches a playlist live without saving a snapshot. Used by both
    /// AddOrRefreshDetailedAsync and multi-source merging.
    /// </summary>
    internal async Task<(Playlist Playlist, Platform Platform)> FetchLiveAsync(
        string sourceUrl, CancellationToken ct = default)
    {
        if (ResolveLikedAccount(sourceUrl) is { } likedAccount)
        {
            var liked = await likedAccount.GetLikedPlaylistAsync(ct);
            return (liked, PlatformForLikedAccount(likedAccount.Name));
        }

        if (sourceUrl.StartsWith(AppleMusicUrls.LibraryPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var account = _accountProviders
                .OfType<AppleMusicAccountProvider>()
                .FirstOrDefault()
                ?? throw new InvalidOperationException(
                    "An Apple Music library playlist needs the Apple Music web session.");
            var libraryId = sourceUrl[AppleMusicUrls.LibraryPrefix.Length..].Trim();
            if (libraryId.Length == 0)
                throw new InvalidOperationException("The Apple Music library playlist id is empty.");
            var libraryPlaylist = await account.TryGetPlaylistViaAccountAsync(libraryId, ct)
                ?? throw new InvalidOperationException(
                    "Apple Music did not hand over that library playlist. "
                    + "Reconnect the web session or paste a shared link instead.");
            return (libraryPlaylist, Platform.AppleMusic);
        }

        var provider = ResolveProvider(sourceUrl)
            ?? throw new InvalidOperationException(
                $"No source provider can handle '{sourceUrl}'. Supported: {string.Join(", ", _providers.Select(p => p.Name))}");

        var playlist = await FetchWithAccountFallbackAsync(provider, sourceUrl, ct);
        return (playlist, provider.Platform);
    }

    private static Platform PlatformForLikedAccount(string accountName) => accountName switch
    {
        SpotifyAccountProvider.ProviderName => Platform.Spotify,
        SpotifyUnofficialAccountProvider.ProviderName => Platform.Spotify,
        YouTubeAccountProvider.ProviderName => Platform.YouTubeMusic,
        AppleMusicAccountProvider.ProviderName => Platform.AppleMusic,
        _ => throw new InvalidOperationException($"Unknown account '{accountName}'."),
    };

    /// <summary>
    /// Same fetch, plus whether the playlist was newly saved or updated an
    /// existing row. The add form says "updated" instead of "saved" with it.
    /// Storage options apply to a new row only.
    /// </summary>
    public async Task<(PlaylistEntity Playlist, bool NewlySaved)> AddOrRefreshDetailedAsync(
        string sourceUrl, string? targetDirectory = null, CancellationToken ct = default,
        PlaylistStorageOptions? storage = null)
    {
        storage ??= targetDirectory is null
            ? null
            : new PlaylistStorageOptions(targetDirectory, Array.Empty<string>(), false);
        var (playlist, platform) = await FetchLiveAsync(sourceUrl, ct);
        return await SaveSnapshotAsync(
            platform, playlist, sourceUrl, targetDirectory, ct: ct, storage: storage);
    }

    /// <summary>
    /// The logged-in user's liked songs, imported through their account.
    /// </summary>
    public async Task<PlaylistEntity> AddOrRefreshLikedAsync(
        string providerName, string? targetDirectory = null,
        string? existingPlaylistId = null, CancellationToken ct = default,
        IProgress<LikedImportProgress>? progress = null,
        PlaylistStorageOptions? storage = null)
    {
        var account = _accountProviders.FirstOrDefault(
            a => a.Name.Equals(providerName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"No account provider '{providerName}'.");

        progress?.Report(new LikedImportProgress(0, 0, 0, null, "fetching"));
        var playlist = await account.GetLikedPlaylistAsync(ct);
        return (await SaveSnapshotAsync(
            playlist: playlist,
            providerPlatform: account.Name switch
            {
                SpotifyAccountProvider.ProviderName => Platform.Spotify,
                SpotifyUnofficialAccountProvider.ProviderName => Platform.Spotify,
                YouTubeAccountProvider.ProviderName => Platform.YouTubeMusic,
                AppleMusicAccountProvider.ProviderName => Platform.AppleMusic,
                _ => throw new InvalidOperationException($"Unknown account '{providerName}'."),
            },
            sourceUrl: playlist.SourceUrl,
            targetDirectory: targetDirectory,
            existingPlaylistId: existingPlaylistId,
            ct: ct,
            progress: progress,
            storage: storage)).Entity;
    }

    /// <summary>
    /// Imports playlists parsed from a user-provided file (Exportify CSV
    /// or a Spotify privacy export). Each one goes through the normal
    /// snapshot pipeline, so re-imports update instead of duplicating.
    /// Returns (importedPlaylists, totalTracks).
    /// </summary>
    public async Task<(int playlists, int tracks)> ImportFileAsync(
        ImportedFile file, string? targetDirectory = null, CancellationToken ct = default,
        PlaylistStorageOptions? storage = null)
    {
        var imported = 0;
        var totalTracks = 0;

        foreach (var incoming in file.Playlists)
        {
            if (incoming.Tracks.Count == 0) continue;

            // Stable identity per imported playlist: re-uploading the
            // same file refreshes (the YourLibrary liked-songs import
            // always lands on spotify:import:liked, kept apart from the
            // OAuth spotify:liked). Manual imports have no live source
            // to pull from, so they count as Unknown platform: the cards
            // say Imported, and refresh/auto-sync leave them alone.
            var slug = PlaylistRules.Slugify(incoming.Name);
            await SaveSnapshotAsync(
                providerPlatform: Platform.Unknown,
                playlist: new Playlist
                {
                    Id = slug,
                    Name = incoming.Name,
                    Owner = incoming.Owner,
                    Tracks = incoming.Tracks.ToList(),
                },
                sourceUrl: $"spotify:import:{slug}",
                targetDirectory: targetDirectory,
                ct: ct,
                storage: storage);
            imported++;
            totalTracks += incoming.Tracks.Count;
        }

        _logger.LogInformation("File import ({Kind}): {Playlists} {PlaylistWord}, {Tracks} {TrackWord}",
            file.Kind, imported, imported == 1 ? "playlist" : "playlists",
            totalTracks, totalTracks == 1 ? "track" : "tracks");
        return (imported, totalTracks);
    }

    /// <summary>
    /// Imports every playlist of one uploaded file (a zip holds several).
    /// The counts are summed; each playlist keeps the identity of its own
    /// file, so a re-upload still updates instead of duplicating.
    /// </summary>
    public async Task<(int playlists, int tracks)> ImportFilesAsync(
        IEnumerable<ImportedFile> files, string? targetDirectory = null, CancellationToken ct = default,
        PlaylistStorageOptions? storage = null)
    {
        var playlists = 0;
        var tracks = 0;
        foreach (var file in files)
        {
            var (filePlaylists, fileTracks) = await ImportFileAsync(file, targetDirectory, ct, storage);
            playlists += filePlaylists;
            tracks += fileTracks;
        }
        return (playlists, tracks);
    }

    private async Task<(PlaylistEntity Entity, bool NewlySaved)> SaveSnapshotAsync(
        Platform providerPlatform, Playlist playlist, string? sourceUrl,
        string? targetDirectory = null, string? existingPlaylistId = null,
        CancellationToken ct = default,
        IProgress<LikedImportProgress>? progress = null,
        PlaylistStorageOptions? storage = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);

        PlaylistEntity? entity = null;
        if (!string.IsNullOrWhiteSpace(existingPlaylistId))
        {
            // A separate spotify liked import can move from the official
            // account to the web session. The grouped service row must update
            // that playlist, not create a second one under the other route's
            // external id.
            entity = await db.Playlists
                .Include(p => p.Tracks)
                .FirstOrDefaultAsync(p => p.Id == existingPlaylistId, ct);
        }
        entity ??= await db.Playlists
            .Include(p => p.Tracks)
            .FirstOrDefaultAsync(p => p.SourcePlatform == providerPlatform &&
                                     p.ExternalId == playlist.Id, ct);

        var isNew = entity is null;
        entity ??= new PlaylistEntity
        {
            Id = Guid.NewGuid().ToString(),
            SourceUrl = sourceUrl ?? playlist.Id ?? "unknown-source",

            SourcePlatform = providerPlatform,
        };

        entity.Name = playlist.Name ?? entity.Name;
        entity.Description = playlist.Description;
        entity.SourceUrl = sourceUrl ?? entity.SourceUrl;
        entity.SourcePlatform = providerPlatform;
        entity.ExternalId = playlist.Id;
        if (!string.IsNullOrWhiteSpace(playlist.CoverImageUrl))
            entity.CoverImageUrl = playlist.CoverImageUrl;
        entity.Owner = playlist.Owner;

        // The declared total survives the save: when the source fetched
        // fewer tracks than it advertises (a failed page mid-playlist,
        // rate limiting) the mismatch stays visible in the entity and
        // the sync is marked with a warning, never a clean Completed.
        entity.TrackCount = playlist.TrackCount ?? playlist.Tracks?.Count ?? 0;
        entity.LastSyncAt = DateTime.UtcNow;
        var partial = playlist.Warning is { Length: > 0 }
            || playlist.TrackCount is > 0 && playlist.Tracks is { Count: > 0 }
                && playlist.Tracks.Count < playlist.TrackCount;
        entity.LastSyncStatus = partial ? SyncStatus.CompletedWithWarning : SyncStatus.Completed;
        if (partial)
        {
            entity.SyncWarning = playlist.Warning is { Length: > 0 }
                ? playlist.Warning
                : $"partial fetch: got {playlist.Tracks?.Count ?? 0} of {playlist.TrackCount} tracks";
            _logger.LogWarning(
                "Playlist '{Playlist}' synced partially: {Fetched} of {Total} tracks",
                entity.Name, playlist.Tracks?.Count ?? 0, playlist.TrackCount);
        }
        else entity.SyncWarning = null;
        // Storage choices belong to a new playlist. A re-import or refresh
        // keeps the folder, archive selection and quality the saved row
        // already has; only the track snapshot moves.
        if (isNew)
        {
            var folders = await _settings.GetBoolAsync("playlist_folders", true, ct);
            var music = await _settings.GetAsync("music_path", "/music", ct);
            if (storage?.TargetDirectory is not null)
            {
                entity.TargetDirectory = storage.TargetDirectory;
                entity.UsePlaylistSubfolder = storage.UsePlaylistSubfolder;
            }
            else if (targetDirectory is not null)
            {
                entity.TargetDirectory = targetDirectory;
                entity.UsePlaylistSubfolder = PlaylistRules.HasPlaylistToken(targetDirectory)
                    || (!PlaylistRules.HasExplicitFolderMarker(targetDirectory) && folders);
            }
            else
            {
                entity.TargetDirectory = PlaylistRules.TrimTrailingSeparators(music);
                entity.UsePlaylistSubfolder = folders;
            }
            entity.PublishToMediaServer = storage?.PublishToMediaServer ?? true;
            entity.AllowCrossDiskPublishCopy = storage?.AllowCrossDiskPublishCopy ?? false;
            // A new playlist starts with no archive copies. The explicit
            // empty selection is different from a legacy null: it means
            // "no destinations", not "every enabled destination".
            var archiveIds = storage?.ArchiveProfileIds ?? Array.Empty<string>();
            entity.ArchiveProfileIds = PlaylistArchiveSelection.Serialize(archiveIds);
            entity.ArchiveEnabled = storage?.ArchiveEnabled == true && archiveIds.Count > 0;
        }

        // Same for the quality: the app-wide default seeds every new
        // playlist (account import, liked songs, file import), and the
        // playlist page can change it afterwards.
        if (isNew)
        {
            var defaultQuality = await _settings.GetAsync("default_quality", "auto", ct);
            entity.PreferredFormat = PlaylistRules.IsValidFormat(defaultQuality) ? defaultQuality : "auto";
        }

        // Every new playlist destination joins ScanLocations (including
        // archive-root primary destinations) so local files can be scanned
        // and reconciled.
        if (isNew && !string.IsNullOrWhiteSpace(entity.TargetDirectory))
        {
            var folders = await _settings.GetBoolAsync("playlist_folders", true, ct);
            var music = await _settings.GetAsync("music_path", "/music", ct);
            var scanLocation = PlaylistRules.ResolveScanLocation(entity, music, folders);
            if (!string.IsNullOrWhiteSpace(scanLocation) && Path.IsPathFullyQualified(scanLocation))
                await PlaylistQueries.EnsureScanLocationAsync(db, scanLocation, ct);
        }

        // Reconcile the snapshot according to the playlist's SyncMode:
        //  Additive: removed-from-source tracks are kept but flagged.
        //  Mirror   : removed-from-source tracks are deleted entirely.
        var mode = PlaylistRules.ParseSyncMode(entity.SyncMode);
        var incoming = playlist.Tracks ?? [];
        progress?.Report(new LikedImportProgress(0, incoming.Count, 0, null, "merging"));
        var incomingIds = incoming
            .Select(t => t.PlatformSongID?.ID ?? t.SongID?.ID)
            .Where(id => id is not null)
            .ToHashSet();

        // Protect sibling sources when a playlist already uses multi-source provenance:
        // re-importing one source URL must not delete or detach tracks owned by other sources.
        var multiSources = isNew
            ? new List<PlaylistSourceEntity>()
            : await db.PlaylistSources.AsNoTracking()
                .Where(s => s.PlaylistEntityId == entity.Id)
                .ToListAsync(ct);
        var hasMultiSources = multiSources.Count >= 1;
        PlaylistSourceEntity? matchingMultiSource = null;
        var siblingClaimedTrackIds = new HashSet<int>();
        if (hasMultiSources)
        {
            var canonicalIncoming = PlaylistSourcesService.CanonicalizeSourceUrl(sourceUrl ?? entity.SourceUrl);
            matchingMultiSource = multiSources.FirstOrDefault(s =>
                string.Equals(
                    PlaylistSourcesService.CanonicalizeSourceUrl(s.SourceUrl),
                    canonicalIncoming,
                    StringComparison.OrdinalIgnoreCase));
            var siblingSourceIds = multiSources
                .Where(s => matchingMultiSource is null || s.Id != matchingMultiSource.Id)
                .Select(s => s.Id)
                .ToList();
            if (siblingSourceIds.Count > 0)
            {
                siblingClaimedTrackIds = (await db.PlaylistTrackSources.AsNoTracking()
                    .Where(l => siblingSourceIds.Contains(l.PlaylistSourceId))
                    .Select(l => l.TrackId)
                    .ToListAsync(ct))
                    .ToHashSet();
            }
        }

        // Carry over stable identity, download state and the measured
        // audio facts for tracks that persist across syncs: ExternalId is
        // the join key. A playlist may legally contain the same track
        // twice, so each incoming occurrence takes the next prior row
        // with that id instead of a dictionary throwing on duplicates.
        var priorsByExternalId = entity.Tracks
            .Where(t => t.ExternalId is not null)
            .GroupBy(t => t.ExternalId!)
            .ToDictionary(g => g.Key, g => new Queue<TrackEntity>(g));

        var removed = entity.Tracks
            .Where(t => t.ExternalId is not null && !incomingIds.Contains(t.ExternalId))
            .ToList();

        // Pinned rows are local additions: the user asked for them, or the
        // 2-way sync found them on the media server. A source refresh that
        // does not list them says nothing about them, so they stay attached
        // in both sync modes instead of becoming history or being deleted.
        var pinnedIds = entity.Tracks
            .Where(t => t.PinnedLocal
                || string.Equals(t.Origin, TrackOrigins.MediaServer, StringComparison.Ordinal)
                || string.Equals(t.Origin, TrackOrigins.Local, StringComparison.Ordinal)
                || string.Equals(t.Origin, TrackOrigins.Api, StringComparison.Ordinal)
                || siblingClaimedTrackIds.Contains(t.Id))
            .Select(t => t.Id)
            .ToHashSet();
        var pinned = removed
            .Where(t => pinnedIds.Contains(t.Id))
            .ToList();
        removed = removed.Except(pinned).ToList();

        // A partial fetch did not see the whole playlist, so "absent
        // from source" is not a fact yet: keep those rows attached to
        // the playlist and let the next complete sync do the bookkeeping.
        var withheld = new List<TrackEntity>();
        if (partial && removed.Count > 0)
        {
            _logger.LogWarning(
                "Partial sync for '{Playlist}': keeping {Count} unseen rows until a complete sync",
                entity.Name, removed.Count);
            withheld = removed;
            removed = new List<TrackEntity>();
        }
        // Pinned rows were never source rows: keep them attached and let
        // the stale-row sweep below leave them alone. A pinned row with no
        // external id is not part of `removed` at all, so it needs the same
        // protection explicitly.
        withheld.AddRange(entity.Tracks
            .Where(track => pinnedIds.Contains(track.Id)
                && (track.ExternalId is null || !incomingIds.Contains(track.ExternalId))));

        var mirrorRemovedMelodyIds = mode == PlaylistSyncMode.Mirror
            ? removed.Where(t => !string.IsNullOrWhiteSpace(t.MelodyId))
                .Select(t => t.MelodyId!)
                .Distinct(StringComparer.Ordinal)
                .ToList()
            : new List<string>();

        if (mode == PlaylistSyncMode.Mirror)
        {
            var removedTrackIds = removed.Select(t => t.Id).Where(id => id > 0).ToList();
            if (removedTrackIds.Count > 0)
            {
                var orphanCopies = await db.TrackArchiveCopies
                    .Where(c => removedTrackIds.Contains(c.TrackId))
                    .ToListAsync(ct);
                if (orphanCopies.Count > 0)
                    db.TrackArchiveCopies.RemoveRange(orphanCopies);
                var orphanClaims = await db.PlaylistTrackSources
                    .Where(l => removedTrackIds.Contains(l.TrackId))
                    .ToListAsync(ct);
                if (orphanClaims.Count > 0)
                    db.PlaylistTrackSources.RemoveRange(orphanClaims);
            }
            db.Tracks.RemoveRange(removed);
        }
        else
        {
            // Additive: keep history rows, but detach them from the playlist
            // relationship so re-assigning Tracks below does not delete them.
            foreach (var track in removed)
            {
                track.DownloadStatus = "removed-from-source";
                track.PlaylistSnapshotId = track.Id; // remember origin; relationship dropped below
                entity.Tracks.Remove(track);
            }
        }

        // Pinned rows may duplicate a source row that just arrived: only
        // one row per external id is rebuilt, and the withholds below are
        // deduplicated on their row id.
        withheld = withheld
            .GroupBy(track => track.Id)
            .Select(group => group.First())
            .ToList();

        // Update the surviving rows in place. Reusing the entity keeps its
        // id, download state and measured facts, and an unchanged source
        // row costs no write at all: the old delete-everything-and-insert
        // approach rewrote a 3000-track playlist on every refresh and held
        // SQLite's single writer for seconds. Withheld (partial-fetch) rows
        // stay attached and survive untouched.
        var reusedTrackIds = new HashSet<int>();
        var rebuilt = new List<TrackEntity>(incoming.Count + withheld.Count);
        for (var i = 0; i < incoming.Count; i++)
        {
            var source = incoming[i];
            var externalId = source.PlatformSongID?.ID ?? source.SongID?.ID;
            TrackEntity? prior = null;
            if (externalId is not null
                && priorsByExternalId.TryGetValue(externalId, out var priors)
                && priors.Count > 0)
            {
                prior = priors.Dequeue();
            }

            var mapped = PlaylistRules.MapTrack(source, providerPlatform, entity.Id, i);
            mapped.IsLiked = source.IsLiked;
            if (prior is null)
            {
                rebuilt.Add(mapped);
            }
            else
            {
                ApplySourceMetadata(prior, mapped);
                reusedTrackIds.Add(prior.Id);
                rebuilt.Add(prior);
            }

            progress?.Report(new LikedImportProgress(
                i + 1, incoming.Count, 0,
                string.Join(" - ", new[] { mapped.Artist, mapped.Title }
                    .Where(part => !string.IsNullOrWhiteSpace(part))),
                "merging"));
        }

        // Rows the source no longer lists (and duplicate leftovers) go.
        // History rows the additive mode detached above are not touched
        // again here. Pinned leftovers that were not part of the source
        // rebuild stay attached.
        foreach (var leftover in entity.Tracks
                     .Where(track => pinnedIds.Contains(track.Id)
                         && !reusedTrackIds.Contains(track.Id))
                     .ToList())
        {
            if (withheld.All(track => track.Id != leftover.Id))
                withheld.Add(leftover);
        }
        var removedIds = removed.Select(t => t.Id).ToHashSet();
        var stale = entity.Tracks
            .Except(withheld)
            .Where(t => !reusedTrackIds.Contains(t.Id) && !removedIds.Contains(t.Id)
                && !pinnedIds.Contains(t.Id))
            .ToList();
        db.Tracks.RemoveRange(stale);

        rebuilt.AddRange(withheld);
        entity.Tracks = rebuilt;
        // A partial fetch keeps the source's declared total so the badge
        // still shows what is missing; a complete refresh counts the rows.
        entity.TrackCount = partial
            ? playlist.TrackCount is > 0 ? playlist.TrackCount.Value : rebuilt.Count
            : rebuilt.Count;

        if (isNew) db.Playlists.Add(entity);
        progress?.Report(new LikedImportProgress(incoming.Count, incoming.Count, 0, null, "saving"));
        await SqliteDatabase.RetryBusyAsync(async () =>
        {
            await db.SaveChangesAsync(ct);
            return true;
        }, ct: ct);

        if (matchingMultiSource is not null)
        {
            var existingClaims = (await db.PlaylistTrackSources.AsNoTracking()
                .Where(l => l.PlaylistSourceId == matchingMultiSource.Id)
                .Select(l => l.TrackId)
                .ToListAsync(ct))
                .ToHashSet();
            foreach (var track in rebuilt)
            {
                if (track.Id == 0) continue;
                if (existingClaims.Contains(track.Id)) continue;
                if (track.ExternalId is null || !incomingIds.Contains(track.ExternalId)) continue;
                db.PlaylistTrackSources.Add(new PlaylistTrackSourceEntity
                {
                    TrackId = track.Id,
                    PlaylistSourceId = matchingMultiSource.Id,
                    ExternalId = track.ExternalId,
                });
                existingClaims.Add(track.Id);
            }
            if (db.ChangeTracker.HasChanges())
                await SqliteDatabase.RetryBusyAsync(() => db.SaveChangesAsync(ct), ct: ct);
        }
        if (_archiveCopies is not null && mirrorRemovedMelodyIds.Count > 0)
        {
            try
            {
                await _archiveCopies.ReconcileCanonicalManagedLinksAsync(mirrorRemovedMelodyIds, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Managed link reconcile after Mirror sync skipped");
            }
        }
        _changes.Bump();

        // The library may already hold some of these tracks (the same
        // songs live in another playlist): link them right away, so this
        // playlist owns its own file names and archive copies before
        // anyone clicks download. A linking problem never fails the sync.
        if (_linker is not null)
        {
            try
            {
                await _linker.LinkSharedTracksAsync(entity.Id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Linking existing files for '{Playlist}' failed", entity.Name);
            }
        }

        progress?.Report(new LikedImportProgress(incoming.Count, incoming.Count, 0, null, "complete"));
        var trackCount = entity.Tracks.Count;
        var platformLabel = providerPlatform == Platform.Unknown ? "Imported" : providerPlatform.ToString();
        _logger.LogInformation("{Action} playlist '{Name}' ({Platform}) with {Count} {TrackWord}",
            isNew ? "Added" : "Refreshed", entity.Name, platformLabel, trackCount,
            trackCount == 1 ? "track" : "tracks");

        // Cache or refresh the source/collage cover when needed. A failed
        // source never fails the snapshot.
        if (_covers is not null
            && (!string.IsNullOrWhiteSpace(entity.CoverImageUrl)
                || !PlaylistCoverStore.ShouldNeverGenerateCollage(entity)))
        {
            try
            {
                await _covers.EnsureSourceCachedAsync(entity.Id, ct: ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Cover cache for '{Playlist}' failed", entity.Name);
            }
        }

        return (entity, isNew);
    }

    /// <summary>
    /// Adds one already-downloaded file to a playlist as a pinned local
    /// row: the manual download page and the URL download use this so the
    /// file appears in the playlist, its folder and the managed library.
    /// Returns the existing row when the same MELODY_ID is already there.
    /// </summary>
    public async Task<TrackEntity> AddDownloadedTrackAsync(
        string playlistId, Track metadata, string melodyId, string path,
        string origin, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists
            .Include(p => p.Tracks)
            .FirstOrDefaultAsync(p => p.Id == playlistId, ct)
            ?? throw new InvalidOperationException($"Playlist '{playlistId}' not found");

        var existing = playlist.Tracks.FirstOrDefault(track =>
            string.Equals(track.MelodyId, melodyId, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (string.IsNullOrWhiteSpace(existing.CurrentPath) && File.Exists(path))
            {
                existing.CurrentPath = path;
                existing.DownloadStatus = "downloaded";
                existing.LastSeenAt = DateTime.UtcNow;
                await db.SaveChangesAsync(ct);
                _changes.Bump();
            }
            return existing;
        }

        var duration = metadata.Duration;
        // Shift existing rows down so newly added tracks sit at the top.
        foreach (var existingTrack in playlist.Tracks)
            existingTrack.Position = (existingTrack.Position ?? 0) + 1;
        var row = new TrackEntity
        {
            MelodyId = melodyId,
            Title = metadata.Title,
            Artist = metadata.Artist,
            Album = metadata.Album,
            AlbumArtist = metadata.AlbumArtist,
            CoverUrl = metadata.CoverUrl,
            Isrc = metadata.Isrc,
            RecordingMbid = metadata.RecordingMbid,
            DurationMs = (long?)duration?.TotalMilliseconds,
            MediaType = metadata.MediaType.ToString(),
            Position = 0,
            DownloadStatus = "downloaded",
            CurrentPath = path,
            SourceUrl = metadata.CurrentTrackLocation?.Path,
            Platform = metadata.SourcePlatform.ToString(),
            PlaylistEntityId = playlist.Id,
            IsHardLink = false,
            Origin = origin,
            PinnedLocal = true,
            AddedAt = DateTime.UtcNow,
            LastSeenAt = DateTime.UtcNow,
            IsLiked = metadata.IsLiked,
        };
        row.Bitrate = Audio.BitrateProbe.MeasureKbps(path);
        AudioProbe.Fill(row, path);
        playlist.Tracks.Add(row);
        playlist.TrackCount = playlist.Tracks.Count;
        db.Tracks.Add(row);
        await db.SaveChangesAsync(ct);

        // A file that already existed may predate the identifiers the
        // caller supplied. Write the missing ones so the media server and
        // later requests can match it.
        if (!string.IsNullOrWhiteSpace(metadata.Isrc) || !string.IsNullOrWhiteSpace(metadata.RecordingMbid))
        {
            Tagging.TaglibHelper.WriteExternalIds(path, metadata.Isrc, metadata.RecordingMbid);
        }

        if (_linker is not null)
        {
            try
            {
                await _linker.ArchiveDownloadedTrackAsync(row, db, ct);
                await db.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Archive copies for the manual download '{Title}' failed", row.Title);
            }
        }

        _changes.Bump();
        return row;
    }

    /// <summary>
    /// Adds a row that already has a local source file, then links that
    /// file into the playlist's own folder when the quality fits. Used by
    /// the v1 track request when the song already exists in the library.
    /// </summary>
    public async Task<TrackEntity> ImportExistingFileAsync(
        string playlistId, Track metadata, string melodyId, string sourcePath,
        DownloadQuality requested, string origin, CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var playlist = await db.Playlists
            .Include(p => p.Tracks)
            .FirstOrDefaultAsync(p => p.Id == playlistId, ct)
            ?? throw new InvalidOperationException($"Playlist '{playlistId}' not found");

        var existing = playlist.Tracks.FirstOrDefault(track =>
            string.Equals(track.MelodyId, melodyId, StringComparison.Ordinal));
        if (existing is not null && ExistingFileSatisfies(existing, requested))
            return existing;

        var format = Path.GetExtension(sourcePath).TrimStart('.').ToLowerInvariant();
        var bitrate = Audio.BitrateProbe.MeasureKbps(sourcePath);
        var row = existing;
        var pinRow = row is null || row.PinnedLocal || TrackOrigins.IsPinned(row.Origin);
        if (row is null)
        {
            foreach (var existingTrack in playlist.Tracks)
                existingTrack.Position = (existingTrack.Position ?? 0) + 1;
            row = new TrackEntity
            {
                MelodyId = melodyId,
                Title = metadata.Title,
                Artist = metadata.Artist,
                Album = metadata.Album,
                AlbumArtist = metadata.AlbumArtist,
                CoverUrl = metadata.CoverUrl,
                Isrc = metadata.Isrc,
                RecordingMbid = metadata.RecordingMbid,
                DurationMs = (long?)metadata.Duration?.TotalMilliseconds,
                MediaType = format,
                Position = 0,
                DownloadStatus = "pending",
                CurrentPath = null,
                Bitrate = bitrate,
                Platform = metadata.SourcePlatform.ToString(),
                PlaylistEntityId = playlist.Id,
                IsHardLink = false,
                Origin = origin,
                PinnedLocal = true,
                AddedAt = DateTime.UtcNow,
                LastSeenAt = DateTime.UtcNow,
                IsLiked = metadata.IsLiked,
            };
            playlist.Tracks.Add(row);
            playlist.TrackCount = playlist.Tracks.Count;
            db.Tracks.Add(row);
        }
        else
        {
            // A pending or low-quality target row is reused, but it does
            // not claim the source path until a real link succeeds.
            row.Title = metadata.Title ?? row.Title;
            row.Artist = metadata.Artist ?? row.Artist;
            row.Album = metadata.Album ?? row.Album;
            row.AlbumArtist = metadata.AlbumArtist ?? row.AlbumArtist;
            row.CoverUrl = metadata.CoverUrl ?? row.CoverUrl;
            row.Isrc = metadata.Isrc ?? row.Isrc;
            row.RecordingMbid = metadata.RecordingMbid ?? row.RecordingMbid;
            row.DurationMs = (long?)metadata.Duration?.TotalMilliseconds ?? row.DurationMs;
            row.MediaType = format;
            row.Bitrate = bitrate;
            row.DownloadError = null;
            row.Warning = null;
            row.ReviewKind = null;
            row.ReviewText = null;
            if (pinRow)
            {
                row.PinnedLocal = true;
                row.Origin ??= origin;
            }
            row.AddedAt ??= DateTime.UtcNow;
            row.LastSeenAt = DateTime.UtcNow;
            row.IsLiked |= metadata.IsLiked;
        }
        await db.SaveChangesAsync(ct);

        if (!string.IsNullOrWhiteSpace(metadata.Isrc) || !string.IsNullOrWhiteSpace(metadata.RecordingMbid))
        {
            Tagging.TaglibHelper.WriteExternalIds(sourcePath, metadata.Isrc, metadata.RecordingMbid);
        }

        if (_linker is not null)
        {
            var candidate = new DedupMatch(
                sourcePath, format, bitrate, null,
                DedupQuality.Matches(format, bitrate, requested));
            if (candidate.QualityMatches)
            {
                var outcome = await _linker.TryLinkAsync(
                    row, db, requested, pauseOnQualityMismatch: false, ct,
                    candidate: candidate);
                if (outcome == TrackLinkOutcome.Linked)
                {
                    await db.SaveChangesAsync(ct);
                    _changes.Bump();
                    return row;
                }
            }
        }

        // No link was made. Leave the row pending and let the normal API
        // worker download a file the target playlist actually owns.
        row.DownloadStatus = "pending";
        row.IsHardLink = false;
        await db.SaveChangesAsync(ct);
        _changes.Bump();
        return row;
    }

    /// <summary>True when a target row already holds a usable file in the
    /// requested quality, so an existing-file import can stop there.</summary>
    private static bool ExistingFileSatisfies(TrackEntity row, DownloadQuality requested)
    {
        if (row.DownloadStatus != "downloaded" || row.ReviewKind != null
            || string.IsNullOrWhiteSpace(row.CurrentPath) || !File.Exists(row.CurrentPath))
        {
            return false;
        }
        var format = row.MediaType;
        if (string.IsNullOrWhiteSpace(format))
            format = Path.GetExtension(row.CurrentPath).TrimStart('.').ToLowerInvariant();
        return DedupQuality.MeetsOrExceeds(format, row.Bitrate, requested);
    }

    /// <summary>
    /// Copies the source-owned columns of a fresh mapping onto the row that
    /// already exists. Local columns (download state, file paths, measured
    /// audio facts, review flags) are left alone. Source fields that can
    /// disappear in a partial fetch only overwrite a stored value when the
    /// source has one.
    /// </summary>
    private static void ApplySourceMetadata(TrackEntity row, TrackEntity source)
    {
        row.ExternalId = source.ExternalId;
        row.ExternalPlatform = source.ExternalPlatform;
        row.Title = source.Title;
        row.Artist = source.Artist;
        row.DurationMs = source.DurationMs;
        row.SourceUrl = source.SourceUrl;
        row.Platform = source.Platform;
        row.Origin ??= TrackOrigins.Source;
        row.Position = source.Position;
        row.IsLiked = source.IsLiked;
        row.PlaylistSnapshotId = null;
        row.Album = source.Album ?? row.Album;
        row.AlbumArtist = source.AlbumArtist ?? row.AlbumArtist;
        row.CoverUrl = source.CoverUrl ?? row.CoverUrl;
        row.Lyrics = source.Lyrics ?? row.Lyrics;
        // A resolved ISRC survives a refresh that does not carry one
        // (embed scrape, YouTube).
        row.Isrc = source.Isrc ?? row.Isrc;
        // The measured media type describes the file on disk, so it wins
        // over the source's value when the row already has one.
        if (string.IsNullOrEmpty(row.MediaType))
            row.MediaType = source.MediaType;
        // MelodyId deliberately stays: a legacy mb-{guid} tag keeps
        // matching the file on disk.
    }

    /// <summary>
    /// Brings an exported manual-import snapshot back: a row whose source
    /// is "spotify:import:" has no live provider, so it is restored as the
    /// snapshot it left as (Platform.Unknown, its own tracks), with the
    /// same update-instead-of-duplicate behavior the file import has.
    /// </summary>
    public async Task RestoreManualSnapshotAsync(
        PlaylistEntity exported, CancellationToken ct = default)
    {
        var slug = exported.ExternalId
            ?? PlaylistRules.Slugify(exported.Name);
        await SaveSnapshotAsync(
            providerPlatform: Platform.Unknown,
            playlist: new Playlist
            {
                Id = slug,
                Name = exported.Name,
                Owner = exported.Owner,
                Tracks = (exported.Tracks is { Count: > 0 } rows ? rows : [])
                    .Select(t => new Track
                    {
                        Title = t.Title,
                        Artist = t.Artist,
                        Album = t.Album,
                        AlbumArtist = t.AlbumArtist,
                        Duration = t.DurationMs is > 0
                            ? TimeSpan.FromMilliseconds(t.DurationMs.Value)
                            : null,
                    })
                    .ToList(),
            },
            sourceUrl: exported.SourceUrl,
            targetDirectory: exported.TargetDirectory,
            ct: ct);
    }

    /// <summary>
    /// Re-fetch an already persisted playlist from its source.</summary>
    public Task<PlaylistEntity> RefreshAsync(string playlistId, CancellationToken ct = default)
    {
        return RefreshInternal(playlistId, null, ct);
    }

    public Task<PlaylistEntity> RefreshAsync(string playlistId, string targetDirectory, CancellationToken ct = default)
    {
        return RefreshInternal(playlistId, targetDirectory, ct);
    }

    private async Task<PlaylistEntity> RefreshInternal(string playlistId, string? targetDirectory, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var existing = await db.Playlists.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == playlistId, ct)
            ?? throw new InvalidOperationException($"Playlist '{playlistId}' not found");

        if (existing.IsManualImport)
            throw new InvalidOperationException(
                $"'{existing.Name}' was imported from a file. Re-import the file to update it.");

        try
        {
            var refreshed = await AddOrRefreshAsync(existing.SourceUrl, targetDirectory, ct);
            return refreshed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Refreshing playlist {Id} failed", playlistId);
            await using var db2 = await _dbFactory.CreateDbContextAsync(ct);
            var mark = await db2.Playlists.FindAsync(new object[] { playlistId }, ct);
            if (mark is not null)
            {
                mark.LastSyncStatus = SyncStatus.Failed;
                mark.LastSyncAt = DateTime.UtcNow;
                await db2.SaveChangesAsync(ct);
            }
            throw;
        }
    }

    /// <summary>The account a liked-songs source belongs to, or null.</summary>
    private IAccountSourceProvider? ResolveLikedAccount(string sourceUrl)    {
        var source = sourceUrl.Trim();
        if (source.Equals(SpotifyAccountProvider.LikedSourceUrl, StringComparison.OrdinalIgnoreCase))
            return _accountProviders.FirstOrDefault(a => string.Equals(
                a.Name, SpotifyAccountProvider.ProviderName, StringComparison.OrdinalIgnoreCase));
        // A free-account liked list uses the unofficial web session. Without
        // this branch a refresh fell through to the public scraper, which
        // cannot parse the marker.
        if (source.Equals(SpotifyUnofficialAccountProvider.LikedSourceUrl, StringComparison.OrdinalIgnoreCase))
            return _accountProviders.FirstOrDefault(a => string.Equals(
                a.Name, SpotifyUnofficialAccountProvider.ProviderName, StringComparison.OrdinalIgnoreCase));
        if (source.Equals(AppleMusicAccountProvider.LikedSourceUrl, StringComparison.OrdinalIgnoreCase))
            return _accountProviders.FirstOrDefault(a => string.Equals(
                a.Name, AppleMusicAccountProvider.ProviderName, StringComparison.OrdinalIgnoreCase));
        // "LL" is the raw likes list id older rows stored as the source.
        if (source.Equals(YouTubeAccountProvider.LikedSourceUrl, StringComparison.OrdinalIgnoreCase)
            || source.Equals("LL", StringComparison.OrdinalIgnoreCase))
        {
            return _accountProviders.FirstOrDefault(a => string.Equals(
                a.Name, YouTubeAccountProvider.ProviderName, StringComparison.OrdinalIgnoreCase));
        }
        return null;
    }

    private ISourceProvider? ResolveProvider(string sourceUrl)
    {
        // Prefer an explicit URL match; fall back to the only provider that
        // can parse the identifier.
        return _providers.FirstOrDefault(p => p.CanHandle(sourceUrl));
    }
}
