#!/usr/bin/env bash
# Cross-compiles the helper programs Haul for Windows bundles, on Linux x86_64 (GitHub Actions ubuntu-latest):
#   ffmpeg.exe + ffprobe.exe  minimal static LGPL build (same feature set as scripts/build-vendor.sh), MP3 via LAME
#   qjs.exe                   QuickJS-ng, the JavaScript engine yt-dlp uses for YouTube
# Toolchain: llvm-mingw (clang + UCRT). UCRT ships with Windows 10+, so no VC++ redistributable is needed.
#
# usage: windows/scripts/build-tools.sh ARCH OUTDIR      ARCH = x64 | arm64 | x86
#
# OUTDIR receives: ffmpeg.exe ffprobe.exe qjs.exe LICENSE-ffmpeg.txt LICENSE-lame.txt LICENSE-quickjs.txt
#                  SHA256SUMS BUILDINFO.txt
# HAUL_SRC_CACHE (default $HOME/haul-src) keeps the downloaded tarballs and the toolchain, so CI can cache it.
# Every download is checked against the sha256 pinned below; a mismatch stops the build.
set -euo pipefail

# --- pins -------------------------------------------------------------------------------------
LLVM_MINGW_VERSION=20261202
LLVM_MINGW_URL="https://github.com/mstorsjo/llvm-mingw/releases/download/$LLVM_MINGW_VERSION/llvm-mingw-$LLVM_MINGW_VERSION-ucrt-ubuntu-22.04-x86_64.tar.xz"
LLVM_MINGW_SHA=a6e2251b0e80035795726afe6b8f5be7c095826ff28434188ce18c4b82f0802b

FFMPEG_VERSION=8.0.4
FFMPEG_URL="https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz"
FFMPEG_SHA=4ac09a40b68b0d5328c195b264ed92021d821bfc26dfba80c3be25c47aec2e3a

LAME_VERSION=3.100
LAME_URL="https://downloads.sourceforge.net/project/lame/lame/$LAME_VERSION/lame-$LAME_VERSION.tar.gz"
LAME_SHA=ddfe36cab873794038ae2c1210557ad34857a4b6bdc515785d1da9e175b1da1e

QJS_VERSION=0.18.0
QJS_URL="https://github.com/quickjs-ng/quickjs/archive/refs/tags/v$QJS_VERSION.tar.gz"
QJS_SHA=28bcd89aa3683fd2a946537e5ce3f11cc46b5cbf3383c7561aaef3df5ff9f1dd

# --- arguments ----------------------------------------------------------------------------------
die() { echo "build-tools: $*" >&2; exit 1; }
[ $# -eq 2 ] || die "usage: $0 x64|arm64|x86 OUTDIR"
ARCH="$1"
case "$ARCH" in
  x64)   TRIPLE=x86_64-w64-mingw32;  FF_ARCH=x86_64;  CM_PROC=AMD64; PE_MACHINE=8664; ARCH_CFLAGS="" ;;
  arm64) TRIPLE=aarch64-w64-mingw32; FF_ARCH=aarch64; CM_PROC=ARM64; PE_MACHINE=aa64; ARCH_CFLAGS="" ;;
  x86)   TRIPLE=i686-w64-mingw32;    FF_ARCH=x86;     CM_PROC=X86;   PE_MACHINE=014c; ARCH_CFLAGS="-msse2" ;;
  *) die "unknown ARCH '$ARCH' (want x64, arm64 or x86)" ;;
esac
[ "$(uname -s)" = Linux ] && [ "$(uname -m)" = x86_64 ] || die "runs only on Linux x86_64 (GitHub Actions ubuntu-latest)"
mkdir -p "$2"
OUT="$(cd "$2" && pwd)"

CACHE="${HAUL_SRC_CACHE:-$HOME/haul-src}"
WORK="${RUNNER_TEMP:-/tmp}/haul-build-$ARCH"
JOBS="$(nproc)"
mkdir -p "$CACHE"
rm -rf "$WORK" && mkdir -p "$WORK"

# Runs a command with its output in a log; on failure prints the log's tail (and config.log's, if given).
run() {
  local log="$1" cfglog="$2"; shift 2
  if ! "$@" >"$log" 2>&1; then
    echo "build-tools: FAILED: $*" >&2
    echo "----- last 40 lines of $log -----" >&2; tail -n 40 "$log" >&2
    if [ -n "$cfglog" ] && [ -f "$cfglog" ]; then
      echo "----- last 40 lines of $cfglog -----" >&2; tail -n 40 "$cfglog" >&2
    fi
    exit 1
  fi
}

# fetch URL SHA256 FILE: downloads into the cache if missing, then always checks the pin.
fetch() {
  local url="$1" sha="$2" dest="$CACHE/$3"
  if [ ! -f "$dest" ]; then
    echo "downloading $url"
    # ffmpeg.org sometimes resets connections from GitHub's machines; plain --retry doesn't count that as temporary.
    curl -fsSL --connect-timeout 20 --retry 12 --retry-all-errors --retry-delay 20 --retry-max-time 420 -o "$dest.part" "$url"
    mv "$dest.part" "$dest"
  fi
  if ! echo "$sha  $dest" | sha256sum -c --quiet - ; then
    rm -f "$dest"
    die "sha256 mismatch for $url (expected $sha); the cached copy was deleted"
  fi
}

