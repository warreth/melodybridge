using MelodyBridge.Application;
using MelodyBridge.Core.Logging;
using MelodyBridge.Infrastructure.Data;
using MelodyBridge.Infrastructure.Cloudflare;
using MelodyBridge.Infrastructure.Services;
using MelodyBridge.Server.Logging;
using MelodyBridge.Server.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Serve Blazor scoped CSS (MelodyBridge.Server.styles.css) even when
// running a Release build directly from bin/ without dotnet publish.
if (File.Exists(Path.Combine(AppContext.BaseDirectory, "MelodyBridge.Server.staticwebassets.runtime.json")))
{
    builder.WebHost.UseStaticWebAssets();
}

// Add services
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.MimeTypes = Microsoft.AspNetCore.ResponseCompression.ResponseCompressionDefaults.MimeTypes
        .Concat(new[] { "image/svg+xml", "application/octet-stream" });
});
builder.Services.AddControllers();
// Nothing resolves a bare HttpClient: every caller uses named clients
// (AddHttpClient) or builds its own for accounts. If something starts
// calling the app itself, give it a named client with this BaseAddress
// instead of a per-scope socket consumer nobody disposes.

// Register DB context (SQLite). Default Timeout is the busy_timeout:
// boot runs migrations while background services open their own
// connections, and WAL plus a wait window absorbs the overlap instead
// of logging "error using the connection" and dropping the query.
// MELODYBRIDGE_DB moves the file for Docker, where /app holds the
// application and writable state lives under a mounted /app/state.
var dbFile = Environment.GetEnvironmentVariable("MELODYBRIDGE_DB") ?? "melodybridge.db";
var dataDirectory = Path.GetDirectoryName(Path.GetFullPath(dbFile))
    ?? Directory.GetCurrentDirectory();
builder.Services.AddSingleton(new PlaylistCoverStoreOptions(
    Path.Combine(dataDirectory, "covers")));
// Read before the database layer creates the file: a missing file is a
// first install, an existing one is an upgrade (the what's-new dialog
// only applies to the latter).
var databaseExistedAtStartup = File.Exists(dbFile);
builder.Services.AddSingleton(
    new MelodyBridge.Server.Services.InstallState(databaseExistedAtStartup));
builder.Services.AddPooledDbContextFactory<MelodyBridgeDbContext>(options =>
    options
        .UseSqlite($"Data Source={dbFile};Default Timeout={SqliteDatabase.BusyTimeoutSeconds}")
        .AddInterceptors(new SqlitePragmaInterceptor()));
builder.Services.AddScoped<MelodyBridgeDbContext>(sp =>
    sp.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>().CreateDbContext());

// ── Unified logging ──────────────────────────────────────
// Singleton log collector shared by all components
var logCollector = new LogCollector(maxEntries: 1000);
builder.Services.AddSingleton<ILogCollector>(logCollector);
builder.Services.AddSingleton<LogExporter>();
builder.Services.AddSingleton<LogsViewState>();

// Bridge the standard ILogger<T> pipeline into the log collector
// so providers, services, and controllers share the Logs page buffer
builder.Logging.AddLogCollector(logCollector);

// Register all MelodyBridge services
builder.Services.AddMelodyBridge();
builder.Services.AddSingleton<MelodyBridge.Server.Services.UiModeService>();
builder.Services.AddMediaServerSyncs();
// External API: the persistent job queue and track request service.
builder.Services.AddSingleton<MelodyBridge.Application.Services.ApiJobQueue>();
builder.Services.AddScoped<MelodyBridge.Application.Services.ApiTrackService>();
builder.Services.AddSingleton<MelodyBridge.Infrastructure.Services.LibraryHygieneAuditService>();
builder.Services.AddHostedService<MelodyBridge.Application.Services.ApiJobWorker>();

// Update check: dedicated client because GitHub requires a User-Agent
// header and we never want to share the app's own BaseAddress client.
builder.Services.AddHttpClient("github", c =>
{
    c.Timeout = TimeSpan.FromSeconds(15);
});
builder.Services.AddSingleton(sp =>
    new UpdateCheckService(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("github")));
