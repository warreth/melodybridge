#!/usr/bin/env bash
# Real full-stack end-to-end run for MelodyBridge + MelodyBrain + Jellyfin.
#
# This suite boots three real servers on localhost, downloads real audio
# through MelodyBridge's own plugin waterfall, and drives the real
# Jellyfin/MelodyBrain APIs. It is local-only on purpose: GitHub Actions
# must never run it (see AGENTS.md and docs/developer.md).
#
# Usage:
#   ./scripts/run-live-e2e.sh                 # normal cached run
#   ./scripts/run-live-e2e.sh --clean-cache   # rebuild the Jellyfin baseline
#   ./scripts/run-live-e2e.sh --with-navidrome # also boot real Navidrome + WASM plugin
#   ./scripts/run-live-e2e.sh --brain-root ../MelodyBrain
#
# Environment overrides: E2E_JELLYFIN_PORT, E2E_BRIDGE_PORT,
# E2E_BRAIN_PORT, E2E_NAVIDROME_PORT, E2E_BASELINE_PORT,
# E2E_JELLYFIN_VERSION, E2E_WITH_NAVIDROME.
set -Eeuo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BRAIN_ROOT="${MELODYBRAIN_ROOT:-}"
CLEAN_CACHE=0
WITH_NAVIDROME="${E2E_WITH_NAVIDROME:-0}"

# The Jellyfin 12 plugin targets .NET 10. Prefer the user-space SDK when it
# is installed there, while leaving the MelodyBridge and Hub apps on net8.0.
if [[ -x "$HOME/.dotnet/dotnet" ]] \
  && "$HOME/.dotnet/dotnet" --list-sdks 2>/dev/null | grep -q '^10\.'; then
  export PATH="$HOME/.dotnet:$PATH"
fi

while [[ $# -gt 0 ]]; do
  case "$1" in
    --clean-cache) CLEAN_CACHE=1; shift ;;
    --with-navidrome) WITH_NAVIDROME=1; shift ;;
    --brain-root) BRAIN_ROOT="${2:?--brain-root needs a path}"; shift 2 ;;
    --help|-h)
      sed -n '2,20p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
      exit 0
      ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

if [[ -z "$BRAIN_ROOT" ]]; then
  for candidate in "$ROOT/../MelodyBrain" "$ROOT/../melodybrain"; do
    if [[ -f "$candidate/server/MelodyBrain.sln" ]]; then
      BRAIN_ROOT="$candidate"
      break
    fi
  done
fi
if [[ -z "$BRAIN_ROOT" || ! -f "$BRAIN_ROOT/server/MelodyBrain.sln" ]]; then
  echo "Could not find the MelodyBrain checkout next to MelodyBridge." >&2
  echo "Run with --brain-root /path/to/MelodyBrain." >&2
  exit 2
fi
BRAIN_ROOT="$(cd "$BRAIN_ROOT" && pwd)"
ROOT="$(cd "$ROOT" && pwd)"

CACHE="$ROOT/.e2e-cache"
SHARED="$CACHE/shared"
RUN="$CACHE/run-current"
BASELINE="$SHARED/jellyfin-baseline"
JELLYFIN_BIN="$SHARED/jellyfin-bin"
NAVIDROME_BIN="$SHARED/navidrome-bin"
MODEL="$SHARED/melodybrain-model"
RUN_ID="$(date +%Y%m%d-%H%M%S)"
JF_PORT="${E2E_JELLYFIN_PORT:-18100}"
BRIDGE_PORT="${E2E_BRIDGE_PORT:-18101}"
BRAIN_PORT="${E2E_BRAIN_PORT:-18102}"
ND_PORT="${E2E_NAVIDROME_PORT:-18103}"
BASELINE_PORT="${E2E_BASELINE_PORT:-18110}"
JELLYFIN_URL="http://127.0.0.1:$JF_PORT"
BRIDGE_URL="http://127.0.0.1:$BRIDGE_PORT"
BRAIN_URL="http://127.0.0.1:$BRAIN_PORT"
NAVIDROME_URL="http://127.0.0.1:$ND_PORT"
NAVIDROME_USER="e2e-admin"
NAVIDROME_PASS="MelodyBrainE2E!2026"
FFMPEG="$(command -v ffmpeg || true)"
FFPROBE="$(command -v ffprobe || true)"
E2E_PROJECT="$ROOT/e2e/MelodyStack.LiveE2E/MelodyStack.LiveE2E.csproj"
PLUGIN_PROJECT="$BRAIN_ROOT/plugins/jellyfin/src/MelodyBrain.JellyfinPlugin/MelodyBrain.JellyfinPlugin.csproj"
PLUGIN_VERSION=""
# The tag only names the built zip. It follows the current MelodyBrain
# release line and can be pointed at a stable tag before cutting it, for
# example E2E_PLUGIN_TAG=v1.0.0 ./scripts/run-live-e2e.sh --with-navidrome.
PLUGIN_TAG="${E2E_PLUGIN_TAG:-v1.0.0-beta9}"
PLUGIN_DIR=""
PLUGIN_ZIP=""
JELLYFIN_DOWNLOAD_DIR="https://repo.jellyfin.org/files/server/linux/latest-stable/amd64/"

