#!/bin/bash
# Builds build/MyDock.app: the Swift app, its resources, the phone app (if built), a copy of adb, and signs it.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
VER="$(cat "$ROOT/VERSION")"
BUILD="${BUILD:-$(date +%Y%m%d%H%M)}"
APP="$ROOT/build/MyDock.app"
mkdir -p "$ROOT/build"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

echo "• compiling"
swiftc -O -swift-version 5 -target arm64-apple-macos13 -o "$APP/Contents/MacOS/MyDock" "$ROOT"/mac/Sources/*.swift

sed "s/__VER__/$VER/; s/__BUILD__/$BUILD/" "$ROOT/mac/Info.plist" > "$APP/Contents/Info.plist"
cp -R "$ROOT/web/phone" "$ROOT/web/customise" "$ROOT/web/defaults.json" "$ROOT/web/THIRD-PARTY.txt" "$APP/Contents/Resources/"

if [ ! -f "$ROOT/build/AppIcon.icns" ] || [ "$ROOT/tools/make-icon.swift" -nt "$ROOT/build/AppIcon.icns" ]; then
  echo "• icon"
  rm -rf "$ROOT/build/AppIcon.iconset"
  swift "$ROOT/tools/make-icon.swift" "$ROOT/build/AppIcon.iconset"
  iconutil -c icns "$ROOT/build/AppIcon.iconset" -o "$ROOT/build/AppIcon.icns"
fi
cp "$ROOT/build/AppIcon.icns" "$APP/Contents/Resources/"

# the phone app (rebuilt only when its files change)
"$ROOT/tools/build-apk.sh" || echo "  (the phone app could not be built)"
if [ -f "$ROOT/build/MyDock.apk" ]; then
  cp "$ROOT/build/MyDock.apk" "$ROOT/build/apk-version.txt" "$APP/Contents/Resources/"
else
  echo "  (no phone app built yet)"
fi

# adb, for Macs without it (arm64 only, the same version the Mac uses now)
ADB_SRC="$(readlink -f /opt/homebrew/bin/adb 2>/dev/null || echo "$HOME/Library/Android/sdk/platform-tools/adb")"
lipo -thin arm64 "$ADB_SRC" -output "$APP/Contents/Resources/adb" 2>/dev/null || cp "$ADB_SRC" "$APP/Contents/Resources/adb"
chmod 755 "$APP/Contents/Resources/adb"

"$ROOT/tools/sign.sh" "$APP"
echo "• built $APP ($VER, $BUILD)"
