using Microsoft.EntityFrameworkCore;
using MelodyBridge.Core;

namespace MelodyBridge.Infrastructure.Data;

public class MelodyBridgeDbContext : DbContext
{
    public MelodyBridgeDbContext(DbContextOptions<MelodyBridgeDbContext> options) : base(options)
    {
    }

    public DbSet<TrackEntity> Tracks { get; set; }
    public DbSet<PlaylistEntity> Playlists { get; set; }
    public DbSet<ProviderStateRow> ProviderStates { get; set; }
    public DbSet<SourceEntity> Sources { get; set; }
    public DbSet<SyncJobEntity> SyncJobs { get; set; }
    public DbSet<SyncRuleProfileEntity> SyncRuleProfiles { get; set; }
    public DbSet<SyncJobRunEntity> SyncJobRuns { get; set; }
    public DbSet<ScanLocationEntity> ScanLocations { get; set; }
    public DbSet<DownloaderSettingEntity> DownloaderSettings { get; set; }
    public DbSet<ArchiveProfileEntity> ArchiveProfiles { get; set; }
    public DbSet<TrackArchiveCopyEntity> TrackArchiveCopies { get; set; }
    public DbSet<ApiJobEntity> ApiJobs { get; set; }
    public DbSet<SyncTombstoneEntity> SyncTombstones { get; set; }
    public DbSet<PlaylistSourceEntity> PlaylistSources { get; set; }
    public DbSet<PlaylistTrackSourceEntity> PlaylistTrackSources { get; set; }
    public DbSet<PlaylistCoverUploadEntity> PlaylistCoverUploads { get; set; }
    public DbSet<LikedPlaylistConnectionEntity> LikedPlaylistConnections { get; set; }
    public DbSet<TaskRunEntity> TaskRuns { get; set; }
    public DbSet<SpotifyWriteBackTargetEntity> SpotifyWriteBackTargets { get; set; }
    public DbSet<SpotifyTrackMatchEntity> SpotifyTrackMatches { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TrackEntity>(e =>
        {
            e.HasKey(t => t.Id);
            // Not unique: the same source track can live in several
            // playlists (each row carries its own download state), and
            // the dedup logic joins rows across playlists on this id.
            e.HasIndex(t => t.MelodyId);
            e.HasIndex(t => new { t.ExternalPlatform, t.ExternalId });
            // The playlist cards and the dashboard count tracks per
            // playlist. This index holds exactly the columns those
            // counters read, so the group-by runs over the index instead
            // of over every row of the table.
            e.HasIndex(t => new { t.PlaylistEntityId, t.DownloadStatus, t.FileSizeBytes, t.ReviewKind });
            // Ownership checks on the hot download, dedup and delete paths
            // ask "does another row still point at this file?" by path.
            e.HasIndex(t => t.CurrentPath);
            e.HasIndex(t => t.ArchivePath);
            e.Property(t => t.MelodyId).HasMaxLength(64);
            e.Property(t => t.ExternalId).HasMaxLength(128);
            e.Property(t => t.ExternalPlatform).HasMaxLength(64);
            e.Property(t => t.Title).HasMaxLength(512);
            e.Property(t => t.Artist).HasMaxLength(256);
            e.Property(t => t.MediaType).HasMaxLength(32);
            e.Property(t => t.CurrentPath).HasMaxLength(2048);
            e.Property(t => t.SourceUrl).HasMaxLength(2048);
        });

        modelBuilder.Entity<ArchiveProfileEntity>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Name).HasMaxLength(128);
            e.Property(p => p.RootPath).HasMaxLength(1024);
            e.Property(p => p.Format).HasMaxLength(64);
            e.Property(p => p.ManagedBy).HasMaxLength(64);
            e.Property(p => p.SourceProfileId).HasMaxLength(64);
            e.HasIndex(p => p.Priority);
        });

        modelBuilder.Entity<TrackArchiveCopyEntity>(e =>
        {
            e.HasKey(c => c.Id);
            e.HasIndex(c => new { c.TrackId, c.ProfileId }).IsUnique();
            e.HasIndex(c => c.Path);
            e.Property(c => c.Path).HasMaxLength(2048);
            e.Property(c => c.SourceProfileId).HasMaxLength(64);
            e.Property(c => c.Warning).HasMaxLength(2048);
        });

        modelBuilder.Entity<PlaylistEntity>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Name).HasMaxLength(256);
            e.Property(p => p.SourceUrl).HasMaxLength(2048);
            e.Property(p => p.Description).HasMaxLength(2048);
            e.Property(p => p.CoverImageUrl).HasMaxLength(2048);
        e.Property(p => p.CoverImagePath).HasMaxLength(1024);
            e.Property(p => p.Owner).HasMaxLength(256);
            e.Property(p => p.ExternalId).HasMaxLength(128);
            e.Property(p => p.TargetDirectory).HasMaxLength(1024);
            e.Property(p => p.ArchiveDirectory).HasMaxLength(1024);
            e.Property(p => p.ArchiveFormat).HasMaxLength(32);
        });

        modelBuilder.Entity<ProviderStateRow>(e =>
        {
            e.HasKey(ps => ps.ProviderId);
            e.Property(ps => ps.ProviderId).HasMaxLength(64);
        });

        modelBuilder.Entity<SourceEntity>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).HasMaxLength(64);
            e.Property(s => s.Name).HasMaxLength(256);
            e.Property(s => s.SourceUrl).HasMaxLength(2048);
            e.Property(s => s.TargetDirectory).HasMaxLength(1024);
            e.Property(s => s.Platform).HasMaxLength(64);
        });

        modelBuilder.Entity<SyncJobEntity>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).HasMaxLength(64);
            e.Property(s => s.Name).HasMaxLength(256);
            e.Property(s => s.SearchLocationPaths).HasMaxLength(4096);
            e.Property(s => s.PathRemapRules).HasMaxLength(8192);
            e.Property(s => s.ExtensionRemapRules).HasMaxLength(2048);
            e.Property(s => s.M3uOutputPath).HasMaxLength(1024);
            e.Property(s => s.JellyfinServerUrl).HasMaxLength(1024);
            e.Property(s => s.JellyfinApiKey).HasMaxLength(512);
            e.Property(s => s.JellyfinUserId).HasMaxLength(128);
            e.Property(s => s.MediaServerProfileId).HasMaxLength(64);
            e.Property(s => s.RuleProfileId).HasMaxLength(64);
            e.Property(s => s.CronExpression).HasMaxLength(256);
        });

        modelBuilder.Entity<SyncRuleProfileEntity>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasMaxLength(64);
            e.Property(p => p.Name).HasMaxLength(256);
            e.Property(p => p.Kind).HasMaxLength(32);
            e.Property(p => p.MediaServerProfileId).HasMaxLength(64);
            e.Property(p => p.PlaylistNamePattern).HasMaxLength(256);
            e.Property(p => p.SourceArchiveProfileId).HasMaxLength(64);
            e.Property(p => p.M3uOutputFolder).HasMaxLength(1024);
            e.Property(p => p.M3uFileNamePattern).HasMaxLength(256);
            e.Property(p => p.PathRemapRules).HasMaxLength(8192);
            e.Property(p => p.ExtensionRemapRules).HasMaxLength(2048);
        });

        modelBuilder.Entity<SyncJobRunEntity>(e =>
        {
            e.HasKey(r => r.Id);
            // The dashboard sorts runs by time on every refresh and a job's
            // log filters by job; both tables only grow.
            e.HasIndex(r => r.Timestamp);
            e.HasIndex(r => new { r.SyncJobId, r.Timestamp });
            e.Property(r => r.SyncJobId).HasMaxLength(64);
            e.Property(r => r.Message).HasMaxLength(2048);
        });

        modelBuilder.Entity<ScanLocationEntity>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Path).HasMaxLength(2048);
            e.Property(s => s.ScheduleCron).HasMaxLength(256);
        });

        modelBuilder.Entity<DownloaderSettingEntity>(e =>
        {
            e.HasKey(d => d.Id);
            e.Property(d => d.ProviderId).HasMaxLength(64);
            e.Property(d => d.SettingsJson).HasMaxLength(4096);
        });

        // The external API's request log: a job outlives the HTTP call, so
        // a caller can poll its state after a restart.
        modelBuilder.Entity<ApiJobEntity>(e =>
        {
            e.HasKey(j => j.Id);
            e.Property(j => j.Id).HasMaxLength(64);
            e.Property(j => j.Status).HasMaxLength(32);
            e.Property(j => j.Path).HasMaxLength(2048);
            e.Property(j => j.MelodyId).HasMaxLength(64);
            e.Property(j => j.Format).HasMaxLength(32);
            e.Property(j => j.Error).HasMaxLength(2048);
            e.Property(j => j.Artist).HasMaxLength(512);
            e.Property(j => j.Title).HasMaxLength(512);
            e.Property(j => j.Isrc).HasMaxLength(32);
            e.Property(j => j.RecordingMbid).HasMaxLength(64);
            e.Property(j => j.RecordingKey).HasMaxLength(128);
            e.Property(j => j.TargetPlaylistId).HasMaxLength(64);
            e.Property(j => j.RequestJson).HasMaxLength(4096);
            e.HasIndex(j => j.CreatedAt);
            e.HasIndex(j => j.Status);
            e.HasIndex(j => new { j.TargetPlaylistId, j.RecordingKey })
                .HasDatabaseName("IX_ApiJobs_OpenRecording")
                .IsUnique()
                .HasFilter("Status IN ('queued', 'downloading')");
        });

        // A local unlikes or playlist removal must survive the next pull.
        // One row per playlist and recording key is enough: the server item
        // id is kept for a cheap match when the metadata changes.
        modelBuilder.Entity<SyncTombstoneEntity>(e =>
        {
            e.HasKey(t => t.Id);
            e.HasIndex(t => new { t.PlaylistEntityId, t.RecordingKey }).IsUnique();
            e.Property(t => t.PlaylistEntityId).HasMaxLength(64);
            e.Property(t => t.RecordingKey).HasMaxLength(128);
            e.Property(t => t.ServerItemId).HasMaxLength(128);
        });

        modelBuilder.Entity<PlaylistSourceEntity>(e =>
        {
            e.HasKey(s => s.Id);
            e.HasIndex(s => new { s.PlaylistEntityId, s.Provider, s.SourceUrl }).IsUnique();
            e.Property(s => s.Id).HasMaxLength(64);
            e.Property(s => s.PlaylistEntityId).HasMaxLength(64);
            e.Property(s => s.Provider).HasMaxLength(64);
            e.Property(s => s.AccountId).HasMaxLength(128);
            e.Property(s => s.SourceUrl).HasMaxLength(2048);
            e.Property(s => s.DisplayName).HasMaxLength(256);
            e.Property(s => s.SyncMode).HasMaxLength(32);
            e.Property(s => s.LastError).HasMaxLength(2048);
        });

        modelBuilder.Entity<PlaylistTrackSourceEntity>(e =>
        {
            e.HasKey(s => s.Id);
            e.HasIndex(s => new { s.TrackId, s.PlaylistSourceId }).IsUnique();
            e.HasIndex(s => s.PlaylistSourceId);
            e.Property(s => s.PlaylistSourceId).HasMaxLength(64);
            e.Property(s => s.ExternalId).HasMaxLength(128);
        });

        modelBuilder.Entity<PlaylistCoverUploadEntity>(e =>
        {
            e.HasKey(upload => upload.Id);
            e.HasIndex(upload => new { upload.PlaylistId, upload.TargetId, upload.RemotePlaylistKey }).IsUnique();
            e.Property(upload => upload.PlaylistId).HasMaxLength(64);
            e.Property(upload => upload.TargetId).HasMaxLength(128);
            e.Property(upload => upload.RemotePlaylistKey).HasMaxLength(256);
            e.Property(upload => upload.TargetName).HasMaxLength(256);
            e.Property(upload => upload.Status).HasMaxLength(32);
            e.Property(upload => upload.CoverVersion).HasMaxLength(64);
        });

        modelBuilder.Entity<LikedPlaylistConnectionEntity>(e =>
        {
            e.HasKey(c => c.Id);
            e.HasIndex(c => new { c.PlaylistEntityId, c.MediaServerProfileId }).IsUnique();
            e.Property(c => c.Id).HasMaxLength(64);
            e.Property(c => c.PlaylistEntityId).HasMaxLength(64);
            e.Property(c => c.MediaServerProfileId).HasMaxLength(64);
        });

        modelBuilder.Entity<TaskRunEntity>(e =>
        {
            e.HasKey(r => r.Id);
            e.HasIndex(r => new { r.TaskKey, r.StartedAt });
            e.Property(r => r.TaskKey).HasMaxLength(64);
            e.Property(r => r.Outcome).HasMaxLength(32);
            e.Property(r => r.Summary).HasMaxLength(2048);
            e.Property(r => r.Trigger).HasMaxLength(16);
        });

        modelBuilder.Entity<SpotifyWriteBackTargetEntity>(e =>
        {
            e.HasKey(t => t.Id);
            e.HasIndex(t => t.PlaylistEntityId).IsUnique();
            e.Property(t => t.Id).HasMaxLength(64);
            e.Property(t => t.PlaylistEntityId).HasMaxLength(64);
            e.Property(t => t.TargetMode).HasMaxLength(32);
            e.Property(t => t.SpotifyPlaylistId).HasMaxLength(128);
            e.Property(t => t.SpotifyPlaylistName).HasMaxLength(256);
            e.Property(t => t.PushMode).HasMaxLength(32);
            e.Property(t => t.LastStatus).HasMaxLength(32);
            e.Property(t => t.LastSummary).HasMaxLength(512);
            e.Property(t => t.LastError).HasMaxLength(2048);
        });

        modelBuilder.Entity<SpotifyTrackMatchEntity>(e =>
        {
            e.HasKey(m => m.MelodyId);
            e.Property(m => m.MelodyId).HasMaxLength(64);
            e.Property(m => m.SpotifyTrackId).HasMaxLength(128);
        });
    }
}

