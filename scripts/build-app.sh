#!/bin/bash
# Builds "build/QA Recorder.app" (Apple Silicon + Intel) and a zip to hand to colleagues.
#
#   ./scripts/build-app.sh              — release build
#   VERSION=0.2.0 ./scripts/build-app.sh
#
# Signing: a self-signed certificate kept in .signing/ (created on first run).
# macOS remembers the screen recording permission by this certificate, so it survives
# rebuilds and updates. Keep .signing/ — with a new certificate everybody has to grant
# the permission again. No Apple Developer account is involved.
set -euo pipefail
cd "$(dirname "$0")/.."

VERSION="${VERSION:-0.3.1}"
BUILD_NUMBER="$(date +%Y%m%d%H%M)"
APP="build/QA Recorder.app"
ZIP="build/QA-Recorder-${VERSION}.zip"
SIGNING_DIR="$PWD/.signing"
KEYCHAIN="$SIGNING_DIR/signing.keychain-db"
IDENTITY="QA Recorder Local Signing"

echo "==> Compiling (arm64 + x86_64)"
for arch in arm64 x86_64; do
  swift build -c release --product QARecorder --triple "${arch}-apple-macosx14.0"
done
ARM_BIN="$(swift build -c release --triple arm64-apple-macosx14.0 --show-bin-path)/QARecorder"
X86_BIN="$(swift build -c release --triple x86_64-apple-macosx14.0 --show-bin-path)/QARecorder"

echo "==> Assembling $APP"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources/ru.lproj"
lipo -create -output "$APP/Contents/MacOS/QARecorder" "$ARM_BIN" "$X86_BIN"
sed -e "s/__VERSION__/${VERSION}/" -e "s/__BUILD__/${BUILD_NUMBER}/" Resources/Info.plist > "$APP/Contents/Info.plist"
cp Resources/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
plutil -lint "$APP/Contents/Info.plist" >/dev/null

if [[ ! -f "$KEYCHAIN" ]]; then
  echo "==> Creating signing certificate in .signing/ (one time)"
  mkdir -p "$SIGNING_DIR"
  chmod 700 "$SIGNING_DIR"
  openssl rand -hex 16 > "$SIGNING_DIR/password"
  TMP="$(mktemp -d)"
  cat > "$TMP/cert.cnf" <<EOF
[req]
distinguished_name = dn
x509_extensions = ext
prompt = no
[dn]
CN = ${IDENTITY}
[ext]
basicConstraints = critical, CA:false
keyUsage = critical, digitalSignature
extendedKeyUsage = critical, codeSigning
EOF
  openssl req -x509 -newkey rsa:2048 -nodes -days 7300 -config "$TMP/cert.cnf" \
    -keyout "$TMP/key.pem" -out "$TMP/cert.pem" 2>/dev/null
  openssl pkcs12 -export -inkey "$TMP/key.pem" -in "$TMP/cert.pem" -name "$IDENTITY" \
    -out "$TMP/identity.p12" -passout "pass:$(cat "$SIGNING_DIR/password")" 2>/dev/null
  security create-keychain -p "$(cat "$SIGNING_DIR/password")" "$KEYCHAIN"
  security set-keychain-settings "$KEYCHAIN"
  security unlock-keychain -p "$(cat "$SIGNING_DIR/password")" "$KEYCHAIN"
  security import "$TMP/identity.p12" -k "$KEYCHAIN" -P "$(cat "$SIGNING_DIR/password")" -T /usr/bin/codesign >/dev/null
  security set-key-partition-list -S apple-tool:,apple: -s -k "$(cat "$SIGNING_DIR/password")" "$KEYCHAIN" >/dev/null
  rm -rf "$TMP"
fi

echo "==> Signing"
security unlock-keychain -p "$(cat "$SIGNING_DIR/password")" "$KEYCHAIN"
# codesign only finds identities in the keychain search list: add ours for the moment of signing.
ORIGINAL_KEYCHAINS=()
while IFS= read -r line; do
  line="${line#"${line%%[![:space:]]*}"}"
  ORIGINAL_KEYCHAINS+=("${line//\"/}")
done < <(security list-keychains -d user)
restore_keychains() { security list-keychains -d user -s "${ORIGINAL_KEYCHAINS[@]}"; }
trap restore_keychains EXIT
security list-keychains -d user -s "${ORIGINAL_KEYCHAINS[@]}" "$KEYCHAIN"
codesign --force --sign "$IDENTITY" --identifier com.qa-tools.QARecorder "$APP"
restore_keychains
trap - EXIT
codesign --verify --strict "$APP"

echo "==> Packing $ZIP"
rm -f "$ZIP"
ditto -c -k --keepParent "$APP" "$ZIP"

echo
echo "Done: $APP"
echo "      $ZIP  (send this one to colleagues)"
