#!/usr/bin/env bash
# Fetch game DLLs + vendored libs for CI. Usage: fetch-deps.sh <pinned|latest> <game-dir>
# pinned: exact versions + SHA-256 from .github/deps.json (fails on mismatch).
# latest: newest ModDB release tagged for the pinned game version; hashes only printed.
# Nothing here is committed or uploaded: files land in <game-dir> and ./libs (both git-ignored/temp).
set -euo pipefail

mode="${1:?mode: pinned|latest}"
game_dir="${2:?game dir}"
cfg=".github/deps.json"
ua="vs-dynamic-wind-ci"
game=$(jq -r .game "$cfg")
tmp=$(mktemp -d)

# Game server archive (has every DLL the mod needs, incl. Lib/).
url="https://cdn.vintagestory.at/gamefiles/stable/vs_server_linux-x64_${game}.tar.gz"
curl -fsSL -A "$ua" -o "$tmp/game.tar.gz" "$url"
got=$(sha256sum "$tmp/game.tar.gz" | cut -d' ' -f1)
echo "game $game sha256 $got"
want=$(jq -r .gameSha256 "$cfg")
if [ "$got" != "$want" ]; then
  echo "::error::game archive hash mismatch (want $want)"; exit 1
fi
mkdir -p "$game_dir"
tar -xzf "$tmp/game.tar.gz" -C "$game_dir"

# ModDB libs -> ./libs
mkdir -p libs
for alias in $(jq -r '.mods | keys[]' "$cfg"); do
  dll=$(jq -r --arg a "$alias" '.mods[$a].dll' "$cfg")
  curl -fsS -A "$ua" -o "$tmp/$alias.json" "https://mods.vintagestory.at/api/mod/$alias"
  if [ "$mode" = pinned ]; then
    ver=$(jq -r --arg a "$alias" '.mods[$a].pinned' "$cfg")
    rel=$(jq -r --arg v "$ver" '[.mod.releases[] | select(.modversion==$v)][0].mainfile // empty' "$tmp/$alias.json")
  else
    # Releases come newest first; exact game-version tag match.
    rel=$(jq -r --arg g "$game" 'first(.mod.releases[] | select(.tags | index($g))).mainfile // empty' "$tmp/$alias.json")
  fi
  [ -n "$rel" ] || { echo "::error::no $mode release of $alias for game $game"; exit 1; }
  curl -fsSL -A "$ua" -o "$tmp/$alias.zip" "$rel"
  got=$(sha256sum "$tmp/$alias.zip" | cut -d' ' -f1)
  echo "$alias <- $rel sha256 $got"
  if [ "$mode" = pinned ]; then
    want=$(jq -r --arg a "$alias" '.mods[$a].sha256' "$cfg")
    if [ "$got" != "$want" ]; then
      echo "::error::$alias hash mismatch (want $want)"; exit 1
    fi
  fi
  unzip -o -j "$tmp/$alias.zip" "$dll" -d libs
  [ -f "libs/$dll" ] || { echo "::error::$dll not in $alias zip"; exit 1; }
done
rm -rf "$tmp"
