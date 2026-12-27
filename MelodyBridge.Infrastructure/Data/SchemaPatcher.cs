using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Infrastructure.Data;

/// <summary>
/// Lightweight schema migration for the SQLite database. EnsureCreated
/// builds a fresh schema but never upgrades an existing one, so releases
/// that add columns need this. Each step checks SQLite's table_info and
/// only alters when the column is missing, making it idempotent and cheap
/// to call on every boot.
/// </summary>
public static class SchemaPatcher
{
    /// <summary>
    /// Every column ever added after first release, in order.
    /// (table, column, column definition)
    /// </summary>
    private static readonly (string Table, string Column, string Definition)[] Columns =
    {
        ("Tracks", "SampleRateHz", "INTEGER NULL"),
        ("Tracks", "FileSizeBytes", "INTEGER NULL"),
        ("Tracks", "PlaylistEntityId", "TEXT NULL"),
        ("Tracks", "IsHardLink", "INTEGER NOT NULL DEFAULT 0"),
        ("SyncJobRuns", "WarningDetails", "TEXT NULL"),
        ("Playlists", "ScheduleCron", "TEXT NULL"),
        // Secondary archive target: one download, two library files.
        ("Tracks", "ArchivePath", "TEXT NULL"),
        // The size of the archive copy, so the Library page does not stat
        // every archive file on every visit.
        ("Tracks", "ArchiveSizeBytes", "INTEGER NULL"),
        ("Playlists", "ArchiveDirectory", "TEXT NULL"),
        ("Playlists", "ArchiveFormat", "TEXT NULL"),
        // Partial-sync honesty: the reason a sync was not a clean Completed.
        ("Playlists", "SyncWarning", "TEXT NULL"),
        // ISRC for exact matching on catalogs that index it.
        ("Tracks", "Isrc", "TEXT NULL"),
        // One-shot "Download new" decision from a dedup review.
        ("Tracks", "SkipDedup", "INTEGER NOT NULL DEFAULT 0"),
        // Download metadata that makes the file usable in a media server:
        // the release credit, the cover to embed and the resolved lyrics.
        ("Tracks", "AlbumArtist", "TEXT NULL"),
        ("Tracks", "CoverUrl", "TEXT NULL"),
        ("Tracks", "Lyrics", "TEXT NULL"),
        // Opt-in: download new tracks right after an auto-sync refresh.
        ("Playlists", "AutoDownloadEnabled", "INTEGER NOT NULL DEFAULT 0"),
        // Quality strictness per playlist: strict delivers the requested
        // quality or nothing; non-strict steps down the declared ladder,
        // optionally changing the container.
        ("Playlists", "StrictQuality", "INTEGER NOT NULL DEFAULT 1"),
        ("Playlists", "AllowContainerChange", "INTEGER NOT NULL DEFAULT 1"),
        // Last-run resolved counts so the job card can flag a "Completed"
        // run that actually resolved nothing.
        ("SyncJobs", "LastRunResolvedTracks", "INTEGER NOT NULL DEFAULT 0"),
        ("SyncJobs", "LastRunTotalTracks", "INTEGER NOT NULL DEFAULT 0"),
        // Flagged quality reviews: a file that failed the post-download
        // length or spectrum check stays in the library and waits for the
        // user's Keep or Retry. SourcePluginId remembers who delivered it;
        // AvoidPluginId is the one-shot "not from here" hint of Retry.
        ("Tracks", "SourcePluginId", "TEXT NULL"),
        ("Tracks", "ReviewKind", "TEXT NULL"),
        ("Tracks", "ReviewText", "TEXT NULL"),
        ("Tracks", "AvoidPluginId", "TEXT NULL"),
        // Per-playlist archive switch: off skips the copy even when the
        // app-wide archive path is set.
        ("Playlists", "ArchiveEnabled", "INTEGER NOT NULL DEFAULT 1"),
        // The archive destinations selected on the playlist page. Null is
        // the legacy "all enabled destinations" behaviour.
        ("Playlists", "ArchiveProfileIds", "TEXT NULL"),
        // Sync jobs select a media server profile instead of carrying
        // raw credentials; legacy inline values still work.
        ("SyncJobs", "MediaServerProfileId", "TEXT NULL"),
        // First-run anchor: a new scheduled job waits for its next fire.
        // Rows from before this column keep their old semantics (no anchor
        // at all means due immediately on the next poll).
        ("SyncJobs", "CreatedAt", "TEXT NULL"),
        // Multi-target jobs: the list of M3U paths and media server
        // profiles as JSON. Null rows keep the legacy single target.
        ("SyncJobs", "TargetsJson", "TEXT NULL"),
        // Optional reusable M3U/rule profile per job.
        ("SyncJobs", "RuleProfileId", "TEXT NULL"),
        // A rule profile became a publish profile: one destination per
        // profile, optionally reading from an archive copy.
        ("SyncRuleProfiles", "Kind", "TEXT NOT NULL DEFAULT 'M3uFile'"),
        ("SyncRuleProfiles", "MediaServerProfileId", "TEXT NULL"),
        ("SyncRuleProfiles", "PlaylistNamePattern", "TEXT NOT NULL DEFAULT '{{job}}'"),
        ("SyncRuleProfiles", "SourceArchiveProfileId", "TEXT NULL"),
        // M3U entries relative to the output file instead of absolute paths.
        ("SyncJobs", "M3uRelativePaths", "INTEGER NOT NULL DEFAULT 0"),
        // Windows-style M3U text for players that need it.
        ("SyncJobs", "M3uCrlf", "INTEGER NOT NULL DEFAULT 0"),
        ("SyncJobs", "M3uBackslashes", "INTEGER NOT NULL DEFAULT 0"),
        ("SyncJobs", "M3uBom", "INTEGER NOT NULL DEFAULT 0"),
        // Auto-sync attempt stamp: a failed refresh waits for the next
        // interval instead of retrying on every scheduler poll.
        ("Playlists", "LastAttemptAt", "TEXT NULL"),
        // A spectrum review the user settled with Keep: recompute must not
        // reopen it for the same file.
        ("Tracks", "SpectrumAccepted", "INTEGER NOT NULL DEFAULT 0"),
        // Pinned playlists stay at the top of every sort order.
        ("Playlists", "IsPinned", "INTEGER NOT NULL DEFAULT 0"),
        // Optional Jellyfin library layout for an archive profile:
        // artist/album folders and a hardlink when the format is auto.
        ("ArchiveProfiles", "Layout", "TEXT NOT NULL DEFAULT 'playlist'"),
        ("ArchiveProfiles", "HardLink", "INTEGER NOT NULL DEFAULT 0"),
        // The managed Jellyfin library is an archive profile owned by a
        // media-server connection and is always included.
        ("ArchiveProfiles", "ManagedBy", "TEXT NULL"),
        ("ArchiveProfiles", "AlwaysInclude", "INTEGER NOT NULL DEFAULT 0"),
        // Managed Jellyfin libraries can mirror an existing archive copy
        // instead of the primary file.
        ("ArchiveProfiles", "SourceProfileId", "TEXT NULL"),
        // Remember whether a copy shares the primary's inode, so the managed
        // Jellyfin row can say "no extra space" honestly.
        ("TrackArchiveCopies", "IsHardLink", "INTEGER NOT NULL DEFAULT 0"),
        // Which archive source a managed copy mirrors, so a source change
        // with the same extension still rebuilds.
        ("TrackArchiveCopies", "SourceProfileId", "TEXT NULL"),
        // API job priority: manual requests preempt background prefetches.
        ("ApiJobs", "Priority", "TEXT NOT NULL DEFAULT 'normal'"),
        // Built-in Downloads playlist and its cleanup policy.
        ("Playlists", "IsSystemDownloads", "INTEGER NOT NULL DEFAULT 0"),
        // Built-in Liked Songs playlist.
        ("Playlists", "IsSystemLiked", "INTEGER NOT NULL DEFAULT 0"),
        // A failed source sync must wait for its next interval, not retry
        // on every scheduler poll.
        ("PlaylistSources", "LastAttemptAt", "TEXT NULL"),
        ("Playlists", "DownloadsRetentionDays", "INTEGER NULL"),
        ("Playlists", "DownloadsMaxSizeBytes", "INTEGER NULL"),
        ("Playlists", "DownloadsManagedConnectionId", "TEXT NULL"),
        // Two-way sync opt-in. Old databases start with the poller off;
        // a new playlist gets the model default when it is created.
        ("Playlists", "TwoWaySyncEnabled", "INTEGER NOT NULL DEFAULT 0"),
        // Cached playlist covers and the custom override state.
        ("Playlists", "CoverImagePath", "TEXT NULL"),
        ("Playlists", "CoverIsCustom", "INTEGER NOT NULL DEFAULT 0"),
        ("Playlists", "CoverUpdatedAt", "TEXT NULL"),
        // Pinned rows, their origin and the one-shot upgrade marker.
        ("Tracks", "RecordingMbid", "TEXT NULL"),
        ("Tracks", "Origin", "TEXT NULL"),
        ("Tracks", "PinnedLocal", "INTEGER NOT NULL DEFAULT 0"),
        ("Tracks", "AutoUpgradeAttempted", "INTEGER NOT NULL DEFAULT 0"),
        ("Tracks", "AddedAt", "TEXT NULL"),
        ("ApiJobs", "RecordingKey", "TEXT NULL"),
        ("ApiJobs", "Plugin", "TEXT NULL"),
        ("Playlists", "UsePlaylistSubfolder", "INTEGER NOT NULL DEFAULT 1"),
        ("Playlists", "PublishToMediaServer", "INTEGER NOT NULL DEFAULT 1"),
        ("Playlists", "AllowCrossDiskPublishCopy", "INTEGER NOT NULL DEFAULT 0"),
        ("Playlists", "CachedSourceCoverUrl", "TEXT NULL"),
        ("PlaylistCoverUploads", "RemotePlaylistKey", "TEXT NOT NULL DEFAULT ''"),
        ("SpotifyWriteBackTargets", "AutoPushEnabled", "INTEGER NOT NULL DEFAULT 1"),
        ("SpotifyWriteBackTargets", "PushIntervalMinutes", "INTEGER NOT NULL DEFAULT 1440"),
        ("SpotifyWriteBackTargets", "LastAttemptAt", "TEXT NULL"),
        ("SpotifyWriteBackTargets", "LastLocalFingerprint", "TEXT NULL"),
        ("SpotifyTrackMatches", "IsNotFound", "INTEGER NOT NULL DEFAULT 0"),
        ("Playlists", "JellyfinSourceArchiveProfileId", "TEXT NULL"),
        ("Playlists", "PreferredDownloaderId", "TEXT NULL"),
    };

