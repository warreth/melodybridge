using MelodyBridge.Application.Services;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Audio;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Files;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tagging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MelodyBridge.Tests.Integration;

/// <summary>
/// Real SQLite, real files and real hard links around the Downloads and
/// 2-way sync services. Only the downloader and the media server protocol
/// are faked; every row is read back from a fresh context.
/// </summary>
internal sealed class DownloadsTestRig : IAsyncDisposable
{
    public string Root { get; }
    public string MusicPath { get; }
    public string ManagedPath { get; }
    public string DbPath { get; }
    public IDbContextFactory<MelodyBridgeDbContext> DbFactory { get; }
    public SettingsStore Settings { get; }
    public MediaServerProfileStore Profiles { get; }
    public MediaServerProfile Connection { get; }
    public ArchiveProfileStore ArchiveProfiles { get; }
    public ArchiveProfileEntity ManagedProfile { get; private set; } = null!;
    public ArchiveCopyService ArchiveCopies { get; }
    public TrackLinker Linker { get; }
    public DataChangeTracker Changes { get; }
    public LiveTrackClaims Claims { get; }
    public DownloadsPlaylistService Downloads { get; }
    public FakeMediaServerReader Reader { get; }
    public FakeReaderFactory Readers { get; }
    public DownloadsLibraryService Library { get; }
    public FakeDownloadManager DownloadManager { get; }
    public PlaylistStore Store { get; }
    public ApiJobQueue Queue { get; }
    public ApiTrackService Api { get; }
    public TwoWaySyncService TwoWay { get; }
    public DownloadsCleanupService Cleanup { get; }
    public FakeSyncJobRunner JobRunner { get; }
    public FakeFavoriteWriter FavoriteWriter { get; }
    public LikedPlaylistService Liked { get; }
    public LikedSongsService Songs { get; }
    public LikedSongsMigrationService Migration { get; }
    public LikedFavoritesService LikedFavorites { get; }
    public IReadOnlyList<IAccountSourceProvider> Accounts { get; }

    private readonly ServiceProvider _provider;

