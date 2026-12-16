#!/bin/bash
# Builds the MyDock phone app (build/MyDock.apk) with the Android SDK tools alone: no Gradle.
# The version code only changes when the app's own files change, so the Mac reinstalls it only then.
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT=$PWD
SDK=${ANDROID_HOME:-$HOME/Library/Android/sdk}
BT=$(ls -d "$SDK"/build-tools/* | sort -V | tail -1)
JAR=$(ls -d "$SDK"/platforms/android-* | sort -V | tail -1)/android.jar
JDK=${JAVA_HOME:-"/Applications/Android Studio.app/Contents/jbr/Contents/Home"}
export JAVA_HOME="$JDK" PATH="$JDK/bin:$PATH"   # d8 and apksigner run on Java too
VER=$(cat VERSION)
SRC=android
OUT=build/apk
mkdir -p build signing

sum=$( (find $SRC -type f -print0 | sort -z | xargs -0 shasum; echo "$VER") | shasum | cut -c1-12)
if [[ -f build/MyDock.apk && -f build/apk-hash.txt && "$(cat build/apk-hash.txt)" == "$sum" ]]; then
  echo "• phone app unchanged ($(cat build/apk-version.txt))"; exit 0
fi
CODE=$(( $(date -u +%s) / 60 - 26000000 ))   # minutes, so it only ever rises; fits an int for decades

rm -rf $OUT; mkdir -p $OUT/classes $OUT/dex
"$BT/aapt2" compile --dir $SRC/res -o $OUT/res.zip
"$BT/aapt2" link -I "$JAR" --manifest $SRC/AndroidManifest.xml -o $OUT/base.apk \
  --min-sdk-version 30 --target-sdk-version 36 --version-code $CODE --version-name "$VER" $OUT/res.zip
LIBS=$(find $SRC/libs -name '*.jar' 2>/dev/null | sort | tr '\n' ':')   # ZXing (QR codes), Apache 2.0
"$JDK/bin/javac" -nowarn --release 11 -classpath "$JAR:$LIBS" -d $OUT/classes $(find $SRC/src -name '*.java')
(cd $OUT/classes && zip -q -r ../classes.jar .)
# R8 (in the SDK's d8.jar) keeps the app whole and only the parts of the libraries it uses
"$JDK/bin/java" -cp "$BT/lib/d8.jar" com.android.tools.r8.R8 --release --min-api 30 --lib "$JAR" --pg-conf $SRC/shrink.pro \
  --output $OUT/dex $OUT/classes.jar $(find $SRC/libs -name '*.jar' 2>/dev/null | sort)
(cd $OUT/dex && zip -q -X "$ROOT/$OUT/base.apk" classes.dex)
"$BT/zipalign" -p -f 4 $OUT/base.apk $OUT/aligned.apk

# the signing key lives with the project: the same key is needed for every later update of the phone app
KS=signing/android.p12; PW=signing/android-password
if [[ ! -f $KS ]]; then
  (umask 077; head -c 24 /dev/urandom | base64 | tr -d '/+=' > $PW)
  "$JDK/bin/keytool" -genkeypair -keystore $KS -storetype PKCS12 -alias mydock -keyalg RSA -keysize 2048 -validity 10000 \
    -dname "CN=MyDock" -storepass:file $PW -keypass:file $PW >/dev/null 2>&1
  echo "• made the phone app's signing key ($KS)"
fi
"$BT/apksigner" sign --ks $KS --ks-pass file:$PW --out build/MyDock.apk $OUT/aligned.apk
rm -f build/MyDock.apk.idsig
echo $CODE > build/apk-version.txt
echo $sum > build/apk-hash.txt
echo "• built build/MyDock.apk ($VER, $CODE, $(du -h build/MyDock.apk | cut -f1 | tr -d ' '))"
