#!/bin/bash
# Builds the helper programs bundled in Haul.app, for Apple Silicon and Intel (universal):
#   ffmpeg + ffprobe  minimal LGPL build: joins video/audio, encodes MP3 (with LAME)
#   qjs               QuickJS, the small JavaScript engine yt-dlp uses for YouTube (0.18, built for macOS 13+)
#   yt-dlp            official macOS release, the unpacked one (yt-dlp_macos.zip, downloaded, checksum verified). It goes
#                     to vendor/yt-dlp: yt-dlp_macos, _internal/ and VERSION. Not the one-file yt-dlp_macos: that one
#                     unpacks itself on every start (6 s and more).
# and their licence texts plus a record of how they were built, in vendor/licenses (build-app.sh copies them to
# Haul.app/Contents/Resources/Licenses, make-dmg.sh puts that folder in the DMG):
#   LICENSE-ffmpeg.txt  (ffmpeg's COPYING.LGPLv2.1)   LICENSE-lame.txt (LAME's COPYING)
#   LICENSE-quickjs.txt (QuickJS-ng's LICENSE)        BUILDINFO.txt (versions, source sha256, configure flags)
#   VERSIONS (the same for build-app.sh)              build-vendor.sh (this script: the build recipe)
# Usage: scripts/build-vendor.sh SOURCE_DIR [yt-dlp|qjs|licenses]
#        SOURCE_DIR holds ffmpeg.tar.xz and lame.tar.gz (their exact versions are read from the tarballs).
#        The QuickJS source and yt-dlp are downloaded if missing, and checked.
#        Add "yt-dlp" to refresh only yt-dlp (after changing YTDLP_VERSION and YTDLP_SHA below; seconds).
#        Add "qjs" to refresh only QuickJS (and yt-dlp) without rebuilding ffmpeg.
#        Add "licenses" to only (re)write vendor/licenses from the same sources (seconds; builds nothing).
set -euo pipefail
SRC="$1"
MODE="${2:-all}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/vendor/bin"
YTDLP_OUT="$ROOT/vendor/yt-dlp"
LIC="$ROOT/vendor/licenses"
WORK="$SRC/build"
MIN=13.0
JOBS=$(sysctl -n hw.ncpu)
mkdir -p "$OUT" "$WORK"

QJS_VERSION=0.18.0
QJS_SHA=28bcd89aa3683fd2a946537e5ce3f11cc46b5cbf3383c7561aaef3df5ff9f1dd
QJS_URL="https://github.com/quickjs-ng/quickjs/archive/refs/tags/v$QJS_VERSION.tar.gz"
QJS_TAR="$SRC/quickjs-$QJS_VERSION.tar.gz"

# The sha256 is the line for yt-dlp_macos.zip in the release's SHA2-256SUMS.
YTDLP_VERSION=2026.12.12
YTDLP_SHA=29148ce37b511c90c7df1972b0c42746b20eef22dfc307224a1364ca3b5e1991
YTDLP_URL="https://github.com/yt-dlp/yt-dlp/releases/download/$YTDLP_VERSION/yt-dlp_macos.zip"
YTDLP_ZIP="$SRC/yt-dlp_macos-$YTDLP_VERSION.zip"

# ffmpeg's features, the same for both architectures (and for Haul for Windows, windows/scripts/build-tools.sh).
# LGPL only: never add --enable-gpl, --enable-nonfree or --enable-version3.
FF_FEATURES=(
  --disable-x86asm --disable-doc --disable-ffplay --disable-network --disable-autodetect
  --enable-static --disable-shared --disable-everything
  --enable-ffmpeg --enable-ffprobe --enable-swresample
  --enable-libmp3lame --enable-encoder=libmp3lame,aac
  --enable-protocol=file,pipe
  --enable-demuxer=mov,matroska,mpegts,aac,mp3,ogg,flac,wav
  --enable-muxer=mp4,mov,ipod,matroska,webm,mp3,adts,ogg,opus,flac
  --enable-decoder=aac,mp3,mp3float,opus,vorbis,flac,pcm_s16le,ac3,eac3
  --enable-parser=aac,h264,hevc,vp9,av1,opus,vorbis,mpegaudio,flac,ac3
  --enable-bsf=aac_adtstoasc,h264_mp4toannexb,hevc_mp4toannexb,vp9_superframe,extract_extradata,av1_frame_merge
  --enable-filter=aresample,aformat,anull,null,copy,acopy
)
for a in "${FF_FEATURES[@]}"; do
  case "$a" in --enable-gpl|--enable-nonfree|--enable-version3) echo "refusing non-LGPL-2.1 option $a" >&2; exit 1 ;; esac