# --- toolchain ----------------------------------------------------------------------------------
fetch "$LLVM_MINGW_URL" "$LLVM_MINGW_SHA" "llvm-mingw-$LLVM_MINGW_VERSION.tar.xz"
TOOLCHAIN="$CACHE/llvm-mingw-$LLVM_MINGW_VERSION"
if [ ! -f "$TOOLCHAIN/.complete" ]; then
  rm -rf "$TOOLCHAIN" && mkdir -p "$TOOLCHAIN"
  tar xJf "$CACHE/llvm-mingw-$LLVM_MINGW_VERSION.tar.xz" -C "$TOOLCHAIN" --strip-components 1
  touch "$TOOLCHAIN/.complete"
fi
export PATH="$TOOLCHAIN/bin:$PATH"
for t in clang ar ranlib nm strip windres; do
  command -v "$TRIPLE-$t" >/dev/null || die "toolchain is missing $TRIPLE-$t"
done
command -v llvm-objdump >/dev/null || die "toolchain is missing llvm-objdump"
command -v cmake >/dev/null || die "cmake is required"

# LAME 3.100's config.sub (2015) doesn't know aarch64-w64-mingw32: use the system's (package autotools-dev).
for f in config.sub config.guess; do
  [ -f "/usr/share/misc/$f" ] || die "/usr/share/misc/$f missing: sudo apt-get install -y autotools-dev"
done
BUILD_TRIPLE="$(/usr/share/misc/config.guess)"

# --- sources ------------------------------------------------------------------------------------
fetch "$FFMPEG_URL" "$FFMPEG_SHA" "ffmpeg-$FFMPEG_VERSION.tar.xz"
fetch "$LAME_URL" "$LAME_SHA" "lame-$LAME_VERSION.tar.gz"
fetch "$QJS_URL" "$QJS_SHA" "quickjs-$QJS_VERSION.tar.gz"

P="$WORK/prefix"

# --- LAME (static library) ------------------------------------------------------------------------
echo "== LAME $LAME_VERSION for $TRIPLE"
LAME_DIR="$WORK/lame"
mkdir -p "$LAME_DIR"
tar xzf "$CACHE/lame-$LAME_VERSION.tar.gz" -C "$LAME_DIR" --strip-components 1
cp /usr/share/misc/config.sub /usr/share/misc/config.guess "$LAME_DIR/"
sed -i '/lame_init_old/d' "$LAME_DIR/include/libmp3lame.sym"     # known LAME 3.100 build bug
(cd "$LAME_DIR"
 run "$WORK/lame-configure.log" "$LAME_DIR/config.log" \
   ./configure --build="$BUILD_TRIPLE" --host="$TRIPLE" --prefix="$P" \
     --disable-shared --enable-static --disable-frontend --disable-dependency-tracking \
     CC="$TRIPLE-clang" CFLAGS="-O2 -w $ARCH_CFLAGS"
 run "$WORK/lame-make.log" "" make -j "$JOBS"
 run "$WORK/lame-install.log" "" make install)
[ -f "$P/lib/libmp3lame.a" ] || die "LAME did not produce libmp3lame.a"

# --- ffmpeg + ffprobe ----------------------------------------------------------------------------
echo "== ffmpeg $FFMPEG_VERSION for $TRIPLE"
FF_DIR="$WORK/ffmpeg"
mkdir -p "$FF_DIR"
tar xJf "$CACHE/ffmpeg-$FFMPEG_VERSION.tar.xz" -C "$FF_DIR" --strip-components 1
FF_ARGS=(
  --target-os=mingw32 --arch="$FF_ARCH" --enable-cross-compile
  --cross-prefix="$TRIPLE-" --cc="$TRIPLE-clang" --pkg-config=false
  --extra-cflags="-I$P/include $ARCH_CFLAGS" --extra-ldflags="-L$P/lib -static"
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
for a in "${FF_ARGS[@]}"; do
  case "$a" in --enable-gpl|--enable-nonfree|--enable-version3) die "refusing non-LGPL-2.1 option $a" ;; esac
done
(cd "$FF_DIR"
 run "$WORK/ffmpeg-configure.log" "$FF_DIR/ffbuild/config.log" ./configure "${FF_ARGS[@]}"
 grep -q 'License: LGPL version 2.1 or later' "$WORK/ffmpeg-configure.log" || die "ffmpeg is not configured as LGPL 2.1"
 run "$WORK/ffmpeg-make.log" "" make -j "$JOBS")

