#!/bin/bash
# Builds the MyDock iPhone app (ios/) with xcodebuild. No third-party tools.
#   tools/build-ios.sh                 build for the iOS Simulator → build/ios/MyDock.app
#   tools/build-ios.sh run [name]      …then boot a simulator (default: the newest iPhone), install and open it
#   TEAM=XXXXXXXXXX tools/build-ios.sh device
#                                      build for a real iPhone, signed with your Apple ID's team
#                                      (sign in once in Xcode → Settings → Accounts; see README)
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT=$PWD
VER=$(cat VERSION)
MODE=${1:-sim}
DD=$ROOT/build/ios-dd
mkdir -p build/ios

common=(-project ios/MyDock.xcodeproj -scheme MyDock -derivedDataPath "$DD" MARKETING_VERSION="$VER" -quiet)

if [[ $MODE == device ]]; then
  [[ -n ${TEAM:-} ]] || { echo "Set TEAM to your team id (Xcode → Settings → Accounts → your Apple ID)"; exit 1; }
  xcodebuild "${common[@]}" -configuration Release -destination 'generic/platform=iOS' \
    -allowProvisioningUpdates DEVELOPMENT_TEAM="$TEAM" CODE_SIGN_STYLE=Automatic build
  APP=$DD/Build/Products/Release-iphoneos/MyDock.app
  rm -rf build/ios/MyDock-iphone.app && cp -R "$APP" build/ios/MyDock-iphone.app
  echo "• built build/ios/MyDock-iphone.app ($VER)"
  echo "  install: xcrun devicectl list devices; xcrun devicectl device install app --device <id> build/ios/MyDock-iphone.app"
  exit 0
fi

xcodebuild "${common[@]}" -configuration Debug -destination 'generic/platform=iOS Simulator' build
APP=$DD/Build/Products/Debug-iphonesimulator/MyDock.app
rm -rf build/ios/MyDock.app && cp -R "$APP" build/ios/MyDock.app
echo "• built build/ios/MyDock.app ($VER, simulator)"

if [[ $MODE == run ]]; then
  NAME=${2:-}
  if [[ -z $NAME ]]; then   # the newest iPhone simulator that is installed
    NAME=$(xcrun simctl list devices available -j | /usr/bin/python3 -c '
import json,sys,re
d=json.load(sys.stdin)["devices"]
best=None
for rt,devs in d.items():
    m=re.search(r"iOS-(\d+)-(\d+)",rt)
    if not m: continue
    for x in devs:
        if x["name"].startswith("iPhone"):
            k=(int(m[1]),int(m[2]),x["state"]=="Booted")
            if best is None or k>best[0]: best=(k,x["udid"])
print(best[1] if best else "")')
  fi
  [[ -n $NAME ]] || { echo "No iPhone simulator found (Xcode → Settings → Components)"; exit 1; }
  xcrun simctl boot "$NAME" 2>/dev/null || true
  open -a Simulator
  xcrun simctl install "$NAME" build/ios/MyDock.app
  xcrun simctl launch "$NAME" com.mydock.ios
  echo "• running in the simulator ($NAME)"
fi