builder.Services.AddSingleton<MelodyBridge.Server.Services.UpdateService>();
builder.Services.AddHostedService<MelodyBridge.Server.Services.UpdateWatchService>();

// Toasts: singleton so events raised anywhere reach the one layout.
builder.Services.AddSingleton(new MelodyBridge.Server.Services.NotificationService());
builder.Services.AddScoped<MelodyBridge.Server.Services.AttentionActions>();
builder.Services.AddScoped<MelodyBridge.Server.Services.IAttentionActions>(
    sp => sp.GetRequiredService<MelodyBridge.Server.Services.AttentionActions>());
builder.Services.AddSingleton<MelodyBridge.Server.Services.AttentionRepairService>();
builder.Services.AddSingleton<MelodyBridge.Server.Services.IAttentionRepairRunner>(
    sp => sp.GetRequiredService<MelodyBridge.Server.Services.AttentionRepairService>());
builder.Services.AddHostedService<MelodyBridge.Server.Services.ToastObserverService>();
// Asks the media servers how they are in the background, so the dashboard
// never has to wait for a server that does not answer.
builder.Services.AddHostedService<MelodyBridge.Server.Services.MediaServerStatusWatcher>();
// Watch the subscription plugins' logins even when nobody has the
// Plugins page open, so an expired token reaches the user as a toast and
// a persistent mark instead of a silent "no source" miss.
builder.Services.AddHostedService<MelodyBridge.Server.Services.PluginAuthWatchService>();

// Tasks page: the attention repair wrapper (its runner lives here) and
// the read-only rows for this project's three watcher loops. The other
// tasks and watchers are registered in AddMelodyBridge.
builder.Services.AddSingleton<MelodyBridge.Application.Services.Tasks.IBackgroundTask,
    MelodyBridge.Server.Services.AttentionRepairTask>();
builder.Services.AddSingleton<MelodyBridge.Application.Services.Tasks.IBackgroundTask>(sp =>
    new MelodyBridge.Application.Services.Tasks.WatcherTask(
        MelodyBridge.Infrastructure.Services.LoopHeartbeatStore.Keys.UpdateWatch,
        "Update watch",
        "Checks for a newer MelodyBridge release once a day.",
        sp.GetRequiredService<MelodyBridge.Infrastructure.Services.LoopHeartbeatStore>(),
        TimeSpan.FromHours(24), "Daily"));
builder.Services.AddSingleton<MelodyBridge.Application.Services.Tasks.IBackgroundTask>(sp =>
    new MelodyBridge.Application.Services.Tasks.WatcherTask(
        MelodyBridge.Infrastructure.Services.LoopHeartbeatStore.Keys.MediaServerStatus,
        "Media server status",
        "Asks each media server how it is every minute, so pages never wait on a slow server.",
        sp.GetRequiredService<MelodyBridge.Infrastructure.Services.LoopHeartbeatStore>(),
        TimeSpan.FromMinutes(1), "Every minute"));
builder.Services.AddSingleton<MelodyBridge.Application.Services.Tasks.IBackgroundTask>(sp =>
    new MelodyBridge.Application.Services.Tasks.WatcherTask(
        MelodyBridge.Infrastructure.Services.LoopHeartbeatStore.Keys.PluginAuth,
        "Plugin login watch",
        "Probes subscription plugin logins every five minutes and reports problems.",
        sp.GetRequiredService<MelodyBridge.Infrastructure.Services.LoopHeartbeatStore>(),
        TimeSpan.FromMinutes(5), "Every 5 minutes"));

