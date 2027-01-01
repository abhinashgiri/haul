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
  lipo -create .build/{arm64,x86_64}-apple-macosx/release/haul-js -output "$APP/Contents/Helpers/haul-js"
else
  swift build -c release
  cp .build/release/HaulApp "$APP/Contents/MacOS/Haul"
  # The file system ignores case, so the command-line tool cannot sit next to "Haul".
  cp .build/release/haul "$APP/Contents/Helpers/haul"
  cp .build/release/haul-js "$APP/Contents/Helpers/haul-js"
fi

cp Resources/Info.plist "$APP/Contents/Info.plist"
if [ ! -f .build/AppIcon.icns ]; then
  swift scripts/make-icon.swift .build/AppIcon.iconset
  iconutil -c icns .build/AppIcon.iconset -o .build/AppIcon.icns
fi
cp .build/AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"
mkdir -p "$APP/Contents/Resources/YtDlpPlugin" && cp -R YtDlpPlugin/haul "$APP/Contents/Resources/YtDlpPlugin/"
find "$APP/Contents/Resources/YtDlpPlugin" -name __pycache__ -prune -exec rm -rf {} +
[ -d BrowserExtension ] && cp -R BrowserExtension "$APP/Contents/Resources/BrowserExtension"

# Firefox needs its own manifest (BrowserExtension/FIREFOX.md): made by the extension's packaging script (Node).
# The setup window offers it for a temporary load in about:debugging. A copy signed by Mozilla, if there is one for
# this extension version in dist/firefox-signed/ (web-ext's output, or the file downloaded from addons.mozilla.org),
# goes in as Haul-Firefox.xpi: then the setup window installs it for good.
if command -v node >/dev/null; then
  rm -rf .build/extension
  node BrowserExtension/tools/package.mjs --out .build/extension --unpacked >/dev/null
  cp -R .build/extension/haul-firefox "$APP/Contents/Resources/BrowserExtension-Firefox"
  EXT_VERSION=$(plutil -extract version raw BrowserExtension/manifest.json)
  SIGNED=$(ls -t dist/firefox-signed/*-"$EXT_VERSION".xpi 2>/dev/null | head -n 1 || true)
  if [ -n "$SIGNED" ]; then
    cp "$SIGNED" "$APP/Contents/Resources/Haul-Firefox.xpi"
    echo "Firefox: signed add-on $SIGNED"
  else
    echo "Firefox: no signed add-on for extension $EXT_VERSION in dist/firefox-signed (temporary load only)"
  fi
else
  echo "warning: node not found, so the app has no Firefox version of the extension" >&2
fi

cp Resources/Credits.html "$APP/Contents/Resources/Credits.html"   # shown in Haul › About Haul
if [ $TOOLS = 1 ]; then
  [ -f vendor/yt-dlp/VERSION ] || { echo "missing vendor/yt-dlp: run scripts/build-vendor.sh SOURCE_DIR yt-dlp" >&2; exit 1; }
  for f in vendor/bin/*; do
    [ "$(basename "$f")" = yt-dlp ] || cp "$f" "$APP/Contents/Resources/bin/"   # not an old one-file yt-dlp
  done
  ditto vendor/yt-dlp "$APP/Contents/Resources/yt-dlp"   # unpacked: yt-dlp_macos, _internal, VERSION
  # Licence texts and build record of the helpers (written by scripts/build-vendor.sh), plus the notice
  # Resources/Licenses.txt with the versions filled in. The DMG shows this folder as "Licenses".
  LIC=vendor/licenses
  for f in VERSIONS BUILDINFO.txt LICENSE-ffmpeg.txt LICENSE-lame.txt LICENSE-quickjs.txt build-vendor.sh; do
    [ -f "$LIC/$f" ] || { echo "missing $LIC/$f: run scripts/build-vendor.sh SOURCE_DIR licenses" >&2; exit 1; }
  done
  mkdir -p "$APP/Contents/Resources/Licenses"
  (set -a; . "$LIC/VERSIONS"; set +a
   perl -pe 's/@([A-Z0-9_]+)@/defined $ENV{$1} ? $ENV{$1} : die "Licenses.txt: unknown \@$1\@\n"/ge' \
     Resources/Licenses.txt > "$APP/Contents/Resources/Licenses/Licenses.txt")
  cp "$LIC"/BUILDINFO.txt "$LIC"/LICENSE-*.txt "$LIC"/build-vendor.sh "$APP/Contents/Resources/Licenses/"
fi

codesign --force --deep --sign - "$APP"
# Without this permission macOS' JavaScript engine can't compile the script to machine code and is 5 times slower. After
# --deep, which would take it away again; then the app's own signature once more.
codesign --force --sign - --entitlements Resources/haul-js.entitlements "$APP/Contents/Helpers/haul-js"
codesign --force --sign - "$APP"
codesign --verify --deep --strict "$APP"
echo "built $APP"
