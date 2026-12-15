#!/bin/bash
# Packs dist/Haul.app into dist/Haul-<version>.dmg with a drag-to-Applications layout, the read-me and the
# Licenses folder (from the app, see build-app.sh).
set -euo pipefail
cd "$(dirname "$0")/.."
VERSION=$(/usr/libexec/PlistBuddy -c "Print CFBundleShortVersionString" dist/Haul.app/Contents/Info.plist)
STAGE=$(mktemp -d)
cp -R dist/Haul.app "$STAGE/"
ln -s /Applications "$STAGE/Applications"
cp "Resources/Read Me First.txt" "$STAGE/"
# Licence texts of the bundled helpers (ffmpeg and LAME are LGPL): required whenever the app carries them.
if [ -d dist/Haul.app/Contents/Resources/Licenses ]; then
  cp -R dist/Haul.app/Contents/Resources/Licenses "$STAGE/Licenses"
elif [ -n "$(ls dist/Haul.app/Contents/Resources/bin 2>/dev/null)" ]; then
  echo "dist/Haul.app has helpers but no Licenses folder: build it with scripts/build-app.sh --universal --bundle-tools" >&2
  rm -rf "$STAGE"; exit 1
else
  echo "warning: dist/Haul.app has no bundled helpers (built without --bundle-tools): not for friends" >&2
fi
rm -f "dist/Haul-$VERSION.dmg"
hdiutil create -volname "Haul $VERSION" -srcfolder "$STAGE" -ov -format UDZO "dist/Haul-$VERSION.dmg" >/dev/null
rm -rf "$STAGE"
ls -la "dist/Haul-$VERSION.dmg"
