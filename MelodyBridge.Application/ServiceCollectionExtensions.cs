using MelodyBridge.Application.Services;
using MelodyBridge.Application.Services.Tasks;
using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Accounts;
using MelodyBridge.Infrastructure.AppleMusic;
using MelodyBridge.Infrastructure.Cloudflare;
using MelodyBridge.Infrastructure.Deezer;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Downloaders;
using MelodyBridge.Infrastructure.Endpoints;
using MelodyBridge.Infrastructure.FlacMusic;
using MelodyBridge.Infrastructure.Jumo;
using MelodyBridge.Infrastructure.Lucida;
using MelodyBridge.Infrastructure.MediaServers;
using MelodyBridge.Infrastructure.Playlists;
using MelodyBridge.Infrastructure.Qobuz;
using MelodyBridge.Infrastructure.Rhythmax;
using MelodyBridge.Infrastructure.Scanning;
using MelodyBridge.Infrastructure.SearchProviders;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Infrastructure.Tidal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MelodyBridge.Application;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddMelodyBridge(this IServiceCollection services)
    {
        // Infrastructure services
        services.AddScoped<M3uGenerator>();
        services.AddScoped<ILibraryScanner, LibraryScanner>();
        services.AddScoped<MelodyBridge.Infrastructure.Services.DatabaseBackupService>();
        // The database import: staged by the settings page, applied at the
        // next start with no connection open.
        services.AddSingleton<MelodyBridge.Infrastructure.Services.DatabaseRestore>();
        // The profile list is a settings row, read fresh every time: one
        // store for every caller. The probe below is a singleton, so this
        // store must be one too.
        services.AddSingleton<MelodyBridge.Infrastructure.Services.MediaServerProfileStore>();
        // Dashboard connection state: probes the stored profiles and the
        // legacy single-server rows, cached briefly so refreshes stay cheap.
        // The cache only pays off when it survives the request, so the
        // probe is one for the whole app: a page load must not ask an
        // unreachable media server again what the last load already asked.
        services.AddSingleton<IMediaServerStatusProbe, MediaServerStatusProbe>();
        // Moves the library when the Music path or Archive path setting
        // changes; stateless, one for all callers.
        services.AddSingleton<MelodyBridge.Infrastructure.Services.LibraryPathMover>();
        services.AddSingleton<MelodyBridge.Infrastructure.Services.PlaylistFileMover>();
        services.AddSingleton<MelodyBridge.Infrastructure.Services.LocalScanService>();
        services.AddSingleton<MelodyBridge.Infrastructure.Scanning.LibraryReconciler>();
        // OS hard links for the dedup feature; stateless, one for all.
        services.AddSingleton<MelodyBridge.Infrastructure.Files.HardLinkService>();
        services.AddSingleton<IHardLinkService>(sp =>
            sp.GetRequiredService<MelodyBridge.Infrastructure.Files.HardLinkService>());
        services.AddSingleton<MelodyBridge.Infrastructure.Services.StartupPreflightService>();
        // Links shared tracks (archive copies included) into a playlist's
        // own folder: one module for the download claim, the playlist
        // add/refresh pass and library reconciliation.
        services.AddSingleton<MelodyBridge.Infrastructure.Services.TrackLinker>();
        services.AddSingleton<MelodyBridge.Infrastructure.Services.LibraryFileRepair>();
        // One write stamp for the whole app: the playlist page reloads when
        // a download, review, scan or refresh moved it.
        services.AddSingleton<MelodyBridge.Infrastructure.Services.DataChangeTracker>();
        // The track claims that are live in this process. The download
        // pipeline holds them while a track is being downloaded, and the
        // coordinator uses them to tell a running download apart from a
        // claim left behind by a crashed one.
        services.AddSingleton<MelodyBridge.Infrastructure.Services.LiveTrackClaims>();
        services.AddSingleton<ITrackClaimRegistry>(
            sp => sp.GetRequiredService<MelodyBridge.Infrastructure.Services.LiveTrackClaims>());

        // ── Downloader plugins (the waterfall) ──
        // The default order: the fast free sources first (SoundCloud, the
        // Internet Archive), YouTube as the widest lossy fallback, then the
        // subscription sources (Qobuz, Deezer), the free lossless ones
        // (Monochrome, Soulseek), and the community mirrors last (Lucida
        // needs a solver, Jumo is a web front-end).
        services.AddSingleton<ISearchProvider>(sp =>
            new SoundCloudSearchProvider(sp.GetRequiredService<ILogger<SoundCloudSearchProvider>>()));
        services.AddSingleton<IDownloader>(sp =>
            new SoundCloudDownloader(sp.GetRequiredService<ILogger<SoundCloudDownloader>>()));
        services.AddSingleton<ISearchProvider>(sp =>
            new ArchiveOrgSearchProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("archiveorg"),
                sp.GetRequiredService<ILogger<ArchiveOrgSearchProvider>>()));
        services.AddSingleton<IDownloader>(sp =>
            new ArchiveOrgDownloader(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("archiveorg"),
                sp.GetRequiredService<ILogger<ArchiveOrgDownloader>>()));
        services.AddSingleton<ISearchProvider>(sp =>
            new YtDlpSearchProvider(sp.GetRequiredService<ILogger<YtDlpSearchProvider>>()));
        services.AddSingleton<IDownloader>(sp =>
            new YtDlpDownloader(sp.GetRequiredService<ILogger<YtDlpDownloader>>()));
        services.AddHttpClient("archiveorg", c =>
        {
            // archive.org asks API clients to identify themselves.
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromMinutes(5);
        });

        // Qobuz and Deezer run through the user's own tools (qobuz-dlp,
        // deemix): the tools own the login and the download, the app only
        // searches. Both stay unavailable until the tools and credentials
        // are configured.
        services.AddSingleton<QobuzClient>(sp =>
            new QobuzClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("qobuz"),
                sp.GetRequiredService<ILogger<QobuzClient>>()));
        services.AddHttpClient("qobuz", c =>
        {
            // The web player bundle fetch expects a browser-ish client.
            c.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:83.0) Gecko/20100101 Firefox/83.0");
            c.Timeout = TimeSpan.FromSeconds(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            // Qobuz gzips catalogue responses (errors included) even
            // without an Accept-Encoding request.
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        services.AddSingleton(sp => new QobuzSession(
            sp.GetRequiredService<IPluginConfig>(),
            sp.GetRequiredService<ILogger<QobuzSession>>()));
        services.AddSingleton<IDownloader>(sp =>
            new QobuzDownloader(
                sp.GetRequiredService<QobuzClient>(),
                sp.GetRequiredService<QobuzSession>(),
                sp.GetRequiredService<IPluginConfig>(),
                sp.GetRequiredService<ILogger<QobuzDownloader>>()));
        services.AddSingleton<ISearchProvider>(sp =>
            new QobuzSearchProvider(
                sp.GetRequiredService<QobuzClient>(),
                sp.GetRequiredService<QobuzSession>()));

        services.AddSingleton<DeezerClient>(sp =>
            new DeezerClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("deezer"),
                sp.GetRequiredService<ILogger<DeezerClient>>()));
        services.AddSingleton<ISearchProvider>(sp =>
            new DeemixSearchProvider(sp.GetRequiredService<DeezerClient>()));
        services.AddSingleton<IDownloader>(sp =>
            new DeemixDownloader(
                sp.GetRequiredService<DeezerClient>(),
                sp.GetRequiredService<IPluginConfig>(),
                sp.GetRequiredService<ILogger<DeemixDownloader>>()));

        // Tidal through the user's own tiddl: the tool owns the login
        // (tiddl auth login), the plugin searches with that same session
        // and hands the track URL over.
        services.AddHttpClient("tidal", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromSeconds(20);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        services.AddSingleton<TidalClient>(sp =>
            new TidalClient(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("tidal"),
                sp.GetRequiredService<ILogger<TidalClient>>()));
        services.AddSingleton<IDownloader>(sp =>
            new TidalDownloader(
                sp.GetRequiredService<TidalClient>(),
                sp.GetRequiredService<IPluginConfig>(),
                sp.GetRequiredService<ILogger<TidalDownloader>>()));

        // The Tidal search provider is independent of the user's own
        // session: it uses the public token worker the Rhythmax frontend
        // uses, searches Tidal v1 by ISRC first, and hands the URL to either
        // Tidal download source.
        services.AddHttpClient("tidal-public", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromSeconds(20);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        services.AddSingleton(sp => new TidalPublicCatalog(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("tidal-public"),
            sp.GetRequiredService<ILogger<TidalPublicCatalog>>(),
            sp.GetRequiredService<IPluginConfig>(),
            sp.GetRequiredService<IEndpointCatalog>()));
        services.AddSingleton<ISearchProvider, TidalSearchProvider>();
        services.AddSingleton<ISearchProviderRegistry, SearchProviderRegistry>();

        // Rhythmax is the no-account Tidal source: the same public hifi
        // API behind tidal.odskyler.com. It only downloads the URL the
        // Tidal searcher resolved, so all Tidal searching lives in one place.
        services.AddHttpClient("rhythmax", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            // A DASH download can take minutes on a slow Tidal CDN; the
            // plugin's own per-call deadlines keep a single segment bounded.
            c.Timeout = TimeSpan.FromMinutes(30);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        services.AddSingleton(sp => new RhythmaxClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("rhythmax"),
            sp.GetRequiredService<ILogger<RhythmaxClient>>()));
        services.AddSingleton<IDownloader>(sp =>
            new RhythmaxDownloader(
                sp.GetRequiredService<RhythmaxClient>(),
                sp.GetRequiredService<IPluginConfig>(),
                sp.GetRequiredService<ILogger<RhythmaxDownloader>>(),
                sp.GetRequiredService<IEndpointCatalog>()));

        // Monochrome streams lossless FLAC from its official API; the
        // client allows long transfers, the plugin caps each call itself.
        services.AddHttpClient("monochrome", c => c.Timeout = TimeSpan.FromMinutes(10))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
            });
        services.AddSingleton<ISearchProvider>(sp =>
            new MonochromeSearchProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("monochrome"),
                sp.GetRequiredService<IPluginConfig>(),
                sp.GetRequiredService<ILogger<MonochromeSearchProvider>>(),
                sp.GetRequiredService<IEndpointCatalog>()));
        services.AddSingleton<IDownloader>(sp =>
            new MonochromeDownloader(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("monochrome"),
                sp.GetRequiredService<IPluginConfig>(),
                sp.GetRequiredService<ILogger<MonochromeDownloader>>(),
                sp.GetRequiredService<IEndpointCatalog>()));

        // Soulseek through the user's own slskd instance: lossless and
        // high-bitrate files, no cloud dependency. Unavailable (and
        // skipped) until the URL and API key are set and slskd is logged
        // in; the downloads folder is read from slskd's own options.
        services.AddHttpClient("slskd", c => c.Timeout = TimeSpan.FromMinutes(2));
        services.AddSingleton(sp => new SlskdSession(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("slskd"),
            sp.GetRequiredService<IPluginConfig>(),
            sp.GetRequiredService<ILogger<SlskdSession>>()));
        services.AddSingleton<ISearchProvider>(sp =>
            new SlskdSearchProvider(
                sp.GetRequiredService<SlskdSession>(),
                sp.GetRequiredService<ILogger<SlskdSearchProvider>>()));
        services.AddSingleton<IDownloader>(sp =>
            new SlskdDownloader(
                sp.GetRequiredService<SlskdSession>(),
                sp.GetRequiredService<ILogger<SlskdDownloader>>()));

        // Cloudflare solver shared by challenge-gated plugins (Lucida).
        services.AddHttpClient("flaresolverr", c => c.Timeout = TimeSpan.FromMinutes(2));
        services.AddOptions<FlareSolverrOptions>();
        services.AddSingleton<IChallengeSolver>(sp =>
            new FlareSolverrSolver(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("flaresolverr"),
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<FlareSolverrOptions>>(),
                sp.GetRequiredService<ILogger<FlareSolverrSolver>>()));
        services.AddHttpClient("lucida", c => c.Timeout = TimeSpan.FromMinutes(30));
        services.AddSingleton(sp => new LucidaSession(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("lucida"),
            sp.GetRequiredService<IChallengeSolver>(),
            sp.GetRequiredService<ILogger<LucidaSession>>(),
            sp.GetRequiredService<IPluginConfig>(),
            sp.GetRequiredService<IEndpointCatalog>()));
        // Lucida has no provider of its own: it consumes the official
        // Qobuz, Tidal and Deezer URLs the providers above already carry.
        services.AddSingleton<IDownloader>(sp =>
            new LucidaDownloader(
                sp.GetRequiredService<LucidaSession>(),
                sp.GetRequiredService<ILogger<LucidaDownloader>>()));

        // Jumo: a community Qobuz front-end that needs no account. The
        // plugin talks its guarded API for search and stream descriptors,
        // then pulls the audio straight from the signed Qobuz CDN URLs and
        // decrypts locally.
        services.AddHttpClient("jumo", c => c.Timeout = TimeSpan.FromMinutes(3));
        services.AddSingleton(sp => new JumoClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("jumo"),
            sp.GetRequiredService<ILogger<JumoClient>>()));
        services.AddSingleton(sp => new JumoSession(
            sp.GetRequiredService<JumoClient>(),
            sp.GetRequiredService<IPluginConfig>(),
            sp.GetRequiredService<ILogger<JumoSession>>(),
            sp.GetRequiredService<IEndpointCatalog>()));
        services.AddSingleton<ISearchProvider>(sp =>
            new JumoSearchProvider(
                sp.GetRequiredService<JumoSession>(),
                sp.GetRequiredService<ILogger<JumoSearchProvider>>()));
        services.AddSingleton<IDownloader>(sp =>
            new JumoDownloader(
                sp.GetRequiredService<JumoSession>(),
                sp.GetRequiredService<IPluginConfig>(),
                sp.GetRequiredService<ILogger<JumoDownloader>>()));

        // The last-resort source: a Chinese Kuwo/NetEase front-end with no
        // ISRC index. It sits at the end of the shipped order, so it is only
        // reached when every ISRC-aware and ordinary fallback had its turn.
        services.AddHttpClient("flacmusic", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromMinutes(15);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        services.AddSingleton(sp => new FlacMusicClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("flacmusic"),
            sp.GetRequiredService<ILogger<FlacMusicClient>>()));
        services.AddSingleton(sp => new FlacMusicSession(
            sp.GetRequiredService<FlacMusicClient>(),
            sp.GetRequiredService<IPluginConfig>(),
            sp.GetRequiredService<ILogger<FlacMusicSession>>(),
            sp.GetRequiredService<IEndpointCatalog>()));
        services.AddSingleton<ISearchProvider>(sp =>
            new FlacMusicSearchProvider(
                sp.GetRequiredService<FlacMusicSession>(),
                sp.GetRequiredService<ILogger<FlacMusicSearchProvider>>()));
        services.AddSingleton<IDownloader>(sp =>
            new FlacMusicDownloader(
                sp.GetRequiredService<FlacMusicSession>(),
                sp.GetRequiredService<ILogger<FlacMusicDownloader>>()));

        // ISRC enrichment for sources that do not provide one (Spotify
        // embed scrape, YouTube, CSV imports): Deezer's public search API
        // needs no account and returns the ISRC of every hit.
        services.AddHttpClient("deezer", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromSeconds(15);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        // ListenBrainz asks clients to identify themselves too.
        services.AddHttpClient("listenbrainz", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromSeconds(20);
        });
        // MusicBrainz is the ISRC fallback when Deezer has no confident
        // match: it asks for a real User-Agent and at most one request per
        // second, both handled by the resolver.
        services.AddHttpClient("musicbrainz", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton(sp => new IsrcResolver(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("deezer"),
            sp.GetRequiredService<ILogger<IsrcResolver>>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("musicbrainz")));

        // Download metadata: the cover art on a source payload and the
        // lyrics from LRCLIB. Both are best effort enrichment; a missing
        // answer never fails a download.
        services.AddHttpClient("coverart", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton(sp => new CoverArtFetcher(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("coverart"),
            sp.GetRequiredService<ILogger<CoverArtFetcher>>()));
        services.AddHttpClient("lrclib", c =>
        {
            // LRCLIB asks clients to identify themselves.
            c.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromSeconds(15);
        });
        services.AddSingleton(sp => new LyricsResolver(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("lrclib"),
            sp.GetRequiredService<ILogger<LyricsResolver>>()));

        services.AddSingleton<IPluginConfig, PluginConfigStore>();
        services.AddSingleton<IDownloaderRegistry, DownloaderRegistry>();

        // Community endpoints are signed data, not code: a manifest update
        // changes hosts and paths without an app release, while the built-in
        // defaults keep every plugin working when the manifest is missing.
        services.AddHttpClient("endpoints", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(
                "MelodyBridge/1.0 (+https://melodybridge.app)");
            c.Timeout = TimeSpan.FromSeconds(12);
        });
        services.AddSingleton(sp => new EndpointCatalog(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("endpoints"),
            sp.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>(),
            sp.GetRequiredService<ILogger<EndpointCatalog>>()));
        services.AddSingleton<IEndpointCatalog>(sp =>
            sp.GetRequiredService<EndpointCatalog>());

        // Version read and update button for the shared yt-dlp binary
        // (YouTube and SoundCloud plugins) on the Plugins page.
        services.AddSingleton(sp => new YtDlpUpdater(
            sp.GetRequiredService<ILogger<YtDlpUpdater>>()));

        // Apple Music: the public web player ships a developer token that
        // public and shared playlists use. The token page and bundle are
        // large, so that client gets its own longer timeout; API calls stay
        // short.
        services.AddHttpClient("applemusic-web", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            c.Timeout = TimeSpan.FromSeconds(90);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        });
        services.AddHttpClient("applemusic", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            c.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddHttpClient("applemusic-page", c =>
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            c.Timeout = TimeSpan.FromSeconds(40);
        });
        services.AddSingleton(sp => new AppleMusicWebTokenProvider(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("applemusic-web"),
            sp.GetRequiredService<ILogger<AppleMusicWebTokenProvider>>()));
        services.AddSingleton(sp => new AppleMusicApiClient(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("applemusic"),
            sp.GetRequiredService<AppleMusicWebTokenProvider>(),
            sp.GetRequiredService<ILogger<AppleMusicApiClient>>()));

        // Source providers (playlists)
        services.AddSingleton<ISourceProvider, YouTubeSourceProvider>();
        services.AddSingleton<ISourceProvider, SpotifySourceProvider>();
        services.AddSingleton<ISourceProvider>(sp =>
            new AppleMusicSourceProvider(
                sp.GetRequiredService<AppleMusicApiClient>(),
                sp.GetRequiredService<ILogger<AppleMusicSourceProvider>>(),
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("applemusic-page")));
        services.AddSingleton<ISourceProvider>(sp =>
            new TidalSourceProvider(
                sp.GetRequiredService<TidalPublicCatalog>(),
                sp.GetRequiredService<IPluginConfig>(),
                sp.GetRequiredService<ILogger<TidalSourceProvider>>()));
        services.AddSingleton<ISourceProvider>(sp =>
            new QobuzSourceProvider(
                sp.GetRequiredService<QobuzClient>(),
                sp.GetRequiredService<QobuzSession>(),
                sp.GetRequiredService<ILogger<QobuzSourceProvider>>()));
        // Public playlist sources: Deezer, SoundCloud sets and
        // ListenBrainz need no account.
        services.AddSingleton<ISourceProvider>(sp =>
            new DeezerSourceProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("deezer"),
                sp.GetRequiredService<ILogger<DeezerSourceProvider>>()));
        services.AddSingleton<ISourceProvider>(sp =>
            new SoundCloudSourceProvider(sp.GetRequiredService<ILogger<SoundCloudSourceProvider>>()));
        services.AddSingleton<ISourceProvider>(sp =>
            new ListenBrainzSourceProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("listenbrainz"),
                sp.GetRequiredService<ILogger<ListenBrainzSourceProvider>>()));

        // Application services. Singleton: the download progress map and
        // the coordinator's run handles must survive page navigations
        // (that is why the progress bar used to vanish between pages).
        // Rolling health per plugin: the waterfall skips providers whose
        // recent attempts kept failing and demotes the shaky ones.
        services.AddSingleton<ProviderHealth>();
        // Login health is separate from reachability: a stale token is a
        // user problem, not a dead service, and the UI marks it red.
        services.AddSingleton<MelodyBridge.Infrastructure.Services.PluginAuthMonitor>();
        services.AddSingleton<IDownloadManager, DownloadManager>();
        // One download slot pool for the whole process: the setting bounds
        // every playlist and manual download together.
        services.AddSingleton<DownloadThrottle>();
        // Applies the file name pattern to files already on disk, on request.
        services.AddSingleton<FileNameRenamer>();
        services.AddSingleton<DownloadCoordinator>();
        services.AddSingleton<IDownloadCoordinator>(sp => sp.GetRequiredService<DownloadCoordinator>());
        // Manual downloads: link metadata through yt-dlp, then the same
        // plugins and manager a playlist track uses.
        services.AddSingleton<IUrlMetadataResolver, YtDlpUrlMetadataResolver>();
        services.AddSingleton<ManualDownloadService>();
        // The auto-sync scheduler starts runs through the Core trigger,
        // so Infrastructure never has to reference Application.
        services.AddSingleton<IDownloadTrigger>(sp => sp.GetRequiredService<DownloadCoordinator>());
        services.AddScoped<SyncEngine>();
        services.AddScoped<ISyncJobRunner, SyncJobRunner>();
        services.AddScoped<AutoPublishService>();
        services.AddSingleton<SyncRuleProfileStore>();
        // Account connections (Spotify/YouTube private + liked imports).
        services.AddSingleton<AccountTokenStore>();
        // Concrete type for the pages, interface for PlaylistStore.
        services.AddSingleton<SpotifyAccountProvider>();
        services.AddSingleton<YouTubeAccountProvider>();
        // The unofficial connection (web session cookie) is opt-in and
        // stays a separate provider: the official one keeps working when
        // Spotify breaks the internal API, and vice versa.
        services.AddSingleton(sp => new SpotifyWebSession(
            SpotifyWebSession.CreateCookielessHttpClient(),
            sp.GetRequiredService<ILogger<SpotifyWebSession>>()));
        services.AddSingleton(sp => new SpotifyUnofficialAccountProvider(
            sp.GetRequiredService<AccountTokenStore>(),
            sp.GetRequiredService<ILogger<SpotifyUnofficialAccountProvider>>(),
            sp.GetRequiredService<IEndpointCatalog>(),
            sp.GetRequiredService<SpotifyWebSession>()));
        services.AddSingleton<IAccountSourceProvider>(sp => sp.GetRequiredService<SpotifyAccountProvider>());
        services.AddSingleton<IAccountSourceProvider>(sp => sp.GetRequiredService<SpotifyUnofficialAccountProvider>());
        services.AddSingleton<IAccountSourceProvider>(sp => sp.GetRequiredService<YouTubeAccountProvider>());
        services.AddSingleton(sp => new AppleMusicAccountProvider(
            sp.GetRequiredService<AccountTokenStore>(),
            sp.GetRequiredService<AppleMusicApiClient>(),
            sp.GetRequiredService<ILogger<AppleMusicAccountProvider>>()));
        services.AddSingleton<IAccountSourceProvider>(sp => sp.GetRequiredService<AppleMusicAccountProvider>());
        services.AddScoped<PlaylistStore>();
        services.AddScoped<FolderBrowser>();
        services.AddSingleton<ArchiveProfileStore>();
        services.AddSingleton<ArchiveCopyService>();
        services.AddSingleton<PlaylistDeletionService>();
        // Playlist covers: one cached file per playlist, served by the app
        // and normalized by the managed ImageSharp path. The default cache
        // lives under the temp folder only for hosts that did not register
        // the real data directory; the server always registers it.
        services.AddHttpClient("playlist-covers", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MelodyBridge/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("image/*");
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.GZip
                | System.Net.DecompressionMethods.Deflate
                | System.Net.DecompressionMethods.Brotli,
        });
        services.AddSingleton<PlaylistCoverStatusStore>();
        services.AddSingleton(sp => new PlaylistCoverStore(
            sp.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>(),
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("playlist-covers"),
            sp.GetService<PlaylistCoverStoreOptions>()
                ?? new PlaylistCoverStoreOptions(
                    Path.Combine(Path.GetTempPath(), "melodybridge-covers")),
            sp.GetRequiredService<PlaylistCoverStatusStore>(),
            sp.GetService<DataChangeTracker>(),
            sp.GetService<ILogger<PlaylistCoverStore>>()));
        services.AddHostedService<PlaylistCoverWarmupService>();
        services.AddSingleton<ArchiveBackfillService>();
        services.AddSingleton<MelodyBridge.Infrastructure.Services.JellyfinLibraryService>();
        services.AddSingleton<MelodyBridge.Infrastructure.Services.DownloadsPlaylistService>();
        services.AddSingleton<MelodyBridge.Infrastructure.Services.DownloadsLibraryService>();
        services.AddSingleton<MelodyBridge.Infrastructure.Services.LikedPlaylistService>();
        services.AddSingleton<MelodyBridge.Infrastructure.Services.LikedFavoritesService>();
        services.AddScoped<MelodyBridge.Infrastructure.Services.PlaylistSourcesService>();
        services.AddSingleton(sp => new MelodyBridge.Infrastructure.Accounts.SpotifyWebWriteClient(
            sp.GetRequiredService<AccountTokenStore>(),
            sp.GetRequiredService<ILogger<MelodyBridge.Infrastructure.Accounts.SpotifyWebWriteClient>>(),
            sp.GetRequiredService<IEndpointCatalog>(),
            sp.GetService<SettingsStore>(),
            sp.GetRequiredService<SpotifyWebSession>()));
        services.AddScoped<MelodyBridge.Infrastructure.Services.SpotifyWriteBackService>();
        services.AddScoped<MelodyBridge.Infrastructure.Services.LikedSongsService>();
        services.AddScoped<MelodyBridge.Infrastructure.Services.LikedSongsMigrationService>();
        // The reader registry is empty until AddMediaServerSyncs adds the
        // Jellyfin and Subsonic readers; the service itself is resolvable
        // for hosts that only call AddMelodyBridge (tests, desktop).
        services.AddSingleton<IMediaServerLibraryReaderFactory>(sp =>
            new MediaServerLibraryReaderFactory(sp.GetServices<IMediaServerLibraryReader>()));
        services.AddScoped<MelodyBridge.Infrastructure.Services.DownloadsCleanupService>();
        services.AddScoped<MelodyBridge.Infrastructure.Services.TwoWaySyncService>();
        services.AddSingleton<AttentionService>();

        // Tasks page registry: loop heartbeats, the SQLite run history,
        // the seven controllable jobs (wrappers around the services
        // above, never reimplementations) and the read-only watcher
        // rows. The attention repair wrapper lives in the Server
        // project (its runner does), registered there as one more
        // IBackgroundTask; this registry tolerates its absence.
        services.AddSingleton<LoopHeartbeatStore>();
        services.AddSingleton<TaskHistoryStore>();
        services.AddSingleton<ITaskRunRecorder>(sp =>
            sp.GetRequiredService<TaskHistoryStore>());
        services.AddSingleton<ITaskRegistry, TaskRegistry>();
        services.AddSingleton<IManualOperationRunner, ManualOperationRunner>();
        services.AddSingleton<IBackgroundTask, LibraryScanTask>();
        services.AddSingleton<IBackgroundTask, DownloadsCleanupTask>();
        services.AddSingleton<IBackgroundTask, TwoWaySyncTask>();
        services.AddSingleton<IBackgroundTask, AutoSyncTask>();
        services.AddSingleton<IBackgroundTask, SpotifyWriteBackTask>();
        services.AddSingleton<IBackgroundTask, FileRenameTask>();
        services.AddSingleton<IBackgroundTask, ArchiveBackfillTask>();
        services.AddSingleton<IBackgroundTask>(sp => new WatcherTask(
            LoopHeartbeatStore.Keys.FileMonitoring, "File system monitoring",
            "Watches scan folders with live monitoring on and rescans a folder when its files change.",
            sp.GetRequiredService<LoopHeartbeatStore>(), TimeSpan.FromSeconds(15), "Every 15 seconds"));
        services.AddSingleton<IBackgroundTask>(sp => new WatcherTask(
            LoopHeartbeatStore.Keys.ScanScheduler, "Scan scheduler",
            "Checks each scan folder schedule every minute and scans folders that are due.",
            sp.GetRequiredService<LoopHeartbeatStore>(), TimeSpan.FromMinutes(1), "Every minute"));
        services.AddSingleton<IBackgroundTask>(sp => new WatcherTask(
            LoopHeartbeatStore.Keys.SyncJobScheduler, "Sync job scheduler",
            "Checks sync job schedules every minute and runs jobs that are due.",
            sp.GetRequiredService<LoopHeartbeatStore>(), TimeSpan.FromMinutes(1), "Every minute"));
        services.AddSingleton<IBackgroundTask>(sp => new WatcherTask(
            LoopHeartbeatStore.Keys.CoverWarmup, "Cover warmup",
            "Caches missing playlist covers once, shortly after startup.",
            sp.GetRequiredService<LoopHeartbeatStore>(), null, "Once at startup"));
        services.AddSingleton<IBackgroundTask>(sp => new WatcherTask(
            LoopHeartbeatStore.Keys.EndpointManifest, "Endpoint manifest updates",
            "Refreshes the signed community endpoint manifest every six hours.",
            sp.GetRequiredService<LoopHeartbeatStore>(), TimeSpan.FromHours(6), "Every 6 hours"));


        // Background services
        services.AddHostedService<EndpointManifestRefresher>();
        services.AddHostedService<AutoSyncBackgroundService>();
        services.AddHostedService<ScanSchedulingBackgroundService>();
        services.AddHostedService<FileSystemMonitoringBackgroundService>();
        services.AddHostedService<SyncJobSchedulingBackgroundService>();
        services.AddHostedService<TwoWaySyncBackgroundService>();
        services.AddHostedService<DownloadsCleanupBackgroundService>();

        // File system monitor
        services.AddSingleton<IFileSystemMonitor, FileSystemMonitor>();

        // App-level settings (Settings page, intro flag, advanced toggles)
        services.AddSingleton<SettingsStore>();

        return services;
    }

    /// <summary>
    /// Registers every media-server sync plugin (Jellyfin, Plex, Navidrome)
    /// and their shared connection settings. Connection values are applied
    /// per sync call, so Settings-page changes apply without a restart.
    /// </summary>
    public static IServiceCollection AddMediaServerSyncs(this IServiceCollection services)
    {
        // Jellyfin: a plain named client; per-call connection from
        // IJellyfinSettings (database first, config fallback).
        services.AddHttpClient(nameof(JellyfinSync));
        services.AddSingleton<ConfigJellyfinSettings>();
        services.AddSingleton<IJellyfinSettings, DbJellyfinSettings>();
        services.AddSingleton(sp =>
        {
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(JellyfinSync));
            var logger = sp.GetRequiredService<ILogger<JellyfinSync>>();
            return new JellyfinSync(http, logger, sp.GetRequiredService<IJellyfinSettings>(),
                sp.GetService<PlaylistCoverStatusStore>());
        });
        services.AddSingleton<IMediaServerSync>(sp =>
            sp.GetRequiredService<JellyfinSync>());
        services.AddSingleton<IMediaServerFavoriteWriter>(sp =>
            sp.GetRequiredService<JellyfinSync>());

        // User picker for the wizard: per-request token, own short-timeout
        // client inside the service, so the sync's BaseAddress mutations
        // never leak into it.
        services.AddSingleton<IMediaServerDirectory, JellyfinUserDirectory>();

        // Sign-in for Jellyfin: playlists belong to a user there, and an
        // API key has no user context, so the wizard signs in and stores the
        // returned session token as the connection credential.
        services.AddHttpClient("jellyfin-login", c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddSingleton(sp => new JellyfinLoginService(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("jellyfin-login"),
            sp.GetRequiredService<ILogger<JellyfinLoginService>>()));

        // Plex: token auth, file-path matching, server:// playlist uris.
        services.AddHttpClient(nameof(PlexSync));
        services.AddSingleton<ConfigPlexSettings>();
        services.AddSingleton<IPlexSettings, DbPlexSettings>();
        services.AddSingleton(sp =>
        {
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(PlexSync));
            return new PlexSync(http, sp.GetRequiredService<ILogger<PlexSync>>(),
                sp.GetRequiredService<IPlexSettings>());
        });
        services.AddSingleton<IMediaServerSync>(sp => sp.GetRequiredService<PlexSync>());
        services.AddSingleton<IMediaServerDirectory, PlexDirectory>();

        // Subsonic (Navidrome, gonic, Airsonic, Ampache, Funkwhale and
        // Nextcloud Music all speak this API): salted-md5 auth, search3
        // lookup, star favorites. The settings keep their historical
        // navidrome_* keys so existing installs stay configured.
        services.AddHttpClient(nameof(SubsonicSync));
        services.AddSingleton<ConfigNavidromeSettings>();
        services.AddSingleton<INavidromeSettings, DbNavidromeSettings>();
        services.AddSingleton(sp =>
        {
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(SubsonicSync));
            return new SubsonicSync(http, sp.GetRequiredService<ILogger<SubsonicSync>>(),
                sp.GetRequiredService<INavidromeSettings>());
        });
        services.AddSingleton<IMediaServerSync>(sp => sp.GetRequiredService<SubsonicSync>());
        services.AddSingleton<IMediaServerFavoriteWriter>(sp =>
            sp.GetRequiredService<SubsonicSync>());
        services.AddSingleton<IMediaServerDirectory, SubsonicDirectory>();

        // 2-way sync readers: favorites, playlists and a scan trigger per
        // protocol. Read-only except for the scan request.
        services.AddHttpClient(nameof(JellyfinLibraryReader), c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<IMediaServerLibraryReader>(sp =>
            new JellyfinLibraryReader(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(JellyfinLibraryReader)),
                sp.GetRequiredService<ILogger<JellyfinLibraryReader>>()));
        services.AddHttpClient(nameof(SubsonicLibraryReader), c => c.Timeout = TimeSpan.FromSeconds(30));
        services.AddSingleton<IMediaServerLibraryReader>(sp =>
            new SubsonicLibraryReader(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(SubsonicLibraryReader)),
                sp.GetRequiredService<ILogger<SubsonicLibraryReader>>()));

        // Kind-based directory lookup: three directories are registered and
        // a single IMediaServerDirectory resolve would silently return the
        // last one, so every kind-based lookup goes through this factory.
        services.AddSingleton<IMediaServerDirectoryFactory>(sp =>
            new MediaServerDirectoryFactory(sp.GetServices<IMediaServerDirectory>()));
        return services;
    }
}
