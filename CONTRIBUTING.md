# Contributing to MelodyBridge

Thanks for lending a hand. This page covers the practical bits; the
[developer guide](docs/developer.md) has the full architecture, plugin
interfaces and testing rules.

## Run the app from source

```bash
dotnet run --project MelodyBridge.Server
```

yt-dlp must be on PATH (`pip3 install --user --break-system-packages yt-dlp`).
Docker users can skip all of that: `compose.yml` runs the published image,
`compose.dev.yml` builds from your checkout for development.

## Tests

```bash
dotnet test MelodyBridge.sln --filter "FullyQualifiedName!~Tests.Integration&Category!=Live"
```

Live tests need yt-dlp and ffmpeg on PATH and hit the real network. The
slskd live tests need a connected slskd instance (`SLSKD_URL`,
`SLSKD_API_KEY`, `SLSKD_DOWNLOADS_PATH`), the Qobuz tests a token
(`QOBUZ_TOKEN` or qobuz-dlp's token file) plus `QOBUZ_DLP_COMMAND`, and the
Deezer CLI tests `DEEMIX_COMMAND`, `DEEMIX_DOWNLOADS_PATH` and
`DEEMIX_CLI_JS`. Each group skips without its setup:

```bash
dotnet test MelodyBridge.sln --filter "Category=PlaylistStore|Category=Live"
```

The rules that matter: real SQLite files (never the InMemory provider for
persistence logic), assertions read back from disk or a fresh DbContext,
and downloaded files validated by their actual bytes.

## Site

The website in [site/](site/) is plain HTML, CSS and JavaScript. There is no
build step and no package manager:

```bash
bash scripts/sync-shared-ui.sh --check
node scripts/check-site.mjs
python3 -m http.server 8000 -d site
```

Open http://localhost:8000. The check covers local links, required files,
the sitemap, the published compose copy and the copy rules. GitHub Pages
deploys `site/` from `main` through `.github/workflows/pages.yml`.

The production compose file is `compose.yml`. The copy users download is
`site/compose.yml`; the two must stay identical:

```bash
bash scripts/check-compose-drift.sh
```

`compose.dev.yml` is the development build file. The published stack is
`compose.yml`, with `docker-compose.yml` and `site/compose.yml` kept identical.

## Pull requests

Small, focused PRs land fastest. Split unrelated changes across PRs, keep
the commit messages human (say what and why), and add a test for anything
that could regress. Open an issue first for big design changes.