// ntfy push: best effort, own client with a short timeout so a dead
// topic can never stall a notification sweep.
builder.Services.AddHttpClient("ntfy", c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<MelodyBridge.Server.Services.NtfyNotifier>();

// Serious background failures (auto-sync, scans, crashed runs) reach the
// toasts and ntfy through this sink.
builder.Services.AddSingleton<MelodyBridge.Core.IBackgroundFailureSink,
    MelodyBridge.Server.Services.BackgroundFailureSink>();


// Data Protection: keys live in the default container location, no volume needed.
// Existing Blazor circuits invalidate on restart, which is fine for a personal app.
builder.Services.AddDataProtection()
    .SetApplicationName("MelodyBridge");

var app = builder.Build();

// A database import is applied here, before the first connection opens.
// Replacing a live database while connections are open leaves the old
// write-ahead log behind, and the next connection replays it over the
// restored file: the imported rows disappear and the old ones come back.
// The swap runs first, on a database nobody has open yet.
var restore = app.Services.GetRequiredService<DatabaseRestore>().Apply(dbFile, app.Logger);
if (restore.Applied)
    app.Logger.LogInformation(
        "Database import applied; the previous database is parked at {Path}", restore.ParkedPath);
else if (restore.Error is { Length: > 0 } error)
    app.Logger.LogError("Database import not applied: {Error}", error);

// WAL is what lets the UI read a large playlist while a download run
// writes track status. Without it the default rollback journal makes the
// two wait for each other, and a write can time out with "database is
// locked". The mode is stored in the database file, so this one call
// covers every connection for the rest of the app's life.
var journalMode = await SqliteDatabase.EnableWalAsync(dbFile);
if (string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
    app.Logger.LogInformation("SQLite journal mode: WAL");
else
    app.Logger.LogWarning(
        "SQLite journal mode is {Mode}, not WAL; concurrent reads and writes can block each other",
        journalMode);

// Ensure database is created with all entities before anything reads it,
// then upgrade pre-existing databases in place (added columns, ...).
using (var scope = app.Services.CreateScope())
{
    var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>();
    using var db = dbFactory.CreateDbContext();
    db.Database.EnsureCreated();
    await SchemaPatcher.PatchAsync(db);

    // Stale-claim recovery: a track claimed "in_progress" by a run that
    // died (crash, hard shutdown) can never be claimed again. Nothing can
    // be in flight at startup, so every stale claim goes back to pending.
    var stale = db.Tracks
        .Where(t => t.DownloadStatus == "in_progress")
        .ExecuteUpdate(s => s.SetProperty(t => t.DownloadStatus, "pending"));
    if (stale > 0)
        app.Logger.LogInformation("Reset {Count} stale in-progress download claim(s) to pending", stale);

    // Archive roots are folders the app writes to, so the Library lists
    // them as scan locations. Doing it here also covers profiles that were
    // configured before the automatic registration existed.
    await ScanLocations.EnsureConfiguredRootsAsync(db);
    await db.SaveChangesAsync();
}

// A headless install (the live E2E harness, a container with no browser
// visit) can point the music root at a prepared folder. An existing
// database setting always wins, so this only seeds a fresh install.
if (Environment.GetEnvironmentVariable("MELODYBRIDGE_MUSIC_PATH") is { Length: > 0 } musicRoot)
{
    var settings = app.Services.GetRequiredService<SettingsStore>();
    var configured = await settings.GetAsync("music_path", "", CancellationToken.None);
    if (string.IsNullOrWhiteSpace(configured))
    {
        var fullPath = Path.GetFullPath(musicRoot);
        Directory.CreateDirectory(fullPath);
        await settings.SetAsync("music_path", fullPath, CancellationToken.None);
        app.Logger.LogInformation("Music root seeded from MELODYBRIDGE_MUSIC_PATH: {Path}", fullPath);
    }
}

// The built-in Downloads playlist exists before any page or poll asks for
// it. A crash-interrupted API job becomes failed, not queued forever.
{
    var downloads = app.Services.GetRequiredService<DownloadsPlaylistService>();
    await downloads.EnsureAsync();
    var liked = app.Services.GetRequiredService<LikedPlaylistService>();
    await liked.EnsureAsync();
    var staleJobs = await MelodyBridge.Application.Services.ApiTrackService.CleanupStaleAsync(
        app.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>());
    if (staleJobs > 0)
        app.Logger.LogInformation(
            "Marked {Count} interrupted API job(s) as failed", staleJobs);
}

// A database from v1.14.0 or earlier did not know about 2-way polling.
// Do not start adding or downloading server items until the user turns it
// on, either globally or for one playlist.
await DownloadsPlaylistService.ApplyUpgradeDefaultsAsync(
    app.Services.GetRequiredService<SettingsStore>(), databaseExistedAtStartup);

// Drain any downloads cleanup deletions interrupted mid-flight before
// library reconciliation scans the same folders.
{
    await using var checkDb = app.Services
        .GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>()
        .CreateDbContext();
    var hasDeleting = await checkDb.Tracks.AsNoTracking()
        .AnyAsync(t => t.DownloadStatus == "deleting");
    if (hasDeleting)
    {
        var downloadsCleanup = app.Services.GetRequiredService<DownloadsCleanupService>();
        await downloadsCleanup.RunAsync();
    }
}

// Reconcile playlist tracks with files on disk: relink what still
// exists, queue re-downloads for what vanished while the app was down.
{
    var reconciler = app.Services.GetRequiredService<MelodyBridge.Infrastructure.Scanning.LibraryReconciler>();
    await reconciler.ReconcileAllAsync();
}

// Check configured storage permissions and hardlink capability across
// mounts without blocking startup if a folder is misconfigured.
{
    var preflight = app.Services.GetRequiredService<MelodyBridge.Infrastructure.Services.StartupPreflightService>();
    await preflight.RunAsync();
}

// App settings the stores read at runtime. The database overrides
// appsettings so the Settings page wins.
using (var db = app.Services.GetRequiredService<IDbContextFactory<MelodyBridgeDbContext>>()
           .CreateDbContext())
{
    var savedSpectrum = db.DownloaderSettings.FirstOrDefault(s => s.Key == "spectrum_mode")?.Value
                        ?? app.Configuration["SpectrumAnalysis:Mode"];
    var savedGap = db.DownloaderSettings.FirstOrDefault(s => s.Key == "spectrum_class_gap")?.Value;
    var savedToleranceSeconds = db.DownloaderSettings.FirstOrDefault(s => s.Key == "quality_length_tolerance_seconds")?.Value;
    var savedTolerancePercent = db.DownloaderSettings.FirstOrDefault(s => s.Key == "quality_length_tolerance_percent")?.Value;
    var verification = MelodyBridge.Infrastructure.Audio.VerificationOptions.FromSettings(
        savedSpectrum, savedGap, savedToleranceSeconds, savedTolerancePercent);
    PlaylistStore.Verification = () => verification;

    FlareSolverrSolver.Url = db.DownloaderSettings.FirstOrDefault(s => s.Key == "flaresolverr_url")?.Value
                             ?? app.Configuration["FlareSolverr:Url"] ?? "auto";

    // Optional Spotify web cookie for fallback scraping: a database
    // setting on the Network tab, no environment variable needed.
    MelodyBridge.Infrastructure.Services.SpotifySourceProvider.WebCookie =
        db.DownloaderSettings.FirstOrDefault(s => s.Key == "spotify_cookie")?.Value;

    // EF command logs are off unless the user asked for them (Advanced page)
    // or explicitly set MB_LOG_DB=1 in the environment.
    var dbLogSetting = db.DownloaderSettings
        .FirstOrDefault(s => s.Key == MelodyBridge.Server.Services.DatabaseLogSwitch.SettingKey)?.Value;
    if (dbLogSetting is not null)
        MelodyBridge.Server.Services.DatabaseLogSwitch.Set(dbLogSetting is "true");
}

// Configure pipeline
// API errors stay JSON, also in Development where the browser routes use
// the developer exception page.
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/api"),
    api => api.UseExceptionHandler(errorApp => errorApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new { error = "internal server error" });
    })));
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseResponseCompression();
// The status-page rewrite is for browser routes. An API call must keep its
// own 401/404/500 status and body instead of being turned into an HTML page.
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/api"),
    branch => branch.UseStatusCodePagesWithReExecute("/not-found"));
