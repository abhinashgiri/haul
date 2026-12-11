#!/bin/bash
# Builds everything the Windows VM test needs into BUNDLE_DIR, then serve it with vm-host.py:
#   windows/tests/make-vm-bundle.sh ~/haul-vm
#   python3 -I windows/tests/vm-host.py ~/haul-vm
# Needs the .NET 10 SDK on the Mac (brew install dotnet@10).
set -euo pipefail
OUT="${1:?usage: make-vm-bundle.sh BUNDLE_DIR}"
mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
REPO="$(cd "$(dirname "$0")/../.." && pwd)"
if ! command -v dotnet >/dev/null && [ -x /opt/homebrew/opt/dotnet@10/bin/dotnet ]; then
  export DOTNET_ROOT=/opt/homebrew/opt/dotnet@10/libexec PATH=/opt/homebrew/opt/dotnet@10/bin:$PATH
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# Pinned downloads for the VM (portable, unpacked into %LOCALAPPDATA%\HaulTest, no installers).
SDK=dotnet-sdk-10.0.405-win-arm64.zip
SDK_URL=https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/$SDK
SDK_SHA512=a96be4113967276934d3824b673339ed64eb1ec5420b101540453b7d47a235597885541de1cd0aba92d6b7ddb287d98681dbc9fa017cf431a66ec7dd20e6b8be
PY=python-3.14.11-embed-arm64.zip
PY_URL=https://www.python.org/ftp/python/3.14.11/$PY
PY_SHA256=e3468b4af2bec7dd6390a271f347213b1a18658b0bf33a9d2b73554a2fba536e

fetch() { # name url algo hash
  if [ -f "$OUT/$1" ] && echo "$4  $OUT/$1" | shasum -a "$3" -c - >/dev/null 2>&1; then return; fi
  echo "downloading $1"
  curl -sSfL -o "$OUT/$1.tmp" "$2"
  echo "$4  $OUT/$1.tmp" | shasum -a "$3" -c - >/dev/null || { echo "checksum mismatch for $1"; exit 1; }
  mv "$OUT/$1.tmp" "$OUT/$1"
}
fetch "$SDK" "$SDK_URL" 512 "$SDK_SHA512"
fetch "$PY" "$PY_URL" 256 "$PY_SHA256"

for rid in win-arm64 win-x64 win-x86; do
  echo "publishing haul.exe for $rid"
  dotnet publish "$REPO/windows/src/Haul.Cli" -c Release -r "$rid" -o "$OUT/publish-$rid" --nologo -v quiet
  cp "$OUT/publish-$rid/haul.exe" "$OUT/haul-${rid#win-}.exe"
done

cp "$REPO/windows/tests/vm-quick.ps1" "$REPO/windows/tests/vm-full.ps1" "$OUT/"
rm -f "$OUT/haul-windows-src.zip"
(cd "$REPO" && zip -qr "$OUT/haul-windows-src.zip" Tests/rangeserver.py windows \
  -x 'windows/*/bin/*' 'windows/*/obj/*' 'windows/*/*/bin/*' 'windows/*/*/obj/*' 'windows/artifacts/*' '*/.DS_Store')

(cd "$OUT" && shasum -a 256 "$SDK" "$PY" haul-windows-src.zip > bundle.sha256)
ls -lh "$OUT" | grep -v '^total'