LOG_JF=""
LOG_BRIDGE=""
LOG_BRAIN=""
LOG_ND=""
declare -a PIDS=()
declare -a PID_NAMES=()

say() { printf '\n\033[1m%s\033[0m\n' "$*"; }
fail() { printf '\n\033[31mERROR: %s\033[0m\n' "$*" >&2; exit 1; }

require() {
  command -v "$1" >/dev/null 2>&1 || fail "Missing required command: $1"
}

cleanup() {
  local status=$?
  trap - EXIT INT TERM
  if [[ ${#PIDS[@]} -gt 0 ]]; then
    say "Stopping live servers"
    local index
    for ((index=${#PIDS[@]}-1; index>=0; index--)); do
      local pid="${PIDS[$index]}"
      local name="${PID_NAMES[$index]}"
      if kill -0 "$pid" 2>/dev/null; then
        echo "  stop $name (pid $pid)"
        kill -TERM "$pid" 2>/dev/null || true
      fi
    done
    local waited=0
    while [[ $waited -lt 20 ]]; do
      local alive=0
      for pid in "${PIDS[@]}"; do
        if kill -0 "$pid" 2>/dev/null; then alive=1; break; fi
      done
      [[ $alive -eq 0 ]] && break
      sleep 1
      waited=$((waited + 1))
    done
    for pid in "${PIDS[@]}"; do
      if kill -0 "$pid" 2>/dev/null; then
        echo "  force kill $pid"
        kill -KILL "$pid" 2>/dev/null || true
      fi
    done
    wait 2>/dev/null || true
  fi
  # Catch a helper process that outlived its parent, with paths/ports specific
  # to this run so nothing else on the machine can match.
  pkill -f "jellyfin --datadir $RUN/jellyfin/data" 2>/dev/null || true
  pkill -f "MelodyBridge.Server.dll --urls $BRIDGE_URL" 2>/dev/null || true
  pkill -f "MelodyBrain.Api.dll --urls $BRAIN_URL" 2>/dev/null || true
  pkill -f "navidrome --datafolder $RUN/navidrome/data" 2>/dev/null || true
  if [[ $status -ne 0 ]]; then
    echo
    echo "Run failed (exit $status)."
    for pair in "jellyfin:$LOG_JF" "melodybridge:$LOG_BRIDGE" "melodybrain:$LOG_BRAIN" "navidrome:$LOG_ND"; do
      local name="${pair%%:*}"
      local file="${pair#*:}"
      if [[ -n "$file" && -f "$file" ]]; then
        echo
        echo "--- $name log (last 80 lines) ---"
        tail -n 80 "$file" || true
      fi
    done
  fi
  exit "$status"
}
trap cleanup EXIT INT TERM

check_port_free() {
  local port="$1"
  python3 - "$port" <<'PY'
import socket, sys
port = int(sys.argv[1])
sock = socket.socket()
sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
try:
    sock.bind(("127.0.0.1", port))
except OSError:
    raise SystemExit(1)
finally:
    sock.close()
PY
}

wait_for_http() {
  local name="$1" url="$2" pattern="$3" timeout="${4:-180}" header="${5:-}"
  local deadline=$((SECONDS + timeout))
  while [[ $SECONDS -lt $deadline ]]; do
    local body=""
    if [[ -n "$header" ]]; then
      body="$(curl -fsS -m 5 -H "$header" "$url" 2>/dev/null || true)"
    else
      body="$(curl -fsS -m 5 "$url" 2>/dev/null || true)"
    fi
    if [[ -n "$body" && "$body" == *"$pattern"* ]]; then
      echo "  $name is ready"
      return 0
    fi
    sleep 1
  done
  fail "$name did not answer at $url within ${timeout}s"
}

say "MelodyBridge + MelodyBrain live E2E"
echo "  MelodyBridge: $ROOT"
echo "  MelodyBrain:  $BRAIN_ROOT"
echo "  Cache:        $CACHE"
echo "  Run id:       $RUN_ID"
echo "  Ports:        Jellyfin $JF_PORT, MelodyBridge $BRIDGE_PORT, MelodyBrain $BRAIN_PORT"

for command in dotnet curl python3 tar ffmpeg ffprobe yt-dlp node; do require "$command"; done
if [[ "$WITH_NAVIDROME" == "1" ]]; then
  require go
  echo "  Navidrome:    enabled on port $ND_PORT"
fi
[[ -n "$FFMPEG" && -n "$FFPROBE" ]] || fail "ffmpeg and ffprobe must be on PATH."
dotnet --list-sdks | grep -q '^10\.' \
  || fail "The MelodyBrain Jellyfin 12 plugin needs the .NET 10 SDK (dotnet --list-sdks)."
PORTS_TO_CHECK=("$JF_PORT" "$BRIDGE_PORT" "$BRAIN_PORT" "$BASELINE_PORT")
if [[ "$WITH_NAVIDROME" == "1" ]]; then
  PORTS_TO_CHECK+=("$ND_PORT")
fi
for port in "${PORTS_TO_CHECK[@]}"; do
  check_port_free "$port" || fail "Port $port is already in use."
done

mkdir -p "$CACHE" "$SHARED"
say "Shared cache"

# ---- Jellyfin binary -------------------------------------------------
if [[ ! -x "$JELLYFIN_BIN/jellyfin" ]]; then
  echo "  downloading the latest stable Jellyfin generic Linux amd64 tarball"
  listing="$(curl -fsSL "$JELLYFIN_DOWNLOAD_DIR")" || fail "Could not read the Jellyfin download listing."
  archive_name="$(printf '%s\n' "$listing" \
    | grep -oE 'jellyfin_[0-9.]+-amd64\.tar\.(xz|gz)' \
    | sort -V | tail -n 1)"
  [[ -n "$archive_name" ]] || fail "No Jellyfin amd64 tarball was listed at $JELLYFIN_DOWNLOAD_DIR"
  archive="$CACHE/$archive_name"
  if [[ ! -f "$archive" ]]; then
    curl -fL --retry 3 -o "$archive" "$JELLYFIN_DOWNLOAD_DIR$archive_name" \
      || fail "Could not download $archive_name"
  fi
  extract="$SHARED/jellyfin-extract"
  rm -rf "$extract"
  mkdir -p "$extract"
  case "$archive" in
    *.tar.xz) tar -xJf "$archive" -C "$extract" ;;
    *.tar.gz) tar -xzf "$archive" -C "$extract" ;;
    *) fail "Unknown Jellyfin archive type: $archive" ;;
  esac
  rm -rf "$JELLYFIN_BIN"
  mv "$extract/jellyfin" "$JELLYFIN_BIN"
  rm -rf "$extract"
  [[ -x "$JELLYFIN_BIN/jellyfin" ]] || fail "The Jellyfin archive did not contain the jellyfin binary."
  echo "  Jellyfin $( "$JELLYFIN_BIN/jellyfin" --version 2>/dev/null | head -n 1 )"
else
  echo "  Jellyfin binary cached: $( "$JELLYFIN_BIN/jellyfin" --version 2>/dev/null | head -n 1 )"
fi

# ---- Navidrome binary (optional, --with-navidrome) --------------------
if [[ "$WITH_NAVIDROME" == "1" ]]; then
  if [[ ! -x "$NAVIDROME_BIN/navidrome" ]]; then
    echo "  downloading the latest stable Navidrome linux_amd64 release"
    nd_url="$(python3 - <<'PY'
import json, urllib.request
req = urllib.request.Request(
    "https://api.github.com/repos/navidrome/navidrome/releases/latest",
    headers={"User-Agent": "melodybridge-live-e2e"},
)
with urllib.request.urlopen(req, timeout=30) as resp:
    data = json.loads(resp.read().decode("utf-8"))
for asset in data.get("assets", []):
    name = asset.get("name", "")
    if "linux_amd64" in name and name.endswith(".tar.gz"):
        print(asset["browser_download_url"])
        break
PY
)"
    [[ -n "$nd_url" ]] || fail "Could not locate a Navidrome linux_amd64.tar.gz release asset."
    nd_archive="$CACHE/navidrome-linux-amd64.tar.gz"
    curl -fL --retry 3 -o "$nd_archive" "$nd_url" || fail "Could not download Navidrome from $nd_url"
    nd_extract="$SHARED/navidrome-extract"
    rm -rf "$nd_extract"
    mkdir -p "$nd_extract"
    tar -xzf "$nd_archive" -C "$nd_extract"
    rm -rf "$NAVIDROME_BIN"
    mkdir -p "$NAVIDROME_BIN"
    nd_bin="$(find "$nd_extract" -type f -name navidrome | head -n 1)"
    [[ -n "$nd_bin" ]] || fail "Navidrome archive did not contain a navidrome binary."
    mv "$nd_bin" "$NAVIDROME_BIN/navidrome"
    chmod +x "$NAVIDROME_BIN/navidrome"
    rm -rf "$nd_extract"
  fi
  echo "  Navidrome binary cached: $("$NAVIDROME_BIN/navidrome" --version 2>/dev/null | head -n 1 || echo ready)"
fi

# ---- Real Lite 1M model ---------------------------------------------
if [[ ! -e "$MODEL" ]]; then
  local_bundle="$BRAIN_ROOT/trainer/build/beta/lite"
  if [[ -f "$local_bundle/bundle_meta.json" && -f "$local_bundle/brain.sqlite" ]]; then
    ln -s "$local_bundle" "$MODEL"
    echo "  linked the real Lite bundle from $local_bundle"
  else
    echo "  local Lite bundle missing; downloading the published beta bundle"
    archive="$CACHE/melodybrain-lite.tar.zst"
    if [[ ! -f "$archive" ]]; then
      curl -fL --retry 3 -o "$archive" \
        "https://huggingface.co/datasets/wa-th/melodybrain-models/resolve/main/beta/melodybrain-lite.tar.zst" \
        || fail "Could not download melodybrain-lite.tar.zst"
    fi
    model_tmp="$SHARED/melodybrain-model.tmp"
    rm -rf "$model_tmp"
    mkdir -p "$model_tmp"
    if command -v zstd >/dev/null 2>&1; then
      tar --zstd -xf "$archive" -C "$model_tmp"
    elif command -v unzstd >/dev/null 2>&1; then
      unzstd -c "$archive" | tar -xf - -C "$model_tmp"
    else
      python3 - "$archive" "$model_tmp" <<'PY'
import sys, tarfile
try:
    import zstandard
except ImportError:
    raise SystemExit(
        "No zstd tool and no Python zstandard module. Install zstd or run "
        "python3 -m pip install --user zstandard, then retry."
    )
archive, target = sys.argv[1], sys.argv[2]
with open(archive, "rb") as handle, zstandard.ZstdDecompressor().stream_reader(handle) as reader:
    with tarfile.open(fileobj=reader, mode="r|") as tar:
        try:
            tar.extractall(target, filter="data")
        except TypeError:
            tar.extractall(target)
PY
    fi
    # A published bundle extracts as a flat folder or a single child folder.
    source="$model_tmp"
    if [[ ! -f "$source/bundle_meta.json" ]]; then
      source="$(find "$model_tmp" -maxdepth 2 -name bundle_meta.json -printf '%h\n' | head -n 1)"
    fi
    [[ -n "$source" && -f "$source/bundle_meta.json" ]] || fail "The Lite archive did not contain bundle_meta.json."
    mv "$source" "$MODEL"
    rm -rf "$model_tmp"
  fi
else
  echo "  real Lite bundle cached: $MODEL"
fi

python3 - "$MODEL" <<'PY'
import json, sqlite3, sys
from pathlib import Path
root = Path(sys.argv[1]).resolve()
meta_path = root / "bundle_meta.json"
if not meta_path.is_file():
    raise SystemExit(f"ERROR: {meta_path} is missing")
meta = json.loads(meta_path.read_text())
if meta.get("tier") != "lite":
    raise SystemExit(f"ERROR: the model tier is {meta.get('tier')!r}, not 'lite'")
if int(meta.get("tracks", 0)) < 100000:
    raise SystemExit(f"ERROR: the model only has {meta.get('tracks')} tracks")
if "synthetic" in json.dumps(meta).lower() or "fixture" in json.dumps(meta).lower():
    raise SystemExit("ERROR: the model bundle looks synthetic")
sources = meta.get("sources") or {}
if not sources.get("listenbrainz_dump") or not sources.get("canonical_dump"):
    raise SystemExit("ERROR: the model has no real ListenBrainz/MusicBrainz sources")
brain = root / "brain.sqlite"
if not brain.is_file():
    raise SystemExit(f"ERROR: {brain} is missing")
connection = sqlite3.connect(f"file:{brain}?mode=ro", uri=True)
count = connection.execute("select count(*) from tracks").fetchone()[0]
connection.close()
if count < 100000:
    raise SystemExit(f"ERROR: brain.sqlite only holds {count} tracks")
print(f"  model verified: tier lite, {meta['tracks']:,} declared, {count:,} rows, "
      f"{meta['artists']:,} artists")
PY

# ---- Build ----------------------------------------------------------
say "Building the three parts"
dotnet build "$ROOT/MelodyBridge.Server/MelodyBridge.Server.csproj" -c Release --nologo -v minimal
dotnet build "$BRAIN_ROOT/server/src/MelodyBrain.Api/MelodyBrain.Api.csproj" -c Release --nologo -v minimal
dotnet build "$E2E_PROJECT" -c Release --nologo -v minimal

say "Building the real MelodyBrain Jellyfin 12 plugin"
[[ -f "$PLUGIN_PROJECT" ]] || fail "The MelodyBrain Jellyfin plugin project is missing at $PLUGIN_PROJECT."
PLUGIN_VERSION="$(bash "$BRAIN_ROOT/plugins/jellyfin/build.sh" --print-assembly-version "$PLUGIN_TAG")" \
  || fail "Could not map plugin tag $PLUGIN_TAG to a four-part version."
[[ "$PLUGIN_VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]] \
  || fail "Could not read a four-part plugin version for tag $PLUGIN_TAG."
echo "  plugin tag $PLUGIN_TAG maps to plugin version $PLUGIN_VERSION"
bash "$BRAIN_ROOT/plugins/jellyfin/build.sh" "$PLUGIN_TAG"
PLUGIN_ZIP="$(ls -1t "$BRAIN_ROOT"/plugins/jellyfin/dist/melodybrain-jellyfin-*.zip 2>/dev/null | head -n 1)"
[[ -n "$PLUGIN_ZIP" && -f "$PLUGIN_ZIP" ]] || fail "The Jellyfin plugin build produced no package."
echo "  plugin package: $PLUGIN_ZIP"

# ---- Jellyfin baseline ---------------------------------------------
if [[ $CLEAN_CACHE -eq 1 || ! -f "$BASELINE/baseline-meta.json" ]]; then
  say "Building the Jellyfin baseline (first setup; later runs reuse it)"
  rm -rf "$BASELINE" "$SHARED/jellyfin-baseline-work"
  E2E_MODE=baseline \
  E2E_JELLYFIN_BIN="$JELLYFIN_BIN/jellyfin" \
  E2E_BASELINE_DIR="$BASELINE" \
  E2E_BASELINE_WORK="$SHARED/jellyfin-baseline-work" \
  E2E_BASELINE_PORT="$BASELINE_PORT" \
  E2E_FFMPEG="$FFMPEG" \
  E2E_EVIDENCE="$CACHE/baseline-evidence.log" \
    dotnet test "$E2E_PROJECT" -c Release --no-build \
      --filter "FullyQualifiedName~BaselineSetupTests" \
      --logger "console;verbosity=normal"
  rm -rf "$SHARED/jellyfin-baseline-work"
  [[ -f "$BASELINE/baseline-meta.json" ]] || fail "The baseline setup produced no metadata."
else
  echo "  reusing the Jellyfin baseline at $BASELINE"
fi

# ---- Fresh per-run state -------------------------------------------
say "Preparing the fresh run folder"
rm -rf "$RUN"
mkdir -p "$RUN"/{jellyfin,melodybridge,melodybrain/models,logs,music}
MANAGED="$RUN/music/managed-jellyfin-library"
mkdir -p "$MANAGED"
# The published layout names the managed library at the run root. Keep a
# stable alias there while the app and Jellyfin use the folder inside the
# music root, which MelodyBridge requires for its path rules.
ln -sfn "music/managed-jellyfin-library" "$RUN/managed-jellyfin-library"
python3 "$ROOT/scripts/live-e2e-restore.py" \
  --baseline "$BASELINE" \
  --target "$RUN/jellyfin" \
  --managed-library "$MANAGED" \
  --port "$JF_PORT"

# Install the freshly built plugin exactly as a user would: the package is a
# zip with the plugin assembly and meta.json only, extracted into Jellyfin's
# configured plugins folder before the server starts.
PLUGIN_DIR="$RUN/jellyfin/data/plugins/MelodyBrain"
mkdir -p "$PLUGIN_DIR"
python3 - "$PLUGIN_ZIP" "$PLUGIN_DIR" <<'PY'
import json, sys, zipfile
from pathlib import Path

archive, target = Path(sys.argv[1]), Path(sys.argv[2])
allowed = {"MelodyBrain.JellyfinPlugin.dll", "meta.json", "melodybrain-icon.png"}
required = {"MelodyBrain.JellyfinPlugin.dll", "meta.json"}
with zipfile.ZipFile(archive) as package:
    names = sorted(package.namelist())
    if not required.issubset(names) or not set(names).issubset(allowed):
        raise SystemExit(f"ERROR: unexpected Jellyfin plugin package contents: {names}")
    package.extractall(target)

meta = json.loads((target / "meta.json").read_text(encoding="utf-8"))
if meta.get("targetAbi") != "12.0.0.0":
    raise SystemExit(f"ERROR: plugin targetAbi is {meta.get('targetAbi')!r}, not 12.0.0.0")
if meta.get("guid") != "e6f4a8d2-5b1c-4f2d-9e1a-7c3b8f2014d9":
    raise SystemExit("ERROR: plugin guid does not match the real MelodyBrain plugin.")
print(f"  plugin installed: {meta['name']} {meta['version']} (targetAbi {meta['targetAbi']})")
PY

LOG_JF="$RUN/logs/$RUN_ID-jellyfin.log"
LOG_BRIDGE="$RUN/logs/$RUN_ID-melodybridge.log"
LOG_BRAIN="$RUN/logs/$RUN_ID-melodybrain.log"
LOG_ND="$RUN/logs/$RUN_ID-navidrome.log"
ln -sf "$(basename "$LOG_JF")" "$RUN/logs/jellyfin.log"
ln -sf "$(basename "$LOG_BRIDGE")" "$RUN/logs/melodybridge.log"
ln -sf "$(basename "$LOG_BRAIN")" "$RUN/logs/melodybrain.log"
if [[ "$WITH_NAVIDROME" == "1" ]]; then
  ln -sf "$(basename "$LOG_ND")" "$RUN/logs/navidrome.log"
fi

# ---- Boot the real servers -----------------------------------------
say "Starting real Jellyfin"
"$JELLYFIN_BIN/jellyfin" \
  --datadir "$RUN/jellyfin/data" \
  --configdir "$RUN/jellyfin/config" \
  --cachedir "$RUN/jellyfin/cache" \
  --logdir "$RUN/jellyfin/log" \
  --ffmpeg "$FFMPEG" \
  --nowebclient \
  --nonetchange \
  >> "$LOG_JF" 2>&1 &
JF_PID=$!
PIDS+=("$JF_PID"); PID_NAMES+=("jellyfin")
wait_for_http "Jellyfin" "$JELLYFIN_URL/System/Info/Public" '"StartupWizardCompleted":true' 180
wait_for_http "Jellyfin product info" "$JELLYFIN_URL/System/Info/Public" '"ProductName":"Jellyfin Server"' 30

say "Starting real MelodyBridge"
(
  cd "$ROOT/MelodyBridge.Server"
  exec env \
    MELODYBRIDGE_DB="$RUN/melodybridge/melodybridge.db" \
    MELODYBRIDGE_MUSIC_PATH="$RUN/music" \
    ASPNETCORE_URLS="$BRIDGE_URL" \
    DOTNET_ENVIRONMENT=Production \
    dotnet bin/Release/net8.0/MelodyBridge.Server.dll --urls "$BRIDGE_URL" \
      >> "$LOG_BRIDGE" 2>&1
) &
BRIDGE_PID=$!
PIDS+=("$BRIDGE_PID"); PID_NAMES+=("melodybridge")
wait_for_http "MelodyBridge" "$BRIDGE_URL/api/v1/health" '"status":"ok"' 180

say "Starting real MelodyBrain (real Lite 1M model)"
(
  cd "$BRAIN_ROOT/server/src/MelodyBrain.Api"
  exec env \
    ASPNETCORE_URLS="$BRAIN_URL" \
    MELODYBRAIN_APP_CONFIG_PATH="$RUN/melodybrain/app_config.sqlite" \
    MELODYBRAIN_MODEL_PATH="$MODEL" \
    Updater__ModelsRoot="$RUN/melodybrain/models" \
    DOTNET_ENVIRONMENT=Production \
    dotnet bin/Release/net8.0/MelodyBrain.Api.dll --urls "$BRAIN_URL" \
      >> "$LOG_BRAIN" 2>&1
) &
BRAIN_PID=$!
PIDS+=("$BRAIN_PID"); PID_NAMES+=("melodybrain")
wait_for_http "MelodyBrain health" "$BRAIN_URL/api/v1/health" '"status":"ok"' 240
wait_for_http "MelodyBrain model" "$BRAIN_URL/api/model" '"tier":"lite"' 60

if [[ "$WITH_NAVIDROME" == "1" ]]; then
  say "Building and starting Navidrome with the MelodyBrain WASM plugin"
  mkdir -p "$RUN/navidrome/data" "$RUN/navidrome/plugins"
  (
    cd "$BRAIN_ROOT/plugins/navidrome"
    bash ./build.sh
  )
  cp "$BRAIN_ROOT/plugins/navidrome/dist/melodybrain.ndp" "$RUN/navidrome/plugins/melodybrain.ndp"

  ND_MUSICFOLDER="$MANAGED" \
  ND_DATAFOLDER="$RUN/navidrome/data" \
  ND_ADDRESS="127.0.0.1" \
  ND_PORT="$ND_PORT" \
  ND_PLUGINS_ENABLED="true" \
  ND_PLUGINS_FOLDER="$RUN/navidrome/plugins" \
  ND_PLUGINS_AUTORELOAD="false" \
  ND_SCANINTERVAL="0" \
    "$NAVIDROME_BIN/navidrome" --datafolder "$RUN/navidrome/data" >> "$LOG_ND" 2>&1 &
  ND_PID=$!
  PIDS+=("$ND_PID"); PID_NAMES+=("navidrome")
  wait_for_http "Navidrome" "$NAVIDROME_URL/ping" "." 120

  python3 - "$NAVIDROME_URL" "$NAVIDROME_USER" "$NAVIDROME_PASS" "$BRAIN_URL" <<'PY'
import json, sys, urllib.request

nd_url, user, password, brain_url = sys.argv[1:]

def req_json(url, method="GET", body=None, token=None):
    headers = {"Content-Type": "application/json"}
    if token:
        headers["x-nd-authorization"] = f"Bearer {token}"
    data = json.dumps(body).encode("utf-8") if body is not None else None
    r = urllib.request.Request(url, data=data, method=method, headers=headers)
    with urllib.request.urlopen(r, timeout=15) as resp:
        raw = resp.read().decode("utf-8")
        return json.loads(raw) if raw else {}

auth = req_json(f"{nd_url}/auth/createAdmin", "POST", {"username": user, "password": password})
token = auth.get("token")
if not token:
    auth = req_json(f"{nd_url}/auth/login", "POST", {"username": user, "password": password})
    token = auth["token"]

plugins = req_json(f"{nd_url}/api/plugin", "GET", token=token)
for plugin in plugins:
    pid = plugin.get("id", "")
    if "melodybrain" in pid.lower():
        cfg = plugin.get("config") or {}
        if isinstance(cfg, str):
            cfg = json.loads(cfg or "{}")
        cfg["melodybrain_url"] = brain_url
        req_json(
            f"{nd_url}/api/plugin/{pid}",
            "PUT",
            {"enabled": True, "config": json.dumps(cfg), "allUsers": True},
            token=token,
        )
        print(f"  configured Navidrome plugin {pid} -> {brain_url}")
        break
else:
    raise SystemExit("ERROR: melodybrain plugin was not discovered by Navidrome")
PY
fi

JELLYFIN_VERSION="$(python3 -c "import json;print(json.load(open('$BASELINE/baseline-meta.json'))['jellyfin_version'])")"
cat > "$RUN/logs/run-meta.json" <<EOF
{
  "run_id": "$RUN_ID",
  "jellyfin_version": "$JELLYFIN_VERSION",
  "jellyfin_url": "$JELLYFIN_URL",
  "melodybridge_url": "$BRIDGE_URL",
  "melodybrain_url": "$BRAIN_URL",
  "managed_library": "$MANAGED",
  "music_root": "$RUN/music",
  "plugin": "$PLUGIN_DIR",
  "plugin_package": "$PLUGIN_ZIP"
}
EOF

# ---- Run the real scenarios ----------------------------------------
say "Running the live scenarios"
START_SECONDS=$SECONDS
set +e
E2E_MODE=run \
E2E_ROOT="$CACHE" \
E2E_RUN_ID="$RUN_ID" \
E2E_JELLYFIN_URL="$JELLYFIN_URL" \
E2E_BRIDGE_URL="$BRIDGE_URL" \
E2E_BRAIN_URL="$BRAIN_URL" \
E2E_BASELINE_META="$BASELINE/baseline-meta.json" \
E2E_MUSIC_ROOT="$RUN/music" \
E2E_MANAGED_LIBRARY="$MANAGED" \
E2E_BRIDGE_DB="$RUN/melodybridge/melodybridge.db" \
E2E_BRAIN_DB="$RUN/melodybrain/app_config.sqlite" \
E2E_MODEL_PATH="$MODEL" \
E2E_LOGS="$RUN/logs" \
E2E_PLUGIN_DIR="$PLUGIN_DIR" \
E2E_FFPROBE="$FFPROBE" \
E2E_EVIDENCE="$RUN/logs/evidence.log" \
E2E_NAVIDROME_URL="$([[ "$WITH_NAVIDROME" == "1" ]] && printf '%s' "$NAVIDROME_URL" || true)" \
E2E_NAVIDROME_USER="$([[ "$WITH_NAVIDROME" == "1" ]] && printf '%s' "$NAVIDROME_USER" || true)" \
E2E_NAVIDROME_PASS="$([[ "$WITH_NAVIDROME" == "1" ]] && printf '%s' "$NAVIDROME_PASS" || true)" \
  dotnet test "$E2E_PROJECT" -c Release --no-build \
    --filter "FullyQualifiedName~LiveStackScenarios" \
    --logger "console;verbosity=detailed" 2>&1 | tee "$RUN/logs/test.log"
TEST_STATUS=${PIPESTATUS[0]}
set -e
DURATION=$((SECONDS - START_SECONDS))

if [[ $TEST_STATUS -ne 0 ]]; then
  echo
  echo "Test suite failed (exit $TEST_STATUS) after ${DURATION}s."
  echo "Evidence: $RUN/logs/evidence.log"
  exit "$TEST_STATUS"
fi

say "Live E2E passed"
echo "  Jellyfin:    $JELLYFIN_VERSION"
echo "  Duration:    ${DURATION}s"
echo "  Evidence:    $RUN/logs/evidence.log"
echo "  Test log:    $RUN/logs/test.log"
echo "  Server logs: $LOG_JF"
echo "               $LOG_BRIDGE"
echo "               $LOG_BRAIN"