// HTTPS redirection only makes sense when the app itself has an HTTPS
// listener (a direct certificate setup). Behind a reverse proxy the
// container speaks HTTP only: the middleware would log "Failed to
// determine the https port" on every start and can never redirect, so
// the proxy owns that redirect there.
if (HasHttpsEndpoint(app.Configuration))
{
    app.UseHttpsRedirection();
}
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        // A day is short enough that an upgrade is picked up without a hard
        // refresh, and long enough that a visit does not refetch the sheet.
        context.Context.Response.Headers.CacheControl = "public,max-age=86400";
    },
});

app.MapBlazorHub();
app.MapControllers();

// The playlist cover endpoint serves only the normalized cache file. Cards
// and the detail header use it with a version query; source URLs never reach
// the browser.
app.MapGet("/api/playlists/{id}/cover", async (
    string id, PlaylistCoverStore covers, HttpContext context,
    CancellationToken ct) =>
{
    var bytes = await covers.ReadActiveAsync(id, ct);
    if (bytes is null) return Results.NotFound();
    context.Response.Headers.CacheControl = "private,max-age=300";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    return Results.File(bytes, "image/jpeg");
});

// ── Log export endpoint ──────────────────────────────────
app.MapGet("/api/logs/export", (LogExporter exporter) =>
{
    var bytes = exporter.ExportToBytes();
    return Results.File(
        bytes,
        "text/plain; charset=utf-8",
        $"melodybridge-logs-{DateTime.UtcNow:yyyy-MM-dd-HHmmss}.txt");
});

