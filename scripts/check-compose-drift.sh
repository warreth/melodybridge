#!/usr/bin/env bash
# Fails when the production compose and the copy served from the site
# have drifted. The site tells users to wget
# https://melodybridge.app/compose.yml, so the two files must stay
# identical. Both live in this repo, so the check needs no network.
#
# Usage: scripts/check-compose-drift.sh
set -euo pipefail

LOCAL="compose.yml"
PUBLISHED="site/compose.yml"
ROOT_COPY="docker-compose.yml"

if [ ! -f "$LOCAL" ]; then
  echo "FAIL: $LOCAL is missing" >&2
  exit 1
fi
for copy in "$PUBLISHED" "$ROOT_COPY"; do
  if [ ! -f "$copy" ]; then
    echo "FAIL: $copy is missing" >&2
    exit 1
  fi
done

status=0
for copy in "$PUBLISHED" "$ROOT_COPY"; do
  if diff -u "$LOCAL" "$copy"; then
    echo "OK: $copy matches $LOCAL"
  else
    echo "FAIL: $copy has drifted from $LOCAL" >&2
    status=1
  fi
done
if [ "$status" -ne 0 ]; then
  echo "Copy compose.yml to both published copies and commit them." >&2
  exit 1
fi
