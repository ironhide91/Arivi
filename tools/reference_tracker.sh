#!/usr/bin/env bash
# Runs Arivi's tracker clients against a real third-party tracker, the npm package
# `bittorrent-tracker`, serving HTTP and UDP on loopback. Needs Node.js and npm.
set -euo pipefail
PORT="${PORT:-18000}"
DIR="${REFERENCE_TRACKER_DIR:-/tmp/arivi-reference-tracker}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"

mkdir -p "$DIR"
if [ ! -d "$DIR/node_modules/bittorrent-tracker" ]; then
  (cd "$DIR" && npm init -y >/dev/null && npm install bittorrent-tracker)
fi
echo "reference tracker: bittorrent-tracker $(node -p "JSON.parse(require('fs').readFileSync('$DIR/node_modules/bittorrent-tracker/package.json','utf8')).version")"

"$DIR/node_modules/.bin/bittorrent-tracker" --port "$PORT" --http --udp --quiet &
TRACKER=$!
trap 'kill $TRACKER 2>/dev/null || true' EXIT
sleep 2

cd "$ROOT"
ARIVI_REFERENCE_TRACKER_PORT="$PORT" cargo test -p arivi-protocol --test reference_tracker -- --ignored --nocapture