    public static async Task PatchAsync(MelodyBridgeDbContext db, CancellationToken ct = default)
    {
        // Profiles arrived after the first release; EnsureCreated does not
        // add a table to an existing database.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS SyncRuleProfiles (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL DEFAULT '',
                Kind TEXT NOT NULL DEFAULT 'M3uFile',
                MediaServerProfileId TEXT NULL,
                PlaylistNamePattern TEXT NOT NULL DEFAULT '{{job}}',
                SourceArchiveProfileId TEXT NULL,
                M3uOutputFolder TEXT NOT NULL DEFAULT '/app/playlists',
                M3uFileNamePattern TEXT NOT NULL DEFAULT '{{job}}.m3u8',
                M3uRelativePaths INTEGER NOT NULL DEFAULT 0,
                M3uCrlf INTEGER NOT NULL DEFAULT 1,
                M3uBackslashes INTEGER NOT NULL DEFAULT 0,
                M3uBom INTEGER NOT NULL DEFAULT 1,
                PathRemapRules TEXT NOT NULL DEFAULT '{{}}',
                ExtensionRemapRules TEXT NOT NULL DEFAULT '{{}}',
                CreatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            """, ct);

        // Extra archive destinations arrived after the first release: the
        // original single archive stays in Tracks.ArchivePath, and every
        // named profile gets one copy row per track.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS ArchiveProfiles (
                Id TEXT NOT NULL PRIMARY KEY,
                Name TEXT NOT NULL DEFAULT '',
                RootPath TEXT NOT NULL DEFAULT '',
                Format TEXT NOT NULL DEFAULT 'auto',
                Layout TEXT NOT NULL DEFAULT 'playlist',
                HardLink INTEGER NOT NULL DEFAULT 0,
                ManagedBy TEXT NULL,
                AlwaysInclude INTEGER NOT NULL DEFAULT 0,
                SourceProfileId TEXT NULL,
                Enabled INTEGER NOT NULL DEFAULT 1,
                Priority INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            CREATE TABLE IF NOT EXISTS TrackArchiveCopies (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                TrackId INTEGER NOT NULL,
                ProfileId TEXT NOT NULL,
                Path TEXT NULL,
                IsHardLink INTEGER NOT NULL DEFAULT 0,
                SourceProfileId TEXT NULL,
                SizeBytes INTEGER NOT NULL DEFAULT 0,
                Warning TEXT NULL,
                UpdatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_TrackArchiveCopies_TrackId_ProfileId
                ON TrackArchiveCopies (TrackId, ProfileId);
            CREATE INDEX IF NOT EXISTS IX_TrackArchiveCopies_Path
                ON TrackArchiveCopies (Path);
            CREATE INDEX IF NOT EXISTS IX_ArchiveProfiles_Priority
                ON ArchiveProfiles (Priority);
            CREATE TABLE IF NOT EXISTS ApiJobs (
                Id TEXT NOT NULL PRIMARY KEY,
                Status TEXT NOT NULL DEFAULT 'queued',
                AlreadyExists INTEGER NOT NULL DEFAULT 0,
                Path TEXT NULL,
                MelodyId TEXT NULL,
                Format TEXT NULL,
                Bitrate INTEGER NULL,
                Plugin TEXT NULL,
                Error TEXT NULL,
                TargetPlaylistId TEXT NULL,
                Artist TEXT NULL,
                Title TEXT NULL,
                Isrc TEXT NULL,
                RecordingMbid TEXT NULL,
                RecordingKey TEXT NULL,
                DurationSeconds INTEGER NULL,
                Priority TEXT NOT NULL DEFAULT 'normal',
                RequestJson TEXT NULL,
                CreatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00',
                UpdatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00',
                CompletedAt TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_ApiJobs_CreatedAt ON ApiJobs (CreatedAt);
            CREATE INDEX IF NOT EXISTS IX_ApiJobs_Status ON ApiJobs (Status);
            CREATE TABLE IF NOT EXISTS SyncTombstones (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                PlaylistEntityId TEXT NOT NULL DEFAULT '',
                RecordingKey TEXT NOT NULL DEFAULT '',
                ServerItemId TEXT NULL,
                CreatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_SyncTombstones_Playlist_Recording
                ON SyncTombstones (PlaylistEntityId, RecordingKey);
            CREATE TABLE IF NOT EXISTS PlaylistSources (
                Id TEXT NOT NULL PRIMARY KEY,
                PlaylistEntityId TEXT NOT NULL DEFAULT '',
                Provider TEXT NOT NULL DEFAULT '',
                AccountId TEXT NULL,
                SourceUrl TEXT NOT NULL DEFAULT '',
                DisplayName TEXT NOT NULL DEFAULT '',
                SyncMode TEXT NOT NULL DEFAULT 'Additive',
                AutoSyncEnabled INTEGER NOT NULL DEFAULT 0,
                LastSyncedAt TEXT NULL,
                LastAttemptAt TEXT NULL,
                LastError TEXT NULL,
                CreatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_PlaylistSources_Identity
                ON PlaylistSources (PlaylistEntityId, Provider, SourceUrl);
            CREATE INDEX IF NOT EXISTS IX_PlaylistSources_Playlist
                ON PlaylistSources (PlaylistEntityId);
            CREATE TABLE IF NOT EXISTS PlaylistTrackSources (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                TrackId INTEGER NOT NULL,
                PlaylistSourceId TEXT NOT NULL DEFAULT '',
                ExternalId TEXT NULL,
                AddedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_PlaylistTrackSources_Track_Source
                ON PlaylistTrackSources (TrackId, PlaylistSourceId);
            CREATE INDEX IF NOT EXISTS IX_PlaylistTrackSources_Source
                ON PlaylistTrackSources (PlaylistSourceId);
            CREATE TABLE IF NOT EXISTS PlaylistCoverUploads (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                PlaylistId TEXT NOT NULL,
                TargetId TEXT NOT NULL,
                RemotePlaylistKey TEXT NOT NULL DEFAULT '',
                TargetName TEXT NOT NULL DEFAULT '',
                Status TEXT NOT NULL DEFAULT 'not_published',
                HttpStatus INTEGER NULL,
                CoverVersion TEXT NULL,
                UpdatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_PlaylistCoverUploads_Playlist_Target
                ON PlaylistCoverUploads (PlaylistId, TargetId, RemotePlaylistKey);
            CREATE TABLE IF NOT EXISTS LikedPlaylistConnections (
                Id TEXT NOT NULL PRIMARY KEY,
                PlaylistEntityId TEXT NOT NULL DEFAULT '',
                MediaServerProfileId TEXT NOT NULL DEFAULT '',
                PushFavorites INTEGER NOT NULL DEFAULT 0,
                TwoWaySyncEnabled INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_LikedPlaylistConnections_Profile
                ON LikedPlaylistConnections (PlaylistEntityId, MediaServerProfileId);
            CREATE TABLE IF NOT EXISTS TaskRuns (
                Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                TaskKey TEXT NOT NULL DEFAULT '',
                StartedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00',
                FinishedAt TEXT NULL,
                DurationMs INTEGER NULL,
                Outcome TEXT NOT NULL DEFAULT 'succeeded',
                Summary TEXT NULL,
                Trigger TEXT NOT NULL DEFAULT 'manual'
            );
            CREATE INDEX IF NOT EXISTS IX_TaskRuns_TaskKey_StartedAt
                ON TaskRuns (TaskKey, StartedAt);
            CREATE TABLE IF NOT EXISTS SpotifyWriteBackTargets (
                Id TEXT NOT NULL PRIMARY KEY,
                PlaylistEntityId TEXT NOT NULL DEFAULT '',
                Enabled INTEGER NOT NULL DEFAULT 0,
                TargetMode TEXT NOT NULL DEFAULT 'CreatePrivate',
                SpotifyPlaylistId TEXT NULL,
                SpotifyPlaylistName TEXT NULL,
                PushMode TEXT NOT NULL DEFAULT 'Additive',
                AllowLargeRemovals INTEGER NOT NULL DEFAULT 0,
                AutoPushEnabled INTEGER NOT NULL DEFAULT 1,
                PushIntervalMinutes INTEGER NOT NULL DEFAULT 1440,
                LastLocalFingerprint TEXT NULL,
                LastPushedAt TEXT NULL,
                LastAttemptAt TEXT NULL,
                LastStatus TEXT NULL,
                LastSummary TEXT NULL,
                LastError TEXT NULL,
                LastAddedCount INTEGER NOT NULL DEFAULT 0,
                LastRemovedCount INTEGER NOT NULL DEFAULT 0,
                LastUnresolvedCount INTEGER NOT NULL DEFAULT 0,
                CreatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00',
                UpdatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_SpotifyWriteBackTargets_Playlist
                ON SpotifyWriteBackTargets (PlaylistEntityId);
            CREATE TABLE IF NOT EXISTS SpotifyTrackMatches (
                MelodyId TEXT NOT NULL PRIMARY KEY,
                SpotifyTrackId TEXT NOT NULL DEFAULT '',
                IsNotFound INTEGER NOT NULL DEFAULT 0,
                UpdatedAt TEXT NOT NULL DEFAULT '0001-01-01 00:00:00'
            );
            """, ct);

