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

if [ ! -f "$LOCAL" ]; then
  echo "FAIL: $LOCAL is missing" >&2
  exit 1
fi
if [ ! -f "$PUBLISHED" ]; then
  echo "FAIL: $PUBLISHED is missing" >&2
  exit 1
fi

if diff -u "$LOCAL" "$PUBLISHED"; then
  echo "OK: $PUBLISHED matches $LOCAL"
else
  echo "FAIL: $PUBLISHED has drifted from $LOCAL" >&2
  echo "Copy compose.yml to site/compose.yml and commit both." >&2
  exit 1
fi