public class TrackEntity
{
    public int Id { get; set; }
    /// <summary>Stable internal ID written into file tags (MELODY_ID).</summary>
    public string? MelodyId { get; set; }
    /// <summary>ID of the track on its source platform (e.g. Spotify track ID).</summary>
    public string? ExternalId { get; set; }
    /// <summary>Platform the ExternalId belongs to ("Spotify", "YouTubeMusic", ...).</summary>
    public string? ExternalPlatform { get; set; }
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public string? Album { get; set; }
    /// <summary>Release-level credit, written as the album-artist tag.</summary>
    public string? AlbumArtist { get; set; }
    /// <summary>Cover art URL; fetched and embedded once, after download.</summary>
    public string? CoverUrl { get; set; }
    /// <summary>Plain lyrics, resolved once and embedded as the lyrics tag.</summary>
    public string? Lyrics { get; set; }
    /// <summary>
    /// International Standard Recording Code when known (Spotify account
    /// batch fetch or the Deezer-backed resolver). Plugins that serve
    /// ISRC-indexed catalogs search by it first.
    /// </summary>
    public string? Isrc { get; set; }
    public string? MediaType { get; set; }
    public int? Bitrate { get; set; }
    /// <summary>Real sample rate of the local file in Hz (44100, 48000, ...).</summary>
    public int? SampleRateHz { get; set; }
    /// <summary>Size of the local file on disk in bytes.</summary>
    public long? FileSizeBytes { get; set; }
    public long? DurationMs { get; set; }
    /// <summary>Position of the track inside its playlist snapshot (ordering).</summary>
    public int? Position { get; set; }
    public string? CurrentPath { get; set; }
    /// <summary>
    /// Secondary archive copy of the same track (the transcode or plain
    /// copy the archive target produces). Same row, second library file;
    /// null when the playlist has no archive target or the copy failed.
    /// </summary>
    public string? ArchivePath { get; set; }
    /// <summary>
    /// Size of the archive copy on disk. The app writes that file itself,
    /// so it knows the size without asking the disk on every page view.
    /// </summary>
    public long? ArchiveSizeBytes { get; set; }
    /// <summary>
    /// True when CurrentPath is a hard link to a file another playlist
    /// owns (dedup), not an independently downloaded file. Deleting the
    /// row then only removes one link, never the shared bytes.
    /// </summary>
    public bool IsHardLink { get; set; }
    public string? SourceUrl { get; set; }
    public string? Platform { get; set; }
    /// <summary>Status of the local file for this track (downloaded / pending / failed).</summary>
    public string? DownloadStatus { get; set; }
    public string? DownloadError { get; set; }