    private DownloadsTestRig(string root, IReadOnlyList<IAccountSourceProvider> accounts)
    {
        Accounts = accounts;
        Root = root;
        MusicPath = Path.Combine(root, "music");
        ManagedPath = Path.Combine(root, "jellyfin-library");
        DbPath = Path.Combine(root, "test.db");
        Directory.CreateDirectory(MusicPath);
        Directory.CreateDirectory(ManagedPath);

        var services = new ServiceCollection();
        services.AddDbContextFactory<MelodyBridgeDbContext>(options =>
            options.UseSqlite($"Data Source={DbPath};Pooling=False"));
        services.AddLogging();
        _provider = services.BuildServiceProvider();
        DbFactory = _provider.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
        using (var db = DbFactory.CreateDbContext())
            db.Database.EnsureCreated();

        Settings = new SettingsStore(DbFactory);
        Profiles = new MediaServerProfileStore(Settings);
        Connection = new MediaServerProfile
        {
            Id = "jellyfin-test",
            Name = "Test Jellyfin",
            Kind = "Jellyfin",
            BaseUrl = "http://jellyfin.test:8096",
            ApiKey = "token",
            JellyfinLibraryPath = ManagedPath,
        };
        Profiles.SaveAsync(Connection).GetAwaiter().GetResult();
        Settings.SetAsync("music_path", MusicPath).GetAwaiter().GetResult();
        Settings.SetAsync("playlist_folders", "true").GetAwaiter().GetResult();
        Settings.SetAsync("jellyfin_url", Connection.BaseUrl).GetAwaiter().GetResult();
        Settings.SetAsync("jellyfin_key", Connection.ApiKey).GetAwaiter().GetResult();
        Settings.SetAsync("jellyfin_user", "user-1").GetAwaiter().GetResult();

        ArchiveProfiles = new ArchiveProfileStore(DbFactory);
        ManagedProfile = ArchiveProfiles.SaveManagedAsync(new ArchiveProfileEntity
        {
            Id = "jellyfin:" + Connection.Id,
            Name = "Jellyfin library (Test)",
            RootPath = ManagedPath,
            Format = "auto",
            Layout = ArchiveProfileLayouts.Album,
            HardLink = true,
            ManagedBy = "jellyfin:" + Connection.Id,
            AlwaysInclude = true,
            Enabled = true,
        }).GetAwaiter().GetResult();

        ArchiveCopies = new ArchiveCopyService(
            DbFactory, Settings, NullLogger<ArchiveCopyService>.Instance);
        var hardLinks = new HardLinkService();
        var changes = new DataChangeTracker();
        var claims = new LiveTrackClaims();
        Changes = changes;
        Claims = claims;
        Linker = new TrackLinker(
            DbFactory, Settings, hardLinks, NullLogger<TrackLinker>.Instance,
            changes, claims, archiveCopies: ArchiveCopies);
        Downloads = new DownloadsPlaylistService(
            DbFactory, Profiles, Settings, NullLogger<DownloadsPlaylistService>.Instance);
        Downloads.EnsureAsync().GetAwaiter().GetResult();
        Downloads.UpdateSettingsAsync(managedConnectionId: Connection.Id).GetAwaiter().GetResult();

        Reader = new FakeMediaServerReader();
        Readers = new FakeReaderFactory(Reader);
        FavoriteWriter = new FakeFavoriteWriter();
        LikedFavorites = new LikedFavoritesService(
            DbFactory, Profiles, new[] { FavoriteWriter },
            NullLogger<LikedFavoritesService>.Instance);
        Library = new DownloadsLibraryService(
            DbFactory, Downloads, Profiles, ArchiveProfiles, ArchiveCopies, Readers,
            NullLogger<DownloadsLibraryService>.Instance, LikedFavorites);
        Library.BatchCoalesceDelayOverride = TimeSpan.Zero;
        DownloadManager = new FakeDownloadManager();
        Store = new PlaylistStore(
            DbFactory, Array.Empty<ISourceProvider>(), DownloadManager,
            NullLogger<PlaylistStore>.Instance, settings: Settings, hardLinks: hardLinks,
            linker: Linker, changes: changes, claims: claims, archiveCopies: ArchiveCopies,
            downloadsLibrary: Library);
        Queue = new ApiJobQueue();
        Api = new ApiTrackService(
            DbFactory, Store, Downloads, Library, Queue, DownloadManager,
            NullLogger<ApiTrackService>.Instance);
        JobRunner = new FakeSyncJobRunner();
        Liked = new LikedPlaylistService(
            DbFactory, Profiles, Settings,
            NullLogger<LikedPlaylistService>.Instance, changes);
        Songs = new LikedSongsService(
            DbFactory, Liked, Store, Linker, accounts,
            NullLogger<LikedSongsService>.Instance, Library, Changes);
        Migration = new LikedSongsMigrationService(
            DbFactory, Liked, Linker, Profiles,
            NullLogger<LikedSongsMigrationService>.Instance);
        TwoWay = new TwoWaySyncService(
            DbFactory, Settings, Profiles, new SyncRuleProfileStore(DbFactory),
            Readers, Array.Empty<IMediaServerSync>(), ArchiveProfiles, ArchiveCopies,
            Linker, Store, NullLogger<TwoWaySyncService>.Instance, JobRunner,
            new[] { FavoriteWriter }, Library);
        Cleanup = new DownloadsCleanupService(
            DbFactory, Downloads, ArchiveProfiles, Profiles, Readers, Settings,
            NullLogger<DownloadsCleanupService>.Instance, claims);
    }

