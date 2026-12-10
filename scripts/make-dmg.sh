#!/bin/bash
# Packs dist/Haul.app into dist/Haul-<version>.dmg with a drag-to-Applications layout.
set -euo pipefail
cd "$(dirname "$0")/.."
VERSION=$(/usr/libexec/PlistBuddy -c "Print CFBundleShortVersionString" dist/Haul.app/Contents/Info.plist)
STAGE=$(mktemp -d)
cp -R dist/Haul.app "$STAGE/"
ln -s /Applications "$STAGE/Applications"
cp "Resources/Read Me First.txt" "$STAGE/"
rm -f "dist/Haul-$VERSION.dmg"
hdiutil create -volname "Haul $VERSION" -srcfolder "$STAGE" -ov -format UDZO "dist/Haul-$VERSION.dmg" >/dev/null
rm -rf "$STAGE"
ls -la "dist/Haul-$VERSION.dmg"