    /// <summary>
    /// One-shot user decision: the next download attempt must skip the
    /// dedup check and fetch a fresh file even though another playlist
    /// still owns a copy. Set by "Download new" on a review conflict and
    /// cleared when the attempt starts.
    /// </summary>
    public bool SkipDedup { get; set; }
    /// <summary>
    /// Warning shown next to the track in the UI: low match confidence,
    /// archive problems. Null when everything is fine.
    /// </summary>
    public string? Warning { get; set; }

    /// <summary>
    /// Id of the plugin that produced CurrentPath. Used by "Retry" on a
    /// flagged track to avoid the provider that delivered the flagged
    /// file. Null for hardlinks and rows from before the column existed.
    /// </summary>
    public string? SourcePluginId { get; set; }

    /// <summary>
    /// Pending quality review kinds, joined with "+" (see
    /// <see cref="Core.TrackReview"/>): "length", "spectrum" or both.
    /// Null when nothing waits for a decision. The file stays in the
    /// library while the review is open.
    /// </summary>
    public string? ReviewKind { get; set; }

    /// <summary>Why the quality review was raised, shown in the track row.</summary>
    public string? ReviewText { get; set; }

    /// <summary>
    /// True when the user settled a spectrum review with Keep. A later
    /// recheck (Recompute audio facts) must not reopen the same verdict
    /// for the same file; a fresh download clears it.
    /// </summary>
    public bool SpectrumAccepted { get; set; }

