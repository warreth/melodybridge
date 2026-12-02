<p align="center"><img src="logo.svg" width="128" alt="MelodyBridge logo" /></p>

# MelodyBridge

Self-hosted music toolbox: fetch playlists from Spotify or YouTube, download the tracks through a plugin waterfall, and publish them as M3U, Jellyfin, Plex or Navidrome playlists.

<p align="center">
  <a href="https://github.com/warreth/melodybridge/pkgs/container/melodybridge"><img src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fipitio.github.io%2Fbackage%2Fwarreth%2Fmelodybridge%2Fmelodybridge.json&query=%24.downloads&label=Total%20Downloads&color=blue" alt="Total Docker downloads"></a>
  <a href="https://github.com/warreth/melodybridge/pkgs/container/melodybridge"><img src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fipitio.github.io%2Fbackage%2Fwarreth%2Fmelodybridge%2Fmelodybridge.json&query=%24.downloads_day&label=Daily%20Downloads&color=teal" alt="Daily Docker downloads"></a>
</p>

![MelodyBridge dashboard](docs/public/screens/home.webp)

## Quick start

You need Docker (or Podman) and nothing else. No clone required:

```bash
mkdir melodybridge && cd melodybridge
wget https://melodybridge.app/compose.yml
docker compose up -d
```

Open http://localhost:3333, add a playlist, press Download.

Podman works the same: `podman compose up -d`.

## Documentation

Full documentation lives at https://docs.melodybridge.app.

## Development

```bash
git clone https://github.com/warreth/melodybridge.git
cd melodybridge
dotnet run --project MelodyBridge.Server
```

Testing and architecture are covered in the [developer guide](docs/developer.md).

## License

AGPL v3, see [LICENSE](LICENSE).