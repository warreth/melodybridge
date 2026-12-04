# Quick start

MelodyBridge runs in Docker. You need Docker or Podman, nothing else.

::: code-group
```bash [Docker]
mkdir melodybridge && cd melodybridge
wget https://melodybridge.app/compose.yml
docker compose up -d
```

```bash [Podman]
mkdir melodybridge && cd melodybridge
wget https://melodybridge.app/compose.yml
podman compose up -d
```
:::

That starts two containers on one internal network: MelodyBridge on
http://localhost:3333, and FlareSolverr, the Cloudflare solver that the Lucida
plugin needs. The port binds to `127.0.0.1`, so the app is not reachable from
other machines until you put a reverse proxy in front of it.

The first start creates a `./data` folder next to the compose file:

- `./data/music` for downloads
- `./data/playlists` for M3U output
- `./data/app` for the SQLite database

Point Jellyfin, Plex or Navidrome at `./data/music` and they will see everything
MelodyBridge downloads.

## Your first download

On the first start MelodyBridge asks whether you want the simple or the advanced
interface. Simple keeps the app to playlists, downloads, attention, sources and
a basic sync jobs page, and gives you a two-step checklist. Advanced exposes the
library, diagnostics and every setting. You can switch at any time from the
switch at the top of the sidebar or from Settings, Appearance.

<div class="steps">
<div class="step" data-step="1">
<strong>Add a playlist</strong>
<p>Open <b>Playlists</b> and paste a public Spotify, YouTube, Apple Music, Tidal, Qobuz, Deezer, SoundCloud or ListenBrainz playlist link. Press <b>Fetch &amp; save</b>; MelodyBridge stores the track list in its local database.</p>
</div>
<div class="step" data-step="2">
<strong>Download the music</strong>
<p>Open the playlist and press <b>Download missing</b>. The providers search for each track, the plugins download it, and the list fills in with the real quality of every file.</p>
</div>
<div class="step" data-step="3">
<strong>Publish it</strong>
<p>Create a publish profile for your M3U player or media server, then a sync job that ticks it. One job can tick several profiles. More about that in <a href="/publishing">Publishing playlists</a>.</p>
</div>
</div>

<img src="/screens/playlists.webp" alt="Playlists page with saved playlists and their download progress" width="800">

## The three profiles

They sound alike, but each one answers a different question.

| Profile | What it is | Where |
|---|---|---|
| Media server connection | One Jellyfin, Plex or Subsonic server: URL and credentials | Settings, Media servers |
| Archive profile | One local second copy in its own folder and format | Library |
| Publish profile | One destination for a sync job: an M3U file or one media server, with its own playlist name, source copy and path rules | Sync jobs, Publish profiles |

A sync job ticks one or more publish profiles. Tick one per destination: the
M3U file, Jellyfin, Plex, Navidrome. Each profile keeps its own path rules, so
changing the M3U player's mount never changes what Jellyfin sees.

The **Source** field on a publish profile is optional. Leave it on **Primary
library** for the normal download. Choose an archive profile when that
destination should get the FLAC or Opus copy instead. Missing archive copies are
skipped and reported, never replaced by the primary file.

## One song at a time

Need a single track rather than a playlist? Open **Downloads** and press
**Download a song**. Pick the built-in **Downloads** playlist or any playlist,
search by artist and title, then pick the exact recording in the source picker,
or paste a YouTube, SoundCloud or Bandcamp link. The file lands in the chosen
playlist with the same tags and `MELODY_ID` as a playlist download and joins the
library at once. Songs in Downloads stay there until you like them or add them
to a fixed playlist; the playlist's cleanup policy keeps the temporary folder
under control.

::: tip Paths inside the container
MelodyBridge only sees the container side of your volumes, so every path you type
in the app is a container path: the music folder is `/music`, not `C:\Music` or
`/home/you/Music`. If your media server runs on the same machine as Docker, use
`http://host.docker.internal:8096` (Jellyfin), `:32400` (Plex) or `:4533`
(Navidrome) as its server URL.
:::

## What next

- [Docker deployment](/docker) for the beta channel, the dev setup, a manual
  build and what every volume and environment variable does.
- [How it works](/concepts) for the download waterfall, the quality checks and
  how your library survives a database wipe.
- [Publishing playlists](/publishing) for the sync job editor, publish profiles and schedules.
- [Accounts and imports](/accounts) when you want private playlists or liked
  songs, not just public links.
