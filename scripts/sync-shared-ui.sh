#!/usr/bin/env bash
# Keep the MelodyBridge and MelodyBrain front ends on one design system.
# The MelodyBridge copies are canonical. The check needs no network.
#
# Usage:
#   scripts/sync-shared-ui.sh --check
#   scripts/sync-shared-ui.sh --sync
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
MODE="${1:---check}"
MANIFEST="SHARED_UI_SHA256"

find_bridge() {
    local root="$1"
    if [ -f "$root/MelodyBridge.Server/MelodyBridge.sln" ] || [ -f "$root/MelodyBridge.sln" ]; then
        cd "$root" && pwd
        return 0
    fi
    local parent
    parent="$(dirname "$root")"
    for candidate in "$parent/melodybridge" "$parent/MelodyBridge"; do
        if [ -f "$candidate/MelodyBridge.sln" ] || [ -f "$candidate/MelodyBridge.Server/MelodyBridge.sln" ]; then
            cd "$candidate" && pwd
            return 0
        fi
    done
    return 1
}

find_brain() {
    local root="$1"
    if [ -f "$root/server/MelodyBrain.sln" ]; then
        cd "$root" && pwd
        return 0
    fi
    local parent
    parent="$(dirname "$root")"
    for candidate in "$parent/melodybrain" "$parent/MelodyBrain"; do
        if [ -f "$candidate/server/MelodyBrain.sln" ]; then
            cd "$candidate" && pwd
            return 0
        fi
    done
    return 1
}

BRIDGE_ROOT="$(find_bridge "$REPO_ROOT" || true)"
BRAIN_ROOT="$(find_brain "$REPO_ROOT" || true)"

if [ -z "$BRIDGE_ROOT" ] && [ -z "$BRAIN_ROOT" ]; then
    echo "FAIL: could not find a MelodyBridge or MelodyBrain repository at $REPO_ROOT" >&2
    exit 1
fi

if [ -n "$BRIDGE_ROOT" ]; then
    canonical_tokens="$BRIDGE_ROOT/MelodyBridge.Server/wwwroot/css/melody-tokens.css"
    canonical_site_tokens="$BRIDGE_ROOT/site/melody-tokens.css"
    canonical_site_css="$BRIDGE_ROOT/site/melody-site.css"
    canonical_modal="$BRIDGE_ROOT/site/install-modal.js"
    for file in "$canonical_tokens" "$canonical_site_tokens" "$canonical_site_css" "$canonical_modal"; do
        if [ ! -f "$file" ]; then
            echo "FAIL: canonical file is missing: $file" >&2
            exit 1
        fi
    done
fi

sha256() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | awk '{print $1}'
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$1" | awk '{print $1}'
    else
        openssl dgst -sha256 "$1" | awk '{print $NF}'
    fi
}

manifest_paths() {
    local repo="$1"
    printf '%s\n' \
        "MelodyBridge.Server/wwwroot/css/melody-tokens.css" \
        "site/melody-tokens.css" \
        "site/melody-site.css" \
        "site/install-modal.js"
}

manifest_paths_brain() {
    printf '%s\n' \
        "server/src/MelodyBrain.Api/wwwroot/css/melody-tokens.css" \
        "site/melody-tokens.css" \
        "site/melody-site.css" \
        "site/install-modal.js"
}

write_manifest() {
    local repo="$1"
    local brain="$2"
    local file="$repo/$MANIFEST"
    : > "$file"
    if [ "$brain" = "yes" ]; then
        while IFS= read -r rel; do
            printf '%s  %s\n' "$(sha256 "$repo/$rel")" "$rel" >> "$file"
        done < <(manifest_paths_brain "$repo")
    else
        while IFS= read -r rel; do
            printf '%s  %s\n' "$(sha256 "$repo/$rel")" "$rel" >> "$file"
        done < <(manifest_paths "$repo")
    fi
}

sync_file() {
    local source="$1" target="$2"
    mkdir -p "$(dirname "$target")"
    cp "$source" "$target"
}

