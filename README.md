<p align="center"><img src="logo.svg" width="112" alt="MelodyBridge logo" /></p>

# MelodyBridge

Self-hosted music toolbox: fetch playlists from Spotify, YouTube and other
sources (even combining multiple sources in one playlist), download the tracks
through a plugin waterfall, and publish them as M3U, Jellyfin, Plex or
Navidrome playlists. Optional Spotify write-back can push curated playlists and
Liked Songs back to Spotify.

<p align="center">
  <a href="https://github.com/warreth/melodybridge/pkgs/container/melodybridge"><img src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fipitio.github.io%2Fbackage%2Fwarreth%2Fmelodybridge%2Fmelodybridge.json&query=%24.downloads&label=Total%20Docker%20downloads&color=blue" alt="Total Docker downloads"></a>
  <a href="https://github.com/warreth/melodybridge/pkgs/container/melodybridge"><img src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fipitio.github.io%2Fbackage%2Fwarreth%2Fmelodybridge%2Fmelodybridge.json&query=%24.downloads_day&label=Daily%20Docker%20downloads&color=teal" alt="Daily Docker downloads"></a>
</p>

![MelodyBridge dashboard](site/assets/screens/dashboard.webp)

## Quick start

You need Docker or Podman and nothing else. No clone required:

```bash
mkdir melodybridge && cd melodybridge
wget https://melodybridge.app/compose.yml
docker compose up -d
```

Open http://localhost:3333, add a playlist, press Download missing.

The full stack `compose-stack.yml` adds MelodyBrain for discovery. Both files
use local `./data` folders, run without API keys on the private/Docker network,
and bind to localhost only (put a reverse proxy with authentication in front
before exposing either app externally).

## Documentation

- [Guide](https://melodybridge.app/guide.html): Docker, modes, accounts,
  multi-source playlists, downloads, Liked Songs, two-way sync, Spotify
  write-back and publishing.
- [API](https://melodybridge.app/api.html): the `/api/v1` contract.
- [Developer guide](docs/developer.md): architecture, plugin interfaces and
  testing rules.

## Development

```bash
git clone https://github.com/warreth/melodybridge.git
cd melodybridge
dotnet run --project MelodyBridge.Server
```

The site in `site/` is plain HTML, CSS and JavaScript. Run
`node scripts/check-site.mjs` before you commit site changes. See
[CONTRIBUTING.md](CONTRIBUTING.md) for the test commands.

## License

AGPL v3, see [LICENSE](LICENSE).