        foreach (var (table, column, definition) in Columns)
        {
            var existing = await GetColumnsAsync(db, table, ct);
            if (existing.Contains(column, StringComparer.OrdinalIgnoreCase))
                continue;
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE " + table + " ADD COLUMN " + column + " " + definition, ct);
        }

        // The open-job key is added after the columns loop above, so the
        // index can safely be created on upgraded databases too.
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE ApiJobs
               SET Status = 'failed',
                   Error = 'duplicate open job after upgrade'
             WHERE RecordingKey IS NOT NULL
               AND Status IN ('queued', 'downloading')
               AND Id NOT IN (
                   SELECT MIN(Id) FROM ApiJobs
                    WHERE RecordingKey IS NOT NULL
                      AND Status IN ('queued', 'downloading')
                    GROUP BY TargetPlaylistId, RecordingKey
               );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_ApiJobs_OpenRecording
                ON ApiJobs (TargetPlaylistId, RecordingKey)
                WHERE Status IN ('queued', 'downloading');
            """, ct);

        // One-time backfill: playlists used to store auto-sync as a boolean
        // plus a minutes column; schedules are one cron string now. A row
        // that already carries a schedule is left alone.
        var legacy = await db.Playlists
            .Where(p => p.ScheduleCron == null && p.AutoSyncEnabled)
            .ToListAsync(ct);
        if (legacy.Count > 0)
        {
            foreach (var playlist in legacy)
                playlist.ScheduleCron = $"*/{playlist.AutoSyncIntervalMinutes ?? 60} * * * *";
            await db.SaveChangesAsync(ct);
        }

        // One-time backfill: file imports (Exportify CSV, Spotify privacy
        // export) used to be stored as Spotify playlists with a
        // spotify:import: URL. They are manual snapshots with no live
        // source: the platform moves to Unknown so the UI labels them
        // Imported and stops offering refresh and auto-sync.
        var imports = await db.Playlists
            .Where(p => p.SourceUrl.StartsWith("spotify:import:")
                        && p.SourcePlatform == Platform.Spotify)
            .ToListAsync(ct);
        if (imports.Count > 0)
        {
            foreach (var playlist in imports)
                playlist.SourcePlatform = Platform.Unknown;
            await db.SaveChangesAsync(ct);
        }

        // One-time backfill: rows that carry an external id but no MelodyId
        // (rare; mostly restored or hand-edited databases) get the same
        // deterministic id a fresh snapshot would produce. Rows that already
        // have an id keep it - their files carry that tag on disk.
        var untagged = await db.Tracks
            .Where(t => t.MelodyId == null && t.ExternalId != null)
            .ToListAsync(ct);
        if (untagged.Count > 0)
        {
            foreach (var track in untagged)
            {
                if (track.ExternalId is not { } externalId) continue;
                track.MelodyId = MelodyIds.For(track.ExternalPlatform, externalId);
            }
            await db.SaveChangesAsync(ct);
        }

        // One-time rebuild: the MelodyId index used to be unique, which
        // broke the moment one track appeared in two playlists (dedup
        // joins rows across playlists on this id). SQLite cannot drop
        // the uniqueness of an existing index, so the old index goes and
        // a plain one takes its place.
        await DropIndexIfUniqueAsync(db, "IX_Tracks_MelodyId", ct);

        // The per-playlist counters read four columns of every track row.
        // An index that holds exactly those turns the group-by into a
        // walk over the index, which is a lot cheaper than over the
        // table once a library holds tens of thousands of tracks.
        await CreateIndexIfMissingAsync(
            db,
            "IX_Tracks_PlaylistEntityId_DownloadStatus_FileSizeBytes_ReviewKind",
            "CREATE INDEX IX_Tracks_PlaylistEntityId_DownloadStatus_FileSizeBytes_ReviewKind "
                + "ON Tracks (PlaylistEntityId, DownloadStatus, FileSizeBytes, ReviewKind)",
            ct);

        // Ownership checks (dedup link, replaced file, delete) ask by path
        // on every download, so a full track-table scan per check is the
        // cost this removes.
        await CreateIndexIfMissingAsync(
            db, "IX_Tracks_CurrentPath",
            "CREATE INDEX IX_Tracks_CurrentPath ON Tracks (CurrentPath)", ct);
        await CreateIndexIfMissingAsync(
            db, "IX_Tracks_ArchivePath",
            "CREATE INDEX IX_Tracks_ArchivePath ON Tracks (ArchivePath)", ct);

        // The dashboard reads the newest runs every refresh and a job's log
        // filters by job; the table only grows over an install's life.
        await CreateIndexIfMissingAsync(
            db, "IX_SyncJobRuns_Timestamp",
            "CREATE INDEX IX_SyncJobRuns_Timestamp ON SyncJobRuns (Timestamp)", ct);
        await CreateIndexIfMissingAsync(
            db, "IX_SyncJobRuns_SyncJobId_Timestamp",
            "CREATE INDEX IX_SyncJobRuns_SyncJobId_Timestamp "
                + "ON SyncJobRuns (SyncJobId, Timestamp)", ct);

        await RebuildCoverUploadIndexIfNeededAsync(db, ct);
        await MigrateStorageModelV2Async(db, ct);
    }

    private static async Task RebuildCoverUploadIndexIfNeededAsync(
        MelodyBridgeDbContext db, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct);

        string? createSql;
        await using (var check = connection.CreateCommand())
        {
            check.CommandText = "SELECT sql FROM sqlite_master WHERE type='index' AND name='IX_PlaylistCoverUploads_Playlist_Target'";
            createSql = await check.ExecuteScalarAsync(ct) as string;
        }

        if (createSql is null)
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE UNIQUE INDEX IF NOT EXISTS IX_PlaylistCoverUploads_Playlist_Target "
                + "ON PlaylistCoverUploads (PlaylistId, TargetId, RemotePlaylistKey)", ct);
            return;
        }
        if (createSql.Contains("RemotePlaylistKey", StringComparison.OrdinalIgnoreCase))
            return;

        await db.Database.ExecuteSqlRawAsync("DROP INDEX IX_PlaylistCoverUploads_Playlist_Target", ct);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE UNIQUE INDEX IX_PlaylistCoverUploads_Playlist_Target "
            + "ON PlaylistCoverUploads (PlaylistId, TargetId, RemotePlaylistKey)", ct);
    }

    private static async Task MigrateStorageModelV2Async(
        MelodyBridgeDbContext db, CancellationToken ct)
    {
        var migrated = await db.DownloaderSettings.AsNoTracking()
            .AnyAsync(s => s.Key == "schema_migrated_storage_v2" && s.Value == "1", ct);
        if (migrated) return;

        var musicPath = await db.DownloaderSettings.AsNoTracking()
            .Where(s => s.Key == "music_path")
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(musicPath)) musicPath = "/music";

        var foldersRaw = await db.DownloaderSettings.AsNoTracking()
            .Where(s => s.Key == "playlist_folders")
            .Select(s => s.Value)
            .FirstOrDefaultAsync(ct);
        var playlistFolders = foldersRaw is null || foldersRaw is "true" or "1";

        var playlists = await db.Playlists.ToListAsync(ct);
        foreach (var playlist in playlists)
        {
            if (playlist.IsSystemDownloads)
            {
                playlist.UsePlaylistSubfolder = false;
                playlist.PublishToMediaServer = !string.IsNullOrWhiteSpace(playlist.DownloadsManagedConnectionId);
                continue;
            }

            playlist.PublishToMediaServer = true;
            var raw = playlist.TargetDirectory;
            if (PlaylistRules.HasPlaylistToken(raw))
            {
                playlist.UsePlaylistSubfolder = true;
                var trimmed = raw!.Trim();
                var suffix = trimmed.EndsWith("/{playlist}", StringComparison.OrdinalIgnoreCase)
                    ? "/{playlist}"
                    : trimmed.EndsWith("\\{playlist}", StringComparison.OrdinalIgnoreCase)
                        ? "\\{playlist}"
                        : trimmed.EndsWith("/{playlist name}", StringComparison.OrdinalIgnoreCase)
                            ? "/{playlist name}"
                            : trimmed.EndsWith("\\{playlist name}", StringComparison.OrdinalIgnoreCase)
                                ? "\\{playlist name}"
                                : null;
                if (suffix is not null)
                {
                    var baseRoot = PlaylistRules.TrimTrailingSeparators(
                        trimmed[..^suffix.Length]);
                    playlist.TargetDirectory = baseRoot.Length == 0 ? musicPath : baseRoot;
                }
            }
            else if (PlaylistRules.HasExplicitFolderMarker(raw))
            {
                playlist.UsePlaylistSubfolder = false;
                playlist.TargetDirectory = PlaylistRules.TrimTrailingSeparators(raw!);
            }
            else if (string.IsNullOrWhiteSpace(raw) || PlaylistRules.PathEquals(raw, musicPath))
            {
                playlist.UsePlaylistSubfolder = playlistFolders;
                playlist.TargetDirectory = PlaylistRules.TrimTrailingSeparators(musicPath);
            }
            else
            {
                playlist.UsePlaylistSubfolder = false;
                playlist.TargetDirectory = PlaylistRules.TrimTrailingSeparators(raw!);
            }
        }

        db.DownloaderSettings.Add(new DownloaderSettingEntity
        {
            Key = "schema_migrated_storage_v2",
            Value = "1",
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Creates an index when the database does not have it yet. Idempotent:
    /// a fresh install gets the index from the model, an older one gets it
    /// here the first time it starts.
    /// </summary>
    private static async Task CreateIndexIfMissingAsync(
        MelodyBridgeDbContext db, string indexName, string createSql, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct);

        await using (var check = connection.CreateCommand())
        {
            check.CommandText = $"SELECT sql FROM sqlite_master WHERE type='index' AND name='{indexName}'";
            if (await check.ExecuteScalarAsync(ct) is not null) return;
        }

        await db.Database.ExecuteSqlRawAsync(createSql, ct);
    }

    /// <summary>
    /// Rebuilds the MelodyId index as non-unique when the existing one
    /// still carries the UNIQUE constraint. Idempotent: a database that
    /// never had the unique form (fresh installs) skips the rebuild.
    /// </summary>
    private static async Task DropIndexIfUniqueAsync(
        MelodyBridgeDbContext db, string indexName, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct);

        string? createSql = null;
        await using (var check = connection.CreateCommand())
        {
            check.CommandText = $"SELECT sql FROM sqlite_master WHERE type='index' AND name='{indexName}'";
            createSql = await check.ExecuteScalarAsync(ct) as string;
        }

        if (createSql is null || !createSql.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            return;

        await db.Database.ExecuteSqlRawAsync("DROP INDEX " + indexName, ct);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IX_Tracks_MelodyId ON Tracks (MelodyId)", ct);
    }

    private static async Task<HashSet<string>> GetColumnsAsync(
        MelodyBridgeDbContext db, string table, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync(ct);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            columns.Add(reader.GetString(1));
        return columns;
    }
}