    /// <summary>
    /// One-shot: the next download attempt for this track skips this
    /// plugin. Set by Retry on a flagged track (from SourcePluginId) and
    /// consumed when the attempt starts, so a failed retry never traps
    /// the track away from that provider forever.
    /// </summary>
    public string? AvoidPluginId { get; set; }

    /// <summary>True when this track is one of the user's liked songs.</summary>
    public bool IsLiked { get; set; }
    /// <summary>
    /// Recording-level MusicBrainz id when the source or an external
    /// request supplied one. Written to the file tag as
    /// MUSICBRAINZ_TRACKID.
    /// </summary>
    public string? RecordingMbid { get; set; }
    /// <summary>
    /// Where this row came from: Source, MediaServer, Local or Api. A row
    /// whose origin is not Source is pinned and survives a Mirror refresh.
    /// </summary>
    public string? Origin { get; set; }
    /// <summary>
    /// True for a row the user added locally or the 2-way sync discovered
    /// on a media server. The source snapshot may no longer list it, but a
    /// Mirror refresh never deletes it.
    /// </summary>
    public bool PinnedLocal { get; set; }
    /// <summary>
    /// One automatic quality upgrade is allowed for a pinned media-server
    /// row. Set before the attempt, so a failed upgrade becomes a normal
    /// failed row in Needs attention instead of retrying on every poll.
    /// </summary>
    public bool AutoUpgradeAttempted { get; set; }
    /// <summary>
    /// When the row entered the playlist. Cleanup uses it for retention;
    /// source rows fill it on creation, pinned rows when the poller adds
    /// them.
    /// </summary>
    public DateTime? AddedAt { get; set; }
    public DateTime? LastSeenAt { get; set; }
    public int? PlaylistSnapshotId { get; set; }
    /// <summary>Owning playlist of this snapshot track (the nav collection's FK).</summary>
    public string? PlaylistEntityId { get; set; }
}

