#!/usr/bin/env bash
# Publish self-contained single-file builds. SQLite's native library is embedded.
# The database file is created on first run under the per-user data directory.
# The bridge binary is copied beside the executable, not into the single-file bundle.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
REPO="$(cd "$ROOT/.." && pwd)"
bash "$ROOT/publish/fetch-bridge.sh"
OUT="$REPO/artifacts/desktop"
rm -rf "$OUT"
mkdir -p "$OUT"

publish() {
  local rid="$1"
  dotnet publish "$ROOT/SSReceipts.Desktop.csproj" -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true \
    -o "$OUT/$rid"
}

publish linux-x64
publish linux-arm64
publish osx-x64
publish osx-arm64
publish win-x64
publish win-arm64

bash "$ROOT/publish/macos-app.sh" "$OUT/osx-arm64" "SSReceipts"
bash "$ROOT/publish/macos-app.sh" "$OUT/osx-x64" "SSReceipts"
echo "Published to $OUT"
echo "win-arm64 has no Cursor bridge binary. Cursor publishes win32-x64 only."