# --- QuickJS (qjs.exe) ---------------------------------------------------------------------------
echo "== QuickJS-ng $QJS_VERSION for $TRIPLE"
QJS_DIR="$WORK/quickjs"
mkdir -p "$QJS_DIR"
tar xzf "$CACHE/quickjs-$QJS_VERSION.tar.gz" -C "$QJS_DIR" --strip-components 1
run "$WORK/qjs-cmake.log" "" cmake -S "$QJS_DIR" -B "$QJS_DIR/build" -DCMAKE_BUILD_TYPE=Release \
  -DCMAKE_SYSTEM_NAME=Windows -DCMAKE_SYSTEM_PROCESSOR="$CM_PROC" \
  -DCMAKE_C_COMPILER="$TRIPLE-clang" -DCMAKE_RC_COMPILER="$TRIPLE-windres" \
  -DCMAKE_AR="$(command -v "$TRIPLE-ar")" -DCMAKE_RANLIB="$(command -v "$TRIPLE-ranlib")" \
  -DCMAKE_C_FLAGS="$ARCH_CFLAGS" -DQJS_BUILD_CLI_STATIC=ON
run "$WORK/qjs-build.log" "" cmake --build "$QJS_DIR/build" --target qjs_exe -j "$JOBS"

# --- collect ------------------------------------------------------------------------------------
rm -f "$OUT"/ffmpeg.exe "$OUT"/ffprobe.exe "$OUT"/qjs.exe "$OUT"/LICENSE-*.txt "$OUT"/SHA256SUMS "$OUT"/BUILDINFO.txt
cp "$FF_DIR/ffmpeg.exe" "$FF_DIR/ffprobe.exe" "$QJS_DIR/build/qjs.exe" "$OUT/"
"$TRIPLE-strip" "$OUT/ffmpeg.exe" "$OUT/ffprobe.exe" "$OUT/qjs.exe"
cp "$FF_DIR/COPYING.LGPLv2.1" "$OUT/LICENSE-ffmpeg.txt"
cp "$LAME_DIR/COPYING" "$OUT/LICENSE-lame.txt"
cp "$QJS_DIR/LICENSE" "$OUT/LICENSE-quickjs.txt"

# --- self-checks ----------------------------------------------------------------------------------
ALLOWED='^(kernel32|user32|advapi32|shell32|ole32|oleaut32|ws2_32|bcrypt|secur32|shlwapi|psapi|ucrtbase|api-ms-win-crt-[a-z0-9-]+|api-ms-win-core-[a-z0-9-]+)\.dll$'
bad=0
for exe in ffmpeg.exe ffprobe.exe qjs.exe; do
  f="$OUT/$exe"
  # PE machine type: e_lfanew at 0x3c, then "PE\0\0", then the 2-byte machine field.
  pe=$(od -An -tu4 -j60 -N4 "$f" | tr -d ' ')
  machine=$(od -An -tx2 -j$((pe + 4)) -N2 "$f" | tr -d ' ')
  fmt=$(llvm-objdump -f "$f" | grep -m1 'file format' | sed 's/.*file format //')
  if [ "$machine" != "$PE_MACHINE" ]; then
    echo "build-tools: $exe has PE machine 0x$machine ($fmt), expected 0x$PE_MACHINE for $ARCH" >&2; bad=1
  fi
  dlls=$(llvm-objdump -p "$f" | sed -n 's/^[[:space:]]*DLL Name:[[:space:]]*//p' | tr -d '\r' | sort -fu)
  echo "$exe ($fmt, machine 0x$machine) imports: $(echo $dlls)"
  while IFS= read -r d; do
    [ -n "$d" ] || continue
    if ! echo "$d" | grep -qiE "$ALLOWED"; then
      echo "build-tools: $exe imports non-system DLL $d" >&2; bad=1
    fi
  done <<<"$dlls"
  [ -n "$dlls" ] || { echo "build-tools: no imports found in $exe (llvm-objdump output changed?)" >&2; bad=1; }
done
[ $bad -eq 0 ] || die "self-checks failed"

(cd "$OUT" && sha256sum ffmpeg.exe ffprobe.exe qjs.exe > SHA256SUMS)

{
  echo "Haul for Windows helper programs ($ARCH, $TRIPLE)"
  echo "built: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "toolchain: llvm-mingw $LLVM_MINGW_VERSION (UCRT), $("$TRIPLE-clang" --version | head -n 1)"
  echo "ffmpeg: $FFMPEG_VERSION ($FFMPEG_URL, sha256 $FFMPEG_SHA), LGPL 2.1 or later"
  echo "lame: $LAME_VERSION ($LAME_URL, sha256 $LAME_SHA), LGPL"
  echo "quickjs-ng: $QJS_VERSION ($QJS_URL, sha256 $QJS_SHA), MIT"
  echo "lame configure: --host=$TRIPLE --disable-shared --enable-static --disable-frontend CFLAGS=\"-O2 -w $ARCH_CFLAGS\""
  echo "ffmpeg configure: ${FF_ARGS[*]}"
  echo "qjs cmake: -DCMAKE_SYSTEM_NAME=Windows -DCMAKE_SYSTEM_PROCESSOR=$CM_PROC -DCMAKE_C_COMPILER=$TRIPLE-clang -DQJS_BUILD_CLI_STATIC=ON --target qjs_exe"
  echo
  echo "SHA256SUMS:"
  cat "$OUT/SHA256SUMS"
} > "$OUT/BUILDINFO.txt"

rm -rf "$WORK"
echo "== done: $OUT"
ls -l "$OUT"