done
LAME_CONFIGURE="--disable-shared --enable-static --disable-frontend --disable-dependency-tracking"

# Licence texts from the very sources the helpers are built from, and a record of the build.
write_licenses() {
  local L="$WORK/licenses-src"
  rm -rf "$L" && mkdir -p "$L/ffmpeg" "$L/lame" "$L/qjs"
  # one file at a time: tar fails when a name isn't in the archive (RELEASE/VERSION: either will do)
  local f
  for f in VERSION RELEASE COPYING.LGPLv2.1; do
    tar xf "$SRC/ffmpeg.tar.xz" -C "$L/ffmpeg" --strip-components 1 --include "*/$f" 2>/dev/null || true
  done
  for f in COPYING configure; do tar xf "$SRC/lame.tar.gz" -C "$L/lame" --strip-components 1 --include "*/$f"; done
  tar xf "$QJS_TAR" -C "$L/qjs" --strip-components 1 --include '*/LICENSE'
  [ -f "$L/ffmpeg/COPYING.LGPLv2.1" ] || { echo "ffmpeg.tar.xz has no COPYING.LGPLv2.1" >&2; exit 1; }
  local ff_version lame_version ytdlp_version
  ff_version=$(cat "$L/ffmpeg/VERSION" 2>/dev/null || cat "$L/ffmpeg/RELEASE")
  lame_version=$(sed -n "s/^PACKAGE_VERSION='\(.*\)'$/\1/p" "$L/lame/configure")
  ytdlp_version=$(cat "$YTDLP_OUT/VERSION")
  [ -n "$ff_version" ] && [ -n "$lame_version" ] || { echo "can't read the ffmpeg/LAME versions" >&2; exit 1; }
  mkdir -p "$LIC"
  rm -f "$LIC"/*
  cp "$L/ffmpeg/COPYING.LGPLv2.1" "$LIC/LICENSE-ffmpeg.txt"
  cp "$L/lame/COPYING" "$LIC/LICENSE-lame.txt"
  cp "$L/qjs/LICENSE" "$LIC/LICENSE-quickjs.txt"
  cp "$ROOT/scripts/build-vendor.sh" "$LIC/build-vendor.sh"
  local ff_sha lame_sha ytdlp_sha
  ff_sha=$(shasum -a 256 "$SRC/ffmpeg.tar.xz" | cut -d' ' -f1)
  lame_sha=$(shasum -a 256 "$SRC/lame.tar.gz" | cut -d' ' -f1)
  ytdlp_sha=$YTDLP_SHA
  local ff_configure="--arch=ARCH --target-os=darwin --cc=\"clang -arch ARCH\" --extra-cflags=\"-mmacosx-version-min=$MIN -IPREFIX/include -w\" --extra-ldflags=\"-mmacosx-version-min=$MIN -LPREFIX/lib\" ${FF_FEATURES[*]}"
  {
    printf 'FFMPEG_VERSION=%q\nFFMPEG_SHA256=%q\nLAME_VERSION=%q\nLAME_SHA256=%q\n' "$ff_version" "$ff_sha" "$lame_version" "$lame_sha"
    printf 'QJS_VERSION=%q\nQJS_SHA256=%q\nYTDLP_VERSION=%q\nYTDLP_SHA256=%q\nMACOS_MIN=%q\n' "$QJS_VERSION" "$QJS_SHA" "$ytdlp_version" "$ytdlp_sha" "$MIN"
    printf 'FFMPEG_CONFIGURE=%q\nLAME_CONFIGURE=%q\n' "$ff_configure" "$LAME_CONFIGURE"
  } > "$LIC/VERSIONS"
  {
    echo "Haul for Mac helper programs (universal: arm64 + x86_64, macOS $MIN or newer)"
    echo "built: $(date -r "$OUT/ffmpeg" -u +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || echo unknown) on macOS $(sw_vers -productVersion), $(clang --version | head -n 1)"
    echo "ffmpeg + ffprobe $ff_version: https://ffmpeg.org/releases/ffmpeg-$ff_version.tar.xz (unmodified, sha256 $ff_sha), LGPL 2.1 or later"
    echo "LAME $lame_version: https://downloads.sourceforge.net/project/lame/lame/$lame_version/lame-$lame_version.tar.gz (sha256 $lame_sha), LGPL"
    echo "  build change: the line \"lame_init_old\" is removed from include/libmp3lame.sym (a known LAME 3.100 build bug on macOS)"
    echo "QuickJS-ng $QJS_VERSION: $QJS_URL (sha256 $QJS_SHA), MIT"
    echo "yt-dlp $ytdlp_version: $YTDLP_URL, unpacked, unchanged (sha256 $ytdlp_sha), Unlicense"
    echo "  the licences of Python and the libraries in it: Contents/Resources/yt-dlp/_internal/THIRD_PARTY_LICENSES.txt"
    echo
    echo "Built once per architecture (ARCH = arm64, x86_64; PREFIX = where LAME was installed for that ARCH),"
    echo "then joined with lipo and stripped (strip -x):"
    echo "lame configure: --host=ARCH-apple-darwin --prefix=PREFIX $LAME_CONFIGURE CFLAGS=\"-arch ARCH -mmacosx-version-min=$MIN -O2 -w\" LDFLAGS=\"-arch ARCH -mmacosx-version-min=$MIN\""
    echo "ffmpeg configure: $ff_configure"
    echo "  (plus --enable-cross-compile for the architecture that isn't the build Mac's)"
    echo "qjs: cmake -DCMAKE_BUILD_TYPE=Release -DCMAKE_OSX_ARCHITECTURES=\"arm64;x86_64\" -DCMAKE_OSX_DEPLOYMENT_TARGET=$MIN, target qjs_exe"
    echo "The complete recipe is build-vendor.sh in this folder (scripts/build-vendor.sh in Haul's source)."
    echo
    echo "sha256 of the files in Haul.app/Contents/Resources/bin:"
    (cd "$OUT" && shasum -a 256 ffmpeg ffprobe qjs 2>/dev/null || true)
  } > "$LIC/BUILDINFO.txt"
  rm -rf "$L"
  echo "licences and build record: $LIC"
}

[ -f "$QJS_TAR" ] || curl -fsSL -o "$QJS_TAR" "$QJS_URL"
echo "$QJS_SHA  $QJS_TAR" | shasum -a 256 -c -
if [ "$MODE" = licenses ]; then
  [ -x "$OUT/ffmpeg" ] || { echo "vendor/bin has no ffmpeg yet: run the full build first" >&2; exit 1; }
  write_licenses
  exit 0
fi

# --- yt-dlp ---------------------------------------------------------------------------------
[ -f "$YTDLP_ZIP" ] || curl -fsSL -o "$YTDLP_ZIP" "$YTDLP_URL"
echo "$YTDLP_SHA  $YTDLP_ZIP" | shasum -a 256 -c -
rm -rf "$YTDLP_OUT" "$YTDLP_OUT.new" && mkdir -p "$YTDLP_OUT.new"
ditto -x -k "$YTDLP_ZIP" "$YTDLP_OUT.new"
[ "$("$YTDLP_OUT.new/yt-dlp_macos" --version)" = "$YTDLP_VERSION" ] || { echo "yt-dlp $YTDLP_VERSION doesn't start" >&2; exit 1; }
echo "$YTDLP_VERSION" > "$YTDLP_OUT.new/VERSION"
mv "$YTDLP_OUT.new" "$YTDLP_OUT"
rm -f "$OUT/yt-dlp"   # the one-file copy of earlier versions
echo "yt-dlp $YTDLP_VERSION: $(lipo -archs "$YTDLP_OUT/yt-dlp_macos"), needs macOS $(find "$YTDLP_OUT" -type f -perm +111 -exec otool -l {} + 2>/dev/null \
  | awk '$1=="cmd"{c=$2} (c=="LC_BUILD_VERSION" && $1=="minos") || (c=="LC_VERSION_MIN_MACOSX" && $1=="version"){print $2}' | sort -V | tail -n 1) or newer"
if [ "$MODE" = yt-dlp ]; then
  [ -x "$OUT/ffmpeg" ] && write_licenses
  exit 0
fi

# --- QuickJS 0.18.0, built from source for macOS 13+ (the official Mac builds need macOS 26) ----
# Use 0.12 or newer: older versions solve YouTube's JavaScript checks about 10x slower.
QJS_DIR="$WORK/quickjs-$QJS_VERSION"
rm -rf "$QJS_DIR" && mkdir -p "$QJS_DIR"
tar xzf "$QJS_TAR" -C "$QJS_DIR" --strip-components 1
cmake -S "$QJS_DIR" -B "$QJS_DIR/build" -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_OSX_ARCHITECTURES="arm64;x86_64" -DCMAKE_OSX_DEPLOYMENT_TARGET=$MIN >/dev/null
cmake --build "$QJS_DIR/build" --target qjs_exe -j $JOBS >/dev/null
cp "$QJS_DIR/build/qjs" "$OUT/qjs"
strip -x "$OUT/qjs"
codesign --force --sign - "$OUT/qjs"   # both halves: the linker signs only the arm64 one
if [ "$MODE" = qjs ]; then
  echo "qjs $QJS_VERSION: $(lipo -archs "$OUT/qjs"), needs macOS $(otool -l "$OUT/qjs" | awk '/minos/{print $2; exit}') or newer"
  [ -x "$OUT/ffmpeg" ] && write_licenses
  exit 0
fi

# --- LAME + ffmpeg, once per architecture, then joined -------------------------------------
for ARCH in arm64 x86_64; do
  HOST=$([ $ARCH = arm64 ] && echo aarch64-apple-darwin || echo x86_64-apple-darwin)
  P="$WORK/prefix-$ARCH"
  FLAGS="-arch $ARCH -mmacosx-version-min=$MIN"

  rm -rf "$WORK/lame-$ARCH" && mkdir -p "$WORK/lame-$ARCH"
  tar xzf "$SRC/lame.tar.gz" -C "$WORK/lame-$ARCH" --strip-components 1
  (cd "$WORK/lame-$ARCH"
   sed -i '' '/lame_init_old/d' include/libmp3lame.sym      # known LAME 3.100 build bug on macOS
   ./configure --host=$HOST --prefix="$P" $LAME_CONFIGURE CFLAGS="$FLAGS -O2 -w" LDFLAGS="$FLAGS" >/dev/null
   make -j $JOBS >/dev/null && make install >/dev/null)

  rm -rf "$WORK/ffmpeg-$ARCH" && mkdir -p "$WORK/ffmpeg-$ARCH"
  tar xJf "$SRC/ffmpeg.tar.xz" -C "$WORK/ffmpeg-$ARCH" --strip-components 1
  (cd "$WORK/ffmpeg-$ARCH"
   CROSS=""; [ $ARCH != "$(uname -m)" ] && CROSS="--enable-cross-compile"
   ./configure --prefix="$P" --arch=$ARCH --target-os=darwin $CROSS --cc="clang -arch $ARCH" \
     --extra-cflags="-mmacosx-version-min=$MIN -I$P/include -w" --extra-ldflags="-mmacosx-version-min=$MIN -L$P/lib" \
     "${FF_FEATURES[@]}" > "$WORK/ffmpeg-configure-$ARCH.log"
   grep -q 'License: LGPL version 2.1 or later' "$WORK/ffmpeg-configure-$ARCH.log" \
     || { echo "ffmpeg is not configured as LGPL 2.1 (see $WORK/ffmpeg-configure-$ARCH.log)" >&2; exit 1; }
   make -j $JOBS >/dev/null)
done

for exe in ffmpeg ffprobe; do
  lipo -create "$WORK/ffmpeg-arm64/$exe" "$WORK/ffmpeg-x86_64/$exe" -output "$OUT/$exe"
done
strip -x "$OUT/ffmpeg" "$OUT/ffprobe" "$OUT/qjs" 2>/dev/null || true
codesign --force --sign - "$OUT/ffmpeg" "$OUT/ffprobe" "$OUT/qjs"
ls -la "$OUT"
for f in "$OUT"/*; do lipo -archs "$f" | sed "s|^|$(basename "$f"): |"; done
write_licenses
