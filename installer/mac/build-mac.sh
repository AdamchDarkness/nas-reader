#!/bin/bash
# Builds "Nas Reader.app" and its .dmg. Runs on a Mac (GitHub Actions: .github/workflows/mac.yml).
#
#   installer/mac/build-mac.sh 1.5.0          # Intel (x64)
#   installer/mac/build-mac.sh 1.5.0 arm64    # Apple Silicon
#
# Needs the .NET 10 SDK. The app is signed "ad hoc" (no Apple developer account):
# macOS asks for a confirmation the first time it is opened (see README).
set -euo pipefail

VERSION="${1:?usage: build-mac.sh <version> [x64|arm64]}"
ARCH="${2:-x64}"
case "$ARCH" in
  x64) LABEL="intel" ;;
  arm64) LABEL="apple-silicon" ;;
  *) echo "architecture inconnue : $ARCH (x64 ou arm64)" >&2; exit 1 ;;
esac

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
WORK="$ROOT/dist/mac-$ARCH"
APP="$WORK/Nas Reader.app"
DMG="$ROOT/dist/NasReader-$VERSION-mac-$LABEL.dmg"

rm -rf "$WORK"
mkdir -p "$WORK"

echo "== dotnet publish osx-$ARCH $VERSION"
dotnet publish "$ROOT/src/NasReader.Mac/NasReader.Mac.csproj" -c Release -r "osx-$ARCH" \
  -p:Version="$VERSION" -o "$WORK/publish" --nologo

echo "== Nas Reader.app"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$WORK/publish/." "$APP/Contents/MacOS/"
rm -f "$APP/Contents/MacOS/"*.pdb
sed "s/__VERSION__/$VERSION/g" "$ROOT/installer/mac/Info.plist" > "$APP/Contents/Info.plist"

ICONSET="$WORK/app.iconset"
mkdir -p "$ICONSET"
for s in 16 32 128 256 512; do
  sips -z "$s" "$s" "$ROOT/src/NasReader/app.png" --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
  d=$((s * 2))
  sips -z "$d" "$d" "$ROOT/src/NasReader/app.png" --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
done
iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/app.icns"

# Ad hoc signature: every library, then the app itself.
# .NET keeps its .dll files next to the executable: they must be signed too.
ls "$APP/Contents/MacOS" | grep -iE "pdfium|skia|photino" || { echo "bibliothèque native manquante" >&2; exit 1; }
# The main executable is signed last, with the bundle, once everything next to it is signed.
find "$APP/Contents/MacOS" -type f ! -name NasReader -print0 | xargs -0 codesign --force --sign -
codesign --force --sign - "$APP"
codesign --verify --verbose "$APP"

echo "== $(basename "$DMG")"
STAGE="$WORK/dmg"
mkdir -p "$STAGE"
cp -R "$APP" "$STAGE/"
ln -s /Applications "$STAGE/Applications"
rm -f "$DMG"
hdiutil create -volname "Nas Reader" -srcfolder "$STAGE" -ov -format UDZO "$DMG"
ls -lh "$DMG"
