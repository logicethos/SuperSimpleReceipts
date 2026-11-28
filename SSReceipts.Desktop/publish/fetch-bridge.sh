#!/usr/bin/env bash
# Download the pinned cursor-sdk-bridge standalone archives and verify SHA256.
# Binaries are not committed. Windows publishes win32-x64 only (no arm64 bridge).
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
VERSION="$(cat "$ROOT/../third_party/cursor-sdk-bridge/v1.5.2/VERSION" | tr -d '[:space:]')"
SUMS="$ROOT/../third_party/cursor-sdk-bridge/v1.5.2/SHA256SUMS.txt"
DEST="$ROOT/Bridge/runtimes"
mkdir -p "$DEST"
cd "$DEST"

fetch() {
  local asset="$1"
  local folder="$2"
  if [[ -x "$folder/cursor-sdk-bridge" || -f "$folder/cursor-sdk-bridge.exe" ]]; then
    echo "present $folder"
    return
  fi
  local url="https://github.com/cursor/sdk-bridge/releases/download/v${VERSION}/${asset}"
  echo "Downloading $url"
  curl -fL --retry 3 -o "$asset" "$url"
  grep "  ${asset}$" "$SUMS" | sha256sum -c -
  mkdir -p "$folder"
  tar -xzf "$asset" -C "$folder" --strip-components=0
  # The archive unpacks to bin/cursor-sdk-bridge. Move the executable up.
  if [[ -f "$folder/bin/cursor-sdk-bridge" ]]; then
    mv "$folder/bin/cursor-sdk-bridge" "$folder/cursor-sdk-bridge"
    chmod +x "$folder/cursor-sdk-bridge"
  fi
  if [[ -f "$folder/bin/cursor-sdk-bridge.exe" ]]; then
    mv "$folder/bin/cursor-sdk-bridge.exe" "$folder/cursor-sdk-bridge.exe"
  fi
  rm -rf "$folder/bin" "$folder/proto" "$folder/manifest.json"
  rm -f "$asset"
}

fetch cursor-sdk-bridge-standalone-linux-x64.tar.gz linux-x64
fetch cursor-sdk-bridge-standalone-linux-arm64.tar.gz linux-arm64
fetch cursor-sdk-bridge-standalone-darwin-x64.tar.gz darwin-x64
fetch cursor-sdk-bridge-standalone-darwin-arm64.tar.gz darwin-arm64
fetch cursor-sdk-bridge-standalone-win32-x64.tar.gz win32-x64
echo "Bridge $VERSION is in $DEST"
