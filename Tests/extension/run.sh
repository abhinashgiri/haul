#!/bin/bash
# End-to-end test of the browser extension against the running Haul app.
# Needs: Haul running (dist/Haul.app), node, and `npm install && npx playwright install chromium` in this folder once.
# Before running, point Haul at a scratch folder and turn off the confirm dialog (restore afterwards):
#   defaults write app.haul.Haul askBeforeBrowserDownloads -bool false
#   defaults write app.haul.Haul downloadFolder /tmp/haul-test-out
# Afterwards: defaults delete app.haul.Haul askBeforeBrowserDownloads; defaults delete app.haul.Haul downloadFolder
# Usage: Tests/extension/run.sh /tmp/haul-test-out   (the same folder as downloadFolder above)
# "browser kept the download itself: true" is Playwright's own view and can be ignored; what counts is
# the PASS/FAIL lines at the end: odd.bin must arrive byte-identical and clip.mp4 must arrive.
set -euo pipefail
OUT="${1:?give the download folder Haul is set to}"
rm -f "$OUT/odd.bin" "$OUT/clip.mp4"
cd "$(dirname "$0")"
ROOT=$(cd ../.. && pwd)
FILES=$(mktemp -d)
python3 -c "import random; random.seed(7); open('$FILES/odd.bin','wb').write(random.randbytes(3_333_333))"
python3 -I "$ROOT/Tests/rangeserver.py" --port 8765 "$FILES" & S1=$!
python3 -I -m http.server 8780 --bind 127.0.0.1 --directory page >/dev/null 2>&1 & S2=$!
trap 'kill $S1 $S2 2>/dev/null; rm -rf "$FILES"' EXIT
sleep 1
node test.mjs "$HOME/Library/Application Support/Haul/Browser Extension" http://127.0.0.1:8780/index.html
sleep 4
cmp -s "$FILES/odd.bin" "$OUT/odd.bin" && echo "PASS link download caught, file identical" || echo "FAIL odd.bin missing or different"
[ -s "$OUT/clip.mp4" ] && echo "PASS video button download" || echo "FAIL clip.mp4 missing"