public class PlaylistEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string SourceUrl { get; set; } = string.Empty;
    public Platform SourcePlatform { get; set; }
    /// <summary>ID of the track collection on the source platform (e.g. Spotify playlist ID).</summary>
    public string? ExternalId { get; set; }
    public string? CoverImageUrl { get; set; }
    /// <summary>Source cover URL that produced the cached .source.jpg file,
    /// used to refresh automatically when the source cover changes.</summary>
    public string? CachedSourceCoverUrl { get; set; }
    /// <summary>Normalized 1200 x 1200 JPEG in the data directory. The UI
    /// and Jellyfin read this file, never the source URL.</summary>
    public string? CoverImagePath { get; set; }
    /// <summary>True when the active cache file came from an upload instead
    /// of the source image. The source cache is kept so Use source works
    /// offline.</summary>
    public bool CoverIsCustom { get; set; }
    /// <summary>UTC time the active cache last changed, or the time the
    /// user removed the local cover. Null means the source was never
    /// cached and may be fetched on the next visit.</summary>
    public DateTime? CoverUpdatedAt { get; set; }
    public string? Owner { get; set; }
    public int TrackCount { get; set; }
    public bool AutoSyncEnabled { get; set; }
    public int? AutoSyncIntervalMinutes { get; set; }
    /// <summary>
    /// Auto-sync schedule as the shared schedule string (empty = manual,
    /// otherwise a cron expression). Replaces the boolean + minutes pair,
    /// which the schema patcher backfills once.
    /// </summary>
    public string? ScheduleCron { get; set; }
    /// <summary>
    /// Opt-in: after an auto-sync refresh that left pending work, the
    /// scheduler starts a download run for this playlist. Off by default;
    /// downloading stays a deliberate choice otherwise.
    /// </summary>
    public bool AutoDownloadEnabled { get; set; }
    /// <summary>
    /// How re-syncs reconcile local tracks with the source:
    /// Additive: new tracks are added, removed tracks stay.
    /// Mirror: the snapshot exactly matches the source (removed tracks deleted locally).
    /// </summary>
    public string SyncMode { get; set; } = "Additive";
    public DateTime? LastSyncAt { get; set; }
    /// <summary>
    /// When the auto-sync last tried this playlist, success or failure.
    /// The due check uses it so a failing source waits for the next
    /// interval instead of retrying on every poll.
    /// </summary>
    public DateTime? LastAttemptAt { get; set; }
    public SyncStatus LastSyncStatus { get; set; }
    /// <summary>
    /// Why the last sync was incomplete (rate limiting, a failed page),
    /// shown next to the status in the UI. Null on clean syncs.
    /// </summary>
    public string? SyncWarning { get; set; }
    /// <summary>Directory where downloaded files for this playlist are placed.</summary>
    public string? TargetDirectory { get; set; }
    /// <summary>Whether downloads create a subfolder named after this playlist
    /// inside TargetDirectory. Always false for Downloads.</summary>
    public bool UsePlaylistSubfolder { get; set; } = true;
    /// <summary>Explicit per-playlist control for publishing to Jellyfin /
    /// media servers. Independent of whether TargetDirectory is the main library,
    /// an archive, or a custom folder. Always false for Downloads.</summary>
    public bool PublishToMediaServer { get; set; } = true;
    /// <summary>Per-playlist permission to copy bytes across filesystems when
    /// publishing to a managed Jellyfin library on another disk.</summary>
    public bool AllowCrossDiskPublishCopy { get; set; }
    /// <summary>Optional per-playlist archive source override for managed Jellyfin
    /// libraries. Null inherits the connection default, "__primary__" uses the
    /// playlist's primary files, "default" uses the default archive, and any other
    /// value names an archive profile id.</summary>
    public string? JellyfinSourceArchiveProfileId { get; set; }
    /// <summary>
    /// Optional secondary archive directory: every downloaded track also
    /// gets a copy here (see ArchiveFormat). Null or empty disables the
    /// archive copy for this playlist; the global default fills in when
    /// the playlist leaves it empty, mirroring the download folder.
    /// </summary>
    public string? ArchiveDirectory { get; set; }
    /// <summary>
    /// Container for the archive copy: "auto" copies the primary file
    /// and writes its MELODY_ID tag; "opus"/"flac"/"mp3"/"aac" transcode
    /// locally with ffmpeg (one internet download, two library files).
    /// Null means the app-wide archive format default applies.
    /// </summary>
    public string? ArchiveFormat { get; set; }
    /// <summary>
    /// Per-playlist archive switch. Off skips the archive copy entirely,
    /// even when the app-wide archive path is configured; the playlist's
    /// folder and format fields disappear from its page. On (default)
    /// keeps the copy in the playlist's archive folder.
    /// </summary>
    public bool ArchiveEnabled { get; set; } = true;
    /// <summary>
    /// JSON list of archive destination ids chosen for this playlist.
    /// Null keeps the legacy behaviour (default archive plus every enabled
    /// profile); an empty list means no archive copies.
    /// </summary>
    public string? ArchiveProfileIds { get; set; }
    /// <summary>
    /// Audio format this playlist downloads as:
    /// "auto" | "mp3" | "flac" | "opus" | "aac",
    /// optionally with a bitrate range suffix, e.g. "mp3:192-320".
    /// </summary>
    public string PreferredFormat { get; set; } = "auto";
    /// <summary>
    /// Strict quality: only the requested quality may be delivered, or the
    /// track fails with the reason. Off means the manager may step down
    /// through the qualities the enabled plugins declare.
    /// </summary>
    public bool StrictQuality { get; set; } = true;
    /// <summary>
    /// Non-strict playlists only: whether a fallback step may leave the
    /// requested container (a FLAC request landing on the best lossy file).
    /// </summary>
    public bool AllowContainerChange { get; set; } = true;
    /// <summary>
    /// User-pinned playlists sort above the rest of the list, whatever
    /// sort order is chosen. Purely a view preference, no effect on sync
    /// or downloads.
    /// </summary>
    public bool IsPinned { get; set; }
    /// <summary>True for the built-in Downloads playlist: cannot be deleted
    /// or renamed, and its page carries the cleanup settings.</summary>
    public bool IsSystemDownloads { get; set; }
    /// <summary>True for the built-in Liked Songs playlist: cannot be deleted
    /// or renamed, and its page carries the source and favorite settings.</summary>
    public bool IsSystemLiked { get; set; }
    /// <summary>True for either built-in playlist. Guards rename, delete and
    /// target-folder changes in one place.</summary>
    public bool IsSystem => IsSystemDownloads || IsSystemLiked;
    /// <summary>Days a Downloads track may stay before cleanup; null uses the
    /// app default, zero disables the day rule.</summary>
    public int? DownloadsRetentionDays { get; set; }
    /// <summary>Size cap for Downloads in bytes; null uses the app default,
    /// zero disables the size rule.</summary>
    public long? DownloadsMaxSizeBytes { get; set; }
    /// <summary>Media connection profile whose managed Jellyfin library gets
    /// the hard link for a finished Downloads track. Null means none.</summary>
    public string? DownloadsManagedConnectionId { get; set; }
    /// <summary>Optional preferred downloader plugin id for the built-in Downloads playlist
    /// (for example "ytdlp"). Ignored for regular playlists.</summary>
    public string? PreferredDownloaderId { get; set; }
    /// <summary>Opt out of the 2-way sync poller for this playlist. On by
    /// default; a global switch also exists.</summary>
    public bool TwoWaySyncEnabled { get; set; } = true;
    public List<TrackEntity> Tracks { get; set; } = new();

    /// <summary>
    /// <summary>True for the static copy a Liked Songs migration keeps.</summary>
    public bool IsMigratedCopy
        => SourceUrl.StartsWith("migrated:copy:", StringComparison.Ordinal);

    /// <summary>
    /// True for playlists that have no live source to re-fetch: a file
    /// import (Exportify CSV, Spotify privacy export) or the plain copy a
    /// Liked Songs migration keeps. Refresh is a re-upload or not possible,
    /// and auto-sync is meaningless. The marker in SourceUrl is the identity.
    /// </summary>
    public bool IsManualImport
        => SourceUrl.StartsWith("spotify:import:", StringComparison.Ordinal)
           || IsMigratedCopy;
}

