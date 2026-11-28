#!/usr/bin/env bash
# Wrap a published macOS folder as SSReceipts.app. The executable and the bridge stay in Contents/MacOS.
set -euo pipefail
SRC="${1:?publish folder}"
NAME="${2:-SSReceipts}"
APP="$SRC/$NAME.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
if [[ -f "$SRC/$NAME" ]]; then
  cp "$SRC/$NAME" "$APP/Contents/MacOS/$NAME"
  chmod +x "$APP/Contents/MacOS/$NAME"
fi
if [[ -d "$SRC/bridge" ]]; then
  mkdir -p "$APP/Contents/MacOS/bridge"
  cp -R "$SRC/bridge/." "$APP/Contents/MacOS/bridge/"
  chmod +x "$APP/Contents/MacOS/bridge/cursor-sdk-bridge" 2>/dev/null || true
fi
cat > "$APP/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>Super Simple Receipts</string>
  <key>CFBundleDisplayName</key><string>Super Simple Receipts</string>
  <key>CFBundleIdentifier</key><string>ai.supersimple.receipts</string>
  <key>CFBundleExecutable</key><string>$NAME</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>1.0</string>
  <key>CFBundleVersion</key><string>1</string>
  <key>LSMinimumSystemVersion</key><string>12.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
EOF
echo "Wrote $APP"