app.MapFallback("/api/{**path}", ApiFallback);
app.MapFallback("/api", ApiFallback);
app.MapFallbackToPage("/_Host");

app.Run();

static async Task ApiFallback(HttpContext context)
{
    if (IsKnownApiPath(context.Request.Path))
    {
        context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
        context.Response.Headers.Allow = "GET, POST, PUT";
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new { error = "method not allowed" });
        return;
    }
    context.Response.StatusCode = StatusCodes.Status404NotFound;
    context.Response.ContentType = "application/json";
    await context.Response.WriteAsJsonAsync(new { error = "not found" });
}

static bool IsKnownApiPath(PathString path)
{
    var value = path.Value?.TrimEnd('/') ?? string.Empty;
    return value.Equals("/api/logs/export", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/health", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/playlists", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/tracks/request", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/tracks/jobs", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/downloads/status", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/requests/status", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/downloads-playlist/settings", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/liked-playlist/settings", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/maintenance/two-way-sync", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/maintenance/downloads-cleanup", StringComparison.OrdinalIgnoreCase)
        || value.Equals("/api/v1/maintenance/jellyfin-sync", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("/api/v1/tracks/status/", StringComparison.OrdinalIgnoreCase)
        || (value.StartsWith("/api/v1/playlists/", StringComparison.OrdinalIgnoreCase)
            && value.EndsWith("/jellyfin", StringComparison.OrdinalIgnoreCase))
        || (value.StartsWith("/api/playlists/", StringComparison.OrdinalIgnoreCase)
            && value.EndsWith("/cover", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// True when configuration adds an HTTPS listener: the URLS setting
/// (ASPNETCORE_URLS / URLS / appsettings) or a Kestrel endpoint.
/// </summary>
static bool HasHttpsEndpoint(IConfiguration configuration)
{
    if ((configuration["urls"] ?? configuration["ASPNETCORE_URLS"] ?? string.Empty)
        .Contains("https://", StringComparison.OrdinalIgnoreCase))
    {
        return true;
    }

    return configuration.GetSection("Kestrel:Endpoints").GetChildren()
        .Any(endpoint => endpoint["Url"] is { } url
            && url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
}

public partial class Program { }