public class ProviderStateRow
{
    public string ProviderId { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    /// <summary>Waterfall order (lower = tried earlier).</summary>
    public int Priority { get; set; } = int.MaxValue;
}

public class SourceEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string Platform { get; set; } = "YouTubeMusic";
    public string SourceUrl { get; set; } = string.Empty;
    public string? TargetDirectory { get; set; }
    public bool AutoSyncEnabled { get; set; }
    public int? AutoSyncIntervalMinutes { get; set; }
    public DateTime? LastSyncAt { get; set; }
    public string Status { get; set; } = "Pending";
}

public class SyncJobEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public string? SourceId { get; set; }
    public string SearchLocationPaths { get; set; } = "[]";
    public string OutputTarget { get; set; } = "M3uFile";
    public string? JellyfinServerUrl { get; set; }
    public string? JellyfinApiKey { get; set; }
    public string? JellyfinUserId { get; set; }
    /// <summary>
    /// Media server profile this job syncs against (Settings, Media
    /// servers). The connection is resolved fresh on every run, so
    /// editing the profile updates the job. Null for legacy jobs that
    /// still carry inline JellyfinServerUrl/ApiKey values.
    /// </summary>
    public string? MediaServerProfileId { get; set; }
    /// <summary>Named output/rule profile this job follows; null uses the
    /// values stored on the row.</summary>
    public string? RuleProfileId { get; set; }
    public string? M3uOutputPath { get; set; }
    /// <summary>Write M3U entries relative to the output file instead of
    /// absolute paths. False on rows from before the option existed.</summary>
    public bool M3uRelativePaths { get; set; }
    /// <summary>Windows line endings in the M3U.</summary>
    public bool M3uCrlf { get; set; }
    /// <summary>Backslashes in the relative M3U entries.</summary>
    public bool M3uBackslashes { get; set; }
    /// <summary>Start the M3U with a UTF-8 BOM.</summary>
    public bool M3uBom { get; set; }
    /// <summary>
    /// Every publication target as JSON ([{kind, profileId, m3uPath}]).
    /// Null on jobs from before multi-target support: those keep the
    /// legacy single OutputTarget fields, which stay mirrored for older
    /// readers.
    /// </summary>
    public string? TargetsJson { get; set; }
    public string PathRemapRules { get; set; } = "{}";
    public string ExtensionRemapRules { get; set; } = "{}";
    public string Schedule { get; set; } = "Manual";
    public string? CronExpression { get; set; }
    /// <summary>
    /// When the job was created. The scheduler anchors a never-run job
    /// here, so a new scheduled job waits for its next fire instead of
    /// running within a minute of being saved. Null on rows from before
    /// the column existed: those have no anchor and stay due at once.
    /// </summary>
    public DateTime? CreatedAt { get; set; }
    public string LastRunStatus { get; set; } = "Pending";
    public DateTime? LastRunAt { get; set; }
    public string? LastRunSummary { get; set; }
    /// <summary>Counts of the last run: a "Completed" run that resolved
    /// nothing reads amber, not green, on the card.</summary>
    public int LastRunResolvedTracks { get; set; }
    public int LastRunTotalTracks { get; set; }
}

