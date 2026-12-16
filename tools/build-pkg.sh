#!/bin/bash
# Builds the Mac installer, build/MyDock-<version>.pkg: MyDock.app (with the phone app inside) into /Applications.
# The installer carries your settings: the current ~/Library/Application Support/MyDock/config.json becomes the
# settings a fresh install starts with (and what "Installer settings" in Customise goes back to).
# Settings already on a Mac are never replaced by installing.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
VER="$(cat "$ROOT/VERSION")"
CFG="$HOME/Library/Application Support/MyDock/config.json"
OUT="$ROOT/build/pkg"

[ -d "$ROOT/build/MyDock.app" ] || "$ROOT/tools/build-mac.sh"
rm -rf "$OUT"; mkdir -p "$OUT/root/Applications" "$OUT/scripts"
ditto "$ROOT/build/MyDock.app" "$OUT/root/Applications/MyDock.app"
if [ -f "$CFG" ] && python3 -c "import json,sys; json.load(open(sys.argv[1]))" "$CFG" 2>/dev/null; then
  cp "$CFG" "$OUT/root/Applications/MyDock.app/Contents/Resources/defaults.json"
  echo "• your current settings go in the installer"
  "$ROOT/tools/sign.sh" "$OUT/root/Applications/MyDock.app" >/dev/null   # the settings file is part of the signed app
fi

cat > "$OUT/scripts/preinstall" <<'EOF'
#!/bin/bash
# a running MyDock is closed so the new one can take its place
/usr/bin/pkill -x MyDock 2>/dev/null
exit 0
EOF
cat > "$OUT/scripts/postinstall" <<'EOF'
#!/bin/bash
# start MyDock for whoever is signed in at the screen
U=$(/usr/bin/stat -f%Su /dev/console)
if [ -n "$U" ] && [ "$U" != "root" ] && [ "$U" != "loginwindow" ]; then
  /bin/launchctl asuser "$(/usr/bin/id -u "$U")" /usr/bin/sudo -u "$U" /usr/bin/open -a /Applications/MyDock.app
fi
exit 0
EOF
chmod 755 "$OUT/scripts/"*

# the app always goes to /Applications, never "found" wherever another copy happens to be
pkgbuild --analyze --root "$OUT/root" "$OUT/components.plist" >/dev/null
for k in BundleIsRelocatable BundleIsVersionChecked; do
  /usr/libexec/PlistBuddy -c "Delete :0:$k" "$OUT/components.plist" 2>/dev/null || true
  /usr/libexec/PlistBuddy -c "Add :0:$k bool false" "$OUT/components.plist"
done
pkgbuild --quiet --ownership preserve --root "$OUT/root" --component-plist "$OUT/components.plist" --scripts "$OUT/scripts" \
  --identifier com.mydock.mac.pkg --version "$VER" --install-location / "$OUT/MyDock-app.pkg"

cat > "$OUT/distribution.xml" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<installer-gui-script minSpecVersion="2">
  <title>MyDock $VER</title>
  <options customize="never" require-scripts="false" hostArchitectures="arm64"/>
  <domains enable_localSystem="true"/>
  <volume-check><allowed-os-versions><os-version min="13.0"/></allowed-os-versions></volume-check>
  <welcome mime-type="text/plain"><![CDATA[MyDock turns your Android phone into a panel for this Mac: Shortcuts, Running apps and Clipboard.

After installing:
• MyDock appears in the menu bar and opens at login.
• macOS asks to allow MyDock in Accessibility (needed to switch windows and paste).
• Connect the phone with USB debugging on. MyDock puts its phone app on the phone and opens it.]]></welcome>
  <choices-outline><line choice="app"/></choices-outline>
  <choice id="app" title="MyDock"><pkg-ref id="com.mydock.mac.pkg"/></choice>
  <pkg-ref id="com.mydock.mac.pkg" version="$VER" onConclusion="none">MyDock-app.pkg</pkg-ref>
</installer-gui-script>
EOF
productbuild --quiet --distribution "$OUT/distribution.xml" --package-path "$OUT" "$ROOT/build/MyDock-$VER.pkg"
rm -rf "$OUT"
echo "• built build/MyDock-$VER.pkg ($(du -h "$ROOT/build/MyDock-$VER.pkg" | cut -f1 | tr -d ' '))"
