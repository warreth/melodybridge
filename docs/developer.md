# Developer guide

This document explains the architecture, plugin interfaces, DI setup, and
testing practices for MelodyBridge.

## Architecture overview

The solution follows a clean layered architecture:

```
MelodyBridge.Core              : Interfaces, contracts, enums, models (no dependencies)
       ↕
MelodyBridge.Infrastructure    : Implementations: downloaders, scanners, taggers, media servers
       ↕
MelodyBridge.Application       : Orchestration: SyncEngine, DownloadManager, DI extension methods
       ↕
MelodyBridge.Server            : ASP.NET Blazor web UI + REST API controllers
MelodyBridge.UI.Components     : Shared Blazor components
       ↕
MelodyBridge.Tests             : NUnit test suite targeting all layers
```

### Project dependencies

| Project | References |
|---|---|
| Core | *(none)* |
| Infrastructure | Core |
| Application | Core, Infrastructure |
| Server | Core, Application, Infrastructure, UI.Components |
| Tests | Core, Infrastructure, Application, Server |

The optional Photino desktop wrapper lives in
[warreth/melodybridge-desktop](https://github.com/warreth/melodybridge-desktop),
outside this solution.

### Styling the UI

The whole UI draws from one stylesheet, `MelodyBridge.Server/wwwroot/app.css`, plus
a small `.razor.css` file next to a component for its own layout. That sheet is
modular: every block sits under a section comment and holds one concern.

- **Tokens** in `MelodyBridge.Server/wwwroot/css/melody-tokens.css` (and synced via `scripts/sync-shared-ui.sh` with `SHARED_UI_SHA256`) carry every color, radius, shadow, and all nine shared accent palettes (`teal`, `cyan`, `blue`, `green`, `violet`, `rose`, `orange`, `amber`, `slate`). Use them, never a raw color, so theme and accent switching keep working across MelodyBridge and MelodyBrain.
- **Library tools**: Default paths, the unified Jellyfin playlist matrix (with per-playlist `JellyfinSourceArchiveProfileId` selection), and the read-only `LibraryHygieneAuditService` live on the Library page. Automation callers such as MelodyBrain trigger managed folder and Jellyfin refreshes via `POST /api/v1/maintenance/jellyfin-sync` and read or update per-playlist Jellyfin settings via `GET/PUT /api/v1/playlists/{id}/jellyfin`.
- **Cards**: `.panel-card` is a flat card for content and status, `.settings-card`
  is the raised surface for anything that holds settings (the Settings tabs, the
  plugin panel, the playlist options, the Advanced page, the job wizard). A
  settings card sits above the page and carries `--shadow-raised`, so it reads as
  its own block instead of blending into the background.
- **Inside a card**: `.settings-section` groups related fields behind an eyebrow,
  `.field` or the `.form-grid label` pattern lays out one field (label, control,
  `.field-hint` note), `.hint-box` is a note, `.toggle-row` and
  `.toggle-switch.wide` are switch rows, `.flex-actions` (with `.end` when it
  closes a form) holds buttons.
- **Page styles stay small**: a `.razor.css` may place its own blocks, but a
  surface, a field or a button always comes from the shared sheet. Inline styles
  are only for values the server computes, like a progress width.
- **Contrast**: body text and every status color hit 4.5:1 against both the page
  background and the tinted surface it sits on. `--muted-2` is the small print
  color and is checked against `--surface-2`, not only against `--bg`.
- **Motion**: spinners and progress bars report work, so they keep moving.
  Everything else holds still under `prefers-reduced-motion: reduce`, and a new
  scoped animation adds its own block for that query.
- **Touch**: buttons and switches reach 44px under `@media (pointer: coarse)`.
  The desktop rows stay dense because a mouse does not need the larger target.

The look is a dark-first control room for a self-hosted library: one teal
accent on a near-black surface, a raised card for anything that holds settings,
and status color only where a row actually needs a verdict. That is the stated
direction this app is held to, so a change that adds a second accent, a
decorative gradient or a glow is out of character rather than a matter of taste.

### The data flow

```
Spotify playlist URL
   → SpotifySourceProvider (embed page scraping, no API key)
   → PlaylistStore (SQLite snapshot, deterministic MelodyIds, sync modes)
   → DownloadMissingAsync → IsrcResolver (Deezer) → DownloadManager waterfall
   → MP3 file + title/artist tags + MELODY_ID written by the manager
   → post-download verification: broken files fail, doubtful files flag
   → LibraryScanner (reads tags, keeps DB current as files move)
   → SyncJobRunner → M3uGenerator (#EXTINF) or IMediaServerSync (Jellyfin, Plex, Subsonic)

The MELODY_ID in the file is the source of truth and the database is a
cache over it: a file replaced at a remembered path by one carrying
another MELODY_ID clears that row in the scan (the row goes back to
pending), because the path alone no longer proves the song. ISRC is the
matching signal: see ISRC below.
```

## Core interfaces

### `IDownloader`: download plugins

```csharp
public interface IDownloader
{
    string Id { get; }
    string Name { get; }
    string Description => string.Empty;
    PluginCapabilities Capabilities { get; }   // required, no default
    DownloaderSearchInfo SearchInfo => ...;    // provider, own search or URL only
    bool FallbackOnly => false;                // keeps a last-resort source last
    Task<bool> IsAvailableAsync(CancellationToken ct = default);
    // Third-party self-search only; provider-backed plugins keep the default.
    Task<DownloaderSearchHit?> SearchAsync(
        TrackQuery query, CancellationToken ct = default)
        => Task.FromResult<DownloaderSearchHit?>(null);
    Task<DownloaderDownloadResult> DownloadAsync(
        string sourceUrl, string outputDirectory, string? melodyId,
        DownloadQuality? quality = null, CancellationToken ct = default);
}
```

`TrackQuery` is one record carrying everything a plugin may search on:
artist, title, quality, the playlist's advertised duration and the ISRC
when known. A record instead of a widening parameter list, so the next
matching signal is one property, not another signature change. Search
providers rank their candidates with `SearchRanker.Rank`: title/artist
similarity plus duration proximity, gross mismatches (a 30s preview for a
4-minute track) are dropped, and candidates that add an unrequested modifier
(karaoke, cover, remix, live cut) are never offered at all. The runner-ups
travel along in `DownloaderSearchHit.Alternatives` so a dead first choice
(deleted video, geo-block) does not lose the source. `DownloadManager`
re-checks every candidate before spending bytes.

Providers whose catalogue indexes ISRCs use it as the strongest signal.
Qobuz, Deezer and Jumo search the code itself, and Qobuz, Deezer, Jumo, Tidal
and Monochrome accept a hit carrying the exact code even when the catalogue
spells the title differently (the length is still checked). YouTube,
SoundCloud and Archive.org do not index ISRCs and ignore the field.

### `ISearchProvider`: the URL resolver

A source can delegate searching to a provider instead of carrying its own
catalogue logic. The interface lives next to `IDownloader` in Core:

```csharp
public interface ISearchProvider
{
    string Id { get; }
    string Name { get; }
    string Description { get; }
    SearchData Data { get; }                       // ISRC, text, URL, length
    IReadOnlyList<SearchProviderTarget> Targets { get; }
    int Priority { get; }                          // tie-break, higher wins
    SearchTier Tier => SearchTier.Official;
    bool IsLegacy => false;                        // true for an adapter
    Task<DownloaderSearchHit?> SearchAsync(
        string downloaderId, TrackQuery query, CancellationToken ct = default);
}
```

`DownloaderSearchInfo` declares the source's route. `Self` means the source
searches its own catalogue with the listed data, `Provider` means a provider
must resolve the URL, and `None` means direct URLs only. Every built-in source
is `Provider`: the five self-search sources have their own providers too, and
their downloaders only download a URL. `Self` remains for third-party plugins
that still search inside the downloader; they must declare it explicitly,
because the interface default is URL-only. `FallbackOnly` keeps a source behind
every ordinary source in the quality router, whatever its capabilities say.

`SearchProviderRegistry` is the router. The waterfall and the manual source
picker both call it instead of `IDownloader.SearchAsync` directly. It uses a
provider for `Provider` sources, the source's own search for `Self` sources,
and nothing for `None`. No built-in source takes the `Self` path. A provider
that throws or times out is a miss, never a crash. The Plugins page renders the
same metadata in `SearchProviderPanel`, so the map cannot drift from the
routing rules.

The router validates its wiring. Duplicate provider ids and a provider that
lists the same target twice throw at startup. A target that names no
registered source, or a provider with no targets, becomes a
`ValidationIssues` entry and is shown on the Plugins page instead of failing
the app. When several providers can serve a source, the target priority is
the first tie-breaker, then the provider priority, then the name. Higher
wins. The single-source search (the waterfall's route) tries those providers
in that order and moves on after a miss, so a missing Qobuz token still lets
Jumo answer for the Jumo downloader.

Each target also carries a `SearchTier`: `Official`, `Ripper`,
`UnofficialCatalog` or `SelfSearch`. `ProviderFirstOrder()` turns the target
matrix into one rank per downloader: official targets first, then Lucida on
their URLs, then the unofficial catalogues. Self-search targets get no rank,
so those sources keep the user's order after the ranked ones. `DownloadManager`
applies that rank after its fallback, controlled-quality and health ordering,
so a degraded official source still loses to a healthy one. The `search_official_first` setting (Prefer official
sources on the Advanced page) defaults on; turning it off restores the pure
source order.

Every built-in source is provider-backed. Most provider classes live in
`MelodyBridge.Infrastructure/SearchProviders/`: `QobuzSearchProvider`,
`DeemixSearchProvider`, `JumoSearchProvider`, `MonochromeSearchProvider`,
`ArchiveOrgSearchProvider`, `FlacMusicSearchProvider`, `SlskdSearchProvider`,
`SoundCloudSearchProvider` and `YtDlpSearchProvider`. Each owns the query to
URL step and the ranking; the downloader keeps the download. Tidal's provider
lives with its client in `Infrastructure/Tidal/`. The five self-search
providers (`archiveorg`, `flacmusic`, `slskd`, `soundcloud`, `ytdlp`) declare
`SearchTier.SelfSearch`, so the official-first order leaves them where the user
put them.

Lucida deliberately has no provider. It consumes the official Qobuz, Tidal and
Deezer URLs that those providers already resolved, so `LucidaSearchProvider` is
not registered; the class stays for an optional deep search, not the default
route. The Qobuz provider maps its own album and track ids to a `jumo:` URL for
Jumo (a Qobuz front-end), so a Qobuz token can feed both the Qobuz downloader
and Jumo without a second catalogue search. The Jumo provider remains the
fallback for installs without a Qobuz token. Monochrome has its own snowflake
ids, so it keeps its provider; it asks for the ISRC first when the query has
one and falls back to the text search.

Where the search and the download share mutable state, a session class owns
it so both sides see the same value: `QobuzSession` (token, tool config, auth
verdict), `JumoSession` (client, region cache, availability) and
`LucidaSession` (challenge solver, send with refresh, availability),
`FlacMusicSession` (base URL, platform setting, health) and `SlskdSession`
(API key, base URL, JSON plumbing, downloads folder). Deezer and Monochrome
had no shared state and need only their client and a base URL.
The provider and the downloader are registered as singletons over the same
session, so a token rejection or a throttled search updates the plugin card
immediately.

`LegacyDownloaderSearchProvider` remains as the safety net for a third-party
plugin that declares `Provider` search without one. The registry creates the
adapter only when no explicit provider targets the source, and the panel marks
it `legacy`. It is not used by any built-in source.

To add a provider: put the class in `SearchProviders/`, reuse the source's
existing client (and add a session when token, region or solver state is
shared), register it as `ISearchProvider`, point the downloader's
`SearchInfo` at `ViaProvider` with the data it reads, and test the request
order and the ranking next to the provider. Leave the adapter alone unless the
source genuinely still owns its search.

The built-in `TidalPublicCatalog` gets a short-lived token from the public
Rhythmax token worker, searches Tidal v1 by ISRC with `/tracks?isrc=...`, and
falls back to `/search/tracks`. `TidalSearchProvider` targets `tidal` (the
user's tiddl download), `rhythmax` (the public hifi download) and `lucida`
(the community ripper), so the catalogue lookup happens once and the three
download sources only need a URL.
The provider caches successful answers for five minutes; a rate limit or a
token rejection is reported as a miss and left uncached.

`FallbackOnly` is used by `FlacMusicDownloader`. The flac.music.hi.cn source
has no ISRC index and the site's 128 kbps tier sometimes serves AAC, so it is
the last resort even for a Lossless request. `FlacMusicSearchProvider` owns
its title search, and its `SearchInfo` is `Provider` with text data; the
Plugins page marks it as a fallback.

`PluginCapabilities` is the plugin's honest manifest: every quality level it
can deliver (container, the bitrate band it arrives in, whether the content is
really lossless) and, per level, whether the plugin can be *asked* for it or
merely hands back what the service decides. It has no default implementation,
so a plugin that does not declare its limits does not compile. The router
filters on this data before any network call and orders the survivors: with
**No filter** the user's Plugins-page order is the order, and with a
constrained request the plugins that control the quality run before the ones
that only report what may arrive. No plugin name, no priority table and no
magic band is involved. A non-strict playlist also walks
`QualityLadder.Build`: the request first, then the best declared level per
other container, stepping down until a source delivers (`DownloadManager`
takes a `DownloadFallback` policy for this); the request's cap is never
exceeded.

Plugins do not write the MELODY_ID tag themselves. `DownloadManager`
writes it once for every plugin after the file passes the quality band;
a plugin's tagging code only handles its own metadata.

Presentation metadata lives on the plugin, not in the page: `IconName` is a
name from the shared inline icon set, `GuideUrl` points at a setup page, and
`Notes` carries the short capability one-liners. All three have defaults on
`IDownloader`, so a new plugin renders without touching `Plugins.razor`.

A plugin that owns a login implements `IPluginAuthStatusProvider` and keeps
`AuthStatus` current (valid, missing, expired, rejected, blocked or plan
restricted). The default interface member rule applies here too: the property
and its setter live on `CliToolDownloader`, not on the three subclasses. The
`PluginAuthMonitor` singleton is the app-wide register of problems; the
waterfall, the Plugins page and the periodic `PluginAuthWatchService` feed it,
and the sidebar mark, the warning banner and the toast read it. A missing login
is not a red alert, only a login that stopped working is. `AuthStatus` is
separate from `IsAvailableAsync` because a dead service and a stale token need
different words and a different fix. Its optional `Account`, `Plan`, `Tier` and
`ExpiresAtUtc` fields are what the card shows for a working login. Settings that
change a login call `IPluginAvailabilityRefresh.RefreshAvailability` so the
save is probed for real, and the Plugins page probes in parallel with a short
budget per plugin.

The media server status probe answers a different question: is this server
reachable, and as whom. `IMediaServerStatusProbe.SnapshotAsync` waits for the
answer, and `CurrentAsync` does not: it returns the last answer, or the known
servers in a `Checking` state, and the probe runs in the background. The
dashboard uses the second one and redraws the connection rows when the probe
raises `Changed`, so a page load never waits for a server that does not
answer. `MediaServerStatusWatcher` keeps the answer warm in the background.

Qobuz needs two payload quirks in mind: some catalogue answers arrive gzipped
even when the request did not ask for it, and `maximum_sampling_rate` is in kHz
as a decimal (`44.1`). `QobuzClient.ReadBodyAsync` decodes the body and the
parser accepts both kHz and Hz.

"Retry elsewhere" reads `DownloadManager.LastAttemptedPluginId` and stores it as
the track's one-shot `AvoidPluginId`, so the same failing provider is left out
of that retry. The sidebar activity chip is `DownloadActivitySummary.From`, a
pure formatter. Log areas and sources are `LogAreas` and `LogSources`;
`LogCorrelation` stamps entries with the track group the Logs page can group by.
`NotificationService` keeps active toasts and the bell list separately. Routine
success, info and problem toasts fade after their time and are not kept: the
bell is reserved for important entries (`Important`, with an optional `Key`)
such as plugin login problems, failed sync jobs, background failures and
updates. An important entry stays until the user dismisses it or the owning
condition calls `Resolve(key)`. A repeated key replaces the entry instead of
stacking, and `UnreadCount` only counts important entries. The layout renders
important rows first and never puts routine toast history in the bell.

The store itself is a facade. The implementation lives in four services next to
it: `PlaylistQueries` (reads, lifecycle, settings and the two maintenance
passes), `PlaylistSnapshots` (source fetching, snapshot reconciliation, refresh,
imports), `DownloadPipeline` (claim, dedup, waterfall, tagging, integrity,
archive) and `PlaylistTransfer` (JSON and CSV export/import). `PlaylistRules`
holds the pure rules they share. New behaviour belongs in the service that owns
it; the facade keeps its public surface so pages and tests do not move.

Two reads carry the whole app and are shaped for it. `GetForDisplayAsync`
returns a playlist with its tracks, but only the columns the pages and the
exports read: a track row also holds the resolved lyrics and the cover url, and
a playlist of a few thousand tracks would drag megabytes of text into memory
for a table that never shows them. Both reads count the track rows and return
that count, except on a partial fetch, where the source's declared total stays
visible. They do not write the stored column.

`GetDownloadStatsAsync` counts the tracks per playlist for the playlist cards,
and the index on (`PlaylistEntityId`, `DownloadStatus`, `FileSizeBytes`,
`ReviewKind`) holds exactly the columns those counters read, so the group-by
walks the index instead of the table. A SchemaPatcher step adds the index to
older databases.

A plugin that can list more than its ranked winner overrides
`SearchAllAsync` (the yt-dlp backed ones do): the manual source picker shows
those raw candidates, so a hit the ranker refused stays reachable for a human.
The default returns the ranked hit plus its alternatives.

Implement this to add a download source. Built-in plugins:

| Plugin | Id | Source | Notes |
|---|---|---|---|
| `LucidaDownloader` | `lucida` | lucida.to (Qobuz US, Amazon Music, Deezer, Tidal, SoundCloud, Yandex) | High quality rips; needs a working Cloudflare solver, otherwise skipped; no own searcher in the default composition, it consumes the official Qobuz, Tidal and Deezer URLs; `/api/stats` gates dead services before a search or download; page data is JSON5 and single-track tokens are base64-encoded twice and must be decoded before `/api/load`; the load API has no quality parameter, so its manifest is honest-but-uncontrollable |
| `MonochromeDownloader` | `monochrome` | tracks.monochrome.st (official Monochrome API) | Lossless FLAC streams over a plain GET; the catalogue is public, but the official host now asks for a session before it streams a track, so point the configurable base URL at a mirror or proxy that adds one; search hits carry an ISRC, and an exact match is accepted as that recording even when the title differs |
| `SlskdDownloader` | `slskd` | Soulseek, through the user's own slskd instance | Lossless FLAC and high-bitrate MP3/AAC from peers; `SlskdSearchProvider` searches the network over slskd's REST API, the downloader enqueues the transfer; locked files and undeclared containers are skipped; the finished file moves out of slskd's downloads folder, whose path the plugin reads from slskd's own options; unavailable until the URL and key are set and slskd is logged in |
| `QobuzDownloader` | `qobuz` | qobuz-dlp (shipped in the Docker image) | Lossless and hi-res from a paid Qobuz plan; `QobuzSearchProvider` searches the official API (bundle scrape plus a user token) and also supplies Lucida and Jumo, the download runs through the CLI into a hidden per-track folder; the plugin seeds the CLI config (app id, private key, secrets) and its token file, so no interactive login is needed; unavailable until the command and a valid token are found |
| `TidalDownloader` | `tidal` | tiddl (shipped in the Docker image) | Lossless and hi-res from the user's own Tidal session; the shared `TidalSearchProvider` resolves the URL (ISRC first), the download runs through `tiddl download url` with the tier mapped onto the requested band; unavailable until the command and a logged-in tiddl session are found, or when that session expired |
| `RhythmaxDownloader` | `rhythmax` | tidal.odskyler.com (public Rhythmax hifi API) | No Tidal account needed; the same `TidalSearchProvider` supplies the URL, the plugin asks `/manifests` for a DASH stream, downloads the init and media segments, and remuxes FLAC (ffmpeg copy) or keeps AAC as m4a; LOW/HIGH/LOSSLESS map to 96/320/16-bit FLAC; the public account pool can report preview/dead/rate limited, which is surfaced as unavailability instead of retried forever |
| `FlacMusicDownloader` | `flacmusic` | flac.music.hi.cn (Kuwo and NetEase) | Last-resort fallback with no ISRC index; `FlacMusicSearchProvider` searches by title and the downloader consumes its URL; search and `getUrl` are POST endpoints with a short-lived sign, the audio comes direct from the CDN; FLAC and MP3 128/320, and some Kuwo 128 rows actually return AAC (the plugin reports the mismatch and the waterfall can try the other platform); `FallbackOnly` keeps it behind every curated source |
| `DeemixDownloader` | `deemix` | deemix CLI (shipped in the Docker image, runs on Node) | Deezer MP3/FLAC with the user's ARL; the search runs against Deezer's public API, the download through the CLI; the ARL setting is written into deemix's config (through `DEEMIX_DATA_DIR`) before every run, so the CLI never prompts; runs are serialized and the finished file moves out of the downloads folder |
| `JumoDownloader` | `jumo` | jumo-dl.pages.dev (community Qobuz front-end) | No account needed; uses the same Qobuz album and track ids as Qobuz, so the Qobuz provider can hand it a `jumo:` URL without a second search; the Jumo provider remains the fallback without a Qobuz token; stream descriptors come from the service's guarded API (request-context headers plus ECDH/AES-GCM encrypted responses), the audio comes direct from the signed Qobuz CDN URLs and is AES-CTR decrypted locally; lossless lands as native FLAC, MP3 320 as plain MP3; the service rate limits (429) and can refuse some networks (403), so the plugin reports unavailability instead of hammering it |
| `SoundCloudDownloader` | `soundcloud` | SoundCloud (via yt-dlp `scsearch`) | Original uploads, often 320 kbps; `SoundCloudSearchProvider` ranks the top five; the downloader is URL-only and rejects files under 128 kbps |
| `ArchiveOrgDownloader` | `archiveorg` | Internet Archive (public JSON APIs) | Public-domain and community recordings; `ArchiveOrgSearchProvider` ranks the files inside every matching item, the downloader streams the chosen MP3; rejects files under 128 kbps |
| `YtDlpDownloader` | `ytdlp` | YouTube (via yt-dlp) | Widest fallback; `YtDlpSearchProvider` ranks the top five by match and duration, the downloader fetches the URL; explicit formats transcode to the requested cap, and an Opus floor selects a source stream at that bitrate so an impossible floor fails before a download |

The catalogue search for every built-in source sits in its own provider; the
downloader only downloads. Their `SearchInfo` says `Provider` with the data the
provider reads. Where the search and the download share mutable state, they use
the same session class as their provider. The rest need only a client or the
shared yt-dlp process. Lucida is the exception: it is a pure URL consumer, so
its `SearchInfo` declares `Url` data and it appears as a target of the official
providers. A new source follows the same split: provider for query to URL,
downloader for URL to file.

Place new implementations in `MelodyBridge.Infrastructure/Downloaders/` and register via `services.AddSingleton<IDownloader, YourPlugin>()`. A plugin that ships its own protocol client or byte-level helpers lives in its own folder next to it instead (`Infrastructure/Lucida/`, `Infrastructure/Jumo/`) and registers the same way. Quality-gate downloads against the requested `DownloadQuality` band so bad rips never enter the library.

Plugins that wrap a command line tool should derive from `CliToolDownloader` (`CliToolDownloader.cs`): it owns command resolution, the private per-track work folder, one serialized process run, picking the produced file up, moving, sniffing, tagging and cleanup. A subclass supplies its id, capabilities, config fields, the work folder, the tool arguments (`BuildRequestAsync`), the tool-specific availability check and, when the tool needs a login or config file, `PrepareEnvironmentAsync`. Qobuz, Deezer and Tidal are built this way; a new CLI source is normally one small file plus a settings entry. `Description`, `ConfigFields` and `SearchInfo` are abstract on the base and `LastUnavailableReason` lives there, all on purpose: `IDownloader`'s default members are bound only for the class that names the interface, so a subclass member alone would silently read as the empty default (an empty settings panel and hint instead of the plugin's real reason).

Every plugin-produced file is sniffed with `AudioSignature` (magic bytes, never the extension) before `DownloadManager` accepts it: an HTML error page or JSON body served under a 200 status is deleted and the waterfall moves on. Plugins that save files themselves delete partial output on failure and cancellation; the yt-dlp-backed plugins keep yt-dlp's resumable `.part` fragments (never final output, and the next attempt resumes from them).

The shared yt-dlp runner also handles YouTube's bot-check, which blocks extraction after a few back-to-back videos from one address. It waits out a 90 second cooldown and retries with the default client at full quality. Downloads retry once more with `player_client=tv_simply` only after that, so a file that comes back at the lower tv rate still has to pass the band checks below. Search, probe and metadata reads use the cooldown retry only, so their facts stay trustworthy.

`DownloadQuality` carries a bitrate band: `MinKbps` and `MaxKbps`, both optional, both hard. Search hits whose measured bitrate falls outside the band are skipped, and downloaded files are probed with `BitrateProbe.MeasureKbps` and rejected+deleted when outside it. Unknown bitrates pass the search gate and leave the verdict to the post-download measurement. An Opus floor allows two kbps of Ogg container noise, the difference between a nominal 128 kbps stream and its measured file; a genuinely lower source still fails.

`IDownloaderRegistry` manages the plugin waterfall: enable/disable and priority are persisted per plugin in the `ProviderStates` table. Plugin config values, declared via `IDownloader.ConfigFields` (key, label, placeholder and description, plus an `Advanced` flag, a `Secret` flag and select `Options`), persist in the `DownloaderSettings` table under `plugin:{id}:{key}` keys and are edited on the Plugins page behind the card's Settings row, with the advanced fields one click deeper. Plugins read their own values through `IPluginConfig` (the same DB-backed store), so a changed base URL or API key takes effect without a restart. That store keeps one in-memory snapshot of all `plugin:` rows, filled with a single query and updated on every save, so a plugin can read its own settings on a hot path without opening a database connection each time. A database that is replaced from the outside needs the restart the Settings page already asks for. A plugin that can explain its own unavailability sets `LastUnavailableReason` during the check, and the card shows that line instead of the page's generic hint.

`DownloadCoordinator` runs each playlist's downloads in parallel workers and is observable through `Snapshot()`; see `IDownloadManager` below for the per-run work-list semantics.

### `ISourceProvider`: playlist sources

```csharp
public interface ISourceProvider
{
    string Name { get; }
    Platform Platform { get; }
    bool CanHandle(string sourceIdentifier);
    Task<Playlist> GetPlaylistAsync(string sourceIdentifier);
}
```

Implement this to support a new playlist platform. `PlaylistStore` picks the provider whose `CanHandle` accepts the URL. Built-in: `SpotifySourceProvider`, `YouTubeSourceProvider`, `AppleMusicSourceProvider`, `TidalSourceProvider`, `QobuzSourceProvider`, `DeezerSourceProvider`, `SoundCloudSourceProvider` and `ListenBrainzSourceProvider` (all registered in `AddMelodyBridge`). The Apple Music provider has a public API path with a page-scrape fallback, and an optional account provider for library playlists.

### `IMediaServerSync`: media server targets

```csharp
public interface IMediaServerSync
{
    string Name { get; }
    Task SyncPlaylistAsync(Playlist playlist, PlaylistOutputOptions options, CancellationToken ct = default);
}
```

Implement this to sync playlists to a media server. Built-in targets are resolved by `Name` (`"Jellyfin"`, `"Plex"`, `"Subsonic"`): place implementations in `MelodyBridge.Infrastructure/MediaServers/`: `JellyfinSync.cs`, `PlexSync.cs`, `SubsonicSync.cs`. A job publishes to a list of targets (`SyncJob.Targets`, stored as `SyncJobs.TargetsJson`, legacy single-target rows map from `OutputTarget`): the M3U file plus any number of media server profiles, each resolved fresh per run, and one refused target fails the run without stopping the others. Each has a settings pair (`JellyfinSettings.cs`, `PlexSettings.cs`, `NavidromeSettings.cs`, the Subsonic values keep their historical navidrome_* keys) reading connection values from the settings table, and `IMediaServerDirectory` (`JellyfinUserDirectory.cs`, `PlexSubsonicDirectories.cs`) supplies the wizard's Test connection and user picker. Kind-based lookups go through `IMediaServerDirectoryFactory` (`MediaServerDirectoryFactory.cs`), which knows the aliases ("Navidrome" is Subsonic). A publish profile (`SyncRuleProfile`, `SyncRuleProfileStore`) is one destination: an M3U file or one media server kind, plus the connection, playlist name, optional archive source and path/extension rules. A job's targets each carry a `RuleProfileId` (`SyncTarget`, stored in `SyncJobs.TargetsJson`); `SyncJobMapping` resolves every target against its profile and `SyncJobRunner` uses the target's own rules. A target without a profile keeps the legacy job-level fallback until the editor converts it. The connection comes from `MediaServerProfileStore` (one JSON list under the `media_server_profiles` settings key) and is resolved fresh on every run into `PlaylistOutputOptions.MediaServerConnection` (base URL, credential, optional user id), so editing a connection applies to every profile that uses it. `SourceArchiveProfileId` selects the primary file, the legacy default archive (`Tracks.ArchivePath`) or a named archive copy (`TrackArchiveCopies`); when it is set, the target skips tracks without that copy, unless a sibling row with the same `MelodyId` holds the canonical archive copy (the managed library keeps one copy per recording, so a hardlinked loser row has no copy row of its own), and `PlaylistOutputOptions.AllowMetadataFallback` is false so a media server cannot resolve the primary item by title. Jobs created before profiles existed keep their inline `JellyfinServerUrl`/`JellyfinApiKey` values, editable in the job editor's **From an older version** block; with neither, the app-wide settings fall back in. The job editor shows one target list of publish profiles, M3U and servers alike, and reads the schedule through `SyncJobMapping.ScheduleOf`.

`JellyfinSync` reads the server's audio library (a paged `/Items?IncludeItemTypes=Audio&Fields=Path` walk) and resolves each track locally: by its remapped path first, then by the metadata the same walk already carries (`Name`, with the artist and runtime as tie-breakers) when the path does not line up. Jellyfin returns `Path` for API keys and user tokens alike, so a path miss points at the mount, the remap rules or a rename, not at a permission. Only tracks the walk cannot name, or cannot name unambiguously, reach the metadata search, and the title term goes first so a hit costs one request instead of three. `/Items/ByPath` is tried only when the library walk could not be read at all (older servers). The loaded index is cached for a minute per connection, so the playlists of one sync job share a single walk; a failed walk is not cached and the next playlist retries. A playlist whose members and order already match is not rewritten, and liked songs that are already favorites are not re-posted.

### `IDownloadManager`: the waterfall

```csharp
public interface IDownloadManager
{
    Task<string?> DownloadAsync(string sourceUrl, string outputDirectory, string melodyId, CancellationToken ct = default);
    Task<string?> DownloadTrackAsync(TrackQuery query, string outputDirectory, string melodyId,
        DownloadFallback? fallback = null, string? avoidPluginId = null, CancellationToken ct = default);
    Task<IReadOnlyList<DownloadCandidate>> SearchCandidatesAsync(
        TrackQuery query, CancellationToken ct = default);
    Task<string?> DownloadCandidateAsync(DownloadCandidate candidate, TrackQuery query,
        string outputDirectory, string melodyId, CancellationToken ct = default);
    void ReportProgress(DownloadProgress progress);
    IReadOnlyList<DownloadProgress> SnapshotProgress();
    string? LastPluginId(string melodyId);
    string? LastFailure(string melodyId);
}
```

`SearchCandidatesAsync(query, onCandidate, ct)` and `DownloadCandidateAsync`
are the manual picker's pair: the search runs every enabled source's route
(its provider or its own search) at the same time (one request per source, so
the wait is the slowest one instead of the sum), streams each hit through
`onCandidate`, and applies no acceptance gate and no quality routing (guarded
per source, best first); the download fetches exactly the picked candidate. The pick overrides the
ranking, never the sanity: bytes must sniff as audio and the MELODY_ID tag is
written. `DownloadPipeline.DownloadChosenTrackAsync` wraps it with the usual
claim and the shared post-download steps (`CompleteDownloadAsync`: tags,
integrity, enrichment, archive), deletes the row's old primary and archive
name-wise first, and refuses when those cannot go.

`DownloadTrackAsync` routes the enabled plugins through `QualityRouter` first: incompatible plugins are excluded before any network call, survivors are ranked for the request, and the first successful download wins. Without a fallback policy the request is strict: exactly the requested quality or nothing. With a `DownloadFallback` (a non-strict playlist) a miss walks the `QualityLadder`, stepping down through the levels the enabled plugins declare. Every plugin call is individually guarded (a plugin that throws on availability, search or download is skipped, never fatal), each hit is duration-checked before any bytes are spent, and each produced file must sniff as real audio. When every plugin is excluded the track fails fast with "your quality filters excluded every plugin". On success the manager writes the MELODY_ID tag and records `LastPluginId` for the retry path. `DownloadAsync` passes a direct URL to the plugins that can handle it and keeps
the last plugin error so the caller can report it. `ReportProgress` replaces a
manual download's live entry after the file is renamed and tagged, so the
Downloads overview points at the saved path and a failed pick ends as failed
instead of staying on "downloading".

`avoidPluginId` drops one plugin from the whole call, ladder steps included. The quality review uses it when the user picks Retry: the flagged file's `Tracks.SourcePluginId` becomes the next attempt's avoid hint, so the provider that delivered the flagged file gets no second chance at the same track. The hint is one-shot (the store clears it when the attempt starts), and when nothing else can serve the request `LastFailure` says exactly that instead of "no source had this track".

### The post-download verdicts

`PlaylistStore` verifies every downloaded file twice before it counts as done:

- `FileIntegrity.Check` reads the real duration with ffprobe and classifies the file as OK, `Corrupt` (a parse failure: deleted, track failed, retried later) or `DurationMismatch` (the file stays and is flagged). A missing or failed ffprobe sets `ToolMissing` or `ToolFailed`: that is not proof of corruption, so the file stays and the row is marked unverified.
- `SpectrumAnalyzer.Verify` measures the real bandwidth. An inflated result flags the file; a low but honest bandwidth leaves an advisory `Warning`.

A flag writes `Tracks.ReviewKind` (`length`, `spectrum`, or both joined by `+`, see `TrackReview`) and `ReviewText`. `ResolveQualityReviewAsync` settles it: Keep clears the columns, Retry deletes the primary and archive files, sets `DownloadStatus = "pending"` and copies `SourcePluginId` into the one-shot `AvoidPluginId`. A retry that cannot delete the flagged file refuses and keeps the review open: re-queueing would let the library passes re-link the same bytes as if a fresh download had landed. `PlaylistStore.Verification` carries the live `VerificationOptions` (spectrum mode and class gap, length tolerances); the Server seeds it from the settings table at startup and the Settings page replaces it on save, so a change applies without a restart.

## The Downloads playlist

`Downloads` is one normal `Playlists` row with `IsSystemDownloads` set. `DownloadsPlaylistService.EnsureAsync` creates it at startup with `preset:saver`, non-strict quality, a 14 day retention and a 10 GB cap; the app-default Jellyfin connection, when one exists, becomes its `DownloadsManagedConnectionId`. The row is protected in `PlaylistQueries`: delete returns false and a rename is ignored. It has no special Sync jobs row, so a user can publish it through a normal job and Publish Profile.

`DownloadsLibraryService.PublishTrackAsync` runs after a Downloads download completes. It resolves the chosen connection, writes the managed Jellyfin hard link through `ArchiveCopyService.ArchiveExtraCopiesAsync`, and asks `IMediaServerLibraryReader.TriggerScanAsync` for a scan. The playlist itself is never pushed. `ArchiveCopyService` filters managed profiles for a Downloads row: only the managed profile of the chosen connection receives its files, and `None` receives none.

`DownloadsCleanupService` runs hourly. Retention uses `AddedAt`, never a scanner visit through `LastSeenAt`; after that it takes the oldest rows above the size cap, counting the measured size or, when a row was never measured, the real file size. A zero byte file frees nothing and stays out of the size pass. Pending, in-progress, needs-review and live-claimed rows are skipped. A row is marked `deleting` under a conditional write before any file is touched, and `LibraryReconciler` leaves such a row alone. A candidate is matched against every other playlist by the file's `MELODY_ID`, normalised ISRC, recording MBID, path equality and hardlink identity. Missing or empty ids are not treated as proof that the file is unused. Unused: delete the Downloads file, its legacy archive copy, its managed copies and empty artist/album folders, then scan. Used elsewhere: keep the managed file, transfer its copy row to the other playlist and delete only the Downloads row and its own unreferenced file names. A failed file delete keeps the row and copy rows in `deleting` for the next pass. Every delete is checked against the Downloads folder, `music_path`, the validated managed root and configured archive roots; pruning never runs at `/` or outside `music_path`.

## The Liked Songs playlist

`Liked Songs` is one `Playlists` row with `IsSystemLiked` set and the id `system-liked`. `LikedPlaylistService.EnsureAsync` creates it at startup, protects it in `PlaylistQueries` together with Downloads, and keeps its target folder under `music_path`. On a fresh install with a Jellyfin connection it adds that connection to `LikedPlaylistConnections` with both favorite toggles on; an upgrade with a legacy Liked playlist is left alone until the user acts.

The import dialog groups the official Spotify login and the unofficial web session into one service row. The row keeps the active provider's real name and source marker (`spotify:liked` or `spotify:web-liked`), so the two routes stay distinct in the data. The official route wins when both are connected; otherwise the web session is the fallback and the row carries a **Web session** badge. A separate liked import passes `existingPlaylistId`, so changing route updates an existing separate Spotify liked playlist instead of creating a second copy. `LikedSongsService.ImportLikedAsync` and `SyncSourceAsync` accept an `IProgress<LikedImportProgress>` and report the fetch, each merged track and the saving phase; the merge checks the caller's token per track.

`PlaylistSources` holds the external liked sources (`Provider`, `AccountId`, `SourceUrl`, `DisplayName`, `SyncMode`, `AutoSyncEnabled`, `LastSyncedAt`, `LastAttemptAt`, `LastError`). `PlaylistTrackSources` is the claim table: one row per track and source, with the source's own external id. `LikedPlaylistConnections` holds the per-connection `PushFavorites` and `TwoWaySyncEnabled` switches. `AutoSyncBackgroundService` refreshes sources with **Auto** on about once an hour. `LastAttemptAt` stops a broken source from retrying on every poll; a partial fetch never runs the Mirror removal pass.

`LikedSongsService` fetches one account's liked playlist and merges it. A track is matched against the existing Liked rows by `MELODY_ID`, normalised ISRC, recording MBID, or normalised artist and title with a five second duration tolerance. A match adds a claim and updates missing metadata; no second row or download is created. A new row is a normal pending row that the shared linker can fill from any playlist. A pending row with a different platform `MELODY_ID` but the same ISRC or recording is linked through `TrackLinker.TryLinkAsync`, so an existing file is reused. A Mirror source removes only the claims it no longer lists, and a row leaves only when no claim and no local pin remain. `LikedFavoritesService` pushes downloaded rows to the connections with **Push hearts**, using `IMediaServerFavoriteWriter`; it never creates a playlist. `DownloadsLibraryService.PublishTrackAsync` accepts a Liked row, writes the managed Jellyfin link for the chosen or first linked Jellyfin connection, and pushes the heart even when no Jellyfin library is linked.

`LikedSongsMigrationService` moves or clones a legacy liked playlist into `system-liked` in one transaction. It preserves the existing path, download state and archive copies, transfers the source and the media-server targets of its sync jobs, and can keep the old row as a plain copy. A kept copy loses its schedule and two-way flag; a publish job for a removed playlist is repointed at `system-liked`. A second run is a no-op.

The 2-way poller loads `LikedPlaylistConnections` and polls favorites only for the connections with **Read hearts back** on. A server heart adds a claim through the media source (`media:<connection id>`). A complete read that no longer lists a claimed track removes that claim and writes a tombstone; the row stays while another source or a local pin claims it. A successful promotion writes the managed link, and a failed one leaves the old link and lands in Needs attention.

### Progress reporting

One reporter, `Components/Shared/ProgressReporter.razor`, draws a job head, a 6px track, optional stage chips and a meta line. It supports determinate, indeterminate, paused, stalled, complete and failed states, and always gives the bar an `aria-valuetext`. The surfaces that use it are the import dialog, the Liked Songs panel and migration summary, the manual source picker and the playlist download run on Playlists and PlaylistDetails.

`RollingEta` in Core owns the estimate model: the last 12 completion intervals, no number before three samples, an overall-average fallback after ten seconds, a 5 second to 6 hour clamp, and paused, stalled and complete labels through `ProgressEtaText`. Use the monotonic stopwatch, not wall time. The label is recomputed on completions, not on every tick, so it stays stable between items. The playlist run uses the coordinator snapshot's `EtaSeconds`, which is captured once per completion for the same reason.

An import passes `IProgress<LikedImportProgress>` through `LikedSongsService`; the merge loop checks the token and reports each track. Do not invent byte progress. A downloader or source picker that reports no bytes gets an indeterminate bar and elapsed time, never a percentage. Add a new progress surface by mapping its real counts and phases to the shared component, not by adding a second progress system.

The Library page splits scan locations into two groups. `Music folders` holds user-added scan locations only; `Managed by MelodyBridge` holds the Downloads and Liked Songs folders owned by the built-in playlists. `LibraryViewData.MissingFolders` counts user folders only, so a missing managed folder never raises the page warning. Managed rows show a neutral `not created yet` state and carry no edit or remove action. A scan stamps `LastScannedAt` only for folders it actually found; a missing folder stays due and keeps its old stamp. Liked Songs is presented on the Playlists page as a built-in card with a heart mark, not as a separate sidebar entry.

## Two-way sync

`TwoWaySyncService` polls favorites and the server playlists that a `SyncJob` plus publish profile maps to the same connection (`IMediaServerLibraryReader`, implemented for Jellyfin and Subsonic). Manual imports are not polled. New items become local rows with `Origin = MediaServer`, `PinnedLocal = true`, `ExternalId` from the server item, `AutoUpgradeAttempted` unset and a deterministic `MELODY_ID` (recording MBID, ISRC, or the metadata hash). In the built-in Liked Songs playlist an existing source row keeps its source claim instead of a pin, so a later unlike removes only the server claim; a legacy Liked playlist still pins the row. `PlaylistSnapshots` keeps every pinned row attached through both Additive and Mirror refreshes.

The promotion path builds one local index per poll and checks quality, `ReviewKind` and archive roots before linking. A match links through `TrackLinker.TryLinkAsync` with dedup forced on and downloads nothing; a pending, failed or low-quality target row is reused. A mismatch sets `SkipDedup` and `AutoUpgradeAttempted = true` before the one automatic `DownloadTrackAsync`, so a failed attempt becomes a normal failed row in Needs attention and a later poll finds it through the external item id or recording key. On success the service writes the new managed link first, verifies it, removes the old copies only after that, invalidates the Jellyfin library cache, asks for a scan and waits with a bounded retry for the new path. It then republishes only jobs that target the same connection. Liked Songs without a job use `IMediaServerFavoriteWriter` for just the changed heart, so no "Liked Songs" playlist is created. A failed link or republish leaves the old link intact and writes a warning that Needs attention shows. A complete read that no longer lists a row the poller created removes it and writes a `SyncTombstones` row; a missing playlist or a failed page is incomplete and never removes local rows. Favorites from a connection with **Read hearts back** on land in the built-in Liked Songs playlist; a legacy imported Liked playlist keeps polling until it is migrated. `TwoWaySyncBackgroundService` runs the poll, default every five minutes, and both the global `two_way_sync_enabled` setting and the playlist's `TwoWaySyncEnabled` flag can stop it. An upgraded v1.14.0 database starts with both the global switch and the per-playlist flag off.

## Multi-source playlists

Regular playlists reuse the same `PlaylistSources` and `PlaylistTrackSources` tables as Liked Songs. `PlaylistSourcesService` lazily seeds the primary source when a second source is attached or synced, canonicalizes URLs to prevent duplicate tracking-param links, matches shared recordings across providers, and attaches newly inserted track claims directly using EF-assigned primary keys. `PlaylistSnapshots.SaveSnapshotAsync` checks for multi-source provenance before reconciling so re-importing a primary source URL never removes tracks owned by sibling sources. When removing a primary source, `PlatformForProvider` and `DisplayProvider` cover all 8 providers (`spotify`, `youtube`, `applemusic`, `tidal`, `qobuz`, `deezer`, `soundcloud`, `listenbrainz`). `YouTubeChannelCleaner` strips trailing YouTube decorations (`- Topic`, `VEVO`, `Official`) across `YouTubeSourceProvider`, `YouTubeAccountProvider`, `YtDlpSearchParser`, and `YtDlpProcess` while leaving SoundCloud untouched.

## Spotify write-back (opt-in)

`SpotifyWriteBackService` pushes a playlist or Liked Songs back to Spotify through `SpotifyWebWriteClient` (Pathfinder GraphQL and `spclient`) using the saved `sp_dc` cookie. It stays strictly separate from official read-only Spotify OAuth. `SpotifyWebSession` keys its cached access token by cookie hash so cookie changes never reuse a previous account's token, and `SpotifyWebWriteClient.ForgetSession()` clears it immediately on disconnect or replacement. Requests are paced (150 ms default), retry HTTP 429 up to twice, and validate mutation `__typename` union errors. Resolved track matches are persisted in `SpotifyTrackMatches` inside a `finally` block so mid-run failures keep earlier lookups. Safety guards block zero-match pushes, incomplete Mirror reads, and removals exceeding 50 tracks or 25% of the remote playlist unless explicitly confirmed once.

## Library hygiene audit

`LibraryHygieneAuditService` runs read-only scans across `music_path`, scan locations, enabled archive roots, and managed Jellyfin roots without following symlinks or reparse points. It flags missing scan folders, dual FLAC/Opus copies in managed folders, duplicate `(2)` suffixes, unknown artist/album folders, stale M3U files, stale temp/partial files (`*.part`, `*.ytdl`, `*.tmp`, and `.mb-old-<nonce>` backups older than 24 hours with no active download), and empty folders. `DeleteConfirmedAsync` skips protected roots, symlinks, and referenced paths, and re-checks hardlink counts immediately before each audio file deletion so selecting multiple links of the same recording in one batch never removes the last copy.

## Background tasks

The Tasks page (`/tasks`) lists the background jobs behind the same
`ITaskRegistry` the page reads. Each `IBackgroundTask` wraps an existing
service and runs the same method its scheduler runs: full library scan,
Downloads cleanup, two-way sync, auto sync (one forced pass over every
enabled playlist, through `AutoSyncBackgroundService.RunCycleAsync`),
Spotify write-back (`SpotifyWriteBackTask`, key `spotify-writeback`),
file name rename, archive backfill and attention repair. The registry
owns one run per task at a time, cooperative stop through a per-run
token, and the outcome recorded when a run ends. Watcher loops (the
schedulers, the file watcher, cover warmup, the endpoint manifest, the
update watch, media server status and the plugin login watch) are
read-only rows: they beat a `LoopHeartbeatStore` key on start and after
each pass, and the page shows the last beat plus the next check. The
API job queue row counts queued and downloading `ApiJobs` rows.

Every finished run lands in `TaskRuns` (task key, started, finished,
outcome, summary, trigger manual or schedule, duration), pruned to the
last 50 runs per task, so last run and duration survive a restart.
Schedulers that the registry does not drive (the hourly cleanup, the
two-way poll, the auto-sync loop) record through the Core
`ITaskRunRecorder` seam, which `TaskHistoryStore` implements.
`DownloadsCleanupService` and `FileNameRenamer` refuse a second pass
while one runs, so a manual run and a scheduled pass never overlap.

Short-lived manual actions triggered from pages (sync job runs, retries,
Spotify write-back previews and pushes, media server read-back polls, and
library maintenance commands) run through the singleton
`IManualOperationRunner`. It owns a detached DI scope and cancellation token
source per key, deduplicates overlapping starts for the same key, retains
recent outcomes for 15 minutes (up to 200 entries), and exposes running
operations on the Tasks page so closing a tab or navigating away never
cancels the work.

## The v1 API

`ApiV1Controller` is a thin controller for `/api/v1` designed for local and private-network integrations without built-in API keys or credential export (users exposing it externally should put it behind a reverse proxy with authentication). Unknown `/api` paths return JSON `404`, a wrong method on a known path returns JSON `405`, unhandled API errors return a generic JSON `500`, and `/api/logs/export` answers on `/api`. The Blazor fallback never answers an `/api` request.

`ApiTrackService` owns the request rules: resolve the target playlist (`downloads` is the system id, otherwise an id or name), validate bounded metadata and the 12-character ISRC form, and look for an existing downloaded file with targeted queries on recording MBID, ISRC, `MELODY_ID` or normalized artist/title plus a close duration. `File.Exists` runs only on matched candidates. A match in the requested quality is linked and answers `200` only when the target row has a real file; otherwise the request becomes an `ApiJobs` row and the worker runs the normal pipeline. An omitted or `default` format passes no strictness override, so the playlist's `StrictQuality` still applies. Open jobs are deduplicated by `(target playlist, recording key)` under a transaction plus a partial unique index. The queue is bounded and answers `429` when full. `ApiTrackService.CleanupStaleAsync` marks queued or downloading rows failed at startup and prunes finished history. Job rows keep timestamps, path, `MELODY_ID`, format, bitrate and error for `tracks/status` and `tracks/jobs`; `RequestJson` is cleared when a job finishes.

ISRC is written to the file as `ISRC`, the recording id as `MUSICBRAINZ_TRACKID` (`TaglibHelper.WriteExternalIds`), next to the usual `MELODY_ID`.

## ISRC: exact matching

`Track.Isrc` and `Tracks.Isrc` carry the International Standard
Recording Code when it is known. Two sources fill it:

1. **The Spotify account path** reads `external_ids.isrc` out of the
   payload it already has: the saved-track object for liked songs and the
   playlist item for playlists. Spotify removed the `GET /v1/tracks?ids=`
   batch endpoint for development-mode apps in February 2026, so there is
   no second pass; a track without the field stays without an ISRC and the
   resolver below gets a second chance per download.
2. **`IsrcResolver`** (Infrastructure) fills the gap for everything else
   (the Spotify embed scrape, YouTube, CSV imports) through Deezer's
   public search API, which returns the ISRC of every hit and needs no
   account. Hits are ranked with the same rules the plugins use
   (title/artist similarity, duration proximity, no unrequested
   modifiers) and only a High-confidence, duration-plausible match is
   accepted: a wrong ISRC is worse than none. Verdicts are memoized per
   process and the resolved value persists on the track row, so a track
   is looked up once.

`PlaylistStore.DownloadClaimedTrackAsync` resolves a missing ISRC right
before the download, persists it with the track status, and passes it
in the `TrackQuery`. A snapshot refresh carries the resolved ISRC over
when the source does not provide one. Qobuz, Deezer and Jumo search by
ISRC first; the Tidal provider resolves Tidal URLs by the code for both
Tidal sources; Monochrome accepts an exact hit from its text search; the
rest ignore it.

Spotify's public web endpoints were checked and do not expose ISRCs:
the embed page and the track page carry none, `get_access_token` is
blocked (403), and the partner GraphQL API needs an internal client
token and rotating persisted-query hashes. YouTube Music exposes no
ISRC either (yt-dlp's info JSON has no such field), so `IsrcResolver`
uses Deezer's public search as the source of record, with MusicBrainz
as a fallback when Deezer has no confident match (one request per
second, a real User-Agent, no key).

`DownloadCoordinator` runs each playlist with up to `download_max_concurrent` parallel workers (setting, default 2, clamp 1-8, Advanced page). `DownloadThrottle` is the one process-wide slot pool behind that number: the coordinator configures it from the setting at every run start, and playlist workers, the single-track button, manual picks and link downloads all take a slot from it, so two playlists never add up to twice the limit. Each run snapshots its work list (pending/failed tracks, Position order) and every track is attempted exactly once per run: a permanently failing track can no longer spin the run forever, and the visible queue plus ETA count the work still in flight. The store's claim (`DownloadTrackAsync(int)`) is still atomic, so a single-track click and a running batch never download the same track twice. A provider cancellation or a transient exception is retried once, then that track is marked failed without stopping the worker. A claim that a dead run left behind (crash, hard shutdown) is reset to pending at startup, and a new run resets only the claims nobody holds: a single-track download that is running keeps its row.

Downloads are renamed after the integrity gate by `FileNamePattern` (setting `file_name_pattern`, default `{artist} - {title}`; tokens `{artist}`, `{title}`, `{album}`, `{track}`; `{source}` keeps the plugin's name), inside the folder the plugin wrote to and under the shared name lock. `FileNameRenamer` applies the same pattern to files already on disk, on request from the Advanced page: it skips paths another row references and files outside the configured music and archive roots, moves archive copies with their track, and updates each row with one conditional statement.

A playlist refresh updates the rows it already has in place: the row id, download state, file paths and measured facts survive, and a source row that did not change costs no write. Rows the source removed still follow the sync mode. Because a refresh can still add or drop rows, auto-sync and the Refresh actions skip a playlist while its run is active; the playlist stays due and is refreshed after the run. The track table renders one page of rows at a time (`TrackTable.PageSize`), keeps the sorted list and queue labels cached between ticks, and asks the page to check archive files only for the visible slice. A 3000-track playlist therefore no longer builds every row and stats every archive path on each poll.

### Other key types

- **`Playlist`**, **`Track`**, **`TrackQuality`**, **`MediaType`**: Core models in `MelodyBridge.Core/Classes.cs`
- **`PlaylistOutputOptions`**: Output path, relative path toggle, path remap dictionary, per-call media server connection, extension remap dictionary (the shared `PlaylistPathMapper` applies prefix remap first, then the extension rule), and `AllowMetadataFallback`. Each publish profile supplies these values; a target with a profile never borrows another target's rules. The relative toggle is off by default because the Docker layout mounts `/app/playlists` and `/music` separately, so relative entries would point at the wrong parent. A folder source matches its roots at a directory boundary, so `/music/List A` never picks up `/music/List AB`.
- **`TrackEntity`**, **`PlaylistEntity`**, **`ProviderStateRow`**: EF Core entities for persistence
- **`ScanLocationEntity`**, **`SyncJobEntity`**, **`SyncJobRunEntity`**: Library paths and sync job tracking
- **`PlaylistSyncMode`**: `Additive` (removed tracks stay as flagged history) / `Mirror` (local copy matches the source exactly)

## Track identity: MELODY_ID

Every downloaded file carries a `MELODY_ID` tag. The value is
deterministic, derived from the source item by `MelodyIds` (Core):

| Source | Id | Example |
|---|---|---|
| Spotify track | `spotify:{trackId}` | `spotify:4uLU6hMCjMI75M1A2tKUQC` |
| YouTube video | `yt:{videoId}` | `yt:dQw4w9WgXcQ` |
| Internet Archive item | `ia:{identifier}` | `ia:gd1970-06-14` |
| CSV import row | `csv:{16-hex hash}` | SHA-256 of artist, title and duration |
| Id-less fallback | `mbh:{16-hex hash}` | same hash, unknown source |

The tag is the source of truth; the database is a cache over it. Wipe
the database, re-add the same playlists: every row mints the same id
again, the scanner upserts the files by tag, the reconciler relinks
playlist rows to them, and nothing redownloads.

Tag storage, per container format: ID3v2 TXXX frame for MP3, the
Xiph/Vorbis comment field for FLAC, Ogg and Opus, and a
`MELODY_ID={id}` comment marker for MP4 and the rest.
`TaglibHelper.WriteMelodyId` probes Xiph first: creating an
ID3v2 tag inside a FLAC fabricates a block that hijacks storage. The
comment marker path replaces any existing marker instead of appending.
The manager writes the tag, never the plugins, and only after the file
passes the quality band, so no rejected file is ever tagged. The one
exception is a container TagLib cannot write: an opus-in-webm download
without ffmpeg keeps its `.webm` extension, the tag cannot be written,
and the scanner skips that file. The manual download page reads the tag
back and warns on the saved card instead of promising a library entry.

Legacy databases keep their `mb-{guid}` rows: those tags
still match their files. A SchemaPatcher backfill fills the
deterministic id only for rows that have an ExternalId and no MelodyId.

## Hardlink deduplication

Playlist folders are the unit of storage: `PlaylistRules.ResolvePlaylistFolder`
turns a playlist's `TargetDirectory` (plus the `music_path` setting for the
default) into the folder downloads land in. An explicit folder is used as it is;
the app-wide default counts as "no choice" and gets a subfolder named after the
playlist, so every playlist owns its folder, liked songs included. The
`playlist_folders` setting (Default paths, on by default) turns the per-playlist
subfolder off: the root itself is then the folder, and every caller reads the
setting through `SettingsStore`.
`ResolveArchiveFolder` applies the same rule under the archive path. The
playlist row carries `ArchiveProfileIds`, a JSON list of the selected archive
destinations; `PlaylistArchiveSelection` owns its parsing plus the
`__default__` and `__legacy__` sentinels. A null list is a legacy row: with
`ArchiveEnabled` off it writes no copies, otherwise it uses its old default
archive plus every enabled profile. An empty list means no archive copies.
`__legacy__` keeps the row's old `ArchiveDirectory` and `ArchiveFormat` in use
until the checklist stops selecting it. Saving a selection without that
sentinel clears the legacy columns and owns the archive behaviour from then on.
The default archive keeps its path and size on the track row (`ArchivePath`,
`ArchiveSizeBytes`); each named profile stores one `TrackArchiveCopies` row per
track with its own path, size and warning.
Archive roots from `ArchiveProfiles` join the default path and every playlist
override in `TrackLinker`, `LibraryScanner`, `LibraryReconciler`,
`FileNameRenamer` and the Library footprint. A profile copy follows the primary
on rename and delete, and `MoveRootAsync` moves the files when a profile folder
changes. `ArchiveBackfillService` runs `BuildMissingAsync` one profile at a
time and exposes progress to Settings instead of silently transcoding a whole
library.
`LibraryReconciler` moves downloaded files (archive copies included) that
still sit loose under a playlist's base folder into the playlist folder during
startup reconciliation, never overwriting what a destination already holds.
`LibraryPathMover` runs the same guarded move for a whole root when the Music
path or Archive path setting changes: tracked files, playlist folders and scan
locations follow the new root, and a file with an occupied destination keeps
its path and is reported as failed.

The identity tag powers deduplication, and `TrackLinker` is the one
module that performs it: the download claim, the playlist add/refresh
path and `LibraryReconciler` all go through it. A claimed track looks
for another playlist's row with the same MelodyId and a downloaded
file, and compares that file's measured quality with the requested
band. Rows whose `CurrentPath` sits inside an archive root (the
`archive_path` setting or any playlist's `ArchiveDirectory`) are never
candidates: an archive copy cannot become another playlist's primary
file.

- Exact match: `HardLinkService.Create` (P/Invoke `link(2)` on Unix,
  `CreateHardLinkW` on Windows; `File.CreateHardLink` arrives in
  .NET 11) places a second name for the same bytes into this
  playlist's folder. `IsHardLink` marks the row, no network call runs.
  When the destination already names the same inode (a refresh left the
  link in place while the row went back to pending), the attempt accepts
  the existing link instead of failing with EEXIST. An existing name no
  other row points at is replaced by the link, even when its own old
  archive copy raised the link count; a name another row owns is left
  alone. An archive copy the original owns is linked into this playlist's
  own archive folder the same way, but only when it already matches this
  playlist's configured format; a different format gets this playlist's
  own local copy, and only a cross-device link falls back that way.
- Quality difference: the row pauses as `needs-review` with a warning;
  the UI offers "Download new" and "Hardlink existing" (`ResolveReviewAsync`;
  the hardlink button opens a confirmation dialog first). The store never picks
  for the user. "Download new" records a one-shot `Tracks.SkipDedup` flag, so
  the next attempt skips the dedup check once and really fetches a fresh file
  instead of pausing on the same candidate again.
- Cross-device failure (EXDEV): the exception carries the honest
  message, the store logs it and the track downloads normally. A
  `File.Copy` fallback is deliberately forbidden.

The archive copy lands on a fixed name, so that name has an owner. The
database says which rows point at it, and the file that sits on the name
says who owns the bytes: it carries the `MELODY_ID` of the song it
belongs to, and a song that is still in the library keeps its file, even
when the name is spelled with a case the database comparison does not
fold. A file of a song that was removed from the library is a leftover
and does not block the copy. `TrackFileNamePolicy` is the one place that
decides this, and it treats four things as the same song: the same
`MELODY_ID`, the same ISRC (normalized, so `NL-B93-11-00460` matches
`NLB931100460`), a hardlink twin (the same inode), or a high-confidence
artist and title match with a plausible length and no recording marker
one title carries and the other drops. That last rule is what lets a
track imported from Spotify and the same track imported from Apple Music
share one copy instead of fighting over the name.

When another song really does own the preferred name in a flat archive
folder, the copy takes the next numbered variant (`Song (2).opus`) rather
than being refused on every pass: a name collision must cost a nicer file
name, never an archive copy. A variant this row already wrote is reused,
so a repeated pass does not fill the folder. The same rule guards the
hard link into a playlist folder, so both paths judge a name the same way.
Two workers that want the same name take one lock per name
(`PathLockTable`), so the second one waits and then sees what the first
one wrote instead of writing over it, and the delete of a file a rerun
replaced takes that lock as well, so it cannot pull a file away from a
worker that is writing it. Whether two spellings of one name are the same
file is the
volume's business, not the operating system's: `FileSystemCase` asks the
volume with a probe and caches the answer per folder, Windows and macOS
included. A volume that cannot be asked is treated as one that folds
case, the answer that never takes a name by accident.

The linking also runs without any download, so a playlist whose tracks
the library already holds owns its own file names from the first
moment: `TrackLinker.LinkSharedTracksAsync` runs right after every
snapshot save (add, refresh, import), and `LibraryReconciler` asks the
linker for a row without a file before it falls back to its MELODY_ID
file index. A row without a database candidate gets a second look in
its playlist folder: `MelodyFileIndex` maps the deterministic MELODY_ID
to a file, and a file with an old `mb-` id or no id is matched on artist,
title and duration and rewritten to the deterministic id. The folder
index is only built when a row has no database candidate, so a playlist
whose tracks are all shared with another playlist does not read every
tag again.

`ApplyFileNameAsync` also refuses to create a numbered duplicate for an
orphaned file that carries the track's own MELODY_ID: the old file is
replaced under the plain name, unless another row still points at it.
`LibraryFileRepair` runs the adoption and the legacy-tag rewrite over
the whole library, lists duplicate groups and cleans the unreferenced
copies. A group without an owning row is reported but never deleted, and
a numbered keeper takes the plain name back when that name is its orphan
copy. That index never returns an archive copy (archive folders
and remembered `ArchivePath` values stay out of it), and a
`needs-review` row is left alone by every library pass: only a real
download may pause it for the quality decision, an unprompted pass
leaves a mismatch pending.

The library pass reads a lot of rows, so it reads them the cheap way: a
projection of the columns the pass actually reads (a track row also
carries its lyrics and cover url), one scan of a music folder for all
the playlists that live in it, and one query for the dedup candidates of
a whole playlist instead of one per track. The rows it changes are
attached to the change tracker when they change, so the pass writes the
fields it touched and nothing else.

## Needs attention

`AttentionService` reads every track with `failed` or `needs-review`, every
downloaded track with an open review or a warning, and every playlist whose
last sync failed or came back partial. `AttentionClassifier` is the pure part:
it turns the stored status, error and warning strings into one stable kind
(`failed-no-source`, `failed-quality-filter`, `failed-format`,
`failed-duration`, `failed-invalid-audio`, `failed-corrupt`, `failed-auth`,
`failed-timeout`, `failed-cancelled`, `failed-metadata`, `failed-other`,
`dedup`, `review-length`, `review-spectrum`, `review-both`, `archive`,
`file-missing`, `unverified`). The classifier checks the most specific reason
first and ignores informational warnings such as a quality hint.

`AttentionActions` owns the bulk loops. Each action is the same operation as the
row button, one track at a time, so one failure cannot cancel the rest. Retry
uses `PlaylistStore.DownloadTrackAsync`; hardlink uses the new
`LinkTrackAsync`, a zero-network attempt through `TrackLinker.TryLinkAsync`;
archive rebuilds the default copy and every enabled profile; quality and dedup
actions call their normal resolve methods and download only when the chosen
action says so. The page reports done and failed counts and refreshes through
`DataChangeTracker`.

## Folder picker

`FolderBrowser` lists directories for the shared `FolderPickerDialog` and
`FolderBrowseButton`. It lists folders only, never files or sizes, caps the
list, follows symlinks when checking the state directory and blocks the
directory that holds the SQLite file (`MELODYBRIDGE_DB` or the connection
string). Shortcuts come from the configured music, playlist and archive paths,
scan locations and plugin download folders. The picker is a Blazor circuit
call, not a new HTTP endpoint, so it adds no new network surface. Creation is
limited to one valid child name under an existing parent. Path fields keep
their typed input; the button is an addition, not a replacement.

## Playlist storage and deletion

A playlist's download folder is one stored value, `Playlists.TargetDirectory`. It may carry the token `{playlist}` (the older `{playlist name}` spelling is still accepted); `PlaylistRules.ResolvePlaylistFolder` expands either token with `FolderNameFor`, so a rename moves the folder rule without a second decision. A stored path without a token is used as it is. The music path itself is the historical "no choice" value and still gets the per-playlist folder. Removing the token at the music path stores a double trailing separator (`/music//`); that mark keeps the explicit path exact while old rows that stored `/music/` keep their folder. New playlists store the token explicitly, so their folder survives a rename.

The playlist page, the add form and the import dialog use one storage editor with three modes: Music library, Archive folder and Custom folder. The field edits the part before the token; text after it stays after it, so a template such as `/music/{playlist}/extras` round-trips unchanged. Only Remove token drops the token, and Use playlist folder restores it. A save validates the resolved path (absolute, writable, not a file) and never moves existing files. A normal library folder becomes a scan location on save; a tokenized template registers the stable part before the token, so a rename does not leave a stale child folder behind. An archive root does not become a scan location: it is storage, not a library. When the resolved folder changes and downloaded or upgradeable files sit in the old folder, the playlist page asks before it saves. Move files relocates them and prunes only the folders the move emptied; a file another playlist references, as a primary or as an archive copy, is linked or copied instead of moved. Leave files behind saves the folder and keeps every track path. Cancel writes nothing and restores the folder fields.

A download folder inside an archive root pauses archive copies. `TrackLinker` skips the default archive and `ArchiveCopyService` skips the named profiles, leaving the saved selection and the copy rows in place. Always-included managed profiles still run unless their target sits in the same tree, so the managed Jellyfin library keeps working. When a managed profile mirrors a paused named profile, it links from the primary archive bytes instead of rebuilding the copy that the pause policy forbids. Nothing is transcoded to match an archive format; the UI warns when the download container and the archive format differ.

New playlists and imports write `ArchiveProfileIds = "[]"` and `ArchiveEnabled = false`. The managed Jellyfin library is automatic and is not part of that selection. Storage choices from the add form or import dialog apply to new rows only; a refresh or re-import keeps the saved folder, archive selection and quality. A null `ArchiveProfileIds` is still a legacy row: it writes the old default archive plus every enabled profile until the user saves a selection, and the page says so instead of rewriting the row on load.

Playlist deletion is planned and performed by `PlaylistDeletionService`. The plan names the existing primary files, the default archive and named copies, reads the real link count for each path, finds last copies that another playlist row still needs, and counts the sync jobs that point at the playlist. The dialog starts with both file choices off. The database rows, `TrackArchiveCopies` and `PlaylistTrackSources` claims are removed in one transaction; only then are the selected files deleted.

Delete rules:

- A path another track or copy row references is never deleted, even when the link count is one.
- A link count above one removes only this playlist's name and frees no bytes.
- A last link for another row with the same `MELODY_ID`, normalized ISRC or recording MBID transfers ownership instead of deleting. If the transfer cannot be written, the file stays and is reported. Planned transfers run whatever the file choices say, so the dependent row does not lose the bytes the dialog promised it would keep.
- A primary transfer is checked against the dependent playlist's requested quality with the same rule `TrackLinker` uses. An incompatible file stays owned by that row as its primary, but the row is not marked downloaded; it keeps its pending or review state and a warning names the difference.
- An archive-only transfer gives the dependent row the archive path or copy row and never marks it downloaded, because sync needs a usable primary file.
- The transfer allocates one dependent row per file, selected files first and primaries before archives, so an unselected archive cannot reserve the row a selected primary needs. An existing target archive or copy row is never overwritten.
- An unreadable link count keeps the file and reports it.
- Empty folders are pruned after successful deletes, starting at the file's folder and stopping before a configured root. Roots, scan locations, other playlist targets and shared folders are never removed.
- The Jellyfin playlist, its cover, existing M3U files and sync jobs are never deleted. The dialog names the jobs that will fail until they are repointed.

## Playlist covers

`PlaylistCoverStore` owns the local cover cache under the configured data directory, `covers/{playlistId}.source.jpg` and `covers/{playlistId}.custom.jpg`. The database columns are `CoverImagePath`, `CoverIsCustom` and `CoverUpdatedAt`. The card and detail header use `/api/playlists/{id}/cover`, which serves only a file inside the cache root. The source URL is never sent to the browser or fetched during a publish.

A source cover is fetched once with a 20 second timeout and an 8 MB cap. `CoverImageNormalizer` (SixLabors.ImageSharp 3.1.x, managed, no native dependency) accepts only real JPG, PNG and WebP content, requires at least 300 x 300, then crops and scales to 1200 x 1200 JPEG quality 90. It auto-orients, removes EXIF, ICC, XMP and IPTC profiles, and writes no metadata. The pixels are the sRGB baseline. HTML bodies, wrong formats, small images and oversized bodies leave the playlist usable and show the unavailable state. `CoverUpdatedAt` doubles as the explicit removal marker: a null path with a null time was never cached, a null path with a time was removed by the user.

A custom upload replaces only `CoverImagePath` and sets `CoverIsCustom`; the source cache stays for Use source. Removing deletes both local files, clears the active path and leaves every remote Jellyfin image alone. Replacing, resetting or removing a cover marks each configured Jellyfin target queued for the next publish.

`PlaylistCoverUploads` stores one row per playlist and Jellyfin target: `uploaded`, `queued`, `refused`, `not_published` or `failed`, with the optional HTTP status and the cover version it belongs to. JellyfinSync reads the normalized cache file, base64 encodes it with `image/jpeg`, and records the result. A 413 or a dead server never fails the publish and never deletes the previous remote image. When no local cover exists, the next publish records `not_published` and leaves the remote image in place. Playlist deletion removes both local cache files and every `PlaylistCoverUploads` row with the playlist.

## Archive profiles and formats

`ArchiveProfileStore` owns the named extra destinations. `ArchiveCopyService`
writes one copy per enabled profile and keeps `TrackArchiveCopies` true when a
file moves or is deleted. `ArchiveCopier.ParseFormat` accepts
`container`, `container:bitrate` (`opus:128`, `mp3:160`) and
`container:codec` or `container:codec:bitrate` (`m4a:alac`,
`mp3:libmp3lame:160`). `BuildArgs` passes the bitrate to libopus, libmp3lame,
the AAC encoder or a custom codec; FLAC keeps its lossless settings. A failed
profile copy is a warning on the track (`archive copy failed (<profile>): ...`),
never a failed download.

The schema has `ArchiveProfiles` and `TrackArchiveCopies` plus a unique
`(TrackId, ProfileId)` index. `SchemaPatcher` creates both tables and their
indexes for existing databases; `EnsureCreated` covers fresh ones. The default
archive deliberately stays on `Tracks.ArchivePath`, so a database from before
profiles needs no data migration and an install with no extra profiles behaves
exactly as before.

Deletion is name-wise by hard link semantics: removing one playlist's
row removes that playlist's file name only, and both `RemoveTrackAsync`
and `DeleteAsync` keep any path another row still references (primary
and archive paths both count). The per-track remove dialog on the
playlist page picks between "remove from the playlist", "delete the
file but keep the track" (`DeleteTrackFilesAsync`: the files go, the row
resets to pending) and "delete the file and remove the track"; the latter
takes the primary download and its archive copy. No central pool exists;
playlist folders stay standard.

The setting `dedup_enabled` (default on) toggles the whole feature from
the Advanced page. `Tracks.MelodyId` carries a plain (non-unique) index:
the same source track legitimately lives in several playlists, and a
SchemaPatcher step migrates older databases that had the unique one.

## Database concurrency

SQLite starts in rollback-journal mode, where a read transaction blocks a write. A playlist page reading thousands of rows while a download run writes track status would wait out the 30 second busy timeout and fail with `database is locked`, leaving the row in `in_progress`. `SqliteDatabase.EnableWalAsync` runs at startup, before the first context is created, and switches the database file to WAL. The mode persists in the file, so later connections read while one writer writes. The connection string keeps a 30 second `Default Timeout`, and a busy write is retried a few times. The retries share one budget (`SqliteDatabase.BusyRetryBudget`), so a database that stays locked costs one budget instead of one budget per attempt.

## Claims and stale rows

A track row in `in_progress` is held by a download that is running. The row survives a crash, so the row alone cannot tell a live download from a dead one: `LiveTrackClaims` holds the claims that are live in this process, and the download pipeline registers a track before it claims the row.

- Startup resets every `in_progress` row to pending. Nothing can be in flight at startup, so they are all stale.
- A new run resets only the claims nobody holds. A single-track download that is running right now keeps its row, and the run leaves that track alone instead of downloading it a second time.
- The coordinator's ETA is paced by the run's own progress, not by the playlist's total download count. A playlist that was mostly downloaded before says nothing about how fast the current run moves.

## Database restore

A database in WAL mode is three files: the database, its `-wal` and its `-shm`. Replacing only the database and leaving the log behind means the next connection replays the old log over the new file: the restored rows are gone and the old ones are back, with `integrity_check` reporting that everything is fine.

The import therefore never touches the live database. `DatabaseBackupService.ImportZipAsync` validates the uploaded zip and stages it next to the live file as `<database>.pending-restore`. The next start applies it: `DatabaseRestore.Apply` runs before the first connection opens, folds the write-ahead log into the live database, removes the sidecars, parks the live file as `<database>.<timestamp>.<id>.preimport.bak` and moves the staged file into place. Work done after the export is not in the imported copy; the parked file keeps it. A staged file without a schema is rejected and the live database stays as it is. A staged import can be discarded before the restart (`DiscardPendingRestoreAsync`); the live database was never touched, so that is the way back.

## Dependency injection

The `MelodyBridge.Application` project provides extension methods for registering services.

### `AddMelodyBridge()`

Registers core services: `DownloadManager`, `SyncEngine`, library scanner, M3U generator, and all infrastructure services including:
- `PlaylistStore`: playlist snapshots, sync modes, `DownloadMissingAsync`, auto-sync due logic
- `DownloaderRegistry`: plugin enable/priority state (DB-persisted)
- `SyncJobRunner`: orchestrates sync jobs (resolve downloaded tracks → M3U / media server)
- `AutoSyncBackgroundService`: syncs playlists whose per-playlist interval has elapsed
- `ScanSchedulingBackgroundService`: scheduled library path scans
- `SyncJobSchedulingBackgroundService`: runs sync jobs whose schedule (preset or cron) is due; jobs only run while the app runs. A never-run job is anchored at `SyncJobs.CreatedAt`, so a new scheduled job first runs at its next fire (a job created while the app was off catches up), and the Sync jobs card shows that next run
- `DataChangeTracker`: a process-wide write stamp; every store write bumps it and the playlist page reloads when it moved, so changes made by another circuit or a background pass reach an open page without polling the database every second
- `SpotifySourceProvider`, `YouTubeSourceProvider`, `YouTubeChannelCleaner`: playlist sources and YouTube channel normalization
- `PlaylistSourcesService`: multi-source provenance merging, canonical URL checks, safe removal
- `SpotifyWebWriteClient`, `SpotifyWriteBackService`, `SpotifyWriteBackTask`: opt-in `sp_dc` write-back with safety guards and scheduling

### `AddMediaServerSyncs()`

Registers every media server sync plugin (Jellyfin, Plex, Subsonic) plus the kind-based directory factory, their settings and user directories, each with its own `HttpClient` via `AddHttpClient`.

### Usage in `Program.cs`

```csharp
builder.Services.AddMelodyBridge();
builder.Services.AddMediaServerSyncs();
```

## Community endpoint manifest

Community services move their hosts and opaque API paths without warning. Those URLs have three layers:

1. The built-in default in the plugin client. It keeps a fresh install and an offline server working.
2. `endpoints/endpoints.json`, signed into `endpoints/endpoints.signed.json` and fetched from the repository's raw GitHub URL. The app verifies the ECDSA P-256 signature with the public key in `EndpointManifestVerifier` before using a value.
3. The plugin setting. A value the user saved always wins over the manifest.

The catalog fetches shortly after startup and every six hours. It stores the last verified envelope in the `DownloaderSettings` table under the `endpoints` provider, so a restart or a GitHub outage keeps the last known good URLs. A missing plugin or key is normal and returns the caller's default.

Plugins resolve values through `EndpointResolver.ResolveAsync(config, catalog, pluginId, key, fallback, ct)`. Current entries cover Jumo, Rhythmax, Monochrome, FLAC Music, Lucida, the public Tidal token worker and the Spotify TOTP secrets URL. Adding a plugin does not require a code change to the manifest reader: add its id and keys to the JSON, then read them with the same helper.

Manifest values must be absolute `http`/`https` URLs, absolute paths, or a plain host for keys such as `server_domain`. Anything else is ignored.

### Signing the manifest

The private key never enters the repository. Set it as the `ENDPOINTS_SIGNING_KEY` GitHub secret. When `endpoints/endpoints.json` changes on `main`, the `Sign endpoint manifest` workflow signs the exact file bytes and commits `endpoints/endpoints.signed.json`. For local work, put the key outside git and run:

```bash
node scripts/sign-endpoints.mjs --key /path/to/private-key.pem
```

The Plugins page shows the current source (built-in, cache or remote), the manifest date and the last check under Routing and tools.

## Testing

The suite is **NUnit 4** with **Moq** for UI-level DI mocks only.

### Honest-test rules

::: info Why these rules
Each rule exists because a shortcut that looks harmless produces tests
that pass while the feature is broken: in-memory providers hide SQL
behavior, mocks hide what the code actually writes, and shallow
assertions trust cached objects that were never saved.
:::

1. **No InMemory provider for persistence logic**: playlist/store tests use real SQLite files (`UseSqlite("Data Source=...")`), deleted in teardown
2. **Live tests hit the real network**: real open.spotify.com fetches, real yt-dlp downloads (`[Category("Live")]`, CI runs them in a separate job)
3. **Assertions read back from disk or a fresh DbContext**: nothing is asserted from in-memory cached objects
4. **Downloaded files are validated deeply**: the MELODY_ID tag is read from the actual bytes, durations ffprobe-validated

### Running tests

::: code-group
```bash [Fast suite]
# CI default: use NUnit.Where with ci.runsettings so NUnit3TestAdapter
# does not hit its 2,000-test AssemblySelectLimit and silently run Live suites.
dotnet test MelodyBridge.sln -c Release --settings MelodyBridge.Tests/ci.runsettings -- NUnit.Where="namespace !~ /Tests\.Integration/ && cat != Live"
```

```bash [Live suite]
# needs yt-dlp on PATH + ffprobe; the slskd tests also need
# SLSKD_URL, SLSKD_API_KEY and SLSKD_DOWNLOADS_PATH; the premium tests
# need QOBUZ_TOKEN (or qobuz-dlp's token file) plus QOBUZ_DLP_COMMAND,
# DEEMIX_COMMAND, DEEMIX_DOWNLOADS_PATH and DEEMIX_CLI_JS for deemix,
# and a logged-in tiddl (TIDDL_COMMAND, TIDDL_PATH) for Tidal
# (each group is skipped without its setup)
dotnet test MelodyBridge.sln --filter "Category=PlaylistStore|Category=Live"
```
:::

### Test organization

```
MelodyBridge.Tests/
├── Core/                   # Model and enum tests
├── Infrastructure/        # Scanner, tagger, M3U, DB context tests
│   ├── LibraryScannerTests.cs       # Real tagged MP3s: register + move/update identity
│   ├── M3uGeneratorTests.cs         # Read-back of produced .m3u files
│   ├── JellyfinSyncTests.cs         # Media-server sync clients: Jellyfin,
│   ├── PlexSyncTests.cs             # Plex, Subsonic. Unit tests run against
│   ├── SubsonicSyncTests.cs         # ScriptedHandler, a shared scripted HTTP
│   ├── MediaServerDirectoryTests.cs # boundary; Live tests boot real docker
│   │                                # containers (Category=Live, images must
│   │                                # be pulled; the Plex one reads PLEX_TOKEN)
│   ├── TaglibHelperTests.cs         # Tag reading/writing
│   ├── TaglibMelodyIdFormatsTests.cs # Real ffmpeg files: MP3, FLAC, Opus, M4A roundtrips
│   ├── StatelessRecoveryTests.cs    # Wipe db, re-add, relink, zero redownloads
│   └── DbContextTests.cs
├── Services/
│   ├── PlaylistStoreLiveTests.cs    # Live Spotify fetch, real SQLite
│   ├── PlaylistStoreSyncModeTests.cs # Additive/Mirror with real SQLite
│   ├── MelodyIdsTests.cs           # Deterministic id format table
│   ├── IsrcResolverTests.cs        # Deezer enrichment ranking and caching
│   ├── SpotifySourceProviderTests.cs
│   └── SyncEngineTests.cs
├── ApplicationServices/        # Waterfall behavior
│   ├── DownloadManagerQualityTests.cs # Real MP3s: band gate accepts/rejects
│   ├── DownloadManagerRobustnessTests.cs # Throwing plugins, duration gate,
│   │                                  # non-audio rejection, alternatives
│   ├── SearchRankerTests.cs        # Candidate ranking + duration proximity
│   ├── DownloadCoordinatorTests.cs # Pause/resume/cancel, max concurrency
│   └── QualityRouterTests.cs       # Plugin manifests and routing order
├── Integration/
│   ├── YtDlpDownloaderLiveTests.cs  # Live search/download/tag/ffprobe
│   ├── DownloadMissingAsyncTests.cs # Real plugin writing real tagged files
│   ├── IsrcResolutionTests.cs       # Resolve, pass to the plugin, persist
│   └── SyncJobRunnerTests.cs        # Real .m3u on disk + run history
└── Server/
    ├── UiTests/            # bUnit component tests
    └── SyncControllerTests.cs
```

### Adding new tests

1. Create a new `.cs` file in the appropriate folder under `MelodyBridge.Tests/`
2. Add `[TestFixture]` / `[Test]` attributes; tag live tests with `[Category("Live")]`
3. Follow the honest-test rules above
4. Run with `dotnet test` to verify

## Live full-stack E2E testing

`./scripts/run-live-e2e.sh` boots the real stack on localhost: the official Jellyfin generic Linux amd64 tarball, MelodyBridge, and MelodyBrain with the real Lite 1M bundle. It downloads real tracks through the app's own waterfall and runs seven scenarios: connection sharing and downloads, library sync and radio feedback, a live Jellyfin playback session with autoplay and prefetch, Smart Shuffle, favorite promotion with cleanup and unlike, the freshly built MelodyBrain Jellyfin 12 plugin installed in the real server, and the MelodyBrain Navidrome plugin with sonic similarity. The runner builds the Jellyfin plugin, verifies its two-file package, installs it into Jellyfin's plugin folder, configures it through Jellyfin's plugin API, and drives real plugin library sync, playback events, favorites, similar tracks, playlist extend, and undo. `--with-navidrome` also builds `melodybrain.ndp`, boots real Navidrome, and checks the OpenSubsonic `sonicSimilarity` extension, `getSimilarSongs2`, `getSonicSimilarTracks`, `findSonicPath`, and scrobbling against the live Hub. Run it locally before a beta or stable release. It is deliberately not part of CI: it needs network access, yt-dlp, ffmpeg, the .NET 10 SDK, Go for the Navidrome leg, about 1 GB of disk, and a few minutes of real downloads.

Heavy assets live in `.e2e-cache/shared/` (the Jellyfin binary, the clean Jellyfin baseline, and a link to the real Lite bundle). Every run gets a fresh `.e2e-cache/run-current/` with real SQLite databases, music folders and logs. `--clean-cache` rebuilds the Jellyfin baseline. The whole cache is gitignored.

The suite never fakes the servers, the model or the audio. If a scenario fails, fix the application and rerun. Do not weaken or skip an assertion to get a green run. The harness lives in `e2e/MelodyStack.LiveE2E` and is not part of `MelodyBridge.sln`, so a normal `dotnet test` never starts it.

## Adding a new downloader plugin

1. Create a class implementing `IDownloader` in `MelodyBridge.Infrastructure/Downloaders/`.
2. Register it: `services.AddSingleton<IDownloader, YourPlugin>();`
3. It appears in the UI (Downloads page) automatically with enable/priority controls.
4. If it talks to a community service, read its URLs through `EndpointResolver.ResolveAsync` and add the defaults to `endpoints/endpoints.json`. The plugin works without a manifest entry.
5. Add tests in `MelodyBridge.Tests/Integration/`.

## Adding a new playlist source

1. Create a class implementing `ISourceProvider` in `MelodyBridge.Infrastructure/Services/`.
2. Register it: `services.AddSingleton<ISourceProvider, YourProvider>();`
3. `PlaylistStore.AddOrRefreshAsync(url)` will route by `CanHandle`.

## Adding a new media server plugin

1. Create a class implementing `IMediaServerSync` in `MelodyBridge.Infrastructure/MediaServers/`, one per `Name`.
2. Register it via `AddMediaServerSyncs()` in `ServiceCollectionExtensions`.
3. Add tests in `MelodyBridge.Tests/Infrastructure/`: unit tests with the shared `ScriptedHandler`, live tests in a `[Category("Live")]` fixture that boots a real container.
