#!/bin/bash
# Signs MyDock.app with a local signing certificate kept in this project's own keychain (signing/), never the login
# keychain. A stable signature lets macOS keep MyDock's Accessibility permission across rebuilds. Without the
# certificate it falls back to an ad-hoc signature.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
APP="$1"
DIR="$ROOT/signing"
KC="$DIR/mydock.keychain-db"
NAME="MyDock Local Signing"
if [ ! -f "$KC" ]; then
  echo "• making the local signing certificate (once)"
  mkdir -p "$DIR"; chmod 700 "$DIR"
  /usr/bin/openssl rand -hex 24 > "$DIR/keychain-password"; chmod 600 "$DIR/keychain-password"
  PW="$(cat "$DIR/keychain-password")"
  T="$(mktemp -d)"
  /usr/bin/openssl req -x509 -newkey rsa:2048 -keyout "$T/key.pem" -out "$T/cert.pem" -days 3650 -nodes -subj "/CN=$NAME" \
    -addext "keyUsage=critical,digitalSignature" -addext "extendedKeyUsage=critical,codeSigning" -addext "basicConstraints=critical,CA:false" 2>/dev/null
  /usr/bin/openssl pkcs12 -export -inkey "$T/key.pem" -in "$T/cert.pem" -out "$T/id.p12" -passout "pass:$PW" -name "$NAME" 2>/dev/null
  security create-keychain -p "$PW" "$KC"
  security set-keychain-settings "$KC"
  security unlock-keychain -p "$PW" "$KC"
  security import "$T/id.p12" -k "$KC" -P "$PW" -T /usr/bin/codesign >/dev/null
  security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$PW" "$KC" >/dev/null
  cp "$T/cert.pem" "$DIR/cert.pem"
  rm -rf "$T"
fi
security unlock-keychain -p "$(cat "$DIR/keychain-password")" "$KC"
ID="$(security find-certificate -c "$NAME" -Z "$KC" | awk '/SHA-1/{print $3; exit}')"
if [ -n "$ID" ] && codesign --force --timestamp=none --keychain "$KC" -s "$ID" "$APP/Contents/Resources/adb" 2>/dev/null \
   && codesign --force --timestamp=none --keychain "$KC" -s "$ID" "$APP"; then
  echo "• signed with $NAME"
else
  echo "• signing with the local certificate failed: ad-hoc signature instead"
  codesign --force -s - "$APP/Contents/Resources/adb"
  codesign --force -s - "$APP"
fi
codesign --verify --strict "$APP" && codesign -dr - "$APP" 2>&1 | tail -1
