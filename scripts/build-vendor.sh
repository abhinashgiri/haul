#!/bin/bash
# Builds the helper programs bundled in Haul.app, for Apple Silicon and Intel (universal):
#   ffmpeg + ffprobe  minimal LGPL build: joins video/audio, encodes MP3 (with LAME)
#   qjs               QuickJS, the small JavaScript engine yt-dlp uses for YouTube (0.18, built for macOS 13+)
#   yt-dlp            official macOS release (downloaded, checksum verified)
# Usage: scripts/build-vendor.sh SOURCE_DIR [qjs]
#        SOURCE_DIR holds ffmpeg.tar.xz, lame.tar.gz, yt-dlp_macos and SHA2-256SUMS
#        (the QuickJS source is downloaded and checked if missing).
#        Add "qjs" to refresh only QuickJS (and yt-dlp) without rebuilding ffmpeg.
set -euo pipefail
SRC="$1"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/vendor/bin"
WORK="$SRC/build"
MIN=13.0
JOBS=$(sysctl -n hw.ncpu)
mkdir -p "$OUT" "$WORK"

# --- yt-dlp ---------------------------------------------------------------------------------
(cd "$SRC" && grep " yt-dlp_macos$" SHA2-256SUMS | shasum -a 256 -c -)
cp "$SRC/yt-dlp_macos" "$OUT/yt-dlp"
chmod +x "$OUT/yt-dlp"

# --- QuickJS 0.18.0, built from source for macOS 13+ (the official Mac builds need macOS 26) ----
# Use 0.12 or newer: older versions solve YouTube's JavaScript checks about 10x slower.
QJS_VERSION=0.18.0
QJS_TAR="$SRC/quickjs-$QJS_VERSION.tar.gz"
[ -f "$QJS_TAR" ] || curl -fsSL -o "$QJS_TAR" "https://github.com/quickjs-ng/quickjs/archive/refs/tags/v$QJS_VERSION.tar.gz"
echo "28bcd89aa3683fd2a946537e5ce3f11cc46b5cbf3383c7561aaef3df5ff9f1dd  $QJS_TAR" | shasum -a 256 -c -
QJS_DIR="$WORK/quickjs-$QJS_VERSION"
rm -rf "$QJS_DIR" && mkdir -p "$QJS_DIR"
tar xzf "$QJS_TAR" -C "$QJS_DIR" --strip-components 1
cmake -S "$QJS_DIR" -B "$QJS_DIR/build" -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_OSX_ARCHITECTURES="arm64;x86_64" -DCMAKE_OSX_DEPLOYMENT_TARGET=$MIN >/dev/null
cmake --build "$QJS_DIR/build" --target qjs_exe -j $JOBS >/dev/null
cp "$QJS_DIR/build/qjs" "$OUT/qjs"
strip -x "$OUT/qjs"
[ "${2:-all}" = qjs ] && { echo "qjs $QJS_VERSION: $(lipo -archs "$OUT/qjs"), needs macOS $(otool -l "$OUT/qjs" | awk '/minos/{print $2; exit}') or newer"; exit 0; }

# --- LAME + ffmpeg, once per architecture, then joined -------------------------------------
for ARCH in arm64 x86_64; do
  HOST=$([ $ARCH = arm64 ] && echo aarch64-apple-darwin || echo x86_64-apple-darwin)
  P="$WORK/prefix-$ARCH"
  FLAGS="-arch $ARCH -mmacosx-version-min=$MIN"

  rm -rf "$WORK/lame-$ARCH" && mkdir -p "$WORK/lame-$ARCH"
  tar xzf "$SRC/lame.tar.gz" -C "$WORK/lame-$ARCH" --strip-components 1
  (cd "$WORK/lame-$ARCH"
   sed -i '' '/lame_init_old/d' include/libmp3lame.sym      # known LAME 3.100 build bug on macOS
   ./configure --host=$HOST --prefix="$P" --disable-shared --enable-static --disable-frontend \
     --disable-dependency-tracking CFLAGS="$FLAGS -O2 -w" LDFLAGS="$FLAGS" >/dev/null
   make -j $JOBS >/dev/null && make install >/dev/null)

  rm -rf "$WORK/ffmpeg-$ARCH" && mkdir -p "$WORK/ffmpeg-$ARCH"
  tar xJf "$SRC/ffmpeg.tar.xz" -C "$WORK/ffmpeg-$ARCH" --strip-components 1
  (cd "$WORK/ffmpeg-$ARCH"
   CROSS=""; [ $ARCH != "$(uname -m)" ] && CROSS="--enable-cross-compile"
   ./configure --prefix="$P" --arch=$ARCH --target-os=darwin $CROSS --cc="clang -arch $ARCH" \
     --extra-cflags="-mmacosx-version-min=$MIN -I$P/include -w" --extra-ldflags="-mmacosx-version-min=$MIN -L$P/lib" \
     --disable-x86asm --disable-doc --disable-ffplay --disable-network --disable-autodetect \
     --enable-static --disable-shared --disable-everything \
     --enable-ffmpeg --enable-ffprobe --enable-swresample \
     --enable-libmp3lame --enable-encoder=libmp3lame,aac \
     --enable-protocol=file,pipe \
     --enable-demuxer=mov,matroska,mpegts,aac,mp3,ogg,flac,wav \
     --enable-muxer=mp4,mov,ipod,matroska,webm,mp3,adts,ogg,opus,flac \
     --enable-decoder=aac,mp3,mp3float,opus,vorbis,flac,pcm_s16le,ac3,eac3 \
     --enable-parser=aac,h264,hevc,vp9,av1,opus,vorbis,mpegaudio,flac,ac3 \
     --enable-bsf=aac_adtstoasc,h264_mp4toannexb,hevc_mp4toannexb,vp9_superframe,extract_extradata,av1_frame_merge \
     --enable-filter=aresample,aformat,anull,null,copy,acopy >/dev/null
   make -j $JOBS >/dev/null)
done

for exe in ffmpeg ffprobe; do
  lipo -create "$WORK/ffmpeg-arm64/$exe" "$WORK/ffmpeg-x86_64/$exe" -output "$OUT/$exe"
done
strip -x "$OUT/ffmpeg" "$OUT/ffprobe" "$OUT/qjs" 2>/dev/null || true
ls -la "$OUT"
for f in "$OUT"/*; do lipo -archs "$f" | sed "s|^|$(basename "$f"): |"; done