public class SyncRuleProfileEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    /// <summary>Destination kind: M3uFile, JellyfinApi, PlexApi or
    /// SubsonicApi. Older rows default to M3uFile.</summary>
    public string Kind { get; set; } = "M3uFile";
    public string? MediaServerProfileId { get; set; }
    public string PlaylistNamePattern { get; set; } = "{job}";
    public string? SourceArchiveProfileId { get; set; }
    public string M3uOutputFolder { get; set; } = "/app/playlists";
    /// <summary>File name pattern; {job} and {playlist} expand to the job name.</summary>
    public string M3uFileNamePattern { get; set; } = "{job}.m3u8";
    public bool M3uRelativePaths { get; set; }
    public bool M3uCrlf { get; set; } = true;
    public bool M3uBackslashes { get; set; }
    public bool M3uBom { get; set; } = true;
    public string PathRemapRules { get; set; } = "{}";
    public string ExtensionRemapRules { get; set; } = "{}";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class SyncJobRunEntity
{
    public int Id { get; set; }
    public string SyncJobId { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string Status { get; set; } = "Pending";
    public string? Message { get; set; }
    public int ResolvedTracks { get; set; }
    public int TotalTracks { get; set; }
    /// <summary>JSON string array of per-track warnings (missing files, ...); null when none.</summary>
    public string? WarningDetails { get; set; }
}

public class ScanLocationEntity
{
    public int Id { get; set; }
    public string Path { get; set; } = string.Empty;
    public int? ScanIntervalHours { get; set; }
    public string? ScheduleCron { get; set; }
    public bool LiveMonitoring { get; set; }
    public DateTime? LastScannedAt { get; set; }
}

/// <summary>
/// An extra archive destination. The original single archive stays the
/// default (archive_path + archive_format); these profiles add more
/// copies, each with its own root and format, for every downloaded track.
/// </summary>
public class ArchiveProfileEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Archive";
    public string RootPath { get; set; } = string.Empty;
    /// <summary>Archive format syntax, including an optional bitrate: opus:128, mp3:160, m4a:alac.</summary>
    public string Format { get; set; } = "auto";
    /// <summary>"playlist" keeps the existing per-playlist folder; "album"
    /// writes AlbumArtist/Album below the root for Jellyfin's folder-based
    /// music library.</summary>
    public string Layout { get; set; } = "playlist";
    /// <summary>Hardlink the primary instead of copying it when the format
    /// is auto and both paths sit on the same filesystem.</summary>
    public bool HardLink { get; set; }
    /// <summary>Archive copy this profile should mirror instead of the
    /// primary: null for the primary, "default" for Tracks.ArchivePath, or a
    /// named archive profile id. Used by the managed Jellyfin library.</summary>
    public string? SourceProfileId { get; set; }
    /// <summary>Set for an archive profile owned by a media-server
    /// connection, for example "jellyfin:&lt;profile id&gt;". The normal archive
    /// UI hides managed profiles.</summary>
    public string? ManagedBy { get; set; }
    /// <summary>Include this profile even when a playlist has an explicit
    /// archive selection. Used by the managed Jellyfin library.</summary>
    public bool AlwaysInclude { get; set; }
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>One extra archive copy of a track. The default copy keeps
/// living in Tracks.ArchivePath; these rows cover the named profiles.</summary>
public class TrackArchiveCopyEntity
{
    public int Id { get; set; }
    public int TrackId { get; set; }
    public string ProfileId { get; set; } = string.Empty;
    public string? Path { get; set; }
    /// <summary>Which archive source this managed copy mirrors, so a
    /// same-extension source change rebuilds instead of trusting the old
    /// file. Null for a normal profile or a primary source.</summary>
    public string? SourceProfileId { get; set; }
    /// <summary>True when this copy shares the primary's inode. False for a
    /// real copy or a transcode, so the managed Jellyfin row can be honest
    /// about extra disk usage.</summary>
    public bool IsHardLink { get; set; }
    public long SizeBytes { get; set; }
    public string? Warning { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

public class DownloaderSettingEntity
{
    public int Id { get; set; }
    public string ProviderId { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public int Priority { get; set; }
    public bool IsEnabled { get; set; } = true;
    public string? SettingsJson { get; set; }
}

/// <summary>
/// One external API track request, persisted so a caller can poll it and a
/// restart can mark an interrupted job instead of leaving it running.
/// </summary>
public class ApiJobEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>queued, downloading, completed or failed.</summary>
    public string Status { get; set; } = "queued";
    public bool AlreadyExists { get; set; }
    public string? Path { get; set; }
    public string? MelodyId { get; set; }
    public string? Format { get; set; }
    public int? Bitrate { get; set; }
    public string? Plugin { get; set; }
    public string? Error { get; set; }
    public string? TargetPlaylistId { get; set; }
    public string? Artist { get; set; }
    public string? Title { get; set; }
    public string? Isrc { get; set; }
    public string? RecordingMbid { get; set; }
    /// <summary>Stable key for open-job deduplication.</summary>
    public string? RecordingKey { get; set; }
    public int? DurationSeconds { get; set; }
    /// <summary>high, normal or low. Manual downloads run ahead of background prefetches.</summary>
    public string Priority { get; set; } = DownloadPriorities.Normal;
    /// <summary>The original request body, for support and repeats.</summary>
    public string? RequestJson { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
}

/// <summary>
/// A local unlike or playlist removal. The next complete server read uses it
/// to keep the item from being added back; a fresh server item clears it.
/// </summary>
public class SyncTombstoneEntity
{
    public int Id { get; set; }
    public string PlaylistEntityId { get; set; } = string.Empty;
    public string RecordingKey { get; set; } = string.Empty;
    public string? ServerItemId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// One external liked-songs source linked to a playlist. The built-in
/// Liked Songs playlist can hold several at once (Spotify, YouTube,
/// Apple Music); re-syncing one never disturbs the tracks another still
/// claims.
/// </summary>
public class PlaylistSourceEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string PlaylistEntityId { get; set; } = string.Empty;
    /// <summary>spotify, youtube, applemusic, jellyfin, subsonic or plex.</summary>
    public string Provider { get; set; } = string.Empty;
    /// <summary>Account or media connection id when the source has one.</summary>
    public string? AccountId { get; set; }
    public string SourceUrl { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>Additive keeps removed tracks; Mirror detaches them.</summary>
    public string SyncMode { get; set; } = "Additive";
    public bool AutoSyncEnabled { get; set; }
    public DateTime? LastSyncedAt { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Which source claims a track in a multi-source playlist. Removing one
/// source only removes its link; the row stays while another source or a
/// local pin still claims it.
/// </summary>
public class PlaylistTrackSourceEntity
{
    public int Id { get; set; }
    public int TrackId { get; set; }
    public string PlaylistSourceId { get; set; } = string.Empty;
    public string? ExternalId { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// The last cover upload result for one playlist and one Jellyfin target.
/// Persisted so the playlist page can be honest after a restart.
/// </summary>
public class PlaylistCoverUploadEntity
{
    public int Id { get; set; }
    public string PlaylistId { get; set; } = string.Empty;
    /// <summary>Media server profile id, or the base URL for a legacy
    /// connection without a profile row.</summary>
    public string TargetId { get; set; } = string.Empty;
    /// <summary>Distinct remote playlist name or item key on the target server,
    /// so publishing two variants to the same server tracks covers separately.</summary>
    public string RemotePlaylistKey { get; set; } = string.Empty;
    public string TargetName { get; set; } = string.Empty;
    /// <summary>uploaded, queued, refused, not_published or failed.</summary>
    public string Status { get; set; } = PlaylistCoverUploadStatuses.NotPublished;
    public int? HttpStatus { get; set; }
    /// <summary>CoverUpdatedAt ticks for the bytes this result belongs to.</summary>
    public string? CoverVersion { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Stable status values for the persisted cover upload rows.</summary>
public static class PlaylistCoverUploadStatuses
{
    public const string Uploaded = "uploaded";
    public const string Queued = "queued";
    public const string Refused = "refused";
    public const string NotPublished = "not_published";
    public const string Failed = "failed";
}

/// <summary>
/// One finished background task run (scan, cleanup, sync pass and the
/// other loops the Tasks page controls). The last 50 rows per task key
/// stay, so the page can show the last run and its duration after a
/// restart. Outcome and Trigger carry the words from
/// <see cref="Core.TaskRunOutcomes"/>.
/// </summary>
public class TaskRunEntity
{
    public int Id { get; set; }
    public string TaskKey { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedAt { get; set; }
    public long? DurationMs { get; set; }
    public string Outcome { get; set; } = Core.TaskRunOutcomes.Succeeded;
    public string? Summary { get; set; }
    public string Trigger { get; set; } = Core.TaskRunOutcomes.Manual;
}

/// <summary>
/// A media-server connection whose favorites sync with the built-in Liked
/// Songs playlist. Kept apart from PlaylistSources because the toggles are
/// connection features, not import sources.
/// </summary>
public class LikedPlaylistConnectionEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string PlaylistEntityId { get; set; } = string.Empty;
    public string MediaServerProfileId { get; set; } = string.Empty;
    public bool PushFavorites { get; set; }
    public bool TwoWaySyncEnabled { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Supported destination modes for optional Spotify sp_dc write-back.</summary>
public static class SpotifyWriteBackModes
{
    public const string LikedSongs = "LikedSongs";
    public const string ExistingPlaylist = "ExistingPlaylist";
    public const string CreatePrivate = "CreatePrivate";
}

/// <summary>
/// Opt-in Spotify write-back target binding for a MelodyBridge playlist or Liked Songs.
/// Stored separately from pull Sources so push and pull remain independent.
/// </summary>
public class SpotifyWriteBackTargetEntity
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string PlaylistEntityId { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public string TargetMode { get; set; } = SpotifyWriteBackModes.CreatePrivate;
    public string? SpotifyPlaylistId { get; set; }
    public string? SpotifyPlaylistName { get; set; }
    public string PushMode { get; set; } = "Additive";
    public bool AllowLargeRemovals { get; set; }
    public bool AutoPushEnabled { get; set; } = true;
    public int PushIntervalMinutes { get; set; } = 1440;
    public string? LastLocalFingerprint { get; set; }
    public DateTime? LastPushedAt { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public string? LastStatus { get; set; }
    public string? LastSummary { get; set; }
    public string? LastError { get; set; }
    public int LastAddedCount { get; set; }
    public int LastRemovedCount { get; set; }
    public int LastUnresolvedCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>Cached MelodyId to Spotify track id resolution used by Spotify write-back.
/// An empty SpotifyTrackId with IsNotFound = true represents a negative match cache hit.</summary>
public class SpotifyTrackMatchEntity
{
    public string MelodyId { get; set; } = string.Empty;
    public string SpotifyTrackId { get; set; } = string.Empty;
    public bool IsNotFound { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
