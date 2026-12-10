#!/bin/bash
# Builds Haul.app into ./dist. Usage: scripts/build-app.sh [--universal] [--bundle-tools]
set -euo pipefail
cd "$(dirname "$0")/.."
UNIVERSAL=0; TOOLS=0
for a in "$@"; do case $a in --universal) UNIVERSAL=1;; --bundle-tools) TOOLS=1;; esac; done

APP=dist/Haul.app
rm -rf "$APP"; mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Helpers" "$APP/Contents/Resources/bin"

if [ $UNIVERSAL = 1 ]; then
  swift build -c release --triple arm64-apple-macosx13.0
  swift build -c release --triple x86_64-apple-macosx13.0
  lipo -create .build/{arm64,x86_64}-apple-macosx/release/HaulApp -output "$APP/Contents/MacOS/Haul"
  lipo -create .build/{arm64,x86_64}-apple-macosx/release/haul -output "$APP/Contents/Helpers/haul"
else
  swift build -c release
  cp .build/release/HaulApp "$APP/Contents/MacOS/Haul"
  # The file system ignores case, so the command-line tool cannot sit next to "Haul".
  cp .build/release/haul "$APP/Contents/Helpers/haul"
fi

cp Resources/Info.plist "$APP/Contents/Info.plist"
if [ ! -f .build/AppIcon.icns ]; then
  swift scripts/make-icon.swift .build/AppIcon.iconset
  iconutil -c icns .build/AppIcon.iconset -o .build/AppIcon.icns
fi
cp .build/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
[ -d BrowserExtension ] && cp -R BrowserExtension "$APP/Contents/Resources/BrowserExtension"
if [ $TOOLS = 1 ]; then
  cp vendor/bin/* "$APP/Contents/Resources/bin/"
fi

codesign --force --deep --sign - "$APP"
echo "built $APP"