    public static DownloadsTestRig Create(params IAccountSourceProvider[] accounts)
    {
        var root = Path.Combine(Path.GetTempPath(), $"mb-downloads-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return new DownloadsTestRig(root, accounts);
    }

    public async Task<PlaylistEntity> AddPlaylistAsync(
        string name, string sourceUrl = "test:source", string quality = "auto",
        string syncMode = "Additive", bool twoWay = true)
    {
        await using var db = await DbFactory.CreateDbContextAsync();
        var playlist = new PlaylistEntity
        {
            Name = name,
            SourceUrl = sourceUrl,
            SourcePlatform = Platform.Unknown,
            PreferredFormat = quality,
            StrictQuality = true,
            SyncMode = syncMode,
            TwoWaySyncEnabled = twoWay,
            LastSyncStatus = SyncStatus.Completed,
            LastSyncAt = DateTime.UtcNow,
        };
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();
        return playlist;
    }

    public async Task<TrackEntity> AddTrackAsync(
        string playlistId, string artist, string title, string? melodyId, string path,
        string? isrc = null, string? mbid = null, string origin = TrackOrigins.Source,
        bool pinned = false, DateTime? lastSeen = null, string? mediaType = null,
        int? bitrate = null, string? externalId = null, string downloadStatus = "downloaded",
        string? archivePath = null, DateTime? addedAt = null)
    {
        await using var db = await DbFactory.CreateDbContextAsync();
        var playlist = await db.Playlists.Include(p => p.Tracks)
            .FirstAsync(p => p.Id == playlistId);
        var row = new TrackEntity
        {
            MelodyId = melodyId ?? MelodyIds.ForUnknown(artist, title, null),
            ExternalId = externalId,
            Title = title,
            Artist = artist,
            Isrc = isrc,
            RecordingMbid = mbid,
            CurrentPath = path,
            ArchivePath = archivePath,
            DownloadStatus = downloadStatus,
            PlaylistEntityId = playlistId,
            PlaylistSnapshotId = null,
            MediaType = mediaType ?? Path.GetExtension(path).TrimStart('.').ToLowerInvariant(),
            Bitrate = bitrate ?? BitrateProbe.MeasureKbps(path),
            FileSizeBytes = File.Exists(path) ? new FileInfo(path).Length : null,
            Position = playlist.Tracks.Count == 0
                ? 0
                : playlist.Tracks.Max(track => track.Position ?? 0) + 1,
            Origin = origin,
            PinnedLocal = pinned,
            AddedAt = addedAt ?? lastSeen ?? DateTime.UtcNow,
            LastSeenAt = lastSeen ?? DateTime.UtcNow,
        };
        playlist.Tracks.Add(row);
        db.Tracks.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    public string AudioFile(string name, string format)
    {
        var path = Path.Combine(MusicPath, name + "." + format);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var ffmpeg = SpectrumAnalyzer.FindBinary("ffmpeg")
            ?? throw new InvalidOperationException("ffmpeg is required for this fixture");
        var codec = format switch
        {
            "flac" => "flac",
            "opus" => "libopus",
            "mp3" => "libmp3lame",
            _ => throw new ArgumentOutOfRangeException(nameof(format)),
        };
        var info = new System.Diagnostics.ProcessStartInfo(ffmpeg)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
                 {
                     "-y", "-v", "error", "-f", "lavfi", "-i",
                     "sine=frequency=440:sample_rate=44100", "-t", "3", "-c:a", codec, path,
                 })
        {
            info.ArgumentList.Add(argument);
        }
        using var process = System.Diagnostics.Process.Start(info)!;
        process.StandardError.ReadToEnd();
        process.WaitForExit(30000);
        if (process.ExitCode != 0)
            throw new InvalidOperationException("the audio fixture did not encode");
        return path;
    }

    /// <summary>Copies a real source file into the requested folder and tags it.</summary>
    public static string Place(string source, string folder, string fileName, string melodyId,
        string? isrc = null, string? mbid = null)
    {
        Directory.CreateDirectory(folder);
        var safeName = fileName;
        foreach (var ch in Path.GetInvalidFileNameChars())
            safeName = safeName.Replace(ch, '_');
        var path = Path.Combine(folder, safeName);
        File.Copy(source, path, overwrite: true);
        TaglibHelper.WriteMelodyId(path, melodyId);
        TaglibHelper.WriteExternalIds(path, isrc, mbid);
        return path;
    }

    public async ValueTask DisposeAsync()
    {
        await _provider.DisposeAsync();
        try { Directory.Delete(Root, recursive: true); } catch { /* best effort */ }
    }
}

internal sealed class FakeReaderFactory(IMediaServerLibraryReader reader)
    : IMediaServerLibraryReaderFactory
{
    public IMediaServerLibraryReader? For(string? kind)
        => string.Equals(kind, reader.Kind, StringComparison.OrdinalIgnoreCase) ? reader : null;
}

internal sealed class FakeMediaServerReader : IMediaServerLibraryReader
{
    public string Kind => "Jellyfin";
    public List<MediaServerLibraryTrack> Favorites { get; } = new();
    public Dictionary<string, List<MediaServerLibraryTrack>> Playlists { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<MediaServerLibraryTrack>> GetFavoriteTracksAsync(
        MediaServerConnection connection, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<MediaServerLibraryTrack>>(Favorites.ToList());

    public Task<IReadOnlyList<MediaServerLibraryTrack>> GetPlaylistTracksAsync(
        MediaServerConnection connection, string playlistName, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<MediaServerLibraryTrack>>(
            Playlists.TryGetValue(playlistName, out var tracks)
                ? tracks.ToList()
                : new List<MediaServerLibraryTrack>());

    public bool FavoritesComplete { get; set; } = true;
    public bool PlaylistsComplete { get; set; } = true;
    public bool PathAvailable { get; set; } = true;
    public int WaitCalls { get; private set; }
    public List<string?> SeenUserIds { get; } = new();

    public Task<MediaServerLibraryRead> ReadFavoritesAsync(
        MediaServerConnection connection, CancellationToken ct = default)
    {
        SeenUserIds.Add(connection.UserId);
        return Task.FromResult(new MediaServerLibraryRead(Favorites.ToList(), FavoritesComplete));
    }

    public Task<MediaServerLibraryRead> ReadPlaylistAsync(
        MediaServerConnection connection, string playlistName, CancellationToken ct = default)
    {
        if (!Playlists.TryGetValue(playlistName, out var tracks))
            return Task.FromResult(new MediaServerLibraryRead(
                new List<MediaServerLibraryTrack>(), false));
        return Task.FromResult(new MediaServerLibraryRead(
            tracks.ToList(), PlaylistsComplete));
    }

    public Task<bool> WaitForPathAsync(
        MediaServerConnection connection, string path, TimeSpan timeout,
        CancellationToken ct = default)
    {
        WaitCalls++;
        return Task.FromResult(PathAvailable);
    }

    public Task<bool> TriggerScanAsync(
        MediaServerConnection connection, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _scanCalls);
        return Task.FromResult(true);
    }

    private int _scanCalls;
    public int ScanCalls => Volatile.Read(ref _scanCalls);

    /// <summary>The publisher queues its scan; tests wait for the signal.</summary>
    public async Task WaitForScanAsync(int atLeast = 1)
    {
        for (var attempt = 0; attempt < 200 && ScanCalls < atLeast; attempt++)
            await Task.Delay(10);
        Assert.That(ScanCalls, Is.GreaterThanOrEqualTo(atLeast),
            "the media server scan was requested");
    }
}

internal sealed class FakeFavoriteWriter : IMediaServerFavoriteWriter
{
    public string Kind => "Jellyfin";
    public int Calls { get; private set; }
    public string? LastPath { get; private set; }
    public bool Result { get; set; } = true;

    public Task<bool> SetFavoriteAsync(
        MediaServerConnection connection, string localPath, Track track,
        IReadOnlyDictionary<string, string> pathRemap, CancellationToken ct = default)
    {
        Calls++;
        LastPath = localPath;
        return Task.FromResult(Result);
    }
}

internal sealed class FakeSyncJobRunner : ISyncJobRunner
{
    public int Runs { get; private set; }
    public string? LastJobId { get; private set; }

    public Task<SyncJobRunLog> RunJobAsync(SyncJob job, CancellationToken ct = default)
    {
        Runs++;
        LastJobId = job.Id;
        return Task.FromResult(new SyncJobRunLog(
            DateTime.UtcNow, SyncStatus.Completed, "fake run", 1, 1));
    }
}

internal sealed class FakeDownloadManager : IDownloadManager
{
    public int DownloadCalls { get; private set; }
    public Func<TrackQuery, string, string?, string?>? Producer { get; set; }
    public string? Failure { get; set; }
    public bool FailWithoutFallback { get; set; }

    public Task<string?> DownloadAsync(
        string sourceUrl, string outputDirectory, string melodyId, CancellationToken ct = default)
    {
        DownloadCalls++;
        return Task.FromResult(Producer?.Invoke(
            new TrackQuery("", "", DownloadQuality.Any), outputDirectory, melodyId));
    }

    public Task<string?> DownloadTrackAsync(
        TrackQuery query, string outputDirectory, string melodyId,
        DownloadFallback? fallback = null, string? avoidPluginId = null,
        CancellationToken ct = default, DownloadJournal? journal = null)
    {
        DownloadCalls++;
        if (FailWithoutFallback && fallback is null)
        {
            Failure = "strict quality misses the only source";
            return Task.FromResult<string?>(null);
        }
        if (journal is not null) journal.ProducingPluginId = "fake";
        return Task.FromResult(Producer?.Invoke(query, outputDirectory, melodyId));
    }

    public Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(
        TrackQuery query, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DownloadCandidate>>(Array.Empty<DownloadCandidate>());

    public Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(
        TrackQuery query, Action<DownloadCandidate>? onCandidate,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DownloadCandidate>>(Array.Empty<DownloadCandidate>());

    public Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesDetailedAsync(
        TrackQuery query, Action<DownloadCandidate>? onCandidate = null,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<DownloadCandidate>>(Array.Empty<DownloadCandidate>());

    public Task<string?> DownloadCandidateAsync(
        DownloadCandidate candidate, TrackQuery query, string outputDirectory,
        string melodyId, CancellationToken ct = default)
    {
        DownloadCalls++;
        return Task.FromResult(Producer?.Invoke(query, outputDirectory, melodyId));
    }

    public Task<CandidateAudioQuality?> ProbeQualityAsync(
        string pluginId, string sourceUrl, CancellationToken ct = default)
        => Task.FromResult<CandidateAudioQuality?>(null);

    public IReadOnlyList<DownloadProgress> SnapshotProgress()
        => Array.Empty<DownloadProgress>();

    public void ReportProgress(DownloadProgress progress) { }
    public void UpdateProgressPath(string melodyId, string filePath) { }
    public string? LastPluginId(string melodyId) => "fake";
    public string? LastAttemptedPluginId(string melodyId) => "fake";
    public string? LastFailure(string melodyId) => Failure;
}
