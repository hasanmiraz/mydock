#!/bin/bash
# Builds MyDock for Windows on this Mac: build/windows/arm64/MyDock.exe and build/windows/x64/MyDock.exe.
# Each is one self-contained exe (no .NET to install): opened once, it puts itself in %LOCALAPPDATA%\Programs\MyDock,
# adds a Start menu shortcut and starts. Not code-signed: SmartScreen warns the first time.
# Needs the .NET 9 SDK (~/.dotnet or on PATH). The phone app inside is build/MyDock.apk (tools/build-apk.sh).
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
VER="$(cat "$ROOT/VERSION")"
DOTNET="$(command -v dotnet || echo "$HOME/.dotnet/dotnet")"
[ -x "$DOTNET" ] || { echo "the .NET 9 SDK is missing (https://dot.net)"; exit 1; }

# the phone app (rebuilt only when its files change)
"$ROOT/tools/build-apk.sh" || echo "  (the phone app could not be built)"
[ -f "$ROOT/build/MyDock.apk" ] || echo "  (no phone app built yet: the cable link will not install it)"

# Google's adb, for the cable link: inside the exe as Google signed it, with its licences. Fetched once per version.
PIN="$ROOT/windows/adb-version.txt"
if [ ! -f "$ROOT/build/adb.zip" ] || ! cmp -s "$PIN" "$ROOT/build/adb-version.txt"; then
  read -r ADB SUM < "$PIN"
  T="$(mktemp -d)"
  curl -fsSL "https://dl.google.com/android/repository/platform-tools_r$ADB-win.zip" -o "$T/all.zip"
  echo "$SUM  $T/all.zip" | shasum -a 256 -c - >/dev/null || { echo "Google's adb archive is not the expected one (windows/adb-version.txt)"; exit 1; }
  unzip -q "$T/all.zip" -d "$T"
  rm -f "$ROOT/build/adb.zip"; mkdir -p "$ROOT/build"
  (cd "$T/platform-tools" && zip -q "$ROOT/build/adb.zip" adb.exe AdbWinApi.dll AdbWinUsbApi.dll NOTICE.txt source.properties)
  cp "$PIN" "$ROOT/build/adb-version.txt"
  rm -rf "$T"
  echo "• adb $ADB"
fi

for RID in arm64 x64; do
  OUT="$ROOT/build/windows/$RID"
  echo "• win-$RID"
  rm -rf "$OUT"
  "$DOTNET" publish "$ROOT/windows/MyDock.csproj" -c Release -r "win-$RID" -o "$OUT" -p:Version="$VER" -nologo -v quiet \
    | grep -E "error|warning (CS|IL2026|IL3)" | grep -v "ComActivator" || true
  [ -f "$OUT/MyDock.exe" ] || { echo "  build failed"; exit 1; }
  echo "  $OUT/MyDock.exe ($(( $(stat -f %z "$OUT/MyDock.exe") / 1024 )) KB)"
done
echo "• built MyDock $VER for Windows (arm64 and x64)"