if [ "$MODE" = "--sync" ]; then
    if [ -z "$BRIDGE_ROOT" ] || [ -z "$BRAIN_ROOT" ]; then
        echo "FAIL: --sync needs both the MelodyBridge and MelodyBrain repositories." >&2
        exit 1
    fi

    sync_file "$canonical_tokens" "$canonical_site_tokens"
    sync_file "$canonical_tokens" "$BRAIN_ROOT/server/src/MelodyBrain.Api/wwwroot/css/melody-tokens.css"
    sync_file "$canonical_tokens" "$BRAIN_ROOT/site/melody-tokens.css"
    sync_file "$canonical_site_css" "$BRAIN_ROOT/site/melody-site.css"
    sync_file "$canonical_modal" "$BRAIN_ROOT/site/install-modal.js"
    sync_file "$BRIDGE_ROOT/scripts/sync-shared-ui.sh" "$BRAIN_ROOT/scripts/sync-shared-ui.sh"
    chmod +x "$BRAIN_ROOT/scripts/sync-shared-ui.sh"

    write_manifest "$BRIDGE_ROOT" no
    write_manifest "$BRAIN_ROOT" yes
    echo "Synced shared UI from $BRIDGE_ROOT to $BRAIN_ROOT"
    exit 0
fi

if [ "$MODE" != "--check" ]; then
    echo "Usage: $0 [--check|--sync]" >&2
    exit 2
fi

fail=0
check_pair() {
    local left="$1" right="$2" label="$3"
    if [ ! -f "$left" ]; then
        echo "FAIL: missing $label at $left" >&2
        fail=1
        return
    fi
    if [ ! -f "$right" ]; then
        echo "FAIL: missing $label at $right" >&2
        fail=1
        return
    fi
    if ! cmp -s "$left" "$right"; then
        echo "FAIL: $label differs:" >&2
        echo "  $left" >&2
        echo "  $right" >&2
        fail=1
    fi
}

check_manifest() {
    local repo="$1" brain="$2"
    local file="$repo/$MANIFEST"
    if [ ! -f "$file" ]; then
        echo "FAIL: missing $file" >&2
        fail=1
        return
    fi
    local paths
    if [ "$brain" = "yes" ]; then paths="$(manifest_paths_brain "$repo")"; else paths="$(manifest_paths "$repo")"; fi
    while IFS= read -r rel; do
        local expected actual
        expected="$(awk -v p="$rel" '$2 == p {print $1}' "$file" | head -1)"
        if [ -z "$expected" ]; then
            echo "FAIL: $MANIFEST has no entry for $rel" >&2
            fail=1
            continue
        fi
        if [ ! -f "$repo/$rel" ]; then
            echo "FAIL: manifest target is missing: $repo/$rel" >&2
            fail=1
            continue
        fi
        actual="$(sha256 "$repo/$rel")"
        if [ "$expected" != "$actual" ]; then
            echo "FAIL: $MANIFEST hash mismatch for $repo/$rel" >&2
            fail=1
        fi
    done <<< "$paths"
}

if [ -n "$BRIDGE_ROOT" ]; then
    check_pair "$BRIDGE_ROOT/site/melody-tokens.css" "$BRIDGE_ROOT/MelodyBridge.Server/wwwroot/css/melody-tokens.css" "MelodyBridge tokens"
    check_manifest "$BRIDGE_ROOT" no
fi

if [ -n "$BRAIN_ROOT" ]; then
    check_pair "$BRAIN_ROOT/server/src/MelodyBrain.Api/wwwroot/css/melody-tokens.css" "$BRAIN_ROOT/site/melody-tokens.css" "MelodyBrain tokens"
    check_manifest "$BRAIN_ROOT" yes
fi

if [ -n "$BRIDGE_ROOT" ] && [ -n "$BRAIN_ROOT" ]; then
    check_pair "$BRAIN_ROOT/server/src/MelodyBrain.Api/wwwroot/css/melody-tokens.css" "$BRIDGE_ROOT/MelodyBridge.Server/wwwroot/css/melody-tokens.css" "MelodyBrain app tokens"
    check_pair "$BRAIN_ROOT/site/melody-tokens.css" "$BRIDGE_ROOT/site/melody-tokens.css" "MelodyBrain site tokens"
    check_pair "$BRAIN_ROOT/site/melody-site.css" "$BRIDGE_ROOT/site/melody-site.css" "MelodyBrain site css"
    check_pair "$BRAIN_ROOT/site/install-modal.js" "$BRIDGE_ROOT/site/install-modal.js" "MelodyBrain install modal"
elif [ -n "$BRAIN_ROOT" ]; then
    echo "note: MelodyBridge repository not found next to $REPO_ROOT; local checks only"
fi

if [ "$fail" -ne 0 ]; then
    echo "Shared UI check failed. Run scripts/sync-shared-ui.sh --sync." >&2
    exit 1
fi

echo "Shared UI check passed."
